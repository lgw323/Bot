"""Explicit split mode for the existing Bot operations CLI; no new service manager."""
from __future__ import annotations

from pathlib import Path
import os
import re

from discordbot.operations.adapters.deployment import Services
from discordbot.operations.adapters.filesystem import read_json
from discordbot.platform.errors import ConflictError, ExternalTemporaryError


class BotServices(Services):
    """Read the root-owned Watch receipt under the existing operations lock."""
    @property
    def slots(self) -> Path:
        return self.cwd.parent / "watch-relay"

    def watch_release(self) -> str | None:
        if not os.path.lexists(self.slots):
            return None
        if self.slots.is_symlink() or os.path.lexists(self.slots / "pending.json"):
            raise ConflictError("independent Watch transition pending")
        state = read_json(self.slots / "active.json", 8192, reject_duplicates=True)
        current, previous = state.get("current"), state.get("previous")
        if not (isinstance(current, str) and re.fullmatch("watch-[a-f0-9]{64}", current)
                and isinstance(previous, dict) and isinstance(previous.get("release"), str)):
            raise ConflictError("invalid or Python Watch release")
        return current

    @property
    def names(self) -> tuple[str, ...]:
        return ("discord-bot",) if self.watch_release() else Services.names

    def check_watch(self) -> None:
        expected = self.watch_release()
        if expected:
            for flag in ("live", "ready"):
                value = self.probe(1, "/health/" + flag)
                if value != {flag: True, "release": expected, "service": "watch-web"}:
                    raise ExternalTemporaryError("independent Watch release mismatch")

    def require_fallback(self) -> None:
        current = self.watch_release()
        if self.cwd == Path("/opt/discordbot"):
            command = self.runner.read(["systemctl", "show", "watch-web", "--property=ExecStart", "--value"],
                                       self.cwd, 10)
            expected = "/opt/watch-relay/watch_slot.py launch" if current else "launch.py watch-web"
            if expected not in command:
                raise ConflictError("Watch unit and release mode differ")
        if current:
            previous = read_json(self.slots / "active.json", 8192, reject_duplicates=True)["previous"]["release"]
            if previous == current or not re.fullmatch("watch-[a-f0-9]{64}", previous):
                raise ConflictError("Watch still needs the current Python fallback")

    def stop(self) -> None:
        self.require_fallback()
        self.check_watch()
        super().stop()

    def start(self) -> None:
        self.require_fallback()
        super().start()

    def stop_for_rollback(self) -> None:
        self.require_fallback()
        super().stop_for_rollback()

    def coherent(self, release: str) -> None:
        super().coherent(release)
        self.check_watch()
