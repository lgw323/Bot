"""Encrypted stopped-Host state, paired with an independently verified V2 SQL backup."""
import base64
import hashlib
import os
import re
import json
from pathlib import Path
import subprocess
import sys
from types import ModuleType
import tempfile

from cryptography.fernet import Fernet, InvalidToken

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path.insert(0, str(ROOT / "src"))
from discordbot.storage.adapters.worker_state import LIMITS, collect, restore_new, validate, include, extract, unique


def seal(files, key, database):
    validate(files)
    rows = {name: base64.b64encode(data).decode("ascii") for name, data in files.items()}
    if not database.startswith(b"DISCORDBOT_BACKUP_V2\n"):
        raise ValueError("expected verified V2 database")
    data = dict(version=2, files=rows, database=hashlib.sha256(database).hexdigest())
    payload = Fernet(key).encrypt(json.dumps(data).encode("utf8"))
    if len(payload) > 24 * 1024**2:
        raise ValueError("state archive too large")
    return payload


def open_state(payload, key, database):
    if len(payload) > 24 * 1024**2:
        raise ValueError("state archive too large")
    data = json.loads(Fernet(key).decrypt(payload), object_pairs_hook=unique)
    if (data.get("version") != 2 or set(data) != {"version", "files", "database"}
            or data["database"] != hashlib.sha256(database).hexdigest()):
        raise ValueError("unexpected version")
    files = {name: base64.b64decode(value, validate=True) for name, value in data["files"].items()}
    validate(files)
    return files


def local_roundtrip(folder: Path, cipher: bytes, name: str) -> bytes:
    """Exercise a local Git object write/read with no configured remote or credentials."""
    env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_ALLOW_PROTOCOL="file")

    def git(*args: str, data: bytes | None = None) -> bytes:
        return subprocess.check_output(["git", *args], input=data, cwd=folder, env=env, timeout=10)

    git("init", "--bare", "--template=", "--quiet", ".")
    blob = git("hash-object", "-w", "--stdin", data=cipher).strip().decode("ascii")
    tree = git("mktree", data=f"100644 blob {blob}\t{name}\n".encode()).strip().decode("ascii")
    return git("cat-file", "blob", f"{tree}:{name}")


def drill():
    if not __debug__ or not sys.flags.isolated:
        raise RuntimeError("use python3 -IB")
    if len(sys.argv) > 2:
        raise SystemExit("usage: verify_stopped_state.py [personal-services-standards]")
    if len(sys.argv) == 2:
        tests = Path(sys.argv[1]).resolve(strict=True) / "tests"
        if not (tests / "test_backup_config.py").is_file():
            raise SystemExit("supply the path to personal-services-standards")
        sys.path.insert(0, str(tests))
        from test_backup_config import roundtrip
    else:
        roundtrip = local_roundtrip
    inputs = {
        "guilds.json": b'{"Version":1,"Management":8,"Servers":[{"Guild":7,"Approved":true}]}',
        "admin-incidents.json": b'{"Version":1,"App":9,"Channel":8,"Rows":[]}',
        "codex/codex-alerts.json": b'{"Version":1,"Destination":"3/8/2","Cases":[]}',
        "music_state.json": '{"7":{"elapsed_seconds":12,"queue":[]}}'.encode(),
        "operations-panel.json": b'{"message":1}',
        "discord-music.json": b'{"Command":2,"Message":3,"Pending":false}',
    }
    inputs["csharp-operation-notice.json"] = b'{"version":1,"key":"synthetic","phase":"claimed","at":"2026-12-21T00:00:00Z","app":9,"channel":8}'
    inputs["admin-requests.json"] = b'{"4":1}'
    inputs["operation-notice.json"] = b'{"version":1,"key":"synthetic","phase":"claimed"}'
    inputs["operation-result.json"] = b'{"version":1,"id":"synthetic","result":"ok"}'
    sql = b"BEGIN TRANSACTION;\nCOMMIT;\n"
    assert extract(include(sql, inputs)) == inputs
    import sqlite3
    # Load the reviewed private reader, never a same-named module on sys.path.
    reader = HERE / ".artifacts/recovery-tools/recovery.py"
    source = reader.read_bytes()
    if hashlib.sha256(source).hexdigest() != "2b2f658bc9ab1f234cc842c67c6332f7480faf3d73c6f259fb0647900cc073e7":
        raise ValueError("unreviewed recovery reader")
    kit = ModuleType("recovery")
    exec(compile(source, str(reader), "exec"), kit.__dict__)
    schema = "".join(f"CREATE TABLE {name}(id INTEGER);\n" for name in
                     ("users", "music_settings", "music_play_counts", "watch_sessions", "watch_playlists"))
    schema += "CREATE TABLE favorites(user_id INTEGER,url TEXT,title TEXT,PRIMARY KEY(user_id,url));\n"
    schema += "INSERT INTO favorites(rowid,user_id,url,title) VALUES(1152921504606846977,1,'fixture','test');\n"
    schema += "CREATE TABLE v2_migrations(version INTEGER,state TEXT);\n"
    schema += "".join(f"INSERT INTO v2_migrations VALUES({i},'applied');\n" for i in range(1, 6))
    legacy = sql.replace(b"COMMIT;", schema.encode() + b"COMMIT;")
    paired = include(legacy, inputs)
    assert kit.bot_state(legacy) is None and kit.bot_state(paired) == inputs
    for raw in (legacy, paired):
        db = sqlite3.connect(":memory:")
        try:
            db.deserialize(kit.check("discordbot", raw))
            assert db.execute("SELECT rowid FROM favorites").fetchall() == [(1152921504606846977,)]
        finally:
            db.close()
    with tempfile.TemporaryDirectory() as stage:
        kit.save_state(Path(stage), kit.bot_state(paired))
        assert collect(Path(stage) / "state") == inputs
    for invalid in (paired + b" ", paired.replace(b"State-V1", b"State-V2"),
                    include(legacy.replace(b"5,'applied'", b"6,'applied'"), inputs)):
        try:
            kit.check("discordbot", invalid)
        except ValueError:
            continue
        raise AssertionError("recovery kit accepted invalid state or schema")
    try:
        extract(include(sql, inputs) + b" ")
    except ValueError:
        pass
    else:
        raise AssertionError("mismatched transaction")
    assert set(inputs) == set(LIMITS)
    key = Fernet.generate_key()
    inputs["guild-9/music_state.json"] = b'{"9":{"queue":[]}}'
    inputs["guild-10/discord-music-101.json"] = b'{"Command":2,"Message":4,"Pending":false}'
    database = b"DISCORDBOT_BACKUP_V2\n" + Fernet(key).encrypt(b"BEGIN TRANSACTION;COMMIT;")
    cipher = seal(inputs, key, database)
    with tempfile.TemporaryDirectory() as tmp:
        downloaded = roundtrip(Path(tmp), cipher, "stopped-state.enc")
        assert downloaded == cipher and open_state(downloaded, key, database) == inputs
        restore_new(Path(tmp) / "state", inputs)
        try:
            open_state(downloaded, key, database + b"x")
        except ValueError:
            pass
        else:
            raise AssertionError("mismatched database accepted")
    for payload, trial_key in ((cipher[:-8], key), (cipher, Fernet.generate_key())):
        try:
            open_state(payload, trial_key, database)
        except InvalidToken:
            continue
        raise AssertionError("bad archive accepted")
    for files in ({"guild-9/music_state.json": b'{"8":{}}'}, {"../other": b'{}'}, {"music_state.json": b'{'}, {"operations-panel.json": b' ' * 1024 + b'{}'}):
        try:
            seal(files, key, database)
        except ValueError:
            continue
        raise AssertionError("invalid input accepted")
    print("PASS isolated stopped-state roundtrip, size, path, damage and key checks")


if __name__ == "__main__":
    drill()
