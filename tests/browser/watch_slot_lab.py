"""Opt-in Linux ARM64 deployment exercise. No systemd, live credentials or configured data."""
import argparse
import asyncio
import contextlib
import json
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "deploy/tools"), str(ROOT / "src")]
import watch_slot as slot
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.adapters.recovery import DataRecovery
from discordbot.storage.ports.contracts import DatabaseRequest, DatabaseConfig

BOT = "r-" + "a" * 16 + "-" + "b" * 16


async def bootstrap(database: Path) -> None:
    db = SqliteDatabase(DatabaseConfig(database))
    await DataRecovery(db).bootstrap(DatabaseRequest.within(10))
    await db.stop()


async def python_server() -> None:
    from discordbot.composition.config import PlatformConfig, ServiceKind, Environment
    from discordbot.composition.main import run_process
    data = Path(os.environ["WATCH_DB"])
    assert data == Path.cwd() / "synthetic.db"
    port = int(os.environ["WATCH_PUBLIC_PORT"])
    settings = SimpleNamespace(database=data, backups=data.parent, public_port=port, control_port=port+1,
        watch_health_port=port+2, public_origin=f"http://127.0.0.1:{port}",
        secrets=SimpleNamespace(control_key=os.environ["WATCH_CONTROL_KEY"],
                                capability_key=os.environ["WATCH_CAPABILITY_KEY"]))
    await run_process(PlatformConfig(ServiceKind.WATCH_WEB, Environment.TEST, BOT), settings)


class Lab(slot.Host):
    process = None
    crash_after_ready = None
    interrupt_before_commit = None

    def __init__(self, folder: Path, port: int):
        super().__init__(dict(control=port+1, watch_health=port+2), folder / "synthetic.db", secrets.token_hex(32))
        self.port, self.cap = port, secrets.token_hex(32)
        self.slots = slot.Slots(folder / "slots", self, BOT)
        self.slots.root.mkdir()
        self.start_count = 0

    def bot(self, expected: str) -> str:
        assert expected == BOT
        return str(os.getpid())  # Stand-in only. No Discord gateway or running service is addressed.

    def start(self) -> None:
        release, drain = self.slots.launch()
        self.start_count += 1
        self.verify_gate = drain
        if release == BOT:
            command = [sys.executable, "-IB", str(Path(__file__).resolve()), "--child"]
        else:
            command = [str(self.slots.root / release / "WatchRelay")]
        env = dict(PATH="/usr/bin:/bin", WATCH_DB=str(self.database), WATCH_PUBLIC_PORT=str(self.port),
                   WATCH_CONTROL_PORT=str(self.port+1), WATCH_HEALTH_PORT=str(self.port+2), WATCH_CONTROL_KEY=self.key,
                   WATCH_CAPABILITY_KEY=self.cap, WATCH_DRAIN=str(int(drain)), WATCH_RELEASE=release,
                   WATCH_BACKUP_MARKER=str(self.database.parent / "latest.json"),
                   WATCH_ORIGIN=f"http://127.0.0.1:{self.port}")
        self.process = subprocess.Popen(command, env=env, cwd=self.database.parent, stdout=subprocess.DEVNULL,
                                        stderr=subprocess.DEVNULL)

    def stop(self) -> None:
        if self.process and self.process.poll() is None:
            self.process.terminate()
            self.process.wait(15)

    def wait(self, release: str) -> None:
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise ChildProcessError("candidate stopped")
            try:
                self.check(release)
                assert slot.signed(self.port+1, self.key, "status", {})["ready"]
                if self.verify_gate:
                    try:
                        slot.signed(self.port+1, self.key, "create", dict(
                            guild=300, user=400, issued=int(time.time()), operation=secrets.token_hex(8)))
                        raise AssertionError("creation admitted on startup")
                    except ValueError as exc:
                        assert str(exc) == "loopback probe"
                    self.verify_gate = False
                if release == self.crash_after_ready:
                    self.process.kill()
                    self.process.wait(5)
                    self.crash_after_ready = None
                    raise ChildProcessError("lost lease")
                if release == self.interrupt_before_commit:
                    self.interrupt_before_commit = None
                    raise KeyboardInterrupt()
                return
            except ChildProcessError:
                raise
            except (ValueError, OSError):
                time.sleep(.1)
        raise TimeoutError("health")

    def settled(self, release: str) -> None:
        state = self.slots.state()
        assert state["current"] == release and not self.slots.pending.exists()
        previous = self.slots.previous(state)
        names = {"active.json"}
        if previous:
            names.add(previous.name)
        if release != BOT:
            names.add(release)
        assert {p.name for p in self.slots.root.iterdir()} == names
        self.check(release)
        with contextlib.closing(sqlite3.connect(self.database)) as db:
            assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
            assert db.execute("SELECT 1 FROM music_settings WHERE guild_id=101 AND volume=0.5").fetchone() == (1,)


def exercise(folder: Path, port: int, package: Path, digest: str, legacy: bool) -> None:
    import tarfile
    lab = Lab(folder, port)
    asyncio.run(bootstrap(lab.database))
    (folder / "latest.json").write_text("{}")
    with contextlib.closing(sqlite3.connect(lab.database)) as db:
        db.executescript("INSERT INTO music_settings(guild_id,volume) VALUES (101,0.5);")
    if legacy:
        try:
            lab.start()
            lab.wait(BOT)
            pid = lab.process.pid
            try:
                lab.slots.change(BOT, package, digest)
                raise AssertionError("legacy Python unexpectedly accepted")
            except ValueError as exc:
                assert str(exc) == "loopback probe"
            lab.check(BOT)
            assert lab.process.pid == pid and not list(lab.slots.root.iterdir())
            print("legacy Python refused before stop, no transaction PASS", flush=True)
        finally:
            lab.stop()
        return
    image = folder / "image"
    image.mkdir()
    first = slot.unpack(package, digest, image)
    # Two different content identities, using the same app with and without debugging symbols.
    (image / "WatchRelay.pdb").unlink()
    second_package = folder / "second.tar.gz"
    second = slot.pack(image, second_package)
    broken = folder / "broken.tar.gz"
    (image / "WatchRelay").chmod(0o750)
    shutil.copyfile("/usr/bin/false", image / "WatchRelay")
    bad = slot.pack(image, broken)
    missing = folder / "missing.tar.gz"
    with tarfile.open(missing, "x:gz") as tar:
        tar.add(image / "WatchRelay.dll", arcname="WatchRelay.dll")
    results = {}
    slots = lab.slots

    def case(label, current, target, source=None, sha=None, failure=None):
        started = time.monotonic()
        pid = lab.process.pid
        try:
            assert slots.change(current, source, sha) == target
            assert not failure
        except (ValueError, ChildProcessError) as exc:
            assert failure and str(exc) == failure, type(exc).__name__
            assert (lab.process.pid == pid) == (failure not in {"candidate stopped", "lost lease"})
        lab.settled(target)
        results[label] = round(time.monotonic() - started, 3)
        print(label, results[label], flush=True)

    try:
        lab.start()
        lab.wait(BOT)
        def maintenance(release):
            pid = lab.process.pid
            before = set(slots.root.iterdir())
            slot.signed(port + 1, lab.key, "drain", dict(enabled=True))
            try:
                slots.change(release, second_package, second["sha256"])
                raise AssertionError("existing maintenance gate ignored")
            except ValueError as exc:
                assert str(exc) == "Watch already draining"
            assert slot.signed(port + 1, lab.key, "drain_status", {}) == {"draining": True}
            assert lab.process.pid == pid and set(slots.root.iterdir()) == before
            slot.signed(port + 1, lab.key, "drain", dict(enabled=False))
            label = "python_gate_preserved" if release == BOT else "relay_gate_preserved"
            results[label] = True
            print(label, flush=True)
        maintenance(BOT)
        case("install_from_python", BOT, first, package, digest)
        maintenance(first)
        case("python_fallback", first, BOT)
        case("restore_relay", BOT, first)
        def control(op, data):
            return slot.signed(port+1, lab.key, op, data)
        room = control("create", dict(guild=101, user=202, issued=int(time.time()), operation="synthetic"))
        payload = dict(session_id=room["session_id"])
        with contextlib.closing(sqlite3.connect(lab.database)) as db:
            db.execute("INSERT INTO watch_playlists VALUES (?,?,?,?,?)", (room["session_id"], "example", "lab", "test", 1))
            db.commit()
        case("active_room_refused", first, first, second_package, second["sha256"], "rooms or cleanup pending")
        with contextlib.closing(sqlite3.connect(lab.database)) as db:
            assert db.execute("SELECT count(*) FROM watch_playlists").fetchone() == (1,)
        control("close", payload)
        case("pending_cleanup_refused", first, first, second_package, second["sha256"], "rooms or cleanup pending")
        control("ack", payload)
        case("missing_dependency", first, first, missing, slot.digest(missing), "required dependency missing")
        case("failed_start_auto_recovery", first, first, broken, bad["sha256"], "candidate stopped")
        lab.crash_after_ready = second["release"]
        case("crash_with_live_lease", first, first, second_package, second["sha256"], "lost lease")
        lab.interrupt_before_commit = second["release"]
        try:
            slots.change(first, second_package, second["sha256"])
            raise AssertionError("interruption missing")
        except KeyboardInterrupt:
            assert slots.pending.is_file() and lab.interrupt_before_commit is None
            slots.recover()
            lab.settled(first)
            results["interruption_recovered"] = True
        case("install_second", first, second["release"], second_package, second["sha256"])
        archive = slots.previous(slots.state())
        original = archive.stat().st_size
        with archive.open("ab") as handle:
            handle.write(b"corrupt")
        pid = lab.process.pid
        try:
            slots.change(second["release"])
            raise AssertionError("corrupt archive accepted")
        except ValueError as exc:
            assert str(exc) == "recovery archive changed" and lab.process.pid == pid
            lab.check(second["release"])
            results["corrupt_archive_refused"] = True
        with archive.open("rb+") as handle:
            handle.truncate(original)
        case("previous_version", second["release"], first)
        case("repeat_second", first, second["release"], second_package, second["sha256"])
        case("repeat_previous", second["release"], first)
        original_unlink = Path.unlink
        def interrupt_at_finalize(path, *args, **kwargs):
            if path == slots.pending:
                raise InterruptedError("synthetic finalize interruption")
            return original_unlink(path, *args, **kwargs)
        try:
            with patch.object(Path, "unlink", interrupt_at_finalize):
                slots.change(first)
            raise AssertionError("missing finalization interruption")
        except InterruptedError:
            assert slots.state()["current"] == second["release"]
            pid = lab.process.pid
            slots.recover()
            assert lab.process.pid == pid
            lab.settled(second["release"])
            results["finalize_without_restart"] = True
        print(json.dumps(dict(seconds=results, starts=lab.start_count, primary=first, alternate=second["release"],
                              current_images=1, previous_archives=1)), flush=True)
    finally:
        lab.stop()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--child", action="store_true")
    parser.add_argument("--expect-legacy", action="store_true")
    parser.add_argument("--archive", type=Path)
    parser.add_argument("--sha256")
    parser.add_argument("--port", type=int, default=39871)
    args = parser.parse_args()
    if args.child:
        asyncio.run(python_server())
    else:
        assert __debug__ and os.geteuid() != 0 and args.archive and args.sha256
        with tempfile.TemporaryDirectory(prefix="watch-slot-lab-") as root:
            exercise(Path(root), args.port, args.archive, args.sha256, args.expect_legacy)
