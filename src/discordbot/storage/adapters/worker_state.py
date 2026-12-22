"""Bounded state inside the existing authenticated V2 transaction. Never execute a saved request."""
import base64
import hashlib
import json
import os
import re
from pathlib import Path
import stat


LIMITS = {
    "operation-result.json": 4096,
    "operation-notice.json": 4096,
    "guilds.json": 1024 * 1024,
    "admin-incidents.json": 512 * 1024,
    "codex/codex-alerts.json": 4 * 1024**2,
    "music_state.json": 8 * 1024**2,
    "operations-panel.json": 1024,
    "discord-music.json": 4096,
    "csharp-operation-notice.json": 4096,
    "admin-requests.json": 131072,
}


def limit(name):
    if name in LIMITS:
        return LIMITS[name]
    if re.fullmatch(r"guild-[1-9][0-9]{0,18}/music_state\.json", name):
        return LIMITS["music_state.json"]
    if re.fullmatch(r"(?:guild-[1-9][0-9]{0,18}/)?discord-music-[1-9][0-9]{0,18}\.json", name):
        return LIMITS["discord-music.json"]
    raise ValueError("unexpected state file")


def unique(pairs):
    data = dict(pairs)
    if len(pairs) != len(data):
        raise ValueError("duplicate state key")
    return data


def validate(files):
    if not files or len(files) > 4096 or sum(map(len, files.values())) > 13 * 1024**2:
        raise ValueError("invalid state size")
    for name, content in files.items():
        if len(content) > limit(name):
            raise ValueError("invalid state")
        value = json.loads(content.decode("utf8"), object_pairs_hook=unique)
        if not isinstance(value, dict):
            raise ValueError("invalid state")
        if name == "guilds.json" and (value.get("Version") != 1 or not isinstance(value.get("Servers"), list)):
            raise ValueError("invalid settings")
        if name.startswith("guild-") and name.endswith("music_state.json") and set(value) != {name[6:].split("/")[0]}:
            raise ValueError("guild mismatch")


def collect(root):
    if not root.is_dir() or root.is_symlink():
        raise ValueError("invalid state root")
    files = {}
    paths = [root / name for name in LIMITS]
    paths += list(root.glob("discord-music-*.json"))
    for folder in root.glob("guild-*"):
        if folder.is_symlink() or not folder.is_dir():
            raise ValueError("invalid guild folder")
        paths.extend(folder.glob("discord-music-*.json"))
        paths.append(folder / "music_state.json")
    for path in paths:
        if path.parent.is_symlink() or path.is_symlink():
            raise ValueError("invalid state link")
        try:
            meta = path.stat()
        except FileNotFoundError:
            continue
        if meta.st_nlink != 1 or not stat.S_ISREG(meta.st_mode):
            raise ValueError("invalid state file")
        if stat.S_ISREG(meta.st_mode):
            name = path.relative_to(root).as_posix()
            if not path.is_file() or path.stat().st_size > limit(name):
                raise ValueError("state size")
            with path.open("rb") as stream:
                files[name] = stream.read(limit(name) + 1)
            if len(files) > 4096 or sum(map(len, files.values())) > 13 * 1024**2:
                raise ValueError("invalid state size")
    validate(files)
    return files


def restore_new(root, files):
    # The caller promotes only a fully verified private staging directory, never a live path.
    validate(files)
    root.mkdir(mode=0o700, exist_ok=False)
    for name, content in files.items():
        path = root / name
        path.parent.mkdir(mode=0o700, exist_ok=True)
        with os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
    if collect(root) != files:
        raise ValueError("state mismatch")


PREFIX = b"BEGIN TRANSACTION;\n"
TAG = b"-- DiscordBot-State-V1 "


def capture(database):
    if database.name != "bot_database.db" or database.parent.name != "data":
        return None
    root = database.parent.parent / "state"
    try:
        (root / "csharp.lock").lstat()
    except FileNotFoundError:
        # Legacy hosts have no worker lock. Never silently downgrade a configured host.
        for name in ("guilds.json", "admin-requests.json", "csharp-operation-notice.json"):
            try:
                (root / name).lstat()
            except FileNotFoundError:
                continue
            raise ValueError("worker marker missing")
        return None
    return collect(root)


def include(sql, files):
    if not sql.startswith(PREFIX):
        raise ValueError("V2 transaction required")
    validate(files)
    rows = {name: base64.b64encode(content).decode("ascii") for name, content in files.items()}
    record = dict(database=hashlib.sha256(sql).hexdigest(), files=rows)
    # Exactly one comment in a fixed position. Member data never becomes SQL syntax.
    line = base64.b64encode(json.dumps(record, separators=(",", ":")).encode("ascii"))
    return PREFIX + TAG + line + b"\n" + sql[len(PREFIX):]


def extract(sql):
    if not sql.startswith(PREFIX + TAG):
        raise ValueError("no authenticated worker state")
    line, rest = sql[len(PREFIX + TAG):].split(b"\n", 1)
    if len(line) > 26 * 1024**2:
        raise ValueError("invalid archive size")
    record = json.loads(base64.b64decode(line, validate=True), object_pairs_hook=unique)
    if set(record) != {"database", "files"} or record["database"] != hashlib.sha256(PREFIX + rest).hexdigest():
        raise ValueError("different database")
    files = {name: base64.b64decode(data, validate=True) for name, data in record["files"].items()}
    validate(files)
    return files


async def restore_pair(recovery, candidate, root: Path, request):
    from discordbot.storage.adapters.backup_codec import decode
    maximum = recovery._db.config.max_backup_bytes
    if candidate.path.is_symlink() or candidate.path.stat().st_size > maximum:
        raise ValueError("invalid artifact")
    with candidate.path.open("rb") as stream:
        payload = stream.read(maximum + 1)
    sql, legacy = decode(payload, candidate.key, maximum)
    if legacy:
        raise ValueError("V2 required")
    files = extract(sql.encode("utf8"))
    root.mkdir(mode=0o700, exist_ok=False)
    # Restore from the same private bytes, even if the caller replaces the download.
    local = root / "source.enc"
    with local.open("xb") as stream:
        stream.write(payload)
    report = await recovery.restore_copy(type(candidate)(local, candidate.key), root / "bot_database.db", request)
    if report.migration_version != 5:
        raise ValueError("schema 5 required")
    restore_new(root / "state", files)
    return report
