"""Unprivileged workers for one reviewed release. Never run these modes as root."""
from __future__ import annotations

import argparse
import ast
import asyncio
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sqlite3
import time
from contextlib import closing
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import xml.etree.ElementTree as ET


LOCK = '87117c98238f8c1fb47144c40b83bdc0436bc703c17e934e1553bc4c2f03b4dd'
ROOT = Path('/opt/discordbot')
WHEELS = Path('/var/lib/discordbot/wheels')
REF = 'refs/heads/approved'
TEST_NODE = r'tests/integration/(?:music|operations)/test_[a-zA-Z0-9_]{1,96}\.py(?:::[a-zA-Z][a-zA-Z0-9_]{0,95}){0,2}'
MODULE = r'[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*'
ERROR_TYPES = {'AssertionError', 'ImportError', 'ModuleNotFoundError', 'PermissionError', 'FileNotFoundError',
    'OSError', 'RuntimeError', 'TypeError', 'ValueError', 'AttributeError', 'KeyError', 'TimeoutError',
    'ConnectionError', 'CalledProcessError', 'UnicodeDecodeError', 'UnicodeEncodeError', 'OperationalError',
    'DataIntegrityError', 'ExternalTemporaryError', 'Failed'}


def known_imports(app: Path) -> set[str]:
    """Only report a missing name already present in the reviewed code or its pins."""
    found = {'tests', 'compatibility', 'scripts', 'deploy', 'discordbot'}
    for source in (app / 'src', app / 'tests', app / 'deploy'):
        for path in source.rglob('*.py'):
            try:
                tree = ast.parse(path.read_bytes())
            except (SyntaxError, ValueError):
                continue
            for node in ast.walk(tree):
                if isinstance(node, ast.Import):
                    found.update(alias.name for alias in node.names)
                elif isinstance(node, ast.ImportFrom) and not node.level and node.module:
                    found.add(node.module)
                    found.update(f'{node.module}.{alias.name}' for alias in node.names if alias.name != '*')
    for row in (app / 'deploy/dependencies.pins').read_text().splitlines():
        if '==' in row and not row.lstrip().startswith('#'):
            found.add(row.partition('==')[0].strip().replace('-', '_'))
    return {prefix for name in found for prefix in ('.'.join(name.split('.')[:i]) for i in range(1, len(name.split('.')) + 1))}


def pytest_report(output: bytes, junit: Path, admitted_modules: set[str]) -> dict:
    text = output[-1024 * 1024:].decode('utf8', errors='replace')
    nodes = []
    for match in re.finditer(r'^(?:FAILED|ERROR) (' + TEST_NODE + r')(?=\[|\s|$)', text, re.M):
        if match[1] not in nodes and len(nodes) < 16:
            nodes.append(match[1])
    errors = set()
    missing = set()

    def classify(details: str) -> None:
        for name in re.findall(r'\b([A-Za-z]+(?:Error|Failed)|Failed)(?=[:\s]|$)', details):
            if name in ERROR_TYPES:
                errors.add(name)
        for name in re.findall(r"No module named ['\"](" + MODULE + r")[\"']", details):
            if len(name) <= 96 and name in admitted_modules:
                missing.add(name)

    classify(text)
    try:
        if junit.stat().st_size <= 16 * 1024**2:
            for case in ET.parse(junit).iter('testcase'):
                issues = list(case.findall('failure')) + list(case.findall('error'))
                if not issues:
                    continue
                for issue in issues:
                    classify((issue.get('message', '') + '\n' + (issue.text or ''))[:65536])
                path = case.get('file', '')
                if not re.fullmatch(TEST_NODE, path):
                    path = case.get('name', '').replace('.', '/') + '.py'
                if re.fullmatch(TEST_NODE, path) and len(nodes) < 16 and all(n.split('::')[0] != path for n in nodes):
                    nodes.append(path)
    except (OSError, ET.ParseError):
        pass
    counts = {}
    for line in reversed(text.splitlines()):
        if re.search(r'\bin [0-9]+(?:\.[0-9]+)?s\b', line):
            for count, category in re.findall(r'\b([0-9]{1,5}) (passed|failed|errors?|skipped|xfailed|xpassed|deselected|warnings?)\b', line):
                if int(count) <= 10000:
                    counts[{'error': 'errors', 'warning': 'warnings'}.get(category, category)] = int(count)
            if counts:
                break
    return {'failed_tests': nodes, 'error_types': sorted(errors)[:8], 'missing_modules': sorted(missing)[:8],
            'pytest_counts': counts}


def need(ok: bool, reason: str) -> None:
    if not ok:
        raise RuntimeError(reason)


def identity(commit: str) -> str:
    return 'r-' + commit[:16] + '-' + LOCK[:16]


def run_git(repo: Path, *args: str) -> str:
    env = dict(PATH='/usr/bin:/bin', HOME='/nonexistent', GIT_CONFIG_NOSYSTEM='1',
               GIT_CONFIG_GLOBAL='/dev/null', GIT_ALLOW_PROTOCOL='file', GIT_TERMINAL_PROMPT='0')
    command = ['/usr/bin/git', '-c', 'core.hooksPath=/dev/null', *args]
    return subprocess.run(command, cwd=repo, env=env, check=True, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, text=True, timeout=120).stdout.rstrip('\n')


WORKER_HOME = Path('/opt/pi-rollback/discordbot-watch')
WATCH_HOME = Path('/opt/watch-relay')
WORKER_REVIEW = Path('/opt/discordbot-approved-promotions/worker')
WORKER_INPUTS = {
    'src/discordbot/storage/adapters/recovery.py',
    'src/discordbot/storage/adapters/v2_order.py',
    'src/discordbot/storage/adapters/worker_state.py',
    'deploy/systemd/discordbot-backup.timer',
    'deploy/systemd/discordbot-backup-daily.service',
}


def reviewed_file(path: Path, limit: int) -> bytes:
    meta = path.lstat()
    need(path.is_absolute() and path.resolve(strict=True) == path and stat.S_ISREG(meta.st_mode)
         and meta.st_nlink == 1 and 0 < meta.st_size <= limit, 'invalid_worker_input')
    for item in (path, *path.parents):
        info = item.lstat()
        need(info.st_uid == 0 and not info.st_mode & 0o022, 'untrusted_worker_input')
    return path.read_bytes()


def validate_review(row: dict, previous: str, commit: str, subject: str, changed: set[str]) -> None:
    need(set(row) == {'source', 'previous', 'approved', 'payload', 'files', 'watch', 'fallback'}
         and row['previous'] == previous and row['approved'] == commit
         and re.fullmatch('[a-f0-9]{40}', row['source']) and subject == 'Approved source ' + row['source']
         and re.fullmatch('[a-f0-9]{64}', row['payload'])
         and isinstance(row['files'], dict) and set(row['files']) == changed <= WORKER_INPUTS,
         'invalid_worker_review')


def attach_reviewed(store, previous: str, commit: str, row: dict) -> None:
    import importlib.util

    def helper(path, pin):
        data = reviewed_file(path, 65536)
        need(hashlib.sha256(data).hexdigest() == pin, 'worker_helper_changed')
        spec = importlib.util.spec_from_file_location(path.stem, path)
        module = importlib.util.module_from_spec(spec)
        exec(compile(data, str(path), 'exec'), module.__dict__)
        return module

    relay = helper(WATCH_HOME / 'watch_slot.py', 'c442b52e7be2d979d18fb446ad7a13f517f2aedcf1ed5d5702c749d0452e51af')
    worker = helper(WORKER_HOME / 'worker_release.py', '6a007781784ebd695fd5a4ba58b6bda30b90f35ba252e2983caa27f69d294926')
    slots = relay.Slots(WATCH_HOME, None, identity(previous))
    state = worker.independent(slots)
    need(state['current'] == row['watch'] and state['previous']['release'] == row['fallback'],
         'watch_review_changed')
    for name, expected in row['files'].items():
        source = store.path(identity(commit)) / 'app' / name
        need(source.is_file() and not source.is_symlink()
             and hashlib.sha256(source.read_bytes()).hexdigest() == expected, 'contract_pin_changed')
    worker.attach(store, slots, commit, identity(commit), WORKER_REVIEW / commit / 'arm', row['payload'])


def build(commit: str, bundle: Path, previous: str, *, bot_only: bool = False) -> None:
    from discordbot.operations.adapters.build import CommandRunner
    from discordbot.operations.adapters.filesystem import ReleaseStore
    from discordbot.operations.adapters.source import SourceBuilder

    store = ReleaseStore(ROOT)
    target = store.path(identity(commit))
    need(not target.exists() and not target.is_symlink(), 'staged_candidate_exists')
    with tempfile.TemporaryDirectory() as directory:
        repo = Path(directory) / 'source'
        repo.mkdir()
        run_git(repo, 'init', '--bare', '--quiet', '--template=', '.')
        need(run_git(repo, 'bundle', 'list-heads', str(bundle)) == f'{commit} {REF}', 'bundle_ref')
        run_git(repo, 'bundle', 'verify', str(bundle))
        run_git(repo, '-c', 'fetch.fsckObjects=true', 'fetch', '--no-tags', str(bundle), f'{REF}:{REF}')
        need(run_git(repo, 'rev-parse', '--verify', REF + '^{commit}') == commit, 'bundle_commit')
        run_git(repo, 'merge-base', '--is-ancestor', previous, commit)
        immutable = ('deploy', 'requirements.txt', 'requirements-dev.txt', 'pyproject.toml',
                     'src/discordbot/storage', 'src/discordbot/operations/adapters/recovery.py',
                     'src/discordbot/operations/adapters/deployment.py')
        changes = set(filter(None, run_git(repo, 'diff', '--no-renames', '--name-only', '-z',
                                          previous, commit, '--', *immutable).split('\0')))
        review = WORKER_REVIEW / commit / 'approved.json'
        approval = None
        try:
            review.parent.lstat()
        except FileNotFoundError:
            need(not changes, 'deployment_contract_changed')
        else:
            need(bot_only, 'worker_requires_independent_watch')
            approval = json.loads(reviewed_file(review, 8192))
            validate_review(approval, previous, commit, run_git(repo, 'show', '-s', '--format=%s', commit), changes)
        policy = Path(directory) / 'policy.json'
        policy.write_text(json.dumps({'repository': str(repo), 'ref': REF}))
        builder = SourceBuilder(store, CommandRunner(), policy, WHEELS)
        builder.python = '/usr/bin/python3.12'
        need(builder.build(commit) == identity(commit), 'candidate_identity')
        expected = {}
        for row in run_git(repo, 'ls-tree', '-r', '-z', commit, '--', 'deploy', 'src', 'tests',
                           'pyproject.toml', 'requirements.txt', 'requirements-dev.txt').split('\0'):
            if row:
                header, path = row.split('\t', 1)
                mode, kind, oid = header.split()
                need(mode in ('100644', '100755') and kind == 'blob', 'unexpected_payload_member')
                expected[path] = oid
        app = target / 'app'
        checked = set()
        for member in app.rglob('*'):
            if member.is_file():
                name = member.relative_to(app).as_posix()
                data = member.read_bytes()
                git_id = hashlib.sha1(b'blob ' + str(len(data)).encode() + b'\0' + data).hexdigest()
                need(expected.get(name) == git_id, 'source_blob_mismatch')
                checked.add(name)
        need(checked == set(expected), 'source_inventory_mismatch')
        if approval is not None:
            attach_reviewed(store, previous, commit, approval)


def test(commit: str, bundle: Path) -> None:
    from discordbot.operations.adapters.admission import installed_operations_args
    target = ROOT / 'releases' / identity(commit)
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp) / 'comparison'
        fixture.mkdir()
        run_git(fixture, 'init', '--quiet', '--template=', '.')
        run_git(fixture, 'fetch', '--no-tags', str(bundle), REF)
        need(run_git(fixture, 'rev-parse', '--verify', 'FETCH_HEAD^{commit}') == commit, 'wrong_test_fixture')
        run_git(fixture, 'checkout', commit, '--', 'compatibility')
        app = target / 'app'
        env = dict(PATH='/usr/bin:/bin', HOME=tmp, PYTHONDONTWRITEBYTECODE='1',
                   PYTHON_DOTENV_DISABLED='1', PYTHONPATH=os.pathsep.join(map(str, (app / 'src', app / 'tests', fixture))))
        junit = Path(tmp) / 'native.xml'
        command = [str(target / '.venv/bin/python'), '-B', '-m', 'pytest', *installed_operations_args(),
                   'tests/integration/music', '-p', 'no:cacheprovider', '-q', '--tb=line', '--color=no',
                   '--show-capture=no', '-o', 'junit_family=xunit1', '--junitxml', str(junit),
                   '-W', 'error::RuntimeWarning', '-W', 'error::pytest.PytestUnraisableExceptionWarning']
        result = subprocess.run(command, cwd=app, env=env, capture_output=True, timeout=900)
        if result.returncode:
            report = pytest_report(result.stdout + b'\n' + result.stderr, junit, known_imports(app))
            print('native_tests ' + json.dumps(report, separators=(',', ':')), flush=True)
            raise RuntimeError('native_tests_failed')


def publish(commit: str) -> None:
    from discordbot.operations.adapters.build import Builder, CommandRunner
    from discordbot.operations.adapters.filesystem import ReleaseStore
    Builder(ReleaseStore(ROOT), CommandRunner(), Path('/nonexistent'), WHEELS).publish(identity(commit))
    verify(commit)


def verify(commit: str) -> None:
    from discordbot.operations.adapters.filesystem import ReleaseStore

    manifest = ReleaseStore(ROOT).validate(identity(commit))
    need(manifest['commit'] == commit and manifest['dependency_hash'] == LOCK
         and manifest['schema_min'] == manifest['schema_max'] == 5, 'manifest_mismatch')


def online_snapshot(database: Path, target: Path) -> None:
    """SQLite copies committed pages including the live Watch WAL. Never checkpoint the source."""
    need(not os.path.lexists(target) and database.is_file() and not database.is_symlink(), 'invalid_checkpoint_source')
    deadline = time.monotonic() + 90

    def progress(status: int, remaining: int, total: int) -> None:
        need(time.monotonic() < deadline, 'checkpoint_timeout')
        need(total * page_size <= 128 * 1024**2, 'invalid_checkpoint_source')

    with closing(sqlite3.connect(database.as_uri() + '?mode=ro', uri=True, timeout=2)) as source:
        page_size = source.execute("PRAGMA page_size").fetchone()[0]
        with closing(sqlite3.connect(target)) as snapshot:
            source.backup(snapshot, pages=256, sleep=.05, progress=progress)
            need(snapshot.execute('PRAGMA integrity_check').fetchall() == [('ok',)], 'checkpoint_unverified')


def worker_adapters(app: Path, overlay: Path) -> None:
    """Use only the reviewed V2 modules with the predecessor's operations runtime."""
    from discordbot.storage import adapters
    pins = {
        'recovery': '6fbc775136abd06d4d1dbf39162fbb0f789841ae2732cf35195ac544aed36444',
        'v2_order': 'a50ef6007f11d80dfd095d5eec86a53a43b926adc2bd3e6e8de5c5553f874041',
        'worker_state': '8a6679b9aa6cc86e19f2ec5c7c7c3f7a5821985c23be85561344161afa7e3935',
    }
    overlay.mkdir(mode=0o700)
    for name, pin in pins.items():
        source = app / 'src/discordbot/storage/adapters' / (name + '.py')
        need(source.resolve(strict=True) == source and stat.S_ISREG(source.lstat().st_mode)
             and source.stat().st_size < 131072 and f'{adapters.__name__}.{name}' not in sys.modules,
             'unexpected_checkpoint_adapter')
        data = source.read_bytes()
        need(hashlib.sha256(data).hexdigest() == pin, 'checkpoint_adapter_changed')
        with (overlay / source.name).open('xb') as target:
            target.write(data)
    adapters.__path__.insert(0, str(overlay))


def stopped_snapshot(database: Path, destination: Path) -> Path:
    """Take one committed Watch-aware copy between matching stopped Bot state inventories."""
    from discordbot.storage.adapters import worker_state
    root = database.parent.parent / 'state'
    files = worker_state.collect(root)
    target = destination / 'data' / database.name
    target.parent.mkdir(mode=0o700)
    online_snapshot(database, target)
    need(worker_state.collect(root) == files, 'stopped_state_changed')
    worker_state.restore_new(destination / 'state', files)
    (destination / 'state/csharp.lock').touch(mode=0o600, exist_ok=False)
    need(worker_state.capture(target) == files, 'stopped_state_missing')
    return target


async def checkpoint(destination: Path, *, bot_only: bool = False, paired_state: bool = False) -> None:
    from discordbot.operations.adapters.audit import Audit
    from discordbot.operations.adapters.deployment import backup_once

    cfg = json.loads(Path('/etc/discordbot/config.json').read_bytes())
    database = Path(cfg['paths']['database'])
    need(database == Path('/var/lib/discordbot/data/bot_database.db')
         and cfg['environment'] == 'production', 'unexpected_database')
    archive, audit = destination / 'archive', destination / 'audit'
    archive.mkdir(mode=0o700)
    audit.mkdir(mode=0o700)
    # Only the paired, fully stopped path may copy SQLite files directly.
    with tempfile.TemporaryDirectory(dir=destination) as tmp:
        copy = Path(tmp) / database.name
        if paired_state:
            need(bot_only, 'worker_requires_independent_watch')
            copy = stopped_snapshot(database, Path(tmp))
        elif bot_only:
            online_snapshot(database, copy)
        else:
            for suffix in ('', '-wal', '-journal'):
                source = Path(str(database) + suffix)
                try:
                    fd = os.open(source, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
                except FileNotFoundError:
                    if suffix:
                        continue
                    raise
                with os.fdopen(fd, 'rb') as handle:
                    before = os.fstat(handle.fileno())
                    need(stat.S_ISREG(before.st_mode) and before.st_size < 128 * 1024**2, 'invalid_checkpoint_source')
                    with Path(str(copy) + suffix).open('xb') as writer:
                        shutil.copyfileobj(handle, writer)
                    after = source.stat(follow_symlinks=False)
                    need((before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns) ==
                         (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns), 'checkpoint_source_changed')
        settings = SimpleNamespace(database=copy, backups=archive, audit=audit, key_id=cfg['key_id'],
            secrets=SimpleNamespace(db_key=(Path(os.environ['CREDENTIALS_DIRECTORY']) / 'db_key').read_bytes().strip()),
            backup_remote=None)
        current = (ROOT / 'current').resolve(strict=True).name
        result = await backup_once(settings, Audit(audit), current)
    latest = json.loads((archive / 'latest.json').read_bytes())
    need(latest.get('identity') == result and len(list(archive.glob('*.enc'))) == 1, 'checkpoint_unverified')


def main() -> int:
    import pwd
    args = argparse.ArgumentParser()
    args.add_argument('mode', choices=('build', 'test', 'publish', 'verify', 'switch', 'quiescent', 'checkpoint'))
    args.add_argument('commit')
    args.add_argument('argument', nargs='?')
    args.add_argument('--previous', required=True)
    args.add_argument('--bot-only', action='store_true')
    a = args.parse_args()
    user = 'discordbot' if a.mode == 'checkpoint' else 'discordbot-deploy'
    need(os.geteuid() == pwd.getpwnam(user).pw_uid != 0, 'wrong_worker_uid')
    need(all(bool(re.fullmatch('[0-9a-f]{40}', ref)) for ref in (a.commit, a.previous)), 'invalid_commit')
    base = Path('/run/discordbot-promotion-base') if a.mode in ('build', 'test', 'publish') else ROOT / 'releases' / identity(a.previous)
    sys.path.insert(0, str(base / 'app/src'))
    if a.mode == 'build':
        build(a.commit, Path(a.argument), a.previous, bot_only=a.bot_only)
    elif a.mode == 'test':
        test(a.commit, Path(a.argument))
    elif a.mode == 'publish':
        publish(a.commit)
    elif a.mode == 'verify':
        verify(a.commit)
    elif a.mode == 'switch':
        from discordbot.operations.adapters.filesystem import ReleaseStore
        store = ReleaseStore(ROOT)
        need(store.current() == identity(a.argument), 'active_release_changed')
        verify(a.commit)
        store.activate(identity(a.commit))
        need(store.current() == identity(a.commit), 'pointer_unconfirmed')
    elif a.mode == 'quiescent':
        from discordbot.operations.adapters.quiescence import CgroupQuiescence
        units = ('discord-bot.service',) if a.bot_only else ('discord-bot.service', 'watch-web.service')
        for unit in units:
            CgroupQuiescence().verify(unit)
    else:
        if a.bot_only:
            candidate = ROOT / 'releases' / identity(a.commit) / 'app'
            paired = os.path.lexists(candidate / 'worker')
            if paired:
                with tempfile.TemporaryDirectory(dir=a.argument) as tmp:
                    worker_adapters(candidate, Path(tmp) / 'adapters')
                    asyncio.run(checkpoint(Path(a.argument), bot_only=True, paired_state=True))
            else:
                need(not os.path.lexists(base / 'app/worker') and not os.path.lexists(WORKER_REVIEW / a.commit),
                     'worker_checkpoint_required')
                asyncio.run(checkpoint(Path(a.argument), bot_only=True))
        else:
            asyncio.run(checkpoint(Path(a.argument)))
    print('verified', a.mode, flush=True)
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception as error:
        reason = str(error) if type(error) is RuntimeError else type(error).__name__
        sys.exit('worker_error ' + (reason if re.fullmatch('[A-Za-z_]+', reason) else 'worker_failed'))
