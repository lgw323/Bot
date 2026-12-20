"""Lazy Discord components. Every mutation is routed to the guild actor."""
import asyncio
import hashlib
import inspect
import logging
import re
from contextlib import asynccontextmanager
from collections import OrderedDict
from collections.abc import Awaitable, Callable, Iterator
from dataclasses import replace
from typing import TYPE_CHECKING, Any
from urllib.parse import quote, urlsplit
from uuid import uuid4

from discordbot.music.adapters.providers import youtube_url
from discordbot.music.domain.model import Projection, Track
from discordbot.music.domain.pages import SongPages
from discordbot.music.ports.repository import Favorite, PlayCount
from discordbot.platform.diagnostics import exception_fields
from discordbot.platform.errors import AppError, AuthorizationError, CapacityError, ConflictError, ExternalPermanentError, ValidationError
from discordbot.platform.tasks import TaskSpec, TaskSupervisor, require_tasks_stopped
from discordbot.storage.ports.contracts import DatabaseRequest

if TYPE_CHECKING:
    import discord

logger = logging.getLogger(__name__)


def report_failure(stage: str, error: Exception) -> None:
    logger.warning('music.ui_failed', extra={'fields':{'stage':stage,
        'error_code':error.code.value if isinstance(error, AppError) else 'internal', **exception_fields(error)}})


class Responder:
    def __init__(self, interaction: Any, *, delete_later: Callable[[Any, float], None] | None = None) -> None:
        self.interaction = interaction
        self.delete_later = delete_later
        self.acknowledged = bool(interaction.response.is_done())
        self.finished = False

    async def _call(self, callback: Any) -> Any:
        try:
            async with asyncio.timeout(3):
                return await callback()
        except BaseException:
            self.finished = True
            raise

    async def defer(self, *, ephemeral: bool = True, thinking: bool = True) -> None:
        if not self.acknowledged and not self.finished:
            self.acknowledged = True
            await self._call(lambda: self.interaction.response.defer(ephemeral=ephemeral, thinking=thinking))

    async def send(self, content: str | None = None, **kwargs: Any) -> Any:
        if self.finished:
            return None
        callback = self.interaction.followup.send if self.acknowledged else self.interaction.response.send_message
        delay = kwargs.pop('delete_after', None) if self.acknowledged else None
        if delay is not None:
            if self.delete_later is None or not 0 <= delay <= 60:
                raise ValueError('bounded followup deletion owner required')
            kwargs['wait'] = True
        # A binding failure is known to precede any HTTP request. Leave the
        # responder available for one fallback. Once invoked, a failed send
        # can be ambiguous and must never admit a second response.
        inspect.signature(callback).bind(content=content, **kwargs)
        self.finished = True
        self.acknowledged = True
        message = await self._call(lambda: callback(content=content, **kwargs))
        if delay is not None:
            self.delete_later(message, delay)
        return message

    async def edit(self, **kwargs: Any) -> Any:
        if self.finished:
            return None
        callback = self.interaction.edit_original_response if self.acknowledged else self.interaction.response.edit_message
        self.finished = self.acknowledged = True
        return await self._call(lambda: callback(**kwargs))

    async def modal(self, modal: Any) -> None:
        if self.finished or self.acknowledged:
            raise ConflictError("Music interaction already acknowledged")
        self.finished = self.acknowledged = True
        await self._call(lambda: self.interaction.response.send_modal(modal))


class MusicController:
    def __init__(self, actors: Any, repository: Any, clock: Any, channels: dict[int, int], master: int) -> None:
        self.actors, self.repository, self.clock, self.channels, self.master = actors, repository, clock, channels, master
        self.views: dict[str, tuple[Any, float]] = {}
        # Legacy favorites have no timestamp. Never infer one from URL or SQLite rowid.
        self._saves: OrderedDict[tuple[int, str], str] = OrderedDict()
        self.delete_failures = 0
        self._deletions = TaskSupervisor(capacity=32, history_capacity=64, clock=clock)
        self._delete_tasks: set[asyncio.Task] = set()
        self._closed = False

    def responder(self, interaction: Any) -> Responder:
        return Responder(interaction, delete_later=self._delete_later)

    def _delete_later(self, message: Any, delay: float) -> None:
        async def delete() -> None:
            await asyncio.sleep(delay)
            try:
                # SDK delete(delay=...) creates an unowned background task.
                # Keep both the delay and HTTP operation in this bounded owner.
                async with asyncio.timeout(3):
                    await message.delete()
            except Exception:
                self.delete_failures += 1

        if self._closed:
            self.delete_failures += 1
            return
        identity = uuid4().hex
        try:
            task = self._deletions.start(TaskSpec('music.reply_delete', 'music.ui', identity, identity, delay+4), delete)
        except AppError:
            # The response was delivered. Cleanup saturation cannot send a
            # duplicate fallback or turn an accepted request into a failure.
            self.delete_failures += 1
            return
        self._delete_tasks.add(task)
        task.add_done_callback(self._delete_tasks.discard)

    def own(self, view: Any, seconds: float = 180) -> Any:
        for key, (old, expires) in tuple(self.views.items()):
            if expires <= self.clock.monotonic() or old.is_finished():
                old.stop()
                del self.views[key]
        if len(self.views) >= 32:
            view.stop()
            raise CapacityError("Music UI capacity exhausted")
        self.views[uuid4().hex] = (view, self.clock.monotonic() + seconds)
        return view

    def close(self) -> None:
        self._closed = True
        for task in self._delete_tasks: task.cancel()
        for view, _ in self.views.values(): view.stop()
        self.views.clear()
        self._saves.clear()

    async def stop(self) -> None:
        self.close()
        require_tasks_stopped(await self._deletions.shutdown(grace_seconds=0))

    async def actor(self, guild_id: int) -> Any:
        if guild_id not in self.channels:
            raise AuthorizationError("Music disabled for this guild")
        return await self.actors(guild_id)

    @staticmethod
    def _member_channel(member: Any, guild_id: int) -> int | None:
        guild = getattr(member, "guild", None)
        if guild is not None:
            if guild.id != guild_id:
                raise AuthorizationError("cross-guild member")
            member = guild.get_member(member.id)
            if member is None:
                raise AuthorizationError("missing member", safe_message="음성 채널을 다시 확인해 주세요.")
        channel = getattr(getattr(member, "voice", None), "channel", None)
        if channel is None:
            return None
        if channel.guild.id != guild_id or type(channel.id) is not int:
            raise AuthorizationError("cross-guild voice target")
        return channel.id

    def target(self, actor: Any, member: Any) -> int:
        state = actor.projection()
        channel = self._member_channel(member, actor.guild_id)
        idle = actor.audio.voice_idle(state.voice_channel_id)
        if type(idle) is not bool:
            raise AuthorizationError("unknown voice state", safe_message="음성 연결 상태를 다시 확인해 주세요.")
        if channel is None:
            if type(member.id) is int and member.id == self.master and state.voice_channel_id is not None:
                return state.voice_channel_id
            raise AuthorizationError("requester outside voice", safe_message="음성 채널에 먼저 참여해주세요.")
        if state.voice_channel_id not in (None, channel) and (
                idle is not True or state.current or state.queue or state.status != "idle"):
            raise AuthorizationError("occupied voice channel", safe_message="다른 음성 채널에서 사용 중입니다. 같은 채널에서 신청해 주세요.")
        return channel

    def guard(self, actor: Any, interaction: Any, state: Projection | None = None) -> Callable[[], None]:
        def check() -> None:
            current = actor.projection()
            if (interaction.guild_id != actor.guild_id or interaction.channel_id != self.channels[actor.guild_id]
                    or type(interaction.user.id) is not int):
                raise AuthorizationError("invalid Music control context")
            if state and (current.session_id, current.generation, current.voice_channel_id) != (
                    state.session_id, state.generation, state.voice_channel_id):
                raise ConflictError("stale Music panel", safe_message="재생 상태가 바뀌었습니다. 다시 열어 주세요.")
            if interaction.user.id == self.master:
                return
            channel = self._member_channel(interaction.user, actor.guild_id)
            if channel is None or current.voice_channel_id != channel:
                raise AuthorizationError("not listening here", safe_message="봇과 같은 음성 채널에서만 조작할 수 있습니다.")
            if type(actor.audio.voice_idle(channel)) is not bool:
                raise AuthorizationError("unknown voice state", safe_message="음성 연결 상태를 다시 확인해 주세요.")
        return check

    async def voice(self, actor: Any, member: Any) -> bool:
        channel = self.target(actor, member)
        if channel == actor.projection().voice_channel_id:
            return False

        def check() -> None:
            if self.target(actor, member) != channel:
                raise ConflictError("requester moved", safe_message="음성 채널이 바뀌었습니다. 다시 신청해 주세요.")

        await actor.ask("connect", channel_id=channel, guard=check)
        check()
        return True

    async def request(self, interaction: Any, query: str, *, modal: bool = False) -> None:
        responder = self.responder(interaction)
        logger.info('music.request_received', extra={'fields':{'stage':'ui_request'}})
        try:
            await responder.defer()
            actor = await self.actor(interaction.guild_id)
            channel = self.channels[interaction.guild_id]
            if interaction.channel_id != channel:
                text = f"노래 검색은 <#{channel}> 채널에서만 사용할 수 있습니다." if modal else f"노래 명령어는 <#{channel}> 채널에서만 사용할 수 있습니다."
                await responder.send(text, ephemeral=True)
                return
            url = query.strip().startswith(("http://", "https://"))
            future = await actor.ask("lookup", query=query, requester_id=interaction.user.id,
                                     request_id=str(interaction.id), enqueue=url,
                                     target=(lambda: self.target(actor, interaction.user)) if url else None)
            tracks = await future
            if not tracks:
                text = "재생목록을 처리할 수 없거나 비어있습니다." if url and "list=" in query else "노래 정보를 찾을 수 없습니다."
                await responder.send(text, ephemeral=True, delete_after=5)
            elif not url:
                pages = SongPages(interaction.guild_id, interaction.user.id, self.clock.monotonic()+180, tracks)
                await responder.edit(view=self.own(build_song_view(self, pages, "search")))
            else:
                text = (f"재생목록에서 {len(tracks)}곡을 대기열에 추가했습니다." if "list=" in query
                        else f"**{_dashboard_text(tracks[0].title, 96)}** 곡을 대기열에 추가했습니다.")
                await responder.send(text, ephemeral=True, delete_after=5)
        except asyncio.CancelledError:
            raise
        except AppError as error:
            report_failure('request', error)
            await responder.send(error.safe_message, ephemeral=True)
        except Exception as error:
            report_failure('request', error)
            await responder.send("노래 정보를 가져오는 중 오류가 발생했습니다.", ephemeral=True, delete_after=5)

    async def message(self, message: Any, *,
                      wait_for_dashboard: Callable[[int], Awaitable[None]] | None = None) -> None:
        if message.author.bot or not message.guild or self.channels.get(message.guild.id) != message.channel.id:
            return
        url = message.content.strip()
        if url.startswith("<") and url.endswith(">"):
            url = url[1:-1]
        if (getattr(message, "attachments", ()) or not re.fullmatch(r"https?://[^\s<>]+/[^\s<>]+", url)
                or url.count("://") != 1):
            return
        try:
            youtube_url(url)
        except (ValueError, ValidationError):
            return
        import discord
        try:
            actor = await self.actor(message.guild.id)
            future = await actor.ask("lookup", query=url, requester_id=message.author.id,
                                     request_id=str(message.id), enqueue=True,
                                     target=lambda: self.target(actor, message.author))
            tracks = await future
            if not tracks:
                text = "재생목록을 처리할 수 없거나 비어있습니다." if "list=" in url else "노래 정보를 찾을 수 없습니다."
            else:
                text = (f"재생목록에서 {len(tracks)}곡을 대기열에 추가했습니다." if "list=" in url
                        else f"**{_dashboard_text(tracks[0].title, 96)}** 곡을 대기열에 추가했습니다.")
            delete_after = 5
        except asyncio.CancelledError:
            raise
        except AppError as error:
            report_failure('message_request', error)
            text, delete_after = error.safe_message, 8
        except Exception as error:
            report_failure('message_request', error)
            text, delete_after = "노래 정보를 가져오는 중 오류가 발생했습니다.", 8
        else:
            if tracks and wait_for_dashboard:
                try:
                    await wait_for_dashboard(message.guild.id)
                except Exception as error:
                    report_failure('dashboard', error)
            # Check the cached message again after lookup and publication, in case it changed.
            if (tracks and message.content.strip() in (url, f"<{url}>")
                    and not getattr(message, "pinned", False) and not getattr(message, "attachments", ())):
                try:
                    async with asyncio.timeout(3):
                        await message.delete()
                except discord.NotFound:
                    pass  # Already removed by the author or a moderator.
                except Exception as error:
                    self.delete_failures += 1
                    report_failure('message_delete', error)
        # A failed send can have reached Discord. Never send a second fallback.
        await message.channel.send(text, delete_after=delete_after, allowed_mentions=discord.AllowedMentions.none())

    async def favorites(self, guild: int, user: int) -> SongPages:
        tracks = []
        for offset in range(0, 1001, 100):
            values = await self.repository.list_favorites(user, DatabaseRequest.within(3), limit=100, offset=offset)
            if offset == 1000 and values:
                raise CapacityError("favorite view exceeds bounded result capacity")
            tracks.extend(Track(hashlib.sha256(value.url.encode()).hexdigest(), value.url, value.title, 0, user) for value in values)
            if len(values) < 100: break
        order = {item: index for index, (owner, item) in enumerate(reversed(self._saves)) if owner == user}
        tracks.sort(key=lambda track: order.get(track.item_id, len(self._saves)))
        return SongPages(guild, user, self.clock.monotonic()+180, tuple(tracks))

    async def add_favorites(self, actor: Any, tracks: tuple[Track, ...], member: Any, request_id: str) -> int:
        """Keep successful entries in order; bound the whole partial batch."""
        if len(tracks) > 50:
            raise CapacityError("favorite batch exceeds fifty songs")
        added = 0
        try:
            async with asyncio.timeout(60):
                for song in tracks:
                    try:
                        future = await actor.ask("lookup", query=song.url, requester_id=member.id,
                                                 request_id=request_id+song.item_id, enqueue=True,
                                                 target=lambda: self.target(actor, member))
                        added += len(await future)
                    except AuthorizationError:
                        if not added:
                            raise
                        break
                    except AppError:
                        continue
        except TimeoutError:
            # Cancellation of the awaited result prevents a late enqueue.
            return added
        return added

    async def action(self, interaction: Any, action: str, state: Any) -> None:
        responder = self.responder(interaction)
        try:
            if interaction.guild_id != state.guild_id or self.channels.get(state.guild_id) != interaction.channel_id:
                raise AuthorizationError("cross-guild Music component")
            if action == "search":
                await responder.modal(self.own(build_search_modal(self, state.guild_id, interaction.user.id)))
                return
            if action == "volume":
                await responder.modal(self.own(build_volume_modal(self, state, interaction.user.id)))
                return
            if action in {"pause", "loop"}:
                await responder.defer(ephemeral=False, thinking=False)
            else:
                await responder.defer()
            actor = await self.actor(state.guild_id)
            guard = self.guard(actor, interaction, state)
            if action == "pause":
                # A displayed View remains dispatchable during HTTP edits. Decide
                # the toggle inside the actor, not from that captured projection.
                await actor.ask("toggle_pause", session_id=state.session_id, guard=guard)
            elif action == "loop":
                await actor.ask("loop", guard=guard)
            elif action == "skip":
                result = await actor.ask("skip", session_id=state.session_id, generation=state.generation, guard=guard)
                await responder.send("현재 노래를 건너뛰었습니다." if result else "건너뛸 노래가 없습니다.", ephemeral=True, **({"delete_after": 5} if result else {}))
            elif action == "leave":
                guard()
                current = actor.projection()
                if current.current or current.queue:
                    view = leave_confirmation(self, current, interaction.user.id)
                    await responder.edit(view=self.own(view, 30))
                else:
                    await actor.ask("leave", guard=leave_guard(self, actor, interaction, current))
                    await responder.send("음성 채널에서 퇴장했습니다.", ephemeral=True)
            elif action == "autoplay":
                result = await actor.ask("autoplay", guard=guard)
                await responder.send(f"추천 재생을 {'켰습니다' if result.autoplay else '껐습니다'}.", ephemeral=True, delete_after=5)
            elif action == "favorite":
                current = actor.projection()
                if not current.current or current.session_id != state.session_id:
                    await responder.send("재생 중인 노래가 없습니다.", ephemeral=True)
                    return
                pages = await self.favorites(state.guild_id, interaction.user.id)
                if any(song.url == current.current.url for song in pages.songs):
                    await responder.send("이미 즐겨찾기에 추가된 노래입니다.", ephemeral=True)
                    return
                await self.repository.put_favorite(interaction.user.id, Favorite(current.current.url, current.current.title), DatabaseRequest.within(3))
                key = (interaction.user.id, hashlib.sha256(current.current.url.encode()).hexdigest())
                self._saves[key] = uuid4().hex
                self._saves.move_to_end(key)
                if len(self._saves) > 4096:
                    self._saves.popitem(last=False)
                await responder.send(f"**{_dashboard_text(current.current.title, 96)}** 곡을 내 보관함에 저장했습니다.", ephemeral=True)
            elif action in {"queue", "favorites"}:
                current = actor.projection()
                pages = (await self.favorites(state.guild_id, interaction.user.id) if action == "favorites" else
                         SongPages(state.guild_id, interaction.user.id, self.clock.monotonic()+180, current.queue, current.revision))
                view = build_song_view(self, pages, action)
                await responder.edit(view=self.own(view) if pages.songs else view)
        except AppError as error:
            report_failure('action', error)
            await responder.send(error.safe_message, ephemeral=True)
        except Exception as error:
            report_failure('action', error)
            await responder.send("요청을 처리하지 못했습니다. 잠시 후 다시 시도해 주세요.", ephemeral=True)


def build_search_modal(controller: MusicController, guild_id: int, user_id: int) -> Any:
    import discord
    class SearchModal(discord.ui.Modal, title="노래 검색"):
        def __init__(self):
            super().__init__(timeout=180)
            self.query = discord.ui.TextInput(placeholder="아이유 밤편지 또는 https://youtu.be/…", max_length=2048)
            self.add_item(discord.ui.Label(text="곡명, 아티스트 또는 YouTube 링크", component=self.query))
        async def on_submit(self, interaction):
            if interaction.guild_id != guild_id or interaction.user.id != user_id:
                await controller.responder(interaction).send("이 검색창을 연 사람만 사용할 수 있습니다.", ephemeral=True)
                return
            await controller.request(interaction, self.query.value, modal=True)
    return SearchModal()


def _volume_percent(volume: float) -> str:
    # PCMVolumeTransformer caps the gain at 2.0, even for larger legacy settings.
    return f"{min(volume, 2.0) * 100:.4f}".rstrip("0").rstrip(".")


def build_volume_modal(controller: MusicController, state: Projection, user_id: int) -> "discord.ui.Modal":
    import discord

    class VolumeModal(discord.ui.Modal, title="음량 설정"):
        def __init__(self) -> None:
            super().__init__(timeout=180)
            self.percent = discord.ui.TextInput(default=_volume_percent(state.volume), max_length=16)
            self.add_item(discord.ui.Label(text="음량 (%)", description="0~200 사이의 숫자 · 현재 곡과 다음 음악 재생에 적용됩니다.",
                                           component=self.percent))

        async def on_submit(self, interaction: discord.Interaction) -> None:
            responder = controller.responder(interaction)
            try:
                if (interaction.user.id != user_id or interaction.guild_id != state.guild_id
                        or interaction.channel_id != controller.channels.get(state.guild_id)):
                    await responder.send("이 음악 채널에서 설정을 연 사람만 변경할 수 있습니다.", ephemeral=True)
                    return
                raw = self.percent.value.strip()
                if not re.fullmatch(r"[0-9]{1,3}(?:\.[0-9]+)?", raw) or float(raw) > 200:
                    await responder.send("0~200 사이의 숫자를 입력해 주세요.", ephemeral=True)
                    return
                await responder.defer()
                actor = await controller.actor(state.guild_id)
                value = float(raw) / 100
                if raw == self.percent.default and state.volume <= 2.0:
                    value = state.volume
                await actor.ask("volume", value=value, expected_volume=state.volume,
                                guard=controller.guard(actor, interaction, state))
                await responder.send(f"현재 곡과 다음 음악에 음량 {_volume_percent(value)}%를 적용합니다.", ephemeral=True)
            except AppError as error:
                report_failure("volume", error)
                await responder.send(error.safe_message, ephemeral=True)
            except Exception as error:
                report_failure("volume", error)
                await responder.send("음량을 저장하지 못했습니다. 다시 시도해 주세요.", ephemeral=True)

    return VolumeModal()


def build_song_view(controller: MusicController, pages: SongPages, kind: str) -> Any:
    import discord
    class SongView(discord.ui.LayoutView):
        def __init__(self):
            super().__init__(timeout=180)
            self.songs, self.pages, self.page_index = pages.songs, pages, 0
            self.selected: set[str] = set()
            self.save_versions = {s.item_id: controller._saves.get((pages.user_id, s.item_id))
                                  for s in pages.songs} if kind == "favorites" else {}
            self.deleting = False
            self.consumed = False
            self.adding = False
            self.updating = False
            self.render()

        async def interaction_check(self, interaction):
            try:
                pages.select((), interaction.guild_id, interaction.user.id, controller.clock.monotonic())
                if self.updating or self.adding:
                    raise ConflictError("Music view is busy", safe_message="이전 요청을 처리하고 있습니다.")
                return True
            except AppError as error:
                await controller.responder(interaction).send(error.safe_message, ephemeral=True)
                return False

        @asynccontextmanager
        async def update(self, responder):
            old_card = self.children[0]
            previous = (self.pages, self.page_index, self.selected.copy(), self.deleting, self.render_id)
            self.updating = True
            try:
                yield
                self.render()
                # Keep the SDK's registered items dispatchable until it accepts the edit.
                pending = discord.ui.LayoutView(timeout=None)
                pending.add_item(old_card)
                await responder.edit(view=self)
            except BaseException:
                self.pages, self.page_index, self.selected, self.deleting, self.render_id = previous
                self.songs = self.pages.songs
                self.clear_items()
                self.add_item(old_card)
                raise
            finally:
                self.updating = False

        def render(self):
            self.clear_items()
            self.render_id = uuid4().hex
            page = self.pages.page(self.page_index)
            offset = self.page_index * 25
            title = {"search": "검색 결과", "favorites": "내 보관함", "queue": "재생 대기열"}[kind]
            details = [f"{len(self.songs)}곡"]
            if self.pages.count > 1:
                details.append(f"{self.page_index + 1}/{self.pages.count}페이지")
            if kind == "queue" and page:
                details.append("편집하면 모두의 대기열이 바뀝니다")
            if kind == "favorites" and page:
                details.append("삭제 모드" if self.deleting else "대기열 추가 모드")
                details.append(f"{len(self.selected)}곡 선택")
                details.append("이번 실행 중 최근 저장순 · 이전 기록은 주소순")
            card = discord.ui.Container(discord.ui.TextDisplay(f"## {title}\n-# {' · '.join(details)}"), accent_colour=0xF58232)
            self.add_item(card)
            options = []
            for number, track in enumerate(page, offset + 1):
                duration = _play_time(track.duration) if track.duration else ""
                metadata = " · ".join(filter(None, (_short_label(track.uploader, 60, ""), duration)))
                options.append(discord.SelectOption(label=_short_label(f"{number}. {_short_label(track.title, 96)}", 100),
                    value=track.item_id, description=metadata or None, default=track.item_id in self.selected))
            if not options:
                hint = ("곡을 재생할 때 플레이어의 저장 버튼으로 보관함에 담으세요."
                        if kind == "favorites" else "노래 검색에서 다음 곡을 추가하세요.")
                card.add_item(discord.ui.TextDisplay(hint))
                return
            lines = []
            for number, track in enumerate(page[:3], offset + 1):
                artist = f" · {_dashboard_text(track.uploader, 32)}" if track.uploader else ""
                lines.append(f"{number}. **{_dashboard_text(track.title, 58)}**{artist}")
            card.add_item(discord.ui.TextDisplay("\n".join(lines)))
            placeholders = {"search": "대기열에 추가할 곡 선택", "queue": "관리할 곡 선택", "favorites": "곡 선택 (여러 곡 가능)"}
            select = discord.ui.Select(placeholder=placeholders[kind], options=options,
                max_values=len(options) if kind == "favorites" else 1, custom_id="music:"+kind+":select")

            async def selected(interaction):
                if not await self.interaction_check(interaction):
                    return
                visible = {track.item_id for track in self.pages.page(self.page_index)}
                chosen = set(select.values)
                if not chosen or not chosen <= visible:
                    await controller.responder(interaction).send("목록이 변경됐습니다. 곡을 다시 선택하세요.", ephemeral=True)
                    return
                if kind == "search":
                    self.selected = chosen
                    await self.perform(interaction, "add")
                else:
                    responder = controller.responder(interaction)
                    try:
                        async with self.update(responder):
                            if kind == "favorites":
                                self.selected.difference_update(visible)
                            else:
                                self.selected.clear()
                            self.selected.update(chosen)
                    except Exception as error:
                        report_failure("selection", error)

            select.callback = selected
            card.add_item(discord.ui.ActionRow(select))
            if kind == "queue":
                card.add_item(discord.ui.ActionRow(
                    self.button("맨 위로", "move", "q_move_top", disabled=not self.selected or len(self.songs) < 2),
                    self.button("선택 곡 삭제", "remove", "q_remove", disabled=not self.selected)))
                card.add_item(discord.ui.ActionRow(
                    self.button("섞기", "shuffle", "music:shuffle", disabled=len(self.songs) < 2),
                    self.button("전체 삭제", "clear", "music:clear")))
            elif kind == "favorites":
                card.add_item(discord.ui.ActionRow(
                    self.button("이 페이지 선택", "page", "music:favorites:page",
                                disabled=all(track.item_id in self.selected for track in page)),
                    self.button("전체 선택", "all", "music:favorites:all", disabled=len(self.selected) == len(self.songs)),
                    self.button("선택 해제", "none", "music:favorites:none", disabled=not self.selected)))
                action = "delete" if self.deleting else "add"
                can_apply = 0 < len(self.selected) <= 50
                action_style = discord.ButtonStyle.danger if self.deleting else discord.ButtonStyle.success
                card.add_item(discord.ui.ActionRow(
                    self.button("선택 곡 삭제" if self.deleting else "대기열에 추가", action, "music:favorites:"+action,
                                disabled=not can_apply, style=action_style if can_apply else discord.ButtonStyle.secondary),
                    self.button("추가 모드" if self.deleting else "삭제 모드", "mode", "music:favorites:mode")))
                if len(self.selected) > 50:
                    card.add_item(discord.ui.TextDisplay("한 번에 최대 50곡을 선택할 수 있습니다."))
            if self.pages.count > 1:
                card.add_item(discord.ui.ActionRow(
                    self.button("이전", "previous", "music:previous", disabled=self.page_index == 0),
                    self.button("다음", "next", "music:next", disabled=self.page_index + 1 == self.pages.count)))

        def button(self, label, action, custom_id, *, disabled=False, style=discord.ButtonStyle.secondary):
            render_id = self.render_id
            changes_songs = action in {"move", "remove", "shuffle", "clear", "add", "delete"}
            if changes_songs:
                custom_id = f"{custom_id}:{render_id}"
            button = discord.ui.Button(label=label, custom_id=custom_id, disabled=disabled, style=style)
            async def callback(interaction):
                if changes_songs and render_id != self.render_id:
                    await controller.responder(interaction).send("목록이 변경됐습니다. 곡을 다시 선택하세요.", ephemeral=True)
                    return
                await self.perform(interaction, action)
            button.callback = callback
            return button

        async def perform(self, interaction, action):
            responder = controller.responder(interaction)
            try:
                current = self.pages
                selected = current.select(tuple(song.item_id for song in current.songs if song.item_id in self.selected),
                                        interaction.guild_id, interaction.user.id, controller.clock.monotonic())
                if self.updating or self.adding:
                    raise ConflictError("Music view is busy", safe_message="이전 요청을 처리하고 있습니다.")
                if action in {"previous", "next", "page", "all", "none", "mode"}:
                    async with self.update(responder):
                        if action == "previous": self.page_index = max(0, self.page_index-1)
                        if action == "next": self.page_index = min(current.count-1, self.page_index+1)
                        if action in {"previous", "next"} and kind == "queue": self.selected.clear()
                        if action == "page": self.selected.update(song.item_id for song in current.page(self.page_index))
                        if action == "all": self.selected = {song.item_id for song in current.songs}
                        if action == "none": self.selected.clear()
                        if action == "mode": self.deleting = not self.deleting
                    return
                if action == "clear":
                    view = build_clear_confirmation(controller, current)
                    await responder.send(ephemeral=True, view=controller.own(view, 30))
                    return
                if action in {"move", "remove", "shuffle"}:
                    if action != "shuffle" and len(selected) != 1: raise ConflictError("select one queue item")
                    async with self.update(responder):
                        await responder.defer(thinking=False)
                        actor = await controller.actor(current.guild_id)
                        await actor.ask("edit", action=action, item_id=selected[0].item_id if selected else None,
                                        revision=current.revision, guard=controller.guard(actor, interaction))
                        state = actor.projection()
                        self.songs = state.queue
                        self.pages = replace(current, songs=state.queue, revision=state.revision)
                        self.page_index = min(self.page_index, self.pages.count - 1)
                        self.selected.clear()
                elif action in {"add", "delete"}:
                    if not selected: raise ConflictError("no selected Music items")
                    if self.consumed: raise ConflictError("Music selection already consumed")
                    if len(selected) > 50:
                        raise CapacityError("select at most fifty favorites per request")
                    if action == "delete":
                        if kind != "favorites" or not self.deleting:
                            raise ConflictError("stale delete button")
                        revision = self.render_id
                        versions = {song.item_id: self.save_versions[song.item_id] for song in selected}

                        async def remove(click):
                            if (self.consumed or self.adding or self.updating or self.is_finished()
                                    or revision != self.render_id or not self.deleting
                                    or any(controller._saves.get((current.user_id, key)) != value
                                           for key, value in versions.items())):
                                raise ConflictError("stale delete", safe_message="목록이 바뀌었습니다. 보관함을 다시 열어 주세요.")
                            current.select(tuple(versions), click.guild_id, click.user.id, controller.clock.monotonic())
                            self.consumed = True  # A partial batch cannot safely be replayed.
                            count = 0
                            for song in selected:
                                if controller._saves.get((current.user_id, song.item_id)) != versions[song.item_id]:
                                    raise ConflictError("favorite changed", safe_message="저장된 곡이 바뀌어 삭제를 중단했습니다. 보관함을 다시 확인해 주세요.")
                                count += await controller.repository.remove_favorite(current.user_id, song.url, DatabaseRequest.within(3))
                                controller._saves.pop((current.user_id, song.item_id), None)
                            self.stop()
                            return f"내 보관함에서 {count}곡을 삭제했습니다."

                        confirm = confirmation(controller, current.guild_id, current.user_id, "선택 곡 삭제",
                            f"내 보관함에서 **{len(selected)}곡**을 삭제할까요? 대기열은 유지됩니다.", remove)
                        await responder.send(ephemeral=True, view=controller.own(confirm, 30))
                        return
                    self.adding = True
                    try:
                        await responder.defer(thinking=False)
                        # Voice admission has no enqueue effect. Keep retries
                        # available if it fails, but serialize concurrent clicks.
                        actor = await controller.actor(current.guild_id)
                        await controller.voice(actor, interaction.user)
                        self.consumed = True
                        if kind == "search":
                            try:
                                def still_here() -> None:
                                    if controller.target(actor, interaction.user) != actor.projection().voice_channel_id:
                                        raise ConflictError("requester moved", safe_message="음성 채널을 다시 확인해 주세요.")
                                await actor.ask("enqueue", tracks=tuple(replace(song, item_id=uuid4().hex) for song in selected),
                                                request_id=str(interaction.id), guard=still_here)
                            except (AuthorizationError, CapacityError, ConflictError):
                                # Actor queue validation rejects before mutation.
                                self.consumed = False
                                raise
                            added = len(selected)
                        else:
                            added = await controller.add_favorites(actor, selected, interaction.user, str(interaction.id))
                        text = f"대기열에 {added}곡을 추가했습니다." if added else "추가할 곡을 불러오지 못했습니다. 잠시 후 다시 시도하세요."
                        self.stop()
                        await responder.edit(view=_result_view(text))
                    finally:
                        self.adding = False
            except AppError as error:
                report_failure('selection', error)
                await responder.send(error.safe_message, ephemeral=True)
            except Exception as error:
                report_failure('selection', error)
                await responder.send("노래 정보를 가져오는 중 오류가 발생했습니다.", ephemeral=True)
    return SongView()


def _result_view(text: str) -> "discord.ui.LayoutView":
    import discord
    view = discord.ui.LayoutView(timeout=None)
    view.add_item(discord.ui.TextDisplay(text))
    return view


def confirmation(controller, guild, owner, label, prompt, execute):
    import discord
    view = discord.ui.LayoutView(timeout=30)
    row = discord.ui.ActionRow()
    view.add_item(discord.ui.Container(discord.ui.TextDisplay(
        f"## {label}\n{prompt}\n-# 30초 안에 확인해 주세요."), row, accent_colour=0xF58232))
    expires = controller.clock.monotonic() + 30
    claimed = False
    for confirm in (False, True):
        button = discord.ui.Button(label=label if confirm else "취소",
            style=discord.ButtonStyle.danger if confirm else discord.ButtonStyle.secondary)

        async def callback(click, confirm=confirm):
            nonlocal claimed
            responder = controller.responder(click)
            try:
                if (click.guild_id != guild or click.channel_id != controller.channels.get(guild)
                        or type(click.user.id) is not int or click.user.id != owner):
                    raise AuthorizationError("confirmation owner", safe_message="요청한 사람만 확인할 수 있습니다.")
                if claimed or controller._closed or controller.clock.monotonic() >= expires:
                    raise ConflictError("confirmation expired", safe_message="확인이 만료됐습니다. 다시 요청해 주세요.")
                claimed = True
                view.stop()
                await responder.defer(thinking=False)
                if controller.clock.monotonic() >= expires:
                    raise ConflictError("expired", safe_message="확인이 만료됐습니다. 다시 요청해 주세요.")
                text = await execute(click) if confirm else f"{label} 요청을 취소했습니다."
                await responder.edit(view=_result_view(text))
            except AppError as error:
                await responder.send(error.safe_message, ephemeral=True)
            except Exception as error:
                report_failure("confirmation", error)
                await responder.send("처리 결과를 확인할 수 없습니다. 목록을 다시 확인해 주세요.", ephemeral=True)
        button.callback = callback
        row.add_item(button)
    return view


def leave_guard(controller, actor, interaction, state, expires=None):
    def check():
        controller.guard(actor, interaction, state)()
        current = actor.projection()
        if (current.revision != state.revision or current.attempt != state.attempt
                or current.status != state.status or current.queue != state.queue
                or expires is not None and controller.clock.monotonic() >= expires):
            raise ConflictError("stale leave", safe_message="재생 상태가 바뀌었거나 확인이 만료됐습니다. 다시 요청해 주세요.")
    return check


def leave_confirmation(controller, state, owner):
    expires = controller.clock.monotonic() + 30
    async def leave(click):
        actor = await controller.actor(state.guild_id)
        await actor.ask("leave", guard=leave_guard(controller, actor, click, state, expires))
        return "재생을 중단하고 음성 채널에서 퇴장했습니다."

    status = player_status(state.status)[0]
    return confirmation(controller, state.guild_id, owner, "음성 퇴장",
        f"현재 **{status}** · 대기 **{len(state.queue)}곡** 삭제\n재생을 중단하고 퇴장할까요?", leave)


def build_clear_confirmation(controller: MusicController, pages: SongPages) -> Any:
    import discord
    view = discord.ui.LayoutView(timeout=30)
    row = discord.ui.ActionRow()
    view.add_item(discord.ui.Container(discord.ui.TextDisplay(
        f"## 대기열 전체 삭제\n다음 {len(pages.songs)}곡을 삭제할까요? 현재 곡은 계속 재생됩니다."), row))
    expiry = controller.clock.monotonic()+30
    claimed = False
    for label, confirmed in (("전체 삭제", True), ("취소", False)):
        button = discord.ui.Button(label=label, custom_id="music:clear:"+str(confirmed),
            style=discord.ButtonStyle.danger if confirmed else discord.ButtonStyle.secondary)
        async def callback(interaction, confirmed=confirmed):
            nonlocal claimed
            responder = controller.responder(interaction)
            try:
                pages.select((), interaction.guild_id, interaction.user.id, controller.clock.monotonic())
                if controller.clock.monotonic() >= expiry or claimed: raise ConflictError("confirmation expired")
                claimed = True
                if confirmed:
                    await responder.defer(thinking=False)
                    actor = await controller.actor(pages.guild_id)
                    await actor.ask("edit", action="clear", revision=pages.revision,
                                    guard=controller.guard(actor, interaction))
                view.stop()
                text = f"대기열에서 {len(pages.songs)}곡을 삭제했습니다." if confirmed else "전체 삭제를 취소했습니다."
                await responder.edit(view=_result_view(text))
            except AppError as error: await responder.send(error.safe_message, ephemeral=True)
            except Exception as error:
                report_failure("queue_confirmation", error)
                await responder.send("대기열을 확인하지 못했습니다. 다시 열어 주세요.", ephemeral=True)
        button.callback = callback
        row.add_item(button)
    return view


def _short_label(value: str, limit: int, fallback: str = "제목 없음") -> str:
    # Direction overrides and control characters can disguise labels and links.
    line = " ".join(value.split())
    clean = re.sub(r"[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]", "", line).strip() or fallback
    return clean if len(clean) <= limit else clean[:limit - 1] + "…"


def _dashboard_text(value: str, limit: int, fallback: str = "제목 없음") -> str:
    import discord
    text = _short_label(value, limit, fallback).replace("<", "‹").replace(">", "›")
    # Metadata is plain text, including when a title looks like a Discord link.
    text = re.sub(r"(https?:|discord\.)(?=//|gg/)", r"\1" + "\u200b", text, flags=re.IGNORECASE)
    return re.sub(r"([\\\[\]()*_`~|#])", r"\\\1", discord.utils.escape_mentions(text))


def _dashboard_url(value: str | None) -> str | None:
    if not value or any(char.isspace() or not char.isprintable() or char in "<>\\" for char in value):
        return None
    try:
        parts = urlsplit(value)
        if parts.scheme not in {"http", "https"} or not parts.hostname or parts.username is not None:
            return None
    except ValueError:
        return None
    url = quote(value, safe="/:?&=%#@!$+,;-._~[]")
    return url if len(url) <= 2048 else None


def _play_time(seconds: int) -> str:
    minutes, seconds = divmod(seconds, 60)
    hours, minutes = divmod(minutes, 60)
    return f"{hours}:{minutes:02}:{seconds:02}" if hours else f"{minutes}:{seconds:02}"


def player_status(status: str) -> tuple[str, int]:
    return {
        "playing": ("재생 중", 0xF58232), "paused": ("일시정지", 0xE6A345),
        "preparing": ("곡 준비 중", 0x545A65), "starting": ("재생 준비 중", 0x545A65),
        "retry": ("재생 오류 · 다시 시도 중", 0xE6A345), "failed": ("재생 오류", 0xDA4848),
        "disconnected": ("음성 연결 복구 중", 0xE6A345),
        "tts": ("음성 안내 중", 0x545A65), "tts_starting": ("음성 안내 준비 중", 0x545A65),
    }.get(status, ("재생 대기", 0x545A65))


def _player_card(state: Projection) -> "discord.ui.Container":
    import discord
    status, accent = player_status(state.status)
    card = discord.ui.Container(accent_colour=accent)
    song = state.current
    if song:
        title = _dashboard_text(song.title, 100)
        artist = _dashboard_text(song.uploader, 60, "알 수 없는 아티스트")
        url = _dashboard_url(song.url)
        if url:
            artist += f"  ·  [원곡](<{url}>)"
        header = discord.ui.TextDisplay(f"-# {status}\n## {title}\n{artist}")
        cover = _dashboard_url(song.thumbnail)
        if cover:
            thumbnail = discord.ui.Thumbnail(cover, description=f"{_short_label(song.title, 100)} 표지")
            card.add_item(discord.ui.Section(header, accessory=thumbnail))
        else:
            card.add_item(header)
        elapsed = max(0, state.elapsed)
        if song.duration:
            elapsed = min(elapsed, song.duration)
            # Leave space for hour-long timestamps on narrow mobile screens.
            segments = 8 if song.duration >= 3600 else 10
            filled = segments * elapsed // song.duration
            bar = "■" * filled + "□" * (segments - filled)
            progress = f"`{_play_time(elapsed)}  {bar}  {_play_time(song.duration)}`\n-# {100 * elapsed // song.duration}% 재생"
        else:
            progress = f"`{_play_time(elapsed)}` 경과\n-# 길이 미상"
        card.add_item(discord.ui.TextDisplay(f"{progress}  ·  음량 {_volume_percent(state.volume)}%{' · 음소거' if not state.volume else ''}"))
    else:
        if state.status == "idle":
            status = "재생 대기 · 음성 채널 연결됨" if state.voice_channel_id else "음성 채널 연결 대기"
        hint = ("**노래 검색**으로 다음 곡을 골라 주세요." if state.voice_channel_id
                else "음성 채널에 참여하고 **노래 검색**으로 첫 곡을 골라 주세요.")
        card.add_item(discord.ui.TextDisplay(
            f"-# {status}  ·  다음 재생 음량 {_volume_percent(state.volume)}%\n## 음악 주크박스\n{hint}"))
    if state.status == "idle" and state.error in {"playback_failed_three_times", "preparation_capacity_exhausted"}:
        card.add_item(discord.ui.TextDisplay("재생 오류 · 곡을 준비하지 못했어요. 다른 곡을 선택해 주세요."))
    return card


def dashboard_buttons(message: "discord.Message") -> Iterator["discord.Button"]:
    import discord
    remaining = list(message.components)
    while remaining:
        component = remaining.pop()
        if component.type is discord.ComponentType.button:
            yield component
        remaining.extend(getattr(component, "children", ()))


def build_dashboard(controller: MusicController, state: Projection,
                    top: tuple[PlayCount, ...] = ()) -> "discord.ui.LayoutView":
    import discord
    view = discord.ui.LayoutView(timeout=None)
    card = _player_card(state)
    # Stable custom IDs support rollback. The numeric wire IDs identify the displayed track.
    stamp = hashlib.sha256(f"{state.session_id}:{state.generation}:{state.voice_channel_id}".encode()).digest()
    track_id = (int.from_bytes(stamp[:4], "big") & 0x3FFFFFF8) | 0x40000000
    track_controls = {name: track_id + i for i, name in enumerate(
        ("pause", "skip", "favorite", "loop", "autoplay", "volume", "leave"))}

    def button(action: str, label: str, emoji: str | None = None, *, active: bool = False,
               disabled: bool = False) -> discord.ui.Button:
        item = discord.ui.Button(label=label, emoji=emoji, custom_id="music:" + action, disabled=disabled,
                                 id=track_controls.get(action),
                                 style=discord.ButtonStyle.danger if action == "leave" else discord.ButtonStyle.success if active else discord.ButtonStyle.secondary)

        async def callback(interaction: discord.Interaction) -> None:
            if action in track_controls:
                wire_id = (interaction.data or {}).get("id")
                if wire_id is None and interaction.message is not None:
                    wire_id = next((component.id for component in dashboard_buttons(interaction.message)
                                    if component.custom_id == item.custom_id), None)
                if str(wire_id) != str(track_controls[action]):
                    await controller.responder(interaction).send("곡이 바뀌었습니다. 플레이어에서 다시 눌러 주세요.", ephemeral=True)
                    return
            await controller.action(interaction, action, state)

        item.callback = callback
        return item

    paused = state.status == "paused"
    no_song = state.current is None
    card.add_item(discord.ui.ActionRow(
        button("pause", "계속 재생" if paused else "일시정지", "▶️" if paused else "⏸️",
               active=paused, disabled=no_song or state.status not in {"playing", "paused"}),
        button("skip", "건너뛰기", "⏭️", disabled=no_song),
        button("favorite", "곡 저장", disabled=no_song)))
    mode = state.loop.value
    if mode == 2:
        card.add_item(discord.ui.TextDisplay("-# 전체 반복 중에는 건너뛴 곡도 다시 재생됩니다."))
    card.add_item(discord.ui.ActionRow(
        button("loop", ("반복 없음", "한 곡 반복", "전체 반복")[mode]),
        button("autoplay", "추천 켜짐" if state.autoplay else "추천 꺼짐"),
        button("volume", "음량"),
        button("leave", "음성 퇴장", disabled=no_song and not state.queue and state.voice_channel_id is None)))
    card.add_item(discord.ui.Separator())
    if state.queue:
        lines = [f"**다음 재생**  ·  {len(state.queue)}곡"]
        for index, track in enumerate(state.queue[:2], 1):
            detail = f"  ·  {_dashboard_text(track.uploader, 32)}" if track.uploader else ""
            lines.append(f"`{index}`  {_dashboard_text(track.title, 54)}{detail}")
        card.add_item(discord.ui.TextDisplay("\n".join(lines)))
    else:
        card.add_item(discord.ui.TextDisplay("-# 대기열이 비어 있습니다."))
    card.add_item(discord.ui.ActionRow(
        button("search", "노래 검색", active=no_song), button("queue", "대기열"), button("favorites", "보관함")))
    if top:
        choices = {hashlib.sha256(song.url.encode()).hexdigest(): song for song in top[:3]}
        popular = discord.ui.Select(placeholder="서버 인기곡에서 추가 · 재생 시작 기준", custom_id="music:popular", options=[
            discord.SelectOption(label=_short_label(song.title, 88), value=key,
                                 description=f"{rank}위 · {song.count}회 재생")
            for rank, (key, song) in enumerate(choices.items(), 1)])

        async def request(interaction: discord.Interaction) -> None:
            match (interaction.data or {}).get("values"):
                case [str(key)]:
                    song = choices.get(key)
                case _:
                    song = None
            if song is None or interaction.guild_id != state.guild_id:
                await controller.responder(interaction).send("인기곡 목록에서 다시 선택해 주세요.", ephemeral=True)
                return
            await controller.request(interaction, song.url)

        popular.callback = request
        card.add_item(discord.ui.ActionRow(popular))
    view.add_item(card)
    return view
