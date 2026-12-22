"""Synthetic voice, messages and member state only."""
import asyncio
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

from discordbot.music.adapters.audio import DiscordAudio
from discordbot.music.adapters.discord_ui import build_clear_confirmation, build_volume_modal
from discordbot.music.adapters.processes import ProcessPool
from discordbot.music.adapters.runtime import build_music_cog
from discordbot.music.domain.pages import SongPages
from discordbot.platform.errors import AuthorizationError

from .conftest import settle, song
from .test_actor import playing
from .test_discord import controller, interaction
from .test_request_recovery import message
from .test_volume_control import submit

pytestmark = pytest.mark.asyncio


async def test_search_is_passive_and_final_selection_reads_current_voice(rig):
    control, actor = controller(rig)
    request = interaction()
    try:
        await control.request(request, 'synthetic')
        rig[3].connect.assert_not_called()
        view = request.edit_original_response.await_args.kwargs['view']
        view.selected = {'1'}
        selected = interaction(voice=456)
        selected.id += 1
        await view.perform(selected, 'add')
        assert actor.projection().voice_channel_id == 456
        assert actor.projection().current is not None
    finally:
        await control.stop()


@pytest.mark.parametrize('kind', ['caption', 'suffix', 'multiple', 'file', 'bad_host'])
async def test_shared_links_remain_untouched(rig, kind):
    control, actor = controller(rig)
    item = message()
    if kind == 'caption':
        item.content = 'text ' + item.content
    if kind == 'suffix':
        item.content += ' text'
    if kind == 'multiple':
        item.content += ' ' + item.content
    if kind == 'file':
        item.attachments = [object()]
    if kind == 'bad_host':
        item.content = 'https://youtube.com.invalid/watch?v=one'
    try:
        await control.message(item)
        rig[5].lookup.assert_not_called()
        rig[3].connect.assert_not_called()
        item.delete.assert_not_called()
        item.channel.send.assert_not_called()
        assert not actor.projection().current
    finally:
        await control.stop()


async def test_concurrent_requests_cannot_steal_voice_even_as_master(rig):
    control, actor = controller(rig)
    first, second = message(), message()
    second.id += 1
    second.author = interaction(user=99, voice=456).user
    second.author.bot = False
    rig[5].lookup.side_effect = [(song(),), (song(2),)]
    try:
        await asyncio.gather(control.message(first), control.message(second))
        assert actor.projection().voice_channel_id == 123
        assert actor.projection().current == song() and not actor.projection().queue
        first.delete.assert_awaited_once()
        second.delete.assert_not_called()
        assert '음성 채널' in second.channel.send.await_args.args[0]
    finally:
        await control.stop()


@pytest.mark.parametrize('action', ['pause', 'loop', 'skip', 'autoplay', 'leave'])
async def test_other_channel_cannot_mutate_player(rig, action):
    control, actor = controller(rig)
    await playing(actor)
    await settle(lambda: 'start' not in actor._jobs)
    state = actor.projection()
    try:
        await control.action(interaction(voice=456), action, state)
        assert actor.projection() == state
    finally:
        await control.stop()


async def test_announcement_does_not_restart_song(rig):
    actor = rig[0]()
    first = await playing(actor)
    await actor.ask('tts', text='synthetic')
    await settle(lambda: rig[3].announce.await_count == 1 or actor.projection().status == 'tts')
    assert actor.projection().attempt == first.attempt
    assert actor.projection().status == 'playing'
    rig[3].stop.assert_not_called()
    rig[6].record_start.assert_awaited_once()


async def test_live_empty_check_requires_known_bots_and_no_playback(rig):
    bot = Mock()
    guild = bot.get_guild.return_value
    adapter = DiscordAudio(bot, 100, ProcessPool(rig[7]))
    voice = adapter.voice = guild.voice_client
    channel = guild.me.voice.channel = voice.channel
    channel.id, channel.voice_states = 123, {9: object()}
    voice.is_playing.return_value = voice.is_paused.return_value = False
    guild.get_member.return_value = None
    assert not adapter.voice_idle(123)
    guild.get_member.return_value = SimpleNamespace(bot=False)
    assert not adapter.voice_idle(123)
    guild.get_member.return_value.bot = True
    assert adapter.voice_idle(123)
    for method in (voice.is_playing, voice.is_paused):
        method.return_value = True
        assert not adapter.voice_idle(123)
        method.return_value = False
    with pytest.raises(AuthorizationError):
        adapter.voice_idle(456)


@pytest.mark.parametrize('busy', ['human', 'unknown', 'paused', 'retry', 'preparing'])
async def test_master_cannot_move_busy_or_unverified_session(rig, busy):
    control, actor = controller(rig)
    gate = asyncio.Event()
    try:
        await actor.ask('connect', channel_id=123)
        if busy in ('human', 'unknown'):
            rig[3].voice_idle.return_value = False if busy == 'human' else None
        elif busy == 'preparing':
            async def wait(track):
                await gate.wait()
            rig[4].acquire.side_effect = wait
            await actor.ask('enqueue', tracks=(song(),))
        else:
            first = await playing(actor, (song(),))
            if busy == 'paused':
                await actor.ask('pause', session_id=first.session_id)
            else:
                await actor.ask('ended', attempt=first.attempt, failed=True)
        rig[3].connect.reset_mock()
        with pytest.raises(AuthorizationError):
            await control.voice(actor, interaction(user=99, voice=456).user)
        rig[3].connect.assert_not_called()
        assert actor.projection().voice_channel_id == 123
    finally:
        await control.stop()


async def test_requester_leaves_during_connect_preserves_message(rig):
    control, actor = controller(rig)
    item = message()
    async def move(channel):
        item.author.voice = None
    rig[3].connect.side_effect = move
    try:
        await control.message(item)
        item.delete.assert_not_called()
        assert actor.projection().current is None and not actor.projection().queue
        assert '음성 채널' in item.channel.send.await_args.args[0]
    finally:
        await control.stop()


async def test_live_access_rechecked_in_mailbox_modal_and_confirmation(rig):
    control, actor = controller(rig)
    await playing(actor)
    await settle(lambda: 'start' not in actor._jobs)
    state = actor.projection()
    modal = build_volume_modal(control, state, 99)
    view = build_clear_confirmation(control, SongPages(100, 10, 180, state.queue, state.revision))
    try:
        request = interaction()
        posted = actor.post('loop', guard=control.guard(actor, request, state))
        request.user.voice = None
        with pytest.raises(AuthorizationError):
            await posted
        button = next(x for x in view.walk_children() if getattr(x, 'custom_id', '') == 'music:clear:True')
        await button.callback(request)
        control.master = 77
        await submit(modal, interaction(user=99, voice=None), '80')
        rig[6].set_volume.assert_not_called()
        assert actor.projection() == state
        await control.action(interaction(user=77, voice=456), 'pause', state)
        assert actor.projection().status == 'paused'
    finally:
        modal.stop()
        view.stop()
        await control.stop()


async def test_join_event_deduplicates_and_failure_is_not_music_failure(rig, caplog):
    actor = rig[0]()
    first = await playing(actor)
    member = SimpleNamespace(guild=SimpleNamespace(id=100), display_name='synthetic', id=10, bot=False)
    channel = SimpleNamespace(id=123, members=[member])
    bot = SimpleNamespace(user=SimpleNamespace(id=50), get_channel=lambda _: channel)
    cog = build_music_cog(SimpleNamespace(actors={100:actor}, bot=bot, tts_enabled=True))
    rig[4].speech.side_effect = TimeoutError('private-fixture')
    after = SimpleNamespace(channel=channel)
    await cog.on_voice_state_update(member, SimpleNamespace(channel=None), after)
    await cog.on_voice_state_update(member, after, after)
    await settle(lambda: 'tts' not in actor._jobs)
    rig[4].speech.assert_awaited_once_with('synthetic님이 입장하셨습니다.')
    assert actor.projection().attempt == first.attempt and actor.projection().retry_at is None
    assert actor._error is None and 'private-fixture' not in caplog.text
    assert not any(r.msg == 'music.work_failed' for r in caplog.records)


async def test_idle_announcement_respects_mute(rig):
    actor = rig[0]()
    await actor.ask('connect', channel_id=123)
    await actor.ask('volume', value=0.)
    await actor.ask('tts', text='synthetic')
    await settle(lambda: actor.projection().status == 'tts')
    assert rig[3].start.await_args.args[3] == 0
    await actor.ask('volume', value=.6)
    rig[3].set_volume.assert_awaited_once_with(2.)
    assert actor.projection().volume == .6
