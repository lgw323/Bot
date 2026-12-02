"""Arm the two installed Pi timers against the operator-approved initial release."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
from urllib.request import ProxyHandler, build_opener

COMMIT = "22d53d291706d07e6e5f0d5b610b974123ee49cd"
ROOT = Path("/opt/discordbot")
STATE = Path("/var/lib/discordbot/state")
INBOX = STATE / "manual-request.json"
CHECKER = Path("/etc/discordbot/approved-timers.py")
DROPIN = Path("/etc/systemd/system/discordbot-manual.service.d/80-approved-inbox.conf")
JOBS = ("discordbot-update", "discordbot-manual")
TIMERS = tuple(job + ".timer" for job in JOBS)


def require(ok: bool, reason: str) -> None:
    if not ok:
        raise RuntimeError(reason)


def read_object(path: Path, limit: int) -> dict:
    if not hasattr(os, "O_NOFOLLOW") and stat.S_ISLNK(path.lstat().st_mode):
        raise ValueError("invalid_metadata")
    fd = os.open(path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))
    with os.fdopen(fd, "rb") as stream:
        info = os.fstat(fd)
        if not stat.S_ISREG(info.st_mode) or info.st_size > limit:
            raise ValueError("invalid_metadata")
        data = stream.read(limit + 1)
    if len(data) > limit:
        raise ValueError("invalid_metadata")
    item = json.loads(data)
    if not isinstance(item, dict):
        raise ValueError("invalid_metadata")
    return item


def inbox_action(path: Path) -> bool:
    try:
        request = read_object(path, 1024 * 1024)
    except FileNotFoundError:
        return False
    if (request.get("operation") not in ("restart", "update")
            or not isinstance(request.get("receipt"), str)
            or not re.fullmatch("[0-9a-f]{64}", request["receipt"])):
        raise ValueError("invalid_request")
    if request.get("result") in ("ok", "failed", "ok_cleanup_failed"):
        return False
    if request.get("result") in ("pending", "in_progress"):
        return True
    raise ValueError("invalid_request")


def admit_release(manifest: dict, wheel_hash: str, current: str) -> None:
    require(bool(re.fullmatch("[a-f0-9]{64}", wheel_hash))
            and manifest.get("commit") == COMMIT and manifest.get("dependency_hash") == wheel_hash
            and current == manifest.get("release") == f"r-{COMMIT[:16]}-{wheel_hash[:16]}",
            "release_or_wheels_changed")


def systemctl(*args: str, timeout: int = 30) -> str:
    result = subprocess.run(["/usr/bin/systemctl", "--no-pager", *args], text=True,
                            capture_output=True, timeout=timeout, check=True)
    return result.stdout.strip()


def prop(unit: str, key: str) -> str:
    return systemctl("show", unit, "--property=" + key, "--value")


def healthy_pair(identity: str) -> tuple[str, ...]:
    invocations = []
    opener = build_opener(ProxyHandler({}))
    for service, port in (("discord-bot.service", 9010), ("watch-web.service", 9011)):
        with opener.open(f"http://127.0.0.1:{port}/health/ready", timeout=4) as response:
            ready = json.loads(response.read(4096))
        invocation = prop(service, "InvocationID")
        require(ready.get("ready") is True and ready.get("release") == identity
                and bool(re.fullmatch("[0-9a-f]{32}", invocation)), "service_not_ready")
        invocations.append(invocation)
    return tuple(invocations)


def publish(path: Path, content: bytes) -> None:
    parent = path.parent.lstat()
    require(stat.S_ISDIR(parent.st_mode) and parent.st_uid == 0 and not parent.st_mode & 0o022,
            "untrusted_install_directory")
    with tempfile.NamedTemporaryFile(dir=path.parent) as stream:
        stream.write(content)
        stream.flush()
        os.fchmod(stream.fileno(), 0o644)
        os.fsync(stream.fileno())
        try:
            os.link(stream.name, path)
        except FileExistsError:
            info = path.lstat()
            require(stat.S_ISREG(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o022
                    and info.st_size == len(content) and path.read_bytes() == content, "existing_file_differs")


def result_id() -> str | None:
    try:
        return read_object(STATE / "operation-result.json", 4096).get("id")
    except FileNotFoundError:
        return None


def activate(helper: Path, bundle: Path, report: dict) -> None:
    require(os.geteuid() == 0, "operator_auth_required")
    config = read_object(Path("/etc/discordbot/config.json"), 65536)
    paths = config["paths"]
    require(config["environment"] == "production" and paths["state"] == str(STATE)
            and paths["release_root"] == str(ROOT), "unexpected_layout")
    target = (ROOT / "current").resolve(strict=True)
    require(target.parent == ROOT / "releases", "unexpected_current")
    with Path("/var/lib/discordbot/wheels/wheel-lock.json").open("rb") as stream:
        wheel_hash = hashlib.file_digest(stream, "sha256").hexdigest()
    admit_release(read_object(target / "manifest.json", 4 * 1024**2), wheel_hash, target.name)
    before = healthy_pair(target.name)
    for job in JOBS:
        unit = job + ".service"
        operation = "deploy" if job == "discordbot-update" else "manual"
        require(prop(unit, "User") == "discordbot-deploy" and prop(unit, "Group") == "discordbot"
                and "launch.py operations " + operation + " " in prop(unit, "ExecStart")
                and prop(job + ".timer", "Triggers") == unit, "unexpected_worker")
        require(prop(unit, "ActiveState") in ("inactive", "failed"), "worker_busy")
    states = [(prop(t, "UnitFileState"), prop(t, "ActiveState")) for t in TIMERS]
    require(all(state == ("disabled", "inactive") for state in states), "timers_already_in_use")
    require(not inbox_action(INBOX), "existing_manual_request")

    report["stage"] = "approved_source"
    subprocess.run([sys.executable, "-IB", str(helper), str(bundle)], check=True, timeout=240)
    report["stage"] = "manual_condition"
    publish(CHECKER, Path(__file__).read_bytes())
    publish(DROPIN, f"[Service]\nExecCondition=/usr/bin/python3 -IB {CHECKER} --check-inbox\n".encode())
    systemctl("daemon-reload")
    require(str(CHECKER) in prop("discordbot-manual.service", "ExecCondition"), "condition_not_loaded")

    # Test the real update unit before arming either timer. Its candidate commit and
    # dependency identity are exactly the installed release, so the worker takes
    # the unchanged path. Preserve any older result for the freshness comparison.
    report["stage"] = "first_update"
    previous = result_id()
    require(not inbox_action(INBOX) and healthy_pair(target.name) == before, "startup_state_changed")
    try:
        systemctl("start", JOBS[0] + ".service", timeout=1810)
    except subprocess.CalledProcessError:
        report["worker_exit"] = int(prop(JOBS[0] + ".service", "ExecMainStatus"))
        raise RuntimeError("update_service_failed") from None
    result = read_object(STATE / "operation-result.json", 4096)
    require(result.get("operation") == "update" and result.get("result") == "ok"
            and result.get("stage") == "unchanged" and result.get("release") == target.name
            and result.get("id") != previous, "unchanged_outcome_missing")
    require(healthy_pair(target.name) == before, "service_invocation_changed")
    report["stage"] = "arm"
    require(not inbox_action(INBOX), "existing_manual_request")
    try:
        systemctl("enable", "--now", *TIMERS)
        require(all(prop(t, "UnitFileState") == "enabled" and prop(t, "ActiveState") == "active"
                    for t in TIMERS), "timer_verification_failed")
        require(healthy_pair(target.name) == before, "service_invocation_changed")
    except BaseException:
        # Both timers were disabled at admission. Do not alter any other units.
        systemctl("disable", "--now", *TIMERS)
        raise
    report.update(stage="verified", success=True)


def main() -> int:
    if sys.argv[1:] == ["--check-inbox"]:
        try:
            return 0 if inbox_action(INBOX) else 1
        except (ValueError, OSError):
            return 255
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("helper", type=Path)
    parser.add_argument("bundle", type=Path)
    args = parser.parse_args()
    report = {"stage": "preflight", "success": False}
    try:
        activate(args.helper, args.bundle, report)
    except (ValueError, OSError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        reason = str(error) if type(error) is RuntimeError else type(error).__name__
        report["reason"] = reason if re.fullmatch(r"[A-Za-z_]+", reason) else "activation_failed"
    print(json.dumps(report), flush=True)
    return 0 if report["success"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
