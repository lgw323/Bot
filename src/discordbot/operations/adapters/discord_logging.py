"""Optional existing-channel notifications; bounded, redacted, lifecycle owned."""
from __future__ import annotations

import asyncio
from collections import OrderedDict, deque
from contextvars import ContextVar
from dataclasses import dataclass, field, replace
from datetime import datetime, timezone
import hashlib
import logging
import math
import re
import threading
from pathlib import Path
from typing import Any, Awaitable, Callable
from uuid import uuid4

from discordbot.platform.diagnostics import EXCEPTION_TYPES, exception_fields, safe_exception_fields
from discordbot.platform.diagnostic_locations import PUBLIC_FRAME_PATHS
from discordbot.platform.context import current_correlation
from discordbot.storage.adapters.probe_diagnostics import safe_probe_fields
from discordbot.platform.errors import AppError, ErrorCode
from discordbot.platform.tasks import CancellationBehavior, TaskSpec
from discordbot.operations.adapters.gateway_observations import GatewayObservations
from discordbot.operations.adapters.gateway_sdk_diagnostics import GatewaySDKDiagnostics
from discordbot.operations.adapters.operation_notifications import (
    OperationNotifications, operation_key, result_content, startup_content,
)
from discordbot.operations.adapters.notice_cards import CardMetadata, notice_embed
from discordbot.operations.adapters.panel_links import panel_link
from discordbot.operations.adapters.playback_cards import (
    PHASES, TERMINAL, PlaybackCard, PlaybackUpdate, frame_lines, playback_update,
)

logger = logging.getLogger(__name__)
_delivering = ContextVar('discord_log_delivery', default=False)
EVENTS = frozenset({'database.probe_failed', 'database.probe_contention', 'database.probe_recovered',
    'music.playback_progress', 'music.playback_ended', 'music.command_failed', 'music.work_failed', 'music.ui_failed', 'music.decoder_failed',
    'music.smoke_failed', 'task.failed', 'task.deadline_exceeded', 'runtime.failed',
    'process.failed', 'runtime.shutdown_failed',
    'watch.invite', 'watch.close', 'watch.maintenance', 'watch.shutdown', 'watch.metadata'})
STAGES = frozenset('playback_callback connect enqueue lookup started ended result tts leave close control prepare start retry '
    'prefetch autoplay reconnect disconnect speech restore action pcm_decode live_smoke probe shutdown empty join-tts '
    'request message_request message_delete dashboard selection'.split())
STATES = frozenset('idle preparing starting playing paused retry disconnected tts tts_starting connecting'.split())
DISPOSITIONS = frozenset('bounded_busy hard deadline_pending recovery_expired'.split())
ERRORS = frozenset(code.value for code in ErrorCode)
# Feature emitters use typed result codes as well as the common failed result.
# Admit only known operational outcomes; expected user rejection/cancellation and
# cleanup-pending observations do not become new error notifications.
FAILURE_RESULTS = {
    'watch.shutdown': frozenset({'deadline', 'uncertain_close'}),
    'watch.metadata': frozenset({'unavailable'}),
}
RESULTS = ERRORS | frozenset({'failed', 'success', 'delivery_failed', 'deadline', 'uncertain_close', 'unavailable'})
TRANSIENT = ('WSServerHandshakeError', 'ConnectionClosed', 'Invalid response status',
    'WebSocket closed with 1006', 'Disconnected from voice', 'Attempting a reconnect',
    'ClientConnectorError', 'gaierror', 'websockets.exceptions', 'discord.errors.ConnectionClosed')
EXTERNAL_SOURCES = frozenset({'discord.client', 'discord.gateway', 'discord.http',
    'discord.voice_client', 'discord.voice_state', 'aiohttp.client', 'aiohttp.connector'})
PROJECT_SOURCES = frozenset(path[:-3].replace('/', '.').removesuffix('.__init__')
    for path in PUBLIC_FRAME_PATHS if path.startswith('discordbot/')) | {'discordbot', 'discordbot.events', 'discordbot.watch.web'}


@dataclass(frozen=True, slots=True)
class Notice:
    title: str
    description: str
    color: int
    attempts: int = 0
    nonce: str = field(default_factory=lambda: uuid4().hex[:24])
    dedup_key: str = ""
    receipt: str = ""  # Validated operational outcome key, never an interaction payload.
    card: CardMetadata = field(default_factory=CardMetadata)
    follow_panel: bool = True
    playback: PlaybackUpdate | None = None
    incident: str | None = None
    recovery_only: bool = False


def connection_interval(start: object, end: object) -> str:
    """Display an observed SDK-event interval, never an outage/SLA duration.

    Monotonic readings have an arbitrary origin, so only their finite,
    nonnegative difference is meaningful. Do not turn bad readings into zero or
    an exact seven-day interval; the upper bound limits presentation only.
    """
    if type(start) not in (int, float) or type(end) not in (int, float):
        return '미확인'
    try:
        if not math.isfinite(start) or not math.isfinite(end):
            return '미확인'
        elapsed = end - start
        if not math.isfinite(elapsed) or elapsed < 0:
            return '미확인'
    except (OverflowError, ValueError):
        return '미확인'
    if elapsed < 1:
        return '1초 미만'
    if elapsed > 7 * 86400:
        return '7일 초과 (표시 상한)'
    rounded = f'{elapsed:.1f}'.rstrip('0').rstrip('.')
    return f'약 {rounded}초'


def diagnostic_fields(fields: dict[str, Any]) -> dict[str, object]:
    """Revalidate exported fields; private text is never a fallback."""
    safe = {key:value for key,value in safe_probe_fields(fields).items()
            if type(value) in (str, int, bool)}
    safe.pop('operation', None)  # Also handles non-database events.
    choices = {'stage': STAGES, 'state_before': STATES, 'state_after': STATES, 'result': RESULTS,
        'exception_type': EXCEPTION_TYPES | {'unexpected'}, 'cause_type': EXCEPTION_TYPES | {'unexpected'},
        'probe_disposition': DISPOSITIONS,
        'reason': frozenset('executable_not_found process_start_failure process_io_failure child_nonzero '
            'provider_rejected auth_required no_audio_format download_failed http_forbidden timeout '
            'invalid_output empty_output cache_read_failure cache_write_failure cache_publish_failure '
            'output_limit js_runtime_missing http_rate_limited http_server_error http_rejected transport_error'.split())}
    for key, allowed in choices.items():
        value = fields.get(key)
        if type(value) is str and value in allowed:
            safe[key] = value
    for key in ('voice_connected', 'probe_recovery_safe'):
        if type(fields.get(key)) is bool:
            safe[key] = fields[key]
    for key in ('healthy_probes', 'read_admitted', 'write_admitted'):
        value = fields.get(key)
        if type(value) is int and 0 <= value <= 100000:
            safe[key] = value
    value = fields.get('child_exit_code')
    if type(value) is int and -255 <= value <= 255:
        safe['child_exit_code'] = value
    value = fields.get('http_status')
    if type(value) is int and 100 <= value <= 599:
        safe['http_status'] = value
    value = fields.get('retry_delay_seconds')
    if type(value) in (int, float) and math.isfinite(value) and 0 <= value <= 86400:
        safe['retry_delay_seconds'] = round(value, 2)
    if fields.get('reconnect_scheduled') is True:
        safe['reconnect_scheduled'] = True
    number = fields.get('attempt_number')
    if type(number) is int and 1 <= number <= 3:
        safe['attempt_number'] = number
    phase = fields.get('playback_phase')
    if type(phase) is str and phase in PHASES and phase != 'failed':
        safe['playback_phase'] = phase
    for key in ('work_id', 'incident_id', 'cycle_id', 'audio_attempt'):
        value = fields.get(key)
        if type(value) is str and re.fullmatch(r'[a-f0-9]{32}', value):
            safe[key] = value
    safe.update(safe_exception_fields(fields))
    return safe


def _utf16_size(value: str) -> int:
    return len(value.encode('utf-16-le')) // 2


def _summary(error: str, safe: dict[str, object], recovered: bool) -> str:
    """Fixed explanatory templates, never interpolated exception text."""
    if recovered:
        return 'DB 읽기 회복을 확인했습니다. 쓰기 성공 여부는 별도 확인이 필요합니다.'
    if safe.get('probe_disposition') == 'bounded_busy':
        return 'DB가 일시적으로 사용 중입니다. 제한된 복구 확인을 기다리고 있습니다.'
    status = safe.get('http_status')
    if status is None and safe.get('reason') == 'http_forbidden':
        return '외부 도구의 403 문구 분류 · 실제 HTTP 응답 미확인'
    if status == 429:
        return '외부 서비스가 요청을 제한했습니다(HTTP 429). 재시도 대기 상태를 확인하세요.'
    if type(status) is int and status >= 500:
        return f'외부 서비스가 HTTP {status} 응답을 반환했습니다. 제공자 상태를 확인하세요. 세부 원인은 미확정입니다.'
    if type(status) is int and status >= 400:
        return f'외부 서비스가 HTTP {status} 응답을 반환했습니다. 요청·접근 조건을 확인하세요.'
    if error == 'deadline_exceeded' or safe.get('exception_type') in {'TimeoutError', 'ServerTimeoutError', 'SocketTimeoutError', 'ConnectionTimeoutError'}:
        return '작업 또는 외부 응답 대기 시간이 초과됐습니다. 지연의 세부 원인은 미확정입니다.'
    if error in {'database_unavailable', 'data_integrity'}:
        return 'DB 작업을 완료하지 못했습니다. 단계·SQLite 분류와 복구 상태를 확인하세요.'
    if error == 'capacity':
        return '처리 용량이 부족합니다. 대기 작업과 자원 사용량을 확인하세요.'
    if error in {'external_temporary', 'external_permanent'}:
        return '외부 연동을 완료하지 못했습니다. 연결 상태와 아래 분류를 확인하세요. 세부 원인은 미확정입니다.'
    return '작업을 완료하지 못했습니다. 오류 코드와 공개 코드 위치를 함께 확인하세요. 세부 원인은 미확정입니다.'


def _bounded_block(core: list[str], details: list[str]) -> str:
    """Keep identity and useful leading details; clip whole lines before the fence."""
    opening, closing = '```text\n', '\n```'
    marker = '… 상세 일부 생략 (Discord 길이 제한)'
    lines = list(core)
    for index, line in enumerate(details):
        trial = opening + '\n'.join([*lines, line]) + closing
        reserve = _utf16_size('\n' + marker) if index + 1 < len(details) else 0
        if _utf16_size(trial) + reserve > 2000:
            lines.append(marker)
            break
        lines.append(line)
    return opening + '\n'.join(lines) + closing


def notice(record: logging.LogRecord) -> Notice | None:
    """Export safe classified evidence, never raw messages, arguments or traceback text."""
    name = record.name if type(record.name) is str else 'external'
    if name == __name__ or _delivering.get():
        return None
    fields = getattr(record, 'fields', {})
    fields = fields if isinstance(fields, dict) else {}
    event = fields.get('event', record.msg)
    result = fields.get('result')
    event = event if type(event) is str else None
    result = result if type(result) is str else None
    project = name == 'discordbot' or name.startswith('discordbot.')
    recovered = project and event == 'database.probe_recovered' and result == 'success'
    feature_failure = (project and type(event) is str and type(result) is str
        and result in FAILURE_RESULTS.get(event, ()))
    structured_failure = project and (result in ('failed', 'deadline_exceeded') or feature_failure)
    actor = name == 'discordbot.music.application.actor'
    progress = actor and event == 'music.playback_progress'
    if record.levelno < logging.WARNING and not structured_failure and not recovered and not progress:
        return None
    if record.levelno < logging.ERROR and not project:
        return None
    if record.levelno < logging.ERROR and type(record.msg) is str and any(word in record.msg for word in TRANSIENT):
        return None
    source = name if name in PROJECT_SOURCES | EXTERNAL_SOURCES else 'discordbot' if project else 'external'
    event = event if type(event) is str and event in EVENTS else 'application.log'
    error = fields.get('error_code')
    if type(error) is not str or error not in ERRORS:
        # A typed result is the code when the emitter did not supply one. Do not
        # invent a cause for generic delivery/cleanup failure observations.
        error = (result if feature_failure and result in ERRORS else
            'deadline_exceeded' if project and event == 'watch.shutdown' and result == 'deadline'
            else 'unspecified')
    safe = diagnostic_fields(fields) if project else {}
    info = record.exc_info
    if type(info) is tuple and len(info) == 3 and isinstance(info[1], BaseException):
        # Third-party discord.client errors do not use our structured emitters.
        # Capture only allowlisted categories/public frames from the actual error.
        safe.update(safe_exception_fields(exception_fields(info[1])))
    if (source == 'discord.client' and type(record.msg) is str and record.msg == 'Attempting a reconnect in %.2fs'
            and type(record.args) is tuple and len(record.args) == 1):
        # Exact pinned SDK template only. Never format/interpolate library text.
        retry = diagnostic_fields({'retry_delay_seconds': record.args[0]})
        if 'retry_delay_seconds' in retry:
            safe.update(retry, reconnect_scheduled=True)
    if 'correlation_id' not in safe:
        context = current_correlation()
        if context is not None:
            safe.update(safe_exception_fields({'correlation_id': context.correlation_id}))
    if error == 'unspecified' and type(safe.get('http_status')) is int and safe['http_status'] >= 400:
        error = 'external_temporary' if safe['http_status'] == 429 or safe['http_status'] >= 500 else 'external_permanent'
    disposition = safe.get('probe_disposition')
    recovery = ('recovered' if recovered else 'pending' if disposition in {'bounded_busy', 'deadline_pending'} or safe.get('reconnect_scheduled')
        else 'latched; operator review required' if disposition in {'hard', 'recovery_expired'} else 'unconfirmed')
    is_error = not recovered and (record.levelno >= logging.ERROR or structured_failure and disposition != 'bounded_busy')
    stamp = datetime.fromtimestamp(record.created, timezone.utc)
    supplied_time = fields.get('timestamp')
    if project and isinstance(supplied_time, str) and len(supplied_time) <= 40:
        try:
            parsed = datetime.fromisoformat(supplied_time)
            if parsed.tzinfo is not None:
                stamp = parsed.astimezone(timezone.utc)
        except (ValueError, OverflowError):
            pass
    feature = event.split('.')[0] if event != 'application.log' else source.split('.')[0] if source in EXTERNAL_SOURCES else 'application'
    lines = [f'Summary: {_summary(error, safe, recovered)}',
        f'Severity: {"RECOVERED" if recovered else "ERROR" if is_error else "WARNING"}',
        f'Time: {stamp.isoformat(timespec="seconds")}', f'Feature: {feature}',
        f'Module: {source}', f'Event: {event}', f'Code: {error}', f'Recovery: {recovery}',
        f'Correlation: {safe.get("correlation_id", "미제공") }']
    details = [f'{key}: {value}' for key, value in safe.items()
        if key not in {'stack_frames', 'stack_symbols', 'frame_causes', 'exception_chain',
                       'chain_relations', 'correlation_id'}]
    if 'exception_chain' in safe:
        chain, links = safe['exception_chain'], safe.get('chain_relations', ())
        path = chain[0]
        for index, kind in enumerate(chain[1:]):
            relation = links[index] if index < len(links) else 'relation_unconfirmed'
            path += f' --{relation}--> {kind}'
        details.append('exception_chain: ' + path)
    if 'stack_frames' in safe:
        details.append('Stack (공개 코드 위치, 소스·로컬값 제외):')
        for group, text in frame_lines(safe):
            label = f'[{group} {safe["exception_chain"][group]}] ' if 'frame_causes' in safe else ''
            details.append(f'  at {label}{text}')
    if safe.get('trace_limited'):
        details.append('Trace: 일부 위치·원인은 비공개/상한 때문에 생략됨. 전체 traceback이 아닙니다.')
    if actor and event in {'music.work_failed', 'music.playback_ended', 'music.playback_progress'}:
        phase = safe.get('playback_phase') if progress else 'failed'
        if phase and all(key in safe for key in ('cycle_id', 'work_id', 'attempt_number')):
            if 'correlation_id' in safe:
                details.insert(0, f'Correlation: {safe["correlation_id"]}')
            update = playback_update(safe, phase, stamp, record.lineno, error, details)
            color = (0xFF0000 if phase == 'exhausted' else 0xF58232 if phase in {'started', 'ended'}
                     else 0x95A5A6 if phase in TERMINAL else 0xF1C40F)
            return Notice('음악 재생 상태', update.summary(update.evidence), color,
                          card=CardMetadata(occurred_at=stamp), playback=update)
        if progress:
            return None
    stable = [source, event, error, recovery] + [f'{key}={value}' for key, value in sorted(safe.items())
        if key not in {'work_id', 'incident_id', 'correlation_id', 'retry_delay_seconds', 'read_admitted', 'write_admitted'}]
    title = 'DB 회복 확인' if recovered else 'Bot 장애' if is_error else 'Bot 주의'
    if event in ('watch.invite', 'watch.close'):
        title = '시청 초대 실패' if event == 'watch.invite' else '시청방 종료 확인 실패'
    return Notice(title, _bounded_block(lines, details),
        0x2ECC71 if recovered else 0xFF0000 if is_error else 0xF1C40F, dedup_key='|'.join(stable),
        incident=safe.get('incident_id') if event.startswith('database.probe_') else None,
        recovery_only=recovered,
        card=CardMetadata((('중요도', 'RECOVERED' if recovered else 'ERROR' if is_error else 'WARNING'),
                           ('구성 요소', feature), ('복구 상태', recovery)), occurred_at=stamp),
        follow_panel=not (project and event in {'task.failed', 'task.deadline_exceeded'}
            and type(fields.get('task_name')) is str and fields['task_name'] in {'panel-follow-notices', 'operations-panel'}
            and type(fields.get('owner_type')) is str and fields['owner_type'] == 'operations'))


class NotificationHandler(logging.Handler):
    def __init__(self, owner: DiscordLogging) -> None:
        super().__init__(logging.INFO)
        self.owner = owner
        self.audio_attempts: OrderedDict[str, None] = OrderedDict()

    def emit(self, record: logging.LogRecord) -> None:
        try:
            # Retain Watch server diagnostics locally. Discord receives Bot integration failures.
            fields = getattr(record, 'fields', None)
            event = fields.get('event', record.msg) if isinstance(fields, dict) else record.msg
            if (record.name == 'discordbot.watch.web' or
                    isinstance(event, str) and event in ('watch.shutdown', 'watch.maintenance', 'watch.metadata') or
                    isinstance(fields, dict) and fields.get('service') == 'watch-web'):
                return
            # An actor-owned decoder failure is reported again by start() or
            # the validated end callback. Keep the local warning, avoid a second card.
            if type(fields) is dict and type(record.msg) is str:
                if record.name == 'discordbot.music.application.actor' and record.msg == 'music.work_started':
                    attempt = fields.get('audio_attempt')
                    if type(attempt) is str and re.fullmatch(r'[a-f0-9]{32}', attempt):
                        self.audio_attempts[attempt] = None
                        if len(self.audio_attempts) > 128:
                            self.audio_attempts.popitem(last=False)
                elif (record.name == 'discordbot.music.adapters.audio' and record.msg == 'music.decoder_failed'
                      and type(fields.get('work_id')) is str and fields['work_id'] in self.audio_attempts):
                    return
            item = notice(record)
            if item is not None:
                self.owner.enqueue(item)
        except Exception:
            # Optional diagnostics must never replace the caller's exception or
            # abort command completion. Do not call handleError/re-log: both may
            # expose the original private record or recurse into this handler.
            with self.owner.lock:
                self.owner.format_failures += 1
                self.owner.dropped += 1


class DiscordLogging:
    name = 'discord-logging'
    required = False

    def __init__(self, bot: Any, channel: int, clock: Any, supervisor: Any, *,
                 state: Path | None = None, executor: Any | None = None, release: str = 'unknown') -> None:
        self.bot, self.channel, self.clock, self.supervisor = bot, channel, clock, supervisor
        self.queue: deque[Notice] = deque()
        self.incidents: OrderedDict[str, Any] = OrderedDict()
        self.gateway_incident: str | None = None
        self.playbacks: OrderedDict[str, PlaybackCard] = OrderedDict()
        self.authorize_detail: Callable[[int], bool] = lambda user: False
        self.recent: OrderedDict[str, float] = OrderedDict()
        self.lock = threading.Lock()
        self.handler = NotificationHandler(self)
        self.task = None
        self.closed = True
        self.announced = False
        self.started = False
        self.next_send = 0.0
        self.dropped = self.failures = self.delivered = 0
        self.format_failures = 0
        if (state is None) != (executor is None):
            raise ValueError('operational notices require both state and bounded executor')
        self.operations = OperationNotifications(state, executor) if state is not None else None
        self.release = release
        self.disconnected_at: float | None = None
        self.disconnect_observed = False
        self.gateway_sdk = GatewaySDKDiagnostics()
        self.gateway_failure: str | None = None
        self.disconnect_callbacks = 0
        self.last_recovery_at: float | None = None
        self.delay_reported = False
        self.connection_observations = GatewayObservations()
        self.connection_observation_failures = 0
        self.reconnects = self.uncertain = self.suppressed = self.storage_failures = self.retries = 0
        self.next_operation_poll = 0.0
        self.on_delivered: Callable[[int], None] | None = None
        self.panel_failures = 0
        self.panel_link_provider: Callable[[], Awaitable[str | None]] | None = None
        self.panel_link_failures = 0

    def _playback_notice(self, item: Notice, event: PlaybackUpdate) -> Notice | None:
        # Called under the existing queue lock. Successful cycles alone never alert.
        card = self.playbacks.get(event.cycle)
        if card is None:
            if event.phase != 'failed':
                return None
            card = self.playbacks[event.cycle] = PlaybackCard(event, event)
            if len(self.playbacks) > 128:
                _, old = self.playbacks.popitem(last=False)
                if old.view is not None:
                    old.view.stop()
        if not card.update(event):
            return None
        self.playbacks.move_to_end(event.cycle)
        card.detail = _bounded_block([f'Cycle ID · {event.cycle}', f'현재 Work ID · {event.work}',
                                      *card.history], list(card.failure.details))
        return replace(item, description=event.summary(card.failure.evidence))

    def enqueue(self, item: Notice, *, priority: bool = False) -> bool:
        with self.lock:
            if self.closed:
                return False
            item = replace(item, card=item.card.with_context(self.release, self._now()))
            now = self.clock.monotonic()
            if item.playback is not None:
                event = item.playback
                item = self._playback_notice(item, event)
                if item is None:
                    return False
                for index, pending in enumerate(self.queue):
                    if pending.playback is not None and pending.playback.cycle == event.cycle:
                        self.queue[index] = item
                        return True
                priority = event.phase in TERMINAL
            if item.incident:
                for index, pending in enumerate(self.queue):
                    if pending.incident == item.incident:
                        if pending.recovery_only and item.recovery_only:
                            self.suppressed += 1
                            return False
                        if item.recovery_only and not pending.recovery_only:
                            # Keep the cause in a single summary if recovery won the delivery race.
                            item = replace(item, recovery_only=False, description=pending.description,
                                card=replace(item.card, fields=(*item.card.fields, ('최종 판정', 'DB 읽기 회복 확인 · 쓰기 미확인'))))
                        self.queue[index] = item
                        return True
            key = item.dedup_key or item.title + item.description
            if item.playback is None and item.incident not in self.incidents and key in self.recent and now - self.recent[key] < 60:
                self.suppressed += 1
                return False
            if len(self.queue) >= 32:
                self.dropped += 1
                if not priority:
                    return False
                displaced = self.queue.pop()
                if self.operations is not None and displaced.receipt == self.operations.queued:
                    self.operations.queued = None
            if item.playback is None:
                self.recent[key] = now
                self.recent.move_to_end(key)
                if len(self.recent) > 128:
                    self.recent.popitem(last=False)
            if priority:
                self.queue.appendleft(item)
            else:
                self.queue.append(item)
            return True

    def _now(self) -> datetime:
        return self.clock.now() if hasattr(self.clock, 'now') else datetime.now(timezone.utc)

    def _connection_tick(self) -> float | None:
        """An optional measurement failure must not unwind a gateway callback."""
        try:
            value = self.clock.monotonic()
            return value if type(value) in (int, float) and math.isfinite(value) else None
        except Exception:
            return None

    async def poll_operations(self) -> None:
        if self.operations is None or self.closed or self.clock.monotonic() < self.next_operation_poll:
            return
        self.next_operation_poll = self.clock.monotonic() + 5
        try:
            async with asyncio.timeout(2):
                row = await self.operations.snapshot(self._now())
            if row is not None:
                key = operation_key(row)
                title, text, color, card = result_content(row)
                item = Notice(title, text, color, nonce=hashlib.sha256(key.encode()).hexdigest()[:24],
                              dedup_key='operation:' + key, receipt=key, card=card)
                if self.enqueue(item):
                    self.operations.admitted(row)
        except Exception:
            # Optional, bounded metadata cannot replace the caller's failure or
            # leak raw corrupt data/paths to another logging handler.
            self.storage_failures += 1
            self.next_operation_poll = self.clock.monotonic() + 60

    def _observe_connection(self, event: str, *, end: object = None,
                            callback: str = 'ready', enqueued: bool = False, classification: str = 'unknown',
                            close_code: int | None = None) -> None:
        """Optional safe metadata cannot interrupt Gateway callbacks or notify Discord."""
        try:
            try:
                latency = getattr(self.bot, 'latency', None)
            except Exception:
                latency = None
            if event == 'disconnect':
                fields = self.connection_observations.disconnected(latency)
            elif event == 'recovered':
                fields = self.connection_observations.recovered(
                    self.disconnected_at, end, callback, enqueued, latency)
                fields['recovery_class'] = classification
            else:
                fields = {'event': 'discord.gateway_disconnect_retry_observed',
                          'before_initial_ready': not self.announced,
                          'sdk_callback': 'disconnect'}
            if event != 'recovered':
                fields['observed_socket_close_code'] = close_code
            fields['disconnect_callback_count'] = self.disconnect_callbacks
            fields['sdk_failure_signal'] = self.gateway_failure
            logger.info(fields['event'], extra={'fields': fields})
        except Exception:
            self.connection_observation_failures += 1

    async def ready(self, *, recovery_event: str = 'ready') -> None:
        if self.closed:
            return
        if not self.announced:
            self.announced = True
            self.gateway_sdk.take_failure()
            await self.poll_operations()
            if self.closed:
                return
            row = self.operations.current if self.operations is not None else None
            text, card = startup_content(self.release, row, self._now())
            self.enqueue(Notice('Bot · Discord 연결 확인',
                text, 0x3498DB, card=card, dedup_key='lifecycle:first-connection'), priority=True)
            return
        if self.disconnect_observed or self.disconnected_at is not None:
            end = self._connection_tick()
            elapsed = connection_interval(self.disconnected_at, end)
            self.reconnects += 1
            repeated = (end is not None and self.last_recovery_at is not None
                        and 0 <= end - self.last_recovery_at < 60)
            brief_resume = (recovery_event == 'resumed' and end is not None
                            and self.disconnected_at is not None and 0 <= end - self.disconnected_at <= 2)
            self.gateway_failure = self.gateway_sdk.take_failure() or self.gateway_failure
            routine = brief_resume and not repeated and self.disconnect_callbacks == 1 and not self.gateway_failure
            classification = 'resume' if recovery_event == 'resumed' else 'session_reestablished'
            if routine:
                classification = 'isolated_brief_resume'
            elif repeated or self.disconnect_callbacks > 1:
                classification = 'repeated_reconnect'
            enqueued = False
            if self.delay_reported:
                # A queued "still waiting" message would be stale after recovery.
                with self.lock:
                    for item in self.queue:
                        if item.dedup_key == 'lifecycle:recovery-pending':
                            self.queue.remove(item)
                            break
            if not routine:
                enqueued = self.enqueue(Notice('Discord 연결 회복',
                    'Discord 연결이 회복되었습니다. Bot 준비 상태는 별도 확인이 필요합니다.',
                    0x2ECC71, dedup_key='lifecycle:reconnected', incident=self.gateway_incident,
                    card=CardMetadata((('관측된 연결 이벤트 간격', elapsed), ('중단 원인', '확인되지 않음'),
                        ('측정 범위', 'SDK의 중단·복구 이벤트 사이 관측값이며, 실제 통신 장애 전체 시간이 아닙니다.')))), priority=True)
            self._observe_connection('recovered', end=end, callback=recovery_event, enqueued=enqueued,
                                     classification=classification)
            self.last_recovery_at = end
        self.disconnected_at = None
        self.disconnect_observed = False

    def _observed_close_code(self) -> int | None:
        # The callback can run after discord.py has already installed the replacement socket.
        try:
            socket = self.bot.ws.socket
            code = socket.close_code if socket.closed is True else None
            if isinstance(code, int) and not isinstance(code, bool):
                value = int.__int__(code)
                if 1000 <= value <= 4999:
                    return value
        except Exception:
            pass  # Optional socket metadata cannot break reconnection.
        return None

    async def disconnected(self) -> None:
        if self.closed:
            return
        code = self._observed_close_code()
        signal = self.gateway_sdk.take_failure()
        if not signal and code in {1002, 1003, 1006, 1007, 1008, 1009, 1011, 4001, 4002, 4003,
                                   4004, 4005, 4007, 4008, 4009, 4010, 4011, 4012, 4013, 4014}:
            signal = 'gateway_close'
        if not self.announced or self.disconnect_observed:
            self.disconnect_callbacks += 1
            self.gateway_failure = signal or self.gateway_failure
            self._observe_connection('retry', close_code=code)
        else:
            self.gateway_failure = signal
            self.disconnect_callbacks = 1
            self.delay_reported = False
            self.gateway_incident = uuid4().hex
            self.disconnected_at = self._connection_tick()
            self.disconnect_observed = True
            self._observe_connection('disconnect', close_code=code)

    def _check_recovery_delay(self) -> None:
        if not self.disconnect_observed or self.delay_reported or self.disconnected_at is None:
            return
        now = self._connection_tick()
        if now is not None and now - self.disconnected_at >= 60:
            self.delay_reported = True
            self.enqueue(Notice('Discord 연결 복구 대기',
                '연결 중단 이벤트 이후 60초 동안 Discord 세션 복구 이벤트가 관측되지 않았습니다.',
                0xE67E22, dedup_key='lifecycle:recovery-pending', incident=self.gateway_incident, follow_panel=False), priority=True)
            logger.warning('discord.gateway_recovery_pending', extra={'fields': {
                'event': 'discord.gateway_recovery_pending',
                'connection_sequence': self.connection_observations.disconnects,
                'disconnect_callback_count': self.disconnect_callbacks,
            }})

    async def resumed(self) -> None:
        await self.ready(recovery_event='resumed')  # Shared state prevents resumed+ready double announcements.

    async def start(self) -> None:
        if self.started:
            return
        self.started = True
        self.closed = False
        self.gateway_sdk.install()
        logging.getLogger().addHandler(self.handler)
        self.bot.add_listener(self.ready, 'on_ready')
        self.bot.add_listener(self.disconnected, 'on_disconnect')
        self.bot.add_listener(self.resumed, 'on_resumed')
        self.schedule()

    def schedule(self) -> None:
        if self.closed:
            return
        async def sample() -> None:
            await asyncio.sleep(1)
            self._check_recovery_delay()
            await self.poll_operations()
            await self.deliver_one()
        try:
            self.task = self.supervisor.start(TaskSpec('discord-log-delivery', 'operations', 'notify', 'logging', 15,
                cancellation_behavior=CancellationBehavior.CANCEL_ON_SHUTDOWN, emit_routine_events=False), sample)
        except AppError:
            self.disable()
            return  # Optional notifications must not unwind the bot's core resources.
        def done(task: Any) -> None:
            if self.closed:
                return
            if not task.cancelled() and task.exception() is None:
                self.schedule()
            else:
                self.disable()
        self.task.add_done_callback(done)

    def _detach_listeners(self) -> None:
        self.closed = True
        with self.lock:
            for card in self.playbacks.values():
                if card.view is not None:
                    card.view.stop()
            self.playbacks.clear()
            self.incidents.clear()
        self.gateway_sdk.remove()
        logging.getLogger().removeHandler(self.handler)
        self.bot.remove_listener(self.ready, 'on_ready')
        self.bot.remove_listener(self.disconnected, 'on_disconnect')
        self.bot.remove_listener(self.resumed, 'on_resumed')

    def disable(self) -> None:
        self._detach_listeners()
        with self.lock:
            self.dropped += len(self.queue)
            self.queue.clear()
        logger.warning('discord.log_worker_unavailable')

    async def deliver_one(self) -> None:
        if self.closed or not self.bot.is_ready() or self.clock.monotonic() < self.next_send:
            return
        with self.lock:
            if not self.queue:
                return
            item = self.queue.popleft()
            existing = self.incidents.get(item.incident)
            if existing is None and (item.recovery_only or item.incident in self.incidents):
                # An unpaired recovery or uncertain send must not create another alert.
                self.suppressed += 1
                return
            card = None
            if item.playback is not None:
                card = self.playbacks.get(item.playback.cycle)
                if card is None or card.claimed and card.message is None:
                    self.dropped += 1
                    return
        import discord
        self.next_send = self.clock.monotonic() + 5
        navigation = None
        if self.panel_link_provider is not None:
            try:
                async with asyncio.timeout(2):
                    candidate = await self.panel_link_provider()
                navigation = panel_link(candidate, channel=self.channel)
                if candidate is not None and navigation is None:
                    self.panel_link_failures += 1
            except asyncio.CancelledError:
                self.dropped += 1
                raise  # No delivery claim or alert send has occurred.
            except Exception:
                self.panel_link_failures += 1
        try:
            embed = notice_embed(item.title, item.description, item.color, item.card, panel_link=navigation)
        except Exception:
            # A presentation failure is known before any claim/network I/O. Do
            # not export the raw item or turn it into an uncertain send retry.
            self.format_failures += 1
            self.dropped += 1
            return
        if item.receipt:
            if self.operations is None:
                self.dropped += 1
                return
            try:
                async with asyncio.timeout(2):
                    await self.operations.claim(item.receipt)
            except asyncio.CancelledError:
                self.dropped += 1
                raise
            except Exception:
                self.storage_failures += 1
                self.dropped += 1
                self.operations.queued = None
                self.next_operation_poll = self.clock.monotonic() + 60
                return
        context = _delivering.set(True)
        sent = False
        try:
            async with asyncio.timeout(5):
                if existing is not None:
                    await existing.edit(embed=embed, allowed_mentions=discord.AllowedMentions.none())
                    self.delivered += 1
                    return
                if card is not None and card.message is not None:
                    await card.message.edit(embed=embed, allowed_mentions=discord.AllowedMentions.none())
                    self.delivered += 1
                    return
                channel = self.bot.get_channel(self.channel) or await self.bot.fetch_channel(self.channel)
                options = {}
                if card is not None:
                    options['view'] = card.button(self.channel, self.authorize_detail, self.clock.monotonic)
                    card.claimed = True
                if item.incident:
                    self.incidents[item.incident] = None
                    if len(self.incidents) > 128:
                        self.incidents.popitem(last=False)
                message = await channel.send(embed=embed,
                    allowed_mentions=discord.AllowedMentions.none(), nonce=item.nonce, **options)
                if item.incident:
                    self.incidents[item.incident] = message
                if card is not None:
                    card.message = message
            sent = True
            self.delivered += 1
            if self.on_delivered is not None and item.follow_panel:
                try:
                    self.on_delivered(message.id)
                except Exception:
                    self.panel_failures += 1  # Never retry an already delivered notice.
            if item.receipt:
                try:
                    async with asyncio.timeout(2):
                        await self.operations.delivered(item.receipt)
                except Exception:
                    # Message success is known in this process, while persisted
                    # delivery certainty is not. Never send it again blindly.
                    self.storage_failures += 1
        except asyncio.CancelledError:
            if not sent:
                self.uncertain += 1
                self.failures += 1
                self.dropped += 1
            raise
        except Exception as exc:
            self.failures += 1
            # Retry only an explicit rate-limit rejection, once and at most 30s
            # later. No additional application retry on timeouts/5xx. The pinned
            # SDK's internal retries use enforce_nonce with this stable nonce.
            retry = isinstance(exc, discord.RateLimited) or isinstance(exc, discord.HTTPException) and exc.status == 429
            delay = getattr(exc, 'retry_after', 5)
            scheduled = False
            if retry and item.incident and existing is None:
                self.incidents.pop(item.incident, None)
            if retry and card is not None and card.message is None:
                # Explicit rejection is the only safe way to release a send claim.
                card.claimed = False
                if card.view is not None:
                    card.view.stop()
            if retry and item.attempts == 0 and type(delay) in (int, float) and math.isfinite(delay) and 0 <= delay <= 30:
                with self.lock:
                    if len(self.queue) < 32 and (card is None or card.latest is item.playback):
                        self.queue.appendleft(replace(item, attempts=1))
                        self.next_send = self.clock.monotonic() + max(5, delay)
                        scheduled = True
                        self.retries += 1
            if item.receipt and (retry or isinstance(exc, discord.HTTPException) and exc.status < 500):
                try:
                    async with asyncio.timeout(2):
                        await self.operations.rejected(item.receipt)
                except Exception:
                    self.storage_failures += 1
            if not scheduled:
                self.dropped += 1
                if not retry and (not isinstance(exc, discord.HTTPException) or exc.status >= 500):
                    self.uncertain += 1
            logger.warning('discord.log_delivery_failed', extra={'fields': {'result': 'failed',
                'error_code': 'discord_unavailable', 'retry_scheduled': scheduled}})
        finally:
            if card is not None and card.claimed and card.message is None and card.view is not None:
                card.view.stop()
            _delivering.reset(context)

    def gauges(self) -> dict[str, float]:
        with self.lock:
            return {'discord_log_queue_depth': len(self.queue), 'discord_log_dropped': self.dropped,
                'discord_log_failures': self.failures, 'discord_log_delivered': self.delivered,
                'discord_log_format_failures': self.format_failures,
                'discord_log_panel_failures': self.panel_failures,
                'discord_log_panel_link_failures': self.panel_link_failures,
                'discord_log_suppressed': self.suppressed,
                'discord_log_retries': self.retries,
                'discord_log_uncertain': self.uncertain + (self.operations.uncertain if self.operations is not None else 0),
                'discord_log_storage_failures': self.storage_failures,
                'discord_log_reconnects': self.reconnects,
                'discord_log_worker_enabled': float(not self.closed),
                'discord_log_connection_observation_failures_total': self.connection_observation_failures,
                **self.connection_observations.gauges()}

    async def stop(self) -> None:
        self._detach_listeners()
        if self.task is not None:
            self.task.cancel()
            await asyncio.gather(self.task, return_exceptions=True)
        with self.lock:
            self.dropped += len(self.queue)
            self.queue.clear()
            self.recent.clear()
        self.handler.close()
