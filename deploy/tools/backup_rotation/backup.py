"""Fixed-purpose scheduled backup with independent restore of remote bytes."""
import asyncio
import errno
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
import hashlib
import os
import sqlite3
import sys
import tempfile

BASE = Path('/opt/discordbot-backup/releases/v1-f60e366ea4864486')
sys.path.insert(0,str(Path(__file__).resolve().parent))
sys.path[:0] = [str(BASE / "src"), str(BASE / "site")]
from discordbot.operations.adapters.audit import Audit
from discordbot.operations.adapters.backup_destination import PRODUCTION
from discordbot.operations.adapters.configuration import load_settings
from discordbot.operations.adapters.filesystem import ExclusiveLock, ReleaseStore, digest
from discordbot.operations.adapters.git_backup import GitBackupStore, GitTransport
from discordbot.operations.adapters.recovery import Backups
from discordbot.operations.adapters.retention_policy import RetentionMode
from discordbot.platform.errors import ConflictError, DatabaseUnavailableError, DataIntegrityError
from discordbot.platform.executors import BoundedExecutor
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.ports.contracts import DatabaseConfig

import rotation
import retry

AUTHORIZED_POLICY = rotation.CALENDAR


async def verify_download(settings, audit, release, identity):
    remote = settings.backup_remote
    executor = BoundedExecutor(workers=1, queue_capacity=2, name="verify-backup")
    try:
        with tempfile.TemporaryDirectory(dir=remote.workspace, prefix="restore-check-") as tmp:
            root = Path(tmp)
            store = GitBackupStore(GitTransport(remote.key_file, remote.known_hosts_file),
                                   remote.workspace, remote.destination, retention_mode=RetentionMode.PRESERVE)
            info = await executor.run(store.download, identity, root/"download")
            if info["sha256"] != digest(settings.backups/(identity+".enc")):
                raise ValueError("digest mismatch")
            # No connection to the live database is needed to validate a downloaded dump.
            isolated = SqliteDatabase(DatabaseConfig(root/"unused.db"))
            archive = Backups(isolated, root/"download", settings.secrets.db_key, settings.key_id,
                              executor, audit, retention_mode=RetentionMode.PRESERVE)
            restored = root/"restore.db"
            if await archive.restore(restored, release, candidates=(identity,)) != identity:
                raise ValueError("identity mismatch")
            with closing(sqlite3.connect(restored.as_uri()+"?mode=ro", uri=True)) as db:
                if db.execute("PRAGMA integrity_check").fetchall() != [("ok",)]:
                    raise DataIntegrityError("integrity check failed")
                if db.execute("PRAGMA foreign_key_check").fetchone() is not None:
                    raise DataIntegrityError("foreign key check failed")
    finally:
        await executor.close(grace_seconds=95)

def main():
    if Path(sys.executable).resolve() != (BASE/"runtime/bin/python3.12").resolve() or not sys.flags.isolated:
        raise ValueError("wrong interpreter")
    if sys.argv[1:] == ["--offline-import-check"]:
        from cryptography.fernet import Fernet
        token = Fernet(Fernet.generate_key())
        assert token.decrypt(token.encrypt(b"synthetic")) == b"synthetic"
        return
    if sys.argv[1:] == ['--due']:
        raise SystemExit(0 if retry.Journal().ready(retry.time.time()) else 1)
    if sys.argv[1:] not in ([], ['--retry'], ['--daily']) or os.geteuid() == 0:
        raise ValueError("unexpected invocation")
    settings = load_settings(Path("/etc/discordbot/config.json"), Path(os.environ["CREDENTIALS_DIRECTORY"]), "operations")
    if not settings.backup_remote or settings.backup_remote.destination != PRODUCTION:
        raise ValueError("explicit production recipient required")
    with ExclusiveLock(settings.operation_lock).acquire():
        release = ReleaseStore(settings.release_root).current()
        if not release:
            raise ValueError("active release unavailable")
        audit = Audit(settings.audit)
        mode = sys.argv[1][2:] if sys.argv[1:] else ''
        retry.run(settings, audit, release, verify_download, Backups, failure_code, AUTHORIZED_POLICY,
                  mode=mode, daily=(mode == 'daily' or os.environ.get('BACKUP_DAILY') == '1'))


def failure_code(error):
    network = getattr(error, "context", {}).get("network")
    if network in ("temporary", "timeout"):
        return "network/" + network
    if isinstance(error, DatabaseUnavailableError) and "sqlite_code" in error.context:
        code = error.context["sqlite_code"]
        return "sqlite/" + {
            sqlite3.SQLITE_BUSY: "busy", sqlite3.SQLITE_LOCKED: "locked",
            sqlite3.SQLITE_READONLY: "readonly", sqlite3.SQLITE_CANTOPEN: "cantopen",
            sqlite3.SQLITE_FULL: "full", sqlite3.SQLITE_IOERR: "io",
        }.get(code, "other")
    if isinstance(error, OSError) or (isinstance(error, DatabaseUnavailableError)
                                     and "os_errno" in error.context):
        number = error.errno if isinstance(error, OSError) else error.context["os_errno"]
        return "filesystem/" + {
            errno.EACCES: "permission", errno.EPERM: "permission", errno.EROFS: "readonly",
            errno.ENOSPC: "full", errno.EDQUOT: "quota", errno.EIO: "io",
            errno.ENOENT: "missing", errno.EAGAIN: "again",
        }.get(number, "other")
    if isinstance(error, rotation.Blocked):
        return "Rotation/" + str(error)
    # Fixed codes only. Unknown failures never echo exception text.
    if not isinstance(error, ConflictError):
        return type(error).__name__
    codes = {
        "worker state changed during snapshot": "worker_state_changed",
        "another operation owns the lock": "operation_lock",
        "preserved backup artifact capacity reached": "local_capacity",
        "backup artifact capacity reached; inspect failed publications": "local_capacity",
        "backup identity already has different content": "remote_identity",
        "preserved remote tree capacity reached": "remote_capacity",
        "remote head changed; publication requires reconciliation": "remote_readback",
        "download destination must be new": "restore_download",
        "restore requires candidates and a new isolated destination": "restore_target",
    }
    return "ConflictError/" + codes.get(str(error), "unknown")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print("Preserving backup failed: "+failure_code(error),file=sys.stderr)
        sys.exit(1)

