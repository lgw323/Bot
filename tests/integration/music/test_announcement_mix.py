"""Observe actual s16le output. Synthetic channels encode music position and speech separately."""
import asyncio
import audioop
import struct
from unittest.mock import AsyncMock, Mock

import pytest

from discordbot.music.adapters.audio import DiscordAudio, MusicMix
from discordbot.music.adapters.processes import ProcessPool
from discordbot.music.ports.playback import Media
from discordbot.platform.errors import CapacityError
from .conftest import settle
from .test_actor import playing


def stereo(left, right, count=960):
    return struct.pack('<hh', left, right) * count


@pytest.mark.asyncio
async def test_discord_source_keeps_music_cursor_and_first_sample(rig, monkeypatch):
    pool = ProcessPool(rig[7])
    adapter = DiscordAudio(None, 100, pool)
    adapter.voice = Mock()
    # Each frame of the song has a unique value, even under the announcement.
    song = [stereo(10000 + 20*i, 0) for i in range(90)]
    process = Mock(returncode=0, wait=AsyncMock(return_value=0))
    process.stderr.read = AsyncMock(return_value=b'')
    process.stdout.readexactly = AsyncMock(side_effect=[*song, asyncio.IncompleteReadError(b'', 3840)])
    monkeypatch.setattr(asyncio, 'create_subprocess_exec', AsyncMock(return_value=process))
    speech = stereo(0, 7100, 1) + stereo(0, 3000, 23999)
    adapter._speech_pool.run = AsyncMock(return_value=speech)
    callback = Mock()
    try:
        await adapter.start(Media('synthetic', 'song'), 'first', 0, .6, callback)
        await asyncio.wait_for(adapter._decoder, 3)
        source = adapter.voice.play.call_args.args[0]
        before = source.read()
        await adapter.announce(Media('synthetic', 'voice'), 'first')
        output = before + b''.join(source.read() for _ in range(89))
        assert len(output) == 90 * 3840 and source.read() == b''
        voice = audioop.tomono(output, 2, 0, 1)
        onset = 960 + 12000
        assert voice[:onset*2] == bytes(onset*2)
        assert audioop.getsample(voice, 2, onset) == 14200
        assert voice[onset*2:(onset+24000)*2] == audioop.mul(audioop.tomono(speech, 2, 0, 1), 2, 2)
        assert not any(voice[(onset+24000)*2:])
        # 250 ms attack, 500 ms announcement, 100 ms hold and 400 ms recovery.
        for step in range(360):
            offset = step - 4
            gain = (1 if offset < 0 else max(.25, 1 - (offset+1)*.015) if offset < 170
                    else min(1, .25+(offset-169)*.75/80))
            actual = struct.unpack_from('<h', output, step * 960)[0]
            assert abs(actual - (10000 + 20*(step//4))*.6*gain) <= 1.01
        assert audioop.max(output, 2) == 14200
        adapter.voice.play.assert_called_once()
        callback.assert_not_called()
        adapter.voice.play.call_args.kwargs['after'](None)
        await asyncio.sleep(0)
        callback.assert_called_once_with('first', False)
    finally:
        await adapter.stop()
        await pool.close()


def test_loud_mix_mute_adjacent_clips_and_latest_gain():
    mix = MusicMix(.6)
    music = stereo(10000, 0)
    assert mix.offer(stereo(0, 4000, 1440))
    assert not mix.offer(stereo(0, 8000))
    for _ in range(14):
        out = mix.read(music)
    assert struct.unpack_from('<hh', out) == (1500, 8000)
    assert not mix.busy
    for _ in range(4):
        assert struct.unpack_from('<hh', mix.read(music)) == (1500, 0)
    assert mix.offer(stereo(0, 8000, 2880))
    mix.volume = .8
    assert struct.unpack_from('<hh', mix.read(music)) == (2000, 16000)
    mix.volume = 0
    assert mix.read(music) == bytes(3840)
    mix.volume = .8
    for _ in range(27):
        out = mix.read(music)
    assert struct.unpack_from('<hh', out) == (8000, 0)
    mix.volume = 2.
    assert mix.offer(stereo(32767, -32768, 4800))
    for _ in range(13):
        mix.read(music)
    assert audioop.max(mix.read(stereo(32767, -32768)), 2) <= 32761
    mix.close()
    assert not mix.busy and mix.read(music) == b'' and not mix.offer(music)


@pytest.mark.asyncio
@pytest.mark.parametrize('ending', ['skip', 'natural', 'disconnect'])
async def test_end_or_skip_with_late_announcement_never_restarts_successor(rig, ending, caplog):
    actor = rig[0]()
    first = await playing(actor)
    cycle = actor._trace['cycle_id']
    entered, release = asyncio.Event(), asyncio.Event()
    async def delayed(media, attempt):
        assert attempt == first.attempt
        entered.set()
        try:
            await release.wait()
        except asyncio.CancelledError:
            await release.wait()
    rig[3].announce.side_effect = delayed
    try:
        await actor.ask('tts', text='synthetic')
        await asyncio.wait_for(entered.wait(), 1)
        assert actor._trace['cycle_id'] == cycle
        assert actor._trace['audio_attempt'] == first.attempt
        rig[1].value += 5
        assert actor.projection().elapsed == 5
        if ending == 'natural':
            await actor.ask('ended', attempt=first.attempt, failed=False)
        elif ending == 'skip':
            await actor.ask('skip', session_id=first.session_id)
        else:
            await actor.ask('disconnected')
            await actor.ask('connect', channel_id=123)
        await settle(lambda: actor.projection().status == 'playing')
        after = actor.projection()
        assert (actor._trace['cycle_id'] == cycle) == (ending == 'disconnect')
        assert after.current.item_id == ('1' if ending == 'disconnect' else '2')
        assert after.attempt != first.attempt
        release.set()
        await settle(lambda: not actor._retired)
        assert not await actor.ask('ended', attempt=first.attempt, failed=True)
        assert actor.projection().attempt == after.attempt and actor.projection().retry_at is None
        assert rig[3].start.await_count == rig[6].record_start.await_count == 2
        assert rig[4].release.await_count == 2
        assert not any(r.msg == 'music.work_failed' for r in caplog.records)
    finally:
        release.set()


@pytest.mark.asyncio
async def test_late_decode_cannot_reach_replaced_output(rig):
    adapter = DiscordAudio(None, 100, ProcessPool(rig[7]))
    adapter.voice = Mock()
    old = adapter._mix = MusicMix(.6)
    adapter._attempt = 'previous'
    gate = asyncio.Event()
    async def decode(*args, **kwargs):
        await gate.wait()
        return stereo(0, 1500)
    adapter._speech_pool.run = AsyncMock(side_effect=decode)
    pending = asyncio.create_task(adapter.announce(Media('synthetic', 'tts'), 'previous'))
    await settle(lambda: adapter._speech_pool.run.await_count == 1)
    await adapter.stop()
    adapter._mix, adapter._attempt = MusicMix(.7), 'current'
    gate.set()
    await pending
    assert old.closed and not adapter.announcing()
    assert adapter._mix.read(stereo(10000, 0)) == stereo(7000, 0)
    await adapter.stop()


@pytest.mark.asyncio
async def test_prefetched_speech_counts_against_queue_limit(rig):
    actor = rig[0]()
    await playing(actor)
    gate = asyncio.Event()
    async def hold(*args):
        await gate.wait()
    rig[3].announce.side_effect = hold
    rig[3].announcing.return_value = True
    for _ in range(actor.bounds.tts_queue):
        await actor.ask('tts', text='synthetic')
    with pytest.raises(CapacityError):
        await actor.ask('tts', text='synthetic')
    await actor.ask('leave')
    gate.set()
    assert not actor._tts
