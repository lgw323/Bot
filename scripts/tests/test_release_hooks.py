"""Offline integration checks. Never calls SSH, services or real release paths."""
from contextlib import nullcontext
from hashlib import sha256
from importlib.util import module_from_spec, spec_from_file_location
import json
import sqlite3
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock, patch
import sys
import tempfile
import unittest


def load(name, *, real=False):
    path = Path(__file__).resolve().parents[2] / 'deploy/tools' / (name + '.py')
    spec = spec_from_file_location(name, path)
    module = module_from_spec(spec)
    with patch.dict(sys.modules, {} if real else {m: MagicMock() for m in ('pwd', 'grp', 'fcntl')}):
        spec.loader.exec_module(module)
    return module


controller = load('promote_approved_fix')
launcher = load('promote_approved_from_pc')
old, new = 'a' * 40, 'b' * 40


class Hooks(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        self.current = self.approved = old
        self.events = []
        self.fail = None
        self.healthy = True
        self.root = root
        self.exclusive = False
        self.releases = root / 'releases'
        self.releases.mkdir()
        for ref in (new, old):
            self.path(ref).mkdir()

        def check(path, **kw):
            if path != controller.MANAGER and not path.exists():
                raise FileNotFoundError

        def manage(argv, **options):
            self.assertFalse(self.exclusive)
            self.assertEqual(argv[:3], ['/usr/bin/python3', '-IB', str(controller.MANAGER)])
            self.assertEqual(argv[4:7], ['--controller-fd', '37', '--source'])
            self.assertEqual(argv[8], '--target')
            self.assertEqual(options['pass_fds'], (37,))
            action, source, target = argv[3], argv[7], argv[9]
            self.events.append((action, source, target))
            if self.fail == action:
                return SimpleNamespace(returncode=1)
            if action == 'hydrate':
                self.assertEqual(self.current, source)
                self.path(target).mkdir()
            else:
                self.assertEqual(action, 'finalize')
                self.assertEqual(self.current, target)
                if self.path(source).exists():
                    self.path(source).rmdir()
            return SimpleNamespace(returncode=0)

        def healthy(commit, *args):
            self.assertEqual(commit, self.current)
            if not self.healthy and commit == new:
                raise RuntimeError('pair_not_ready')
            self.events.append(('healthy', commit))

        class Lock:
            def __enter__(lock):
                self.exclusive = True

            def __exit__(lock, *args):
                self.exclusive = False

        self.enterContext(patch.multiple(controller, ROOT=root, BASE=root, trusted=check,
            current=lambda: self.current, ref=lambda path: self.approved if path == controller.APPROVED else path.read_text(),
            healthy=healthy, ctl=lambda *a, **kw: self.events.append(a),
            prop=lambda unit, key: 'enabled' if key == 'UnitFileState' else 'active',
            lock=lambda path: Lock(), deploy_directory=lambda *args: nullcontext(),
            emit=lambda *args, **kw: self.events.append(args), sync_dir=lambda path: None,
            atomic=lambda path, data, **kw: path.write_bytes(data)))
        self.enterContext(patch.object(controller.subprocess, 'run', manage))
        digest = sha256(new.encode()).hexdigest()
        p = self.p = controller.Promotion(old, new, root / 'input.bundle', digest, 37)
        p.stage.mkdir()
        p.old_bundle.write_text(old)
        p.new_bundle.write_text(new)
        p.staged_worker.write_bytes(p.worker_file.read_bytes())
        p.receipt.write_text(json.dumps(dict(previous=old, commit=new, bundle=digest,
            old_bundle=sha256(old.encode()).hexdigest(), worker=controller.WORKER_SHA256)))
        self.qa = p.stage / 'native-verified.json'
        self.qa.write_text('{}')

        def worker(action, commit, *args):
            self.events.append((action, commit))
            self.assertTrue(self.path(commit).is_dir())
            self.assertTrue(self.path(old).is_dir())
            if action == 'switch':
                self.assertTrue(self.exclusive)
                self.current = commit

        p.worker = worker
        p.idle = lambda: None
        p.stop = lambda **kw: self.events.append(('stop',))
        p.preserving_backup = lambda: self.events.append(('backup',))
        p.checkpoint = lambda: self.events.append(('checkpoint',))
        p.set_source = lambda commit: setattr(self, 'approved', commit)

    def path(self, ref):
        return self.releases / controller.identity(ref)

    def split(self):
        active = 'watch-' + '2' * 64
        previous = 'watch-' + '3' * 64
        home = self.root / 'watch-relay'
        home.mkdir()
        (home / active).mkdir()
        (home / active / 'WatchRelay').touch()
        archive = home / (previous + '.tar.gz')
        archive.write_bytes(b'recovery')
        row = dict(current=active, previous=dict(release=previous, sha256=controller.digest(archive)))
        (home / 'active.json').write_text(json.dumps(row))
        self.fields = {'ExecStart': str(home / 'watch_slot.py') + ' launch', 'MainPID': '443', 'ActiveState': 'active'}
        def prop(unit, key):
            if unit == 'watch-web.service':
                return self.fields[key]
            if unit == 'discord-bot.service':
                return dict(MainPID='0', ActiveState='inactive', Result='success')[key]
            return 'enabled' if key == 'UnitFileState' else 'active'
        self.enterContext(patch.multiple(controller, WATCH=home, prop=prop, require_split_cli=lambda _: None,
            probe=lambda opener, name, port, release: self.assertEqual((name, port, release), ('watch-web', 9011, active))))
        self.enterContext(patch.object(Path, 'samefile', return_value=True))
        self.p.watch = controller.watch_identity(verify_archive=True)
        del self.p.stop  # use the real service selection and quiescence request
        return home, archive

    def test_split_bot_promote_restore_and_repeat(self):
        _, archive = self.split()
        for backward in (False, True, False):
            self.p.apply(rollback=backward)
        self.assertEqual(archive.read_bytes(), b'recovery')
        for operation in ('stop', 'start'):
            self.assertEqual([e for e in self.events if e[0] == operation], [(operation, 'discord-bot.service')] * 3)
        self.assertEqual(self.events.count(('backup',)), 3)
        self.assertIn(('hydrate', new, old), self.events)
        self.assertIn(('finalize', new, old), self.events)
        self.assertNotIn(('stop_pair',), self.events)

    def test_split_failed_bot_health_restores_only_bot(self):
        self.split()
        self.healthy = False
        with self.assertRaisesRegex(RuntimeError, 'pair_not_ready'):
            self.p.apply(rollback=False)
        self.assertEqual((self.current, self.approved), (old, old))
        self.assertEqual(self.p.transaction()['status'], 'recovered')
        self.assertEqual(self.events.count(('start', 'discord-bot.service')), 2)
        self.assertFalse(any('watch-web.service' in row for row in self.events))

    def test_split_identity_blocks_unsafe_pair(self):
        home, archive = self.split()
        self.fields['ExecStart'] = 'launch.py watch-web'
        with self.assertRaisesRegex(RuntimeError, 'watch_mode_mismatch'):
            self.p.apply(rollback=False)
        self.fields['ExecStart'] = str(home / 'watch_slot.py') + ' launch'
        self.fields['MainPID'] = '444'
        with self.assertRaisesRegex(RuntimeError, 'watch_process_changed'):
            self.p.apply(rollback=False)
        (home / 'pending.json').touch()
        with self.assertRaisesRegex(RuntimeError, 'watch_mode_mismatch'):
            controller.watch_identity()
        (home / 'pending.json').unlink()
        archive.write_bytes(b'changed')
        with self.assertRaisesRegex(RuntimeError, 'watch_archive_invalid'):
            controller.watch_identity(verify_archive=True)
        row = json.loads((home / 'active.json').read_text())
        row['previous'] = {'release': controller.identity(old)}
        (home / 'active.json').write_text(json.dumps(row))
        with self.assertRaisesRegex(RuntimeError, 'watch_python_fallback'):
            controller.watch_identity()
        self.assertFalse(self.events)

    def test_split_interruption_cannot_resume_as_pair(self):
        self.split()
        self.p.mark('in_progress', old, new)
        self.p.watch = None
        with self.assertRaisesRegex(RuntimeError, 'watch_mode_mismatch'):
            self.p.apply(rollback=True)
        self.assertFalse(self.events)

    def test_split_timer_guard_rejects_stale_entrypoint(self):
        release = self.path(old)
        adapters = release / 'app/src/discordbot/operations/adapters'
        adapters.mkdir(parents=True)
        source = adapters / 'cli.py'
        source.write_bytes(b'paired')
        with patch.object(controller, 'BOT_CLI', {'cli.py': sha256(b'split').hexdigest()}):
            with self.assertRaisesRegex(RuntimeError, 'watch_cli_changed'):
                controller.require_split_cli(release)
            source.write_bytes(b'split')
            controller.require_split_cli(release)

    def test_split_bootstrap_pair_is_not_a_timer_entrypoint(self):
        self.split()
        with patch.object(Path, 'resolve', return_value=self.releases / controller.INITIAL_PAIR), \
                patch.object(controller, 'require_split_cli', side_effect=RuntimeError('watch_cli_changed')) as check:
            controller.verify_entry(bootstrap=True)
            check.assert_not_called()
            with self.assertRaisesRegex(RuntimeError, 'watch_cli_changed'):
                controller.timer_ready()
            check.assert_called_once()

    def test_split_legacy_bot_can_return_with_timers_guarded(self):
        self.split()
        with patch.object(controller, 'INITIAL_PAIR', controller.identity(old)), \
                patch.object(controller, 'require_split_cli') as admitted:
            self.p.apply(rollback=False)
            self.p.apply(rollback=True)
            self.assertEqual([c.args[0] for c in admitted.call_args_list], [self.path(new)] * 2)
        self.assertEqual((self.current, self.approved), (old, old))
        self.assertFalse(any('watch-web.service' in row for row in self.events))

    def test_split_timer_conditions_required_on_both_services(self):
        guard = str(controller.MANAGER.with_name('promote_approved_fix.py')) + ' timer-ready'
        for missing in ('discordbot-update.service', 'discordbot-manual.service'):
            with patch.object(controller, 'prop', lambda unit, key: '' if unit == missing else guard):
                with self.assertRaisesRegex(RuntimeError, 'watch_timer_guard_missing'):
                    controller.verify_guards()
        with patch.object(controller, 'prop', lambda unit, key: guard):
            controller.verify_guards()

    def test_split_timer_guard_waits_during_transition(self):
        home, _ = self.split()
        with patch.object(controller, 'verify_entry') as checked:
            controller.timer_ready()
            checked.assert_called_once()
            (home / 'pending.json').touch()
            with self.assertRaisesRegex(RuntimeError, 'watch_mode_mismatch'):
                controller.timer_ready()

    def test_split_checkpoint_includes_only_committed_wal(self):
        snapshot = load('prepare_approved_fix').online_snapshot
        database, target = self.root / 'synthetic.db', self.root / 'snapshot.db'
        with closing(sqlite3.connect(database)) as writer:
            self.assertEqual(writer.execute('PRAGMA journal_mode=WAL').fetchone(), ('wal',))
            writer.executescript('CREATE TABLE lab(n); INSERT INTO lab VALUES(1);')
            writer.execute('INSERT INTO lab VALUES(2)')
            snapshot(database, target)
            writer.commit()
            with closing(sqlite3.connect(target)) as copy:
                self.assertEqual(copy.execute('SELECT n FROM lab').fetchall(), [(1,)])
            self.assertEqual(writer.execute('SELECT n FROM lab').fetchall(), [(1,), (2,)])
            with self.assertRaisesRegex(RuntimeError, 'invalid_checkpoint_source'):
                snapshot(database, target)

    def test_split_worker_mode_and_projection(self):
        self.split()
        with patch.object(controller, 'cmd') as command:
            self.p.worker = controller.Promotion.worker.__get__(self.p)
            self.p.worker('checkpoint', new, str(self.root))
            self.assertIn('--bot-only', command.call_args.args[0])
            self.p.worker('quiescent', new)
            self.assertIn('--bot-only', command.call_args.args[0])
        included = load('build_approved_bundle').included
        self.assertFalse(included('deploy/systemd/99-watch-relay.conf'))
        self.assertTrue(included('deploy/systemd/watch-web.service'))

    def test_bidirectional(self):
        self.p.apply(rollback=False)
        self.assertFalse(self.path(old).exists())
        self.assertIn(('finalize', old, new), self.events)
        self.p.apply(rollback=True)
        self.assertFalse(self.path(new).exists())
        self.assertIn(('hydrate', new, old), self.events)
        self.assertIn(('finalize', new, old), self.events)
        self.p.apply(rollback=False)
        self.assertIn(('hydrate', old, new), self.events)
        self.assertEqual(self.current, new)
        self.assertEqual(self.events.count(('backup',)), 3)

    def test_failed_hydration_aborts_before_downtime(self):
        self.current = self.approved = new
        self.path(old).rmdir()
        self.fail = 'hydrate'
        with self.assertRaisesRegex(RuntimeError, 'hydrate_failed'):
            self.p.apply(rollback=True)
        self.assertNotIn(('stop',), self.events)
        self.assertEqual(self.current, new)

    def test_finalize_retry_without_redeploy(self):
        self.fail = 'finalize'
        with self.assertRaisesRegex(RuntimeError, 'finalize_failed'):
            self.p.apply(rollback=False)
        self.assertEqual(self.current, new)
        self.assertTrue(self.path(old).exists())
        self.fail = None
        for _ in range(2):
            self.p.prepare()
            self.p.apply(rollback=False)
        self.assertEqual(self.events.count(('stop',)), 1)
        self.assertEqual(self.events.count(('finalize', old, new)), 3)

    def test_prepared_input_failure_precedes_hydrate(self):
        self.path(new).rmdir()
        self.p.staged_worker.write_bytes(b'changed')
        with self.assertRaisesRegex(RuntimeError, 'prepared_receipt_changed'):
            self.p.apply(rollback=False)
        self.assertEqual(self.events, [])

    def test_failed_health_recovers_without_rotation(self):
        self.healthy = False
        with self.assertRaisesRegex(RuntimeError, 'pair_not_ready'):
            self.p.apply(rollback=False)
        self.assertEqual(self.current, old)
        self.assertNotIn(('finalize', old, new), self.events)

    def test_interrupted_promote(self):
        self.current = new
        self.p.mark('in_progress', old, new)
        self.p.apply(rollback=True)
        self.assertEqual(self.current, old)
        self.assertEqual(self.p.transaction()['status'], 'recovered')
        self.assertNotIn(('finalize', new, old), self.events)

    def test_interrupted_rollback(self):
        self.current = self.approved = new
        self.p.mark('in_progress', new, old)
        self.p.apply(rollback=True)
        self.assertEqual(self.current, old)
        self.assertIn(('finalize', new, old), self.events)

    def test_interrupted_cannot_promote(self):
        self.p.mark('in_progress', old, new)
        with self.assertRaisesRegex(RuntimeError, 'previous_transaction_needs_rollback'):
            self.p.apply(rollback=False)
        self.assertEqual(self.events, [])

    def test_incorrect_identity_fail_closed(self):
        self.p.mark('settled', 'c' * 40, new)
        with self.assertRaisesRegex(RuntimeError, 'unknown_recovery_identity'):
            self.p.apply(rollback=True)
        self.assertEqual(self.events, [])

    def test_timer_check_on_retry(self):
        self.current = self.approved = new
        self.p.mark('settled', old, new)
        with patch.object(controller, 'prop', lambda *a: 'inactive'):
            with self.assertRaisesRegex(RuntimeError, 'timer_restore_unconfirmed'):
                self.p.apply(rollback=False)
        self.assertEqual(self.events, [])

    def test_unexpected_source(self):
        self.current = new
        self.p.mark('settled', old, new)
        with self.assertRaisesRegex(RuntimeError, 'final_source_mismatch'):
            self.p.apply(rollback=False)
        self.assertEqual(self.events, [])

    def test_cleanup_is_empty_only_and_resumable(self):
        stage = self.p.stage / ('build-' + '0' * 32)
        stage.mkdir()
        for folder in ('releases', 'candidates'):
            (stage / folder).mkdir()
        self.p.remove_empty_stage()
        self.assertTrue(stage.exists())
        evidence = dict(commit=new, bundle=self.p.sha, directory=stage.name, remove_empty_stage=True)
        self.qa.write_text(json.dumps(evidence))
        unknown = stage / 'candidates' / 'keep'
        unknown.touch()
        with self.assertRaisesRegex(RuntimeError, 'temporary_stage_not_empty'):
            self.p.remove_empty_stage()
        self.assertTrue(unknown.exists())
        unknown.unlink()
        self.p.remove_empty_stage()
        self.p.remove_empty_stage()
        self.assertFalse(stage.exists())
        self.assertTrue(self.qa.exists())

    def test_other_release_blocks_new_staging(self):
        self.path('c'*40).mkdir()
        with self.assertRaisesRegex(RuntimeError, 'unfinished_release'):
            self.p.check_staging()

    def test_pending_build_requires_matching_qa(self):
        marker=self.p.check_staging()
        directory='build-'+'f'*32
        marker.write_text(json.dumps(dict(commit=new,directory=directory)))
        self.qa.unlink()
        with self.assertRaisesRegex(RuntimeError,'unfinished_build'):
            self.p.check_staging()
        self.qa.write_text(json.dumps(dict(directory=directory)))
        self.assertEqual(marker,self.p.check_staging())
        marker.write_text(json.dumps(dict(commit=old,directory=directory)))
        with self.assertRaisesRegex(RuntimeError,'unfinished_build'):
            self.p.check_staging()

    def test_launcher_allowlist(self):
        for stage in ('hydrate', 'finalize'):
            self.assertIn(stage, launcher.STAGES)
            fields = dict(failed_at=stage, reason=stage + '_failed')
            self.assertEqual(launcher.diagnostic_fields(fields), fields)
        self.assertEqual(launcher.diagnostic_fields({'reason': 'sensitive'}),
                         {'reason': 'unclassified_host_failure'})

    def test_unsafe_cleanup_name_is_rejected(self):
        evidence = dict(commit=new, bundle=self.p.sha, directory='../elsewhere', remove_empty_stage=True)
        self.qa.write_text(json.dumps(evidence))
        with self.assertRaisesRegex(RuntimeError, 'invalid_build_receipt'):
            self.p.remove_empty_stage()


@unittest.skipUnless(sys.platform == 'linux', 'Requires Linux flock and pass_fds')
class LinuxFD(unittest.TestCase):
    def test_inherited_lock(self):
        import fcntl
        c = load('promote_approved_fix', real=True)
        with tempfile.TemporaryDirectory() as tmp:
            lock = Path(tmp) / 'controller.lock'
            c.MANAGER = Path(tmp) / 'check_fd.py'
            c.MANAGER.write_text("""
import fcntl, os, pathlib, sys
fd = int(sys.argv[3])
assert sys.argv[1:3] == ['hydrate', '--controller-fd']
assert os.path.samestat(os.fstat(fd), pathlib.Path(__file__).with_name('controller.lock').stat())
fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
""")
            c.trusted = lambda path: self.assertEqual(path, c.MANAGER)
            p = c.Promotion.__new__(c.Promotion)
            with c.lock(lock, create=True) as fd:
                p.controller_fd = fd
                p.manage('hydrate', old, new)
                with lock.open('r+b') as other:
                    with self.assertRaises(BlockingIOError):
                        fcntl.flock(other, fcntl.LOCK_EX | fcntl.LOCK_NB)
            with c.lock(lock):
                pass


if __name__ == '__main__':
    unittest.main(verbosity=2)
