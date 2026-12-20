"""Bounded, read-only presentation of validated playback observations."""
from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
from typing import Any, Callable

from discordbot.platform.diagnostics import verified_symbol

KST = timezone(timedelta(hours=9))
PHASES = {
    'failed': '재생 작업 실패 · 후속 처리 미확인',
    'scheduled': '재생 지연 · 재시도 예약',
    'retrying': '재생 지연 · 재시도 실행 중',
    'prepared': '준비 완료 · 재생 시작 대기',
    'started': '재생 시작 신호 확인 · 실제 청취 미확인',
    'interrupted': '재생 일시 중단 · 안내 음성 처리 중',
    'disconnected': '재생 중단 · 음성 연결 끊김',
    'capacity': '준비 중단 · 처리 용량 부족',
    'cancelled': '재생 취소',
    'skipped': '곡 건너뜀',
    'ended': '재생 종료 신호 확인 · 실제 청취 미확인',
    'exhausted': '해당 곡 재생 실패 · 3회 소진',
}
TERMINAL = {'cancelled', 'skipped', 'ended', 'exhausted'}


def frame_lines(safe: dict[str, Any]) -> list[tuple[int, str]]:
    locations = safe.get('stack_frames', ())
    symbols = safe.get('stack_symbols', (None,) * len(locations))
    groups = safe.get('frame_causes', (0,) * len(locations))
    return [(group, f'{symbol} ({loc})' if symbol else loc)
            for loc, symbol, group in zip(locations, symbols, groups)]


@dataclass(frozen=True, slots=True)
class PlaybackUpdate:
    cycle: str
    attempt: int
    work: str
    phase: str
    at: datetime
    delay: int | None = None
    evidence: tuple[str, ...] = ()
    details: tuple[str, ...] = ()

    def summary(self, evidence: tuple[str, ...]) -> str:
        result = PHASES[self.phase]
        if self.phase == 'scheduled' and self.delay:
            result += f' ({self.delay}초 후)'
        stamp = self.at.astimezone(KST).strftime('%Y-%m-%d %H:%M:%S KST')
        return '\n'.join([result, *evidence[:2], f'앱 시도 {self.attempt}/3 · {stamp}', *evidence[2:]])


def playback_update(safe: dict[str, Any], phase: str, at: datetime, line: int,
                    error: str, details: list[str]) -> PlaybackUpdate:
    evidence = ()
    if phase == 'failed':
        frames = [text for group, text in frame_lines(safe) if group == 0]
        origin = frames[-1] if frames else '미확인'
        handler = frames[0] if frames else '미확인'
        if type(line) is int:
            loc = f'discordbot/music/application/actor.py:{line}'
            method = 'MusicActor._dispatch' if safe.get('stage') == 'playback_callback' else 'MusicActor._work.run'
            symbol = verified_symbol(loc, method)
            if symbol:
                handler = f'{symbol} ({loc})'
        reason = safe.get('reason')
        status = safe.get('http_status')
        cause = (f'HTTP {status} 응답 확인' if status is not None else
                 '외부 도구의 403 문구 분류 · 실제 HTTP 응답 미확인' if reason == 'http_forbidden' else
                 '재생 종료 오류 신호' if safe.get('stage') == 'playback_callback' else
                 '세부 원인 미확인')
        evidence = (f'최근 실패 발생 · {origin}', f'처리 · {handler}', cause)
        details = [f'UTC {at.isoformat(timespec="seconds")} · {error}', f'처리 · {handler}', *details]
    delay = safe.get('retry_delay_seconds')
    return PlaybackUpdate(safe['cycle_id'], safe['attempt_number'], safe['work_id'], phase, at,
                          int(delay) if delay in (3, 8) else None, evidence, tuple(details))


@dataclass(slots=True)
class PlaybackCard:
    """One send claim per retained cycle. Edits never fall back to sending."""
    latest: PlaybackUpdate
    failure: PlaybackUpdate
    history: list[str] = field(default_factory=list)
    claimed: bool = False
    message: Any = None
    view: Any = None
    detail: str = ''

    def update(self, event: PlaybackUpdate) -> bool:
        if self.latest.phase in TERMINAL or event.attempt < self.latest.attempt:
            return False
        if event.phase == 'failed':
            if self.history and self.failure.work == event.work:
                return False
            self.failure = event
            self.history.append(f'{event.attempt}회 실패 Work ID · {event.work}')
            self.history = self.history[-3:]
        self.latest = event
        return True

    def button(self, channel: int, authorize: Callable[[int], bool], now: Callable[[], float]):
        import discord
        view = discord.ui.View(timeout=600)
        expires = now() + 600
        button = discord.ui.Button(label='관리자 상세', style=discord.ButtonStyle.secondary)

        async def show(interaction: Any) -> None:
            user = getattr(getattr(interaction, 'user', None), 'id', None)
            message_id = getattr(getattr(interaction, 'message', None), 'id', None)
            permitted = (type(user) is int and authorize(user) is True
                         and interaction.channel_id == channel and type(message_id) is int
                         and message_id == getattr(self.message, 'id', None)
                         and not view.is_finished() and now() < expires)
            await interaction.response.send_message(
                self.detail if permitted else '상세 정보를 볼 수 없거나 만료되었습니다.',
                ephemeral=True, allowed_mentions=discord.AllowedMentions.none())

        button.callback = show
        view.add_item(button)
        self.view = view
        return view
