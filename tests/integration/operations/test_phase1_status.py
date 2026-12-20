from dataclasses import replace
from datetime import timedelta
from unittest.mock import AsyncMock

import pytest

from discordbot.operations.adapters import service_status as module
from .test_service_status import NOW, RELEASE, provider
from .test_unified_panel import unified

WATCH = 'watch-' + 'a' * 64


@pytest.mark.asyncio
@pytest.mark.parametrize('code,service,ready,version,expected', [
    (200, 'watch-web', True, WATCH, '미확인'),
    (503, 'watch-web', False, WATCH, '미통과'),
    (200, 'watch-web', True, RELEASE, '미확인'),
    (302, 'watch-web', True, RELEASE, '미확인'),
    (200, 'discord-bot', True, WATCH, '미확인'),
    (200, 'watch-web', 1, WATCH, '미확인'),
    (200, 'watch-web', True, WATCH.upper(), '미확인'),
    (200, 'watch-web', True, WATCH[:-1], '미확인'),
])
async def test_watch_response_cannot_identify_bot(provider, monkeypatch, code, service, ready, version, expected):
    status, _ = provider
    monkeypatch.setattr(module, '_health', AsyncMock(return_value=(
        code, dict(service=service, ready=ready, release=version))))
    rows = module.validate_observations(await status.snapshot())
    assert rows[0].health == expected
    module._health.assert_awaited_once_with(9010, '/health/ready')
    assert rows[0].version is None
    with pytest.raises(ValueError):
        module.validate_observations((replace(rows[0], version=WATCH,
            version_provenance='실행 health 응답'), *rows[1:]))


@pytest.mark.asyncio
async def test_backup_independent_evidence(provider):
    status, _ = provider
    row = (await status.snapshot())[1]
    row = replace(row, last_trigger=NOW-timedelta(hours=7), next_run=NOW+timedelta(hours=5))
    assert module.backup_status(row, NOW) == ('다음 예약 전', '미확인', '미확인')


@pytest.mark.asyncio
@pytest.mark.parametrize('seconds,recovery,deploy', [
    (21599, '목표 이내', '시간 조건 충족'),
    (21600, '목표 이내', '시간 조건 미충족'),
    (21601, '목표 초과', '시간 조건 미충족'),
])
async def test_copy_age_thresholds_do_not_classify_scheduled_job(provider, seconds, recovery, deploy):
    status, _ = provider
    rows = await status.snapshot()
    stamp = NOW - timedelta(seconds=seconds)
    row = replace(rows[1], recoverable_copy=stamp, deployment_copy=stamp)
    module.validate_observations((*rows[:1], row, *rows[2:]))
    assert module.backup_status(row, NOW) == ('다음 예약 전', f'{seconds}초 경과 · {recovery}', deploy)
    for when in (NOW - timedelta(seconds=1), NOW + timedelta(seconds=61), None):
        assert module.backup_status(row, when) == ('미확인',) * 3
    with pytest.raises(ValueError):
        module.validate_observations((*rows[:1], replace(row, deployment_copy=NOW+timedelta(seconds=1)), *rows[2:]))


@pytest.mark.asyncio
async def test_overdue_job_and_failed_job_are_independent(provider):
    status, units = provider
    timer = units['discordbot-backup.timer']
    timer['NextElapseUSecRealtime'] = 'Sat 2026-10-31 11:14:59 UTC'
    row = module.validate_observations(await status.snapshot())[1]
    assert '정상 종료' in row.recent_job and row.timer_active
    assert module.backup_status(row, NOW) == ('예약 시각 경과 · 실행 미확인', '미확인', '미확인')
    units['discordbot-backup.service'].update(ActiveState='failed', Result='exit-code', ExecMainStatus='1')
    timer['NextElapseUSecRealtime'] = ''
    row = (await status.snapshot())[1]
    assert '실패 종료' in row.recent_job and row.timer_active
    assert module.backup_status(row, NOW) == ('미확인',) * 3


@pytest.mark.asyncio
@pytest.mark.parametrize('state,expected', [(None, '요청 기록 없음'), ('pending', '접수 기록'),
                                            ('failed', '실패'), ('PRIVATE', '미확인')])
async def test_inbox_conditions_and_enabled_are_separate(unified, state, expected):
    h = unified
    h.panel.selected_service = 'manual'
    rows = h.services.snapshot.return_value
    row = replace(rows[-1], recent_job=module.CONDITION_SKIPPED, timer_active=True, enabled=False)
    h.services.snapshot.return_value = (*rows[:-1], row)
    h.inbox.snapshot = AsyncMock(return_value={'operation': 'update' if state else None, 'result': state})
    snapshot = await h.panel._snapshot()
    fields = {f.name:f.value for f in h.panel._service_embed(snapshot).fields}
    assert expected in fields['수동 요청함']
    assert fields['타이머 현재 상태'] == '활성' and fields['부팅 시 자동 시작'] == '비활성'
    assert '미확인' in fields['보호 조건 차단 여부']
    assert fields['최근 작업 기록'] == module.CONDITION_SKIPPED
    assert 'PRIVATE' not in repr(fields)
    h.inbox.accept_current.assert_not_called()
    h.status.snapshot.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize('age', [-1, 0, 60, 61])
async def test_watch_display_and_observation_age(unified, age):
    h = unified
    rows = h.services.snapshot.return_value
    bot = replace(rows[0], version=RELEASE, observed_at=h.clock.now()-timedelta(seconds=age))
    h.services.snapshot.return_value = (bot, *rows[1:])
    h.panel.selected_service = 'watch'
    embed = h.panel._service_embed(await h.panel._snapshot())
    assert h.panel.selected_service == 'bot'
    assert 'watch-' not in str(embed.to_dict())
    assert ('현재 미확인' in embed.description) == (age < 0 or age > 60)
