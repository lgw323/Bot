import json
import logging
from unittest.mock import Mock

import pytest

from discordbot.engagement.adapters.discord_runtime import VoiceGateway
from discordbot.operations.adapters import gateway_sdk_diagnostics as sdk


def record(name, message, args=()):
    return logging.LogRecord(name, logging.WARNING, __file__, 1, message, args, None)


def test_diagnostics_preserve_sdk_logger_configuration_and_expire(monkeypatch, caplog):
    gateway = logging.getLogger('discord.gateway')
    initial = gateway.level, gateway.propagate, gateway.handlers[:], gateway.filters[:]
    observer = sdk.GatewaySDKDiagnostics()
    now = 100
    monkeypatch.setattr(sdk, 'monotonic', lambda: now)
    caplog.set_level(logging.INFO, logger=sdk.__name__)
    try:
        observer.install()
        observer.install()
        assert gateway.filters.count(observer) == 1
        message = ('Shard ID %s heartbeat blocked for more than %s seconds.'
                   '\nLoop thread traceback (most recent call last):\nprivate-stack')
        assert observer.filter(record('discord.gateway', message, (None, 10)))
        assert caplog.records[-1].fields == {'sdk_signal': 'heartbeat_blocked'}
        assert observer.take_failure() == 'heartbeat_blocked'
        assert observer.take_failure() is None
        assert observer.filter(record('discord.client', 'Attempting a reconnect in %.2fs', (2.0,)))
        now += 31
        assert observer.take_failure() is None
    finally:
        observer.remove()
        observer.remove()
    assert (gateway.level, gateway.propagate, gateway.handlers, gateway.filters) == initial


@pytest.mark.parametrize('code,marked', [(1000, False), (4009, True), ('private', False), (True, False)])
def test_only_numeric_close_evidence_is_exported(code, marked, caplog):
    caplog.set_level(logging.INFO, logger=sdk.__name__)
    observer = sdk.GatewaySDKDiagnostics()
    observer.filter(record('discord.gateway', 'Websocket closed with %s, attempting a reconnect.', (code,)))
    if type(code) is int:
        assert caplog.records[-1].fields == {'sdk_signal': 'gateway_close', 'sdk_close_code': code}
    else:
        assert not caplog.records
    assert observer.take_failure() == ('gateway_close' if marked else None)


@pytest.mark.asyncio
async def test_gateway_control_is_redacted_and_dispatch_does_not_enter_voice_logic(caplog):
    caplog.set_level(logging.INFO, logger='discordbot.engagement.adapters.discord_runtime')
    observer = sdk.GatewaySDKDiagnostics()
    gateway = VoiceGateway(Mock(), Mock())
    observer.install()
    try:
        for op, data in [(7, None), (9, False), (9, True), (9, 'private')]:
            before = len(caplog.records)
            await gateway.receive(json.dumps({'op': op, 'd': data, 'private': 'private-payload'}))
            if data == 'private':
                assert len(caplog.records) == before
            else:
                assert caplog.records[-1].fields == (
                    {'gateway_opcode': 7} if op == 7 else {'gateway_opcode': 9, 'resume_permitted': data})
            assert observer.take_failure() == ('invalid_session' if op == 9 and type(data) is bool else None)
        assert not gateway.service.mock_calls
    finally:
        observer.remove()


def test_sdk_diagnostics_do_not_format_untrusted_records_or_interrupt_recovery(monkeypatch):
    observer = sdk.GatewaySDKDiagnostics()
    sink = Mock(side_effect=RuntimeError('unavailable'))
    monkeypatch.setattr(sdk.logger, 'info', sink)
    observer.filter(record('discord.gateway', 'For Shard ID %s: WebSocket Event: %s', (0, 'private')))
    assert not sink.called
    assert observer.filter(record('discord.gateway', 'Shard ID %s has stopped responding to the gateway. Closing and restarting.', (0,)))
    assert observer.take_failure() == 'gateway_unresponsive'
    assert observer.write_failures == 1
