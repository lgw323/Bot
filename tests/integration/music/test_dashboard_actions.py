import asyncio

import pytest

from discordbot.music.adapters.discord_ui import build_dashboard
from .conftest import song
from .test_actor import playing
from .test_discord import controller, interaction


@pytest.mark.asyncio
async def test_concurrent_autoplay_replies_reflect_each_click(rig):
    control, actor = controller(rig)
    await actor.ask("connect", channel_id=123)
    view = build_dashboard(control, actor.projection())
    button = next(item for item in view.walk_children() if getattr(item, "custom_id", None) == "music:autoplay")
    first, second = interaction(), interaction(user=20)
    first.data = second.data = {"id": button.id}
    try:
        await asyncio.gather(button.callback(first), button.callback(second))
        assert first.followup.send.await_args.kwargs["content"] == "추천 재생을 켰습니다."
        assert second.followup.send.await_args.kwargs["content"] == "추천 재생을 껐습니다."
        assert not actor.projection().autoplay
    finally:
        view.stop()
        await control.stop()


@pytest.mark.asyncio
async def test_queue_shuffle_and_double_confirmation_preserve_current_track(rig, monkeypatch):
    control, actor = controller(rig)
    state = await playing(actor, (song(), song(2), song(3)))
    monkeypatch.setattr("discordbot.music.application.actor.random.shuffle", list.reverse)

    def button(view, label):
        return next(item for item in view.walk_children() if getattr(item, "label", None) == label)

    try:
        opened = interaction()
        await control.action(opened, "queue", state)
        menu = opened.edit_original_response.await_args.kwargs["view"]
        await button(menu, "섞기").callback(interaction())
        assert menu.songs == actor.projection().queue == (song(3), song(2))

        request = interaction()
        await button(menu, "전체 삭제").callback(request)
        confirm = button(request.response.send_message.await_args.kwargs["view"], "전체 삭제")
        first, second = interaction(), interaction()
        await asyncio.gather(confirm.callback(first), confirm.callback(second))
        first.edit_original_response.assert_awaited_once()
        second.response.send_message.assert_awaited_once()
        assert actor.projection().queue == ()
        assert actor.projection().session_id == state.session_id
        assert actor.projection().status == "playing"
    finally:
        await control.stop()
