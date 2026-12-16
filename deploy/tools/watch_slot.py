"""Watch-only ARM64 slots. Read the runbook before installing outside the paired tree."""
from __future__ import annotations

import argparse
from contextlib import closing, contextmanager, ExitStack
import hashlib
import hmac
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import subprocess
import sys
import tarfile
import tempfile
import time
from uuid import uuid4

HOME = Path("/opt/watch-relay")
BOT = Path("/opt/discordbot/current")
UNIT = "watch-web.service"
BOT_ID = r"r-[a-f0-9]{16}-[a-f0-9]{16}"
RELAY_ID = r"watch-[a-f0-9]{64}"
REQUIRED = {"WatchRelay", "WatchRelay.dll", "WatchRelay.deps.json", "WatchRelay.runtimeconfig.json",
            "libhostfxr.so", "libcoreclr.so", "libe_sqlite3.so", "Microsoft.Data.Sqlite.dll"}
NAME = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*\.(?:dll|so|pdb)|WatchRelay|createdump|global\.json|"
                  r"WatchRelay\.(?:deps|runtimeconfig|staticwebassets\.endpoints)\.json")


def require(ok: object, reason: str) -> None:
    if not ok:
        raise ValueError(reason)


def digest(file: Path) -> str:
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def inventory(folder: Path) -> str:
    require(folder.is_dir() and not folder.is_symlink(), "release directory")
    files = {}
    for path in sorted(folder.iterdir()):
        meta = path.lstat()
        require(NAME.fullmatch(path.name) and stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1, "unexpected file")
        files[path.name] = digest(path)
    require(REQUIRED <= files.keys(), "required dependency missing")
    return "watch-" + hashlib.sha256(json.dumps(files, sort_keys=True).encode()).hexdigest()


def pack(folder: Path, output: Path) -> dict:
    release = inventory(folder)
    with tarfile.open(output, "x:gz", compresslevel=2) as tar:
        for path in sorted(folder.iterdir()):
            tar.add(path, arcname=path.name, recursive=False)
    return dict(release=release, sha256=digest(output))


def unpack(source: Path, sha256: str, folder: Path) -> str:
    require(not source.is_symlink() and source.is_file(), "archive")
    total = 0
    with source.open("rb") as stream:
        require(hashlib.file_digest(stream, "sha256").hexdigest() == sha256, "archive digest")
        stream.seek(0)
        with tarfile.open(fileobj=stream, mode="r:gz") as tar:
            for index, member in enumerate(tar):
                total += member.size
                require(NAME.fullmatch(member.name) and member.isreg() and not member.issparse()
                        and member.size >= 0 and index < 1024 and total <= 512 * 1024**2, "archive entry")
                target = folder / member.name
                with tar.extractfile(member) as src, target.open("xb") as dst:
                    shutil.copyfileobj(src, dst)
                    os.fsync(dst.fileno())
                target.chmod(0o550 if member.name in {"WatchRelay", "createdump"} else 0o440)
    return inventory(folder)


def sync(path: Path) -> None:
    fd = os.open(path, os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def publish(path: Path, value: dict) -> None:
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        stream.write(json.dumps(value, sort_keys=True).encode())
        os.fchmod(stream.fileno(), 0o640)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(stream.name, path)
    sync(path.parent)


def read(path: Path) -> dict:
    require(not path.is_symlink() and path.stat().st_size <= 8192, "receipt")
    return json.loads(path.read_bytes())


def verify_legacy(bot: Path) -> None:
    # Only this reviewed writer checks ownership inside every BEGIN IMMEDIATE,
    # including heartbeat and create. Never infer this from a failed HTTP call.
    for relative, checksum in {
        "watch/adapters/writer.py": "e60c11d6a6ebea109a915fd86a56dfcfafd93a177e9357341ba62bf36ea65012",
        "storage/adapters/execution.py": "e326eda212f91724705fcfbd36218ab4e1b179ca758b9afa4d8f4b44ee739f1e",
        "watch/application/service.py": "69214630d081a0713a37be0d15ea4adc5ae8304813a76daeef6bcfe3a80bcf46",
    }.items():
        # Compare Git LF bytes, including when the staged Windows archive uses CRLF.
        source = bot / "app/src/discordbot" / relative
        require(source.is_file() and not source.is_symlink() and source.stat().st_size <= 128 * 1024,
                "invalid legacy source")
        payload = source.read_bytes().replace(b"\r\n", b"\n")
        require(hashlib.sha256(payload).hexdigest() == checksum, "unreviewed legacy writer")


def vacant(db: sqlite3.Connection) -> None:
    require(db.execute("SELECT count(*) FROM v2_migrations WHERE state='applied'").fetchone() == (5,), "schema")
    for table in ("watch_sessions", "watch_playlists", "v2_watch_intents WHERE closed=0 OR cleaned=0"):
        require(not db.execute("SELECT 1 FROM " + table + " LIMIT 1").fetchone(), "rooms or cleanup pending")


@contextmanager
def connection(database: Path, mode: str):
    # The single-threaded controller must never create root-owned WAL sidecars.
    root = hasattr(os, "geteuid") and os.geteuid() == 0
    if root:
        import pwd
        uid = pwd.getpwnam("discordbot").pw_uid
        require(database.resolve(strict=True) == database and database.stat().st_uid == uid, "database owner")
        os.seteuid(uid)
    try:
        with closing(sqlite3.connect(database.as_uri() + "?mode=" + mode, uri=True, timeout=2)) as db:
            yield db
    finally:
        if root:
            os.seteuid(0)


def fence_legacy(database: Path) -> None:
    # Same value as SqliteWatchWriter.release. Hold no DB lock during service control.
    with connection(database, "rw") as db:
        db.execute("BEGIN IMMEDIATE")
        vacant(db)
        changed = db.execute("UPDATE v2_watch_owner SET lease=0 WHERE id=1 AND lease>?", (time.time(),))
        require(changed.rowcount == 1, "legacy owner not live")
        db.commit()


def live_owner(database: Path) -> bool:
    with connection(database, "ro") as db:
        return bool(db.execute("SELECT 1 FROM v2_watch_owner WHERE lease>?", (time.time(),)).fetchone())


def empty_rooms(database: Path, *, stopped: bool) -> None:
    with connection(database, "ro") as db:
        db.execute("BEGIN")
        vacant(db)
        if stopped:
            require(not db.execute("SELECT 1 FROM v2_watch_owner WHERE lease>?", (time.time(),)).fetchone(), "live owner")


def owner_released(database: Path) -> None:
    # A failed process can leave one unrenewed lease. Never steal a live writer.
    deadline = time.monotonic() + 11
    while True:
        try:
            empty_rooms(database, stopped=True)
            return
        except ValueError as exc:
            if str(exc) != "live owner" or time.monotonic() >= deadline:
                raise
            time.sleep(.25)


def request(port: int, path: str, body: bytes | None = None, headers: dict | None = None) -> bytes:
    with closing(HTTPConnection("127.0.0.1", port, timeout=2)) as conn:
        conn.request("POST" if body else "GET", path, body, headers or {})
        response = conn.getresponse()
        raw = response.read(65537)
        require(response.status == 200 and len(raw) <= 65536, "loopback probe")
        return raw


def signed(port: int, key: str, op: str, data: dict) -> dict:
    path = "/internal/watch/" + op
    stamp, nonce, correlation = str(int(time.time())), uuid4().hex, uuid4().hex
    raw = json.dumps(dict(correlation=correlation, data=data), separators=(",", ":")).encode()
    message = f"POST\n{path}\n{stamp}\n{nonce}\n".encode() + raw
    headers = {"X-Watch-Time": stamp, "X-Watch-Nonce": nonce, "Content-Type": "application/json",
               "X-Watch-Signature": hmac.digest(key.encode(), message, "sha256").hex()}
    row = json.loads(request(port, path, raw, headers))
    require(row["correlation"] == correlation, "correlation")
    return row["data"]


def health(port: int, service: str, release: str) -> None:
    for flag in ("live", "ready"):
        row = json.loads(request(port, "/health/" + flag))
        require(row.get(flag) is True and row.get("service") == service and row.get("release") == release, "identity")


class Host:
    def __init__(self, ports: dict, database: Path, key: str):
        self.ports, self.database, self.key = ports, database, key

    @staticmethod
    def system(*args: str) -> str:
        return subprocess.check_output(["/usr/bin/systemctl", *args], timeout=120, text=True,
                                       stderr=subprocess.DEVNULL).strip()

    def bot(self, expected: str) -> str:
        require(BOT.resolve(strict=True) == BOT.parent / "releases" / expected, "Bot changed")
        health(self.ports["discord_health"], "discord-bot", expected)
        pid = self.system("show", "discord-bot.service", "-p", "MainPID", "--value")
        require(int(pid) > 1, "Bot absent")
        return pid

    def stop(self) -> None:
        if self.system("show", UNIT, "-p", "ActiveState", "--value") != "inactive":
            self.system("stop", UNIT)
        require(self.system("show", UNIT, "-p", "MainPID", "--value") == "0" and
                self.system("show", UNIT, "-p", "ActiveState", "--value") == "inactive", "Watch stop")

    def start(self) -> None:
        self.system("start", UNIT)

    def check(self, release: str) -> None:
        port = self.ports["watch_health"]
        health(port, "watch-web", release)
        if "public" in self.ports:
            require(json.loads(request(self.ports["public"], "/health/ready")) == {"ready": True}, "public readiness")
        gauges = request(port, "/metrics").decode()
        for name in ("watch_sessions", "watch_clients", "backup_age_seconds", "watch_diagnostic_pending"):
            require(re.search("^" + name + " ", gauges, re.M), "metrics")
        # status consumes Discord diagnostics. Ask only for outstanding cleanup.
        signed(self.ports["control"], self.key, "cleanup", {})
        if release.startswith("r-"):
            return
        require(re.search(r"^process_ready 1$", gauges, re.M), "not ready")

    def gate(self, release: str, enabled: bool) -> None:
        result = signed(self.ports["control"], self.key, "drain", {"enabled": enabled})
        require(result["draining"] is enabled, "drain")
        if enabled:
            require(result["rooms"] == result["cleanup"] == 0, "pending rooms")
            empty_rooms(self.database, stopped=False)

    def wait(self, release: str) -> None:
        deadline = time.monotonic() + 60
        pid = self.system("show", UNIT, "-p", "MainPID", "--value")
        if pid == "0":
            self.start()
            pid = self.system("show", UNIT, "-p", "MainPID", "--value")
        while True:
            require(pid != "0" and self.system("show", UNIT, "-p", "MainPID", "--value") == pid,
                    "Watch exited during readiness")
            try:
                self.check(release)
                return
            except (ValueError, OSError):
                if time.monotonic() >= deadline:
                    raise
                time.sleep(.2)


class Slots:
    def __init__(self, root: Path, host: Host | None, bot: str):
        require(re.fullmatch(BOT_ID, bot), "Bot identity")
        self.root, self.host, self.bot = root, host, bot
        self.active, self.pending = root / "active.json", root / "pending.json"

    def state(self) -> dict:
        state = read(self.active) if self.active.exists() else dict(current=self.bot, previous=None)
        current = state["current"]
        require(current == self.bot or re.fullmatch(RELAY_ID, current), "current identity")
        if current != self.bot:
            require(inventory(self.root / current) == current, "installed files changed")
        return state

    def previous(self, state: dict, *, retired: bool = False) -> Path | None:
        row = state["previous"]
        if row is None or row["release"] == self.bot:
            return None
        require(re.fullmatch(RELAY_ID, row["release"]), "previous identity")
        path = self.root / (row["release"] + ".tar.gz")
        if retired and not os.path.lexists(path):
            return None
        require(not path.is_symlink() and digest(path) == row["sha256"], "recovery archive changed")
        return path

    def launch(self) -> tuple[str, bool]:
        if self.pending.exists():
            item = read(self.pending)
            require(item["bot"] == self.bot, "Bot changed")
            require(item["phase"] in ("preparing", "switching", "returning", "restoring"), "unknown phase")
            release = item["after" if item["phase"] in ("switching", "returning") else "before"]["current"]
            if item.get("legacy") and release == self.bot:
                require(item["phase"] in ("returning", "restoring"), "legacy admission fenced")
                return release, False
            return release, True
        require(self.active.exists() or not any(
            re.fullmatch(RELAY_ID + r"(?:\.tar\.gz)?", path.name) for path in self.root.iterdir()
        ), "Watch receipt missing")
        return self.state()["current"], False

    def recover(self) -> None:
        tx = read(self.pending)
        state = self.state()
        require(tx["bot"] == self.bot and state in (tx["before"], tx["after"]), "unknown transaction")
        self.previous(state)
        legacy = tx.get("legacy", False)
        if legacy:
            verify_legacy(BOT)
        restoring = state == tx["before"] and tx["phase"] in ("switching", "returning")
        if (legacy and state["current"] == self.bot and tx["phase"] == "preparing"
                and not live_owner(self.host.database)):
            # The first operator may have died between SQLite commit and receipt update.
            restoring = True
        if restoring and legacy and tx["phase"] == "returning":
            # The original Python can accept immediately. Do not stop a live
            # rollback owner after interruption or discard its new admissions.
            if self.host.system("show", UNIT, "-p", "MainPID", "--value") != "0":
                self.host.wait(self.bot)
                self.host.bot(self.bot)
                state = tx["after"]
                publish(self.active, state)
                restoring = False
        if restoring:
            # Any unexpected room must block automatic rollback.
            empty_rooms(self.host.database, stopped=False)
            self.host.stop()
            owner_released(self.host.database)
            tx["phase"] = "restoring"
            publish(self.pending, tx)
            self.host.start()
        self.host.wait(state["current"])
        self.host.bot(self.bot)
        if not (legacy and state["current"] == self.bot):
            self.host.gate(state["current"], False)
        retired = tx["after"] if state == tx["before"] else tx["before"]
        require(retired["current"] == self.bot or re.fullmatch(RELAY_ID, retired["current"]), "retired identity")
        require(retired["current"] != state["current"], "overlapping release")
        image = self.root / retired["current"]
        if retired["current"] != self.bot and image.exists():
            require(inventory(image) == retired["current"], "retired image changed")
            shutil.rmtree(image)
        archive = self.previous(retired, retired=True)
        if archive:
            archive.unlink()
        if "stage" in tx:
            name = tx["stage"]
            require(re.fullmatch(r"stage-[a-z0-9_]{8}", name), "invalid staging path")
            stage = self.root / name
            if stage.exists():
                require(stage.is_dir() and not stage.is_symlink(), "invalid staging directory")
                shutil.rmtree(stage)
        self.pending.unlink()
        sync(self.root)

    def change(self, expected: str, package: Path | None = None, sha256: str | None = None,
               *, bootstrap: bool = False) -> str:
        require(not self.pending.exists(), "reconcile pending transaction first")
        state = self.state()
        current = state["current"]
        require(current == expected, "Watch changed")
        legacy = bootstrap or bool(state.get("previous") and state["previous"].get("legacy") and package is None)
        if bootstrap:
            require(current == self.bot and package is not None, "bootstrap from Python only")
        if legacy:
            verify_legacy(BOT)
        old_archive = self.previous(state)
        pid = self.host.bot(self.bot)
        self.host.check(current)
        empty_rooms(self.host.database, stopped=False)
        # A legacy endpoint or an existing maintenance gate must not be disturbed.
        def require_open() -> None:
            if bootstrap:
                require(live_owner(self.host.database), "legacy owner not live")
                return
            status = signed(self.host.ports["control"], self.host.key, "drain_status", {})
            require(status.get("draining") is False, "Watch already draining")
        require_open()
        with tempfile.TemporaryDirectory(dir=self.root, prefix="stage-") as temp:
            stage = Path(temp)
            if package is None:
                require(state["previous"], "no predecessor")
                package = old_archive
                sha256 = state["previous"].get("sha256")
            target = self.bot
            if package:
                candidate = stage / "candidate"
                candidate.mkdir()
                target = unpack(package, sha256, candidate)
                # Keep the inherited setgid bit until all files have their service group.
                candidate.chmod(0o750)
                require(package != old_archive or target == state["previous"]["release"], "previous contents")
                sync(candidate)
            require(current != target, "unchanged")
            previous = dict(release=current)
            if bootstrap:
                previous["legacy"] = True
            if current != self.bot:
                archive = stage / "previous.tar.gz"
                previous = pack(self.root / current, archive)
                archive.chmod(0o640)
                sync(archive)
                restored = stage / "restore"
                restored.mkdir()
                require(previous["release"] == current == unpack(archive, previous["sha256"], restored), "restore")
            after = dict(current=target, previous=previous)
            self.host.check(current)
            require_open()
            slot = self.root / (current + ".tar.gz")
            require(not os.path.lexists(self.root / target) and not os.path.lexists(slot), "unexpected slot")
            tx = dict(bot=self.bot, before=state, after=after, phase="preparing", legacy=legacy, stage=stage.name)
            publish(self.pending, tx)
            try:
                if target != self.bot:
                    candidate.rename(self.root / target)
                if current != self.bot:
                    archive.rename(slot)
                if bootstrap:
                    fence_legacy(self.host.database)
                else:
                    self.host.gate(current, True)
                require(self.host.bot(self.bot) == pid, "Bot restarted")
                tx["phase"] = "switching"
                publish(self.pending, tx)
                self.host.stop()
                owner_released(self.host.database)
                if legacy and target == self.bot:
                    tx["phase"] = "returning"
                    publish(self.pending, tx)
                self.host.start()
                self.host.wait(target)
                if not (legacy and target == self.bot):
                    self.host.gate(target, True)
                require(self.host.bot(self.bot) == pid, "Bot restarted")
                publish(self.active, after)
            except Exception:
                self.recover()
                raise
            self.recover()
            return target


def launch(credentials: Path, config: Path) -> None:
    require(os.geteuid() != 0, "Watch must not run as root")
    bot = BOT.resolve(strict=True)
    sys.path.insert(0, str(bot / "app/src"))
    from discordbot.operations.adapters.configuration import load_settings
    settings = load_settings(config, credentials, "watch-web")
    release, draining = Slots(HOME, None, bot.name).launch()
    if release == bot.name:
        owner_released(settings.database)
        os.environ["WATCH_DRAIN"] = str(int(draining))
        python = str(bot / ".venv/bin/python")
        os.execv(python, [python, "-IB", str(bot / "app/deploy/launch.py"), "watch-web",
                         "--config", str(config), "--credentials", str(credentials)])
    require(re.fullmatch(RELAY_ID, release) and inventory(HOME / release) == release, "invalid image")
    binary = str(HOME / release / "WatchRelay")
    os.execve(binary, [binary], dict(PATH="/usr/bin:/bin", WATCH_DB=str(settings.database),
              WATCH_CONTROL_KEY=settings.secrets.control_key, WATCH_CAPABILITY_KEY=settings.secrets.capability_key,
              WATCH_BACKUP_MARKER=str(settings.backups / "latest.json"), WATCH_ORIGIN=settings.public_origin,
              WATCH_RELEASE=release, WATCH_DRAIN=str(int(draining)), WATCH_PUBLIC_PORT=str(settings.public_port),
              WATCH_CONTROL_PORT=str(settings.control_port), WATCH_HEALTH_PORT=str(settings.watch_health_port)))


class ControlCredentialError(Exception):
    """Only fixed diagnostics may be printed by the privileged operator."""


def control_key() -> str:
    root = os.environ.get("CREDENTIALS_DIRECTORY")
    if not root or not Path(root).is_absolute():
        raise ControlCredentialError("credential directory missing")
    try:
        key = (Path(root) / "control_key").read_text(encoding="utf-8").strip()
    except FileNotFoundError:
        raise ControlCredentialError("control credential missing") from None
    except (OSError, UnicodeError):
        raise ControlCredentialError("control credential unreadable") from None
    if len(key) < 32:
        raise ControlCredentialError("control credential invalid")
    return key


def main() -> None:
    parser = argparse.ArgumentParser()
    actions = parser.add_subparsers(dest="action", required=True)
    build = actions.add_parser("pack")
    build.add_argument("folder", type=Path)
    build.add_argument("archive", type=Path)
    actions.add_parser("launch")
    actions.add_parser("reconcile")
    for action in ("bootstrap", "install", "rollback", "recover"):
        operation = actions.add_parser(action)
        operation.add_argument("--bot", required=True)
        if action != "recover":
            operation.add_argument("--current", required=True)
            operation.add_argument("--verified-marker-sha256", required=True)
        if action in ("bootstrap", "install"):
            operation.add_argument("--archive", required=True, type=Path)
            operation.add_argument("--sha256", required=True)
    args = parser.parse_args()
    if args.action == "pack":
        print(json.dumps(pack(args.folder, args.archive)))
        return
    cfg = Path("/etc/discordbot/config.json")
    if args.action == "launch":
        launch(Path(os.environ["CREDENTIALS_DIRECTORY"]), cfg)
        return
    import fcntl
    require(os.geteuid() == 0 and HOME.resolve(strict=True) == HOME and HOME.stat().st_uid == 0
            and stat.S_IMODE(HOME.stat().st_mode) == 0o2750, "unsafe operator root")
    os.umask(0o027)
    with ExitStack() as stack:
        for path in ("/opt/discordbot-approved-promotions/controller.lock", "/var/lib/discordbot/operations.lock"):
            stream = stack.enter_context(os.fdopen(os.open(path, os.O_RDWR | os.O_NOFOLLOW), "r+b"))
            meta = os.fstat(stream.fileno())
            require(stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1, "lock metadata")
            fcntl.flock(stream, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if args.action == "reconcile":
            # The systemd condition is only a fast path. Recheck under both locks.
            pending = HOME / "pending.json"
            try:
                pending.lstat()
            except FileNotFoundError:
                return
            args.bot = read(pending)["bot"]
        key = control_key()
        values = json.loads(cfg.read_bytes())
        host = Host(values["ports"], Path(values["paths"]["database"]), key)
        slots = Slots(HOME, host, args.bot)
        host.bot(args.bot)
        require(str(HOME / "watch_slot.py") in host.system("show", UNIT, "-p", "ExecStart", "--value"),
                "independent launcher absent")
        subprocess.run(["/usr/bin/python3", "-IB", "/opt/pi-rollback/discordbot-watch/promote_approved_fix.py",
                        "verify-entry"], timeout=30, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if args.action in ("recover", "reconcile"):
            slots.recover()
        else:
            for unit in ("discordbot-backup", "discordbot-update", "discordbot-manual"):
                require(host.system("show", unit + ".service", "-p", "ActiveState", "--value") == "inactive",
                        "operation in progress")
            status = subprocess.run(["/usr/bin/python3", "-IB", "/etc/discordbot/approved-timers.py", "--check-inbox"],
                                    timeout=10, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            require(status.returncode == 1, "pending or unreadable manual request")
            marker = Path(values["paths"]["backups"]) / "latest.json"
            require(not marker.is_symlink() and digest(marker) == args.verified_marker_sha256
                    and 0 <= time.time() - marker.stat().st_mtime < 21600, "backup marker")
            slots.change(args.current, getattr(args, "archive", None), getattr(args, "sha256", None),
                         bootstrap=args.action == "bootstrap")
        print(json.dumps(slots.state()))


if __name__ == "__main__":
    try:
        main()
    except ControlCredentialError as exc:
        sys.exit("Watch operator failed: " + str(exc))
    except BlockingIOError:
        sys.exit("Watch operator failed: lock busy")
    except Exception as exc:
        # Credential, path, HTTP body and database errors must not enter the journal.
        sys.exit("Watch operator failed: " + type(exc).__name__)
