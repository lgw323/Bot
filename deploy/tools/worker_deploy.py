"""Prepare a single-use, pinned Pi Worker job. Only 'submit' requests interactive sudo."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shlex
import socket
import subprocess
import sys
import tarfile
import tempfile
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LOADER = """
import hashlib,os,sys,stat
stage,expected,manifest=sys.argv[1:]
uid=int(os.environ['SUDO_UID'])
assert uid>0 and os.geteuid()==0 and sys.flags.isolated and not sys.flags.optimize
os.seteuid(uid)
with os.fdopen(os.open(stage+'/worker_transaction.py',os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK),'rb') as f:
 assert stat.S_ISREG(os.fstat(f.fileno()).st_mode)
 code=f.read(131073)
assert len(code)<=131072 and hashlib.sha256(code).hexdigest()==expected
os.seteuid(0)
ctx={'__name__':'loader'}
exec(compile(code,'worker_transaction.py','exec'),ctx)
ctx['submit'](stage,manifest)
"""


def connection():
    pc = runpy.run_path(str(HERE / 'promote_approved_from_pc.py'))
    config = subprocess.check_output(['ssh', '-G', 'bot'], text=True)
    values = dict(line.split(' ', 1) for line in config.splitlines() if ' ' in line)
    host = values['user'] + '@' + socket.gethostbyname(values['hostname'])
    args = argparse.Namespace(host=host, host_key_alias=values.get('hostkeyalias', values['hostname']),
                              known_hosts=Path(values['userknownhostsfile'].split()[0]).expanduser(),
                              identity=Path(values['identityfile']).expanduser())
    return pc['ssh_args'](args), host


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def stage(ssh, host, args):
    if args.receipt.exists() or not args.arm or not args.bundle or not args.previous or not args.source:
        raise ValueError('new receipt, payload, bundle, predecessor and reviewed source required')
    builder = runpy.run_path(str(HERE / 'build_approved_bundle.py'))
    assets = runpy.run_path(str(HERE / 'build_operator_assets.py'))
    assets['artifacts'](with_watch=True, with_worker=True)
    with tempfile.TemporaryDirectory() as tmp:
        repo = Path(tmp)
        commit = builder['open_previous'](repo, args.bundle.resolve(strict=True))
        git = builder['git']
        if (not re.fullmatch('[a-f0-9]{40}', args.source) or
                git(repo, 'rev-parse', commit + '^@').decode().splitlines() != [args.previous] or
                git(repo, 'show', '-s', '--format=%s', commit).strip() != ('Approved source ' + args.source).encode() or
                git(repo, 'diff', '--name-only', args.previous, commit, '--', 'deploy', 'src/discordbot/storage',
                    'pyproject.toml', 'requirements.txt', 'requirements-dev.txt')):
            raise ValueError('approval mismatch')
    files = {'candidate.bundle': args.bundle, 'project_status.py': ROOT / 'bot/project_status.py'}
    for name in ('worker_transaction.py', 'worker_panels.py', 'operator-pins.json'):
        files[name] = HERE / name
    for name in ('backup.py', 'retry.py'):
        files[name] = HERE / 'backup_rotation' / name
    arm = {}
    for file in args.arm.rglob('*'):
        name = file.relative_to(args.arm).as_posix()
        if file.is_dir() and name == 'CardFonts':
            continue
        if not file.is_file() or file.is_symlink() or not re.fullmatch(
                r'[A-Za-z0-9_.-]+\.(dll|so)|DiscordBot\.Worker(\.(deps|runtimeconfig)\.json)?|createdump|CardFonts/[A-Za-z0-9.-]+\.(ttf|txt)', name):
            raise ValueError('unexpected file')
        if name.endswith('.so') or name in ('createdump', 'DiscordBot.Worker'):
            with file.open('rb') as stream:
                header = stream.read(20)
            if header[:6] != bytes.fromhex('7f454c460201') or header[18:] != bytes.fromhex('b700'):
                raise ValueError('architecture')
        arm[name] = digest(file)
        files['arm/' + name] = file
    if arm.get('libdave.so') != '9051370e90c0f6ba9cbdb4d55c43ff2a37fe7138e552043bebde0238490e48bc':
        raise ValueError('DAVE')
    job = uuid.uuid4().hex
    spec = dict(job=job, mode=args.mode, source=args.source, previous=args.previous, approved=commit,
                payload=hashlib.sha256(json.dumps(arm, sort_keys=True).encode()).hexdigest(),
                files={k: [p.stat().st_size, digest(p)] for k, p in files.items()})
    stage_dir = subprocess.check_output(ssh + ['-T', host, 'umask 077; mktemp -d /tmp/discordbot-upload.XXXXXXXXXX'],
                                        text=True, timeout=15).strip()
    if not re.fullmatch(r'/tmp/discordbot-upload\.[a-zA-Z0-9]{10}', stage_dir):
        raise ValueError('staging')
    with args.receipt.open('x', encoding='ascii') as stream:
        json.dump(dict(stage=stage_dir, spec=spec), stream)
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / 'job.json'
        path.write_bytes(json.dumps(spec, sort_keys=True).encode())
        files['job.json'] = path
        with subprocess.Popen(ssh + ['-T', host, 'umask 077; cd ' + stage_dir + ' && tar -xkf -'],
                              stdin=subprocess.PIPE) as child:
            with child.stdin, tarfile.open(fileobj=child.stdin, mode='w|') as tar:
                for name, file in files.items():
                    tar.add(file, arcname=name, recursive=False)
            if child.wait(timeout=120):
                raise ValueError('transfer')
    verify = """import json,hashlib,sys,pathlib
p=pathlib.Path
raw=p('job.json').read_bytes()
assert hashlib.sha256(raw).hexdigest()==sys.argv[1]
for name,(size,h) in json.loads(raw)['files'].items():
 assert p(name).stat().st_size==size and hashlib.sha256(p(name).read_bytes()).hexdigest()==h
"""
    manifest = hashlib.sha256(json.dumps(spec, sort_keys=True).encode()).hexdigest()
    subprocess.run(ssh + ['-T', host, 'cd ' + stage_dir + ' && python3 -IB - ' + manifest],
                   input=verify.encode(), check=True, timeout=90)
    print('verified', job, commit, spec['payload'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('stage', 'submit', 'observe'))
    parser.add_argument('--receipt', type=Path, required=True)
    parser.add_argument('--arm', type=Path)
    parser.add_argument('--bundle', type=Path)
    parser.add_argument('--previous')
    parser.add_argument('--source')
    parser.add_argument('--mode', choices=('promote', 'rollback'), default='promote')
    args = parser.parse_args()
    ssh, host = connection()
    if args.action == 'stage':
        stage(ssh, host, args)
        return
    envelope = json.loads(args.receipt.read_bytes())
    spec, path = envelope['spec'], envelope['stage']
    job = spec['job']
    if not re.fullmatch('[a-f0-9]{32}', job) or not re.fullmatch(r'/tmp/discordbot-upload\.[a-zA-Z0-9]{10}', path):
        raise ValueError('job')
    if args.action == 'submit':
        if not sys.stdin.isatty() or digest(HERE / 'worker_transaction.py') != spec['files']['worker_transaction.py'][1]:
            raise ValueError('interactive and reviewed input required')
        for name, file in {'worker_panels.py': HERE / 'worker_panels.py', 'operator-pins.json': HERE / 'operator-pins.json',
                           'project_status.py': ROOT / 'bot/project_status.py', 'backup.py': HERE / 'backup_rotation/backup.py',
                           'retry.py': HERE / 'backup_rotation/retry.py'}.items():
            if digest(file) != spec['files'][name][1]:
                raise ValueError('operator source changed')
        manifest = hashlib.sha256(json.dumps(spec, sort_keys=True).encode()).hexdigest()
        cmd = shlex.join(['/usr/bin/sudo', '-p', '[Pi Worker] sudo password: ', '--', '/usr/bin/python3', '-IB',
                          '-c', LOADER, path, digest(HERE / 'worker_transaction.py'), manifest])
        print('Pi Worker', spec['mode'], job, flush=True)
        subprocess.run(ssh + ['-tt', host, cmd], check=True)
        print('Submitted', job, flush=True)
        return
    raw = subprocess.check_output(ssh + ['-T', host, 'head -c 4097 /run/discordbot-promotion-' + job + '/receipt.json'],
                                  timeout=20)
    note = json.loads(raw)
    if len(raw) > 4096 or note['job'] != job or note['approved'] != spec['approved']:
        raise ValueError('receipt')
    print(json.dumps({k: v for k, v in note.items() if k in ('stage', 'done', 'success', 'line', 'caller',
                     'reason', 'recovered', 'restored', 'downtime_ms', 'deployed', 'cards') and
                     (type(v) in (bool, int) or isinstance(v, str) and re.fullmatch('[A-Za-z0-9_]{1,64}', v))}))
    if note['done']:
        target = args.receipt.with_suffix('.result.json')
        if not target.exists():
            with target.open('xb') as stream:
                stream.write(raw)


if __name__ == '__main__':
    main()
