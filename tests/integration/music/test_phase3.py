"""Exercise serialized Discord controls without opening a gateway."""
import asyncio

import discord
import pytest

from discordbot.music.adapters.discord_ui import build_song_view
from discordbot.music.domain.pages import SongPages
from discordbot.music.domain.recommendations import choose
from discordbot.music.ports.repository import Favorite

from .conftest import settle, song
from .test_actor import playing
from .test_discord import controller, interaction
from .test_recommendations import track

pytestmark = pytest.mark.asyncio


def button(view, label):
    assert view.content_length() <= 4000 and len(list(view.walk_children())) <= 40
    assert all(len(i.children) <= 5 for i in view.walk_children() if isinstance(i, discord.ui.ActionRow))
    return next(i for i in view.walk_children() if getattr(i, "label", "") == label)


@pytest.mark.parametrize("case", ["accept", "cancel", "expired", "moved", "changed", "owner", "revoked", "duplicate"])
async def test_manual_leave_checks_latest_state(rig, case):
    control, actor = controller(rig)
    state = await playing(actor)
    await settle(lambda: "start" not in actor._jobs)
    await actor.ask("pause", session_id=state.session_id)
    try:
        user = 99 if case == "revoked" else 10
        request = interaction(user=user)
        await control.action(request, "leave", actor.projection())
        view = request.edit_original_response.await_args.kwargs["view"]
        assert "일시정지" in str(view.to_components()) and "1곡" in str(view.to_components())
        assert actor.projection().current is not None
        confirm = button(view, "취소" if case == "cancel" else "음성 퇴장")
        if case == "expired":
            rig[1].value += 30
        if case == "changed":
            await actor.ask("enqueue", tracks=(song(3),))
        if case == "revoked":
            control.master = 1000
        click = interaction(voice=456 if case in ("moved", "revoked") else 123, user=11 if case == "owner" else user)
        if case == "duplicate":
            await asyncio.gather(confirm.callback(click), confirm.callback(interaction()))
        else:
            await confirm.callback(click)
        if case in ("accept", "duplicate"):
            rig[3].disconnect.assert_awaited_once()
            assert not actor.projection().queue and not actor.projection().voice_channel_id
        else:
            assert actor.projection().paused and actor.projection().queue
            rig[3].disconnect.assert_not_awaited()
    finally:
        await control.stop()


async def test_idle_leave_skips_confirmation(rig):
    control, actor = controller(rig)
    await actor.ask("connect", channel_id=123)
    try:
        await control.action(interaction(), "leave", actor.projection())
        rig[3].disconnect.assert_awaited_once()
    finally:
        await control.stop()


@pytest.mark.parametrize("kind", ["confirm", "cancel", "stale", "expire", "owner"])
async def test_favorite_selection_scope_confirmation_and_replay(rig, kind):
    control, actor = controller(rig)
    pages = SongPages(100, 10, 280, tuple(song(i) for i in range(26)))
    view = build_song_view(control, pages, "favorites")
    rig[6].remove_favorite.return_value = True
    try:
        await button(view, "이 페이지 선택").callback(interaction())
        assert len(view.selected) == 25
        await button(view, "전체 선택").callback(interaction())
        assert len(view.selected) == 26
        await button(view, "삭제 모드").callback(interaction())
        click = interaction()
        await button(view, "선택 곡 삭제").callback(click)
        confirm = click.response.send_message.await_args.kwargs["view"]
        assert "26곡" in str(confirm.to_components())
        rig[6].remove_favorite.assert_not_called()
        if kind == "stale":
            await button(view, "선택 해제").callback(interaction())
        if kind == "expire":
            rig[1].value += 30
        action = button(confirm, "취소" if kind == "cancel" else "선택 곡 삭제")
        for _ in range(2):
            await action.callback(interaction(user=11 if kind == "owner" else 10))
        assert rig[6].remove_favorite.await_count == (26 if kind == "confirm" else 0)
        assert not actor.projection().current
    finally:
        view.stop()
        await control.stop()


async def test_observed_saves_precede_legacy_without_guessing_order(rig):
    control, actor = controller(rig)
    legacy = [Favorite(song(n).url, song(n).title) for n in (3, 4)]
    items = legacy.copy()
    rig[6].list_favorites.side_effect = lambda *a, **kw: tuple(sorted(items, key=lambda x: x.url))
    rig[6].put_favorite.side_effect = lambda user, value, request: items.append(value)
    try:
        first = await playing(actor)
        await control.action(interaction(), "favorite", first)
        await actor.ask("skip", session_id=first.session_id)
        await settle(lambda: actor.projection().status == "playing")
        await control.action(interaction(), "favorite", actor.projection())
        assert [s.title for s in (await control.favorites(100, 10)).songs] == [song(n).title for n in (2,1,3,4)]
        assert items[:2] == legacy
    finally:
        await control.stop()


async def test_mood_then_artist_diversity_and_seed_exclusion():
    seed = track(1, "잔잔한 재즈 밤")
    same = track(2, "신나는 재즈")
    mood = track(3, "차분한 저녁", "New")
    assert choose(seed, (same, mood), (seed,), (seed,)) == mood
    other = track(4, "잔잔한 재즈 낮", "Other")
    assert choose(seed, (seed, track(5, "잔잔한 재즈 빛"), other), (), (seed,)) == other
    assert choose(seed, (seed,), (), ()) is None
