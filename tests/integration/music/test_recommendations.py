"""Autoplay through the real guild actor, with synthetic music and no network."""
import asyncio
import json
import logging
from dataclasses import replace
from unittest.mock import AsyncMock

import pytest

from discordbot.music.adapters.providers import YtDlpProvider
from discordbot.music.domain.model import Bounds, normalize_title
from discordbot.platform.errors import ExternalPermanentError
from .conftest import settle, song
from .test_actor import playing

pytestmark = pytest.mark.asyncio


def track(n, title, artist="Blue Room", user=10):
    return replace(song(n, title), url=f"https://www.youtube.com/watch?v=video{n:06}",
                   uploader=artist, requester_id=user)


async def finish(actor, *, skip=False):
    state = actor.projection()
    if skip:
        await actor.ask("skip", session_id=state.session_id)
    else:
        await actor.ask("ended", attempt=state.attempt, failed=False)
    await settle(lambda: actor.projection().status == "playing" or
                 (not actor.projection().current and "autoplay" not in actor._jobs))
    return actor.projection().current


async def player(rig, *tracks):
    actor = rig[0]()
    await playing(actor, tracks)
    await actor.ask("autoplay", enabled=True)
    return actor


async def test_last_skip_continues_from_mix_and_blocks_video_aliases(rig):
    current = track(1, "夜に駆ける")
    fresh = track(2, "明日へ")
    rig[5].lookup.return_value = (
        replace(track(3, "다른 제목"), url="https://youtu.be/video000001?t=42"),
        track(4, "夜に駆ける (Official Video)"), fresh)
    actor = await player(rig, current)
    assert await finish(actor, skip=True) == fresh
    assert rig[5].lookup.await_args.args == (
        "https://www.youtube.com/watch?v=video000001&list=RDvideo000001", 10)


@pytest.mark.parametrize("title", ["夜に駆ける", "好久不見", "Привет", "사랑", "Olive"])
async def test_unicode_and_embedded_words_survive_title_normalization(title):
    assert normalize_title(title + " [Official Audio]") == title.casefold()


async def test_repeated_artist_is_not_a_duplicate_but_reuploads_are(rig):
    old = track(1, "Blue Room - Moon")
    fresh = track(2, "Blue Room - Sun")
    rig[5].lookup.return_value = (track(3, "Moon (Live)"), track(4, "Blue Room - Moon 가사"), fresh)
    actor = await player(rig, old)
    assert await finish(actor) == fresh


async def test_history_includes_manual_queue_skips_and_earlier_recommendations(rig):
    a, b, c, d, e = [track(i, f"곡 {i}") for i in range(1, 6)]
    actor = await player(rig, a, b, c)
    assert await finish(actor) == b
    assert await finish(actor, skip=True) == c
    rig[5].lookup.assert_not_awaited()
    rig[5].lookup.side_effect = [(a, b, c, d), (a, b, c, d, e)]
    assert await finish(actor) == d
    assert await finish(actor) == e


async def test_matching_genre_and_mood_beat_channel_and_search_order(rig):
    seed = track(1, "잔잔한 재즈 | 비 내리는 밤")
    similar = track(4, "Rainy morning [calm jazz]", "Green")
    rig[5].lookup.return_value = (track(2, "신나는 EDM"), track(3, "Energetic jazz"), similar)
    actor = await player(rig, seed)
    assert await finish(actor) == similar


async def test_mix_metadata_and_style_fallback_through_real_provider(rig):
    pool = AsyncMock()
    seed = replace(track(1, "Late night [잔잔한 재즈]"), url="https://youtu.be/video000001")
    actor = rig[0]()
    actor.provider = YtDlpProvider(pool)
    await playing(actor, (seed,))
    await actor.ask("autoplay")

    def rows(*items):
        return b"\n".join(json.dumps(t.legacy()).encode() for t in items)

    pool.run.side_effect = [
        rows(track(1, "Other version"), track(2, "Upbeat EDM"), track(3, "Jazz reaction video")),
        rows(track(4, "Rain [calm jazz]")),
    ]
    assert (await finish(actor)).title == "Rain [calm jazz]"
    mix, fallback = [call.args[0] for call in pool.run.await_args_list]
    assert mix[-1].endswith("watch?v=video000001&list=RDvideo000001")
    assert "--flat-playlist" in mix and mix[mix.index("--playlist-end") + 1] == "20"
    assert fallback[-1].startswith("ytsearch10:") and "jazz" in fallback[-1].lower()


async def test_skip_after_recommendation_keeps_last_requested_style(rig):
    seed = track(1, "Night [jazz]")
    actor = await player(rig, seed)
    suggested = track(2, "Something else", "Yellow")
    rig[5].lookup.return_value = (suggested,)
    assert await finish(actor) == suggested
    fitting = track(3, "New [jazz]", "Green")
    rig[5].lookup.return_value = (suggested, track(4, "Rock anthem", "Yellow"), fitting)
    assert await finish(actor, skip=True) == fitting
    assert "RDvideo000001" in rig[5].lookup.await_args.args[0]


async def test_slow_mix_times_out_in_time_for_search(rig):
    actor = rig[0](bounds=Bounds(provider_seconds=.4))
    await playing(actor, (track(1, "Slow"),))
    await actor.ask("autoplay")
    fresh = track(2, "Fresh")
    resumed = asyncio.Event()

    async def lookup(query, user, *, limit):
        if query.startswith("https://"):
            await asyncio.Event().wait()
        resumed.set()
        return (fresh,)

    rig[5].lookup.side_effect = lookup
    await actor.ask("ended", attempt=actor.projection().attempt, failed=False)
    await asyncio.wait_for(resumed.wait(), 2)
    await settle(lambda: actor.projection().status == "playing")
    assert actor.projection().current == fresh


async def test_repeated_channel_gives_way_to_equally_relevant_artist(rig):
    actor = await player(rig, track(1, "First"), track(2, "Second"))
    await finish(actor)
    fresh = track(3, "Third", "New artist")
    rig[5].lookup.return_value = (track(4, "Fourth"), fresh)
    assert await finish(actor) == fresh


@pytest.mark.parametrize("user,skip,expected", [(10, False, 4), (11, False, 3), (10, True, 3)])
async def test_personal_taste_uses_only_own_completed_requests(rig, user, skip, expected):
    actor = await player(rig, track(1, "Morning", "Green", user), track(2, "Afternoon"))
    await finish(actor, skip=skip)
    rig[5].lookup.return_value = (track(3, "Midnight", "Purple"), track(4, "Evening", "Green"))
    assert (await finish(actor)).item_id == str(expected)
    rig[6].list_favorites.assert_not_awaited()


@pytest.mark.parametrize("first", [(), ExternalPermanentError("mix unavailable"), TimeoutError()])
async def test_unavailable_mix_and_empty_uploader_use_bounded_alternatives(rig, first):
    actor = await player(rig, track(1, "Late hours [chill R&B]", ""))
    fresh = track(5, "Smooth R&B")
    rig[5].lookup.side_effect = [first, (track(2, "Late hours"),), (fresh,)]
    assert await finish(actor) == fresh
    queries = [call.args[0] for call in rig[5].lookup.await_args_list]
    assert len(set(queries)) == 3
    assert all(q.startswith("ytsearch10:") and q.split(":", 1)[1].strip() for q in queries[1:])
    assert any("r&b" in q.lower() for q in queries[1:])


async def test_no_usable_candidates_stops_after_bounded_search(rig, caplog):
    caplog.set_level(logging.INFO, logger="discordbot.music")
    seed = track(1, "First")
    actor = await player(rig, seed)
    rig[5].lookup.return_value = (seed, replace(song(2), duration=0), replace(song(3), duration=90),
                                  replace(song(4), duration=600))
    assert await finish(actor) is None
    assert 1 < rig[5].lookup.await_count <= 3
    assert actor.projection().autoplay
    assert sum(row.msg == "music.autoplay_exhausted" for row in caplog.records) == 1
    assert not any(row.msg == "music.autoplay_enqueued" for row in caplog.records)


async def test_continuous_mix_does_not_replay_last_fifty_or_choose_a_renamed_copy(rig):
    first = track(1, "Blue Room - Rain")
    actor = await player(rig, first)
    alternate = track(100, "[MV] Blue Room Rain (Official)")
    for n in range(2, 52):
        fresh = track(n, f"Track {n}")
        rig[5].lookup.return_value = (first, alternate, fresh)
        assert await finish(actor) == fresh


@pytest.mark.parametrize("outcome", ["success", "empty", "off", "leave"])
async def test_pending_user_link_has_priority_over_faster_recommendation(rig, outcome):
    actor = await player(rig, track(1, "Previous"))
    manual, automatic = track(2, "Manual"), track(3, "Auto")
    release = asyncio.Event()

    async def lookup(query, user, *, limit):
        if query == manual.url:
            await release.wait()
            return (manual,) if outcome == "success" else ()
        return (automatic,)

    rig[5].lookup.side_effect = lookup
    pending = await actor.ask("lookup", query=manual.url, requester_id=10, request_id="manual")
    try:
        assert await finish(actor) is None
        if outcome == "leave":
            await actor.ask("leave")
            await actor.ask("connect", channel_id=123)
        elif outcome == "off":
            await actor.ask("autoplay", enabled=False)
        release.set()
        await asyncio.gather(pending, return_exceptions=True)
        await actor.ask("inspect")
        expected = {"success": manual, "empty": automatic}.get(outcome)
        assert actor.projection().current == expected and not actor.projection().queue
    finally:
        release.set()


@pytest.mark.parametrize("action", ["enqueue", "autoplay", "leave"])
async def test_late_fallback_cannot_displace_user_action(rig, action):
    actor = await player(rig, track(1, "First"))
    entered, release = asyncio.Event(), asyncio.Event()

    async def lookup(query, user, *, limit):
        if query.startswith("https:"):
            return ()
        entered.set()
        try:
            await release.wait()
        except asyncio.CancelledError:
            return (track(2, "Stale"),)
        return ()

    rig[5].lookup.side_effect = lookup
    try:
        await actor.ask("ended", attempt=actor.projection().attempt, failed=False)
        await asyncio.wait_for(entered.wait(), 2)
        manual = track(3, "New request")
        await actor.ask(action, **({"tracks": (manual,)} if action == "enqueue" else {}))
        await settle(lambda: not actor._retired)
        assert actor.projection().current == (manual if action == "enqueue" else None)
        assert not actor.projection().queue
    finally:
        release.set()
