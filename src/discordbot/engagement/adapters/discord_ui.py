"""Discord presentation only. Command names/options and publicness remain V1-compatible."""

import asyncio
import logging
from typing import TYPE_CHECKING, Optional

if TYPE_CHECKING:
    import discord
    from discord.ext import commands


from discordbot.engagement.application.service import EngagementService
from discordbot.engagement.domain.policy import Progress, required_xp, valid_birthday
from discordbot.platform.errors import AppError, ConflictError, ExternalTemporaryError

logger = logging.getLogger(__name__)


def help_embed() -> "discord.Embed":
    import discord
    card = discord.Embed(title="봇 이용 안내", color=0xF58232)
    card.add_field(name="음악 전용 채널 · /재생", inline=False, value=(
        "검색 결과는 나만 보고, 선택한 곡은 함께 듣습니다. 음성 채널에 먼저 참여하세요.\n"
        "YouTube 링크 하나만 보내면 자동 신청됩니다. 설명·첨부·여러 링크는 공유로 남습니다.\n"
        "공동 조작은 봇과 같은 음성 채널의 멤버 또는 지정 관리자만 가능합니다."))
    card.add_field(name="커뮤니티", inline=False, value=(
        "`/내정보` 나만 보기\n`/랭킹` · `/생일목록` 기본 공개, 나만 보기 선택 가능"))
    card.add_field(name="함께 시청 · /시청", value="초대는 채널에 공개됩니다. 링크를 가진 사람도 재생을 조작할 수 있습니다.", inline=False)
    card.add_field(name="지정 관리자 전용", value="`/생일등록` · `/생일삭제` 결과는 개인 응답입니다. 등록된 생일은 목록과 축하 공지에 표시됩니다.", inline=False)
    return card


def member_name(member) -> str:
    import discord
    name = getattr(member, "display_name", None)
    if not isinstance(name, str) or not name.strip():
        return "알 수 없는 멤버"
    return discord.utils.escape_markdown(discord.utils.escape_mentions(name))


def profile_embed(user: "discord.Member", progress: Progress) -> "discord.Embed":
    import discord

    previous = required_xp(progress.level - 1) if progress.level > 1 else 0
    total = required_xp(progress.level) - previous
    current = progress.total - previous
    ratio = current / total
    filled = int(ratio * 8)
    bar = "■" * filled + "□" * (8 - filled)
    embed = discord.Embed(title=f"{member_name(user)}님의 정보", color=0xF58232,
        description=f"**레벨 {progress.level}** · 다음 레벨까지 **{total-current:,} XP**\n`{bar}`  {ratio*100:.1f}%")
    embed.add_field(name="현재 레벨 진행도", value=f"{current:,} / {total:,} XP", inline=True)
    embed.add_field(name="총 누적 경험치", value=f"**{progress.total:,} XP**", inline=True)
    embed.add_field(name="경험치 상세", value=f"채팅 {progress.text:,} XP · 음성 {progress.voice:,} XP", inline=False)
    embed.add_field(name="음성 채널 누적 체류", value=f"**{int(progress.seconds // 3600)}시간 {int(progress.seconds % 3600 // 60)}분**", inline=False)
    embed.set_thumbnail(url=user.display_avatar.url)
    return embed


def chunks(lines: list[str], maximum: int = 3500) -> list[str]:
    pages: list[str] = []
    current = ""
    for line in lines:
        if len((current + line).encode("utf-16-le")) // 2 + 1 > maximum:
            pages.append(current)
            current = ""
        current += ("\n" if current else "") + line
    if current:
        pages.append(current)
    return pages


async def error_response(interaction: "discord.Interaction", error: AppError) -> None:
    logger.warning("engagement command failed: %s", error.code.value)
    if interaction.response.is_done():
        await interaction.followup.send(error.safe_message, ephemeral=True)
    else:
        await interaction.response.send_message(error.safe_message, ephemeral=True)


def require_guild(interaction: "discord.Interaction") -> int:
    if interaction.guild is None:
        raise ConflictError("guild required", safe_message="이 명령어는 서버 내에서만 사용할 수 있습니다.")
    return interaction.guild.id


def EngagementCog(service: EngagementService) -> "commands.Cog":
    """Load SDK/class decorators only during explicit adapter construction."""
    import discord
    from discord import app_commands
    from discord.ext import commands

    class EngagementCog(commands.Cog):
        def __init__(self, service: EngagementService) -> None:
            self.service = service

        @commands.Cog.listener()
        async def on_message(self, message: discord.Message) -> None:
            try:
                await self.service.message(message.guild.id if message.guild else None, message.author.id,
                    str(message.id), message.content, message.created_at, bot=message.author.bot,
                    channel_id=message.channel.id)
            except AppError as exc:
                logger.warning("engagement message failed: %s", exc.code.value)

        @app_commands.command(name="내정보", description="나의 현재 레벨과 경험치 진행도를 확인합니다.")
        async def profile(self, interaction: discord.Interaction, user: Optional[discord.Member] = None) -> None:
            await interaction.response.defer(ephemeral=True)
            try:
                guild = require_guild(interaction)
                target_id = self.service.profile_target(interaction.user.id, user.id if user else None)
                target = user if user is not None and target_id == user.id else interaction.user
                progress = await self.service.profile(guild, target_id)
            except AppError as exc:
                await error_response(interaction, exc)
                return
            await interaction.followup.send(embed=profile_embed(target, progress))

        @app_commands.command(name="랭킹", description="서버 내 경험치 랭킹 TOP 10을 확인합니다.")
        async def leaderboard(self, interaction: discord.Interaction, ephemeral: bool = False) -> None:
            await interaction.response.defer(ephemeral=ephemeral)
            try:
                guild = require_guild(interaction)
                rows = await self.service.ranking(guild)
            except AppError as exc:
                await error_response(interaction, exc)
                return
            lines = []
            for index, row in enumerate(rows):
                member = interaction.guild.get_member(row.user_id)
                name = member_name(member)
                progress = Progress(row.xp, row.total_vc_seconds)
                lines.append(f"**{index+1}위**  {name} · 레벨 {progress.level} ({progress.total:,} XP)\n")
            embed = discord.Embed(title=f"{interaction.guild.name} · 경험치 상위 10명", color=0xF58232,
                description="".join(lines) if lines else "이 서버에 경험치가 기록된 유저가 없습니다.")
            await interaction.followup.send(embed=embed)

        @app_commands.command(name="생일등록", description="[어드민 전용] 멤버의 생일을 등록합니다.")
        @app_commands.describe(user="생일을 등록할 멤버", month="월 (1~12)", day="일 (1~31)")
        async def register_birthday(self, interaction: discord.Interaction, user: discord.Member, month: int, day: int) -> None:
            try:
                self.service.require_master(interaction.user.id)
                guild = require_guild(interaction)
                if not valid_birthday(month, day):
                    from discordbot.platform.errors import ValidationError
                    raise ValidationError("invalid calendar date", safe_message="올바른 날짜를 입력해주세요.")
                await interaction.response.defer(ephemeral=True)
                await self.service.register_birthday(interaction.user.id, guild, user.id, month, day)
            except AppError as exc:
                await error_response(interaction, exc)
                return
            await interaction.followup.send(f"{discord.utils.escape_mentions(user.display_name)}님의 생일을 {month}월 {day}일로 등록했습니다. 생일 목록과 공개 축하에 표시됩니다.", ephemeral=True)

        @app_commands.command(name="생일삭제", description="[어드민 전용] 멤버의 생일 정보를 삭제합니다.")
        @app_commands.describe(user="생일을 삭제할 멤버")
        async def delete_birthday(self, interaction: discord.Interaction, user: discord.Member) -> None:
            try:
                self.service.require_master(interaction.user.id)
                guild = require_guild(interaction)
                await interaction.response.defer(ephemeral=True)
                deleted = await self.service.delete_birthday(interaction.user.id, guild, user.id)
            except AppError as exc:
                await error_response(interaction, exc)
                return
            content = f"{discord.utils.escape_mentions(user.display_name)}님의 생일 정보가 더 이상 등록되어 있지 않습니다." if deleted else f"{discord.utils.escape_mentions(user.display_name)}님의 등록된 생일 정보가 없습니다."
            await interaction.followup.send(content, ephemeral=True)

        @app_commands.command(name="생일목록", description="서버에 등록된 생일 목록을 확인합니다.")
        async def list_birthdays(self, interaction: discord.Interaction, ephemeral: bool = False) -> None:
            try:
                guild = require_guild(interaction)
                # Empty results are always private. Inspect one bounded page before choosing ACK visibility.
                async with asyncio.timeout(2):
                    page = await self.service.birthdays(guild)
            except TimeoutError:
                await error_response(interaction, ExternalTemporaryError("birthday query timed out"))
                return
            except AppError as exc:
                await error_response(interaction, exc)
                return
            if not page:
                await interaction.response.send_message("현재 등록된 생일 정보가 없습니다.", ephemeral=True)
                return
            offset = 0
            while page:
                lines = []
                for row in page:
                    member = interaction.guild.get_member(row.user_id)
                    name = member_name(member)
                    lines.append(f"• **{name}**: {row.birth_month}월 {row.birth_day}일")
                for description in chunks(lines):
                    embed = discord.Embed(title="서버 생일 목록", description=description, color=0xF58232)
                    send = interaction.followup.send if interaction.response.is_done() else interaction.response.send_message
                    await send(embed=embed, ephemeral=ephemeral)
                if len(page) < 100:
                    return
                offset += 100
                try:
                    page = await self.service.birthdays(guild, offset=offset)
                except AppError as exc:
                    await error_response(interaction, exc)
                    return

    return EngagementCog(service)


class DiscordBirthdayDelivery:
    def __init__(self, bot: "commands.Bot") -> None:
        self.bot = bot

    async def send(self, guild_id: int, channel_id: int, users: tuple[int, ...]) -> None:
        import discord

        channel = self.bot.get_channel(channel_id)
        if not isinstance(channel, discord.TextChannel) or channel.guild.id != guild_id:
            raise ConflictError("birthday channel is unavailable or belongs to another guild")
        for mentions in chunks([f"<@{user}>" for user in users], maximum=3000):
            embed = discord.Embed(title="오늘의 생일", color=0xF58232,
                description=f"@everyone 오늘은 {mentions.replace(chr(10), ', ')} 님의 생일입니다!\n함께 축하해 주세요!")
            await channel.send(embed=embed)
