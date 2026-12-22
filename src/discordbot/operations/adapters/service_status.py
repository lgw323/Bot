"""Fixed, unprivileged service observations. Never an operation executor.

Only allowlisted unit fields, loopback health and projected Bot backup times are sampled.
No database, environment, credential, journal or deployment receipt is opened.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import asyncio
import json
import os
import re
import subprocess
from typing import Any, Callable

import aiohttp


@dataclass(frozen=True, slots=True)
class ServiceObservation:
    key: str
    label: str
    state: str
    health: str
    health_scope: str
    observed_at: datetime | None
    version: str | None
    version_provenance: str
    recent_job: str
    next_run: datetime | None = None
    enabled: bool | None = None
    last_trigger: datetime | None = None
    timer_active: bool | None = None
    overdue_since: datetime | None = None
    # Creation times of independently evidenced copies, never timer exits or marker mtimes.
    recoverable_copy: datetime | None = None
    deployment_copy: datetime | None = None
    backup_verdict_code: str | None = None


@dataclass(frozen=True, slots=True)
class ServiceSpec:
    key: str
    label: str
    unit: str
    health_scope: str


SERVICES = (
    ServiceSpec('bot', 'Bot', 'discord-bot.service',
                '런타임 기본 준비 검사. 외부 API·음성 재생 전체 검사는 아님'),
    ServiceSpec('backup', '정기 Bot DB 백업', 'discordbot-backup.service',
                '예약 타이머·작업 종료 기록. 업로드·복원 무결성 증명은 별도'),
    ServiceSpec('update', '승인 릴리스 업데이트', 'discordbot-update.service', '예약 타이머·업데이트 작업 종료 기록'),
    ServiceSpec('manual', '수동 요청 처리', 'discordbot-manual.service', '60초 주기 요청함 확인·작업 종료 기록'),
)
PRIMARY_SERVICE_KEYS = tuple(spec.key for spec in SERVICES)
PRIMARY_CHOICES = tuple((spec.key, spec.label) for spec in SERVICES)
LEGACY_PRIMARY_SERVICE_KEYS = ('bot', 'supper', 'forme')
# These values prove ownership of older Discord messages only.
LEGACY_MENUS = (('bot', 'watch', 'salary', 'status', 'study', 'cloudflared', 'backup', 'update', 'manual'),
                LEGACY_PRIMARY_SERVICE_KEYS, (*LEGACY_PRIMARY_SERVICE_KEYS, 'mymoney'),
                ('bot', 'watch', 'supper', 'forme', 'cloudflared', 'backup'),
                ('bot', 'watch', 'salary', 'astral', 'study', 'cloudflared', 'backup', 'update', 'manual'))
TIMERS = {key: f'discordbot-{key}.timer' for key in ('backup', 'update', 'manual')}
TIMER = TIMERS['backup']
UNITS = tuple(s.unit for s in SERVICES) + tuple(TIMERS.values()) + ('discordbot-backup-daily.service', 'discordbot-backup-retry.service')
PROPERTIES = ('Id', 'LoadState', 'ActiveState', 'SubState', 'Result', 'ExecMainStatus',
              'ExecMainExitTimestamp', 'NextElapseUSecRealtime', 'LastTriggerUSec', 'UnitFileState')
RELEASE = re.compile(r'r-[a-f0-9]{16}-[a-f0-9]{16}\Z')
CONDITION_SKIPPED = '조건 미충족 · 실행 안 됨'
UNKNOWN_VERSION = '실행 버전 미제공'
NO_JOB = '최근 작업 미확인 · 검증된 기록 미제공'


def valid_release(key: str, version: object) -> bool:
    return key == 'bot' and type(version) is str and RELEASE.fullmatch(version) is not None


def backup_status(row: ServiceObservation, now: datetime | None) -> tuple[str, str, str]:
    """Independent timer, recovery point and pre-deployment age checks."""
    schedule = recovery = deployment = '미확인'
    if (row.key != 'backup' or now is None or row.observed_at is None
            or not 0 <= (now - row.observed_at).total_seconds() <= 60):
        return schedule, recovery, deployment
    if row.timer_active is True:
        due = row.overdue_since or row.next_run
        if due is not None and due < now and (row.last_trigger is None or row.last_trigger < due):
            schedule = '예약 시각 경과 · 실행 미확인'
        elif row.next_run is not None and row.next_run > now and row.last_trigger is not None:
            schedule = '다음 예약 전'
    if row.backup_verdict_code:
        schedule = LABELS.get(row.backup_verdict_code, '확인 불가') + ' · ' + schedule
    if row.recoverable_copy is not None and row.recoverable_copy <= row.observed_at:
        age = now - row.recoverable_copy
        recovery = f'{int(age.total_seconds())}초 경과 · ' + ('목표 초과' if age > timedelta(hours=25) else '긴급 · 목표 도달' if age == timedelta(hours=25) else '목표 이내')
    if row.deployment_copy is not None and row.deployment_copy <= row.observed_at:
        deployment = '시간 조건 충족' if now - row.deployment_copy < timedelta(hours=6) else '시간 조건 미충족'
    return schedule, recovery, deployment


def unknown_observations() -> tuple[ServiceObservation, ...]:
    return tuple(ServiceObservation(s.key, s.label, '미확인', '미확인', s.health_scope,
                                   None, None, '예약 작업 · 별도 실행 버전 없음' if s.key in TIMERS
                                   else UNKNOWN_VERSION, NO_JOB) for s in SERVICES)


def validate_observations(value: object) -> tuple[ServiceObservation, ...]:
    """One public boundary for both real and injected providers; no raw text."""
    if type(value) is not tuple or len(value) != len(SERVICES):
        raise ValueError('invalid service observations')
    for row, spec in zip(value, SERVICES):
        if (type(row) is not ServiceObservation or any(type(getattr(row, name)) is not str for name in
                ('key', 'label', 'state', 'health', 'health_scope', 'version_provenance', 'recent_job'))
                or row.key != spec.key or row.label != spec.label
                or row.health_scope != spec.health_scope
                or row.state not in {'실행 중', '실행 중 아님', '실패', '예약 대기', '미확인'}
                or row.health not in {'통과', '미통과', '미확인'}
                or row.version is not None and not valid_release(row.key, row.version)):
            raise ValueError('invalid service observations')
        if row.backup_verdict_code is not None and (row.key != 'backup' or row.backup_verdict_code not in LABELS):
            raise ValueError('invalid backup verdict')
        for stamp in (row.observed_at, row.next_run, row.last_trigger, row.overdue_since,
                      row.recoverable_copy, row.deployment_copy):
            if stamp is not None and (type(stamp) is not datetime or stamp.tzinfo is None
                                      or stamp.utcoffset() != timezone.utc.utcoffset(stamp)):
                raise ValueError('invalid service observation timestamp')
        expected = ('실행 health 응답' if row.version is not None else UNKNOWN_VERSION)
        if row.key in TIMERS:
            expected = '예약 작업 · 별도 실행 버전 없음'
        if row.version_provenance != expected or row.version is not None and row.key != 'bot':
            raise ValueError('invalid service version evidence')
        if row.recent_job != NO_JOB:
            if row.key == 'manual' and row.recent_job == CONDITION_SKIPPED:
                pass
            elif row.key not in TIMERS or type(row.recent_job) is not str or re.fullmatch(
                    r'최근 작업 (정상|실패) 종료 · \d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\+00:00', row.recent_job) is None:
                raise ValueError('invalid service job evidence')
            else:
                finished = datetime.fromisoformat(row.recent_job.split(' · ')[1])
                if row.observed_at is None or finished > row.observed_at:
                    raise ValueError('future job evidence')
        if row.last_trigger is not None and (row.observed_at is None or row.last_trigger > row.observed_at):
            raise ValueError('future timer trigger')
        for stamp in (row.overdue_since, row.recoverable_copy, row.deployment_copy):
            if stamp is not None and (row.key != 'backup' or row.observed_at is None or stamp > row.observed_at):
                raise ValueError('invalid backup evidence')
        if row.timer_active is not None and (type(row.timer_active) is not bool
                or row.key not in TIMERS or row.observed_at is None):
            raise ValueError('invalid timer activity')
        if (row.enabled is not None and type(row.enabled) is not bool
                or row.key not in TIMERS and (row.next_run is not None or row.last_trigger is not None or row.enabled is not None)):
            raise ValueError('invalid service schedule')
        if row.observed_at is None and (row.state != '미확인' or row.health != '미확인'
                or row.version is not None or row.recent_job != NO_JOB or row.next_run is not None
                or row.enabled is not None or row.last_trigger is not None):
            raise ValueError('service evidence has no observation time')
    return value


def _systemd_time(value: object) -> datetime | None:
    if type(value) is not str or len(value) > 64:
        return None
    for fmt in ('%a %Y-%m-%d %H:%M:%S.%f UTC', '%a %Y-%m-%d %H:%M:%S UTC'):
        try:
            return datetime.strptime(value, fmt).replace(tzinfo=timezone.utc)
        except ValueError:
            continue
    return None


def _unit_rows(output: str) -> dict[str, dict[str, str]]:
    """Reject ambiguous/oversized output, never display unrecognized raw values."""
    if type(output) is not str or len(output) > 16384:
        return {}
    rows: dict[str, dict[str, str]] = {}
    for block in output.strip().split('\n\n'):
        row: dict[str, str] = {}
        for line in block.splitlines():
            key, sep, value = line.partition('=')
            if not sep or key not in PROPERTIES or key in row or len(value) > 256:
                return {}
            row[key] = value
        name = row.get('Id')
        if name not in UNITS or name in rows:
            return {}
        rows[name] = row
    return rows


# Shared scalar contract. Keep in sync with the independently deployed reader.
LABELS = {'ok': '정상', 'pending': '예약 대기', 'running': '실행 중', 'retry': '자동 재시도 중',
          'missed': '예약 누락', 'failed': '백업 실패', 'publish': '원격 게시 실패',
          'verify': '복원 검증 실패', 'rpo': '복구 목표 초과', 'unknown': '확인 불가'}


def backup_verdict(row, now, delay=0, changing=False):
    """Only the timestamp of a verified data point can reset the 25-hour clock."""
    def stamp(key):
        value = row.get(key)
        return value if type(value) in (float, int) and 0 < value <= now else 0

    period = 86400 if delay or row.get('daily') is True else 43200
    offset = (14400 + 60 * delay if period == 86400 else 0) - 32400
    slot = (now - offset) // period * period + offset
    age = now - slot
    data, verified = stamp('data'), stamp('verified')
    started, status = stamp('attempted'), row.get('status')
    if changing and 0 < data <= verified and row.get('unchanged_verified') is True:
        data = verified = max(verified, stamp('checked'))
    if data and now - data >= 90000:
        return 'rpo', 'bad'
    if status == 'waiting' and type(row.get('due')) in (int, float) and 0 < row['due'] < 4102444800:
        if started >= slot and now <= row['due'] + 180:
            return 'retry', 'bad'
    if status in ('failed', 'waiting') or (status == 'running' and started and now - started > 210):
        phase = row.get('phase')
        return ('publish' if phase == 'publish' else 'verify' if phase == 'verify' else 'failed'), 'bad'
    if status == 'running' and started >= slot:
        return 'running', 'bad' if age >= 3600 else 'warn' if age >= 1800 else 'idle'
    if status == 'success' and started and started < slot and age >= 900 and not (slot <= data <= verified):
        return 'missed', 'bad' if age >= 3600 else 'warn'
    if status != 'success' or not started or not data or not verified or data > verified:
        if started >= slot and age >= 1800 and status == 'success':
            return 'verify', 'bad' if age >= 3600 else 'warn'
        return 'unknown', 'idle'
    if data >= slot:
        return 'ok', 'good'
    if started >= slot and age >= 1800:
        return 'verify', 'bad' if age >= 3600 else 'warn'
    return 'pending', 'idle'


def _backup_summary():
    try:
        with open('/var/lib/discordbot-backup-health/summary.json', 'rb') as stream:
            raw = stream.read(4097)
        if len(raw) <= 4096:
            value = json.loads(raw)
            if isinstance(value, dict):
                return value
    except (OSError, ValueError, RecursionError):
        pass
    return {}


def _verified_point(summary=None) -> datetime | None:
    summary = _backup_summary() if summary is None else summary
    point, verified = summary.get('data'), summary.get('verified')
    if (type(point) in (float, int) and type(verified) in (float, int)
            and 0 < point <= verified <= datetime.now(timezone.utc).timestamp()):
        return datetime.fromtimestamp(point, timezone.utc)
    return None


def _query_units() -> dict[str, dict[str, str]]:
    result = subprocess.run(['/usr/bin/systemctl', 'show', *UNITS,
                             '--property=' + ','.join(PROPERTIES), '--no-pager'],
                            stdin=subprocess.DEVNULL, capture_output=True, text=True,
                            encoding='utf-8', errors='strict', timeout=2,
                            env={'PATH': os.defpath, 'LC_ALL': 'C', 'TZ': 'UTC'})
    rows = _unit_rows(result.stdout)
    if not rows:
        return rows
    completed = [rows.get(n,{}) for n in ('discordbot-backup.service','discordbot-backup-daily.service','discordbot-backup-retry.service')]
    reports = [r for r in completed if r.get('Result') != 'exec-condition' and _systemd_time(r.get('ExecMainExitTimestamp'))]
    if reports:
        rows['discordbot-backup.service'] = max(reports, key=lambda r:_systemd_time(r['ExecMainExitTimestamp']))
    if 'discordbot-backup.service' in rows:
        summary = _backup_summary()
        point = _verified_point(summary)
        if summary:
            row = rows['discordbot-backup.service']
            code, _ = backup_verdict(summary, datetime.now(timezone.utc).timestamp())
            finished = _systemd_time(row.get('ExecMainExitTimestamp'))
            if (row.get('Result') in ('exit-code', 'timeout', 'oom-kill', 'signal', 'core-dump')
                    and code in ('ok','pending') and finished and (not point or finished > point)):
                code = 'failed'
            row['backup_verdict_code'] = code
        if point:
            rows['discordbot-backup.service']['verified_point'] = point.isoformat()
    # list-timers converts monotonic deadlines to wall time, including the manual inbox timer.
    try:
        schedule = subprocess.run(['/usr/bin/systemctl', 'list-timers', '--all', '--no-pager',
                                   '--output=json', *TIMERS.values()], stdin=subprocess.DEVNULL,
                                  capture_output=True, text=True, timeout=1,
                                  env={'PATH': os.defpath, 'LC_ALL': 'C', 'TZ': 'UTC'})
        if schedule.returncode == 0 and len(schedule.stdout) <= 8192:
            for item in json.loads(schedule.stdout):
                if not isinstance(item, dict):
                    continue
                name, timestamp = item.get('unit'), item.get('next')
                if (name in TIMERS.values() and name in rows and type(timestamp) is int
                        and 0 < timestamp < 253402300799000000):
                    rows[name]['next_epoch_us'] = str(timestamp)
    except (ValueError, TypeError, OSError, subprocess.SubprocessError):
        pass  # Other unit observations and calendar deadlines remain available.
    return rows


async def _health(port: int, path: str) -> tuple[int, dict[str, Any]]:
    # No proxy discovery or redirects. Endpoints,
    # host, port and path are fixed at construction, never supplied by Discord.
    # The total deadline includes headers and trickling bodies; a per-socket
    # inactivity timeout or cancelling an executor awaiter would not bound it.
    async with asyncio.timeout(0.6), aiohttp.ClientSession(
            timeout=aiohttp.ClientTimeout(total=0.6), trust_env=False) as session:
        async with session.get(f'http://127.0.0.1:{port}{path}', allow_redirects=False,
                headers={'User-Agent': 'DiscordBot-LocalStatus/1', 'Accept': 'application/json'}) as response:
            if response.status not in (200, 503):
                return response.status, {}
            body = bytearray()
            async for chunk in response.content.iter_chunked(2049):
                body.extend(chunk)
                if len(body) > 2048:
                    return response.status, {}
            status = response.status
        def unique(pairs):
            result = {}
            for key, value in pairs:
                if key in result:
                    raise ValueError('duplicate health property')
                result[key] = value
            return result
        value = json.loads(body, object_pairs_hook=unique)
        return status, value if type(value) is dict else {}


class ReadOnlyServiceStatus:
    """A fresh bounded sample per refresh; no cache of an old healthy result."""

    def __init__(self, executor: Any, *, bot_port: int = 9010,
                 now: Callable[[], datetime] = lambda: datetime.now(timezone.utc)) -> None:
        if type(bot_port) is not int or not 1 <= bot_port <= 65535:
            raise ValueError('invalid loopback health port')
        self.executor, self.now = executor, now
        self.endpoints = {'bot': (bot_port, '/health/ready')}

    async def snapshot(self) -> tuple[ServiceObservation, ...]:
        return await self._sample()

    async def _sample(self) -> tuple[ServiceObservation, ...]:
        # Stamp the START, not the end, of sampling so slow/old evidence cannot
        # look newer than it is. Permission/transport errors stay independent.
        observed = self.now()
        if type(observed) is not datetime or observed.tzinfo is None or observed.utcoffset() is None:
            return unknown_observations()
        observed = observed.astimezone(timezone.utc)
        try:
            rows = await self.executor.run(_query_units)
        except (OSError, subprocess.SubprocessError, UnicodeError, ValueError):
            rows = {}
        result = []
        for spec in SERVICES:
            row = rows.get(spec.unit, {})
            known = row.get('LoadState') == 'loaded'
            active, sub = row.get('ActiveState'), row.get('SubState')
            state = ('실패' if active == 'failed' else '실행 중' if active == 'active' and sub == 'running'
                     else '실행 중 아님' if active in ('inactive', 'activating', 'deactivating', 'active')
                     else '미확인') if known else '미확인'
            health, version, provenance, job, next_run = '미확인', None, UNKNOWN_VERSION, NO_JOB, None
            sampled = known
            if spec.key in self.endpoints:
                try:
                    status, value = await _health(*self.endpoints[spec.key])
                    sampled = True
                    expected = 'discord-bot'
                    release = value.get('release')
                    valid = (type(status) is int and status in (200, 503)
                             and type(value.get('ready')) is bool and type(value.get('service')) is str
                             and value['service'] == expected and valid_release(spec.key, release))
                    if valid:
                        version, provenance = release, '실행 health 응답'
                        health = '통과' if status == 200 and value['ready'] else '미통과'
                    elif type(status) is int and status == 503:
                        health = '미통과'
                except (OSError, ValueError, aiohttp.ClientError):
                    pass
            enabled = last_trigger = timer_active = overdue_since = None
            if spec.key in TIMERS:
                timer = rows.get(TIMERS[spec.key], {})
                sampled = sampled or timer.get('LoadState') == 'loaded'
                timer_loaded = timer.get('LoadState') == 'loaded'
                armed = timer_loaded and timer.get('ActiveState') == 'active'
                if timer_loaded:
                    timer_state = timer.get('ActiveState')
                    if timer_state in ('active', 'inactive', 'failed'):
                        timer_active = armed
                    if timer_state == 'failed' or active == 'failed':
                        state = '실패'
                    elif armed:
                        state = '실행 중' if active == 'active' else '예약 대기'
                    elif timer_state == 'inactive':
                        state = '실행 중 아님'
                    unit_file = timer.get('UnitFileState')
                    enabled = True if unit_file == 'enabled' else False if unit_file == 'disabled' else None
                    last_trigger = _systemd_time(timer.get('LastTriggerUSec'))
                    if last_trigger is not None and last_trigger > observed:
                        last_trigger = None
                else:
                    state = '미확인'
                stamp = _systemd_time(row.get('ExecMainExitTimestamp'))
                if known and stamp is not None and stamp <= observed:
                    if row.get('Result') == 'success' and row.get('ExecMainStatus') == '0':
                        job = '최근 작업 정상 종료 · ' + stamp.isoformat(timespec='seconds')
                    elif row.get('Result') in ('exit-code', 'timeout', 'signal', 'core-dump', 'oom-kill'):
                        job = '최근 작업 실패 종료 · ' + stamp.isoformat(timespec='seconds')
                if spec.key == 'manual' and known and row.get('Result') == 'exec-condition':
                    job = CONDITION_SKIPPED
                if armed:
                    if timer.get('next_epoch_us', '').isdigit():
                        next_run = datetime.fromtimestamp(int(timer['next_epoch_us']) / 1_000_000, timezone.utc)
                    else:
                        next_run = _systemd_time(timer.get('NextElapseUSecRealtime'))
                if next_run is not None and next_run < observed:
                    if spec.key == 'backup':
                        overdue_since = next_run
                    next_run = None
                provenance = '예약 작업 · 별도 실행 버전 없음'
            point = None
            if spec.key == 'backup' and sampled and 'verified_point' in row:
                point = datetime.fromisoformat(row['verified_point'])
                if point > observed:
                    point = None
            result.append(ServiceObservation(spec.key, spec.label, state, health, spec.health_scope,
                                             observed if sampled else None, version, provenance, job,
                                             next_run, enabled, last_trigger, timer_active, overdue_since, point, point,
                                             row.get('backup_verdict_code') if spec.key == 'backup' and sampled else None))
        return tuple(result)
