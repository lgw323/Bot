"""Explicit Music lifecycle for Discord composition; importing starts nothing."""
import asyncio
from collections.abc import Callable
from pathlib import Path
from typing import Any
from uuid import uuid4

from discordbot.music.adapters.audio import DiscordAudio
from discordbot.music.adapters.cache import DiskCache
from discordbot.music.adapters.discord_ui import MusicController, build_dashboard, dashboard_buttons
from discordbot.music.adapters.processes import ProcessPool
from discordbot.music.adapters.providers import CachedMediaLibrary, YtDlpProvider
from discordbot.music.adapters.snapshots import SnapshotStore
from discordbot.music.application.actor import MusicActor
from discordbot.music.domain.model import Bounds, Projection
from discordbot.music.ports.repository import PlayCount
from discordbot.platform.errors import ShutdownError, CapacityError, ConflictError
from discordbot.platform.tasks import require_tasks_stopped, TaskSpec, TaskSupervisor
from discordbot.storage.ports.contracts import DatabaseRequest


class Sleeper:
    async def sleep(self, seconds: float) -> None:
        await asyncio.sleep(seconds)


def _is_dashboard(message: Any, channel_id: int, author_id: int) -> bool:
    if (message.channel.id != channel_id or message.author.id != author_id or message.webhook_id
            or not (message.embeds or message.flags.components_v2)):
        return False
    buttons = {component.custom_id for component in dashboard_buttons(message)}
    return {'music:pause', 'music:skip', 'music:leave', 'music:favorite', 'music:queue',
            'music:loop', 'music:autoplay', 'music:favorites', 'music:search'} <= buttons


class MusicResource:
    name = "music"
    required = False
    startup_cleanup_complete = False

    def __init__(self, bot: Any, repository: Any, clock: Any, executor: Any, *, cache_path: Path,
                 snapshot_path: Path, channels: dict[int, int], master: int, bounds: Bounds = Bounds(),
                 provider: Any = None, library: Any = None, audio_factory: Any = None,
                 direct_until: float | None = None, tts_enabled: bool = True,
                 fail_fast: bool | Callable[[], bool] = False,
                 full_sweep: bool | Callable[[], bool] = False) -> None:
        if len(channels) > bounds.actors:
            raise CapacityError("Music configured guild capacity exceeded")
        self.bot, self.repository, self.clock, self.executor = bot, repository, clock, executor
        self.channels, self.bounds = dict(channels), bounds
        self.supervisor = TaskSupervisor(capacity=96, history_capacity=256, clock=clock)
        self.processes = ProcessPool(self.supervisor)
        self.ffmpeg = ProcessPool(self.supervisor, active=bounds.actors, waiting=0)
        self.cache = DiskCache(cache_path, executor, clock)
        self.snapshots = SnapshotStore(snapshot_path, executor, guilds=bounds.actors)
        self.provider = provider or YtDlpProvider(self.processes)
        self.library = library or CachedMediaLibrary(self.cache, self.processes, direct_until=direct_until)
        self.tts_enabled = tts_enabled
        self.fail_fast = fail_fast
        self.full_sweep = full_sweep
        self.audio_factory = audio_factory or (lambda guild: DiscordAudio(bot, guild, self.ffmpeg))
        self.actors: dict[int, MusicActor] = {}
        self.messages: dict[int, Any] = {}
        self.dashboard_views: dict[int, Any] = {}
        self._dashboard_locks = {guild: asyncio.Lock() for guild in channels}
        self._dashboard_positions: dict[int, tuple[int, int]] = {}
        self._checkpoint_positions: dict[int, tuple[int, int]] = {}
        self._rankings: dict[int, tuple[int, tuple[PlayCount, ...]]] = {}
        self._dashboard_render: dict[int, tuple] = {}
        self._history_before: dict[int, Any] = {}
        self._send_nonces: dict[int, str] = {}
        self._lock = asyncio.Lock()
        self._dirty: dict[int, Projection] = {}
        self._refresh_task = self._tick_task = None
        self.controller = MusicController(self.actor, repository, clock, channels, master)
        self.started = self.closed = self.restoring = False
        self._stopping = False
        self.error: str | None = None
        self.failed_restore: set[int] = set()
        self.cog = None

    def _spawn(self, name: str, operation: Any, seconds: float = 60):
        identity = uuid4().hex
        return self.supervisor.start(TaskSpec("music."+name, "music.runtime", identity, identity, seconds), operation)

    async def actor(self, guild: int) -> MusicActor:
        async with self._lock:
            if self.closed or self._stopping or guild not in self.channels or guild in self.failed_restore:
                raise ConflictError("Music guild is unavailable")
            if guild not in self.actors:
                if len(self.actors) >= self.bounds.actors:
                    raise CapacityError("Music actor capacity exhausted")
                volume = await self.repository.get_volume(guild, DatabaseRequest.within(3))
                self.actors[guild] = MusicActor(guild, supervisor=self.supervisor, clock=self.clock,
                    sleeper=Sleeper(), provider=self.provider, library=self.library, audio=self.audio_factory(guild),
                    repository=self.repository, text_channel_id=self.channels[guild], volume=.5 if volume is None else volume,
                    bounds=self.bounds, changed=self.changed, fail_fast=self.fail_fast, full_sweep=self.full_sweep)
            return self.actors[guild]

    def changed(self, state: Projection) -> None:
        if self.closed or self._stopping or self.restoring or state.guild_id in self.failed_restore:
            return
        self._dirty[state.guild_id] = state
        if self._refresh_task is None:
            self._refresh_task = self._spawn("dashboard-checkpoint", self._refresh)

    async def _refresh(self) -> None:
        try:
            await asyncio.sleep(.25)
            pending, self._dirty = self._dirty, {}
            for guild, state in pending.items():
                position = (state.revision, state.elapsed)
                if self._checkpoint_positions.get(guild) != position:
                    try:
                        await self.snapshots.save(state)
                        self._checkpoint_positions[guild] = position
                    except Exception:
                        self.error = "checkpoint_failed"
                try:
                    await self.dashboard(guild, state)
                except Exception:
                    self.error = "dashboard_failed"
        finally:
            self._refresh_task = None
            if self._dirty and not self.closed and not self._stopping:
                self._refresh_task = self._spawn("dashboard-checkpoint", self._refresh)

    async def wait_for_dashboard(self, guild: int) -> None:
        # A lookup may finish while the previous batch is already publishing.
        revision = self.actors[guild].projection().revision
        try:
            async with asyncio.timeout(3):
                while self._refresh_task and self._dashboard_positions.get(guild, (-1, 0))[0] < revision:
                    await asyncio.shield(self._refresh_task)
        except TimeoutError:
            # A slow Discord edit must not undo an accepted request or cancel the shared refresh.
            return

    async def dashboard(self, guild: int, state: Projection) -> None:
        async with self._dashboard_locks[guild]:
            actor = self.actors.get(guild)
            if actor is not None:
                state = actor.projection()
            revision, elapsed = self._dashboard_positions.get(guild, (-1, 0))
            if state.revision < revision:
                return
            # Revision changes publish immediately. Only advancing time uses the 20s cadence.
            if (guild in self._dashboard_render and state.revision == revision
                    and 0 <= state.elapsed - elapsed < 20):
                return
            await self._publish_dashboard(guild, state)
            if guild in self._dashboard_render:
                self._dashboard_positions[guild] = (state.revision, state.elapsed)

    async def _find_dashboard(self, guild: int, channel: Any) -> Any | None:
        import discord
        if not channel.permissions_for(channel.guild.me).read_message_history:
            raise ConflictError("Music dashboard history unavailable")
        before = self._history_before.get(guild)
        if before is None:
            async for candidate in channel.pins(limit=None):
                if _is_dashboard(candidate, channel.id, self.bot.user.id):
                    return candidate
        count = 0
        async for candidate in channel.history(limit=100, before=before):
            if _is_dashboard(candidate, channel.id, self.bot.user.id):
                self._history_before.pop(guild, None)
                return candidate
            count += 1
            before = discord.Object(id=candidate.id)
        if count == 100:
            # Continue on the next tick. A full page cannot establish absence.
            self._history_before[guild] = before
        else:
            self._history_before.pop(guild, None)
        return None

    async def _publish_dashboard(self, guild: int, state: Any) -> None:
        import discord
        channel = self.bot.get_channel(self.channels[guild])
        if channel is None or channel.id != self.channels[guild] or channel.guild.id != guild:
            raise ConflictError("Music dashboard channel unavailable")
        revision, top = self._rankings.get(guild, (-1, ()))
        if revision != state.revision:
            # Playback starts advance the actor revision; progress alone cannot change the ranking.
            top = await self.repository.list_play_counts(guild, DatabaseRequest.within(3), limit=3)
            self._rankings[guild] = (state.revision, top)
        view = build_dashboard(self.controller, state, top)
        render = (view.to_components(), state.session_id, state.generation, tuple(song.url for song in top))
        if render == self._dashboard_render.get(guild):
            view.stop()
            return
        self._dashboard_render.pop(guild, None)
        old_view = self.dashboard_views.get(guild)
        message = self.messages.get(guild)
        mentions = discord.AllowedMentions.none()
        try:
            for attempt in range(2):
                if message is None:
                    message = await self._find_dashboard(guild, channel)
                    if guild in self._history_before:
                        return
                new_dashboard = message is None
                if new_dashboard:
                    # Reuse the nonce if Discord accepted a POST whose response was lost.
                    replay = guild in self._send_nonces
                    nonce = self._send_nonces.setdefault(guild, uuid4().hex[:24])
                    try:
                        message = await channel.send(view=view, allowed_mentions=mentions, nonce=nonce)
                    except discord.NotFound:
                        # Discord retained the nonce of an already-deleted message.
                        self._send_nonces.pop(guild, None)
                        raise
                    self._send_nonces.pop(guild, None)
                    if not replay:
                        break
                    # A nonce replay may acknowledge an older payload. Remove the
                    # just-installed handlers before yielding, then confirm this render.
                    view.stop()
                    view = build_dashboard(self.controller, state, top)
                    self.messages[guild] = message
                try:
                    # Supplying suppress makes discord.py copy the existing flag bits before setting V2.
                    message = await message.edit(content=None, embeds=[], attachments=[], view=view,
                                                 suppress=message.flags.suppress_embeds, allowed_mentions=mentions)
                    break
                except Exception as error:
                    if getattr(error, "status", None) != 404:
                        raise
                    self.messages.pop(guild, None)
                    if old_view is not None:
                        old_view.stop()
                        self.dashboard_views.pop(guild, None)
                        old_view = None
                    message = None
                    if attempt:
                        raise
            self._send_nonces.pop(guild, None)
            # send/edit already registered this view. stop() on a predecessor
            # removes overlapping dispatch keys, so restore them synchronously.
            if old_view:
                old_view.stop()
                self.bot.add_view(view, message_id=message.id)
            self.messages[guild] = message
            self.dashboard_views[guild] = view
            if (old_view is None or new_dashboard) and channel.permissions_for(channel.guild.me).manage_messages:
                await channel.purge(limit=100, check=lambda item: item.id != message.id and not item.pinned
                                    and _is_dashboard(item, channel.id, self.bot.user.id))
            self._dashboard_render[guild] = render
        finally:
            if self.dashboard_views.get(guild) is not view:
                view.stop()
                if old_view and not old_view.is_finished():
                    self.bot.add_view(old_view, message_id=self.messages[guild].id)

    async def dashboard_deleted(self, guild: int | None, channel: int, message_ids: set[int]) -> None:
        if guild is None or self.channels.get(guild) != channel:
            return
        async with self._dashboard_locks[guild]:
            message = self.messages.get(guild)
            if message is None or message.id not in message_ids:
                return
            self.messages.pop(guild)
            old_view = self.dashboard_views.pop(guild, None)
            if old_view is not None:
                old_view.stop()
            self._dashboard_render.pop(guild, None)
            if guild in self.actors:
                self.changed(self.actors[guild].projection())

    async def ready(self) -> None:
        if self.closed or self._stopping: return
        for guild in self.channels:
            if guild in self.failed_restore: continue
            actor = await self.actor(guild)
            state = actor.projection()
            if (guild not in self._dashboard_render
                    or self._dashboard_positions[guild][0] != state.revision
                    or self._checkpoint_positions.get(guild) != (state.revision, state.elapsed)):
                self.changed(state)

    def _schedule_tick(self) -> None:
        if self.closed or self._stopping or self._tick_task is not None: return
        async def tick():
            try:
                await asyncio.sleep(10)
                await self.cache.cleanup()
                await self.ready()
            finally:
                self._tick_task = None
                if not self.closed and not self._stopping: self._schedule_tick()
        self._tick_task = self._spawn("periodic-checkpoint-cache", tick, 30)

    async def start(self) -> None:
        if self.started: return
        if self.closed or self._stopping: raise ConflictError("Music resource closed")
        try:
            await self.cache.start()
            self.restoring = True
            records, failed = await self.snapshots.records()
            self.failed_restore.update(failed)
            for record in records:
                try:
                    actor = await self.actor(record.guild_id)
                    await actor.ask("restore", identity=record.identity, data=record.data,
                                    session_id=record.session_id, revision=record.revision, paused=record.paused)
                    # Retain source until actor ACK. The next checkpoint replaces
                    # the acknowledged source atomically; no crash deletion gap.
                    if record.data.get("voice_channel_id"):
                        await actor.ask("connect", channel_id=record.data["voice_channel_id"])
                    await self.snapshots.save(actor.projection())
                except Exception:
                    self.failed_restore.add(record.guild_id)
                    self.error = "restore_guild_failed"
            self.restoring = False
            self.cog = build_music_cog(self)
            await self.bot.add_cog(self.cog)
            self.started = True
            self._schedule_tick()
        except BaseException:
            await self.stop()
            self.startup_cleanup_complete = (
                not self.supervisor.snapshot().active
                and not self.processes.children and not self.ffmpeg.children
                and self.executor.admitted == 0
                and self.error not in {"cog_removal_failed", "actor_close_failed", "shutdown_checkpoint_failed"}
            )
            raise

    async def stop(self) -> None:
        if self.closed:
            return
        if getattr(self, "_stopping", False):
            raise ShutdownError("Music cleanup already incomplete")
        self._stopping = True
        await self.controller.stop()
        if self.cog:
            await self.bot.remove_cog(self.cog.qualified_name)
            self.cog = None
        for task in (self._tick_task, self._refresh_task):
            if task:
                task.cancel()
        await asyncio.gather(*(task for task in (self._tick_task, self._refresh_task) if task),
                             return_exceptions=True)
        # The enclosing lifecycle retains this coroutine if any actor resists.
        for guild, actor in self.actors.items():
            if guild not in self.failed_restore:
                try:
                    await self.snapshots.save(actor.projection())
                except Exception as exc:
                    self.error = "shutdown_checkpoint_failed"
                    raise ShutdownError("Music checkpoint failed") from exc
            await actor.close()
        require_tasks_stopped(await self.supervisor.shutdown(grace_seconds=2))
        for view in self.dashboard_views.values():
            view.stop()
        await self.processes.close()
        await self.ffmpeg.close()
        await self.cache.close()
        self.closed = True
        self.startup_cleanup_complete = True


def build_music_cog(resource: MusicResource) -> Any:
    import discord
    from discord import app_commands
    from discord.ext import commands
    class MusicCog(commands.Cog):
        @app_commands.command(name="재생", description="유튜브 링크나 검색어로 노래를 재생하고, 봇을 음성 채널로 자동 초대합니다.")
        async def play(self, interaction: discord.Interaction, 검색어: str):
            await resource.controller.request(interaction, 검색어)

        @commands.Cog.listener()
        async def on_ready(self):
            # A Gateway reconnect can miss a deletion while the player is idle.
            resource._dashboard_render.clear()
            await resource.ready()

        @commands.Cog.listener()
        async def on_raw_message_delete(self, payload: discord.RawMessageDeleteEvent):
            await resource.dashboard_deleted(payload.guild_id, payload.channel_id, {payload.message_id})

        @commands.Cog.listener()
        async def on_raw_bulk_message_delete(self, payload: discord.RawBulkMessageDeleteEvent):
            await resource.dashboard_deleted(payload.guild_id, payload.channel_id, payload.message_ids)

        @commands.Cog.listener()
        async def on_message(self, message):
            await resource.controller.message(message, wait_for_dashboard=resource.wait_for_dashboard)

        @commands.Cog.listener()
        async def on_voice_state_update(self, member, before, after):
            guild = member.guild.id
            actor = resource.actors.get(guild)
            if actor is None: return
            if member.id == resource.bot.user.id:
                if before.channel and not after.channel:
                    await actor.ask("disconnected")
                elif after.channel:
                    await actor.ask("connect", channel_id=after.channel.id)
                    if not before.channel:
                        await actor.ask("bot_join", enabled=resource.tts_enabled)
                return
            state = actor.projection()
            if not state.voice_channel_id: return
            channel = resource.bot.get_channel(state.voice_channel_id)
            if channel is None:
                return
            if after.channel == channel and before.channel != channel:
                name = member.display_name
                name = name[:10]+"..." if len(name)>10 else name
                await actor.ask("tts", text=f"{name}님이 입장하셨습니다.", enabled=resource.tts_enabled)
            if before.channel == channel or after.channel == channel:
                await actor.ask("members", channel_id=channel.id, count=sum(not item.bot for item in channel.members))
    return MusicCog()
