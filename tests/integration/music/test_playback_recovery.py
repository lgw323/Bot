import asyncio

import discord
import pytest

from discordbot.music.adapters.discord_ui import build_dashboard
from discordbot.music.domain.model import Bounds
from discordbot.platform.errors import CapacityError, ConflictError, ValidationError
from .conftest import settle, song
from .test_actor import playing
from .test_discord import controller

pytestmark = pytest.mark.asyncio


@pytest.mark.parametrize("result,error", [
    ((song(3), song(4)), CapacityError),
    ((song(2),), ConflictError),
    (TimeoutError("synthetic"), ValidationError),
])
async def test_rejected_lookup_preserves_queue_and_allows_retry(rig, result, error):
    actor = rig[0](bounds=Bounds(queue=2))
    first = await playing(actor)
    rig[5].lookup.side_effect = [result, (song(3),)]
    request = dict(request_id="retry", query="https://example.invalid/3", requester_id=10)
    pending = await actor.ask("lookup", **request)
    with pytest.raises(error):
        await pending
    assert actor.projection().session_id == first.session_id
    assert actor.projection().queue == first.queue
    retry = await actor.ask("lookup", **request)
    assert await retry == (song(3),)
    assert actor.projection().queue == (song(2), song(3))


async def test_empty_lookup_preserves_pending_autoplay_and_request_retry(rig):
    actor = rig[0]()
    entered, release = asyncio.Event(), asyncio.Event()

    async def lookup(query, requester, *, limit):
        if query.startswith("ytsearch10:"):
            entered.set()
            await release.wait()
            return (song(2, "Different melody"),)
        return (song(3),) if release.is_set() else ()

    rig[5].lookup.side_effect = lookup
    first = await playing(actor, (song(),))
    await actor.ask("autoplay", enabled=True)
    await actor.ask("ended", attempt=first.attempt, failed=False)
    await entered.wait()
    request = dict(request_id="empty", query="https://example.invalid/3", requester_id=10)
    result = await actor.ask("lookup", **request)
    assert await result == ()
    release.set()
    await settle(lambda: actor.projection().status == "playing")
    assert actor.projection().current == song(2, "Different melody")
    retry = await actor.ask("lookup", **request)
    assert await retry == (song(3),)
    assert actor.projection().queue == (song(3),)


@pytest.mark.parametrize("outcome", ["playing", "paused", "leave"])
async def test_retry_maturing_during_failed_announcement(rig, outcome):
    make, _, sleeper, audio, library, *_ = rig
    actor = make()
    release = asyncio.Event()

    async def speech(text):
        await release.wait()
        raise TimeoutError("synthetic")

    library.speech.side_effect = speech
    first = await playing(actor)
    if outcome == "paused":
        await actor.ask("pause", session_id=first.session_id)
        await actor.ask("disconnected")
        acquire = library.acquire.side_effect
        library.acquire.side_effect = TimeoutError("synthetic")
        await actor.ask("connect", channel_id=123)
        await settle(lambda: actor.projection().status == "retry")
        library.acquire.side_effect = acquire
    else:
        await actor.ask("ended", attempt=first.attempt, failed=True)
    await actor.ask("tts", text="입장")
    await settle(lambda: library.speech.await_count == 1 and any(n == 3 for n, _ in sleeper.pending))
    sleeper.wake(3)
    await settle(lambda: actor.projection().retry_at is None)
    assert audio.start.await_count == 1
    if outcome == "leave":
        await actor.ask("leave")
        release.set()
        await actor.ask("inspect")
        assert actor.projection().current is None and audio.start.await_count == 1
    else:
        release.set()
        await settle(lambda: actor.projection().status == outcome)
        assert actor.projection().session_id == first.session_id
        assert actor.projection().queue == first.queue


async def test_dashboard_clears_old_failure_after_successful_playback(rig):
    control, actor = controller(rig)

    def dashboard_text():
        view = build_dashboard(control, actor.projection())
        try:
            return "\n".join(item.content for item in view.walk_children() if isinstance(item, discord.ui.TextDisplay))
        finally:
            view.stop()

    try:
        await playing(actor, (song(),))
        for delay in (3, 8):
            await actor.ask("ended", attempt=actor.projection().attempt, failed=True)
            await settle(lambda: any(seconds == delay for seconds, _ in rig[2].pending))
            rig[2].wake(delay)
            await settle(lambda: actor.projection().status == "playing")
        await actor.ask("ended", attempt=actor.projection().attempt, failed=True)
        assert "재생 오류" in dashboard_text()
        await actor.ask("enqueue", tracks=(song(2),))
        await settle(lambda: actor.projection().status == "playing")
        assert "Track 2" in dashboard_text()
        await actor.ask("ended", attempt=actor.projection().attempt, failed=False)
        assert "재생 오류" not in dashboard_text()
    finally:
        control.close()
