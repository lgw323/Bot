"""Check pinned operator tools and optionally stage a fresh, offline review tree."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile


TOOLS = Path(__file__).resolve().parent
ROOT = TOOLS.parents[1]
BACKUP = TOOLS / 'backup_rotation'
PINS = json.loads((TOOLS / 'operator-pins.json').read_bytes())
LIFECYCLE = ('manage.py', 'prepare_approved_fix.py', 'promote_approved_fix.py',
             'release_archive.py', 'restore_previous.py')
PC = 'promote_approved_from_pc.py'
UNIT = '99-rotation-v1.conf'


def checked(path: Path, expected: str, *, python_source: bool = False) -> bytes:
    if not path.is_file() or path.is_symlink():
        raise ValueError(f'Expected a regular operator input: {path.name}')
    payload = path.read_bytes()
    if python_source:
        payload = payload.replace(b'\r\n', b'\n')
    if hashlib.sha256(payload).hexdigest() != expected:
        raise ValueError(f'Unexpected bytes: {path.name}')
    return payload


def build_adapters(work: Path) -> None:
    """Reproduce the dedicated runtime delta, never patch the live app checkout."""
    delta = checked(BACKUP / 'preserve.patch', PINS['backup']['preserve.patch'])
    work.mkdir()
    for name, expected in PINS['base'].items():
        if (not name.startswith('src/discordbot/operations/') and
                name not in {'src/discordbot/storage/adapters/execution.py',
                             'src/discordbot/storage/adapters/recovery.py',
                             'src/discordbot/storage/adapters/v2_order.py',
                             'src/discordbot/storage/adapters/worker_state.py'}) or '..' in name or '\\' in name:
            raise ValueError('Invalid adapter path')
        source = ROOT / name
        if not source.exists() and name.endswith('/retention_policy.py'):
            continue
        target = work / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(checked(source, expected, python_source=True))
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('GIT_')}
    env.update(GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=os.devnull,
               GIT_CEILING_DIRECTORIES=str(work.parent.resolve()))
    subprocess.run(['git', '-c', 'core.autocrlf=false', 'apply', '--no-index', '--unidiff-zero',
                    '--whitespace=error', '-'], input=delta, cwd=work, env=env, check=True, timeout=30)
    files = {f.relative_to(work).as_posix() for f in work.rglob('*') if f.is_file()}
    if files != PINS['adapters'].keys() or files != PINS['base'].keys():
        raise ValueError('Runtime overlay inventory changed')
    for name in files:
        checked(work / name, PINS['adapters'][name])


def artifacts(*, with_watch: bool = False, with_worker: bool = False) -> dict[str, bytes]:
    pins = PINS['lifecycle']
    if set(LIFECYCLE) != pins.keys():
        raise ValueError('Lifecycle inventory changed')
    checked(TOOLS / PC, PINS['pc'])
    code = {n: checked(TOOLS / n, pins[n]) for n in LIFECYCLE}
    if pins['prepare_approved_fix.py'].encode() not in code['promote_approved_fix.py']:
        raise ValueError('Worker pin changed')
    if pins['release_archive.py'].encode() not in code['restore_previous.py']:
        raise ValueError('Archive pin changed')
    code['code.json'] = (json.dumps(pins, sort_keys=True) + '\n').encode()
    items = {'discordbot-watch/' + name: payload for name, payload in code.items()}
    for name in ('backup.py', 'rotation.py', UNIT):
        dest = 'discordbot-backup.service.d/' if name == UNIT else 'rotation-v1/'
        items[dest + name] = checked(BACKUP / name, PINS['backup'][name])
    for name in ('retry.py', 'discordbot-backup-retry.timer', 'discordbot-backup-retry.service'):
        dest = 'rotation-v1/' if name.endswith('.py') else 'systemd/'
        items[dest + name] = checked(BACKUP / name, PINS['backup'][name])
    guard = checked(TOOLS / '99-watch-admission.conf', PINS['watch_admission'], python_source=True)
    if with_watch:
        for source, dest in (("tools/watch_slot.py", "watch-relay/watch_slot.py"),
                             ("tools/watch-transition.service", "systemd/watch-transition.service"),
                             ("systemd/99-watch-relay.conf", "watch-web.service.d/99-watch-relay.conf")):
            items[dest] = checked(ROOT / "deploy" / source, PINS["watch"][source], python_source=True)
        for service in ('discordbot-update', 'discordbot-manual'):
            items[service + '.service.d/99-watch-admission.conf'] = guard
    if with_worker:
        if not with_watch:
            raise ValueError('Worker requires independent Watch assets')
        for name, dest in (('worker_release.py', 'discordbot-watch/'), ('99-worker.conf', 'discord-bot.service.d/')):
            items[dest + name] = checked(ROOT / 'bot' / name, PINS['worker'][name], python_source=True)
            if name.endswith('.py') and PINS['worker'][name].encode() not in code['prepare_approved_fix.py']:
                raise ValueError('Worker launcher pin changed')
        items['discordbot-watch/project_status.py'] = checked(
            ROOT / 'bot/project_status.py', PINS['worker']['project_status.py'], python_source=True)
        for name in ('discordbot-backup-state.socket', 'discordbot-backup-state@.service',
                     'discordbot-panel-status.timer', 'discordbot-panel-status.service'):
            items['systemd/' + name] = checked(BACKUP / name, PINS['worker'][name], python_source=True)
        if PINS['watch']['tools/watch_slot.py'].encode() not in code['prepare_approved_fix.py']:
            raise ValueError('Slot verifier pin changed')
    return items


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, help='new empty review location, never a service path')
    parser.add_argument('--runtime', type=Path, help='optional existing ARM64 runtime archive for SHA-256 check')
    parser.add_argument('--with-watch', action='store_true', help='include Watch launcher, transition service and three drop-ins')
    parser.add_argument('--with-worker', action='store_true', help='include the reviewed Worker launcher and service override')
    opts = parser.parse_args()
    if opts.runtime:
        checked(opts.runtime, PINS['runtime'])
    items = artifacts(with_watch=opts.with_watch, with_worker=opts.with_worker)
    with tempfile.TemporaryDirectory() as folder:
        build_adapters(Path(folder) / 'overlay')
    if opts.output:
        opts.output.mkdir()
        for name, payload in items.items():
            target = opts.output / name
            target.parent.mkdir(exist_ok=True)
            with target.open('xb') as stream:
                stream.write(payload)
    print(json.dumps(dict(assets=len(items), runtime_checked=bool(opts.runtime),
                          output_written=bool(opts.output), verified=True)))


if __name__ == '__main__':
    main()
