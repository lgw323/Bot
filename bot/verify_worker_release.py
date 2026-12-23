"""Run with python3 -IB on Linux. Real archives and transactions, simulated systemd and transport."""
from contextlib import closing
import json
import os
from pathlib import Path
import shutil
import sqlite3
import sys
import tempfile
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(HERE), str(ROOT), str(ROOT / "src")]
import worker_release as worker
from deploy.tools import prepare_approved_fix as prepare, release_archive, watch_slot as watch
from discordbot.operations.adapters.build import Builder
from discordbot.operations.adapters.filesystem import ReleaseStore, atomic_json

BOT = prepare.identity("a"*40)
NEXT = prepare.identity("c"*40)
DB = """CREATE TABLE v2_migrations(state);
CREATE TABLE v2_watch_owner(lease);
CREATE TABLE watch_sessions(id);
CREATE TABLE watch_playlists(id);
CREATE TABLE v2_watch_intents(closed,cleaned);
INSERT INTO v2_migrations VALUES('applied'),('applied'),('applied'),('applied'),('applied');"""


def refused(action, errors=(ValueError,)):
    try:
        action()
    except errors:
        return
    raise AssertionError("unsafe admission")


class Host:
    ports = {"control": 1}
    key = "synthetic"
    fault = None
    active = True

    def __init__(self, db):
        self.database = db
        with closing(sqlite3.connect(db)) as conn:
            conn.executescript(DB)

    def bot(self, expected):
        assert expected == BOT
        return "1"

    def stop(self):
        self.active = False

    def start(self):
        self.active = True

    def wait(self, release):
        if self.fault:
            failure, self.fault = self.fault, None
            raise failure
        self.check(release)

    def check(self, release):
        assert self.active and self.slots.launch()[0] == release

    def gate(self, release, enabled):
        self.check(release)


def relay(base):
    root = base / "slots"
    root.mkdir()
    host = Host(base / "fixture.db")
    slots = host.slots = watch.Slots(root, host, BOT)
    current = HERE / ".artifacts/watch10-arm"
    previous = HERE / ".artifacts/relay"
    if not previous.exists():
        # A fresh checkout has one publish. Give its temporary predecessor a distinct
        # inventory without altering executable code or the reviewed input.
        previous = base / "synthetic-relay"
        shutil.copytree(current, previous)
        with (previous / "WatchRelay.deps.json").open("ab") as manifest:
            manifest.write(b"\n")
    old = watch.inventory(previous)
    shutil.copytree(previous, root / old)
    watch.publish(slots.active, dict(current=old, previous=dict(release=BOT, legacy=True)))
    refused(lambda: worker.independent(slots))
    package = base / "relay.tar.gz"
    new = watch.pack(current, package)
    assert old != new["release"]
    def switch():
        return slots.change(old, package, new["sha256"])
    with patch.object(watch, "signed", return_value={"draining": False}):
        with closing(sqlite3.connect(host.database)) as conn:
            conn.execute("BEGIN EXCLUSIVE")
            refused(switch, (sqlite3.OperationalError,))
            conn.rollback()
        for error in (TimeoutError, KeyboardInterrupt):
            host.fault = error()
            refused(switch, (error,))
            if error == KeyboardInterrupt:
                refused(lambda: worker.independent(slots))
                slots.recover()
            assert slots.state()["current"] == old and not slots.pending.exists()
        assert switch() == new["release"]
        state = worker.independent(slots)
        recovery = slots.previous(state)
        with recovery.open("ab") as stream:
            length = stream.tell()
            stream.write(b"x")
        refused(lambda: worker.independent(slots))
        with recovery.open("r+b") as stream:
            stream.truncate(length)
        slots.active.write_text("{")
        refused(slots.state)
        watch.publish(slots.active, state)
        assert slots.change(new["release"]) == old
        assert slots.change(old) == new["release"]
    print("Watch", old, new["release"], flush=True)
    return slots


def candidate(store, identity):
    folder = store.path(identity)
    folder.mkdir(parents=True)
    (folder / ".building").write_text("incomplete")
    files = {}
    for name in (".venv/bin/python", ".venv/pyvenv.cfg", "app/deploy/launch.py"):
        path = folder / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"synthetic")
        files[name] = worker.sha(path)
    value = dict(release=identity, commit=identity[2]*40, python="3.12.0", dependency_hash=prepare.LOCK,
                 schema_min=5, schema_max=5, built_at="fixture", app_version="0.1.0",
                 entrypoints=["discord-bot", "watch-web", "operations"], config_version=1, files=files)
    atomic_json(folder / "candidate.json", value)


def bot(base, slots):
    store = ReleaseStore(base / "bot")
    builder = Builder(store, None, base, base)
    pins = {}
    for identity, runtime in ((BOT, "python"), (NEXT, "csharp")):
        candidate(store, identity)
        if identity == NEXT:
            source = HERE / ".artifacts/arm"
            files = worker.inventory(source)
            def attach(pin):
                worker.attach(store, slots, "c"*40, NEXT, source, pin)
            refused(lambda: attach("0"*64))
            review = base / "review"
            payload = review / ("c"*40) / "arm"
            payload.parent.mkdir(parents=True)
            shutil.copytree(source, payload)
            record = slots.state()
            row = dict(payload=worker.fingerprint(files), files={}, watch=record["current"],
                       fallback=record["previous"]["release"])
            with patch.object(prepare, "WORKER_REVIEW", review), patch.object(prepare, "WATCH_HOME", slots.root), \
                    patch.object(prepare, "WORKER_HOME", HERE):
                shutil.copyfile(ROOT / "deploy/tools/watch_slot.py", slots.root / "watch_slot.py")
                def attach_checked(data):
                    prepare.attach_reviewed(store, "a"*40, "c"*40, data)
                refused(lambda: attach_checked(row), (RuntimeError,))
                # Non-root rehearsal substitutes only the root ownership proof.
                with patch.object(prepare, "reviewed_file", side_effect=lambda path, _: path.read_bytes().replace(b"\r\n", b"\n")):
                    refused(lambda: attach_checked(row | {"fallback": row["watch"]}), (RuntimeError,))
                    refused(lambda: attach_checked(row | {"payload": "0"*64}))
                    attach_checked(row)
            print("ARM64", len(files), worker.fingerprint(files), flush=True)
        builder.publish(identity)
        digest = worker.sha(store.path(identity) / "manifest.json")
        pins[identity] = dict(manifest=digest, runtime=runtime)
        store.activate(identity)
        command = worker.route(store.root, pins, base)
        assert command[1] == ("-I" if identity == BOT else "--production")
        refused(lambda: worker.route(store.root, {}, base), (KeyError,))
    archive = base / "release.tar.gz"
    receipt = release_archive.pack(store, NEXT, digest, archive)
    staging = ReleaseStore(base / "restore")
    release_archive.unpack(archive, receipt, staging)
    staging.activate(NEXT)
    assert worker.route(staging.root, pins, base)[1] == "--production"
    with archive.open("ab") as stream:
        stream.write(b"x")
    refused(lambda: release_archive.unpack(archive, receipt, ReleaseStore(base / "bad")))
    store.activate(BOT)
    assert worker.route(store.root, pins, base)[1] == "-I"
    state = base / "state"
    state.mkdir()
    fd = worker.lease(state)
    refused(lambda: worker.lease(state), (BlockingIOError,))
    os.close(fd)
    os.close(worker.lease(state))
    token = "a"*32
    atomic_json(state / "operation-result.json", dict(id=token, result="ok"))
    for phase in ("claimed", "delivered", "rejected"):
        cursor = dict(version=1, key=token + ":ok", phase=phase)
        atomic_json(state / "csharp-operation-notice.json", dict(cursor, app=1, channel=2))
        refused(lambda: worker.handoff(state, 1, 3))
        worker.handoff(state, 1, 2)
        worker.handoff(state, 1, 2)
        legacy = state / "operation-notice.json"
        assert json.loads(legacy.read_bytes()) == cursor
        legacy.unlink()
    print("PASS slots, fault recovery, DB contention, worker publication, routing, lock, code rollback and receipts")


if __name__ == "__main__":
    if not __debug__ or not sys.flags.isolated or os.geteuid() == 0:
        raise RuntimeError("unprivileged python3 -IB required")
    with tempfile.TemporaryDirectory(dir="/var/tmp") as tmp:
        bot(Path(tmp), relay(Path(tmp)))
