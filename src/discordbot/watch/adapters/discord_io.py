"""Lazy Discord SDK UI. Uses the loopback client exclusively for Watch state."""

import asyncio
from typing import Any
from urllib.parse import urlsplit

from discordbot.platform.errors import AppError, CapacityError, ConfigurationError, ExternalTemporaryError
from discordbot.watch.application.discord_control import DiscordWatch
from discordbot.watch.adapters.security import public_origin

FAILURE = "시청방을 개설하지 못했습니다. 잠시 후 다시 시도해 주세요."


class DiscordInteraction:
    def __init__(self, interaction: Any, origin: str) -> None:
        self.raw, self.origin = interaction, public_origin(origin)
        self.guild, self.user = interaction.guild_id or 0, interaction.user.id
        self.operation = str(interaction.id)
        self.issued = int(interaction.created_at.timestamp())
        self.acknowledged = self.failed = self.invited = False

    async def acknowledge(self) -> None:
        if self.acknowledged:
            return
        self.acknowledged = True  # Never retry an uncertain initial response.
        if not self.raw.response.is_done():
            async with asyncio.timeout(2):
                await self.raw.response.defer(thinking=True, ephemeral=False)

    async def invite(self, capability: str, *, expires: float) -> tuple[int, int]:
        import discord
        view = discord.ui.View(timeout=None)
        view.add_item(discord.ui.Button(label="시청방 입장", style=discord.ButtonStyle.link,
            url=f"{self.origin}/watch?session={capability}"))
        # Both signed control implementations return creation + six hours.
        deadline = int(expires - 21600 + 35)
        embed = discord.Embed(title="함께 시청 · 첫 입장은 35초 안에",
            description=(f"**첫 입장 마감 <t:{deadline}:T>** · <t:{deadline}:R>\n"
                         "개설 후 아무도 입장하지 않으면 방이 닫힙니다. 방은 개설 시점부터 최대 6시간 유지됩니다."),
            color=0xF58232)
        embed.add_field(name="링크 공유 전 확인", value="링크를 가진 누구나 재생·일시정지·탐색과 대기열 변경이 가능합니다. 신뢰하는 사람에게만 공유하세요.", inline=False)
        embed.add_field(name="개설자", value=self.raw.user.mention, inline=True)
        embed.set_footer(text="개설자도 같은 조작 권한을 가집니다. 일부 영상은 외부 재생이 제한됩니다.")
        self.invited = True
        try:
            async with asyncio.timeout(5):
                message = await self.raw.edit_original_response(content=None, embed=embed, view=view)
            return message.channel.id, message.id
        finally:
            view.stop()

    async def retract(self) -> None:
        if self.acknowledged:
            async with asyncio.timeout(2):
                await self.raw.delete_original_response()

    async def failure(self) -> None:
        if self.failed:
            return
        self.failed = True
        try:
            async with asyncio.timeout(2):
                if self.acknowledged or self.raw.response.is_done():
                    await self.raw.followup.send(FAILURE, ephemeral=True)
                else:
                    self.acknowledged = True
                    await self.raw.response.send_message(FAILURE, ephemeral=True)
        except Exception:
            raise ExternalTemporaryError("Discord Watch response unavailable") from None


class DiscordAdminMessages:
    def __init__(self, bot: Any, channel_id: int, master: int) -> None:
        if type(channel_id) is not int or channel_id <= 0 or type(master) is not int or master <= 0:
            raise ConfigurationError("Watch private admin configuration required")
        self.bot, self.channel_id, self.master = bot, channel_id, master
        self.controller: DiscordWatch | None = None
        self.views: dict[int, Any] = {}

    async def create(self, session_id: str, guild: int, user: int) -> tuple[int, int]:
        import discord
        if len(self.views) >= 128:
            raise CapacityError("Watch admin view capacity")
        controller, master = self.controller, self.master
        class ControlView(discord.ui.View):
            def __init__(self):
                super().__init__(timeout=21600)

            @discord.ui.button(label="시청방 강제 종료", style=discord.ButtonStyle.danger,
                custom_id="log_agent:close_watch_session")
            async def close_button(self, interaction, button):
                if type(interaction.user.id) is not int or interaction.user.id != master:
                    await interaction.response.send_message("이 버튼을 사용할 권한이 없습니다.", ephemeral=True)
                    return
                await interaction.response.defer()
                try:
                    if controller is None:
                        raise ExternalTemporaryError("Watch control unavailable")
                    await controller.master_close(interaction.user.id, session_id)
                except (AppError, TimeoutError) as error:
                    import logging
                    logging.getLogger(__name__).warning("watch.close", extra={"fields": {
                        "event": "watch.close", "result": "failed", "error_code": error.code.value if isinstance(error, AppError) else "deadline_exceeded"}})
                    await interaction.followup.send("시청방 종료 결과를 확인할 수 없습니다. 초대 상태를 확인해 주세요.", ephemeral=True)
                else:
                    button.disabled = True
                    self.stop()

        view = ControlView()
        try:
            async with asyncio.timeout(5):
                channel = self.bot.get_channel(self.channel_id) or await self.bot.fetch_channel(self.channel_id)
                embed = discord.Embed(title="함께 시청 · 관리자 제어",
                    description="강제 종료하면 참여자 전원의 시청이 중단됩니다. 지정 관리자만 실행할 수 있습니다.", color=0xF58232)
                embed.add_field(name="서버 ID", value=str(guild), inline=True)
                embed.add_field(name="개설자", value=f"<@{user}>", inline=True)
                message = await channel.send(embed=embed, view=view)
            self.views[message.id] = view
            return self.channel_id, message.id
        except BaseException:
            view.stop()
            raise

    async def delete(self, channel: int, message: int) -> None:
        import discord
        try:
            async with asyncio.timeout(2):
                target = self.bot.get_channel(channel) or await self.bot.fetch_channel(channel)
                await target.get_partial_message(message).delete()
        except discord.NotFound:
            pass  # Idempotent deletion; the message is already absent.
        except Exception:
            raise ExternalTemporaryError("Discord Watch message cleanup unavailable") from None
        view = self.views.pop(message, None)
        if view:
            view.stop()

    def stop(self) -> None:
        for view in self.views.values():
            view.stop()
        self.views.clear()


def build_watch_cog(bot: Any, controller: DiscordWatch, origin: str):
    import discord
    from discord import app_commands
    from discord.ext import commands

    class WatchCog(commands.Cog):
        @app_commands.command(name="시청", description="외부 웹 브라우저에서 유튜브를 동시에 볼 수 있는 실시간 시청 방을 개설합니다.")
        async def watch_command(self, interaction: discord.Interaction):
            if not controller.health.snapshot().ready:
                import logging
                logging.getLogger(__name__).warning("watch.invite", extra={"fields": {
                    "event": "watch.invite", "result": "failed", "error_code": "external_temporary"}})
                await interaction.response.send_message("시청 기능이 아직 준비되지 않았습니다.", ephemeral=True)
                return
            wrapped = DiscordInteraction(interaction, origin)
            try:
                await controller.request(wrapped)
            except AppError:
                await wrapped.failure()

    return WatchCog()
