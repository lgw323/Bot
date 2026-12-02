"""Operator-PC transport for the reviewed Pi timer activation."""
from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys
from typing import Sequence


SOURCE = "approved_timer_source.py"
ACTIVATION = "approved_timer_activation.py"
BUNDLE = "approved-source.bundle"
TIMERS = ("discordbot-update.timer", "discordbot-manual.timer")
STAGING = "/tmp/discordbot-arm.XXXXXXXXXX"
ROOT_COPY = r"""
import hashlib, json, os, pathlib, stat, subprocess, sys, tempfile
stage, inventory = sys.argv[1], json.loads(sys.argv[2])
uid = int(os.environ["SUDO_UID"])
if os.geteuid() != 0 or uid == 0:
    sys.exit("Expected an operator sudo session")
os.umask(0o077)
directory = os.open(stage, os.O_RDONLY | os.O_NOFOLLOW | os.O_DIRECTORY)
try:
    info = os.fstat(directory)
    if info.st_uid != uid or stat.S_IMODE(info.st_mode) != 0o700:
        sys.exit("Operator staging permissions changed")
    with tempfile.TemporaryDirectory(prefix="discordbot-arm-root.", dir="/var/tmp") as work:
        root = pathlib.Path(work)
        for name, (size, expected) in inventory.items():
            flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
            with os.fdopen(os.open(name, flags, dir_fd=directory), "rb") as source:
                info = os.fstat(source.fileno())
                if not stat.S_ISREG(info.st_mode) or info.st_uid != uid or info.st_size != size:
                    sys.exit("Staged file changed")
                digest = hashlib.sha256()
                with (root / name).open("xb") as target:
                    remaining = size
                    while remaining:
                        chunk = source.read(min(remaining, 1024 * 1024))
                        if not chunk:
                            sys.exit("Staged file was truncated")
                        target.write(chunk)
                        digest.update(chunk)
                        remaining -= len(chunk)
                    if source.read(1) or digest.hexdigest() != expected:
                        sys.exit("Staged file integrity check failed")
        result = subprocess.run(
            ["/usr/bin/python3", "-I", "-B", str(root / "approved_timer_activation.py"),
             str(root / "approved_timer_source.py"), str(root / "approved-source.bundle")],
            cwd=work, stdin=subprocess.DEVNULL,
            env={"PATH": "/usr/sbin:/usr/bin:/sbin:/bin", "HOME": "/root", "LC_ALL": "C"})
        sys.exit(result.returncode)
finally:
    os.close(directory)
"""


def ssh_options(args: argparse.Namespace) -> list[str]:
    executable = Path(os.environ["SystemRoot"]) / "System32/OpenSSH/ssh.exe"
    user, separator, address = args.host.partition("@")
    if not separator or not re.fullmatch(r"[a-z_][a-z0-9_-]*", user):
        raise ValueError("Expected user@IP")
    ipaddress.ip_address(address)
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9.-]*", args.host_key_alias):
        raise ValueError("Invalid host key alias")
    hosts = args.known_hosts.resolve(strict=True).as_posix()
    if any(char in hosts for char in ('"', '%', '$', '\n', '\r')):
        raise ValueError("Unsupported characters in known-hosts path")
    return [str(executable), "-F", "none", "-i", str(args.identity.resolve(strict=True)),
            "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes", "-o", "ConnectTimeout=10",
            "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no",
            "-o", "ForwardAgent=no", "-o", "ClearAllForwardings=yes",
            "-o", "GlobalKnownHostsFile=none", "-o", "VerifyHostKeyDNS=no",
            "-o", f'UserKnownHostsFile="{hosts}"', "-o", f"HostKeyAlias={args.host_key_alias}"]


def read_ssh(ssh: list[str], host: str, command: Sequence[str]) -> str:
    result = subprocess.run([*ssh, "-T", host, shlex.join(command)], stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=True, timeout=35)
    return result.stdout.decode("utf-8", errors="replace").strip()


def safe_outcome(output: str) -> dict[str, object]:
    if not output:
        return {}
    try:
        data = json.loads(output.splitlines()[-1])
    except (ValueError, RecursionError):
        return {}
    if not isinstance(data, dict):
        return {}
    result = {}
    for key in ("stage", "reason", "worker_exit"):
        value = data.get(key)
        if isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9_]{1,64}", value):
            result[key] = value
        elif type(value) is int and -(2**31) <= value < 2**31:
            result[key] = value
    if type(data.get("success")) is bool:
        result["success"] = data["success"]
    return result


def armed_units(ssh: list[str], host: str) -> dict[str, bool]:
    output = read_ssh(ssh, host, ["/usr/bin/systemctl", "show", "--no-pager",
                                 "--property=Id,LoadState,UnitFileState,ActiveState", *TIMERS])
    result = {}
    for block in output.split("\n\n"):
        properties = dict(line.split("=", 1) for line in block.splitlines())
        name = properties["Id"]
        if name not in TIMERS or name in result:
            raise ValueError("Unexpected timer inventory")
        result[name] = (properties.get("LoadState") == "loaded" and
                        properties.get("UnitFileState") == "enabled" and
                        properties.get("ActiveState") == "active")
    if set(result) != set(TIMERS):
        raise ValueError("Incomplete timer inventory")
    return result


def activate(args: argparse.Namespace, report: dict[str, object]) -> None:
    if not sys.stdin.isatty():
        raise ValueError("An interactive operator console is required")
    ssh = ssh_options(args)
    folder = Path(__file__).resolve().parent
    paths = {SOURCE: folder / SOURCE, ACTIVATION: folder / ACTIVATION, BUNDLE: args.bundle}
    inventory = {}
    for name, local in paths.items():
        with local.open("rb") as source:
            inventory[name] = [os.fstat(source.fileno()).st_size, hashlib.file_digest(source, "sha256").hexdigest()]
    report["stage"] = "upload"
    stage = read_ssh(ssh, args.host, ["/usr/bin/mktemp", "-d", STAGING])
    if not re.fullmatch(r"/tmp/discordbot-arm\.[A-Za-z0-9]{10}", stage):
        raise ValueError("Unexpected temporary directory")
    outcome_file = stage + "/outcome.json"
    try:
        for name, local in paths.items():
            with local.open("rb") as source:
                command = f"umask 077 && set -C && /usr/bin/cat > {shlex.quote(stage + '/' + name)}"
                subprocess.run([*ssh, "-T", args.host, command], stdin=source,
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=180)
        report["stage"] = "activation"
        command = ["/usr/bin/sudo", "-p", "[Pi timers] sudo password: ", "--", "/usr/bin/python3",
                   "-I", "-B", "-c", ROOT_COPY, stage, json.dumps(inventory, separators=(",", ":"))]
        print("Enter the Pi sudo password in this terminal if prompted.", flush=True)
        remote = "umask 077 && set -C && " + shlex.join(command) + " > " + shlex.quote(outcome_file)
        outcome = subprocess.run([*ssh, "-tt", args.host, remote])
        report["activation_exit"] = outcome.returncode
        report["stage"] = "verification"
        try:
            tail = read_ssh(ssh, args.host, ["/usr/bin/tail", "-c", "8192", "--", outcome_file])
            diagnostic = safe_outcome(tail)
        except (OSError, subprocess.SubprocessError):
            diagnostic = {}
        report["host_outcome"] = diagnostic
        timers = armed_units(ssh, args.host)
        report["armed"] = timers
        report["success"] = outcome.returncode == 0 and diagnostic.get("success") is True and all(timers.values())
    finally:
        try:
            files = [stage + "/" + name for name in paths] + [outcome_file]
            cleanup = shlex.join(["/usr/bin/rm", "-f", "--", *files])
            cleanup += " && " + shlex.join(["/usr/bin/rmdir", "--", stage])
            subprocess.run([*ssh, "-T", args.host, cleanup], stdin=subprocess.DEVNULL,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=30)
            report["upload_removed"] = True
        except (OSError, subprocess.SubprocessError):
            report["upload_removed"] = False


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("bundle", "identity", "known-hosts"):
        parser.add_argument("--" + name, required=True, type=Path)
    parser.add_argument("--host", required=True, metavar="USER@IP")
    parser.add_argument("--host-key-alias", required=True)
    parser.add_argument("--receipt", type=Path, help="new local JSON result file")
    args = parser.parse_args()
    receipt = args.receipt.open("x", encoding="ascii") if args.receipt else None
    report: dict[str, object] = {"success": False, "stage": "preflight"}
    try:
        activate(args, report)
    except (KeyError, ValueError, OSError, subprocess.SubprocessError, KeyboardInterrupt) as error:
        report["error"] = type(error).__name__
    finally:
        result = json.dumps(report, sort_keys=True)
        if receipt is not None:
            with receipt:
                receipt.write(result + "\n")
        print(result, flush=True)
    return 0 if report["success"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
