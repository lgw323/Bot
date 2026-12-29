"""Filter a v2 Pi observation offline or from the installed local collector."""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import sys
import tempfile

JOBS = ("discordbot-backup.timer", "discordbot-update.timer", "discordbot-manual.timer")
RESULTS = ("success", "exec-condition", "failed", "exit-code", "signal", "timeout",
           "oom-kill", "watchdog", "core-dump")


def stamp(value):
    if isinstance(value, str) and len(value) <= 40:
        try:
            when = datetime.fromisoformat(value)
            if when.tzinfo is not None:
                return when.astimezone(timezone.utc)
        except (ValueError, OverflowError):
            return None
    return None


def allowed(value, choices):
    return value if isinstance(value, str) and value in choices else None


def obj(value):
    return value if isinstance(value, dict) else {}


def protected(receipt):
    """Only a separately verified active.json with no transition in progress may be supplied."""
    current = obj(receipt).get("current")
    previous = obj(obj(receipt).get("previous"))
    release = previous.get("release")
    if not isinstance(current, str) or not re.fullmatch(r"watch-[a-f0-9]{64}", current):
        return None
    if isinstance(release, str):
        if re.fullmatch(r"r-[a-f0-9]{16}-[a-f0-9]{16}", release):
            return True
        if (re.fullmatch(r"watch-[a-f0-9]{64}", release) and release != current
                and "legacy" not in previous and isinstance(previous.get("sha256"), str)
                and re.fullmatch(r"[a-f0-9]{64}", previous["sha256"])):
            return False
    return None


CONFLICTS = tuple("ConflictError/" + name for name in (
    "worker_state_changed", "operation_lock", "local_capacity", "remote_capacity",
    "remote_identity", "remote_readback", "restore_download", "restore_target", "unknown"))


def correlate(sample, summary):
    """The shared observer drops conflict codes. Match its exact attempt before enrichment."""
    report = obj(obj(obj(sample).get("backups")).get("discordbot"))
    started = obj(summary).get("attempted")
    if (type(started) in (int, float) and 0 < started < 4102444800
            and datetime.fromtimestamp(started, timezone.utc) == stamp(report.get("attempted"))
            and type(summary.get("attempt")) is int
            and all(summary.get(k) == report.get(k) for k in ("status", "phase", "attempt"))):
        report["reason"] = allowed(summary.get("reason"), CONFLICTS)


def project(sample, *, receipt=None, now=None):
    now = now or datetime.now(timezone.utc)
    observed = stamp(obj(sample).get("time"))
    if (not observed or not 0 <= (now - observed).total_seconds() <= 60
            or type(sample.get("version")) is not int or sample["version"] != 2):
        raise ValueError("invalid observation")
    timers = {}
    for name in JOBS:
        row = obj(obj(sample.get("timers")).get(name))
        result = allowed(row.get("result"), RESULTS)
        last = stamp(row.get("last"))
        if last and last > observed:
            last = None
        if result == "success" and not last:
            result = None
        upcoming = stamp(row.get("next"))
        timers[name] = dict(state=allowed(row.get("state"), ("active", "inactive", "failed")),
                            enabled=allowed(row.get("enabled"), ("enabled", "disabled", "masked")),
                            result=result, last=last and last.isoformat(), next=upcoming and upcoming.isoformat())
    # The native observer puts backups at root. The HTML gateway puts them under extensions.
    extensions = obj(sample.get("extensions"))
    report = obj(obj(sample.get("backups", extensions.get("backups"))).get("discordbot"))
    backup = {}
    if allowed(report.get("status"), ("waiting", "running", "failed", "success")):
        backup.update(status=report["status"], daily=report.get("daily") is True,
                      phase=allowed(report.get("phase"), ("snapshot", "publish", "verify", "rotation")))
        attempt = report.get("attempt")
        if type(attempt) is int and 0 <= attempt <= 2:
            backup["attempt"] = attempt
        reason = allowed(report.get("reason"), CONFLICTS)
        if reason and report["status"] in ("waiting", "failed"):
            backup["reason"] = reason
        for field in ("attempted", "data", "verified", "success", "due"):
            value = stamp(report.get(field))
            if value and (field == "due" or value <= observed):
                backup[field] = value.isoformat()
    # projection in the HTML gateway records job history mtime, not a backup verification.
    return dict(version=2, time=observed.isoformat(), timers=timers,
                watch_python_protected=protected(receipt), extensions=dict(backups=dict(discordbot=backup)))


def publish(sample, directory, *, receipt=None, now=None, release=None):
    projection = project(sample, receipt=receipt, now=now)
    if release:
        projection['extensions']['release'] = release
    body = json.dumps(projection, separators=(",", ":")).encode("ascii")
    if len(body) > 32768 or directory.is_symlink() or not directory.is_dir():
        raise ValueError("invalid target")
    target = directory / "bot-status.json"
    if target.is_symlink():
        raise ValueError("invalid target")
    fd, path = tempfile.mkstemp(dir=directory)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(body)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(path, target)
    finally:
        Path(path).unlink(missing_ok=True)


def unique(pairs):
    row = dict(pairs)
    if len(row) != len(pairs):
        raise ValueError("duplicate property")
    return row


def checked_receipt(root):
    import hashlib
    pending = root / "pending.json"
    path = root / "active.json"
    try:
        if os.path.lexists(pending) or path.is_symlink() or path.stat().st_size > 8192:
            return None
        raw = path.read_bytes()
        row = json.loads(raw, object_pairs_hook=unique)
        if protected(row) is not False:
            return None
        archive = root / (row["previous"]["release"] + ".tar.gz")
        if archive.is_symlink() or not archive.is_file():
            return None
        with archive.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != row["previous"]["sha256"]:
                return None
        if raw == path.read_bytes() and not os.path.lexists(pending):
            return row
    except (OSError, ValueError, RecursionError):
        return None


def release_status(root, promotions, runtime):
    """Optional, read-only evidence. Do not hash an archive or query GitHub on each poll."""
    def load(path):
        try:
            if path.is_symlink() or path.stat().st_size > 65536:
                return {}
            return obj(json.loads(path.read_bytes(), object_pairs_hook=unique))
        except (OSError, ValueError, RecursionError):
            return {}

    if os.path.lexists(root / 'pending.json'):
        return dict(transaction='in_progress')
    pair = load(root / 'active.json')
    current, previous, release = (pair.get(k) for k in ('current', 'previous', 'release'))
    if (pair.get('version') != 1 or pair.get('for_commit') != current or current == previous
            or not all(isinstance(v, str) and re.fullmatch('[0-9a-f]{40}', v) for v in (current, previous))
            or not isinstance(release, str) or not re.fullmatch('r-' + previous[:16] + '-[0-9a-f]{16}', release)):
        return {}
    result = dict(current=current[:16], previous=release)
    approval = load(promotions / 'worker' / current / 'approved.json')
    source = approval.get('source')
    if approval.get('approved') == current and isinstance(source, str) and re.fullmatch('[0-9a-f]{40}', source):
        result['source'] = source[:12]  # The previous Worker requires the abbreviated field.
        result['source_full'] = source
    # The controller transaction is root-only. Use the matching transient job receipt.
    try:
        jobs = [d for d in runtime.glob('discordbot-promotion-*')
                if re.fullmatch('discordbot-promotion-[a-f0-9]{32}', d.name) and not d.is_symlink()]
        for job in sorted(jobs, key=lambda d: d.stat().st_mtime, reverse=True)[:8]:
            path = job / 'receipt.json'
            row = load(path)
            if row.get('approved') != current or row.get('job') != job.name[-32:]:
                continue
            if row.get('done') is True and row.get('success') is True and row.get('stage') == 'complete':
                result['transaction'] = 'settled'
                result['completed'] = datetime.fromtimestamp(path.stat().st_mtime, timezone.utc).isoformat()
            elif row.get('done') is False and 0 <= datetime.now(timezone.utc).timestamp() - path.stat().st_mtime < 180:
                result['transaction'] = 'in_progress'
            break
    except OSError:
        # The receipt can disappear between listing and readback. Keep the confirmed pair.
        return result
    return result


def installed():
    import subprocess
    raw = subprocess.check_output(["/usr/bin/python3", "-IB", "/opt/pi-service-status/observe.py"], timeout=12)
    if len(raw) > 32768:
        raise ValueError("observation too large")
    sample = json.loads(raw, object_pairs_hook=unique)
    if obj(obj(obj(sample).get("backups")).get("discordbot")).get("status") in ("waiting", "failed"):
        try:
            path = "/var/lib/discordbot-backup-health/summary.json"
            with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
                body = stream.read(4097)
            if len(body) <= 4096:
                correlate(sample, json.loads(body, object_pairs_hook=unique))
        except (OSError, ValueError, RecursionError):
            # Optional evidence cannot invalidate the primary observation.
            pass
    receipt = checked_receipt(Path("/opt/watch-relay"))
    release = release_status(Path("/opt/pi-rollback/discordbot-watch"), Path("/opt/discordbot-approved-promotions"), Path("/run"))
    publish(sample, Path("/var/lib/discordbot/state"), receipt=receipt, release=release)


if __name__ == "__main__":
    if sys.argv[1:] == ["--installed"]:
        installed()
        raise SystemExit(0)
    if len(sys.argv) != 2:
        raise SystemExit("usage: project_status.py PRIVATE_EXISTING_DIRECTORY < observation-v2.json")
    try:
        raw = sys.stdin.buffer.read(32769)
        if len(raw) > 32768:
            raise ValueError("observation too large")
        publish(json.loads(raw, object_pairs_hook=unique), Path(sys.argv[1]))
    except (OSError, ValueError, RecursionError):
        raise SystemExit("status projection unavailable") from None
