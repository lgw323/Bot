"""Bot + Watch production release lifecycle. Always entered under controller.lock."""
import argparse, fcntl, grp, hashlib, json, os, pwd, re, shutil, stat, subprocess, sys, tempfile, time
from pathlib import Path
from uuid import uuid4
from contextlib import contextmanager

HOME=Path('/opt/pi-rollback/discordbot-watch')
sys.path.insert(0,str(HOME))
import promote_approved_fix as ctl
import release_archive as archive
from promote_approved_fix import need, trusted, digest, identity, sync_dir

SLOTS=HOME/'slots'
ACTIVE=HOME/'active.json'
TX=HOME/'pending.json'
INSTALL=ctl.ROOT/'releases'
UID=pwd.getpwnam('discordbot-deploy').pw_uid
GID=grp.getgrnam('discordbot').gr_gid
COMMIT=re.compile('[a-f0-9]{40}')
SLOT=re.compile('[a-f0-9]{32}')
SHA=re.compile('[a-f0-9]{64}')


def log(event,**kw):
    print('LIFECYCLE '+json.dumps(dict(event=event,**kw)),flush=True)


def write(path,data):
    ctl.atomic(path,(json.dumps(data,sort_keys=True)+'\n').encode(),mode=0o640,gid=GID)


def read(path):
    trusted(path)
    need(path.stat().st_size<=65536,'receipt_size')
    return json.loads(path.read_bytes())


def mkdir(path,uid=0):
    path.mkdir(mode=0o700)
    os.chown(path,uid,GID)
    path.chmod(0o750)
    sync_dir(path.parent)


def check_code():
    need(sys.flags.isolated and os.geteuid()==0,'root_isolation_required')
    for d in (HOME,SLOTS):
        trusted(d,directory=True)
    for n,h in read(HOME/'code.json').items():
        need(Path(n).name==n and n.endswith('.py'),'code_path')
        f=HOME/n
        trusted(f)
        need(digest(f)==h,'code_hash')


def live(commit, *, healthy=True):
    need(COMMIT.fullmatch(commit) and (ctl.ROOT/'current').is_symlink()
         and ctl.current()==ctl.ref(ctl.APPROVED)==commit,'active_mismatch')
    if healthy:
        ctl.healthy(commit,8)


def settled(previous,current):
    for tx in (current,previous):
        stage=ctl.BASE/tx
        if not (stage/'transaction.json').exists():
            continue
        state=read(stage/'transaction.json')
        if state!=dict(status='settled',source=previous,target=current):
            continue
        evidence=read(stage/'prepared.json')
        need({evidence['previous'],evidence['commit']}=={previous,current} and
             evidence['commit']==tx,'transaction_identity')
        for name,key,field in (('candidate.bundle','bundle','commit'),('previous.bundle','old_bundle','previous')):
            f=stage/name
            trusted(f)
            need(digest(f)==evidence[key] and ctl.ref(f)==evidence[field],'source_identity')
        worker=stage/'prepare_approved_fix.py'
        trusted(worker)
        need(digest(worker)==evidence['worker'] and
             digest(ctl.APPROVED)==evidence['bundle' if current==tx else 'old_bundle'],'transaction_changed')
        return stage
    raise RuntimeError('missing_settled_transaction')


def idle():
    for job in ctl.JOBS:
        name=job+'.service'
        for _ in range(5):
            if ctl.prop(name,'ActiveState')=='inactive' and ctl.prop(name,'MainPID')=='0':
                break
            time.sleep(1)
        else:
            raise RuntimeError('job_busy')
    need(all(ctl.prop(t,'ActiveState')=='active' and ctl.prop(t,'UnitFileState')=='enabled'
             for t in ctl.TIMERS),'timer_not_restored')


def plain_dir(path):
    s=path.lstat()
    need(path.resolve(strict=True)==path and stat.S_ISDIR(s.st_mode) and
         (s.st_uid,s.st_gid)==(UID,GID) and not s.st_mode&0o022 and not path.is_mount(),'directory')


class Sealed:
    """Validate without executing any code from the release as root."""
    def __init__(self,root):self.root=root
    def path(self,rid):
        need(re.fullmatch('r-[a-f0-9]{16}-[a-f0-9]{16}',rid),'identifier')
        return self.root/'releases'/rid
    def validate(self,rid):
        p=self.path(rid)
        plain_dir(p)
        need({x.name for x in p.iterdir()}=={'app','.venv','manifest.json','dependencies.lock'},'unexpected_root')
        with ctl.deploy_directory(p,UID,GID) as fd:
            h=ctl.sealed_manifest_hash(fd,UID,GID)
        m=json.loads((p/'manifest.json').read_bytes())
        need(COMMIT.fullmatch(m['commit']) and m['release']==rid==identity(m['commit']) and
             m['dependency_hash']==ctl.WHEEL and m['config_version']==1
             and m['schema_min']==m['schema_max']==5,'compatibility')
        names=set()
        for q in (p,*p.rglob('*')):
            info=q.lstat()
            need((info.st_uid,info.st_gid)==(UID,GID) and stat.S_IMODE(info.st_mode) in (0o440,0o550)
                 and info.st_dev==p.stat().st_dev and not os.listxattr(q,follow_symlinks=False),'metadata')
            if stat.S_ISDIR(info.st_mode):
                need(not q.is_mount(),'mount')
                continue
            key=q.relative_to(p).as_posix()
            archive.member(key)
            need(stat.S_ISREG(info.st_mode) and info.st_nlink==1 and
                 digest(q)==(h if key=='manifest.json' else m['files'].get(key)),'unsealed')
            if key!='manifest.json': names.add(key)
        need(names==set(m['files']),'incomplete_image')
        return m


def receipt(state):
    need(state.get('version')==1 and SLOT.fullmatch(state['slot']) and COMMIT.fullmatch(state['current'])
         and COMMIT.fullmatch(state['previous']) and state['previous']!=state['current'],'receipt_id')
    folder=SLOTS/state['slot']
    trusted(folder,directory=True)
    rid=identity(state['previous'])
    path=folder/(rid+'.tar.gz')
    trusted(path)
    obj=read(folder/(rid+'.json'))
    need(obj==state and obj['release']==rid and obj['for_commit']==state['current'] and obj['wheel']==ctl.WHEEL
         and obj['root_mode']==0o550 and SHA.fullmatch(obj['manifest']) and obj['schema']==5
         and obj['archive']==digest(path) and path.stat().st_size==obj['bytes'],'archive_integrity')
    return folder


def build(previous,current,slot):
    rid=identity(previous)
    target=SLOTS/slot
    mkdir(target)
    path=target/(rid+'.tar.gz')
    store=Sealed(ctl.ROOT)
    with ctl.deploy_directory(store.path(rid),UID,GID) as fd:
        sealed=ctl.sealed_manifest_hash(fd,UID,GID)
    data=archive.pack(store,rid,sealed,path)
    with path.open('rb') as f:
        os.fchown(f.fileno(),0,GID)
        os.fchmod(f.fileno(),0o640)
        os.fsync(f.fileno())
    data.update(version=1,current=current,previous=previous,for_commit=current,wheel=ctl.WHEEL,
                slot=slot,schema=5,bytes=path.stat().st_size,created=int(time.time()))
    write(target/(rid+'.json'),data)
    receipt(data)
    log('packed',image=rid,bytes=data['bytes'],manifest=sealed,sha256=data['archive'])
    return data


def isolated(argv, *, writes=None,bind=None):
    args=['/usr/bin/systemd-run','--quiet','--wait','--pipe','--collect',
          '--unit=discordbot-promotion-'+uuid4().hex]
    props=['User=discordbot-deploy','Group=discordbot','ProtectSystem=strict','ProtectHome=yes',
           'PrivateNetwork=yes','PrivateTmp=yes','NoNewPrivileges=yes','UMask=0077',
           'InaccessiblePaths=/etc/discordbot /var/lib/discordbot -/run/dbus/system_bus_socket -/run/systemd/private',
           'RuntimeMaxSec=600','TimeoutStopSec=15','KillMode=control-group']
    if writes: props.append('ReadWritePaths='+str(writes))
    if bind: props.append('BindReadOnlyPaths='+bind)
    for p in props:args.extend(['--property',p])
    ret=subprocess.run(args+list(map(str,argv)),capture_output=True,timeout=650)
    if ret.returncode:
        fault=re.search(rb'(restore_failure [A-Za-z]+ [0-9]+|worker_error [A-Za-z_]+)',ret.stdout+ret.stderr)
        log('isolation_failure',exit=ret.returncode,code=fault[1].decode() if fault else 'unit_failed')
        raise RuntimeError('verification_failed')


@contextmanager
def sandbox():
    with tempfile.TemporaryDirectory(dir=HOME,prefix='test-') as tmp:
        path=Path(tmp)
        os.chown(path,0,GID)
        path.chmod(0o750)
        mkdir(path/'releases',UID)
        yield path


def restore(state,workspace):
    folder=receipt(state)
    dest=workspace/'releases'
    plain_dir(dest)
    need(not any(dest.iterdir()),'stage_not_empty')
    isolated(['/usr/bin/python3.12','-IB',HOME/'restore_previous.py',state['previous'],state['current'],
              ctl.WHEEL,workspace,INSTALL/identity(state['current']),folder],writes=dest)
    rid=state['release']
    need(digest(dest/rid/'manifest.json')==state['manifest'],'restored_manifest')
    Sealed(workspace).validate(rid)
    log('restored',id=rid,dependencies=True,imports=True)


def install(state,src,dest):
    with ctl.deploy_directory(src,UID,GID) as a, ctl.deploy_directory(dest,UID,GID) as b:
        ctl.install_candidate(a,b,state['release'],state['manifest'],UID,GID)


def rehearse(state):
    stage=settled(state['previous'],state['current'])
    rid=state['release']
    with sandbox() as source,sandbox() as tested:
        restore(state,source)
        try:
            install(dict(state,manifest='0'*64),source/'releases',tested/'releases')
        except RuntimeError as e:
            need(str(e)=='staged_manifest_changed','wrong_guard')
        else:
            raise RuntimeError('bad_install_accepted')
        install(state,source/'releases',tested/'releases')
        need(not (source/'releases'/rid).exists(),'move_failed')
        copy=tested/'releases'/rid
        need(digest(copy/'manifest.json')==state['manifest'],'move_digest')
        # Overlay the isolated tree only in the transient unit's mount namespace.
        # /usr/bin/env defers venv path resolution until the unit has entered it.
        old=INSTALL/rid
        need(old.is_dir(),'missing_previous_during_drill')
        isolated(['/usr/bin/env','--',old/'.venv/bin/python','-IB',stage/'prepare_approved_fix.py',
                  'verify',state['previous'],'--previous',state['previous']],bind=str(copy)+':'+str(old))
        log('admin_move_pass',release=rid,private_mount=True,verified=True,bad_manifest_blocked=True)
def discard(slot,previous):
    need(SLOT.fullmatch(slot) and COMMIT.fullmatch(previous),'invalid_slot')
    d=SLOTS/slot
    if not os.path.lexists(d):
        return
    trusted(d,directory=True)
    names={identity(previous)+ext for ext in ('.tar.gz','.json')}
    files=list(d.iterdir())
    for f in files:
        trusted(f)
        need(f.name in names and f.stat().st_nlink==1,'unexpected_archive')
    for f in files:
        f.unlink()
    d.rmdir()
    sync_dir(SLOTS)


def recover_rotation():
    active=read(ACTIVE) if os.path.lexists(ACTIVE) else None
    if active:receipt(active)
    if os.path.lexists(TX):
        tx=read(TX)
        old=tx['old']
        need(old is None or old['slot']!=tx['slot'],'invalid_rotation')
        if active==old:
            discard(tx['slot'],tx['previous'])
        else:
            need(active and (active['slot'],active['previous'])==(tx['slot'],tx['previous']),'intent_mismatch')
            if old:discard(old['slot'],old['previous'])
        TX.unlink()
        sync_dir(HOME)
    return active


def publish(previous,current):
    old=recover_rotation()
    live(current)
    settled(previous,current)
    if old and (old['previous'],old['current'])==(previous,current):
        return old
    need(not old or old['current']==previous,'other_recovery_chain')
    slot=uuid4().hex
    need(not os.path.lexists(SLOTS/slot) and shutil.disk_usage(HOME).free>=3*1024**3,'stage_capacity')
    write(TX,dict(old=old,slot=slot,previous=previous))
    try:
        state=build(previous,current,slot)
        rehearse(state)
        idle()
        live(current)
        receipt(state)
        settled(previous,current)
        write(ACTIVE,state)
    finally:
        recover_rotation()
    log('published',commit=current,recovery=previous)
    return state


def hydrate(source,target):
    live(source,healthy=False)
    settled(target,source)
    state=recover_rotation()
    need(state and (state['previous'],state['current'])==(target,source),'wrong_direction')
    path=INSTALL/state['release']
    if not os.path.lexists(path):
        with sandbox() as workspace:
            restore(state,workspace)
            idle()
            live(source,healthy=False)
            install(state,workspace/'releases',INSTALL)
    need(digest(path/'manifest.json')==state['manifest'],'install_mismatch')
    Sealed(ctl.ROOT).validate(state['release'])
    log('ready_for_controller',release=state['release'])


def unreferenced(rid):
    key=rid.encode()
    for p in Path('/proc').iterdir():
        if not p.name.isdigit():continue
        try:
            for f in (p/'exe',p/'cwd',p/'root',*(p/'fd').iterdir()):
                try:
                    need(key not in os.fsencode(os.readlink(f)),'live_descriptor')
                except (ProcessLookupError,FileNotFoundError):pass
            for f in (p/'cmdline',p/'maps'):
                need(key not in f.read_bytes(),'live_reference')
        except (ProcessLookupError,FileNotFoundError):pass
    for p in ctl.ROOT.iterdir():
        if p.is_symlink():
            need(rid not in str(p.resolve()),'linked_release')
    for unit in (*ctl.PAIR,*(j+'.service' for j in ctl.JOBS)):
        for field in ('ExecStart','WorkingDirectory'):
            need(rid not in ctl.prop(unit,field),'unit_reference')


def finalize(source,target):
    state=publish(source,target)
    rid=state['release']
    if os.path.lexists(INSTALL/rid):
        Sealed(ctl.ROOT).validate(rid)
        receipt(state)
        idle()
        live(target)
        unreferenced(rid)
        with sandbox() as trash:
            install(state,INSTALL,trash/'releases')
    need(not os.path.lexists(INSTALL/rid),'old_install_present')
    live(target)
    log('finalized',current=target,previous=source)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('action',choices=['hydrate','finalize'])
    parser.add_argument('--controller-fd',type=int,required=True)
    parser.add_argument('--source',required=True)
    parser.add_argument('--target',required=True)
    args=parser.parse_args()
    check_code()
    fd=args.controller_fd
    need(os.path.samestat(os.fstat(fd),(ctl.BASE/'controller.lock').lstat()),'lock_mismatch')
    fcntl.flock(fd,fcntl.LOCK_NB|fcntl.LOCK_EX)
    need(COMMIT.fullmatch(args.source) and COMMIT.fullmatch(args.target) and args.source!=args.target,'invalid_pair')
    with ctl.lock(ctl.OPLOCK):
        idle()
        (hydrate if args.action=='hydrate' else finalize)(args.source,args.target)


if __name__=='__main__':
    os.umask(0o077)
    main()
