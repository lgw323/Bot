"""Opt-in Pi rehearsal. Staged HEAD source, offline venv, synthetic data, transient user units only."""
import asyncio
from contextlib import closing
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from unittest.mock import patch

ROOT = Path(__file__).resolve().parent
assert __debug__ and os.geteuid() and ROOT.parent == Path("/tmp") and ROOT.name.startswith("watch-rehearsal.")
BOT = ROOT / "opt/discordbot/current"
OLD = BOT.resolve(strict=True)
assert OLD.parent == BOT.parent / "releases"
PY = OLD / ".venv/bin/python"
APP = OLD / "app"
SLOT = ROOT / "opt/watch-relay"
VAR = ROOT / "var/lib/discordbot"
DB = VAR / "data/synthetic.db"
CONFIG = ROOT / "etc/discordbot/config.json"
PORT = 42671
ORIGIN = "https://watch.example.invalid"
PREFIX = ROOT.name.lower()
UNIT = PREFIX + "-web.service"
BOT_UNIT = PREFIX + "-bot.service"
sys.path[:0] = [str(ROOT), str(APP / "src")]
import watch_slot as slot
slot.HOME, slot.BOT, slot.UNIT = SLOT, BOT, UNIT


def setup():
    from watch_slot_lab import bootstrap
    assert not DB.exists()
    for folder in [SLOT, DB.parent, CONFIG.parent, VAR/"backups", VAR/"state", VAR/"cache", VAR/"audit"]:
        folder.mkdir(parents=True, exist_ok=True)
    SLOT.chmod(0o2750)
    for name in ("control_key", "capability_key"):
        (CONFIG.parent/name).write_text(secrets.token_hex(32))
        (CONFIG.parent/name).chmod(0o600)
    config = json.loads((APP / "deploy/config.example.json").read_bytes())
    config["paths"] = {k: str(ROOT / v.lstrip("/")) for k,v in config["paths"].items()}
    config["paths"]["database"] = str(DB)
    config["ports"] = dict(public=PORT, control=PORT+1, watch_health=PORT+2, discord_health=PORT+3)
    assert config["public_origin"] == ORIGIN and config["environment"] == "staging"
    CONFIG.write_text(json.dumps(config))
    (VAR/"backups/latest.json").write_text("{}")
    asyncio.run(bootstrap(DB))
    with closing(sqlite3.connect(DB)) as db:
        db.executescript("INSERT INTO music_settings(guild_id,volume) VALUES(101,0.5);")
    if (OLD/"manifest.json").exists():
        return
    manifest = dict(release=OLD.name, commit="f6ad7fd851a23279cf0146f193fb63c15f3d5b08", python="3.12.3",
                    dependency_hash=slot.digest(APP/"deploy/dependencies.pins"), schema_min=5, schema_max=5,
                    built_at="lab", app_version="lab", entrypoints=["discord-bot","watch-web","operations"],
                    config_version=1, files={p.relative_to(OLD).as_posix():slot.digest(p)
                                             for p in OLD.rglob("*") if p.is_file()})
    (OLD/"manifest.json").write_text(json.dumps(manifest))
    slot.verify_legacy(BOT)


class BotProbe(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        flag = self.path.split("/")[-1]
        assert flag in {"live", "ready"}
        self.send_response(200)
        self.end_headers()
        self.wfile.write(json.dumps({flag:True, "release":OLD.name, "service":"discord-bot"}).encode())


def start_unit(unit, mode):
    assert unit in {BOT_UNIT, UNIT}
    properties = ["WorkingDirectory="+str(VAR), "UMask=0077", "Restart=on-failure", "RestartSec=10",
                  "StartLimitIntervalSec=300", "StartLimitBurst=3", "TimeoutStopSec=90", "KillMode=control-group",
                  "NoNewPrivileges=yes", "PrivateTmp=yes", "ProtectSystem=strict", "ProtectHome=yes",
                  "BindReadOnlyPaths="+str(ROOT), "BindPaths="+str(DB.parent), "ReadWritePaths="+str(DB.parent),
                  "RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6", "LimitCORE=0", "RuntimeMaxSec=420",
                  "StandardOutput=null", "StandardError=null"]
    if unit == UNIT:
        properties += ["LoadCredential="+k+":"+str(CONFIG.parent/k) for k in ("control_key","capability_key")]
    subprocess.run(["systemd-run","--user","--quiet","--collect","--unit="+unit,
                    *["--property="+v for v in properties],str(PY),"-IB",str(Path(__file__).resolve()),mode],
                   check=True, timeout=15)


class Lab(slot.Host):
    def __init__(self):
        super().__init__(json.loads(CONFIG.read_bytes())["ports"], DB, (CONFIG.parent/"control_key").read_text())
        self.slots = slot.Slots(SLOT, self, OLD.name)
        self.outage = None
        self.crash = False
        self.fail = False

    def system(self, action, unit, *args):
        if unit == "discord-bot.service":
            unit = BOT_UNIT
        assert unit in (UNIT, BOT_UNIT) and action in {"show","stop","is-active"}
        return subprocess.check_output(["systemctl","--user",action,unit,*args], text=True, timeout=100).strip()

    def start(self):
        if self.fail:
            self.fail = False
            raise ChildProcessError("synthetic candidate failure")
        start_unit(UNIT, "launch")

    def stop(self):
        if self.outage is None:
            self.outage = time.monotonic()
        super().stop()
        if self.crash:
            os._exit(73)

    def measure(self, name, fn):
        self.outage = None
        halt = threading.Event()
        missing = []
        def sample():
            while not halt.wait(.05):
                try:
                    slot.request(PORT, "/health/ready")
                except (ValueError, OSError):
                    missing.append(time.monotonic())
        poll = threading.Thread(target=sample, daemon=True)
        poll.start()
        start = time.monotonic()
        try:
            result = fn()
        finally:
            halt.set()
            poll.join()
        print(name, "total", round(time.monotonic()-start,3), "stop_to_return",
              round(time.monotonic()-self.outage,3) if self.outage else 0, "ready_failure_span",
              round(missing[-1]-missing[0],3) if missing else 0, flush=True)
        return result

    def gate(self, release, enabled):
        if not enabled and release != OLD.name:
            assert slot.signed(PORT+1,self.key,"drain_status",{})["draining"]
            try:
                self.control("create", info())
            except ValueError:
                pass
            else:
                raise AssertionError("new admission while draining")
        super().gate(release,enabled)

    def control(self, op, data):
        return slot.signed(PORT+1,self.key,op,data)

    def observe(self, release):
        self.check(release)
        assert json.loads(slot.request(PORT,"/health/ready")) == {"ready":True}
        fields = ("MainPID","ActiveState","CPUUsageNSec","MemoryCurrent","InvocationID","NRestarts",
                  "NoNewPrivileges","PrivateTmp","ProtectSystem","UMask","User")
        status = dict(v.split("=",1) for v in self.system("show",UNIT,"-p",",".join(fields)).splitlines())
        assert status["ActiveState"]=="active" and status["NRestarts"]=="0" and int(status["MainPID"])>1
        assert int(status["MemoryCurrent"])>0 and int(status["CPUUsageNSec"])>0 and status["InvocationID"]
        assert status["NoNewPrivileges"]=="yes" and status["ProtectSystem"]=="strict" and status["UMask"]=="0077"
        with closing(sqlite3.connect(DB)) as db:
            assert db.execute("PRAGMA integrity_check").fetchone()==("ok",)
            assert db.execute("SELECT volume FROM music_settings WHERE guild_id=101").fetchone()==(0.5,)
        print("ready+metrics+accounting+database", release[:16], flush=True)


def info():
    return dict(guild=10,user=15,issued=int(time.time()),operation=secrets.token_hex(8))


PACKAGE = ROOT/"review.tar.gz"
DIGEST = "d93774123e01661b3f8ab646cc83280c606589f388fc1ca05fa2687b3668999b"


async def room(lab, contest=False):
    import aiohttp
    from watch_lab import LoopbackClient, SystemClock, receive
    base = f"http://127.0.0.1:{PORT}"
    ctl = LoopbackClient(f"http://127.0.0.1:{PORT+1}", lab.key, SystemClock())
    await ctl.start()
    try:
        async with aiohttp.ClientSession() as client:
            assert (await ctl.call("status",{}))["ready"]
            request = info()
            result = await ctl.call("create", request)
            token, sid = result["capability"], result["session_id"]
            for admin in (True, False):
                await ctl.call("bind",dict(session_id=sid,channel=1+int(admin),message=3+int(admin),admin=admin))
            assert (await ctl.call("create",request))["published"]
            assert (await client.get(base+"/watch?session="+token)).status == 200
            url = base+"/api/playlist/"+token
            headers = {"Origin":ORIGIN, "X-Watch-CSRF":"1"}
            item = dict(video_url="https://youtu.be/M7lc1UVf-VE",added_by="synthetic")
            assert (await client.post(url+"/add",json=item,headers=headers)).status==200

            async def join(name):
                ws = await client.ws_connect(base+"/ws/"+token+"?relay=2",origin=ORIGIN)
                await ws.send_json(dict(type="join",username=name))
                await receive(ws,"user_list")
                return ws

            first, second = await join("one"), await join("two")
            await first.send_json(dict(type="sync_response",state="playing",time=20,videoId="M7lc1UVf-VE"))
            assert (await receive(second,"sync_response"))["time"]==20
            seek = dict(type="seek",time=75)
            if lab.slots.state()["current"] != OLD.name:
                seek["forVideo"] = "M7lc1UVf-VE"
            await first.send_json(seek)
            assert (await receive(second,"seek"))["time"]==75
            await first.send_json(dict(type="chat",text="hello"))
            assert (await receive(second,"chat"))["text"]=="hello"
            if contest:
                await second.close()
                attempt = asyncio.create_task(asyncio.to_thread(expect_busy, lab))
                second = await join("reconnect")
                await attempt
            assert len((await (await client.get(url)).json())["playlist"])==1
            assert (await client.post(url+"/remove",params={"video_url":item["video_url"]},headers=headers)).status==200
            async def closed(peer):
                while (await asyncio.wait_for(peer.receive(),5)).type==aiohttp.WSMsgType.TEXT:
                    pass
                assert peer.close_code==4001
            await asyncio.gather(ctl.call("close", dict(session_id=sid)),closed(first),closed(second))
            assert any(i["session_id"]==sid and i["admin_channel"]==2 for i in (await ctl.call("cleanup",{}))["items"])
            await ctl.call("ack",dict(session_id=sid))
            assert not (await ctl.call("cleanup",{}))["items"]
            assert (await client.get(base+"/watch?session="+token)).status==404
            print("Discord create/bind, join, seek, chat, queue, close/ack; reconnect=",contest,flush=True)
    finally:
        await ctl.stop()


def expect_busy(lab):
    current = lab.slots.state()["current"]
    try:
        if current == OLD.name:
            lab.slots.change(current,PACKAGE,DIGEST,bootstrap=True)
        else:
            lab.slots.change(current)
    except ValueError as exc:
        assert "rooms" in str(exc)
        return
    raise AssertionError("activity lost")


def exercise(lab):
    slots = lab.slots
    old = OLD.name
    def install():
        return slots.change(old,PACKAGE,DIGEST,bootstrap=True)
    asyncio.run(room(lab,True))
    fence = slot.fence_legacy
    invited = {}
    def create_first(db):
        invited.update(lab.control("create",info()))
        fence(db)
    pid = lab.system("show",UNIT,"-p","MainPID","--value")
    with patch.object(slot,"fence_legacy",create_first):
        expect_busy(lab)
    assert pid==lab.system("show",UNIT,"-p","MainPID","--value") and not slots.pending.exists()
    data = dict(session_id=invited["session_id"])
    lab.control("bind",{**data,"admin":False,"channel":1,"message":2})
    lab.control("close",data)
    expect_busy(lab)
    lab.control("ack",data)
    print("late create and pending invite protected",flush=True)

    def fail_first():
        lab.fail=True
        try:
            install()
        except ChildProcessError:
            assert slots.state()["current"]==old and not slots.pending.exists()
            return
        raise AssertionError()
    lab.measure("first_start_failure_automatic_python",fail_first)
    asyncio.run(room(lab))

    def fence_first(db):
        fence(db)
        try:
            lab.control("create",info())
        except ValueError:
            slot.empty_rooms(DB,stopped=True)
            return
        raise AssertionError("admission after legacy fence")
    with patch.object(slot,"fence_legacy",fence_first):
        current = lab.measure("bootstrap",install)
    lab.observe(current)
    asyncio.run(room(lab,True))

    def failed():
        lab.fail=True
        try:
            slots.change(current)
        except ChildProcessError:
            assert slots.state()["current"]==current and not slots.pending.exists()
            return
        raise AssertionError()
    lab.measure("failed_candidate_automatic_return",failed)
    lab.observe(current)
    asyncio.run(room(lab))
    assert lab.measure("rollback_python",lambda: slots.change(current))==old
    lab.observe(old)
    asyncio.run(room(lab))
    print("interrupt after stop",flush=True)
    def interrupt():
        script = str(Path(__file__).resolve())
        child = subprocess.run(["systemd-run","--user","--collect","--wait","--quiet",
                                "--property=ExecStopPost="+str(PY)+" -IB "+script+" reconcile",
                                str(PY),"-IB",script,"interrupt"],timeout=90)
        assert child.returncode==73 and (ROOT/"reconciled").exists()
    lab.measure("interrupt+ExecStopPost",interrupt)
    assert not slots.pending.exists()
    lab.observe(old)
    asyncio.run(room(lab))
    print("bot PID stable, interruption recovered",flush=True)
    assert not list(SLOT.glob("stage-*"))
    assert lab.measure("repeat_bootstrap",install)==current
    with tempfile.TemporaryDirectory(dir=ROOT) as tmp:
        image = Path(tmp)/"image"
        image.mkdir()
        assert slot.unpack(PACKAGE,DIGEST,image)==current
        (image/"WatchRelay.pdb").unlink()
        package = Path(tmp)/"alternate.tar.gz"
        alternate = slot.pack(image,package)
        other = lab.measure("CSharp_A_B",lambda:slots.change(current,package,alternate["sha256"]))
        assert other==alternate["release"]
        lab.observe(other)
        assert lab.measure("CSharp_B_A",lambda:slots.change(other))==current
        lab.observe(current)
    assert len(list(SLOT.glob("watch-*.tar.gz")))==1
    assert len([p for p in SLOT.iterdir() if p.is_dir()])==1
    assert not slots.pending.exists()
    print("one installation and one archive",flush=True)



def run(smoke):
    lab = Lab()
    try:
        start_unit(BOT_UNIT, "bot")
        lab.start()
        lab.wait(OLD.name)
        pid = lab.bot(OLD.name)
        lab.observe(OLD.name)
        if not smoke:
            exercise(lab)
        assert pid == lab.bot(OLD.name)
    finally:
        for unit in (UNIT, BOT_UNIT):
            subprocess.run(["systemctl","--user","stop",unit],stderr=subprocess.DEVNULL)


if __name__ == "__main__":
    mode = sys.argv[1]
    if mode == "setup":
        setup()
    elif mode == "interrupt":
        lab = Lab()
        lab.crash = True
        lab.slots.change(OLD.name,PACKAGE,DIGEST,bootstrap=True)
    elif mode == "reconcile":
        lab = Lab()
        assert lab.slots.pending.exists()
        lab.slots.recover()
        (ROOT/"reconciled").write_text("ok")
    elif mode == "bot":
        HTTPServer(("127.0.0.1", PORT+3),BotProbe).serve_forever()
    elif mode == "launch":
        slot.launch(Path(os.environ["CREDENTIALS_DIRECTORY"]), CONFIG)
    elif mode in ("smoke", "run"):
        run(mode=="smoke")
