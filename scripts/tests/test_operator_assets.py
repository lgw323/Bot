"""Prove tool pins and exercise scheduled backup with a private import graph."""
import json
import os
from pathlib import Path
import subprocess
import sys

import pytest


ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / 'deploy' / 'tools'


def test_operator_assets(tmp_path, monkeypatch):
    from deploy.tools import build_operator_assets as assets
    from deploy.tools.build_approved_bundle import included
    import ast
    import hashlib
    module = ast.parse((TOOLS / 'promote_approved_fix.py').read_text(encoding='utf8'))
    cli = next(ast.literal_eval(node.value) for node in module.body if isinstance(node, ast.Assign)
               and isinstance(node.targets[0], ast.Name) and node.targets[0].id == 'BOT_CLI')
    for name, expected in cli.items():
        data = (ROOT / 'src/discordbot/operations/adapters' / name).read_bytes()
        assert hashlib.sha256(data.replace(b'\r\n', b'\n')).hexdigest() == expected

    payload = assets.artifacts()
    assert len(payload) == 12
    split = assets.artifacts(with_watch=True)
    assert len(split) == 17
    with pytest.raises(ValueError, match='independent Watch'):
        assets.artifacts(with_worker=True)
    candidate = assets.artifacts(with_watch=True, with_worker=True)
    assert len(candidate) == 24
    sock = candidate['systemd/discordbot-backup-state.socket']
    assert b'SocketUser=discordbot-deploy' in sock and b'SocketMode=0600' in sock
    reader = candidate['systemd/discordbot-backup-state@.service']
    assert b'User=discordbot' in reader and b'LoadCredential' not in reader and b'PrivateNetwork=yes' in reader
    assert b'worker_release.py' in candidate['discord-bot.service.d/99-worker.conf']
    assert b'independent(slots)' in candidate['discordbot-watch/worker_release.py']
    assert b"ExecStopPost=" in split["systemd/watch-transition.service"]
    assert b"watch_slot.py launch" in split["watch-web.service.d/99-watch-relay.conf"]
    assert b"def fence_legacy" in split["watch-relay/watch_slot.py"]
    for name in ('discordbot-update', 'discordbot-manual'):
        assert b'promote_approved_fix.py timer-ready' in split[name + '.service.d/99-watch-admission.conf']
    assert json.loads(payload['discordbot-watch/code.json']) == assets.PINS['lifecycle']
    assert all(not included('deploy/tools/' + name) for name in assets.LIFECYCLE)
    unit = payload['discordbot-backup.service.d/99-rotation-v1.conf'].decode()
    runtime = 'v1-' + assets.PINS['runtime'][:16]
    assert unit == ('[Service]\nExecStart=\nExecStart=/opt/discordbot-backup/releases/' + runtime +
                    '/runtime/bin/python3.12 -IB /opt/discordbot-backup/rotation-v1/backup.py\n')
    assert runtime.encode() in payload['rotation-v1/backup.py']
    monkeypatch.setitem(assets.PINS['lifecycle'], 'manage.py', '0' * 64)
    with pytest.raises(ValueError, match='Unexpected bytes'):
        assets.artifacts()


def test_backup_runtime_in_isolation(tmp_path):
    from deploy.tools import build_operator_assets as assets

    assets.artifacts()
    assets.build_adapters(tmp_path / 'overlay')
    env = dict(os.environ, PYTEST_DISABLE_PLUGIN_AUTOLOAD='1', PYTEST_ADDOPTS='',
               GIT_ALLOW_PROTOCOL='file', GIT_TERMINAL_PROMPT='0')
    subprocess.run([sys.executable, '-IB', str(Path(__file__).resolve())],
                   cwd=tmp_path, env=env, check=True, timeout=240)


if __name__ == '__main__':
    # Keep the independent runtime adapters out of the main pytest process.
    sys.path[:0] = [str(ROOT / 'src'), str(ROOT / 'tests/integration/operations'),
                    str(TOOLS / 'backup_rotation')]
    from discordbot.operations import adapters, application

    for pkg in (adapters, application):
        overlay = Path.cwd() / 'overlay/src/discordbot/operations' / pkg.__name__.split('.')[-1]
        if not overlay.is_dir():
            raise SystemExit('Run this test through pytest')
        pkg.__path__.insert(0, str(overlay))
    from discordbot.storage import adapters as storage
    storage.__path__.insert(0, str(Path.cwd() / 'overlay/src/discordbot/storage/adapters'))
    from discordbot.storage.adapters import execution, recovery, v2_order, worker_state
    for module in (execution, recovery, v2_order, worker_state):
        assert Path(module.__file__).is_relative_to(Path.cwd() / 'overlay')
    import rotation
    from discordbot.operations.adapters import git_backup

    assert Path(git_backup.__file__).is_relative_to(Path.cwd() / 'overlay')
    assert rotation.POLICY == (24, 90, 30)
    # Import the real entry point without invoking main or resolving settings.
    from unittest.mock import patch
    synthetic = {'guilds.json': b'{"Version":1,"Servers":[]}'}
    with patch('socket.AF_UNIX', 1, create=True), patch('socket.socket') as sock:
        stream = sock.return_value.__enter__.return_value.makefile.return_value.__enter__.return_value
        stream.read.return_value = worker_state.include(worker_state.PREFIX, synthetic)
        assert worker_state.read_private_state() == synthetic
        stream.read.return_value = b''
        with pytest.raises(ValueError):
            worker_state.read_private_state()
    with patch.object(sys, 'path', sys.path.copy()):
        import backup
    assert backup.AUTHORIZED_POLICY == rotation.CALENDAR
    raise SystemExit(pytest.main(['-p', 'pytest_asyncio.plugin', '-p', 'no:cacheprovider',
                                 '--noconftest', '--tb=short', '-q', '--basetemp=cases',
                                 str(Path(__file__).with_name('rotation_cases.py'))]))


def test_worker_contract_requires_explicit_source_and_only_reviewed_inputs():
    from deploy.tools.prepare_approved_fix import validate_review

    source, old, commit = 'a' * 40, 'b' * 40, 'c' * 40
    key = 'src/discordbot/storage/adapters/worker_state.py'
    row = dict(previous=old, approved=commit, source=source, payload='d' * 64,
               watch='watch-' + 'e' * 64, fallback='watch-' + 'f' * 64, files={key: '1' * 64})
    validate_review(row, old, commit, 'Approved source ' + source, {key})
    for candidate in (row | {'source': old}, row | {'previous': commit}, row | {'approved': old},
                      row | {'payload': ''}, row | {'files': {}}):
        with pytest.raises(RuntimeError):
            validate_review(candidate, old, commit, 'Approved source ' + source, {key})
    with pytest.raises(RuntimeError):
        validate_review(row | {'files': {'deploy/launch.py': '0' * 64}}, old, commit,
                        'Approved source ' + source, {'deploy/launch.py'})
