import asyncio
from dataclasses import replace
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import discord
import pytest

from discordbot.music.adapters.discord_ui import MusicController, Responder, build_dashboard, build_search_modal, build_song_view
from discordbot.music.adapters.runtime import build_music_cog
from discordbot.music.domain.pages import SongPages
from discordbot.platform.errors import AuthorizationError, ConflictError
from .conftest import song

pytestmark = pytest.mark.asyncio


def interaction(guild=100, user=10, channel=55, voice=123):
    member = SimpleNamespace(id=user, voice=SimpleNamespace(channel=SimpleNamespace(id=voice, guild=SimpleNamespace(id=guild))) if voice else None)
    return SimpleNamespace(id=999, guild_id=guild, channel_id=channel, user=member,
        response=SimpleNamespace(is_done=lambda: False, defer=AsyncMock(), send_message=AsyncMock(), edit_message=AsyncMock(), send_modal=AsyncMock()),
        followup=SimpleNamespace(send=AsyncMock()), edit_original_response=AsyncMock())


def controller(rig):
    actor = rig[0]()
    return MusicController(AsyncMock(return_value=actor), rig[6], rig[1], {100:55}, 99), actor


async def test_command_required_string_private_defer_and_search(rig):
    control, actor = controller(rig)
    cog = build_music_cog(SimpleNamespace(controller=control))
    command = cog.get_app_commands()[0]
    assert command.name == "재생"
    assert command.description == "유튜브 링크나 검색어로 노래를 재생하고, 봇을 음성 채널로 자동 초대합니다."
    assert [(p.name, p.required, p.type) for p in command.parameters] == [("검색어", True, discord.AppCommandOptionType.string)]
    request = interaction()
    try:
        await command.callback(cog, request, "찾을 노래")
        request.response.defer.assert_awaited_once_with(ephemeral=True, thinking=True)
        request.followup.send.assert_not_awaited()
        request.edit_original_response.assert_awaited_once()
        view = request.edit_original_response.call_args.kwargs["view"]
        assert isinstance(view, discord.ui.LayoutView)
        assert any("검색 결과" in item.content for item in view.walk_children() if isinstance(item, discord.ui.TextDisplay))
        assert next(item for item in view.walk_children() if isinstance(item, discord.ui.Select)).placeholder == "대기열에 추가할 곡 선택"
        assert not actor.projection().current
    finally: control.close()


@pytest.mark.parametrize("voice,master,expected", [(123,False,True), (None,False,False), (None,True,False)])
async def test_request_voice_policy(rig, voice, master, expected):
    control, actor = controller(rig)
    request = interaction(user=99 if master else 10, voice=voice)
    if expected:
        assert await control.voice(actor, request.user)
    else:
        with pytest.raises(AuthorizationError): await control.voice(actor, request.user)
    if master:
        await actor.ask("connect", channel_id=555)
        assert not await control.voice(actor, request.user)
    control.close()


async def test_cross_guild_move_denied_and_own_voice_move_allowed(rig):
    control, actor = controller(rig)
    await actor.ask("connect", channel_id=222)
    assert await control.voice(actor, interaction(voice=123).user)
    with pytest.raises(AuthorizationError): await control.voice(actor, interaction(guild=200).user)
    control.close()


@pytest.mark.parametrize("stage", ["channel", "provider", "defer", "followup"])
async def test_cf19_single_responder_failures(rig, stage):
    control, actor = controller(rig)
    request = interaction(channel=22 if stage == "channel" else 55)
    if stage == "provider": rig[5].lookup.side_effect = TimeoutError("SECRET")
    if stage == "defer": request.response.defer.side_effect = RuntimeError("SECRET")
    if stage == "followup": request.followup.send.side_effect = RuntimeError("SECRET")
    try:
        await control.request(request, "https://youtube.com/watch?v=synthetic")
        assert request.response.defer.await_count == 1
        assert request.followup.send.await_count == (0 if stage == "defer" else 1)
        assert not request.response.send_message.await_count
        assert "SECRET" not in str(request.followup.send.call_args)
    finally: control.close()


@pytest.mark.parametrize("kind", ["search", "queue", "favorites"])
async def test_pagination_26_stable_ids_duplicate_titles_owner_expiry(rig, kind):
    control, actor = controller(rig)
    pages = SongPages(100,10,120,tuple(song(i, "same") for i in range(26)))
    view = build_song_view(control, pages, kind)
    try:
        def select():
            return next(item for item in view.walk_children() if isinstance(item, discord.ui.Select))
        assert len(view.songs) == 26 and len(select().options) == 25
        request = interaction()
        button = next(item for item in view.walk_children() if getattr(item, "label", None) == "다음")
        await button.callback(request)
        assert select().options[0].value == "25" and select().options[0].label.startswith("26.")
        assert pages.select(("25",), 100, 10, 110)[0].item_id == "25"
        with pytest.raises(AuthorizationError): pages.select(("25",), 200, 10, 110)
        with pytest.raises(AuthorizationError): pages.select(("25",), 100, 11, 110)
        with pytest.raises(ConflictError): pages.select(("25",), 100, 10, 120)
        with pytest.raises(ConflictError): pages.select(("not-present",), 100, 10, 110)
    finally: view.stop(); control.close()


async def test_private_menu_ack_precedes_slow_lookup_and_empty_state_has_no_controls(rig):
    control, actor = controller(rig)
    request = interaction()
    entered, release = asyncio.Event(), asyncio.Event()
    async def favorites(*args, **kwargs):
        entered.set()
        await release.wait()
        return ()
    rig[6].list_favorites.side_effect = favorites
    task = asyncio.create_task(control.action(request, "favorites", actor.projection()))
    try:
        await asyncio.wait_for(entered.wait(), 2)
        request.response.defer.assert_awaited_once_with(ephemeral=True, thinking=True)
        release.set()
        await task
        view = request.edit_original_response.call_args.kwargs["view"]
        assert not view.is_dispatchable() and not control.views
        assert "저장" in str(view.to_components())
        request.followup.send.assert_not_awaited()
    finally:
        release.set()
        await task
        await control.stop()


async def test_private_queue_update_refreshes_and_rejects_stale_destructive_buttons(rig):
    control, actor = controller(rig)
    await actor.ask("connect", channel_id=123)
    await actor.ask("enqueue", tracks=(song(), song(2), song(3)))
    opened = interaction()
    await control.action(opened, "queue", actor.projection())
    menu = opened.edit_original_response.call_args.kwargs["view"]
    def button(view, label):
        return next(item for item in view.walk_children() if isinstance(item, discord.ui.Button) and item.label == label)
    try:
        menu.selected = {"2"}
        menu.render()
        remove = button(menu, "선택 곡 삭제")
        confirmation_request = interaction()
        await button(menu, "전체 삭제").callback(confirmation_request)
        assert confirmation_request.response.send_message.call_args.kwargs["ephemeral"] is True
        confirm = button(confirmation_request.response.send_message.call_args.kwargs["view"], "전체 삭제")
        wrong_owner = interaction(user=20)
        await confirm.callback(wrong_owner)
        wrong_owner.response.send_message.assert_awaited_once()
        assert [track.item_id for track in actor.projection().queue] == ["2", "3"]
        update = interaction()
        await remove.callback(update)
        assert update.edit_original_response.call_args.kwargs["view"] is menu
        assert [track.item_id for track in menu.songs] == ["3"]
        menu.selected = {"3"}
        menu.render()
        stale = interaction()
        await remove.callback(stale)
        stale.response.send_message.assert_awaited_once()
        late_confirmation = interaction()
        await confirm.callback(late_confirmation)
        late_confirmation.followup.send.assert_awaited_once()
        assert [track.item_id for track in actor.projection().queue] == ["3"]
    finally: await control.stop()


async def test_search_modal_owner_and_long_untrusted_metadata(rig):
    control, actor = controller(rig)
    modal = build_search_modal(control, 100, 10)
    track = replace(song(), title="@everyone\n" + "**곡**" * 70, uploader="아티스트" * 60, duration=0)
    result = build_song_view(control, SongPages(100, 10, 280, (track,)), "search")
    try:
        request = interaction(user=20)
        await modal.on_submit(request)
        request.response.send_message.assert_awaited_once()
        assert request.response.send_message.call_args.kwargs["ephemeral"] is True
        assert not actor.projection().current
        text = "\n".join(item.content for item in result.walk_children() if isinstance(item, discord.ui.TextDisplay))
        select = next(item for item in result.walk_children() if isinstance(item, discord.ui.Select))
        assert "@everyone" not in text and "**곡**" not in text
        assert len(select.options[0].label) <= 100 and "\n" not in select.options[0].label
        assert len(select.options[0].description) <= 100 and "0:00" not in select.options[0].description
        assert len(tuple(result.walk_children())) <= 40 and result.content_length() <= 4000
    finally:
        result.stop()
        modal.stop()
        await control.stop()


async def test_dashboard_inventory_and_stale_skip(rig):
    control, actor = controller(rig)
    await actor.ask("connect", channel_id=123)
    await actor.ask("enqueue", tracks=(song(), song(2)))
    state = actor.projection()
    top = tuple(SimpleNamespace(url=f"https://example.invalid/top/{i}", title="Top", count=i) for i in range(3))
    view = build_dashboard(control, state, top)
    modal = build_search_modal(control, 100, 10)
    try:
        assert isinstance(view, discord.ui.LayoutView) and view.is_persistent()
        buttons = {item.custom_id: item for item in view.walk_children() if isinstance(item, discord.ui.Button)}
        assert set(buttons) == {f"music:{action}" for action in (
            "pause", "skip", "leave", "favorite", "queue", "loop", "autoplay", "favorites", "search", "volume",
        )}
        assert all(button.label for button in buttons.values())
        assert buttons["music:pause"].parent is buttons["music:skip"].parent
        assert buttons["music:leave"].parent is not buttons["music:skip"].parent
        assert buttons["music:loop"].label == "반복 없음"
        assert buttons["music:autoplay"].label == "추천 꺼짐"
        assert buttons["music:favorites"].label == "보관함"
        assert buttons["music:search"].label == "노래 검색"
        popular = next(item for item in view.walk_children() if isinstance(item, discord.ui.Select))
        assert popular.custom_id == "music:popular" and len(popular.options) == 3
        control.request = AsyncMock()
        for option, entry in zip(popular.options, top, strict=True):
            request = interaction()
            request.data = {"values": [option.value]}
            await popular.callback(request)
            control.request.assert_awaited_with(request, entry.url)
        invalid = interaction()
        invalid.data = {"values": ["expired-selection"]}
        await popular.callback(invalid)
        assert control.request.await_count == 3
        assert invalid.response.send_message.await_args.kwargs["ephemeral"]
        assert modal.title == "노래 검색" and modal.timeout == 180
        assert isinstance(modal.children[0], discord.ui.Label)
        await control.action(interaction(), "skip", state)
        await control.action(interaction(), "skip", state)
        assert actor.projection().current.item_id == "2"
    finally: view.stop(); modal.stop(); control.close()


@pytest.mark.parametrize("status,expected", [
    ("playing", "재생 중"), ("paused", "일시정지"), ("disconnected", "연결 복구"),
    ("tts", "음성 안내"), ("retry", "다시"),
    ("preparing", "곡 준비"), ("starting", "재생 준비"), ("tts_starting", "음성 안내 준비"),
])
async def test_player_shows_current_track_progress_queue_and_status(rig, status, expected):
    control, actor = controller(rig)
    cover = "https://example.invalid/cover.jpg"
    current = replace(song(), thumbnail=cover)
    state = replace(actor.projection(), status=status, current=current, elapsed=61, volume=.35,
                    queue=tuple(song(i) for i in range(2, 32)))
    view = build_dashboard(control, state)
    try:
        items = tuple(view.walk_children())
        text = "\n".join(item.content for item in items if isinstance(item, discord.ui.TextDisplay))
        assert all(value in text for value in (current.title, current.uploader, expected, "1:01", "3:20",
                                               "30%", "35%", "Track 2", "Track 3", "30곡"))
        assert "Track 4" not in text and text.index("Track 2") < text.index("Track 3")
        assert f"## {current.title}" in text
        pause = next(item for item in items if getattr(item, "custom_id", None) == "music:pause")
        assert pause.disabled == (status not in {"playing", "paused"})
        assert [item.media.url for item in items if isinstance(item, discord.ui.Thumbnail)] == [cover]
        assert any(isinstance(item, discord.ui.Separator) for item in items)
        assert len(items) <= 40 and view.content_length() <= 4000
    finally:
        view.stop()
        control.close()


async def test_player_fallbacks_for_idle_long_untrusted_metadata_and_error(rig):
    control, actor = controller(rig)
    state = actor.projection()
    # A title can contain both Discord markup and a newline; any truncation must leave the controls usable.
    track = replace(song(), title="@everyone\n**곡** " + "가" * 450, duration=0, uploader="",
                    thumbnail="javascript:invalid")
    idle = build_dashboard(control, state)
    unknown = build_dashboard(control, replace(state, current=track, status="playing", elapsed=42))
    failed = build_dashboard(control, replace(state, status="idle", error="playback_failed_three_times"))
    try:
        def text(view):
            return "\n".join(item.content for item in view.walk_children() if isinstance(item, discord.ui.TextDisplay))
        assert "대기" in text(idle)
        idle_buttons = {item.custom_id: item for item in idle.walk_children() if isinstance(item, discord.ui.Button)}
        assert {identity for identity, button in idle_buttons.items() if button.disabled} == {
            "music:pause", "music:skip", "music:favorite", "music:leave",
        }
        display = text(unknown)
        assert "길이 미상" in display and "알 수 없는 아티스트" in display
        assert "가" in display and "가" * 450 not in display
        assert "@everyone" not in display and "\n**곡**" not in display
        assert all(not isinstance(item, discord.ui.Thumbnail) for item in unknown.walk_children())
        assert "오류" in text(failed) and "playback_failed_three_times" not in text(failed)
    finally:
        for view in (idle, unknown, failed):
            view.stop()
        control.close()


@pytest.mark.parametrize("elapsed, clock, filled", [(-1, "0:00", 0), (43200, "12:00:00", 4),
                                                      (90000, "24:00:00", 8)])
async def test_player_bounds_long_track_progress_and_untrusted_text(rig, elapsed, clock, filled):
    control, actor = controller(rig)
    current = replace(song(), duration=86400, title="@everyone\u202e\n[link](https://example.invalid)",
                      url="https://example.invalid/" + "x" * 2000, thumbnail="https://host.invalid/\x00cover.jpg")
    tracks = tuple(replace(song(i), title="*" * 500, uploader="|" * 500) for i in range(2, 502))
    view = build_dashboard(control, replace(actor.projection(), current=current, elapsed=elapsed, queue=tracks))
    try:
        items = tuple(view.walk_children())
        text = "\n".join(item.content for item in items if isinstance(item, discord.ui.TextDisplay))
        assert f"{clock}  {'■' * filled}{'□' * (8 - filled)}  24:00:00" in text
        assert "500곡" in text and "@everyone" not in text and "\u202e" not in text
        assert not any(isinstance(item, discord.ui.Thumbnail) for item in items)
        assert len(items) <= 40 and len(text.encode("utf-16-le")) // 2 <= 4000
    finally:
        view.stop()
        control.close()


async def test_public_url_request_deletes_only_after_enqueue_and_suppresses_mentions(rig):
    control, actor = controller(rig)
    order = []
    async def lookup(*args, **kwargs): order.append("lookup"); return (song(),)
    rig[5].lookup.side_effect = lookup
    request = interaction()
    request.user.bot = False
    message = SimpleNamespace(id=77, author=request.user, guild=SimpleNamespace(id=100),
        content="https://youtube.com/watch?v=synthetic", channel=SimpleNamespace(id=55, send=AsyncMock()), delete=AsyncMock())
    try:
        async def delete():
            assert actor.projection().current == song()
            order.append("delete")
        message.delete.side_effect = delete
        await control.message(message)
        message.delete.assert_awaited_once_with()
        assert order == ["lookup", "delete"]
        assert message.channel.send.call_args.kwargs["allowed_mentions"].to_dict() == {"parse": []}
        assert "ephemeral" not in message.channel.send.call_args.kwargs
        assert message.channel.send.call_args.kwargs["delete_after"] == 5
    finally: control.close()


async def test_responder_concurrent_sends_only_once():
    request = interaction()
    responder = Responder(request)
    await asyncio.gather(responder.send("one", ephemeral=True), responder.send("two", ephemeral=True))
    assert request.response.send_message.await_count == 1


async def test_favorite_batch_keeps_partial_success_in_original_order(rig):
    control, actor = controller(rig)
    async def lookup(query, user, **kwargs):
        if query.endswith("/2"): raise TimeoutError("synthetic missing favorite")
        return (song(1 if query.endswith("/1") else 3),)
    rig[5].lookup.side_effect = lookup
    try:
        assert await control.add_favorites(actor, (song(), song(2), song(3)), interaction().user, "batch") == 2
        assert actor.projection().current.item_id == "1"
        assert [song.item_id for song in actor.projection().queue] == ["3"]
    finally: control.close()
