"""Isolated unprivileged previous-release restorer. Never alters current or any existing install."""
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys


def need(ok, reason):
    if not ok:
        raise ValueError(reason)


def restore(previous, current, wheel, target, anchor):
    need(os.geteuid() != 0 and sys.flags.isolated, "requires isolated deploy user")
    need(re.fullmatch("[0-9a-f]{40}", previous) and re.fullmatch("[0-9a-f]{40}", current)
         and previous != current and re.fullmatch("[0-9a-f]{64}", wheel), "arguments")
    release = "r-" + previous[:16] + "-" + wheel[:16]
    active = "r-" + current[:16] + "-" + wheel[:16]
    need(anchor.name == active and anchor.resolve(strict=True)==anchor, "anchor")
    need(target.resolve(strict=True)==target and not any((target/"releases").iterdir()), "not empty")
    helpers = Path(__file__).resolve().parent
    depot=Path(sys.argv[6])
    need(depot.parent==helpers/"slots" and depot.resolve(strict=True)==depot and
         re.fullmatch("[0-9a-f]{32}",depot.name) and depot.stat().st_uid==0 and
         not depot.stat().st_mode & 0o022,"unsafe slot")
    archive = depot/(release+".tar.gz")
    receipt = json.loads((depot/(release+".json")).read_bytes())
    need(receipt["release"]==release and receipt["root_mode"]==0o550 and receipt["for_commit"]==current,
         "receipt does not match this transition")
    need(hashlib.sha256((helpers/"release_archive.py").read_bytes()).hexdigest() ==
         "240e9a66741fda4f1f5dfcfd0664dfd24c50bb142f6adf134e3bfec900c00467", "helper changed")
    sys.path[:0] = [str(helpers), str(anchor/"app/src")]
    from release_archive import unpack
    from discordbot.operations.adapters.filesystem import ReleaseStore
    store = ReleaseStore(target)
    manifest = unpack(archive, receipt, store)
    need(manifest["commit"]==previous and manifest["dependency_hash"]==wheel, "wrong image")
    restored=store.path(release)
    for p in (restored,*restored.rglob("*")):
        meta=p.lstat()
        mode=stat.S_IMODE(meta.st_mode)
        need(meta.st_uid==os.geteuid() and meta.st_gid==os.getegid()
             and mode in (0o440,0o550) and (p.is_dir() or p.is_file()), "owner or mode")
        fd=os.open(p,os.O_RDONLY|os.O_NOFOLLOW)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
    python=restored/".venv/bin/python"
    need(python.resolve(strict=True)==python and python.is_file(), "interpreter")
    env={"PATH":"/usr/bin:/bin","HOME":"/nonexistent","PIP_CONFIG_FILE":"/dev/null","PIP_NO_INDEX":"1",
         "PIP_DISABLE_PIP_VERSION_CHECK":"1","PYTHON_DOTENV_DISABLED":"1"}
    for args in (["-m","pip","check"],
                 ["-c","import sys,pathlib;sys.path.insert(0,str(pathlib.Path(sys.executable).resolve().parents[2]/'app/src'));"
                       "import discord,nacl.bindings,discordbot.composition.production_discord,discordbot.watch.adapters.writer"]):
        subprocess.run([str(python),"-IB",*args],cwd=restored,env=env,timeout=90,check=True,
                       stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)


if __name__=="__main__":
    try:
        restore(sys.argv[1],sys.argv[2],sys.argv[3],Path(sys.argv[4]),Path(sys.argv[5]))
    except Exception as exc:
        print("restore_failure",type(exc).__name__,exc.__traceback__.tb_next.tb_lineno if exc.__traceback__.tb_next else 0,flush=True)
        raise SystemExit(1)

