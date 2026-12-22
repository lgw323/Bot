"""Approved 2026-12-14. Run under the existing ExclusiveLock."""
import hashlib
import json
import os
import shutil
from pathlib import Path
from tempfile import TemporaryDirectory

from discordbot.operations.adapters.git_backup import PREFIX, checked_identity
from discordbot.operations.adapters.retention_policy import RetentionMode


POLICY = (24, 90, 30)


def marker(p):
    return json.loads(safe_file(p).read_bytes())


class Blocked(RuntimeError):
    pass


def require(ok, code):
    if not ok:
        raise Blocked(code)


def safe_file(p):
    require(not p.is_symlink() and p.is_file() and p.stat().st_nlink == 1, 'unsafe_file')
    return p


def sha(p):
    with safe_file(p).open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def workspace(root):
    d = root/'remote-work'
    require(d.is_dir() and d.resolve() == d.absolute() and
            root.stat().st_dev == d.stat().st_dev, 'workspace')
    return d


def inventory(root):
    require(not os.path.lexists(workspace(root)/'rotation.pending'), 'pending_transaction')
    names = {p.name for p in root.iterdir()}
    ids = sorted([checked_identity(n[:-4]) for n in names if n.endswith('.enc')], reverse=True)
    require(ids and names == {'remote-work', 'latest.json'} |
            {i+s for i in ids for s in ('.enc','.json')}, 'incomplete_pair')
    latest = json.loads(safe_file(root/'latest.json').read_bytes())['identity']
    require(latest == ids[0], 'latest_mismatch')
    for i in ids:
        record = json.loads(safe_file(root/(i+'.json')).read_bytes())
        require(record['identity'] == i and record['schema'] == 5 and
                record['sha256'] == sha(root/(i+'.enc')), 'local_integrity')
    return ids


def precheck(root, proof):
    ids = inventory(root)
    verify_marker(proof, ids[0])
    require(len(ids)*2 + 4 <= 65, 'local_capacity')
    require(shutil.disk_usage(root).free >= 10 * 1024**3, 'space_reserve')
    if hasattr(os,'statvfs'):
        require(os.statvfs(root).f_favail > 4096, 'inode_reserve')
    return ids


def verify_marker(proof, newest):
    require(proof.get('identity') == newest and all(proof.get(k) is True for k in
            ('verified','remote_restored','local_prior_preserved')), 'restore_unverified')


def select(local, remote, local_n=24, remote_n=90, days=30):
    require(2 <= local_n <= 28 and local_n <= remote_n <= 120 and 1 <= days <= 30,
            'unsafe_policy')
    require(len(local) >= 2 and set(local) <= set(remote) and
            max(local) == max(remote), 'remote_divergence')
    ordered = sorted(remote, reverse=True)
    daily = {}
    for key in ordered:
        daily.setdefault(key[:8], key)
    keep = set(ordered[:remote_n]) | set(list(daily.values())[:days])
    keep_local = set(sorted(local, reverse=True)[:local_n])
    require(keep_local <= keep, 'remote_missing_alternative')
    return sorted(set(local)-keep_local), sorted(set(remote)-keep)


def sync(folder):
    if os.name == 'posix':
        fd = os.open(folder, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def write(p, value):
    with p.open('x') as f:
        json.dump(value, f, sort_keys=True)
        f.flush()
        os.fsync(f.fileno())
    sync(p.parent)


def prune_local(root, names):
    if not names:
        return
    pending = workspace(root)/'rotation.pending'
    files = {i+s:sha(root/(i+s)) for i in names for s in ('.enc','.json')}
    require(not os.path.lexists(pending), 'pending_transaction')
    with TemporaryDirectory(dir=pending.parent) as tmp:
        stage = private_dir(Path(tmp)/'staging')
        write(stage/'plan',files)
        stage.rename(pending)
        sync(pending.parent)
    # Under the writer lock, stage the whole batch. Only unlink after durable commit.
    try:
        for n in files:
            (root/n).rename(pending/n)
        sync(root)
        sync(pending)
        require(all(sha(pending/n)==h for n,h in files.items()), 'stage_changed')
    except BaseException:
        for n,h in files.items():
            a,b = root/n,pending/n
            require(os.path.lexists(a) != os.path.lexists(b), 'ambiguous_stage')
            require(sha(a if a.exists() else b)==h, 'stage_changed')
            if b.exists():
                b.rename(a)
        sync(root)
        sync(pending)
        (pending/'plan').unlink()
        pending.rmdir()
        sync(pending.parent)
        raise
    from discordbot.operations.adapters.filesystem import atomic_json
    atomic_json(pending/'committed', True)
    recover_batch(root)


def prune_remote(store, repo, head, tree, expired):
    if not expired:
        return
    keep = dict(tree)
    store.command(repo, 'read-tree', head)
    for i in expired:
        for suffix in ('.enc','.json'):
            name = PREFIX+i+suffix
            del keep[name]
            row = '0 '+'0'*40+'\t'+name+'\n'
            store.command(repo,'update-index','--index-info',data=row.encode('ascii'))
    tree_id = store.oid(repo,'write-tree')
    require(store.tree(repo,tree_id) == keep, 'proposed_tree')
    commit = store.oid(repo,'commit-tree',tree_id,'-p',head,data=b'backup: rotate verified points\n')
    store.command(repo,'push','--porcelain',store.destination.repository,
                  commit+':'+store.destination.ref)
    with TemporaryDirectory(dir=store.workspace) as tmp:
        check = Path(tmp)
        require(store.fetch(check) == commit and store.tree(check,commit) == keep, 'remote_readback')


def rotate(root, store, newest, proof, previous, approval=None, *, policy=POLICY, log=print, usage=None):
    """Approval is either the externally approved plan digest or a fixed, reviewed schedule."""
    stage = 'proof'
    try:
        require(store.retention_mode is RetentionMode.PRESERVE, 'mode')
        verify_marker(proof, newest)
        local = inventory(root)
        require(local == [newest]+previous and newest not in previous, 'unexpected_delta')
        stage = 'remote_compare'
        with TemporaryDirectory(dir=store.workspace) as tmp:
            repo = Path(tmp)
            head = store.fetch(repo)
            tree = store.tree(repo,head)
            remote = {p[len(PREFIX):-4] for p in tree if p.endswith('.enc')}
            drop, expire = select(local, remote, *policy)
            # Count only complete pairs in this verified tree. Keep the approval digest unchanged.
            sizes = {}
            for i in remote:
                enc, meta = store.read_pair(repo,tree,i)
                sizes[i] = len(enc) + len(meta)
                if i in local:
                    require(enc == (root/(i+'.enc')).read_bytes() and
                            meta == (root/(i+'.json')).read_bytes(), 'remote_mismatch')
            plan = dict(head=head, newest=newest, local=drop, remote=expire, policy=policy)
            token = hashlib.sha256(json.dumps(plan,sort_keys=True).encode()).hexdigest()
            if approval is None:
                if usage is not None:
                    usage.update(remote=len(sizes), remote_bytes=sum(sizes.values()))
                log('rotation plan_only local=%d remote=%d' % (len(drop),len(expire)))
                return plan, token
            scheduled = approval == POLICY and policy == POLICY
            if scheduled:
                require(len(drop) <= 1 and len(expire) <= 2, 'manual_review_batch')
            else:
                require(token == approval, 'approval_stale')
            stage = 'remote_rotate'
            prune_remote(store,repo,head,tree,expire)
            stage = 'local_rotate'
            prune_local(root,drop)
            require(inventory(root) == [i for i in local if i not in drop], 'local_readback')
            if usage is not None:
                retained = remote.difference(expire)
                usage.update(remote=len(retained), remote_bytes=sum(sizes[i] for i in retained))
            log('rotation verified local=%d remote=%d retained_local=%d retained_remote=%d' %
                (len(drop),len(expire),len(local)-len(drop),len(remote)-len(expire)))
            return plan, token
    except Exception as exc:
        log('rotation '+stage+' '+(str(exc) if type(exc) is Blocked else type(exc).__name__))
        raise


# KST calendar mode. Only verified ID/content pairs may expire.
CALENDAR = 'kst-7-30-6-v1'


def private_dir(path):
    path.mkdir(mode=0o700, exist_ok=True)
    require(path.resolve() == path.absolute() and path.is_dir(), 'unsafe_directory')
    return path


def recover_batch(root):
    '''Roll back incomplete staging or finish a durably committed batch.'''
    pending = workspace(root)/'rotation.pending'
    if not os.path.lexists(pending):
        return
    require(pending.resolve() == pending.absolute() and pending.is_dir(), 'pending_path')
    plan = pending/'plan'
    if not plan.exists():
        require(not any(pending.iterdir()), 'missing_plan')
    else:
        entries = json.loads(safe_file(plan).read_bytes())
        committed = pending/'committed'
        done = committed.exists() and json.loads(safe_file(committed).read_bytes()) is True
        for n, h in entries.items():
            require(n.endswith(('.enc','.json')) and Path(n).name == n, 'batch_path')
            checked_identity(n.rsplit('.',1)[0])
            src, dest = pending/n, root/n
            if done:
                require(not os.path.lexists(dest), 'conflicting_commit')
                if os.path.lexists(src):
                    require(sha(src) == h, 'changed_commit')
                    src.unlink()
            elif os.path.lexists(src):
                require(not os.path.lexists(dest) and sha(src)==h, 'changed_stage')
                src.rename(dest)
            else:
                require(sha(dest)==h, 'lost_stage')
        sync(root)
        sync(pending)
        # Rename the journal as one unit so cleanup cannot leave a half-readable plan.
        with TemporaryDirectory(dir=pending.parent) as tmp:
            pending.rename(Path(tmp)/'finished')
            sync(pending.parent)
        return
    pending.rmdir()
    sync(pending.parent)


def settle(root):
    recover_batch(root)
    folder = workspace(root)/'held'
    if not os.path.lexists(folder):
        return
    for path in private_dir(folder).glob('*.moving'):
        i = checked_identity(path.name[:-7])
        target = folder/i
        require(not os.path.lexists(target), 'hold_conflict')
        for ext in ('.enc','.json'):
            a, b = root/(i+ext), private_dir(path)/(i+ext)
            require(os.path.lexists(a) != os.path.lexists(b), 'hold_stage')
            if os.path.lexists(a):
                safe_file(a).rename(b)
        meta = json.loads(safe_file(path/(i+'.json')).read_bytes())
        require(meta['identity']==i and meta['sha256']==sha(path/(i+'.enc')), 'hold_integrity')
        sync(root)
        sync(path)
        path.rename(target)
        sync(folder)


def separate(root, ids):
    folder = private_dir(workspace(root)/'held')
    for i in ids:
        path = folder/(checked_identity(i)+'.moving')
        path.mkdir(mode=0o700)
        sync(folder)
        settle(root)


def fingerprints(tree, i):
    return [tree[PREFIX+i+s] for s in ('.enc','.json')]


def calendar_rotate(root, store, newest, proof, now, choose, *, regular=False, initial=None):
    '''Caller holds operations.lock. Initial inventory is pinned to an independently restored tree.'''
    from discordbot.operations.adapters.filesystem import atomic_json
    require(store.retention_mode is RetentionMode.PRESERVE, 'mode')
    verify_marker(proof,newest)
    local = inventory(root)
    require(local[0]==newest, 'latest_mismatch')
    workspace_dir = workspace(root)
    ledger = workspace_dir/'calendar.json'
    with TemporaryDirectory(dir=store.workspace) as tmp:
        repo = Path(tmp)
        head = store.fetch(repo)
        tree = store.tree(repo,head)
        remote = {n[len(PREFIX):-4] for n in tree if n.endswith('.enc')}
        require(remote and max(remote)==newest and set(local)<=remote, 'remote_divergence')
        sizes = {}
        for i in remote:
            enc, meta = store.read_pair(repo,tree,i)
            sizes[i] = len(enc)+len(meta)
            if i in local:
                require((enc,meta)==tuple(safe_file(root/(i+s)).read_bytes() for s in ('.enc','.json')),
                        'remote_mismatch')
        if initial is not None:
            require(not os.path.lexists(ledger) and initial['head']==head and
                    initial['tree']==tree, 'initial_drift')
            state = dict(version=CALENDAR, verified={i:fingerprints(tree,i) for i in remote},
                         holds=initial['holds'], source=head)
        else:
            state = json.loads(safe_file(ledger).read_bytes())
            require(state['version']==CALENDAR, 'calendar_version')
            if not regular:
                state['holds'].setdefault(newest, ['manual-or-unknown','confirm-purpose-and-release'])
            point = fingerprints(tree,newest)
            require(state['verified'].setdefault(newest,point)==point, 'identity_changed')
        # Missing evidence or a mismatched blob is never authorization to remove a copy.
        verified = {i for i in remote if state['verified'].get(i)==fingerprints(tree,i)}
        protected = set(state['holds']) | (remote-verified) | {newest}
        plan = choose(local, remote, verified, protected, now)
        drop, expire = set(plan['local']), set(plan['remote'])
        if initial is not None:
            drop &= set(initial['local'])
            expire &= set(initial['remote'])
            for i in (set(plan['local'])-drop)|(set(plan['remote'])-expire):
                state['holds'][i]=['outside-initial-approval','review-before-release']
        else:
            # Limit one cycle's impact without accumulating two-a-day traffic.
            drop = set(sorted(drop)[:4])
            expire = set(sorted(expire)[:4])
        # Never remove a remote counterpart during the same local retirement.
        expire -= set(local)
        require(not (drop|expire)&protected, 'protected')
        require(newest not in drop|expire and drop<=remote and drop<=set(local), 'latest')
        park = [i for i in local if i!=newest and i in protected]
        if initial is not None:
            park = [i for i in park if i in initial['park']]
        for i in remote-verified:
            state['holds'].setdefault(i,['missing-or-changed-proof','verify-and-review'])
        state['verified'] = {i:v for i,v in state['verified'].items() if i in remote}
        state['monthly'] = plan['monthly']
        state['checked'] = now
        atomic_json(ledger,state)
        if park:
            separate(root,park)
        # Push only the verified tree delta. Fresh readback precedes any local unlink.
        prune_remote(store,repo,head,tree,sorted(expire))
        if drop:
            prune_local(root,sorted(drop))
        require(set(inventory(root))==set(local)-set(park)-drop, 'local_readback')
        keep = remote-expire
        return dict(remote=len(keep), remote_bytes=sum(sizes[i] for i in keep),
                    held=len(list((workspace_dir/'held').glob('????????T*-*'))),
                    retired_local=len(drop), retired_remote=len(expire))
