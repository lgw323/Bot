"""Run on Linux using python3 -IB test_release_slots.py. No /opt writes or service calls."""
import contextlib, hashlib, json, os, sys, tempfile, unittest
from pathlib import Path
from unittest.mock import patch
from types import SimpleNamespace

if sys.platform != 'linux':
    if __name__ == '__main__':
        raise SystemExit('Linux required')
    raise unittest.SkipTest('Linux release slot operations')

base = Path(__file__).resolve().parents[2] / 'deploy/tools'
with patch.object(sys, 'path', [str(base), *sys.path]), patch.dict(sys.modules):
    import promote_approved_fix as ctl
    import release_archive
    with patch('pwd.getpwnam', return_value=SimpleNamespace(pw_uid=os.getuid())), \
         patch('grp.getgrnam', return_value=SimpleNamespace(gr_gid=os.getgid())):
        import manage as m

A,B,C='a'*40,'b'*40,'c'*40
def write(f,data): f.write_text(json.dumps(data))

class Rotation(unittest.TestCase):
    def setUp(self):
        ctx=contextlib.ExitStack()
        self.addCleanup(ctx.close)
        h=Path(ctx.enter_context(tempfile.TemporaryDirectory()))
        ctx.enter_context(patch.multiple(m,HOME=h,SLOTS=h/'slots',ACTIVE=h/'active.json',TX=h/'pending.json',INSTALL=h/'installs',
            trusted=lambda p,**k:None,write=write,live=lambda *a,**k:None,idle=lambda:None,settled=lambda *a:None,
            sync_dir=lambda p:None,log=lambda *a,**k:None,build=self.make,rehearse=lambda s:None))
        m.SLOTS.mkdir()
        m.INSTALL.mkdir()
        self.old=m.publish(A,B)
    def make(self,previous,current,slot):
        rid=m.identity(previous)
        d=m.SLOTS/slot
        d.mkdir()
        image=d/(rid+'.tar.gz')
        image.write_bytes(os.urandom(40))
        state=dict(version=1,slot=slot,current=current,previous=previous,release=rid,for_commit=current,
            wheel=ctl.WHEEL,root_mode=0o550,schema=5,manifest='1'*64,archive=m.digest(image),bytes=40)
        write(d/(rid+'.json'),state)
        return state
    def only(self,s):
        self.assertEqual(m.read(m.ACTIVE),s)
        self.assertEqual(list(m.SLOTS.iterdir()),[m.receipt(s)])
        self.assertFalse(m.TX.exists())
    def test_rotate_and_rollback(self):
        self.only(m.publish(B,C))
        self.only(m.publish(C,B))
        self.only(m.publish(C,B))
    def test_failed_rehearsal(self):
        with patch.object(m,'rehearse',side_effect=InterruptedError),self.assertRaises(InterruptedError):
            m.publish(B,C)
        self.only(self.old)
    def interrupt(self,commit):
        s=self.make(B,C,'d'*32)
        write(m.TX,dict(slot=s['slot'],previous=B,old=self.old))
        if commit:write(m.ACTIVE,s)
        m.recover_rotation()
        self.only(s if commit else self.old)
    def test_before(self):self.interrupt(False)
    def test_after(self):self.interrupt(True)
    def test_corrupt(self):
        next(m.receipt(self.old).glob('*.tar.gz')).write_bytes(b'broken')
        with self.assertRaisesRegex(RuntimeError,'archive_integrity'): m.hydrate(B,A)
        self.assertFalse(any(m.INSTALL.iterdir()))
    def test_wrong_direction(self):
        with self.assertRaisesRegex(RuntimeError,'wrong_direction'): m.hydrate(B,C)
        self.only(self.old)
    def test_chain(self):
        with self.assertRaisesRegex(RuntimeError,'other_recovery_chain'): m.publish(C,A)
        self.only(self.old)
    def test_hydrate_rename_retry(self):
        payload=b'{}'
        self.old['manifest']=hashlib.sha256(payload).hexdigest()
        write(m.ACTIVE,self.old)
        write(m.SLOTS/self.old['slot']/(self.old['release']+'.json'),self.old)
        path=m.INSTALL/self.old['release']
        def stage(state,ws):
            q=ws/'releases'/state['release']
            q.mkdir()
            (q/'manifest.json').write_bytes(payload)
            (q/'manifest.json').chmod(0o440)
            q.chmod(0o550)
        @contextlib.contextmanager
        def sandbox():
            with tempfile.TemporaryDirectory(dir=m.HOME) as tmp:
                d=Path(tmp)
                (d/'releases').mkdir(mode=0o700)
                try:yield d
                finally:
                    for folder in (d/'releases').iterdir():folder.chmod(0o700)
        with patch.object(m,'restore',side_effect=stage) as recover,patch.object(m,'sandbox',sandbox),patch.object(m.Sealed,'validate'):
            if os.geteuid()!=0:
                with self.assertRaises(PermissionError):m.hydrate(B,A)
                self.assertFalse(path.exists())
                self.only(self.old)
                return
            m.hydrate(B,A)
            inode=path.stat().st_ino
            try:
                m.hydrate(B,A)
                self.assertEqual(inode,path.stat().st_ino)
                self.assertEqual(recover.call_count,1)
                with sandbox() as other:
                    stage(self.old,other)
                    with self.assertRaises(FileExistsError):m.install(self.old,other/'releases',m.INSTALL)
                    self.assertEqual(inode,path.stat().st_ino)
            finally:path.chmod(0o700)
    def test_unrelated(self):
        d=m.SLOTS/('e'*32)
        d.mkdir()
        (d/'unexpected').touch()
        with self.assertRaisesRegex(RuntimeError,'unexpected_archive'):m.discard(d.name,A)
        self.assertTrue((d/'unexpected').is_file())
        self.assertEqual(m.read(m.ACTIVE),self.old)
        self.assertEqual(set(m.SLOTS.iterdir()),{m.receipt(self.old),d})
if __name__=='__main__': unittest.main()
