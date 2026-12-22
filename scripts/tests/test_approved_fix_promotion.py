"""Operator-only transaction coverage, using synthetic state and no host commands."""

from contextlib import nullcontext
import hashlib
import json
import os
from pathlib import Path
import sys
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

pytest.importorskip('fcntl', reason='Linux operator transaction')
from deploy.tools import promote_approved_fix as promotion
from deploy.tools import prepare_approved_fix as worker
from deploy.tools.prepare_approved_fix import known_imports, pytest_report


@pytest.fixture
def rig(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    old, new = 'a' * 40, 'b' * 40
    job = object.__new__(promotion.Promotion)
    job.old, job.new, job.intent = old, new, tmp_path / 'intent.json'
    state = SimpleNamespace(active=old, approved=old, timers=True, fault=None, events=[], status=None)

    def event(name):
        state.events.append(name)
        if state.fault == name:
            raise RuntimeError(name)

    def timer_ctl(action, now, *timers):
        assert now == '--now' and timers == promotion.TIMERS
        state.timers = action == 'enable'
        event(action)

    def unit_property(unit, key):
        assert unit in promotion.TIMERS
        return {'UnitFileState': 'enabled' if state.timers else 'disabled',
                'ActiveState': 'active' if state.timers else 'inactive'}[key]

    def switch(mode, target, expected):
        assert mode == 'switch' and state.active == expected and not state.timers
        state.active = target
        event('switch_' + target[0])

    def set_source(target):
        assert state.active == target and not state.timers
        event('source_' + target[0])
        state.approved = target

    def mark(status, source, target):
        state.status = status

    monkeypatch.setattr(promotion, 'ctl', timer_ctl)
    monkeypatch.setattr(promotion, 'prop', unit_property)
    monkeypatch.setattr(promotion, 'current', lambda: state.active)
    monkeypatch.setattr(promotion, 'ref', lambda _: state.approved)
    monkeypatch.setattr(promotion, 'healthy', lambda *args: None)
    monkeypatch.setattr(promotion, 'lock', lambda _: nullcontext())
    monkeypatch.setattr(job, 'mark', mark)
    monkeypatch.setattr(job, 'prepared', lambda src, dst: event('prepared'))
    monkeypatch.setattr(job, 'manage', lambda action, src, dst: event(action + '_' + dst[0]))
    monkeypatch.setattr(job, 'remove_empty_stage', lambda: event('clean'))
    monkeypatch.setattr(job, 'idle', lambda: event('idle'))
    monkeypatch.setattr(job, 'stop', lambda **kwargs: event('stop'))
    monkeypatch.setattr(job, 'preserving_backup', lambda: event('backup'))
    monkeypatch.setattr(job, 'checkpoint', lambda: event('checkpoint'))
    monkeypatch.setattr(job, 'worker', switch)
    monkeypatch.setattr(job, 'restart', lambda target: event('restart_' + target[0]))
    monkeypatch.setattr(job, 'set_source', set_source)
    return job, state


def test_only_verified_candidate_is_armed_and_rollback_restores_both_pointers(rig):
    job, state = rig
    job.apply(rollback=False)
    assert (state.active, state.approved, state.timers) == (job.new, job.new, True)
    assert state.events.index('backup') < state.events.index('stop') < state.events.index('checkpoint')
    assert state.events.index('restart_b') < state.events.index('source_b') < state.events.index('enable')
    assert state.events[-2:] == ['finalize_b', 'clean']
    job.apply(rollback=True)
    assert state.events[-2:] == ['finalize_a', 'clean']
    assert (state.active, state.approved, state.timers) == (job.old, job.old, True)


def test_preserving_backup_failure_precedes_downtime(rig):
    job, state = rig
    state.fault = 'backup'
    with pytest.raises(RuntimeError, match='backup'):
        job.apply(rollback=False)
    assert 'stop' not in state.events
    assert (state.active, state.approved, state.timers) == (job.old, job.old, True)


@pytest.mark.parametrize('failure', ['switch_b', 'restart_b', 'source_b'])
def test_failure_after_switch_recovers_code_and_scheduler_source(rig, failure):
    job, state = rig
    state.fault = failure
    with pytest.raises(RuntimeError, match=failure):
        job.apply(rollback=False)
    assert state.events.count('checkpoint') == 2
    assert (state.active, state.approved, state.timers) == (job.old, job.old, True)


def test_unverified_recovery_leaves_scheduler_off(rig, monkeypatch):
    job, state = rig
    state.fault = 'restart_b'
    monkeypatch.setattr(job, 'set_source', lambda target: (_ for _ in ()).throw(RuntimeError('source_conflict')))
    with pytest.raises(RuntimeError, match='source_conflict'):
        job.apply(rollback=False)
    assert not state.timers and state.status == 'in_progress'


@pytest.mark.parametrize('marker', [None, 'native-verified.json', 'prepared.json', 'installed'])
def test_failed_worker_replacement_only_before_native_admission(tmp_path, monkeypatch, marker):
    job = object.__new__(promotion.Promotion)
    job.stage, job.receipt, job.gid, job.new = tmp_path, tmp_path/'prepared.json', 0, 'b' * 40
    job.bundle, job.old_bundle, job.new_bundle = tmp_path/'input.bundle', tmp_path/'old.bundle', tmp_path/'new.bundle'
    job.worker_file, job.staged_worker = tmp_path/'worker-source.py', tmp_path/'worker-destination.py'
    approved = tmp_path/'approved.bundle'
    for f in (approved, job.old_bundle, job.bundle, job.new_bundle):
        f.write_bytes(b'synthetic-source')
    job.worker_file.write_bytes(b'reviewed-worker')
    job.staged_worker.write_bytes(b'failed-worker')
    monkeypatch.setattr(promotion, 'APPROVED', approved)
    monkeypatch.setattr(promotion, 'ROOT', tmp_path)
    monkeypatch.setattr(promotion, 'trusted', lambda _: None)
    # A real atomic rename also keeps the earlier hard-linked inode intact.
    def write_atomic(path, contents, **_):
        pending = path.with_suffix('.new')
        pending.write_bytes(contents)
        pending.replace(path)
    monkeypatch.setattr(promotion, 'atomic', write_atomic)
    if marker:
        if marker == 'installed':
            (tmp_path / 'releases' / promotion.identity(job.new)).mkdir(parents=True)
        else:
            (tmp_path / marker).write_text('{}')
        with pytest.raises(RuntimeError, match='previous_inputs_differ'):
            job.save_inputs()
        assert job.staged_worker.read_bytes() == b'failed-worker'
    else:
        previous_inode = job.staged_worker.stat().st_ino
        previous_hash = promotion.digest(job.staged_worker)
        job.save_inputs()
        assert job.staged_worker.read_bytes() == b'reviewed-worker'
        saved = tmp_path / f'worker-before-{previous_hash}.py'
        assert saved.stat().st_ino == previous_inode and saved.read_bytes() == b'failed-worker'
        job.save_inputs()
        assert list(tmp_path.glob('worker-before-*.py')) == [saved]


def test_native_qa_includes_packaged_test_helpers(tmp_path, monkeypatch):
    from importlib.machinery import PathFinder
    commit = 'a' * 40
    monkeypatch.setattr(worker, 'ROOT', tmp_path)
    monkeypatch.setitem(sys.modules, 'discordbot.operations.adapters.admission',
                        SimpleNamespace(installed_operations_args=lambda: []))
    monkeypatch.setattr(worker, 'run_git', lambda path, *args: commit)
    app = tmp_path / 'releases' / worker.identity(commit) / 'app'
    helpers = app / 'tests/characterization'
    helpers.mkdir(parents=True)
    (helpers / '__init__.py').write_text('')

    def inspect_command(command, *, cwd, env, **kwargs):
        assert cwd == app
        paths = env['PYTHONPATH'].split(os.pathsep)
        assert PathFinder.find_spec('characterization', paths).origin == str(helpers / '__init__.py')
        assert Path(paths[0]) == app / 'src' and Path(paths[-1]).name == 'comparison'
        return SimpleNamespace(returncode=0)

    monkeypatch.setattr(worker.subprocess, 'run', inspect_command)
    worker.test(commit, tmp_path / 'fixture.bundle')


def test_checkpoint_uses_runtime_uid_with_only_private_output_writable(tmp_path, monkeypatch):
    import pwd
    job = object.__new__(promotion.Promotion)
    job.stage, job.gid, job.old, job.new = tmp_path, 100, 'a' * 40, 'b' * 40
    job.staged_worker = tmp_path / 'worker.py'
    accounts = {'discordbot': SimpleNamespace(pw_uid=1001), 'discordbot-deploy': SimpleNamespace(pw_uid=1002)}
    monkeypatch.setattr(pwd, 'getpwnam', accounts.__getitem__)
    chown = Mock()
    dispatch = Mock()
    monkeypatch.setattr(os, 'chown', chown)
    monkeypatch.setattr(promotion, 'cmd', dispatch)
    job.checkpoint()
    destination, uid, gid = chown.call_args.args
    assert destination.parent == tmp_path and (uid, gid) == (1001, 100)
    args = dispatch.call_args.args[0]
    assert 'User=discordbot' in args and 'ProtectSystem=strict' in args
    assert [arg for arg in args if arg.startswith('ReadWritePaths=')] == [f'ReadWritePaths={destination}']
    assert 'LoadCredential=db_key:/etc/discordbot/secrets/db_key' in args
    monkeypatch.setattr(sys, 'argv', ['worker', 'checkpoint', job.new, str(destination), '--previous', job.old])
    monkeypatch.setattr(sys, 'path', sys.path.copy())
    monkeypatch.setattr(os, 'geteuid', lambda: 1002)
    with pytest.raises(RuntimeError, match='wrong_worker_uid'):
        worker.main()
    called = []
    async def checkpoint(path):
        called.append(path)
    monkeypatch.setattr(os, 'geteuid', lambda: 1001)
    monkeypatch.setattr(worker, 'checkpoint', checkpoint)
    assert worker.main() == 0 and called == [destination]


@pytest.mark.parametrize('case', ['install', 'occupied', 'wrong_digest', 'manifest_link'])
def test_install_preserves_existing_release_and_checks_sealed_manifest(tmp_path, case):
    if case == 'install' and os.geteuid() != 0:
        pytest.skip('moving a sealed 0550 directory across parents requires the host controller UID on Linux')
    src, dst, name = tmp_path / 'stage', tmp_path / 'live', promotion.identity('b' * 40)
    dst.mkdir(mode=0o750)
    candidate = src / name
    candidate.mkdir(parents=True)
    manifest = candidate / 'manifest.json'
    contents = b'synthetic immutable manifest'
    expected = hashlib.sha256(contents).hexdigest()
    if case == 'manifest_link':
        (tmp_path / 'manifest').write_bytes(contents)
        manifest.symlink_to(tmp_path / 'manifest')
    else:
        manifest.write_bytes(contents)
        manifest.chmod(0o440)
    candidate.chmod(0o550)
    original = candidate.stat()
    uid, gid = original.st_uid, original.st_gid
    if case == 'occupied':
        (dst / name).mkdir()
        (dst / name / 'existing').write_bytes(b'preserve')
    try:
        with promotion.deploy_directory(src, uid, gid) as source, promotion.deploy_directory(dst, uid, gid) as destination:
            if case == 'install':
                promotion.install_candidate(source, destination, name, expected, uid, gid)
                assert not candidate.exists() and os.path.samestat(original, (dst / name).stat())
                assert (dst / name / 'manifest.json').read_bytes() == contents
            else:
                with pytest.raises((OSError, RuntimeError)) as failure:
                    promotion.install_candidate(source, destination, name, '0' * 64 if case == 'wrong_digest' else expected, uid, gid)
                assert os.path.samestat(original, candidate.stat())
                if case == 'occupied':
                    if os.geteuid() == 0:
                        assert isinstance(failure.value, FileExistsError)
                    assert (dst / name / 'existing').read_bytes() == b'preserve'
                else:
                    assert not (dst / name).exists()
    finally:
        (candidate if candidate.exists() else dst / name).chmod(0o750)


def test_systemd_client_start_failure_reports_category_without_raw_output(monkeypatch):
    result = SimpleNamespace(returncode=1, stdout=b'', stderr=b'Failed to find executable /private/synthetic/path')
    monkeypatch.setattr(promotion.subprocess, 'run', Mock(return_value=result))
    with pytest.raises(promotion.HostFailure, match='executable_not_found') as value:
        promotion.cmd(['/usr/bin/systemd-run', '--unit=discordbot-promotion-' + '5' * 32], action='build')
    assert value.value.fields == {'exit_code': 1, 'component': 'systemd_manager', 'action': 'build',
                                  'unit': 'discordbot-promotion-' + '5' * 32}


def test_native_pytest_failure_projection_and_nested_delivery(tmp_path, monkeypatch):
    suite = tmp_path / 'native.xml'
    suite.write_text('''<testsuites><testsuite><testcase name="tests.integration.music.test_collection">
        <error message="collection failure">ModuleNotFoundError: No module named 'compatibility.v1'</error>
        </testcase></testsuite></testsuites>''')
    output = b'''FAILED tests/integration/operations/test_panel.py::TestView::test_rows[private-parameter] - AssertionError: private text
ERROR /some/private/test_other.py::test_does_not_belong
No module named 'sensitive.unapproved'
1 failed, 11 passed, 1 error, 2 warnings in 0.23s
'''
    details = pytest_report(output, suite, {'compatibility.v1'})
    assert details == {
        'failed_tests': ['tests/integration/operations/test_panel.py::TestView::test_rows',
                         'tests/integration/music/test_collection.py'],
        'missing_modules': ['compatibility.v1'], 'error_types': ['AssertionError', 'ModuleNotFoundError'],
        'pytest_counts': {'passed': 11, 'failed': 1, 'errors': 1, 'warnings': 2},
    }
    worker = b'native_tests ' + json.dumps(details).encode()
    monkeypatch.setattr(promotion.subprocess, 'run', Mock(return_value=SimpleNamespace(
        returncode=1, stdout=worker, stderr=b'worker_error native_tests_failed')))
    with pytest.raises(promotion.HostFailure, match='native_tests_failed') as failure:
        promotion.cmd(['/usr/bin/systemd-run'], action='test')
    assert all(failure.value.fields[k] == v for k, v in details.items())
    assert 'private' not in json.dumps(failure.value.fields)


def test_native_module_names_must_be_in_reviewed_code_or_pins(tmp_path):
    for directory in ('src', 'deploy', 'tests'):
        (tmp_path / directory).mkdir()
    (tmp_path / 'tests/test_x.py').write_text('from compatibility.v1.example import Magic\nimport discord.abc\n')
    (tmp_path / 'deploy/dependencies.pins').write_text('yt-dlp==2026.8.19\n')
    admitted = known_imports(tmp_path)
    assert {'compatibility', 'compatibility.v1', 'compatibility.v1.example', 'yt_dlp', 'discord.abc'} <= admitted
    assert 'private_name' not in admitted


def test_native_worker_report_rejects_unexpected_shapes():
    raw = json.dumps({'failed_tests': ['/private/data'], 'error_types': ['secret exception'],
        'missing_modules': ['../private'], 'pytest_counts': {'passed': True}, 'log': 'private'}).encode()
    assert promotion.test_details(raw) == {}


@pytest.mark.parametrize("review", [False, True])
def test_build_reconciles_inventory_before_optional_worker_attachment(tmp_path, monkeypatch, review):
    from discordbot.operations.adapters.source import SourceBuilder

    previous, commit, source = 'a'*40, 'b'*40, 'c'*40
    monkeypatch.setattr(worker, 'ROOT', tmp_path)
    monkeypatch.setattr(worker, 'WORKER_REVIEW', tmp_path / 'review')
    name = 'src/example.py'
    oid = hashlib.sha1(b'blob 1\0x').hexdigest()
    listing = f'100644 blob {oid}\t{name}\0'
    replies = {'bundle': f'{commit} {worker.REF}', 'rev-parse': commit, 'ls-tree': listing,
               'show': 'Approved source ' + source}
    monkeypatch.setattr(worker, 'run_git', lambda repo, verb, *args: replies.get(verb, ''))
    def fake_build(self, ref):
        item = tmp_path / 'releases' / worker.identity(ref) / 'app' / name
        item.parent.mkdir(parents=True)
        item.write_bytes(b'x')
        return worker.identity(ref)
    monkeypatch.setattr(SourceBuilder, 'build', fake_build)
    meta = dict(source=source, previous=previous, approved=commit, payload='d'*64, files={},
                watch='watch-' + 'e'*64, fallback='watch-' + 'f'*64)
    attach = Mock()
    monkeypatch.setattr(worker, 'attach_reviewed', attach)
    if review:
        (worker.WORKER_REVIEW / commit).mkdir(parents=True)
        monkeypatch.setattr(worker, 'reviewed_file', lambda *args: json.dumps(meta).encode())
    worker.build(commit, tmp_path / 'fixture.bundle', previous, bot_only=review)
    if review:
        attach.assert_called_once()
        assert attach.call_args.args[1:] == (previous, commit, meta)
    else:
        attach.assert_not_called()


def test_stopped_snapshot_captures_state_and_favorites_and_refuses_drift(tmp_path, monkeypatch):
    from discordbot.storage.adapters import worker_state
    import sqlite3
    from contextlib import closing

    source = tmp_path / 'data/bot_database.db'
    source.parent.mkdir()
    state = tmp_path / 'state'
    state.mkdir()
    item = state / 'music_state.json'
    item.write_bytes(b'{"7":{}}')
    with closing(sqlite3.connect(source)) as db:
        db.execute('pragma journal_mode=wal')
        db.execute('create table favorites(title text)')
        db.execute("insert into favorites(rowid, title) values (33, 'fixture')")
        db.commit()
        dst = tmp_path / 'stopped'
        dst.mkdir()
        result = worker.stopped_snapshot(source, dst)
        assert worker_state.capture(result) == {'music_state.json': b'{"7":{}}'}
        with closing(sqlite3.connect(result)) as check:
            assert check.execute('select rowid from favorites').fetchall() == [(33,)]
        drift = tmp_path / 'drift'
        drift.mkdir()
        monkeypatch.setattr(worker, 'online_snapshot', lambda *args: item.write_bytes(b'{}'))
        with pytest.raises(RuntimeError, match='stopped_state_changed'):
            worker.stopped_snapshot(source, drift)


def test_checkpoint_overlay_rejects_unreviewed_bytes(tmp_path):
    import shutil
    path = Path('src/discordbot/storage/adapters')
    (tmp_path / path).mkdir(parents=True)
    for name in ('worker_state.py', 'recovery.py', 'v2_order.py'):
        shutil.copyfile(Path(__file__).resolve().parents[2] / path / name, tmp_path / path / name)
    from subprocess import run
    code = ("from pathlib import Path; from deploy.tools import prepare_approved_fix as w; "
            "p=Path(__import__('sys').argv[1]); w.worker_adapters(p,p/'overlay'); "
            "from discordbot.storage.adapters import recovery,worker_state,v2_order; "
            "assert all(Path(m.__file__).parent==p/'overlay' for m in (recovery,worker_state,v2_order))")
    cmd = [sys.executable, '-B', '-c', code, str(tmp_path)]
    run(cmd, check=True)
    cmd[3] = code.replace('overlay', 'second')
    (tmp_path / path / 'worker_state.py').write_bytes(b'changed')
    failure = run(cmd, capture_output=True)
    assert failure.returncode != 0 and b'checkpoint_adapter_changed' in failure.stderr


def test_private_checkpoint_restores_explicit_rowid_and_state(tmp_path):
    import asyncio
    from contextlib import closing
    from cryptography.fernet import Fernet
    import sqlite3
    from discordbot.operations.adapters.deployment import Audit, backup_once
    from discordbot.storage.adapters import worker_state
    from discordbot.storage.adapters.execution import DatabaseConfig, SqliteDatabase
    from discordbot.storage.adapters.recovery import DataRecovery, RecoveryCandidate
    from discordbot.storage.ports.contracts import DatabaseRequest

    async def exercise():
        key = Fernet.generate_key()
        source = tmp_path / 'data/bot_database.db'
        for name in ('state', 'data', 'backup', 'audit', 'copy'):
            (tmp_path / name).mkdir()
        # The first cutover starts with a Python state file and no Worker lock.
        (tmp_path / 'state/music_state.json').write_bytes(b'{"7":{}}')
        database = SqliteDatabase(DatabaseConfig(source))
        try:
            await DataRecovery(database).bootstrap(DatabaseRequest.within(10))
        finally:
            await database.stop()
        with closing(sqlite3.connect(source)) as db:
            db.execute("INSERT INTO favorites(rowid,user_id,url,title) VALUES(33,1,'fixture','test')")
            db.commit()
        copy = worker.stopped_snapshot(source, tmp_path / 'copy')
        cfg = SimpleNamespace(database=copy, backups=tmp_path / 'backup', secrets=SimpleNamespace(db_key=key),
                              key_id='fixture', backup_remote=None)
        identity = await backup_once(cfg, Audit(tmp_path / 'audit'), worker.identity('a'*40))
        target = tmp_path / 'pair'
        isolated = SqliteDatabase(DatabaseConfig(tmp_path / 'unused.db'))
        try:
            await worker_state.restore_pair(DataRecovery(isolated), RecoveryCandidate(cfg.backups / (identity+'.enc'), key),
                                            target, DatabaseRequest.within(10))
        finally:
            await isolated.stop()
        assert worker_state.collect(target / 'state') == {'music_state.json': b'{"7":{}}'}
        with closing(sqlite3.connect(target / 'bot_database.db')) as db:
            assert db.execute('SELECT rowid FROM favorites').fetchall() == [(33,)]
        assert not (tmp_path / 'state/csharp.lock').exists()
    asyncio.run(exercise())
