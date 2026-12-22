"""Offline admission hook and service entry point. No deployment or service-control verbs."""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile

BINARY = "DiscordBot.Worker"
REQUIRED = {BINARY, BINARY + ".dll", BINARY + ".deps.json", BINARY + ".runtimeconfig.json",
            "libe_sqlite3.so", "libSkiaSharp.so", "libcoreclr.so", "libhostfxr.so", "libdave.so",
            "CardFonts/NotoSansKR.ttf", "CardFonts/BarlowCondensed-Bold.ttf"}
NAME = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*\.(dll|so)|DiscordBot\.Worker(\.(deps|runtimeconfig)\.json)?"
                  r"|createdump|CardFonts/[A-Za-z0-9.-]+\.(ttf|txt)")
RELEASE = re.compile(r"r-[0-9a-f]{16}-[0-9a-f]{16}")


def need(ok, reason):
    if not ok:
        raise ValueError(reason)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def unique(pairs):
    value = dict(pairs)
    need(len(value) == len(pairs), "duplicate field")
    return value


def read(path, limit=4096):
    meta = path.lstat()
    need(stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1 and 0 < meta.st_size <= limit, "receipt")
    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def inventory(root):
    need(root.is_dir() and not root.is_symlink(), "payload directory")
    result = {}
    for path in root.rglob("*"):
        name = path.relative_to(root).as_posix()
        meta = path.lstat()
        if name == "CardFonts" and stat.S_ISDIR(meta.st_mode):
            continue
        need(NAME.fullmatch(name) and stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1, "unexpected file")
        if name.endswith(".so") or name in {BINARY, "createdump"}:
            with path.open("rb") as stream:
                header = stream.read(20)
            need(header[:6] == bytes.fromhex("7f454c460201") and header[18:] == bytes.fromhex("b700"), "ARM64")
        result[name] = sha(path)
    need(REQUIRED <= result.keys(), "missing runtime")
    need(result["libdave.so"] == "9051370e90c0f6ba9cbdb4d55c43ff2a37fe7138e552043bebde0238490e48bc", "DAVE")
    return result


def fingerprint(files):
    return hashlib.sha256(json.dumps(files, sort_keys=True).encode()).hexdigest()


def independent(slots):
    need(slots.active.is_file() and not os.path.lexists(slots.pending), "Watch transaction")
    state = slots.state()
    need(state["current"] != slots.bot and slots.previous(state) is not None
         and state["previous"]["release"] != state["current"]
         and not state["previous"].get("legacy"), "independent Watch fallback required")
    return state


def attach(store, slots, commit, release, source, approved):
    """After SourceBuilder + Git blob reconciliation, before tests, snapshot and Builder.publish."""
    from discordbot.operations.adapters.filesystem import atomic_json
    before = independent(slots)
    path = store.path(release)
    need((path / ".building").is_file() and not os.path.lexists(path / "manifest.json")
         and not (path / "app").is_symlink() and (path / "app").is_dir(), "unpublished candidate required")
    record = read(path / "candidate.json", 4 * 1024**2)
    need(record["release"] == release == "r-" + commit[:16] + "-" + record["dependency_hash"][:16]
         and record["commit"] == commit and record["schema_min"] == record["schema_max"] == 5, "identity")
    files = inventory(source)
    need(fingerprint(files) == approved, "payload not approved")
    target = path / "app/worker"
    target.mkdir(mode=0o750)
    (target / "CardFonts").mkdir(mode=0o750)
    for name, digest in files.items():
        dest = target / name
        with (source / name).open("rb") as src, dest.open("xb") as out:
            shutil.copyfileobj(src, out)
            out.flush()
            os.fsync(out.fileno())
        dest.chmod(0o750 if name == BINARY else 0o640)
        relative = "app/worker/" + name
        need(relative not in record["files"], "already declared")
        record["files"][relative] = digest
    need(inventory(target) == files and independent(slots) == before, "candidate changed")
    atomic_json(path / "candidate.json", record)


def route(root, pins, credentials):
    pointer = root / "current"
    release = pointer.resolve(strict=True)
    need(pointer.is_symlink() and release.parent == root / "releases" and RELEASE.fullmatch(release.name), "pointer")
    pin = pins[release.name]
    manifest = release / "manifest.json"
    need(not os.path.lexists(release / ".building") and sha(manifest) == pin["manifest"], "manifest pin")
    record = read(manifest, 4 * 1024**2)
    need(record["release"] == release.name and record["schema_min"] == record["schema_max"] == 5, "release")
    worker = release / "app/worker"
    need(not (release / "app").is_symlink(), "app path")
    if pin["runtime"] == "csharp":
        expected = {key[11:]: value for key, value in record["files"].items() if key.startswith("app/worker/")}
        need(inventory(worker) == expected and os.access(worker / BINARY, os.X_OK), "worker changed")
        return [str(worker / BINARY), "--production"]
    need(pin["runtime"] == "python" and not os.path.lexists(worker)
         and not any(k.startswith("app/worker/") for k in record["files"]), "runtime mismatch")
    for file in (".venv/bin/python", "app/deploy/launch.py"):
        need(not (release / file).is_symlink() and sha(release / file) == record["files"][file], "legacy launch")
    return [str(release / ".venv/bin/python"), "-I", str(release / "app/deploy/launch.py"), "discord-bot",
            "--config", "/etc/discordbot/config.json", "--credentials", str(credentials)]


def lease(state):
    fd = os.open(state / "csharp.lock", os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        os.set_inheritable(fd, True)
        return fd
    except BaseException:
        os.close(fd)
        raise


def handoff(state, app, channel):
    """Only the stopped C# -> Python route may reconcile the last notification."""
    cursor = state / "csharp-operation-notice.json"
    outcome = state / "operation-result.json"
    target = state / "operation-notice.json"
    if not os.path.lexists(cursor) or not os.path.lexists(outcome):
        return
    current, result = read(cursor), read(outcome)
    need(current["version"] == 1 and current["app"] == app and current["channel"] == channel
         and re.fullmatch(r"[a-f0-9]{32}:(ok|failed|ok_cleanup_failed)", current["key"])
         and current["phase"] in ("claimed", "delivered", "rejected"), "delivery receipt")
    if current["key"] != result["id"] + ":" + result["result"]:
        return
    if os.path.lexists(target):
        previous = read(target)
        need(set(previous) == {"version", "key", "phase"} and previous["version"] == 1
             and previous["phase"] in ("claimed", "delivered", "rejected")
             and re.fullmatch(r"[a-f0-9]{32}:(ok|failed|ok_cleanup_failed)", previous["key"]), "legacy receipt")
        if previous["key"] == current["key"]:
            return
    with tempfile.NamedTemporaryFile(dir=state, delete=False) as out:
        out.write(json.dumps({k: current[k] for k in ("version", "key", "phase")}).encode())
        out.flush()
        os.fsync(out.fileno())
    os.replace(out.name, target)
    fd = os.open(state, os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def launch():
    import pwd
    credentials = Path("/run/credentials/discord-bot.service")
    state = Path("/var/lib/discordbot/state")
    need(os.geteuid() == pwd.getpwnam("discordbot").pw_uid != 0 and Path.cwd() == state.parent
         and os.environ.get("CREDENTIALS_DIRECTORY") == str(credentials)
         and state.resolve(strict=True) == state, "service context")
    path = Path("/etc/discordbot/worker-routes.json")
    need(path.stat().st_uid == 0 and not path.stat().st_mode & 0o022, "untrusted routes")
    pins = read(path)
    argv = route(Path("/opt/discordbot"), pins["releases"], credentials)
    if argv[1] == "-I":
        lease(state)
        handoff(state, pins["app"], pins["channel"])
    os.execv(argv[0], argv)


if __name__ == "__main__":
    need(sys.flags.isolated and sys.dont_write_bytecode and len(sys.argv) == 1, "isolated launcher")
    launch()
