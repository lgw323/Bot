"""Actual SDK dispatch stays available while dashboard HTTP edits are pending."""
import asyncio
from dataclasses import replace
from types import SimpleNamespace
from unittest.mock import AsyncMock

import discord
import pytest

from discordbot.music.adapters.discord_ui import build_dashboard
from discordbot.music.adapters.runtime import MusicResource, build_music_cog
from discordbot.platform.errors import ConflictError
from discordbot.platform.executors import BoundedExecutor
from .conftest import song
from .test_discord import interaction
from .test_favorites_dispatch import dispatch
from .test_lifecycle import fake_bot


@pytest.mark.asyncio
@pytest.mark.parametrize('legacy,pinned', [(True, True), (False, False)])
async def test_restart_recovers_only_matching_message_and_restores_sdk_dispatch(rig, tmp_path, legacy, pinned):
    bot, channel = fake_bot()
    client = discord.Client(intents=discord.Intents.none())
    bot.add_view = client.add_view
    state = rig[0]().projection()
    if legacy:
        previous = discord.ui.View(timeout=None)
        actions = ('pause', 'skip', 'leave', 'favorite', 'queue', 'loop', 'autoplay', 'favorites', 'search')
        for index, action in enumerate(actions):
            previous.add_item(discord.ui.Button(label=action, custom_id=f'music:{action}', row=index // 5))
    else:
        previous = build_dashboard(SimpleNamespace(), state)
    components = previous.to_components()
    previous.stop()
    payload = {
        'id': '500', 'type': 0, 'content': 'legacy' if legacy else '',
        'flags': discord.MessageFlags(suppress_notifications=True, components_v2=not legacy).value,
        'embeds': [{'title': '**[ 💤 시스템 대기 모드 ]**'}] if legacy else [], 'components': components,
        'attachments': [], 'pinned': pinned, 'edited_timestamp': None, 'mention_everyone': False, 'tts': False,
        'author': {'id': '88', 'username': 'synthetic', 'discriminator': '0', 'avatar': None, 'bot': True},
    }

    def message(data, origin=channel):
        return discord.Message(state=client._connection, channel=origin, data=data)

    original = message(payload)
    decoys = [
        message(dict(payload, id='901', components=[], embeds=[{'title': 'another service'}])),
        message(dict(payload, id='902', author=dict(payload['author'], id='89'))),
        message(dict(payload, id='903', webhook_id='88')),
        message(dict(payload, id='904'), SimpleNamespace(id=99, guild=channel.guild)),
    ]

    async def pins(**kwargs):
        for item in decoys + ([original] if pinned else []):
            yield item

    async def history(**kwargs):
        assert not pinned, 'a matching pin suffices even outside the recent channel history'
        if kwargs.get('before') is None:
            for index in range(100):
                yield message(dict(payload, id=str(1100 - index), components=[]))
            return
        assert kwargs['before'].id == 1001
        for item in decoys + [original]:
            yield item

    edits = []

    async def edit(channel_id, message_id, *, params):
        assert (channel_id, message_id) == (channel.id, original.id)
        edits.append(params.payload)
        return {**payload, **params.payload, 'content': ''}

    channel.history, channel.pins = history, pins
    client.http.edit_message = AsyncMock(side_effect=edit)
    executor = BoundedExecutor(workers=1, queue_capacity=8, name='dashboard-restart')
    rig[6].list_play_counts.return_value = ()
    runtime = MusicResource(bot, rig[6], rig[1], executor, cache_path=tmp_path/'cache',
        snapshot_path=tmp_path/'synthetic.json', channels={100:55}, master=99,
        provider=rig[5], library=rig[4], audio_factory=lambda _: rig[3])
    runtime.controller.action = AsyncMock()
    try:
        if not pinned:
            await runtime.dashboard(100, state)
            assert 100 not in runtime._dashboard_positions and not edits
            channel.send.assert_not_awaited()
        await asyncio.gather(*(runtime.dashboard(100, state) for _ in range(4)))
        assert len(edits) == 1
        delivery = edits[0]
        assert delivery['flags'] & (1 << 15)
        assert delivery['flags'] & discord.MessageFlags(suppress_notifications=True).value
        assert delivery['components'][0]['type'] == 17
        assert delivery['allowed_mentions']['parse'] == []
        if legacy:
            assert delivery['content'] is None and delivery['embeds'] == [] and delivery['attachments'] == []
        channel.send.assert_not_awaited()
        assert runtime.messages[100].id == original.id and runtime.messages[100].pinned == pinned
        store = client._connection._view_store
        current = runtime.dashboard_views[100]
        assert current.is_persistent() and store._synced_message_views == {original.id: current}
        assert {item.view for item in store._views[original.id].values()} == {current}
        await dispatch(store, interaction(), 'music:favorites', original.id)
        assert runtime.controller.action.await_args.args[1:] == ('favorites', state)
    finally:
        await runtime.stop()
        await executor.close(grace_seconds=2)
        await client.close()


@pytest.mark.asyncio
@pytest.mark.parametrize('confirm_failure', [False, True])
async def test_sdk_create_retries_same_nonce_and_replaces_deleted_panel(rig, tmp_path, confirm_failure):
    bot, channel = fake_bot()
    client = discord.Client(intents=discord.Intents.none())
    channel._get_channel = AsyncMock(return_value=channel)
    channel._state = client._connection
    channel.send = discord.abc.Messageable.send.__get__(channel)
    bot.add_view = client.add_view
    nonces = []
    saved = {}

    async def send(channel_id, *, params):
        data = params.payload
        nonces.append(data['nonce'])
        assert data['enforce_nonce'] and data['flags'] & (1 << 15)
        assert data['allowed_mentions']['parse'] == [] and 'embeds' not in data and data.get('content') is None
        saved.setdefault(data['nonce'], {**data, 'id': str(500 + len(nonces)), 'type': 0, 'content': '',
            'attachments': [], 'embeds': [], 'pinned': False, 'edited_timestamp': None, 'mention_everyone': False})
        if len(nonces) == 1:
            raise TimeoutError('Discord response lost')
        return saved[data['nonce']]

    async def edit(channel_id, message_id, *, params):
        assert channel_id == 55 and message_id == 501
        if confirm_failure:
            raise TimeoutError('confirmation lost')
        return {**saved[nonces[0]], **params.payload, 'content': ''}

    client.http.send_message = AsyncMock(side_effect=send)
    client.http.edit_message = AsyncMock(side_effect=edit)
    rig[6].list_play_counts.return_value = ()
    executor = BoundedExecutor(workers=1, queue_capacity=8, name='dashboard-create')
    runtime = MusicResource(bot, rig[6], rig[1], executor, cache_path=tmp_path/'cache',
        snapshot_path=tmp_path/'synthetic.json', channels={100:55}, master=99,
        provider=rig[5], library=rig[4], audio_factory=lambda _: rig[3])
    state = rig[0]().projection()
    cog = build_music_cog(runtime)
    try:
        permissions = channel.permissions_for
        channel.permissions_for = lambda _: SimpleNamespace(manage_messages=False, read_message_history=False)
        with pytest.raises(ConflictError):
            await runtime.dashboard(100, state)
        client.http.send_message.assert_not_awaited()
        channel.permissions_for = permissions
        with pytest.raises(TimeoutError, match='response lost'):
            await runtime.dashboard(100, state)
        state = replace(state, session_id='new-session', current=song(), status='playing')
        if confirm_failure:
            with pytest.raises(TimeoutError, match='confirmation lost'):
                await runtime.dashboard(100, state)
            assert 501 not in client._connection._view_store._views
        else:
            await runtime.dashboard(100, state)
            current = runtime.dashboard_views[100]
            assert client.http.edit_message.await_args.kwargs['params'].payload['components'] == current.to_components()
        client.http.edit_message.assert_awaited_once()
        assert nonces[0] == nonces[1]
        await cog.on_raw_message_delete(SimpleNamespace(guild_id=100, channel_id=66, message_id=501))
        await cog.on_raw_message_delete(SimpleNamespace(guild_id=100, channel_id=55, message_id=777))
        assert runtime.messages[100].id == 501
        await cog.on_raw_bulk_message_delete(SimpleNamespace(guild_id=100, channel_id=55, message_ids={777, 501}))
        assert 100 not in runtime.dashboard_views and 501 not in client._connection._view_store._views
        await runtime.dashboard(100, replace(state, current=None, status='idle'))
        assert runtime.messages[100].id == 503 and nonces[2] != nonces[1]
        assert client._connection._view_store._synced_message_views == {503: runtime.dashboard_views[100]}
    finally:
        await runtime.stop()
        await executor.close(grace_seconds=2)
        await client.close()


@pytest.mark.asyncio
@pytest.mark.parametrize('transport_failure,rate_limit_wait', [(False, 0), (True, 0), (False, 5.1)])
async def test_dashboard_dispatch_survives_pending_and_failed_sdk_edit(rig, tmp_path, transport_failure, rate_limit_wait):
    bot, channel = fake_bot()
    client = discord.Client(intents=discord.Intents.none())
    store = client._connection._view_store
    bot.add_view = client.add_view
    payload = {'id': '500', 'type': 0, 'content': '', 'attachments': [], 'embeds': [],
               'edited_timestamp': None, 'pinned': False, 'mention_everyone': False, 'tts': False}
    message = discord.Message(state=client._connection, channel=channel, data=payload)
    entered, release = asyncio.Event(), asyncio.Event()

    async def edit(*args, **kwargs):
        entered.set()
        # The SDK can wait past five seconds for a bucket reset before an edit returns.
        await asyncio.sleep(rate_limit_wait)
        await release.wait()
        if transport_failure:
            raise RuntimeError('synthetic transport failure')
        return payload

    client.http.edit_message = AsyncMock(side_effect=edit)
    rig[6].list_play_counts.return_value = ()
    executor = BoundedExecutor(workers=1, queue_capacity=8, name='dashboard-dispatch')
    runtime = MusicResource(bot, rig[6], rig[1], executor, cache_path=tmp_path/'cache',
        snapshot_path=tmp_path/'synthetic.json', channels={100:55}, master=99,
        provider=rig[5], library=rig[4], audio_factory=lambda _: rig[3])
    runtime.controller.action = AsyncMock()
    old_state = rig[0]().projection()
    new_state = replace(old_state, current=song(), session_id='synthetic-session', status='playing')
    old = build_dashboard(runtime.controller, old_state)
    client.add_view(old, message_id=message.id)
    runtime.messages[100] = message
    runtime.dashboard_views[100] = old
    refresh = asyncio.create_task(runtime.dashboard(100, new_state))
    try:
        await asyncio.wait_for(entered.wait(), 2)
        request = interaction()
        await dispatch(store, request, 'music:favorites', message.id)
        assert runtime.controller.action.await_args.args[1:] == ('favorites', old_state)
        assert not old.is_finished()
        release.set()
        if transport_failure:
            with pytest.raises(RuntimeError, match='synthetic transport failure'):
                await refresh
        else:
            await refresh
        current = runtime.dashboard_views[100]
        assert store._synced_message_views == {message.id: current}
        if transport_failure:
            assert current is old and not old.is_finished()
        else:
            assert current is not old and old.is_finished()
            old.stop()  # repeated stale cleanup cannot remove replacement handlers
        await dispatch(store, interaction(), 'music:favorites', message.id)
        expected = old_state if transport_failure else new_state
        assert runtime.controller.action.await_args.args[1:] == ('favorites', expected)
        assert {item.view for item in store._views[message.id].values()} == {current}
    finally:
        release.set()
        await asyncio.gather(refresh, return_exceptions=True)
        await runtime.stop()
        await executor.close(grace_seconds=2)
        await client.close()
