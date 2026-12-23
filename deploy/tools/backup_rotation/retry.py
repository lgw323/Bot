"""Persistent backup retry state and non-destructive calendar selection."""
from dataclasses import dataclass

DELAYS = (300, 900)
STATE_CHANGED = "ConflictError/worker_state_changed"


@dataclass(frozen=True)
class Retry:
    due: float
    attempt: int
    action: str
    identity: str | None


def plan(failed_at, attempt, code, phase, *, identity=None, reconcile=None):
    """Use absolute UTC seconds across restarts. Never repeat a write on an ambiguous result."""
    if attempt not in range(len(DELAYS)):
        return None
    if phase == "snapshot" and identity is None and code in {"sqlite/busy", "sqlite/locked", STATE_CHANGED}:
        action = "snapshot"
    elif phase == "publish" and identity and reconcile:
        # The reader must compare the expected parent and both blob IDs.
        remote = reconcile(identity)
        if remote == "identical":
            action = "verify"
        elif remote == "absent_unchanged_head" and code in {"network/timeout", "network/temporary"}:
            action = "publish"
        else:
            return None
    else:
        return None
    return Retry(failed_at + DELAYS[attempt], attempt + 1, action, identity)


def run_due(item, *, clock, lock, still_current, reconcile, execute, deadline):
    """One scheduled wakeup. Caller supplies a fresh bounded unit deadline.

    The worker runs inside the existing lock, never during the waiting interval.
    still_current rechecks slot, generation, pending work and local hashes.
    """
    if clock() < item.due or clock() >= deadline:
        return None
    with lock.acquire():
        if not still_current(item) or clock() >= deadline:
            return None
        action = item.action
        if item.identity:
            remote = reconcile(item.identity)
            if remote == "identical":
                action = "verify"
            elif remote != "absent_unchanged_head" or action != "publish":
                return None
        if clock() < deadline:
            return execute(action, item.identity, deadline)
    return None


# All callbacks run inside the existing operation lock. Only a new unit gets a new deadline.
import asyncio
from datetime import datetime, timedelta, timezone
from pathlib import Path
import os
import tempfile
import time

import rotation
from discordbot.operations.adapters.filesystem import atomic_json, read_json
from discordbot.operations.adapters.git_backup import GitBackupStore, GitTransport, PREFIX, checked_identity
from discordbot.operations.adapters.retention_policy import RetentionMode
from discordbot.platform.errors import ConflictError, DataIntegrityError
from discordbot.platform.executors import BoundedExecutor
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.ports.contracts import DatabaseConfig

KST = timezone(timedelta(hours=9))
HEALTH = Path('/var/lib/discordbot-backup-health')
PRESERVE = RetentionMode.PRESERVE


def point_time(identity):
    return datetime.strptime(checked_identity(identity)[:21], '%Y%m%dT%H%M%S%f').replace(tzinfo=timezone.utc)


def slot(now, daily):
    local = datetime.fromtimestamp(now, KST)
    if daily:
        return int((local - timedelta(hours=4)).replace(hour=4, minute=0, second=0, microsecond=0).timestamp())
    return int(local.replace(hour=12 if local.hour >= 12 else 0, minute=0, second=0, microsecond=0).timestamp())


def calendar_plan(local, remote, verified, protected, now):
    """Dry run only. Keep unverified evidence. Current month is a provisional representative."""
    today = datetime.fromtimestamp(now, KST).date()
    dates = {i: point_time(i).astimezone(KST).date() for i in set(local) | set(remote)}
    monthly = {}
    for i in sorted(set(remote) & set(verified)):
        date = dates[i]
        age = (today.year - date.year) * 12 + today.month - date.month
        if 0 <= age <= 6:
            monthly[age] = i
    keep = set(protected) | (set(dates) - set(verified))
    def expired(items, days, extra):
        return sorted(i for i in set(items) - keep - set(extra) if (today - dates[i]).days >= days)
    return dict(local=expired(local, 7, ()), remote=expired(remote, 30, monthly.values()),
                monthly=[monthly[n] for n in sorted(monthly) if n])


class Journal:
    def __init__(self, health=HEALTH):
        self.ticket = health / 'pending.json'
        self.status = health / 'summary.json'

    def load(self):
        if not os.path.lexists(self.ticket):
            return None
        return read_json(self.ticket, 32768, reject_duplicates=True)

    def ready(self, now):
        job = self.load()
        return bool(job and job['due'] and job['due'] <= now and 0 <= job['attempt'] < len(DELAYS))

    def save(self, job):
        atomic_json(self.ticket, job)

    def close(self):
        if self.ticket.exists():
            self.ticket.unlink()
            rotation.sync(self.ticket.parent)

    def report(self, job, status, error='', **fields):
        last = read_json(self.status) if self.status.exists() else {}
        last.update(status=status, reason=error, attempted=job['started'], attempt=job['attempt'],
                    due=job['due'], slot=job['slot'], daily=job['daily'],
                    phase=job.get('phase', 'snapshot'), **fields)
        atomic_json(self.status, last)
        os.chmod(self.status, 0o644)


class CheckedStore(GitBackupStore):
    expected = None

    def fetch(self, root):
        head = super().fetch(root)
        if self.expected and self.expected != head:
            raise ConflictError('remote head changed; publication requires reconciliation')
        self.expected = None
        return head


def store_for(remote):
    return CheckedStore(GitTransport(remote.key_file, remote.known_hosts_file), remote.workspace,
                        remote.destination, retention_mode=PRESERVE)


def remote_view(store, root, identity=None):
    with tempfile.TemporaryDirectory(dir=store.workspace) as tmp:
        repo = Path(tmp)
        head = store.fetch(repo)
        tree = store.tree(repo, head)
        ids = sorted(p[len(PREFIX):-4] for p in tree if p.endswith('.enc'))
        if identity in ids:
            data = store.read_pair(repo, tree, identity)
            if data != tuple(rotation.safe_file(root/(identity+s)).read_bytes() for s in ('.enc', '.json')):
                raise DataIntegrityError('remote pair mismatch')
        return head, ids


class Publisher:
    retention_mode = PRESERVE

    def __init__(self, job, journal, store):
        self.job, self.journal, self.store = job, journal, store

    async def publish(self, artifact, checksum, identity):
        self.job.update(identity=identity, checksum=checksum,
                        metadata=rotation.sha(artifact.with_suffix('.json')), phase='publish')
        self.journal.save(self.job)
        self.store.expected = self.job['head']
        self.store.publish(artifact, checksum, identity)
        self.job['phase'] = 'verify'
        self.journal.save(self.job)


async def create(settings, audit, release, publisher, archives):
    db = SqliteDatabase(DatabaseConfig(settings.database))
    executor = BoundedExecutor(workers=1, queue_capacity=2, name='operations-files')
    try:
        await db.start()
        return await archives(db, settings.backups, settings.secrets.db_key, settings.key_id,
                              executor, audit, remote=publisher, retention_mode=PRESERVE).create(release)
    finally:
        await db.stop()
        await executor.close(grace_seconds=95)


def reconcile(store, root, job):
    identity = checked_identity(job['identity'])
    if (rotation.sha(root/(identity+'.enc')) != job['checksum'] or
            rotation.sha(root/(identity+'.json')) != job['metadata']):
        raise DataIntegrityError('candidate changed')
    head, ids = remote_view(store, root, identity)
    if identity in ids and ids[-1] == identity:
        return 'identical'
    if identity not in ids and head == job['head'] and ids[-1] == job['prior'][0]:
        return 'absent_unchanged_head'
    raise ConflictError('remote head changed; publication requires reconciliation')


def run(settings, audit, release, verify, archives, classify, policy, *, mode='', daily=False,
        journal=None, clock=time.time, make_store=store_for):
    # Caller owns ExclusiveLock for the entire transaction, including the final proof.
    journal = journal or Journal()
    root = settings.backups
    marker = settings.state/'preserving-backup-verification.json'
    proof = rotation.marker(marker)
    now = clock()
    if policy == rotation.CALENDAR:
        rotation.settle(root)
    job = journal.load()
    if mode == 'retry' and job:
        daily = job['daily']
    period = slot(now, daily)
    if mode == 'retry' and not journal.ready(now):
        return
    finishing = bool(job and job.get('identity') == proof['identity'] and
                     job.get('phase') in ('verify','rotation'))
    if finishing and policy == rotation.CALENDAR and job['phase']=='rotation':
        # A previous process may have committed one or both retention transactions.
        # Reconcile the verified ID and the current tree, not an obsolete before-image.
        rotation.verify_marker(proof, rotation.inventory(root)[0])
        if period != job['slot'] and mode!='retry':
            journal.close()
            job = None
            finishing = False
        else:
            job['prior'] = rotation.inventory(root)[1:]
            job['hashes'] = {i+s:rotation.sha(root/(i+s)) for i in job['prior'] for s in ('.enc','.json')}
    if job and not finishing and proof['identity'] != job['prior'][0]:
        rotation.verify_marker(proof, rotation.inventory(root)[0])
        journal.close()
        job = None
        if mode == 'retry':
            return
    if mode == 'daily' and not job and not finishing and point_time(proof['identity']).timestamp() >= period:
        rotation.verify_marker(proof, rotation.inventory(root)[0])
        return
    if job and job['slot'] != period and not job.get('identity'):
        if mode == 'retry':
            journal.close()
            return
        job = None
    resume = bool(job and job.get('identity'))
    if resume and not job['due'] and not finishing:
        raise ConflictError('unresolved publication requires manual review')
    if job and mode == 'daily' and job['slot'] == period and not finishing:
        return
    if resume and job['slot'] != period and not finishing:
        job['due'] = 0
        journal.save(job)
        journal.report(job,'failed','expired_publication')
        raise ConflictError('expired publication requires reconciliation')
    if not resume and mode != 'retry':
        print('backup stage=preflight', flush=True)
        try:
            prior = rotation.precheck(root, proof)
        except Exception as exc:
            journal.report(dict(started=now, attempt=0, due=0, slot=period, daily=daily), 'failed',
                           'space_reserve' if str(exc) == 'space_reserve' else classify(exc))
            raise
        scheduled = os.environ.get('TRIGGER_UNIT') in ('discordbot-backup.timer','discordbot-backup-daily.timer')
        job = dict(slot=period, daily=daily, prior=prior, release=release, attempt=0, identity=None,
                   scheduled=scheduled,
                   hashes={i+s:rotation.sha(root/(i+s)) for i in prior for s in ('.enc','.json')})
    if job['release'] != release:
        raise ConflictError('release changed')
    if mode == 'retry':
        job['attempt'] += 1
    job.update(started=now, due=now+DELAYS[job['attempt']] if job['attempt'] < len(DELAYS) else 0)
    journal.save(job)
    journal.report(job, 'running')
    try:
        if os.path.lexists(rotation.workspace(root)/'rotation.pending'):
            raise ConflictError('rotation pending')
        for name, value in job['hashes'].items():
            if Path(name).name != name or rotation.sha(root/name) != value:
                raise DataIntegrityError('previous pair changed')
        prior = job['prior']
        if resume:
            identity = checked_identity(job['identity'])
            if ({p.name for p in root.iterdir()} != set(job['hashes']) |
                    {'latest.json','remote-work',identity+'.json',identity+'.enc'}):
                raise DataIntegrityError('candidate set changed')
            store = make_store(settings.backup_remote)
            state = reconcile(store, root, job)
            if state != 'identical':
                if job['phase'] != 'publish':
                    raise ConflictError('missing acknowledged publication')
                store.expected = job['head']
                store.publish(root/(identity+'.enc'), job['checksum'], identity)
        else:
            if rotation.precheck(root, proof) != prior:
                raise ConflictError('prior set changed')
            store = make_store(settings.backup_remote)
            job['phase'] = 'publish'
            head, ids = remote_view(store, root, prior[0])
            if not ids or ids[-1] != prior[0]:
                raise ConflictError('remote head changed; publication requires reconciliation')
            job.update(head=head, phase='snapshot')
            print('backup stage=create_publish', flush=True)
            identity = asyncio.run(create(settings, audit, release, Publisher(job, journal, store), archives))
        job.update(phase='verify')
        journal.save(job)
        if any(rotation.sha(root/n) != h for n,h in job['hashes'].items()):
            raise DataIntegrityError('prior file mismatch')
        print('backup stage=remote_restore', flush=True)
        asyncio.run(verify(settings, audit, release, identity))
        if resume:
            audit.write('backup', release, 'ok', 'verified')
            atomic_json(root/'latest.json', {'identity':identity})
        observed = clock()
        atomic_json(marker, dict(version=1, observed=datetime.fromtimestamp(observed, timezone.utc).isoformat(),
                                 verified=True, identity=identity, local_prior_preserved=True, remote_restored=True))
        job.update(phase='rotation')
        journal.save(job)
        print('backup stage=rotation', flush=True)
        usage = {}
        if policy == rotation.CALENDAR:
            usage = rotation.calendar_rotate(root, make_store(settings.backup_remote), identity,
                                             rotation.marker(marker), clock(), calendar_plan,
                                             regular=job.get('scheduled') is True)
        else:
            rotation.rotate(root, make_store(settings.backup_remote), identity, rotation.marker(marker),
                            prior, policy, usage=usage)
        job['due'] = 0
        finished = clock()
        journal.report(job, 'success', success=finished, data=point_time(identity).timestamp(),
                       verified=observed, local=len(list(root.glob('*.enc'))),
                       usage_observed=finished, **usage,
                       local_bytes=sum(p.stat().st_size for p in root.iterdir() if p.is_file()))
        journal.close()
    except Exception as exc:
        code = classify(exc)
        transient = (code in ('sqlite/busy', STATE_CHANGED) and job.get('phase') == 'snapshot'
                     and job.get('identity') is None or
                     code in ('network/temporary','network/timeout'))
        attempt = job['attempt']
        wait = DELAYS[attempt] if transient and attempt < len(DELAYS) else 0
        job['due'] = clock()+wait if wait else 0
        journal.save(job)
        journal.report(job, 'waiting' if wait else 'failed', code)
        if not wait and not job.get('identity'):
            journal.close()
        raise
