"""Observe pinned SDK signals without enabling or formatting its raw logs."""
from __future__ import annotations

import logging
from threading import Lock
from time import monotonic


logger = logging.getLogger(__name__)
_CONTROL_LOGGER = 'discordbot.engagement.adapters.discord_runtime'
_SOURCES = ('discord.gateway', 'discord.client', _CONTROL_LOGGER)
_BLOCKED = 'Shard ID %s heartbeat blocked for more than %s seconds.'
_GATEWAY_SIGNALS = {
    'Shard ID %s has stopped responding to the gateway. Closing and restarting.': 'gateway_unresponsive',
    "Can't keep up, shard ID %s websocket is %.1fs behind.": 'heartbeat_ack_delayed',
    _BLOCKED: 'heartbeat_blocked',
    'Timed out receiving packet. Attempting a reconnect.': 'gateway_receive_timeout',
}


class GatewaySDKDiagnostics(logging.Filter):
    """Keep one recent adverse signal; timestamp correlation alone cannot prove causation."""

    def __init__(self) -> None:
        super().__init__()
        self._lock = Lock()
        self._pending: tuple[float, str] | None = None
        self.write_failures = 0

    def install(self) -> None:
        for name in _SOURCES:
            logging.getLogger(name).addFilter(self)

    def remove(self) -> None:
        for name in _SOURCES:
            logging.getLogger(name).removeFilter(self)
        with self._lock:
            self._pending = None

    def take_failure(self) -> str | None:
        with self._lock:
            pending, self._pending = self._pending, None
        if pending is not None and 0 <= monotonic() - pending[0] <= 30:
            return pending[1]
        return None

    def filter(self, record: logging.LogRecord) -> bool:
        message = record.msg
        if type(message) is not str:
            return True
        fields: dict[str, object] = {}
        signal = None
        if record.name == _CONTROL_LOGGER and message == 'discord.gateway_control_observed':
            control = getattr(record, 'fields', None)
            if type(control) is dict and control.get('gateway_opcode') == 9:
                signal = 'invalid_session'
        elif record.name == 'discord.client' and message == 'Attempting a reconnect in %.2fs':
            signal = 'reconnect_backoff'
        elif record.name == 'discord.gateway':
            # discord.py may append the loop thread's stack here. Never retain it.
            if message.startswith(_BLOCKED + '\nLoop thread traceback (most recent call last):\n'):
                message = _BLOCKED
            signal = _GATEWAY_SIGNALS.get(message)
            if message in ('Websocket closed with %s, attempting a reconnect.',
                           'Websocket closed with %s, cannot reconnect.'):
                args = record.args
                if type(args) is tuple and len(args) == 1 and type(args[0]) is int and 1000 <= args[0] <= 4999:
                    fields['sdk_close_code'] = args[0]
                    signal = 'gateway_close'
        if signal is None:
            return True
        if fields.get('sdk_close_code') not in (1000, 1001):
            with self._lock:
                self._pending = (monotonic(), signal)
        if record.name != _CONTROL_LOGGER:
            fields['sdk_signal'] = signal
            try:
                logger.info('discord.gateway_sdk_signal', extra={'fields': fields})
            except Exception:
                # An optional sink must not change the SDK's reconnect control flow.
                with self._lock:
                    self.write_failures += 1
        return True
