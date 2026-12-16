"""Linux-only synthetic benchmark. Queue tests request public YouTube oEmbed metadata."""
import argparse
import asyncio
import json
from pathlib import Path
import statistics
import time

import watch_lab as lab


def sample(pid):
    root = Path(f"/proc/{pid}")
    cpu, rss = lab.usage(pid)
    values = {key: int(value.split()[0]) for key, value in
              (line.split(":", 1) for line in (root / "smaps_rollup").read_text().splitlines()[1:])}
    return dict(cpu=cpu, rss=round(rss, 1), pss=round(values["Pss"] / 1024, 1),
                private=round((values["Private_Clean"] + values["Private_Dirty"]) / 1024, 1),
                threads=len(list((root / "task").iterdir())), fds=len(list((root / "fd").iterdir())))


async def scenario(client, origin, internal, link, token, ctl, sid, pid, args):
    peers = []
    video = "M7lc1UVf-VE"

    async def measure(name, action, count, interval):
        before = sample(pid)
        start = time.monotonic()
        delays, skews = [], []
        for i in range(count):
            mark = time.monotonic()
            skew = await action(i)
            delays.append((time.monotonic() - mark) * 1000)
            if skew is not None:
                skews.append(skew)
            await asyncio.sleep(max(0, start + (i+1) * interval - time.monotonic()))
        duration = time.monotonic() - start
        current = sample(pid)
        row = dict(stage=name, seconds=round(duration, 2), n=count, **current)
        row["cpu"] = round(100 * (current["cpu"] - before["cpu"]) / duration, 2)
        # Lower empirical quantile. Small watch/queue batches are descriptive only.
        if action != idle:
            row.update(p50=round(statistics.median(delays), 3),
                       p95=round(sorted(delays)[int(.95 * (count-1))], 3))
        if skews:
            row.update(max_skew=round(max(skews), 3))
        print(json.dumps(row), flush=True)

    async def join(capability):
        peer = await client.ws_connect(origin + "/ws/" + capability + "?relay=2", origin=origin)
        await peer.send_json(dict(type="join", username="tester"))
        await lab.receive(peer, "user_list")
        return peer

    async def send(i, data, ack):
        sender = peers[i % len(peers)]
        await sender.send_json(data)

        async def arrival(peer):
            reply = await lab.receive(peer, ack if peer == sender else data["type"])
            moment = time.monotonic()
            if "time" in data:
                assert abs(reply["time"] - data["time"]) < .1
            if "text" in data:
                assert reply["text"] == data["text"]
            return moment

        times = await asyncio.gather(*(arrival(p) for p in peers))
        return 1000 * (max(times) - min(times))

    async def seek(i):
        return await send(i, dict(type="seek", forVideo=video, time=(20, 75, 1142)[i%3]), "media_ack")

    async def chat(i):
        return await send(i, dict(type="chat", text=f"메시지 {i}"), "chat_ack")

    async def watch(i):
        for peer in peers:
            await peer.send_json(dict(type="sync_request"))
        replies = await asyncio.gather(*(lab.receive(p, "sync_response") for p in peers))
        assert all(r["state"] == "playing" and r["videoId"] == video for r in replies)
        times = [r["time"] for r in replies]
        return 1000 * (max(times) - min(times))

    async def queue(i):
        url = origin + "/api/playlist/" + token
        headers = {"Origin": origin, "X-Watch-CSRF": "1"}
        data = dict(video_url="https://youtu.be/" + video, added_by="tester")
        for action, kwargs in [("add", dict(json=data)), ("remove", dict(params={"video_url": data["video_url"]}))]:
            async with client.post(url + "/" + action, headers=headers, **kwargs) as response:
                assert response.status == 200
                await response.read()
            await asyncio.gather(*(lab.receive(p, "playlist_change") for p in peers))
            async with client.get(url) as response:
                assert len((await response.json())["playlist"]) == int(action == "add")

    async def churn(i):
        room = await ctl.call("create", dict(guild=20, user=22, issued=int(time.time()), operation=f"load-{i}"))
        key = dict(session_id=room["session_id"])
        for admin in (True, False):
            await ctl.call("bind", dict(**key, admin=admin, channel=10+int(admin), message=20+int(admin)))
        peer = await join(room["capability"])
        await peer.close()
        await ctl.call("close", key)
        await ctl.call("ack", key)

    async def idle(i):
        pass

    peers.append(await join(token))
    await send(0, dict(type="sync_response", videoId=video, state="playing", time=20), "media_ack")
    for n in (1, 3, 8):
        while len(peers) < n:
            peers.append(await join(token))
            await lab.receive(peers[-1], "sync_response")
        await measure(f"watch{n}", watch, 5, 1)
        if n == 3:
            await measure("warmup", seek, 100, .125)
            await measure("seek3", seek, 120, .125)
            await measure("chat3", chat, 120, .125)
            await measure("queue3", queue, 3, .5)
    await measure("seek8", seek, 480, .125)
    await asyncio.gather(*(peer.close() for peer in peers))
    await measure("exit", idle, 1, 7)
    assert any(item["session_id"] == sid for item in (await ctl.call("cleanup", {}))["items"])
    await measure("churn", churn, 24, .25)
    await measure("rest", idle, 1, 10)
    if not args.python:
        async with client.get(f"http://127.0.0.1:{args.port+2}/metrics") as response:
            fields = dict(line.split() for line in (await response.text()).splitlines())
            assert fields["watch_clients"] == fields["watch_sessions"] == "0"
    assert [item["session_id"] for item in (await ctl.call("cleanup", {}))["items"]] == [sid]


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=39841)
    server = parser.add_mutually_exclusive_group(required=True)
    server.add_argument("--python", action="store_true")
    server.add_argument("--binary", type=Path)
    parser.set_defaults(bench=False, preview=False, browser=None, recovery=False)
    asyncio.run(lab.run(parser.parse_args(), scenario))
