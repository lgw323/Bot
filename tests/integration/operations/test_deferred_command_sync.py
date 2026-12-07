"""Gateway event ordering for command registration, without a Discord connection."""
import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from discordbot.operations.adapters.hosting import DeferredMusic
from discordbot.platform.clock import SystemClock
from discordbot.platform.tasks import TaskSupervisor


@pytest.fixture
def rig():
    listeners = {}
    music = SimpleNamespace(start=AsyncMock(), stop=AsyncMock(), error=None)
    bot = SimpleNamespace(tree=SimpleNamespace(sync=AsyncMock()),
                          add_listener=lambda fn, name: listeners.__setitem__(name, fn),
                          remove_listener=lambda fn, name: listeners.pop(name, None))
    supervisor = TaskSupervisor(capacity=2, history_capacity=8, clock=SystemClock())
    return DeferredMusic(music, bot, supervisor), listeners


@pytest.mark.asyncio
@pytest.mark.parametrize("retry_event", ["on_resumed", "on_ready"])
async def test_retry_only_command_sync_after_later_gateway_event(rig, retry_event):
    deferred, listeners = rig
    sync = deferred.bot.tree.sync
    sync.side_effect = [RuntimeError("registration failed"), []]
    await deferred.start()
    try:
        await listeners["on_resumed"]()
        assert deferred.work is None
        await listeners["on_ready"]()
        with pytest.raises(RuntimeError, match="registration failed"):
            await deferred.work
        assert deferred.failed and not deferred.started

        await listeners[retry_event]()
        attempt = deferred.work
        await listeners["on_resumed"]()
        await listeners["on_ready"]()
        assert deferred.work is attempt
        await attempt
        assert deferred.started and not deferred.failed
        await listeners["on_ready"]()
        assert deferred.work is attempt
        deferred.music.start.assert_awaited_once_with()
        assert sync.await_count == 2
    finally:
        await deferred.stop()


@pytest.mark.asyncio
async def test_failed_music_initialization_keeps_its_cleanup_boundary(rig):
    deferred, listeners = rig
    deferred.music.start.side_effect = RuntimeError("music initialization failed")
    await deferred.start()
    try:
        await listeners["on_ready"]()
        attempt = deferred.work
        with pytest.raises(RuntimeError, match="music initialization failed"):
            await attempt
        await listeners["on_resumed"]()
        await listeners["on_ready"]()
        assert deferred.work is attempt
        assert deferred.failed and not deferred.started
        deferred.music.start.assert_awaited_once_with()
        deferred.bot.tree.sync.assert_not_awaited()
    finally:
        await deferred.stop()


@pytest.mark.asyncio
async def test_shutdown_cancels_active_sync_and_rejects_queued_callbacks(rig):
    deferred, listeners = rig
    syncing = asyncio.Event()

    async def wait_for_shutdown():
        syncing.set()
        await asyncio.Event().wait()

    deferred.bot.tree.sync.side_effect = wait_for_shutdown
    await deferred.start()
    ready, resumed = listeners["on_ready"], listeners["on_resumed"]
    await ready()
    await asyncio.wait_for(syncing.wait(), timeout=2)
    attempt = deferred.work

    async def cleanup():
        await ready()
        await resumed()
        assert deferred.work is attempt

    deferred.music.stop.side_effect = cleanup
    await deferred.stop()
    await ready()
    await resumed()
    assert not listeners and attempt.cancelled() and deferred.work is attempt
    deferred.music.start.assert_awaited_once_with()
    deferred.bot.tree.sync.assert_awaited_once_with()
    deferred.music.stop.assert_awaited_once_with()
