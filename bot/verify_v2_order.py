"""Offline Linux rehearsal. Pinned deployment adapters plus the isolated V2 writer."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent if (HERE.parent / "deploy").is_dir() else HERE / ".artifacts/integration/DiscordBot"


def replace_once(source, old, new):
    if source.count(old) != 1:
        raise RuntimeError("reference contract changed")
    return source.replace(old, new)


def rehearse():
    if not __debug__ or os.name != "posix" or not sys.flags.isolated:
        raise RuntimeError("use python3 -IB")
    sys.path.insert(0, str(ROOT))
    from deploy.tools import build_operator_assets as assets

    with tempfile.TemporaryDirectory(prefix="v2-order-", dir="/var/tmp") as directory:
        stage = Path(directory)
        assets.artifacts()
        assets.build_adapters(stage / "pinned")
        src = stage / "pinned/src"
        shutil.copytree(ROOT / "src/discordbot", stage / "discordbot",
                        ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
        shutil.copytree(src / "discordbot", stage / "discordbot", dirs_exist_ok=True)
        for name in ("rotation.py", "retry.py", "backup.py"):
            body = (ROOT / "deploy/tools/backup_rotation" / name).read_text(encoding="utf8")
            if name == "backup.py":
                body = replace_once(body, 'sys.path[:0] = [str(BASE / "src"), str(BASE / "site")]', '')
            (stage / name).write_text(body, encoding="utf8")
        drill = (ROOT / "scripts/tests/backup_drill.py").read_text(encoding="utf8")
        drill = replace_once(drill, "INSERT INTO favorites VALUES(1,'fixture','test');",
                             "INSERT INTO favorites(rowid,user_id,url,title) VALUES(1152921504606846977,1,'fixture','test');")
        drill = replace_once(drill, "assert db.execute('SELECT volume", """assert db.execute('SELECT rowid FROM favorites').fetchone()==(1152921504606846977,)
                    assert db.execute('SELECT volume""")
        drill = replace_once(drill, "database=base/'fake.db'", "database=base/'data/bot_database.db'")
        drill = replace_once(drill, "    async def init():", """    cfg.database.parent.mkdir()
    (cfg.state / 'csharp.lock').touch()
    state_files = {'guilds.json': b'{"Version":1,"Management":8,"Servers":[{"Guild":7,"Approved":true}]}',
                   'guild-9/music_state.json': b'{"9":{"queue":[]}}',
                   'codex/codex-alerts.json': b'{"Version":1,"Cases":[]}'}
    for name, content in state_files.items():
        item = cfg.state / name
        item.parent.mkdir(exist_ok=True)
        item.write_bytes(content)
    async def init():""")
        drill = replace_once(drill, "assert db.execute('SELECT rowid FROM favorites')", """from discordbot.storage.adapters.worker_state import collect, restore_pair
                    from discordbot.storage.adapters.recovery import RecoveryCandidate
                    with tempfile.TemporaryDirectory(dir=base) as scratch:
                        folder = Path(scratch) / 'pair'
                        await restore_pair(DataRecovery(isolated), RecoveryCandidate(source / (i + '.enc'), key),
                                           folder, DatabaseRequest.within(10))
                        assert collect(folder / 'state') == state_files
                    assert db.execute('SELECT rowid FROM favorites')""")
        (stage / "backup_drill.py").write_text("import tempfile\n"+drill, encoding="utf8")
        subprocess.run([sys.executable, "-IB", "-c",
                        "import sys;sys.path.insert(0,'.');import runpy;runpy.run_module('backup_drill',run_name='__main__')"],
                       cwd=stage, env={"PATH": os.environ["PATH"], "HOME": str(stage), "TMPDIR": str(stage),
                                       "GIT_ALLOW_PROTOCOL": "file", "GIT_TERMINAL_PROMPT": "0"},
                       check=True, timeout=180)


if __name__ == "__main__":
    rehearse()
