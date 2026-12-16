"""Offline Watch-only deployment checks. All files and service observations are synthetic."""
import json
from pathlib import Path
import sqlite3
import sys
import tarfile

import pytest

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "deploy/tools"), str(ROOT / "src")]
import watch_slot as slot
from discordbot.operations.adapters.watch_deployment import BotServices
from discordbot.platform.errors import ConflictError, ExternalTemporaryError

PYTHON = "r-" + "0" * 16 + "-" + "1" * 16


def test_only_pack_code(tmp_path):
    folder = tmp_path / "app"
    folder.mkdir()
    for name in slot.REQUIRED:
        (folder / name).write_bytes(b"lab")
    release = slot.inventory(folder)
    for name in ("synthetic.db", ".env", "backup.sql", "credentials", "config.json", "asset.key"):
        file = folder / name
        file.write_bytes(b"test")
        with pytest.raises(ValueError):
            slot.inventory(folder)
        file.unlink()
    archive = tmp_path / "package.tar.gz"
    receipt = slot.pack(folder, archive)
    assert receipt["release"] == release
    with pytest.raises(ValueError, match="archive digest"):
        slot.unpack(archive, "0" * 64, tmp_path)
    destination = tmp_path / "stage"
    destination.mkdir()
    assert slot.unpack(archive, receipt["sha256"], destination) == release


@pytest.mark.parametrize("name", ["../WatchRelay", "/WatchRelay", "config.json", "folder/WatchRelay"])
def test_archive_rejects_unsafe_members(tmp_path, name):
    archive = tmp_path / "test.tar.gz"
    with tarfile.open(archive, "x:gz") as tar:
        tar.addfile(tarfile.TarInfo(name))
    with pytest.raises(ValueError, match="archive entry"):
        slot.unpack(archive, slot.digest(archive), tmp_path)


def test_bot_only_and_fallback_lock(tmp_path, monkeypatch):
    run = []
    class Runner:
        def run(self, args, *_):
            run.append(args)
        def read(self, args, *_):
            assert args[2] == "discord-bot"
            return "inactive" if "ActiveState" in args[3] else "success"
    service = BotServices(Runner(), tmp_path / "discordbot", (10001, 10002))
    assert service.names == ("discord-bot", "watch-web")
    folder = service.slots
    folder.mkdir()
    current = "watch-" + "2" * 64
    def state(previous):
        (folder / "active.json").write_text(json.dumps(dict(current=current, previous=dict(release=previous))))
    state(PYTHON)
    for operation in (service.stop, service.stop_for_rollback):
        with pytest.raises(ConflictError):
            operation()
    assert not run
    state("watch-" + "3" * 64)
    def probe(idx, path):
        return {path.split("/")[-1]: True, "release": current if idx else "next-bot",
                "service": "watch-web" if idx else "discord-bot"}
    monkeypatch.setattr(service, "probe", probe)
    service.stop()
    service.start()
    service.smoke("next-bot")
    assert run == [["systemctl", cmd, "discord-bot"] for cmd in ("stop", "start")]
    monkeypatch.setattr(service, "probe", lambda *_: {})
    with pytest.raises(ExternalTemporaryError):
        service.stop()
    (folder / "pending.json").touch()
    with pytest.raises(ConflictError):
        service.start()
    assert len(run) == 2


def test_synthetic_db_guard(tmp_path):
    db = tmp_path / "synthetic.db"
    conn = sqlite3.connect(db)
    try:
        conn.executescript("""
          CREATE TABLE v2_migrations(state);
          INSERT INTO v2_migrations VALUES ('applied'),('applied'),('applied'),('applied'),('applied');
          CREATE TABLE watch_sessions(id);
          CREATE TABLE watch_playlists(id);
          CREATE TABLE v2_watch_intents(closed, cleaned);
          CREATE TABLE v2_watch_owner(lease);
          INSERT INTO v2_watch_owner VALUES (9999999999);
        """)
        slot.empty_rooms(db, stopped=False)
        with pytest.raises(ValueError, match="live owner"):
            slot.empty_rooms(db, stopped=True)
        conn.executescript("DELETE FROM v2_watch_owner; INSERT INTO watch_playlists VALUES(1);")
        with pytest.raises(ValueError, match="rooms"):
            slot.empty_rooms(db, stopped=True)
        assert conn.execute("SELECT count(*) FROM watch_playlists").fetchone() == (1,)
    finally:
        conn.close()


@pytest.mark.parametrize("case", ["absent", "relative", "missing", "unreadable", "invalid", "valid"])
def test_transition_credential(tmp_path, monkeypatch, case):
    monkeypatch.delenv("CREDENTIALS_DIRECTORY", raising=False)
    if case != "absent":
        monkeypatch.setenv("CREDENTIALS_DIRECTORY", "." if case == "relative" else str(tmp_path))
    key = tmp_path / "control_key"
    if case == "unreadable":
        key.mkdir()
    if case in ("valid", "invalid"):
        key.write_text("x" * (32 if case == "valid" else 1) + "\n", encoding="utf-8")
    if case == "valid":
        assert slot.control_key() == "x" * 32
        return
    reason = "directory missing" if case in ("absent", "relative") else case
    with pytest.raises(slot.ControlCredentialError, match=reason) as error:
        slot.control_key()
    assert str(tmp_path) not in str(error.value)


def test_transition_post_has_independent_protected_credentials():
    import shlex
    from deploy.tools.build_operator_assets import artifacts

    unit = artifacts(with_watch=True)["systemd/watch-transition.service"].decode().replace("\\\n", " ")
    post = shlex.split(next(s.split("=", 1)[1] for s in unit.splitlines() if s.startswith("ExecStopPost=")))
    assert post[:4] == ["/usr/bin/systemd-run", "--quiet", "--wait", "--collect"]
    assert post[-4:] == ["/usr/bin/python3", "-IB", "/opt/watch-relay/watch_slot.py", "reconcile"]
    assert "ConditionPathExists=/opt/watch-relay/pending.json" in post
    for prop in ("Group=discordbot", "LoadCredential=control_key:/etc/discordbot/secrets/control_key",
                 "ProtectHome=yes", "ProtectSystem=strict", "PrivateTmp=yes", "NoNewPrivileges=yes",
                 "LimitCORE=0", "UMask=0027", "RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6"):
        assert prop in post and prop in unit.splitlines()
    writable = {p for line in unit.splitlines() if line.startswith("ReadWritePaths=")
                for p in line.split("=", 1)[1].split()}
    assert writable == {p for arg in post if arg.startswith("ReadWritePaths=")
                        for p in arg.split("=", 1)[1].split()}
    assert not any(arg.startswith(("Environment=", "EnvironmentFile=", "SetCredential=")) for arg in post)
