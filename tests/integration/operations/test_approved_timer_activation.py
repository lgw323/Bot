"""Operator admission and manual inbox checks use only synthetic release metadata."""

import hashlib
import json
from pathlib import Path
from subprocess import CalledProcessError
from unittest.mock import Mock

import pytest

from deploy.tools import approved_timer_activation as activation
from deploy.tools.approved_timer_activation import admit_release, inbox_action


APPROVED_COMMIT = "22d53d291706d07e6e5f0d5b610b974123ee49cd"
WHEEL_HASH = "ab" * 32
CURRENT = f"r-{APPROVED_COMMIT[:16]}-{WHEEL_HASH[:16]}"
MANIFEST = {"commit": APPROVED_COMMIT, "dependency_hash": WHEEL_HASH, "release": CURRENT}


def test_admits_exact_approved_release_and_wheel_lock() -> None:
    assert admit_release(MANIFEST.copy(), WHEEL_HASH, CURRENT) is None


@pytest.mark.parametrize(
    ("manifest", "wheel_hash", "current"),
    [
        ({**MANIFEST, "commit": APPROVED_COMMIT[:16] + "0" * 24}, WHEEL_HASH, CURRENT),
        (MANIFEST, WHEEL_HASH[:16] + "0" * 48, CURRENT),
        ({**MANIFEST, "release": CURRENT + "0"}, WHEEL_HASH, CURRENT),
        (MANIFEST, WHEEL_HASH, CURRENT + "0"),
        ({**MANIFEST, "dependency_hash": WHEEL_HASH[:16]}, WHEEL_HASH[:16], CURRENT),
    ],
    ids=["same-commit-prefix", "same-wheel-prefix", "manifest-identity", "active-identity", "short-hash"],
)
def test_rejects_release_or_wheel_mismatch(manifest: dict, wheel_hash: str, current: str) -> None:
    with pytest.raises(RuntimeError):
        admit_release(manifest.copy(), wheel_hash, current)


def test_missing_inbox_is_idle(tmp_path: Path) -> None:
    assert inbox_action(tmp_path / "manual-request.json") is False


@pytest.mark.parametrize("operation", ["update", "restart"])
@pytest.mark.parametrize(
    ("state", "expected"),
    [("pending", True), ("in_progress", True), ("ok", False), ("failed", False), ("ok_cleanup_failed", False)],
)
def test_inbox_state_drives_worker_without_changing_request(
    tmp_path: Path, operation: str, state: str, expected: bool
) -> None:
    path = tmp_path / "manual-request.json"
    raw = json.dumps({"operation": operation, "result": state, "receipt": "f0" * 32, "history": []})
    path.write_text(raw, encoding="utf-8")
    assert inbox_action(path) is expected
    assert path.read_text(encoding="utf-8") == raw


@pytest.mark.parametrize(
    "overrides",
    [{"operation": "backup"}, {"result": "queued"}, {"receipt": "bad"}],
)
def test_invalid_request_fails_closed(tmp_path: Path, overrides: dict[str, str]) -> None:
    path = tmp_path / "manual-request.json"
    request = {"operation": "update", "result": "pending", "receipt": "f0" * 32, "history": [], **overrides}
    path.write_text(json.dumps(request), encoding="utf-8")
    with pytest.raises((OSError, ValueError)):
        inbox_action(path)


def test_rejects_malformed_json(tmp_path: Path) -> None:
    path = tmp_path / "manual-request.json"
    path.write_text("{", encoding="utf-8")
    with pytest.raises((OSError, ValueError)):
        inbox_action(path)


def test_rejects_link_instead_of_treating_it_as_an_absent_inbox(tmp_path: Path) -> None:
    path = tmp_path / "manual-request.json"
    try:
        path.symlink_to(tmp_path / "missing-target")
    except OSError as exc:
        if getattr(exc, "winerror", None) == 1314:
            pytest.skip("Windows requires symlink creation privilege")
        raise
    with pytest.raises((OSError, ValueError)):
        inbox_action(path)


@pytest.mark.parametrize("failing_step", ["start", "enable"])
def test_activation_failure_leaves_both_timers_disabled(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, failing_step: str
) -> None:
    wheel = tmp_path / "wheel-lock.json"
    wheel.write_bytes(b"synthetic wheel lock")
    wheel_hash = hashlib.sha256(wheel.read_bytes()).hexdigest()
    identity = f"r-{APPROVED_COMMIT[:16]}-{wheel_hash[:16]}"
    release = tmp_path / "releases" / identity
    monkeypatch.setattr(activation, "ROOT", tmp_path)
    monkeypatch.setattr(activation, "STATE", tmp_path)
    monkeypatch.setattr(activation, "INBOX", tmp_path / "absent-inbox.json")
    monkeypatch.setattr(Path, "resolve", Mock(return_value=release))
    paths = {
        "/etc/discordbot/config.json": tmp_path / "config.json",
        "/var/lib/discordbot/wheels/wheel-lock.json": wheel,
        activation.__file__: Path(activation.__file__),
    }
    monkeypatch.setattr(activation, "Path", paths.__getitem__)
    metadata = {
        "config.json": {"environment": "production", "paths": {"state": str(tmp_path), "release_root": str(tmp_path)}},
        "manifest.json": {"commit": APPROVED_COMMIT, "release": identity, "dependency_hash": wheel_hash},
        "operation-result.json": {
            "operation": "update", "result": "ok", "stage": "unchanged", "release": identity, "id": "ab" * 16,
        },
    }
    monkeypatch.setattr(activation, "read_object", lambda path, _: metadata[path.name])
    monkeypatch.setattr(activation, "result_id", lambda: None)
    monkeypatch.setattr(activation, "inbox_action", lambda _: False)
    monkeypatch.setattr(activation.os, "geteuid", lambda: 0, raising=False)
    monkeypatch.setattr(activation.subprocess, "run", Mock())
    monkeypatch.setattr(activation, "publish", Mock())
    monkeypatch.setattr(activation, "healthy_pair", lambda _: ("bot-invocation", "watch-invocation"))

    def property_value(unit: str, key: str) -> str:
        operation = "deploy" if unit == "discordbot-update.service" else "manual"
        return {
            "User": "discordbot-deploy", "Group": "discordbot", "ActiveState": "inactive",
            "ExecStart": f"launch.py operations {operation} ", "UnitFileState": "disabled",
            "Triggers": unit.replace(".timer", ".service"), "ExecCondition": str(activation.CHECKER),
            "ExecMainStatus": "1",
        }[key]

    calls = []
    enabled = set()

    def systemctl(*args: str, timeout: int = 30) -> str:
        calls.append(args)
        if args[0] == "enable":
            enabled.add(activation.TIMERS[0])  # Failure after systemd enabled just the first timer.
        if args[0] == failing_step:
            raise CalledProcessError(1, args)
        if args[0] == "disable":
            enabled.difference_update(args[2:])
        return ""

    monkeypatch.setattr(activation, "prop", property_value)
    monkeypatch.setattr(activation, "systemctl", systemctl)
    report = {"success": False}
    with pytest.raises(RuntimeError if failing_step == "start" else CalledProcessError):
        activation.activate(tmp_path / "unused-helper.py", tmp_path / "unused.bundle", report)
    expected = [("daemon-reload",), ("start", "discordbot-update.service")]
    if failing_step == "enable":
        expected.extend([("enable", "--now", *activation.TIMERS), ("disable", "--now", *activation.TIMERS)])
    assert calls == expected
    assert enabled == set()
    assert report["success"] is False
