"""One root-owned, disconnect-safe Worker transaction using the installed promotion controller."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import subprocess
import sys
import time
import traceback

HOME = Path('/opt/pi-rollback/discordbot-watch')
ROTATION = Path('/opt/discordbot-backup/rotation-v1')
HEALTH = Path('/var/lib/discordbot-backup-health')
STATE = Path('/var/lib/discordbot/state')
BASELINE = {
    'backup.py': '99a309ea9c51d7935c7fd879c849f01d2d496ca0de4d43dbe0ad0d2b2370a96f',
    'retry.py': '373f13f497c5ef832f60b5fb417c5f34198e77edee303a72f2607deff8e81b91',
    'project_status.py': '75dcff322bf65ff8825c810a72b2a22e519b790cfd881b8e92400bbb0e9646c8',
}


def need(ok, code):
    if not ok:
        raise RuntimeError(code)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def trusted(path, expected):
    for p in (path, *path.parents):
        info = p.lstat()
        need(info.st_uid == 0 and not info.st_mode & 0o022 and not p.is_symlink(), 'ownership')
    need(path.is_file() and sha(path.read_bytes()) == expected, 'pin_' + path.stem)


def idle_music(data):
    return isinstance(data, dict) and bool(data) and all(
        isinstance(row, dict) and row.get('current_song', False) is None
        and row.get('voice_channel_id', False) is None and row.get('queue') == [] for row in data.values())


def quiescent(ctl):
    opener = ctl.build_opener(ctl.ProxyHandler({}), ctl.NoRedirect())
    for port, keys in ((9010, ('music_processes', 'tasks_active')),
                       (9011, ('watch_sessions', 'watch_clients', 'watch_diagnostic_pending'))):
        with opener.open(f'http://127.0.0.1:{port}/metrics', timeout=4) as stream:
            metrics = dict(line.split() for line in stream.read(16384).decode().splitlines() if len(line.split()) == 2)
        need(metrics['process_ready'] == '1' and all(metrics[k] == '0' for k in keys), 'busy')
    files = list(STATE.glob('music_state.json')) + list(STATE.glob('guild-*/music_state.json'))
    need(files, 'missing_music')
    for path in files:
        need(path.resolve(strict=True) == path and path.stat().st_size < 4194304 and
             0 <= time.time() - path.stat().st_mtime < 45 and idle_music(json.loads(path.read_bytes())), 'voice_or_queue')
    need(not os.path.lexists(HEALTH / 'pending.json') and
         not os.path.lexists('/var/lib/discordbot/backups/remote-work/rotation.pending'), 'backup_pending')


def panels(folder, mode):
    # Only the service UID receives the existing systemd credential. No Gateway session.
    result = subprocess.run(['/usr/bin/systemd-run', '--quiet', '--wait', '--collect', '--pipe',
                    '-p', 'User=discordbot', '-p', 'Group=discordbot', '-p', 'ProtectSystem=strict',
                    '-p', 'NoNewPrivileges=yes', '-p', 'ProtectHome=yes', '-p', 'PrivateTmp=yes',
                    '-p', 'LoadCredential=discord_token:/etc/discordbot/secrets/discord_token',
                    '-p', 'RuntimeMaxSec=150', '/usr/bin/python3', '-IB', '-', mode],
                   input=(folder / 'worker_panels.py').read_bytes(), capture_output=True, timeout=165)
    if result.returncode:
        reason = result.stdout.strip()
        if re.fullmatch(rb'panel_check_[0-9]{1,4}', reason):
            raise RuntimeError(reason.decode('ascii'))
        raise RuntimeError('panel_service')
    if mode in ('before', 'after'):
        parts = result.stdout.split()
        if len(parts) == 2 and all(re.fullmatch(rb'[0-9a-f]{64}', part) for part in parts):
            return parts


def service(args, user='discordbot'):
    subprocess.run(args, user=user, group='discordbot', extra_groups=[], cwd='/var/lib/discordbot',
                   env=dict(PATH='/usr/bin:/bin', HOME='/nonexistent', DOTNET_EnableDiagnostics='0',
                            LD_LIBRARY_PATH=str(HOME / 'audio')), capture_output=True, timeout=60, check=True)


def install(ctl, folder, pins):
    updates = {}
    for name, old in BASELINE.items():
        target = (HOME if name == 'project_status.py' else ROTATION) / name
        desired = pins['worker' if target.parent == HOME else 'backup'][name]
        source = folder / name
        trusted(source, desired)
        if ctl.digest(target) != desired:
            trusted(target, old)
            updates[target] = source
        else:
            trusted(target, desired)
    saved = {}
    try:
        for target, source in updates.items():
            saved[target] = (target.read_bytes(), target.stat())
            _, meta = saved[target]
            ctl.atomic(target, source.read_bytes(), mode=stat.S_IMODE(meta.st_mode), gid=meta.st_gid)
            trusted(target, ctl.digest(source))
        runtime = Path('/opt/discordbot-backup/releases') / ('v1-' + pins['runtime'][:16])
        service([runtime / 'runtime/bin/python3.12', '-IB', ROTATION / 'backup.py', '--offline-import-check'],
                'discordbot-deploy')
        service(['/usr/bin/python3', '-IB', HOME / 'project_status.py', '--installed'])
    except BaseException:
        for target, (data, meta) in saved.items():
            ctl.atomic(target, data, mode=stat.S_IMODE(meta.st_mode), gid=meta.st_gid)
        raise


def verify_backup(previous):
    path = STATE / 'preserving-backup-verification.json'
    proof = json.loads(path.read_bytes())
    report = json.loads((HEALTH / 'summary.json').read_bytes())
    need(proof['identity'] != previous and all(proof[k] is True for k in
         ('verified', 'remote_restored', 'local_prior_preserved')) and
         report['status'] == 'success' and 0 < report['data'] <= report['verified'] <= time.time()
         and time.time() - report['data'] < 21600 and 0 <= time.time() - path.stat().st_mtime < 21600,
         'restore_proof')


def promote(folder, spec, report):
    pins = json.loads((folder / 'operator-pins.json').read_bytes())
    for name, digest in pins['lifecycle'].items():
        trusted(HOME / name, digest)
    trusted(HOME / 'worker_release.py', pins['worker']['worker_release.py'])
    trusted(Path('/opt/watch-relay/watch_slot.py'), pins['watch']['tools/watch_slot.py'])
    trusted(ROTATION / 'rotation.py', pins['backup']['rotation.py'])
    sys.path.insert(0, str(HOME))
    import manage
    import promote_approved_fix as ctl
    import worker_release as worker

    old, new = spec['previous'], spec['approved']
    rid = ctl.identity(new)
    bundle = folder / 'candidate.bundle'
    rollback = spec['mode'] == 'rollback'
    start, end = (new, old) if rollback else (old, new)
    need(ctl.ref(bundle) == new and ctl.digest(bundle) == spec['files']['candidate.bundle'][1], 'bundle')
    manage.check_code()
    ctl.verify_guards()
    ctl.trusted(ctl.BASE, directory=True)
    routes = ctl.CONFIG / 'worker-routes.json'
    ctl.trusted(routes)
    initial = routes.read_bytes()
    data = worker.read(routes)
    worker.route(ctl.ROOT, data['releases'], None)
    proof = json.loads((STATE / 'preserving-backup-verification.json').read_bytes())['identity']

    class Release(ctl.Promotion):
        stopped_at = None
        started_candidate = False

        def preserving_backup(self):
            report('backup')
            super().preserving_backup()
            verify_backup(proof)
            report('restored', restored=True)

        def idle(self):
            super().idle()
            quiescent(ctl)

        def stop(self, *, recovering=False):
            if not recovering:
                report('stopping')
                self.stopped_at = time.monotonic()
            super().stop(recovering=recovering)

        def restart(self, target):
            # Only the last single-embed release needs conversion. Its successor reads current cards.
            if target == old == '43790f612733223be37c2415e4a03ad65e7ea759' and (rollback or self.started_candidate):
                report('legacy_cards')
                try:
                    panels(folder, 'legacy')
                except (subprocess.SubprocessError, RuntimeError):
                    report('legacy_readback_failed', cards=False)
            elif target == old and old == 'c11088227bb60ee44c264df47cfe38feecbfe825' and (rollback or self.started_candidate):
                try:
                    panels(folder, 'previous')
                except (subprocess.SubprocessError, RuntimeError):
                    report('incident_readback_failed', cards=False)
            elif target == old == '5c732548191b8868cdf4bc542c7bbba912d8190e' and (rollback or self.started_candidate):
                try:
                    panels(folder, 'retire')
                except (subprocess.SubprocessError, RuntimeError):
                    report('panel_retirement_failed', cards=False)
            self.started_candidate |= target == new
            super().restart(target)
            report('ready', downtime_ms=round(1000 * (time.monotonic() - self.stopped_at)))

    with ctl.lock(ctl.BASE / 'controller.lock') as fd:
        manage.live(start)
        active = manage.read(manage.ACTIVE)
        manage.receipt(active)
        need(active['current'] == start and not manage.TX.exists() and not (ctl.BASE / 'building.json').exists()
             and not any(manage.read(p).get('status') == 'in_progress' for p in ctl.BASE.glob('*/transaction.json')),
             'transaction')
        job = Release(old, new, bundle, ctl.digest(bundle), fd)
        job.watch = ctl.watch_identity(verify_archive=True)
        need(job.watch and ctl.prop(ctl.PAIR[0], 'User') == 'discordbot'
             and str(HOME / 'worker_release.py') in ctl.prop(ctl.PAIR[0], 'ExecStart')
             and shutil.disk_usage(ctl.ROOT).free > 10 * 1024**3 and os.statvfs(ctl.ROOT).f_favail > 4096,
             'baseline')
        manage.idle()
        job.idle()
        quiescent(ctl)
        service(['/usr/bin/python3', '-IB', '-c',
                 "import sqlite3;db=sqlite3.connect('file:/var/lib/discordbot/data/bot_database.db?mode=ro',uri=True);"
                 "assert db.execute(\"SELECT count(*) FROM v2_migrations WHERE state='applied'\").fetchone()==(5,);"
                 "assert not any(db.execute('SELECT 1 FROM '+t+' LIMIT 1').fetchone() for t in "
                 "('watch_sessions','watch_playlists','v2_watch_intents WHERE closed=0 OR cleaned=0'));db.close()"])
        if not rollback:
            report('check_panels')
            baseline = panels(folder, 'before')
            need(not job.stage.exists() and not (ctl.BASE / 'worker' / new).exists(), 'candidate_exists')
            report('operators')
            with ctl.lock(ctl.OPLOCK):
                install(ctl, folder, pins)
            report('register')
            listing = worker.inventory(folder / 'arm')
            need(worker.fingerprint(listing) == spec['payload'], 'payload')
            review = ctl.BASE / 'worker' / new
            ctl.trusted(review.parent, directory=True)
            manage.mkdir(review)
            arm = review / 'arm'
            manage.mkdir(arm)
            manage.mkdir(arm / 'CardFonts')
            for name in listing:
                ctl.atomic(arm / name, (folder / 'arm' / name).read_bytes(),
                           mode=0o550 if name == worker.BINARY else 0o440, gid=manage.GID)
            need(worker.inventory(arm) == listing, 'copy')
            relay = manage.read(ctl.WATCH / 'active.json')
            approval = dict(source=spec['source'], previous=old, approved=new, payload=spec['payload'],
                            files={}, watch=job.watch[0], fallback=relay['previous']['release'])
            ctl.atomic(review / 'approved.json', json.dumps(approval).encode(), mode=0o440, gid=manage.GID)
            report('prepare')
            job.stage.mkdir(mode=0o755)
            job.stage.chmod(0o755)
            # The installed controller uses 022 when it invokes the native worker.
            job.prepare()
            report('compatibility')
            release = manage.INSTALL / rid
            manage.Sealed(ctl.ROOT).validate(rid)
            manifest = ctl.digest(release / 'manifest.json')
            need(worker.inventory(release / 'app/worker') == listing and
                 manage.read(job.stage / 'native-verified.json')['manifest'] == manifest, 'native')
            service([release / 'app/worker' / worker.BINARY, '--check-production-db'])
            data['releases'][rid] = dict(runtime='csharp', manifest=manifest)
            encoded = (json.dumps(data, sort_keys=True) + '\n').encode()
            need(routes.read_bytes() == initial and len(encoded) <= 4096, 'routes')
            meta = routes.stat()
            ctl.atomic(routes, encoded, mode=stat.S_IMODE(meta.st_mode), gid=meta.st_gid)
            worker.route(ctl.ROOT, worker.read(routes)['releases'], None)
        report('apply')
        quiescent(ctl)
        try:
            job.apply(rollback=rollback)
        except BaseException:
            if job.transaction().get('status') == 'recovered':
                manage.live(start)
                manage.idle()
                report('recovered', recovered=True)
            raise
        report('audit')
        manage.live(end)
        manage.idle()
        worker.route(ctl.ROOT, worker.read(routes)['releases'], None)
        receipt = manage.read(manage.ACTIVE)
        manage.receipt(receipt)
        need(receipt['current'] == end and receipt['previous'] == start and
             {p.name for p in manage.INSTALL.iterdir()} == {ctl.identity(end)} and not manage.TX.exists()
             and job.transaction()['status'] == 'settled', 'final_receipt')
        if not rollback:
            report('readback', deployed=True)
            time.sleep(12)
            current = panels(folder, 'after')
            # A real event can change either during promotion. Report the comparison for review.
            if baseline and current:
                report('readback', codex_history=baseline[0] == current[0], codex_schedule=baseline[1] == current[1])
        need(ctl.prop('discordbot-panel-status.timer', 'ActiveState') == 'active'
             and ctl.prop('discordbot-backup-retry.timer', 'ActiveState') == 'active', 'timers')
        report('complete', deployed=True, done=True, success=True)

def submit(stage, expected):
    """Called by the hash-bound sudo loader. Never execute the writable upload."""
    uid = int(os.environ['SUDO_UID'])
    need(os.geteuid() == 0 and uid > 0 and re.fullmatch(r'/tmp/discordbot-upload\.[a-zA-Z0-9]{10}', stage), 'stage')
    os.umask(0o077)

    def uploaded(name, limit, digest):
        need(re.fullmatch(r'(arm/(CardFonts/)?)?[A-Za-z0-9_-][A-Za-z0-9_.-]*', name), 'member')
        os.seteuid(uid)
        try:
            path = Path(stage) / name
            need(path.resolve(strict=True) == path, 'upload_path')
            with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), 'rb') as f:
                info = os.fstat(f.fileno())
                need(stat.S_ISREG(info.st_mode) and info.st_uid == uid and 0 < info.st_size <= limit, 'upload')
                raw = f.read(limit + 1)
                need(len(raw) == info.st_size and sha(raw) == digest, 'upload_hash')
                return raw
        finally:
            os.seteuid(0)

    raw = uploaded('job.json', 131072, expected)
    spec = json.loads(raw)
    job = spec['job']
    need(re.fullmatch('[a-f0-9]{32}', job), 'job')
    work = Path('/var/lib') / ('discordbot-promotion-' + job)
    work.mkdir()
    (work / 'arm/CardFonts').mkdir(parents=True)
    (work / 'job.json').write_bytes(raw)
    for name, (size, digest) in spec['files'].items():
        need(size <= 134217728, 'size')
        (work / name).write_bytes(uploaded(name, size, digest))
    status = Path('/run') / work.name
    status.mkdir()
    status.chmod(0o711)
    subprocess.run(['/usr/bin/systemd-run', '--no-ask-password', '--quiet', '--collect', '--unit=' + work.name,
                    '-p', 'Type=exec', '-p', 'Restart=no', '-p', 'RuntimeMaxSec=9000', '-p', 'TimeoutStopSec=180',
                    '-p', 'UMask=0022', '-p', 'StandardOutput=null', '-p', 'StandardError=null',
                    '/usr/bin/python3', '-IB', str(work / 'worker_transaction.py')], check=True)


def run():
    folder = Path(__file__).parent
    spec = json.loads((folder / 'job.json').read_bytes())
    job = spec['job']
    need(sys.flags.isolated and os.geteuid() == 0 and re.fullmatch('[a-f0-9]{32}', job) and
         folder == Path('/var/lib') / ('discordbot-promotion-' + job), 'context')
    status = Path('/run') / folder.name
    info = dict(job=job, done=False, success=False, approved=spec['approved'])

    def report(stage, **fields):
        info.update(stage=stage, **fields)
        tmp = status / 'pending'
        tmp.write_text(json.dumps(info))
        tmp.chmod(0o644)
        tmp.replace(status / 'receipt.json')

    def interrupt(*_):
        raise InterruptedError()

    signal.signal(signal.SIGTERM, interrupt)
    report('preflight')
    try:
        promote(folder, spec, report)
    except BaseException as exc:
        reason = str(exc) if isinstance(exc, RuntimeError) and re.fullmatch('[a-z0-9_]{1,64}', str(exc)) else type(exc).__name__
        frames = traceback.extract_tb(exc.__traceback__)
        report(info['stage'], done=True, reason=reason, line=frames[-1].lineno,
               caller=frames[-2].lineno if len(frames) > 1 else 0)
        raise
    else:
        shutil.rmtree(folder)


if __name__ == '__main__':
    run()
