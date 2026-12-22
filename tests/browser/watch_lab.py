"""Opt-in parity lab. Never read a configured DB, Bot token or production endpoint."""
import argparse
import asyncio
import contextlib
import json
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import statistics
import subprocess
import sys
import tempfile
import time
import webbrowser

import aiohttp

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))
from discordbot.platform.clock import SystemClock
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.adapters.recovery import DataRecovery
from discordbot.storage.ports.contracts import DatabaseRequest, DatabaseConfig
from discordbot.watch.adapters.control_client import LoopbackClient
from discordbot.watch.adapters.security import Capabilities


async def python_server():
    from discordbot.platform.telemetry import TelemetryBuffer, TelemetryEmitter
    from discordbot.watch.adapters.server import build_servers
    from discordbot.watch.adapters.web_runtime import WatchWebResource
    env = os.environ
    path = Path(env["WATCH_DB"])
    assert path.parent == Path.cwd() and path.name == "synthetic.db"
    clock = SystemClock()
    resource = WatchWebResource(SqliteDatabase(DatabaseConfig(path)), env["WATCH_ORIGIN"],
        env["WATCH_CAPABILITY_KEY"], env["WATCH_CONTROL_KEY"], clock,
        TelemetryEmitter(buffer=TelemetryBuffer(128), clock=clock, service="watch-web",
                         environment="test", release="synthetic"))
    await resource.start()
    try:
        await asyncio.gather(*(s.serve() for s in build_servers(resource, int(env["WATCH_PUBLIC_PORT"]), int(env["WATCH_CONTROL_PORT"]))))
    finally:
        await resource.stop()


def usage(pid):
    root = Path(f"/proc/{pid}")
    if not root.is_dir():
        return None
    stat = (root / "stat").read_text().split()
    return (int(stat[13]) + int(stat[14])) / os.sysconf("SC_CLK_TCK"), int(stat[23])*os.sysconf("SC_PAGE_SIZE")/1048576


async def sample(pid, client, url, peers=()):
    before = usage(pid)
    if not before:
        return
    start = time.monotonic()
    latency = []
    for i in range(50):
        if peers:
            await peers[0].send_json(dict(type="seek", time=i))
            for p in peers[1:]:
                await receive(p,"seek")
        mark = time.monotonic()
        async with client.get(url + "/health/ready") as r:
            assert r.status == 200
            await r.read()
        latency.append((time.monotonic()-mark)*1000)
        await asyncio.sleep(.15)
    after = usage(pid)
    print("live" if peers else "idle", "cpu%,rssMiB,p50ms,p95ms",
          round((after[0]-before[0])*100/(time.monotonic()-start),2),round(after[1],1),
          round(statistics.median(latency),2),round(sorted(latency)[47],2),flush=True)


async def receive(ws, kind):
    async with asyncio.timeout(4):
        while True:
            data = await ws.receive_json()
            if data["type"] == kind:
                return data


async def run(args, scenario=None):
    with tempfile.TemporaryDirectory(prefix="relay-lab-") as root:
        path = Path(root).resolve()/"synthetic.db"
        db = SqliteDatabase(DatabaseConfig(path))
        await DataRecovery(db).bootstrap(DatabaseRequest.within(10))
        await db.stop()
        port = args.port
        origin = f"http://127.0.0.1:{port}"
        internal = f"http://127.0.0.1:{port+1}"
        key, cap = secrets.token_hex(32), secrets.token_hex(32)
        env = {k:v for k,v in os.environ.items() if k in ("PATH","SystemRoot","SYSTEMROOT","DOTNET_ROOT","TEMP","TMP","LANG","HOME","USERPROFILE")}
        env.update(WATCH_DB=str(path),WATCH_CONTROL_KEY=key,WATCH_CAPABILITY_KEY=cap,
                   WATCH_PUBLIC_PORT=str(port),WATCH_CONTROL_PORT=str(port+1),
                   WATCH_HEALTH_PORT=str(port+2),WATCH_ORIGIN=origin,WATCH_RELEASE="watch-lab",
                   DOTNET_CLI_TELEMETRY_OPTOUT="1",DOTNET_NOLOGO="1",PYTHONDONTWRITEBYTECODE="1")
        if args.python:
            command = [sys.executable,"-B",str(Path(__file__).resolve()),"--child"]
        elif args.binary:
            command = [str(args.binary.resolve())]
        else:
            command = [os.environ.get("RELAY_DOTNET","dotnet"), str(ROOT/"watch-server/bin/Release/net10.0/WatchRelay.dll")]
        ctl = LoopbackClient(internal,key,SystemClock())
        await ctl.start()
        async with aiohttp.ClientSession() as client:
            started=time.monotonic()
            process=subprocess.Popen(command,cwd=root,env=env)
            try:
                for _ in range(180):
                    if process.poll() is not None:
                        raise RuntimeError("lab startup failed")
                    try:
                        async with client.get(origin+"/health/ready") as r:
                            if r.status==200:
                                break
                    except aiohttp.ClientError:
                        pass
                    await asyncio.sleep(.05)
                else:
                    raise TimeoutError("lab readiness")
                print("start_ms",round((time.monotonic()-started)*1000),flush=True)
                assert (await ctl.call("status",{}))["ready"]
                if args.bench:
                    await asyncio.sleep(4)
                    cpu,_=usage(process.pid)
                    await asyncio.sleep(10)
                    end,rss=usage(process.pid)
                    print("quiet 10s",round((end-cpu)*10,2),round(rss,1),flush=True)
                    await sample(process.pid,client,origin)
                info=dict(guild=10,user=15,issued=int(time.time()),operation="watch-test")
                room=await ctl.call("create",info)
                assert room==await ctl.call("create",info)
                token,sid=Capabilities(cap).mint(**info)
                assert room["capability"]==token and room["session_id"]==sid
                link=origin+"/watch?session="+token
                for admin in (True,False):
                    await ctl.call("bind",dict(session_id=sid,admin=admin,channel=1+int(admin),message=3+int(admin)))
                assert (await ctl.call("create",info))["published"]
                if not args.python and not args.preview and not args.browser and not args.recovery:
                    from discordbot.platform.errors import CapacityError
                    same=[await ctl.call("create",{**info,"operation":f"extra-{i}"}) for i in range(3)]
                    try:
                        await ctl.call("create",{**info,"operation":"over-quota"})
                    except CapacityError:
                        pass
                    else:
                        raise AssertionError("single guild monopolized rooms")
                    independent=await ctl.call("create",{**info,"guild":11})
                    assert independent["session_id"] != sid and independent["capability"] != token
                    for extra in [*same,independent]:
                        await ctl.call("close",dict(session_id=extra["session_id"]))
                        await ctl.call("ack",dict(session_id=extra["session_id"]))
                    assert (await ctl.call("create",info))["published"]
                    print("same user, separate guild rooms, quota and close PASS",flush=True)
                if args.recovery:
                    assert not args.python
                    await recovery(command,root,env,path,sid,origin,ctl,client)
                if args.preview:
                    print("로컬 합성 시청방입니다. 같은 주소로 다른 창에서도 입장할 수 있습니다. 종료는 Ctrl+C입니다.",flush=True)
                    webbrowser.open(link,new=1)
                    while process.poll() is None:
                        await asyncio.sleep(1)
                        if (await ctl.call("cleanup",{}))["items"]:
                            break
                elif args.browser:
                    signal_file=Path(root)/"request-close"
                    browser=await asyncio.create_subprocess_exec("node",str(args.browser.resolve()),env={**os.environ,"LAB_URL":link,"LAB_CLOSE":str(signal_file)})
                    try:
                        async with asyncio.timeout(230):
                            while browser.returncode is None and not signal_file.exists():
                                await asyncio.sleep(.1)
                            if signal_file.exists():
                                await ctl.call("close",dict(session_id=sid))
                            await browser.wait()
                        assert browser.returncode==0
                    finally:
                        if browser.returncode is None:
                            browser.kill()
                else:
                    await (scenario or parity)(client,origin,internal,link,token,ctl,sid,process.pid,args)
                # The browser end-screen scenario, parity test or empty-room expiry
                # may already have closed the room. Do not race the shutdown a second time.
                cleanup = (await ctl.call("cleanup",{}))["items"]
                if not any(i["session_id"] == sid for i in cleanup):
                    await ctl.call("close",dict(session_id=sid))
                assert any(i["session_id"]==sid and i["channel"]==1 and i["admin_channel"]==2 for i in (await ctl.call("cleanup",{}))["items"])
                await ctl.call("ack",dict(session_id=sid))
                assert not (await ctl.call("cleanup",{}))["items"]
                assert (await client.get(link)).status==404
                await ctl.call("abort",{**info,"operation":"cancelled","issued":int(time.time())})
                print("control, expiry, cleanup PASS",flush=True)
            finally:
                await ctl.stop()
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(6)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
            with contextlib.closing(sqlite3.connect(path)) as conn:
                assert conn.execute("PRAGMA integrity_check").fetchone()==("ok",)
                assert not conn.execute("SELECT * FROM watch_sessions").fetchall()
                assert not conn.execute("SELECT * FROM watch_playlists").fetchall()
                print("SQLite PASS",flush=True)


async def parity(client,origin,internal,link,token,ctl,sid,pid,args):
    page=await client.get(link)
    assert page.status==200 and "frame-ancestors 'none'" in page.headers["content-security-policy"]
    assert (await client.post(origin+"/internal/watch/status")).status==404
    assert (await client.post(internal+"/internal/watch/status")).status==403
    url=origin+"/api/playlist/"+token
    headers={"Origin":origin,"X-Watch-CSRF":"1"}
    assert (await client.post(url+"/add",json={})).status==403
    data=dict(video_url="https://youtu.be/M7lc1UVf-VE",added_by="<tester>")
    for _ in range(2):
        r=await client.post(url+"/add",json=data,headers=headers)
        assert r.status==200,r.status
    rows=(await (await client.get(url)).json())["playlist"]
    assert len(rows)==1 and rows[0]["added_by"]=="<tester>"
    assert (await client.post(url+"/remove",params={"video_url":data["video_url"]},headers=headers)).status==200
    peers=[]
    for i in range(3):
        peer=await client.ws_connect(origin+"/ws/"+token+("?relay=2" if i!=1 else ""),origin=origin)
        await peer.send_json(dict(type="join",username=f"tester{i}"))
        assert len((await receive(peer,"user_list"))["users"])==i+1
        peers.append(peer)
    a,b,c=peers
    await a.send_json(dict(type="sync_response",state="playing",time=20,videoId="M7lc1UVf-VE"))
    for p in (b,c):
        assert (await receive(p,"sync_response"))["time"]==20
    await a.send_json(dict(type="seek",time=75,forVideo="M7lc1UVf-VE"))
    for p in (b,c):
        assert (await receive(p,"seek"))["time"]==75
    await c.send_json(dict(type="seek",time=999,forVideo="aaaaaaaaaaa"))
    assert 75<=(await receive(c,"sync_response"))["time"]<80
    await a.send_json(dict(type="chat",text="hello"))
    assert (await receive(a,"chat_ack"))["text"]=="hello"
    for p in (b,c):
        assert (await receive(p,"chat"))["text"]=="hello"
    if args.bench:
        await asyncio.sleep(1)
        await sample(pid,client,origin,peers)
    async def closed(p):
        while (await asyncio.wait_for(p.receive(),5)).type==aiohttp.WSMsgType.TEXT:
            pass
        assert p.close_code==4001,p.close_code
    await asyncio.gather(ctl.call("close",dict(session_id=sid)),*(closed(p) for p in peers))
    print("HTTP, signed Discord control, 3 WS, chat ACK, stale guard, close PASS",flush=True)


async def recovery(command,root,env,path,sid,origin,ctl,client):
    """Only a temporary synthetic database and a separate SQLite snapshot are eligible."""
    assert path.parent.resolve()==Path(root).resolve() and path.name=="synthetic.db"
    ports = {k:str(int(env[k])+10) for k in ("WATCH_PUBLIC_PORT","WATCH_CONTROL_PORT","WATCH_HEALTH_PORT")}
    alternate = {**env,**ports,"WATCH_ORIGIN":"http://127.0.0.1:"+ports["WATCH_PUBLIC_PORT"]}
    clone = path.with_name("restored.db")
    def count(db):
        return db.execute("SELECT count(*) FROM watch_sessions WHERE session_id=?",(sid,)).fetchone()[0]
    def denied(settings):
        with subprocess.Popen(command,cwd=root,env=settings,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL) as other:
            try:
                assert other.wait(5)!=0
            finally:
                if other.poll() is None:
                    other.kill()
    health = f"http://127.0.0.1:{env['WATCH_HEALTH_PORT']}"
    assert (await client.get(origin+"/metrics")).status == 404
    assert await (await client.get(health+"/health/ready")).json() == {
        "ready": True, "service": "watch-web", "release": "watch-lab"}
    gauges = await (await client.get(health+"/metrics")).text()
    assert "backup_age_seconds -1" in gauges and "watch_sessions 1" in gauges
    # Use the lab key in memory. The production Discord control client stays unchanged.
    async def gate(enabled):
        route = "/internal/watch/drain"
        correlation, nonce, stamp = secrets.token_hex(16), secrets.token_hex(16), str(int(time.time()))
        body = json.dumps(dict(correlation=correlation, data=dict(enabled=enabled))).encode()
        headers = {"X-Watch-Nonce": nonce, "X-Watch-Time": stamp, "Content-Type": "application/json",
                   "X-Watch-Signature": ctl.auth.signature(route, body, stamp, nonce)}
        async with client.post(ctl.url+route, data=body, headers=headers, allow_redirects=False) as response:
            assert response.status == 200
            assert await response.json() == dict(correlation=correlation,
                                                  data=dict(draining=enabled, rooms=1, cleanup=0))
        assert (await client.post(ctl.url+route, data=body, headers=headers)).status == 403

    from discordbot.platform.errors import ExternalTemporaryError
    assert (await client.post(origin+"/internal/watch/drain")).status == 404
    await gate(True)
    try:
        await ctl.call("create", dict(guild=10, user=15, issued=int(time.time()), operation="gate-check"))
    except ExternalTemporaryError:
        pass
    else:
        raise AssertionError("new room admitted during drain")
    await gate(False)
    print("authenticated drain, replay refusal, live room retained PASS",flush=True)
    # Hold only this disposable fixture's writer. No production files or third-party processes.
    with contextlib.closing(sqlite3.connect(path)) as lock:
        lock.execute("BEGIN IMMEDIATE")
        await asyncio.sleep(2.45)
        lock.rollback()
    await asyncio.sleep(1.6)
    events = await ctl.call("status",{})
    assert events["ready"]
    assert [row["event"] for row in events["diagnostics"]] == [
        "database.probe_contention", "database.probe_recovered"]
    assert not (await ctl.call("status",{}))["diagnostics"]
    print("private probes, backup unknown, writer contention, diagnostic recovery PASS",flush=True)
    await asyncio.to_thread(denied,{**alternate,"WATCH_RECOVER_STALE":"1"})
    assert (await ctl.call("status",{}))["ready"]
    with contextlib.closing(sqlite3.connect(path)) as db,contextlib.closing(sqlite3.connect(clone)) as copy:
        assert count(db)==1
        db.backup(copy)
        assert copy.execute("PRAGMA integrity_check").fetchone()==("ok",) and count(copy)==1
        copy.execute("INSERT INTO watch_playlists VALUES (?, 'synthetic', 'test', 'lab', 1)", (sid,))
        copy.execute("UPDATE v2_watch_owner SET lease=0")
        copy.commit()
    alternate["WATCH_DB"]=str(clone)
    await asyncio.to_thread(denied,alternate)
    with contextlib.closing(sqlite3.connect(clone)) as copy:
        assert count(copy)==1
        assert copy.execute("SELECT count(*) FROM watch_playlists WHERE session_id=?", (sid,)).fetchone()==(1,)
        assert copy.execute("SELECT closed, cleaned FROM v2_watch_intents WHERE session_id=?", (sid,)).fetchone()==(0,0)
    for candidate, settings in ((command,{**alternate,"WATCH_RECOVER_STALE":"1"}),
                                ([sys.executable,"-B",str(Path(__file__).resolve()),"--child"],alternate)):
        # Use a synthetic.db basename in a dedicated directory for the Python fallback as well.
        subdir=path.parent/"restore-test"
        subdir.mkdir(exist_ok=True)
        target=subdir/"synthetic.db"
        if clone.exists():
            clone.rename(target)
        settings={**settings,"WATCH_DB":str(target)}
        child=subprocess.Popen(candidate,cwd=subdir,env=settings)
        try:
            for _ in range(120):
                if child.poll() is not None:
                    raise RuntimeError("isolated rollback failed")
                try:
                    async with client.get(settings["WATCH_ORIGIN"]+"/health/ready") as resp:
                        if resp.status==200:
                            break
                except aiohttp.ClientError:
                    pass
                await asyncio.sleep(.05)
            else:
                raise TimeoutError("restored readiness")
            with contextlib.closing(sqlite3.connect(target)) as db:
                assert count(db)==0 and db.execute("PRAGMA integrity_check").fetchone()==("ok",)
                assert db.execute("SELECT count(*) FROM watch_playlists").fetchone()==(0,)
                assert db.execute("SELECT closed,cleaned,channel_id,message_id,admin_channel,admin_message "
                                  "FROM v2_watch_intents WHERE session_id=?", (sid,)).fetchone()==(1,0,1,3,2,4)
            with contextlib.closing(sqlite3.connect(path)) as db:
                assert count(db)==1
        finally:
            child.terminate()
            try:
                child.wait(6)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait()
        # Windows terminate() skips graceful lease release. Only after the child exits,
        # mark this disposable restore copy ownerless for the next fallback test.
        if os.name == "nt":
            with contextlib.closing(sqlite3.connect(target)) as db:
                db.execute("UPDATE v2_watch_owner SET lease=0")
                db.commit()
    print("live-owner refusal, SQLite restore, stale refusal, explicit recovery, Python fallback PASS",flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    for name in ("python","preview","child","bench","recovery"):
        parser.add_argument("--"+name,action="store_true")
    parser.add_argument("--port",type=int,default=39721)
    parser.add_argument("--binary",type=Path)
    parser.add_argument("--browser",type=Path)
    args=parser.parse_args()
    try:
        asyncio.run(python_server() if args.child else run(args))
    except KeyboardInterrupt:
        pass
