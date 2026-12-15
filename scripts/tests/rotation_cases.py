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
    def execute(token=None):
        return r.rotate(root,git,i,marker,previous,token,policy=(2,3,1),log=log.append)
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
        assert len(git.tree(repo,tip))==6
        assert git.command(repo,'show',tip+':legacy-evidence.txt')==b'retained legacy evidence'
    alternate = previous[1]
    isolated.root = tmp_path/'alt'
    git.download(alternate,isolated.root)
    assert await isolated.restore(tmp_path/'alt.db',RELEASE,candidates=(alternate,))==alternate
