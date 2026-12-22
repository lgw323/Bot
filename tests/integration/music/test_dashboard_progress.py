"""Checkpoint and Discord edit budgets with a synthetic voice clock and channel."""
import asyncio
from dataclasses import replace
from types import SimpleNamespace
from unittest.mock import AsyncMock

import discord
import pytest

from discordbot.music.adapters.discord_ui import MusicController, build_dashboard
from discordbot.music.adapters.runtime import MusicResource
from discordbot.platform.executors import BoundedExecutor
from .conftest import song
from .test_actor import playing
from .test_discord import interaction
from .test_lifecycle import fake_bot


@pytest.mark.asyncio
async def test_periodic_progress_budget_and_event_updates(rig, tmp_path):
    bot, channel = fake_bot()
    clock, repo = rig[1], rig[6]
    repo.get_volume.return_value = None
    repo.list_play_counts.return_value = ()
    executor = BoundedExecutor(workers=1, queue_capacity=8, name="progress-budget")
    runtime = MusicResource(bot, repo, clock, executor, cache_path=tmp_path/"cache",
                            snapshot_path=tmp_path/"state.json", channels={100:55}, master=99,
                            provider=rig[5], library=rig[4], audio_factory=lambda _: rig[3])
    runtime.snapshots.save = AsyncMock()
    edit = channel.send.return_value.edit

    async def flush():
        while runtime._refresh_task is not None:
            await asyncio.wait_for(asyncio.shield(runtime._refresh_task), 2)

    async def ticks(count):
        for _ in range(count):
            clock.value += 10
            await runtime.ready()
            await flush()

    try:
        actor = await runtime.actor(100)
        await runtime.ready()
        await flush()
        await ticks(6)
        assert (repo.list_play_counts.await_count, runtime.snapshots.save.await_count) == (1, 1)
        assert channel.send.await_count == 1 and edit.await_count == 0

        state = await playing(actor)
        await flush()
        assert edit.await_count == 1
        snapshots = runtime.snapshots.save.await_count
        ranking_reads = repo.list_play_counts.await_count
        await ticks(6)
        assert runtime.snapshots.save.await_count == snapshots + 6
        assert repo.list_play_counts.await_count == ranking_reads
        assert edit.await_count == 4
        await actor.ask("pause", session_id=state.session_id)
        await flush()
        assert edit.await_count == 5
        paused_counts = (repo.list_play_counts.await_count, runtime.snapshots.save.await_count)
        await ticks(6)
        assert (repo.list_play_counts.await_count, runtime.snapshots.save.await_count) == paused_counts
        assert edit.await_count == 5

        await actor.ask("resume", session_id=state.session_id)
        await flush()
        assert edit.await_count == 6
    finally:
        await runtime.stop()
        await executor.close(grace_seconds=2)


@pytest.mark.asyncio
async def test_unknown_duration_elapsed_freezes_on_pause_and_survives_restore(rig):
    actor = rig[0]()
    track = replace(song(), duration=0)
    state = await playing(actor, (track,))
    rig[1].value += 45
    await actor.ask("pause", session_id=state.session_id)
    rig[1].value += 10
    checkpoint = actor.projection()
    assert checkpoint.elapsed == 45
    restored = rig[0]()
    await restored.ask("restore", identity="checkpoint", data=checkpoint.legacy(), paused=True)
    assert restored.projection().elapsed == 45


@pytest.mark.asyncio
async def test_concurrent_autoplay_clicks_toggle_in_actor_order(rig):
    actor = rig[0]()
    await actor.ask("autoplay", enabled=True)
    revision = actor.projection().revision
    await asyncio.gather(actor.ask("autoplay"), actor.ask("autoplay"))
    assert actor.projection().autoplay and actor.projection().revision == revision + 2
    await actor.ask("autoplay")
    assert not actor.projection().autoplay


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["pause", "skip", "favorite", "loop", "autoplay", "volume", "leave"])
@pytest.mark.parametrize("id_in_data", [True, False])
async def test_delayed_click_after_track_replacement_keeps_its_original_intent(rig, action, id_in_data):
    actor = rig[0]()
    state = await playing(actor)
    controller = MusicController(AsyncMock(return_value=actor), rig[6], rig[1], {100:55}, 99)
    controller.action = AsyncMock()
    previous = build_dashboard(controller, state)
    new_state = replace(state, current=song(2), session_id="next-session", generation=state.generation + 1)
    current = build_dashboard(controller, new_state)
    client = discord.Client(intents=discord.Intents.none())
    store = client._connection._view_store
    _, channel = fake_bot()
    key = "music:" + action

    async def click(view):
        request = interaction()
        payload = {"id": "500", "type": 0, "flags": 1 << 15, "content": "", "pinned": False,
                   "components": view.to_components(), "attachments": [], "embeds": [], "tts": False,
                   "edited_timestamp": None, "mention_everyone": False}
        request.message = discord.Message(state=client._connection, channel=channel, data=payload)
        request.data = {"custom_id": key, "component_type": 2}
        if id_in_data:
            request.data["id"] = next(item.id for item in view.walk_children()
                                      if getattr(item, "custom_id", None) == key)
        store.dispatch_view(2, key, request)
        await asyncio.wait_for(asyncio.gather(*tuple(store._ViewStore__tasks)), 2)
        return request

    try:
        store.add_view(previous, 500)
        store.add_view(current, 500)
        previous.stop()
        store.add_view(current, 500)
        stale = await click(previous)
        controller.action.assert_not_awaited()
        assert stale.response.send_message.await_args.kwargs["ephemeral"]
        await click(current)
        assert controller.action.await_args.args[1:] == (action, new_state)
    finally:
        current.stop()
        await controller.stop()
        await client.close()


@pytest.mark.asyncio
async def test_cleanup_only_targets_identified_unpinned_duplicate_dashboards(rig, tmp_path):
    bot, channel = fake_bot()
    channel.permissions_for = lambda _: SimpleNamespace(manage_messages=True, read_message_history=True)
    channel.purge = AsyncMock()
    rig[6].list_play_counts.return_value = ()
    executor = BoundedExecutor(workers=1, queue_capacity=8, name="dashboard-cleanup")
    runtime = MusicResource(bot, rig[6], rig[1], executor, cache_path=tmp_path/"cache",
                            snapshot_path=tmp_path/"state.json", channels={100:55}, master=99,
                            provider=rig[5], library=rig[4], audio_factory=lambda _: rig[3])
    actor = rig[0]()
    try:
        await runtime.dashboard(100, actor.projection())
        check = channel.purge.await_args.kwargs["check"]
        matching = SimpleNamespace(id=501, channel=channel, author=bot.user, webhook_id=None, pinned=False,
                                   flags=discord.MessageFlags(components_v2=True), embeds=[],
                                   components=runtime.dashboard_views[100].children)
        assert check(matching)
        for changes in ({"id":500}, {"pinned":True}, {"author":SimpleNamespace(id=89)},
                        {"components":[]}, {"webhook_id":4}):
            assert not check(SimpleNamespace(**{**vars(matching), **changes}))
        await runtime.dashboard(100, await playing(actor))
        assert channel.purge.await_count == 1
    finally:
        await runtime.stop()
        await executor.close(grace_seconds=2)
