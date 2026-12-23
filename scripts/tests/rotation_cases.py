"""No production settings or transport. Only pytest's temporary directories."""
import copy
import json
import shutil
from unittest.mock import AsyncMock

import pytest
from pathlib import Path
from unittest.mock import patch
import rotation as r
from backup import failure_code
from discordbot.operations.adapters import git_backup
from discordbot.operations.adapters.filesystem import ExclusiveLock, digest, read_json
from discordbot.operations.adapters.retention_policy import RetentionMode
from discordbot.platform.errors import ConflictError
from test_git_backup import store, pair
from test_recovery import backup

RELEASE = "r-0123456789abcdef-0123456789abcdef"
MODE = RetentionMode.PRESERVE


def snapshot(folder):
    return {p.name: digest(p) for p in folder.iterdir() if p.is_file()}


async def seed(item, n):
    # Distinct metadata, same encrypted synthetic SQLite image.
    item.retention_mode = MODE
    root = item.root
    (root / "remote-work").mkdir()
    first = await item.create(RELEASE)
    record = read_json(root / (first + ".json"))
    for i in range(1, n):
        key = f"20260917T000000000000-{i:032x}"
        shutil.copyfile(root / (first + ".enc"), root / (key + ".enc"))
        (root / (key + ".json")).write_text(json.dumps(dict(record, identity=key)))


@pytest.mark.asyncio
@pytest.mark.parametrize("entries", [63, 64, 65])
async def test_capacity(backup, tmp_path, entries):
    await seed(backup, entries // 2 - 1)
    if entries % 2:
        (backup.root / ("20261001T120000000000-" + "a"*32 + ".enc")).touch()
    (tmp_path / "operations.lock").touch()
    assert len(list(backup.root.iterdir())) == entries
    before, audit = snapshot(backup.root), snapshot(tmp_path / "audit")
    if entries == 63:
        await backup.create(RELEASE)
        assert len(list(backup.root.iterdir())) == 65
        after = snapshot(backup.root)
        assert all(after[k] == v for k, v in before.items() if k != "latest.json")
    else:
        with pytest.raises(ConflictError) as exc:
            await backup.create(RELEASE)
        assert failure_code(exc.value) == "ConflictError/local_capacity"
        assert snapshot(backup.root) == before and snapshot(tmp_path / "audit") == audit


@pytest.mark.asyncio
async def test_interrupted_publish(backup, tmp_path):
    await seed(backup, 1)
    previous = snapshot(backup.root)
    backup.remote = AsyncMock(retention_mode=MODE)
    backup.remote.publish.side_effect = OSError("synthetic interruption")
    with pytest.raises(OSError):
        await backup.create(RELEASE)
    after = snapshot(backup.root)
    assert previous.items() <= after.items() and len(after) == len(previous) + 2
    assert any(read_json(p)["result"] == "failed" for p in (tmp_path / "audit").iterdir())


def test_lock(tmp_path):
    lock = tmp_path / "operations.lock"
    with ExclusiveLock(lock).acquire():
        with pytest.raises(ConflictError) as exc, ExclusiveLock(lock).acquire():
            pytest.fail("second acquisition allowed")
        assert failure_code(exc.value) == "ConflictError/operation_lock"
    assert failure_code(ConflictError("synthetic identifier")) == "ConflictError/unknown"


def test_remote_conflict(store, tmp_path):
    git, _ = store
    git.retention_mode = MODE
    original = pair(tmp_path)
    git.publish(*original)
    with pytest.raises(ConflictError) as exc:
        git.publish(*pair(tmp_path))
    assert failure_code(exc.value) == "ConflictError/remote_identity"


def test_remote_capacity(store, tmp_path, monkeypatch):
    git, _ = store
    git.retention_mode = MODE
    assert git_backup.MAX_TREE == 4096
    git.publish(*pair(tmp_path))
    monkeypatch.setattr(git_backup, "MAX_TREE", 2)
    git.transport.calls.clear()
    with pytest.raises(ConflictError) as exc:
        git.publish(*pair(tmp_path, 2))
    assert failure_code(exc.value) == "ConflictError/remote_capacity"
    assert not any(args[0] == "push" for args in git.transport.calls)


def test_remote_readback(store, tmp_path, monkeypatch):
    git, previous = store
    git.retention_mode = MODE
    fetch = git.fetch

    def stale_readback(folder):
        observed = fetch(folder)
        return previous if git.transport.pushed else observed

    monkeypatch.setattr(git, "fetch", stale_readback)
    with pytest.raises(ConflictError) as exc:
        git.publish(*pair(tmp_path))
    assert failure_code(exc.value) == "ConflictError/remote_readback"
    assert sum(args[0] == "push" for args in git.transport.calls) == 1


@pytest.mark.asyncio
async def test_separate_archive_and_download(backup, store, tmp_path):
    git, _ = store
    git.retention_mode = MODE
    await seed(backup, 31)
    root = backup.root
    previous = snapshot(root)
    archive = tmp_path / "archive"
    archive.mkdir()
    latest = read_json(root / "latest.json")["identity"]
    # Synthetic drill only. Reserve two future runs in this fixture.
    for enc in sorted(root.glob("*.enc"))[:2]:
        assert enc.stem != latest
        for p in (enc, enc.with_suffix(".json")):
            dst = archive / p.name
            shutil.copyfile(p, dst)
            assert digest(dst) == previous[p.name]
            p.unlink()

    class FileOnly:
        retention_mode = MODE

        async def publish(self, *args):
            git.publish(*args)

    backup.remote = FileOnly()
    for _ in range(2):
        identity = await backup.create(RELEASE)
        assert read_json(root / "latest.json")["identity"] == identity
        isolated = copy.copy(backup)
        isolated.root = tmp_path / ("download-" + identity)
        git.download(identity, isolated.root)
        assert digest(isolated.root / (identity + ".enc")) == digest(root / (identity + ".enc"))
        assert await isolated.restore(tmp_path / (identity + ".db"), RELEASE, candidates=(identity,)) == identity
    merged = snapshot(root) | snapshot(archive)
    assert all(merged[k] == v for k, v in previous.items() if k != "latest.json")
    assert len(list(root.iterdir())) == 64


def proof(i):
    return dict(identity=i, verified=True, remote_restored=True, local_prior_preserved=True)


def test_full_schedule():
    all_ids = []
    local = []
    remote = []
    from datetime import date,timedelta
    for d in range(1, 41):
        for n in range(4):
            key = f'{date(2026,10,1)+timedelta(days=d-1):%Y%m%d}T{n:012}-{d*4+n:032x}'
            all_ids.append(key)
            local.append(key)
            remote.append(key)
            if len(local)>1:
                a,b = r.select(local,remote)
                local = [k for k in local if k not in a]
                remote = [k for k in remote if k not in b]
                assert local == all_ids[-24:] and len(remote)<=119
                assert len(set(k[:8] for k in remote)) == min(30,d)
                assert set(local) <= set(remote)
    assert 90 < len(remote) <= 119


@pytest.mark.asyncio
async def test_preflight(backup, tmp_path):
    await seed(backup,30)
    root = backup.root
    i = json.loads((root/'latest.json').read_bytes())['identity']
    assert len(r.precheck(root,proof(i)))==30
    with pytest.raises(r.Blocked,match='restore_unverified'):
        r.precheck(root,proof('old'))
    with patch.object(r.shutil,'disk_usage') as usage:
        usage.return_value.free=100
        with pytest.raises(r.Blocked,match='space_reserve'):
            r.precheck(root,proof(i))
    j = await backup.create(RELEASE)
    with pytest.raises(r.Blocked,match='local_capacity'):
        r.precheck(root,proof(j))
    p = root/(j+'.enc')
    p.write_bytes(b'bad')
    with pytest.raises(r.Blocked,match='local_integrity'):
        r.inventory(root)
    p.unlink()
    with pytest.raises(r.Blocked,match='incomplete_pair'):
        r.inventory(root)


@pytest.mark.asyncio
async def test_transaction(backup,tmp_path):
    await seed(backup,4)
    root = backup.root
    before = snapshot(root)
    rename = Path.rename
    def interrupt(p,q):
        if p.suffix=='.json' and q.parent.name=='rotation.pending':
            raise OSError('injected staging failure')
        return rename(p,q)
    first = r.inventory(root)[-1:]
    with patch.object(Path,'rename',interrupt),pytest.raises(OSError):
        r.prune_local(root,first)
    assert before == snapshot(root)
    (r.workspace(root)/'rotation.pending').mkdir()
    with pytest.raises(r.Blocked,match='pending_transaction'):
        r.inventory(root)


@pytest.mark.asyncio
async def test_end_to_end(backup,store,tmp_path):
    git, _ = store
    git.retention_mode = backup.retention_mode = RetentionMode.PRESERVE
    class Transport:
        retention_mode = RetentionMode.PRESERVE
        async def publish(self,*args):
            git.publish(*args)
    backup.remote = Transport()
    root = backup.root
    (root/'remote-work').mkdir()
    log = []
    usage = {}
    def execute(token=None):
        return r.rotate(root,git,i,marker,previous,token,policy=(2,3,1),log=log.append,usage=usage)
    lock = tmp_path/'operations.lock'
    with ExclusiveLock(lock).acquire():
        with pytest.raises(ConflictError),ExclusiveLock(lock).acquire():
            pytest.fail('overlap')
        previous = []
        for n in range(5):
            if previous:
                assert r.precheck(root,marker)==previous
            i = await backup.create(RELEASE)
            isolated = copy.copy(backup)
            isolated.root = tmp_path/('restore-'+i)
            git.download(i,isolated.root)
            assert await isolated.restore(tmp_path/(i+'.db'),RELEASE,candidates=(i,))==i
            marker = proof(i)
            if previous:
                before = snapshot(root)
                marker['remote_restored']=False
                with pytest.raises(r.Blocked,match='restore_unverified'):
                    execute()
                marker['remote_restored']=True
                plan,token = execute()
                assert usage['remote'] == min(n+1, 4)
                preview = usage.copy()
                assert len(plan['local'])==int(n>=2)
                assert len(plan['remote'])==int(n>=3)
                with pytest.raises(r.Blocked,match='approval_stale'):
                    execute('wrong')
                assert snapshot(root)==before
                if n==3:
                    git.transport.reject_push=True
                    pushes=sum(c[0]=='push' for c in git.transport.calls)
                    with pytest.raises(Exception):
                        execute(token)
                    assert sum(c[0]=='push' for c in git.transport.calls)==pushes+1
                    assert log[-1].startswith('rotation remote_rotate ')
                    assert snapshot(root)==before
                    assert usage == preview
                    git.transport.reject_push=False
                if n == 4:
                    with patch.object(r, 'POLICY', (2,3,1)):
                        execute(r.POLICY)
                else:
                    execute(token)
                assert r.inventory(root)==[i,previous[0]]
                if n>=2:
                    with pytest.raises(r.Blocked,match='unexpected_delta'):
                        execute(token)
            previous = r.inventory(root)
    with r.TemporaryDirectory(dir=git.workspace) as t:
        repo = Path(t)
        tip = git.fetch(repo)
        paths = git.tree(repo,tip)
        assert len(paths)==6
        assert usage == dict(remote=3, remote_bytes=sum(
            len(git.command(repo,'show',tip+':'+name)) for name in paths))
        assert git.command(repo,'show',tip+':legacy-evidence.txt')==b'retained legacy evidence'
    alternate = previous[1]
    isolated.root = tmp_path/'alt'
    git.download(alternate,isolated.root)
    assert await isolated.restore(tmp_path/'alt.db',RELEASE,candidates=(alternate,))==alternate


@pytest.mark.parametrize('reason, waits', [
    ('worker state changed during snapshot', [300, 900, 0]),
    ('another operation owns the lock', [0]), ('private error', [0])])
def test_snapshot_failure_does_not_publish(tmp_path, monkeypatch, reason, waits):
    from types import SimpleNamespace
    import retry
    (tmp_path / 'remote-work').mkdir()
    journal = retry.Journal(tmp_path)
    now = 1798000000
    monkeypatch.setattr(r, 'marker', lambda _: {'identity': 'prior'})
    monkeypatch.setattr(r, 'precheck', lambda *_: ['prior'])
    monkeypatch.setattr(r, 'sha', lambda _: 'hash')
    monkeypatch.setattr(retry, 'remote_view', lambda *_: ('head', ['prior']))
    create = AsyncMock(side_effect=ConflictError(reason))
    monkeypatch.setattr(retry, 'create', create)
    store = AsyncMock()
    for attempt, wait in enumerate(waits):
        with pytest.raises(ConflictError):
            retry.run(SimpleNamespace(backups=tmp_path, state=tmp_path, backup_remote=None),
                      None, RELEASE, None, None, failure_code, r.POLICY,
                      mode='retry' if attempt else '', journal=journal, clock=lambda: now,
                      make_store=lambda _: store)
        report = read_json(journal.status)
        assert report['attempt'] == attempt and report['phase'] == 'snapshot'
        assert 'private' not in report['reason']
        assert report['status'] == ('waiting' if wait else 'failed')
        assert report['due'] == (now + wait if wait else 0)
        now += wait
    assert journal.load() is None
    assert create.call_count == len(waits)
    store.publish.assert_not_called()


def test_retry_bounds_and_reconciliation(tmp_path):
    from retry import plan, run_due
    lock = ExclusiveLock(tmp_path / "retry.lock")
    code = failure_code(ConflictError("worker state changed during snapshot"))
    assert code == "ConflictError/worker_state_changed"
    assert plan(0, 0, code, "snapshot").due == 300
    assert plan(0, 1, code, "snapshot").due == 900
    assert plan(0, 2, code, "snapshot") is None
    assert plan(0, 0, code, "snapshot", identity="written") is None
    assert plan(0, 0, code, "publish") is None
    assert plan(0, 0, "ConflictError/unknown", "snapshot") is None
    assert plan(0, 0, "sqlite/busy", "snapshot").due == 300
    assert plan(301, 1, "sqlite/locked", "snapshot").due == 1201
    assert plan(1201, 2, "sqlite/busy", "snapshot") is None
    for code in ("filesystem/permission", "filesystem/full", "sqlite/full", "DataIntegrityError", "unknown"):
        assert plan(0, 0, code, "snapshot") is None
    for state in ("unknown", "diverged", "mismatch"):
        assert plan(0, 0, "network/timeout", "publish", identity="same", reconcile=lambda _: state) is None
    absent = lambda _: "absent_unchanged_head"
    item = plan(0, 0, "network/timeout", "publish", identity="same", reconcile=absent)
    assert item.action == "publish"
    opts = dict(clock=lambda: 300, lock=lock, still_current=lambda _: True,
                reconcile=absent, execute=lambda *args: args, deadline=480)
    assert run_due(item, **opts) == ("publish", "same", 480)
    assert run_due(item, **(opts | dict(reconcile=lambda _: "identical"))) == ("verify", "same", 480)
    for change in (dict(deadline=300), dict(clock=lambda: 299), dict(still_current=lambda _: False),
                   dict(reconcile=lambda _: "unknown")):
        assert run_due(item, **(opts | change)) is None
    with lock.acquire(), pytest.raises(ConflictError):
        run_due(item, **opts)


@pytest.mark.asyncio
async def test_backup_wait_and_error_codes(backup):
    import errno
    import sqlite3
    import asyncio
    import time
    from contextlib import closing
    from discordbot.storage.adapters.execution import connect, WorkControl
    from discordbot.storage.ports.contracts import DatabaseRequest
    from discordbot.platform.errors import DatabaseUnavailableError
    path = backup.database.config.path
    with closing(sqlite3.connect(path, isolation_level=None)) as writer:
        assert writer.execute("PRAGMA journal_mode=DELETE").fetchone() == ("delete",)
        with closing(connect(path, WorkControl(DatabaseRequest.within(0.2)), writable=False)) as reader:
            assert 0 < reader.execute("PRAGMA busy_timeout").fetchone()[0] <= 200
        writer.execute("BEGIN EXCLUSIVE")
        with pytest.raises(sqlite3.OperationalError) as old:
            connect(path, WorkControl(DatabaseRequest.within(2)), writable=False, busy_seconds=0.1)
        assert old.value.sqlite_errorcode == sqlite3.SQLITE_BUSY
        asyncio.get_running_loop().call_later(0.35, writer.rollback)
        assert await backup.create(RELEASE)
        writer.execute("BEGIN EXCLUSIVE")
        start = time.monotonic()
        with pytest.raises(DatabaseUnavailableError) as busy:
            await backup.create(RELEASE)
        assert failure_code(busy.value) == "sqlite/busy"
        assert 0.9 < time.monotonic() - start < 3
        writer.rollback()
    for number, tag in [(errno.EACCES, "permission"), (errno.ENOSPC, "full")]:
        with patch("discordbot.storage.adapters.files.tempfile.mkstemp", side_effect=OSError(number, "private")):
            with pytest.raises(DatabaseUnavailableError) as exc:
                await backup.create(RELEASE)
        assert failure_code(exc.value) == "filesystem/" + tag



@pytest.mark.asyncio
async def test_calendar_restart_and_pressure(backup,tmp_path):
    root = backup.root
    await seed(backup, 5)
    before = snapshot(root)
    ids = r.inventory(root)
    pending = r.workspace(root)/'rotation.pending'
    pending.mkdir()
    files = {ids[-1]+s:r.sha(root/(ids[-1]+s)) for s in ('.enc','.json')}
    r.write(pending/'plan',files)
    n = next(iter(files))
    (root/n).rename(pending/n)
    r.settle(root)
    assert before == snapshot(root)
    pending.mkdir()
    r.write(pending/'plan',files)
    for n in files:
        (root/n).rename(pending/n)
    r.write(pending/'committed',True)
    (pending/n).unlink()
    r.settle(root)
    assert r.inventory(root)==ids[:-1]
    folder = r.private_dir(r.workspace(root)/'held')
    stage = r.private_dir(folder/(ids[1]+'.moving'))
    (root/(ids[1]+'.enc')).rename(stage/(ids[1]+'.enc'))
    r.settle(root)
    assert r.inventory(root)==[ids[0],ids[2],ids[3]]
    assert (folder/ids[1]/(ids[1]+'.json')).exists()


def test_kst_calendar_and_protection():
    from retry import KST, slot, calendar_plan
    from datetime import datetime, timezone
    def ts(day):
        return datetime.fromisoformat(day).replace(tzinfo=KST)
    def identity(day):
        return ts(day).astimezone(timezone.utc).strftime('%Y%m%dT%H%M%S%f-')+'a'*32
    now = ts('2027-01-03T04:00').timestamp()
    assert slot(now-1,True)==now-86400 and slot(now,True)==now
    rows = list(map(identity,['2026-06-30','2026-07-01','2026-07-31T23:59',
          '2026-08-31','2026-09-30','2026-10-31','2026-11-30','2026-12-04',
          '2026-12-05','2026-12-27','2026-12-28','2026-12-31','2027-01-03']))
    plan = calendar_plan(rows,rows,rows,{rows[0]},now)
    assert len(plan['monthly'])==6 and rows[2] in plan['monthly']
    assert plan['remote']==[rows[1],rows[7]]
    assert rows[9] in plan['local'] and rows[10] not in plan['local']
    assert rows[0] not in plan['local']
    assert calendar_plan(rows,rows,[],set(),now)['remote']==[]
