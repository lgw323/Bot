import asyncio
import logging
import json
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock
from dataclasses import replace

import pytest

from discordbot.music.adapters.processes import ProcessPool
from discordbot.operations.adapters.discord_logging import notice
from discordbot.platform.telemetry import JsonEventFormatter
from operations.test_discord_logging import fixture, record
from .conftest import settle, song

pytestmark = pytest.mark.asyncio


def events(caplog):
    return [r.fields for r in caplog.records if r.msg == 'music.playback_progress']


async def test_first_retry_is_not_success_until_started(rig, caplog):
    caplog.set_level(logging.INFO)
    make, _, sleeper, audio, library, *_ = rig
    acquire = library.acquire.side_effect
    library.acquire.side_effect = [RuntimeError('PRIVATE'), acquire(song())]
    gate = asyncio.Event()
    async def wait(*args):
        await gate.wait()
    audio.start.side_effect = wait
    actor = make()
    await actor.ask('connect', channel_id=1)
    await actor.ask('enqueue', tracks=(song(),))
    await settle(lambda: bool(sleeper.pending))
    sleeper.wake(3)
    await settle(lambda: audio.start.await_count == 1)
    assert [e['playback_phase'] for e in events(caplog)] == ['scheduled', 'retrying', 'prepared']
    gate.set()
    await settle(lambda: actor.projection().status == 'playing')
    assert events(caplog)[-1]['playback_phase'] == 'started'
    works = [r.fields for r in caplog.records if r.msg == 'music.work_started' and r.fields['stage'] == 'prepare']
    assert [e['attempt_number'] for e in works] == [1, 2]
    assert len({e['work_id'] for e in works}) == 2
    assert {e['cycle_id'] for e in works + events(caplog)} == {works[0]['work_id']}


async def test_real_failure_path_and_single_card_with_private_details(rig, monkeypatch, caplog):
    caplog.set_level(logging.INFO)
    owner, now, channel = fixture()
    message = SimpleNamespace(id=37, edit=AsyncMock())
    channel.send.return_value = message
    owner.authorize_detail = Mock(side_effect=[True, False, True])
    log = logging.getLogger('discordbot.music')
    log.addHandler(owner.handler)
    pool = ProcessPool(rig[7])
    process = Mock(returncode=1, wait=AsyncMock(return_value=1))
    process.stdout.read = AsyncMock(return_value=b'')
    process.stderr.read = AsyncMock(side_effect=[b'HTTP Error 403 PRIVATE https://PRIVATE', b''])
    monkeypatch.setattr(asyncio, 'create_subprocess_exec', AsyncMock(return_value=process))
    original = rig[4].acquire.side_effect
    async def acquire(track):
        if rig[4].acquire.await_count == 1:
            await pool.run(['PRIVATE'], seconds=10, name='acquire')
        return original(track)
    rig[4].acquire.side_effect = acquire
    actor = rig[0]()
    try:
        await actor.ask('connect', channel_id=1)
        await actor.ask('enqueue', tracks=(song(title='PRIVATE'),))
        await settle(lambda: bool(rig[2].pending))
        row = next(r for r in caplog.records if r.msg == 'music.work_failed')
        encoded = JsonEventFormatter().format(row)
        fields = json.loads(encoded)
        assert fields['stack_symbols'] == ['MusicActor._work.run', 'ProcessPool.run']
        assert fields['cycle_id'] == fields['work_id'] and fields['attempt_number'] == 1
        assert 'PRIVATE' not in encoded and 'http_status' not in fields
        await owner.deliver_one()
        payload = channel.send.call_args.kwargs
        body = payload['embed'].description
        assert body.startswith('재생 지연 · 재시도 예약 (3초 후)')
        assert 'ProcessPool.run (' in body and f'MusicActor._work.run (discordbot/music/application/actor.py:{row.lineno})' in body
        assert 'KST' in body and '실제 HTTP 응답 미확인' in body and '1/3' in body
        assert 'PRIVATE' not in body and fields['work_id'] not in body
        button = payload['view'].children[0]
        interaction = SimpleNamespace(user=SimpleNamespace(id=1), message=message, channel_id=42, response=AsyncMock())
        for allowed in (True, False):
            await button.callback(interaction)
            call = interaction.response.send_message.call_args
            detail = call.args[0]
            assert call.kwargs['ephemeral'] is True and (fields['work_id'] in detail) == allowed
            assert 'PRIVATE' not in detail and 'https:' not in detail
            if allowed:
                assert 'child_exit_code: 1' in detail and 'UTC' in detail and 'ProcessPool.run' in detail
        rig[2].wake(3)
        await settle(lambda: actor.projection().status == 'playing')
        now[0] = 6
        await owner.deliver_one()
        assert '재생 시작 신호 확인' in message.edit.call_args.kwargs['embed'].description
        assert channel.send.await_count == message.edit.await_count == 1
        now[0] = 601
        await button.callback(interaction)
        assert fields['work_id'] not in interaction.response.send_message.call_args.args[0]
        assert owner.authorize_detail.call_count == 3
        assert rig[3].start.await_count == 1 and rig[4].acquire.await_count == 2
        row.fields.update(http_status=403, stack_symbols=['PRIVATE', 'PRIVATE'])
        assert 'HTTP 403 응답 확인' in notice(row).description
        assert 'PRIVATE' not in repr(notice(row))
    finally:
        log.removeHandler(owner.handler)
        await owner.stop()
        await pool.close()


async def test_exhaustion_followed_by_same_url_and_loop_have_distinct_cycles(rig, caplog):
    caplog.set_level(logging.INFO)
    actor = rig[0]()
    acquire = rig[4].acquire.side_effect
    second = replace(song(), item_id='2')
    rig[4].acquire.side_effect = [RuntimeError('PRIVATE')] * 3 + [acquire(second), acquire(second)]
    await actor.ask('connect', channel_id=1)
    await asyncio.gather(actor.ask('enqueue', tracks=(song(),)), actor.ask('enqueue', tracks=(second,)))
    for delay in (3, 8):
        await settle(lambda: any(n == delay for n, _ in rig[2].pending))
        rig[2].wake(delay)
    await settle(lambda: actor.projection().status == 'playing')
    current = actor.projection()
    assert current.current == second
    await actor.ask('loop')
    await actor.ask('ended', attempt=current.attempt, failed=False)
    await settle(lambda: actor.projection().status == 'playing')
    assert actor.projection().current == second
    failures = [r.fields for r in caplog.records if r.msg == 'music.work_failed']
    assert [r['attempt_number'] for r in failures] == [1, 2, 3]
    assert len({r['work_id'] for r in failures}) == 3
    exhausted = next(e for e in events(caplog) if e['playback_phase'] == 'exhausted')
    assert {r['cycle_id'] for r in failures} == {exhausted['cycle_id']}
    starts = [e['cycle_id'] for e in events(caplog) if e['playback_phase'] == 'started']
    assert len(set(starts)) == 2 and exhausted['cycle_id'] not in starts
    owner, _, channel = fixture()
    try:
        for record in caplog.records:
            owner.handler.emit(record)
        await owner.deliver_one()
        assert '3회 소진' in channel.send.call_args.kwargs['embed'].description
        assert len(owner.queue) == 0 and channel.send.await_count == 1
    finally:
        await owner.stop()


async def test_late_result_skip_and_leave_do_not_recover(rig, caplog):
    caplog.set_level(logging.INFO)
    actor = rig[0]()
    await actor.ask('connect', channel_id=1)
    rig[4].acquire.side_effect = RuntimeError('PRIVATE')
    await actor.ask('enqueue', tracks=(song(), song(2)))
    await settle(lambda: bool(rig[2].pending))
    late = events(caplog)[-1]
    await actor.ask('skip', session_id=actor.projection().session_id)
    await settle(lambda: len(rig[2].pending) == 2)
    assert not await actor.ask('result', name='retry', token=late['work_id'], value=None, error=None)
    await actor.ask('leave')
    assert [e['playback_phase'] for e in events(caplog)] == ['scheduled', 'skipped', 'scheduled', 'cancelled']
    assert events(caplog)[-1]['cycle_id'] != late['cycle_id']
    rig[3].start.assert_not_called()


@pytest.mark.parametrize('send_timeout', [True, False])
async def test_uncertain_send_or_deleted_edit_never_resends_or_replays(rig, caplog, send_timeout):
    caplog.set_level(logging.INFO)
    owner, now, channel = fixture()
    message = SimpleNamespace(id=7, edit=AsyncMock(side_effect=LookupError('deleted')))
    channel.send.return_value = message
    if send_timeout:
        channel.send.side_effect = TimeoutError('uncertain')
    actor = rig[0]()
    rig[4].acquire.side_effect = RuntimeError('PRIVATE')
    log = logging.getLogger('discordbot.music')
    log.addHandler(owner.handler)
    try:
        await actor.ask('connect', channel_id=1)
        await actor.ask('enqueue', tracks=(song(),))
        await settle(lambda: bool(rig[2].pending))
        await owner.deliver_one()
        await actor.ask('leave')
        now[0] = 6
        await owner.deliver_one()
        assert channel.send.await_count == 1 and message.edit.await_count == int(not send_timeout)
        assert not owner.queue and owner.failures == 1 and owner.retries == 0
        assert rig[4].acquire.await_count == 1
        rig[3].start.assert_not_called()
    finally:
        log.removeHandler(owner.handler)
        await owner.stop()


async def test_decoder_and_callback_share_actor_card_and_ignore_stale_callback(rig, caplog):
    caplog.set_level(logging.INFO)
    owner, _, _ = fixture()
    log = logging.getLogger('discordbot.music')
    log.addHandler(owner.handler)
    actor = rig[0]()
    try:
        await actor.ask('connect', channel_id=1)
        await actor.ask('enqueue', tracks=(song(), song(2)))
        await settle(lambda: actor.projection().status == 'playing')
        first = actor.projection()
        assert not owner.queue
        logging.getLogger('discordbot.music.adapters.audio').warning(
            'music.decoder_failed', extra={'fields': {'stage': 'pcm_decode', 'work_id': first.attempt}})
        notify = rig[3].start.await_args.args[-1]
        notify(first.attempt, True)
        await settle(lambda: bool(rig[2].pending))
        assert len(owner.queue) == 1 and '재시도 예약' in owner.queue[0].description
        await actor.ask('skip', session_id=first.session_id)
        await settle(lambda: actor.projection().status == 'playing')
        notify(first.attempt, True)
        assert len(owner.queue) == 1 and '건너뜀' in owner.queue[0].description
    finally:
        log.removeHandler(owner.handler)
        await owner.stop()


async def test_cause_groups_revalidated_after_json_roundtrip(rig, caplog):
    from discordbot.platform.diagnostics import safe_exception_fields
    caplog.set_level(logging.INFO)
    actor = rig[0]()
    pool = ProcessPool(rig[7])
    await pool.close()
    async def broken(_):
        try:
            await pool.run(['PRIVATE'], seconds=1)
        except Exception as cause:
            raise RuntimeError('PRIVATE') from cause
    rig[4].acquire.side_effect = broken
    await actor.ask('connect', channel_id=1)
    await actor.ask('enqueue', tracks=(song(),))
    await settle(lambda: bool(rig[2].pending))
    record = next(r for r in caplog.records if r.msg == 'music.work_failed')
    record.fields = json.loads(JsonEventFormatter().format(record))
    safe = safe_exception_fields(record.fields)
    assert safe['frame_causes'] == (0, 1)
    assert safe['stack_symbols'] == ('MusicActor._work.run', 'ProcessPool.run')
    detail = str(notice(record).playback.details)
    assert '[0 RuntimeError]' in detail and '[1 CapacityError]' in detail and '생략' in detail
    assert 'PRIVATE' not in detail
    record.fields.update(stack_symbols=['ProcessPool.run', 'PRIVATE'], frame_causes=[1, True])
    safe = safe_exception_fields(record.fields)
    assert safe['stack_symbols'] == (None, None) and 'frame_causes' not in safe
    assert 'actor.py:' in notice(record).description and 'PRIVATE' not in repr(notice(record))


async def test_final_edit_after_rate_limit_keeps_both_cycles_and_never_reposts():
    import discord
    owner, now, channel = fixture()
    message = SimpleNamespace(id=7, edit=AsyncMock(side_effect=[discord.RateLimited(1), None]))
    channel.send.return_value = message
    def emit(cycle, phase, attempt):
        event = 'music.work_failed' if phase == 'failed' else 'music.playback_progress'
        owner.handler.emit(record(logging.WARNING, 'discordbot.music.application.actor', event, {
            'cycle_id': cycle * 32, 'work_id': str(attempt) * 32, 'stage': 'prepare',
            'attempt_number': attempt, 'playback_phase': phase}))
    try:
        emit('a', 'failed', 1)
        await owner.deliver_one()
        emit('a', 'failed', 2)
        emit('a', 'failed', 3)
        emit('a', 'exhausted', 3)
        emit('a', 'started', 1)
        emit('b', 'failed', 1)
        assert len(owner.queue) == 2
        for tick in (6, 12):
            now[0] = tick
            await owner.deliver_one()
        assert channel.send.await_count == 1 and message.edit.await_count == 2
        assert '3회 소진' in message.edit.call_args.kwargs['embed'].description
        assert len(owner.queue) == 1 and owner.queue[0].playback.cycle == 'b' * 32
    finally:
        await owner.stop()
