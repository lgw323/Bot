"""Isolated user units only. The caller owns a freshly created, guarded /tmp directory."""
import os
import re
import subprocess
import time
from pathlib import Path


def run(base, guard):
    if (base.parent != Path('/tmp') or not re.fullmatch(r'bot-lab6\.[a-zA-Z0-9]{8}', base.name)
            or base.stat().st_uid != os.getuid() or base.stat().st_mode & 0o077):
        raise SystemExit('unsafe lab')
    guard()
    if (base / 'idle-metrics').exists():
        (base / 'idle-metrics').rename(base / ('interrupted-' + str(time.monotonic_ns())))
    exe = base / 'arm/DiscordBot.Worker'
    prefix = ['systemd-run', '--user', '--quiet', '--collect', '--working-directory=' + str(base),
              '-p', 'MemoryMax=512M', '-p', 'CPUQuota=45%', '-p', 'TasksMax=96', '-p', 'Nice=15',
              '-p', 'KillMode=control-group', '-p', 'UMask=0077', '-p', 'RuntimeMaxSec=1950',
              '-p', 'NoNewPrivileges=yes', '-p', 'LimitCORE=0', '-p', 'TimeoutStopSec=4',
              '-p', 'CPUAffinity=0',
              '-p', 'StandardOutput=append:' + str(base / 'idle-metrics'), '-p', 'StandardError=null',
              '--setenv=HOME=' + str(base), '--setenv=TMPDIR=' + str(base),
              '--setenv=DOTNET_PROCESSOR_COUNT=1', '--setenv=DOTNET_EnableDiagnostics=0']

    def ctl(*args):
        return subprocess.check_output(['systemctl', '--user', *args, unit], timeout=15, text=True).strip()

    def started():
        until = time.monotonic() + 20
        while time.monotonic() < until:
            pid = int(ctl('show', '-p', 'MainPID', '--value'))
            if pid > 1 and (base / ('ready-' + str(pid))).exists():
                return pid
            time.sleep(.2)
        raise RuntimeError('idle start timeout')

    def check_stop(pid):
        if not (base / ('stopped-' + str(pid))).is_file() or Path('/proc', str(pid)).exists():
            raise RuntimeError('missing shutdown receipt')

    unit = base.name + '-idle.service'
    subprocess.run([*prefix, '--unit=' + unit, exe, '--idle-lab'], check=True, timeout=12)
    try:
        pid = started()
        print("idle started", flush=True)
        start = time.monotonic()
        while time.monotonic() - start < 1800:
            time.sleep(2)
            guard()
            if not Path('/proc', str(pid)).exists():
                raise RuntimeError('lost worker')
        rows = [dict(item.split('=') for item in line.split()) for line in
                (base / 'idle-metrics').read_text().splitlines() if line.startswith('cpu=')]
        if len(rows) < 118:
            raise RuntimeError('insufficient samples')
        print('idle', len(rows), rows[0], rows[-1], 'peak_rss', max(int(x['rss']) for x in rows),
              'avg_cpu_pct', (float(rows[-1]['cpu'])-float(rows[0]['cpu']))/((len(rows)-1)*150),
              'peak_used', max(int(x.get('glibc_used',0)) for x in rows),
              'max_cpu_pct', max((float(b['cpu'])-float(a['cpu']))/150 for a,b in zip(rows,rows[1:])), flush=True)
        for i in range(30):
            guard()
            previous = pid
            ctl('restart')
            pid = started()
            check_stop(previous)
            time.sleep(1)
    finally:
        ctl('stop')
    check_stop(pid)
    print('systemd user restart 30, graceful shutdown 31', flush=True)
    guard()
    unit = base.name + '-tree.service'
    subprocess.run([*prefix, '--unit=' + unit, exe, '--tree-lab'], check=True, timeout=12)
    try:
        marker = base / 'children'
        until = time.monotonic() + 15
        while not marker.exists() or not marker.stat().st_size:
            if time.monotonic() >= until:
                raise RuntimeError('no descendants')
            time.sleep(.1)
        pid = int(ctl('show', '-p', 'MainPID', '--value'))
        children = [int(p) for p in marker.read_text().split()]
        if len(children) != 2 or not os.path.samefile('/proc/' + str(pid) + '/exe', exe):
            raise RuntimeError('identity mismatch')
        for target in [pid, *children]:
            if unit not in Path('/proc', str(target), 'cgroup').read_text():
                raise RuntimeError('wrong group')
        ctl('kill', '--kill-whom=main', '--signal=SIGKILL')
        until = time.monotonic() + 10
        while any(Path('/proc', str(p)).exists() for p in [pid, *children]):
            if time.monotonic() >= until:
                raise RuntimeError('orphan')
            time.sleep(.2)
        print('SIGKILL, child and grandchild reaped, part files', len(list(base.glob('*.part'))), flush=True)
    finally:
        subprocess.run(['systemctl', '--user', 'stop', unit], timeout=12, stderr=subprocess.DEVNULL)
