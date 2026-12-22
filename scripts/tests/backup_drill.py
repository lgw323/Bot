"""Offline scheduled-worker drill. Requires the pinned overlay, never production inputs."""
import asyncio
import contextlib
import json
import os
from pathlib import Path
from types import SimpleNamespace
import sqlite3
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch

from cryptography.fernet import Fernet

import backup
import retry
import rotation
from discordbot.operations.adapters.git_backup import REF, REMOTE
from discordbot.operations.adapters.filesystem import ExclusiveLock, atomic_json
from discordbot.storage.adapters.recovery import DataRecovery
from discordbot.storage.adapters.execution import WorkControl, connect
from discordbot.storage.ports.contracts import DatabaseRequest
from discordbot.platform.errors import ExternalTemporaryError, ConflictError, DataIntegrityError

RELEASE = 'r-0123456789abcdef-0123456789abcdef'


class Transport:
    fault = None
    count = 0

    def __init__(self, path):
        self.path = path
        self.run(path, ['init','--bare','--template=','.'])
        tree = self.run(path, ['mktree'], b'').strip().decode()
        first = self.run(path, ['commit-tree',tree], b'root').strip().decode()
        self.run(path, ['update-ref', REF, first])

    def run(self, root, arguments, data=None):
        cmd = arguments[0]
        env = {k:v for k,v in os.environ.items() if not k.startswith('GIT_')}
        env.update(GIT_CONFIG_NOSYSTEM='1',GIT_CONFIG_GLOBAL=os.devnull,GIT_ALLOW_PROTOCOL='file',
                   GIT_AUTHOR_NAME='Fixture',GIT_COMMITTER_NAME='Fixture',
                   GIT_AUTHOR_EMAIL='test@example.invalid',GIT_COMMITTER_EMAIL='test@example.invalid')
        fail = ExternalTemporaryError('fixture',context={'network':'timeout'})
        if self.fault == 'offline' and cmd == 'fetch' or self.fault == 'before' and cmd == 'push':
            raise fail
        args = [str(self.path) if a == REMOTE else a for a in arguments]
        if cmd in ('fetch','push'):
            assert str(self.path) in args and not any(a.startswith(('--force','+')) for a in args)
        data = subprocess.run(['git','-c','core.hooksPath='+os.devnull,*args],cwd=root,input=data,
                              capture_output=True,check=True,env=env,timeout=20).stdout
        if cmd == 'push':
            self.count += 1
            if self.fault == 'after':
                raise fail
            if self.fault == 'kill':
                os._exit(71)
        return data


def expect(error, fn):
    try:
        fn()
    except error:
        return
    raise AssertionError('expected '+error.__name__)


def drill(base):
    root = base/'backups'
    for d in (root,root/'remote-work',base/'audit',base/'bare',base/'state',base/'health'):
        d.mkdir()
    git = Transport(base/'bare')
    remote = SimpleNamespace(workspace=root/'remote-work',key_file=None,known_hosts_file=None,
                             destination=backup.PRODUCTION)
    def store(_):
        return retry.CheckedStore(git, remote.workspace, retention_mode=retry.PRESERVE)
    key = Fernet.generate_key()
    cfg = SimpleNamespace(database=base/'fake.db',backups=root,backup_remote=remote,
                          state=base/'state',secrets=SimpleNamespace(db_key=key),key_id='fixture')
    async def init():
        db = backup.SqliteDatabase(backup.DatabaseConfig(cfg.database))
        try:
            await DataRecovery(db).bootstrap(DatabaseRequest.within(10))
        finally:
            await db.stop()
    asyncio.run(init())
    with contextlib.closing(sqlite3.connect(cfg.database)) as db:
        db.executescript("""
            INSERT INTO users(user_id,guild_id,xp,birth_month,birth_day) VALUES(1,2,75,7,21);
            INSERT INTO music_settings VALUES(2,0.75);
            INSERT INTO music_play_counts VALUES(2,'fixture','test',4);
            INSERT INTO favorites VALUES(1,'fixture','test');
            INSERT INTO watch_sessions(session_id,guild_id,created_by) VALUES('isolated',2,1);
            INSERT INTO watch_playlists VALUES('isolated','fixture','test','1',0);
        """)
    audit = backup.Audit(base/'audit')
    journal = retry.Journal(base/'health')
    first = asyncio.run(retry.create(cfg,audit,RELEASE,retry.Publisher({'head':store(None).oid(
        git.path,'rev-parse',REF)},journal,store(None)),backup.Backups))
    journal.close()
    atomic_json(cfg.state/'preserving-backup-verification.json',
                dict(identity=first,verified=True,remote_restored=True,local_prior_preserved=True))
    with tempfile.TemporaryDirectory(dir=remote.workspace) as temp:
        st=store(None)
        head=st.fetch(Path(temp))
        tree=st.tree(Path(temp),head)
    initial=dict(head=head,tree=tree,local=[],remote=[],holds={},park=[])
    proof=rotation.marker(cfg.state/'preserving-backup-verification.json')
    rotation.calendar_rotate(root,st,first,proof,time.time(),retry.calendar_plan,initial=initial)
    now = [retry.slot(time.time(),True)+100]
    atomic_json(journal.status, {'remote_bytes': 1})
    lock = ExclusiveLock(base/'fixture.lock')
    @patch.dict(os.environ,TRIGGER_UNIT='discordbot-backup.timer')
    def run(mode=''):
        with lock.acquire(), patch.object(backup,'GitTransport',return_value=git):
            return retry.run(cfg,audit,RELEASE,backup.verify_download,backup.Backups,backup.failure_code,
                             rotation.CALENDAR, mode=mode, daily=True, journal=retry.Journal(base/'health'),
                             clock=lambda:now[0],make_store=store)
    with lock.acquire():
        expect(ConflictError,run)
    with contextlib.closing(sqlite3.connect(cfg.database,isolation_level=None)) as writer:
        writer.execute('PRAGMA journal_mode=DELETE')
        writer.execute('BEGIN EXCLUSIVE')
        expect(backup.DatabaseUnavailableError,run)
        assert journal.load()['due']==now[0]+300
        now[0]+=300
        expect(backup.DatabaseUnavailableError,lambda:run('retry'))
        assert journal.load()['due']==now[0]+900
        writer.rollback()
        now[0]+=900
        run('retry')
        assert not journal.load()
        writer.execute('BEGIN EXCLUSIVE')
        import threading
        result=[]
        def short():
            with contextlib.closing(connect(cfg.database,WorkControl(DatabaseRequest.within(3)),writable=False)) as db:
                result.append(db.execute('pragma schema_version').fetchone())
        thread=threading.Thread(target=short)
        thread.start()
        time.sleep(.35)
        writer.rollback()
        thread.join()
        assert result
    c=git.count
    saved = rotation.inventory(root)
    with patch.object(rotation.shutil, 'disk_usage', return_value=SimpleNamespace(free=0)):
        expect(rotation.Blocked,run)
        status=json.loads(journal.status.read_bytes())
        assert status['status']=='failed' and status['reason']=='space_reserve' and not journal.load()
        assert rotation.inventory(root)==saved and git.count==c
    run('daily')
    assert git.count==c
    for fault in ('offline','before','after'):
        git.fault=fault
        expect(ExternalTemporaryError,run)
        pending=journal.load()
        assert pending['due']==now[0]+300
        report=json.loads(journal.status.read_bytes())
        assert report['daily'] and report['phase']=='publish' and report['status']=='waiting'
        run('daily')
        assert journal.load()==pending
        now[0]+=299
        run('retry')
        assert journal.load()==pending
        now[0]+=1
        git.fault=None
        run('retry')
        c+=1
        assert git.count==c and journal.load() is None
        if pending['identity']:
            assert rotation.inventory(root)[0]==pending['identity']
    git.fault='offline'
    expect(ExternalTemporaryError,run)
    git.fault=None
    run()
    now[0]+=301
    run('retry')
    assert git.count==c+1 and not journal.load()
    if hasattr(os,'fork'):
        pid=os.fork()
        if not pid:
            git.fault='kill'
            run()
            os._exit(72)
        assert os.waitpid(pid,0)[1]==71*256
        pending=journal.load()
        now[0]+=301
        run('retry')
        assert rotation.inventory(root)[0]==pending['identity'] and git.count==c+1
    # A new calendar generation supersedes an unstarted retry.
    git.fault='offline'
    expect(ExternalTemporaryError,run)
    now[0]+=86400
    git.fault=None
    run('retry')
    assert not journal.load()
    run('daily')
    assert git.count==c+2
    for n in range(3):
        git.fault='offline'
        expect(ExternalTemporaryError,lambda:run('retry' if n else ''))
        now[0]+=950
    assert not journal.load()
    git.fault=None
    i=rotation.inventory(root)[0]
    report = json.loads(journal.status.read_bytes())
    # Failed attempts keep the last successful measurement and its original timestamp.
    assert report['usage_observed'] == report['success']
    assert report['remote'] == len(list(root.glob('*.enc')))
    assert report['remote_bytes'] == sum(
        p.stat().st_size + p.with_suffix('.json').stat().st_size for p in root.glob('*.enc'))
    print('PASS verified usage after retries and failed attempts')
    async def inspect():
        executor=backup.BoundedExecutor(workers=1,queue_capacity=2,name='recovery-check')
        try:
            for method in ('local','remote'):
                source=root
                if method=='remote':
                    source=base/'reloaded'
                    store(None).download(i,source)
                target=base/(method+'.db')
                isolated=backup.SqliteDatabase(backup.DatabaseConfig(base/'unused.db'))
                archive=backup.Backups(isolated,source,key,cfg.key_id,executor,audit,retention_mode=retry.PRESERVE)
                assert await archive.restore(target,RELEASE,candidates=(i,))==i
                with contextlib.closing(sqlite3.connect(target)) as db:
                    assert db.execute('SELECT xp,birth_month,birth_day FROM users WHERE user_id=1').fetchone()==(75,7,21)
                    assert db.execute('SELECT volume FROM music_settings').fetchone()==(0.75,)
                    assert db.execute('SELECT play_count FROM music_play_counts JOIN favorites USING(url)').fetchone()==(4,)
                    assert db.execute('SELECT order_index FROM watch_sessions JOIN watch_playlists USING(session_id)').fetchone()==(0,)
                    db.execute('UPDATE users SET xp=xp+1 WHERE user_id=1')
                    db.commit()
                    assert db.execute('SELECT xp FROM users WHERE user_id=1').fetchone()==(76,)
                    assert not db.execute('PRAGMA foreign_key_check').fetchall()
        finally:
            await executor.close(grace_seconds=5)
    asyncio.run(inspect())
    print('PASS local + fresh downloaded DB read/write and shared records')
    with patch.object(backup,'GitTransport',return_value=git):
        cfg.secrets.db_key=Fernet.generate_key()
        expect(DataIntegrityError,lambda:asyncio.run(backup.verify_download(cfg,audit,RELEASE,i)))
    # Force expiry on the isolated tree. One hold, one missing proof and a monthly representative.
    ledger=rotation.workspace(root)/'calendar.json'
    state=json.loads(ledger.read_bytes())
    oldest=sorted(state['verified'])
    state['holds'][oldest[0]]=['deployment','release-after-retirement']
    state['verified'].pop(oldest[1])
    state['holds'][oldest[2]]=['manual','review']
    atomic_json(ledger,state)
    future=time.time()+45*86400
    proof=rotation.marker(cfg.state/'preserving-backup-verification.json')
    def sweep():
        return rotation.calendar_rotate(root,store(None),i,proof,future,retry.calendar_plan,regular=True)
    sweep()
    assert all((rotation.workspace(root)/'held'/j/(j+'.enc')).exists() for j in oldest[:2])
    # Lost acknowledgement after a successful remote prune must not cause a repeated commit.
    git.fault='after'
    expect(ExternalTemporaryError,sweep)
    git.fault=None
    count=git.count
    result=sweep()
    assert git.count==count and result['remote']>=3 and result['retired_remote']==0
    assert i in rotation.inventory(root) and result['held']==3
    print('PASS calendar, held copies, unverified IDs, lost rotation acknowledgement')
    (root/(i+'.enc')).write_bytes(b'corrupt fixture')
    expect(rotation.Blocked, lambda:rotation.inventory(root))
    print('PASS offline Git, verify, lock deadlines, retries, restart, interruption, manual, expiry, corruption, wrong key')


if __name__=='__main__':
    with tempfile.TemporaryDirectory() as d:
        drill(Path(d).resolve())
