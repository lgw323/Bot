import pytest
import discord

from discordbot.music.adapters.discord_ui import build_dashboard
from .conftest import settle
from .test_actor import playing
from .test_discord import controller, interaction

pytestmark = pytest.mark.asyncio


async def open_volume(control, state):
    view = build_dashboard(control, state)
    try:
        button = next(item for item in view.walk_children() if getattr(item, "custom_id", None) == "music:volume")
        request = interaction()
        request.data = {"id": button.id}
        await button.callback(request)
        request.response.defer.assert_not_awaited()
        return request.response.send_modal.await_args.args[0]
    finally:
        view.stop()


async def submit(modal, request, value):
    field = modal.children[0].component
    field._refresh_state(request, {"value": value})
    await modal.on_submit(request)


@pytest.mark.parametrize("percent, factor", [("0", 0.), ("38.75", .3875), ("200", 2.)])
async def test_volume_is_private_persisted_and_applies_on_next_start(rig, percent, factor):
    control, actor = controller(rig)
    first = await playing(actor)
    try:
        modal = await open_volume(control, first)
        assert isinstance(modal.children[0], discord.ui.Label)
        assert modal.children[0].component.default == "50"
        assert "현재 곡과 다음 음악" in modal.children[0].description
        request = interaction()
        await submit(modal, request, percent)
        request.response.defer.assert_awaited_once_with(ephemeral=True, thinking=True)
        assert request.followup.send.await_args.kwargs["ephemeral"]
        assert "다음 음악" in request.followup.send.await_args.kwargs["content"]
        assert rig[6].set_volume.await_args.args[:2] == (100, factor)
        current = actor.projection()
        assert current.volume == factor and current.attempt == first.attempt
        rig[3].set_volume.assert_awaited_once_with(factor)
        rig[3].start.assert_awaited_once()
        rig[3].stop.assert_not_awaited()
        await actor.ask("skip", session_id=first.session_id)
        await settle(lambda: actor.projection().status == "playing")
        assert rig[3].start.await_args.args[3] == factor
    finally:
        await control.stop()


@pytest.mark.parametrize("value, kwargs", [
    ("201", {}), ("-1", {}), ("nan", {}), ("100abc", {}),
    ("75", {"user":20}), ("75", {"guild":200}), ("75", {"channel":56}),
])
async def test_volume_rejects_out_of_range_and_wrong_context(rig, value, kwargs):
    control, actor = controller(rig)
    try:
        modal = await open_volume(control, actor.projection())
        request = interaction(**kwargs)
        await submit(modal, request, value)
        assert request.response.send_message.await_args.kwargs["ephemeral"]
        rig[6].set_volume.assert_not_awaited()
    finally:
        await control.stop()


async def test_volume_modal_cannot_overwrite_a_new_setting_or_alarm_legacy_data(rig):
    control, actor = controller(rig)
    try:
        await actor.ask("connect", channel_id=123)
        await actor.ask("volume", value=3.5)
        modal = await open_volume(control, actor.projection())
        assert modal.children[0].component.default == "200" and actor.projection().volume == 3.5
        await actor.ask("volume", value=.75)
        request = interaction()
        await submit(modal, request, "50")
        assert actor.projection().volume == .75 and rig[6].set_volume.await_count == 2
        assert "다시" in request.followup.send.await_args.kwargs["content"]
        current = await open_volume(control, actor.projection())
        rig[6].set_volume.side_effect = RuntimeError("synthetic")
        failure = interaction()
        await submit(current, failure, "60")
        assert actor.projection().volume == .75
        assert "synthetic" not in failure.followup.send.await_args.kwargs["content"]
        assert failure.followup.send.await_args.kwargs["ephemeral"]
    finally:
        await control.stop()
