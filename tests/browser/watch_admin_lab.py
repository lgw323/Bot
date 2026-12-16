"""Opt-in, privileged ARM64 transition regression. See the independent Watch runbook.

Run from a trusted root-owned lab tree with the pinned operator pair, previous
pair, staging config and approved package. Use the installed legacy code as
read-only input. Both transition processes execute the actual operator under
systemd. Private mounts isolate paths and redirect service control to the
test-only broker. There is no API for stopping a named host service.
"""
from contextlib import closing, contextmanager, ExitStack
import fcntl
import grp
from http.server import BaseHTTPRequestHandler, HTTPServer
import importlib.util
import json
import os
from pathlib import Path
import pwd
import secrets
import shlex
import shutil
import socket
import socketserver
import sqlite3
import subprocess
import sys
import tempfile
from threading import Thread
import time

LEGACY = "r-a7efc6f413b614b7-87117c98238f8c1f"
APP = Path("/opt/discordbot/current")
PY = APP / ".venv/bin/python"
LAUNCHER = "/opt/watch-relay/watch_slot.py"
GROUP = "discordbot"
PACKAGE = "d93774123e01661b3f8ab646cc83280c606589f388fc1ca05fa2687b3668999b"
RUN = ["/usr/bin/systemd-run", "--quiet", "--collect"]
PROTECTION = ["ProtectSystem=strict", "ProtectHome=yes", "PrivateTmp=yes", "NoNewPrivileges=yes",
              "RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6", "LimitCORE=0"]
# Bound only inside the test operator mount namespaces. No real systemctl fallback.
SHIM = '''#!/usr/bin/python3 -IB
from pathlib import Path
import json, os, socket, signal, sys
with socket.socket(socket.AF_UNIX) as s:
    s.connect("BROKER")
    s.sendall(json.dumps([a for a in sys.argv[1:] if a != "--no-pager"]).encode())
    result = json.loads(s.recv(4096))
if result == "KILL":
    parent = os.getppid()
    cmd = Path(f"/proc/{parent}/cmdline").read_bytes().split(b"\\0")
    assert b"/opt/watch-relay/watch_slot.py" in cmd and b"install" in cmd
    os.kill(parent, signal.SIGKILL)
elif result is None:
    sys.exit(1)
else:
    print(result)
'''
BOOT = """import asyncio, sys
from pathlib import Path
sys.path.insert(0, "/opt/discordbot/current/app/src")
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.adapters.recovery import DataRecovery
from discordbot.storage.ports.contracts import DatabaseRequest, DatabaseConfig
async def init():
    file=Path(sys.argv[1])
    assert file.name == 'synthetic.db' and not file.exists()
    db=SqliteDatabase(DatabaseConfig(file))
    await DataRecovery(db).bootstrap(DatabaseRequest.within(10))
    await db.stop()
asyncio.run(init())
"""


def props(items):
    return ["--property=" + s for s in items]


def execute(args, *, ok=True, timeout=180):
    p = subprocess.run(args, capture_output=True, timeout=timeout)
    if ok and p.returncode:
        raise RuntimeError("lab process failed", p.returncode)
    return p


@contextmanager
def serving(server):
    with server:
        t = Thread(target=server.serve_forever, args=(.05,), daemon=True)
        t.start()
        try:
            yield
        finally:
            server.shutdown()
            t.join(5)


class Bot(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        self.send_response(200)
        self.end_headers()
        self.wfile.write(json.dumps(dict(service="discord-bot", release=LEGACY,
                                         live=True, ready=True)).encode())


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        self.request.sendall(self.server.reply(self.request))


class Lab:
    def __init__(self, root, source, slot):
        self.root, self.source, self.slot = root, source, slot
        self.unit = root.name.lower() + ".service"
        self.home = root / "slots"
        self.var = root / "var"
        self.data = self.var / "data"
        self.db = self.data / "synthetic.db"
        self.etc = root / "etc"
        self.pending = self.home / "pending.json"
        self.active = self.home / "active.json"
        self.marker = self.var / "backups/latest.json"
        self.lock = root / "controller/controller.lock"
        self.script = self.home / "watch_slot.py"
        self.package = root / "a.tar.gz"
        self.alternate = root / "b.tar.gz"
        self.uid = pwd.getpwnam(GROUP).pw_uid
        self.gid = grp.getgrnam(GROUP).gr_gid
        self.key = secrets.token_hex(32)
        self.cap = secrets.token_hex(32)
        self.fault = None
        self.step = "prepare"
        self.tests = []
        self.starts = 0
        self.control = root / "control.sock"
        self.bus = root / "broker.sock"
        self.shim = root / "manager"
        self.base = ["BindPaths=" + str(self.home) + ":/opt/watch-relay",
                     "BindPaths=" + str(self.var) + ":/var/lib/discordbot",
                     "BindReadOnlyPaths=" + str(self.etc) + ":/etc/discordbot"]
        self.isolation = self.base + [
            "BindPaths=" + str(root / "controller") + ":/opt/discordbot-approved-promotions",
            "BindReadOnlyPaths=" + str(self.shim) + ":/usr/bin/systemctl",
            "ReadWritePaths=" + str(self.data),
            "ExecStartPre=/usr/bin/cmp -s " + str(self.shim) + " /usr/bin/systemctl",
            "ExecStartPre=/usr/bin/cmp -s " + str(self.script) + " " + LAUNCHER]

    def prepare(self, stack):
        root = self.root
        for path in (root, self.home, self.var, self.etc, self.data, self.marker.parent,
                     root / "controller", self.var / "state", self.var / "audit", self.var / "cache"):
            path.mkdir(exist_ok=True)
            os.chown(path, 0, self.gid)
            path.chmod(0o2750)
        os.chown(self.data, self.uid, self.gid)
        self.lock.touch(mode=0o600)
        (self.var / "operations.lock").touch(mode=0o600)
        (self.etc / "approved-timers.py").write_text("raise SystemExit(1)\n")
        self.shim.write_text(SHIM.replace("BROKER", str(self.bus)))
        self.shim.chmod(0o500)
        self.marker.write_text("{}")
        self.marker.chmod(0o640)
        self.script.write_bytes((self.source / "watch_slot.py").read_bytes())
        self.script.chmod(0o550)
        self.slot.verify_legacy(APP)
        assert APP.resolve() == APP.parent / "releases" / LEGACY
        shutil.copyfile(self.source / "review.tar.gz", self.package)
        assert self.slot.digest(self.package) == PACKAGE
        with tempfile.TemporaryDirectory(dir=root) as tmp:
            image = Path(tmp)
            self.a = self.slot.unpack(self.package, PACKAGE, image)
            (image / "WatchRelay.pdb").unlink()
            self.b = self.slot.pack(image, self.alternate)["release"]
            assert self.b != self.a
        for path, reply in ((self.control, lambda _: self.key.encode()),
                            (root / "cap.sock", lambda _: self.cap.encode()),
                            (root / "invalid.sock", lambda _: bytes([255]) * 32),
                            (self.bus, self.reply)):
            server = socketserver.UnixStreamServer(str(path), Handler)
            server.reply = reply
            stack.enter_context(serving(server))
        bot = HTTPServer(("127.0.0.1", 0), Bot)
        stack.enter_context(serving(bot))
        cfg = json.loads((self.source / "config.example.json").read_bytes())
        assert cfg["environment"] == "staging" and cfg["public_origin"] == "https://watch.example.invalid"
        with ExitStack() as ports:
            for k in ("public", "control", "watch_health"):
                sock = ports.enter_context(socket.socket())
                sock.bind(("127.0.0.1", 0))
                cfg["ports"][k] = sock.getsockname()[1]
            cfg["ports"]["discord_health"] = bot.server_port
        cfg["paths"].update(database=str(self.db), backups=str(self.marker.parent))
        self.port = cfg["ports"]["control"]
        self.host = self.slot.Host(cfg["ports"], self.db, self.key)
        conf = self.etc / "config.json"
        conf.write_text(json.dumps(cfg))
        conf.chmod(0o640)
        self.web = self.base + PROTECTION + ["User=" + GROUP, "Group=" + GROUP, "UMask=0077",
                     "ReadWritePaths=" + str(self.data), "ReadWritePaths=/var/lib/discordbot/data",
                     "WorkingDirectory=/var/lib/discordbot", "RuntimeMaxSec=900",
                     "LoadCredential=control_key:" + str(self.control),
                     "LoadCredential=capability_key:" + str(root / "cap.sock")]
        self.step = "synthetic_database"
        execute(RUN + ["--wait", "--pipe"] + props(self.web) + [str(PY), "-IB", "-c", BOOT, str(self.db)])
        with closing(sqlite3.connect(self.db)) as c:
            c.execute("INSERT INTO music_settings(guild_id,volume) VALUES(101,0.5)")
            c.commit()
        self.step = "python_start"
        self.start()
        self.check(LEGACY)

    def start(self):
        self.starts += 1
        execute(RUN + ["--unit=" + self.unit] + props(self.web) + [str(PY), "-IB", LAUNCHER, "launch"])

    def stop(self):
        assert self.unit.startswith("watch-recovery-lab-")
        execute(["systemctl", "stop", self.unit], ok=False, timeout=95)
        assert self.show("MainPID") == "0"

    def show(self, field):
        assert field in ("MainPID", "ActiveState")
        return execute(["systemctl", "show", self.unit, "-p", field, "--value"]).stdout.decode().strip()

    def reply(self, stream):
        args = json.loads(stream.recv(2048))
        action, unit, *extra = args
        val = None
        if action == "show":
            field = extra[1]
            if unit == "discord-bot.service" and field == "MainPID":
                val = str(os.getpid())
                if self.fault == "after_gate" and self.pending.exists():
                    assert self.draining()
                    val = "KILL"
            elif unit == "watch-web.service":
                if field == "ExecStart":
                    val = LAUNCHER + " launch"
                else:
                    val = self.show(field)
                    if (self.fault == "after_commit" and self.pending.exists()
                            and json.loads(self.active.read_bytes())["current"] == self.b):
                        assert self.draining()
                        val = "KILL"
            elif unit in ("discordbot-manual.service", "discordbot-update.service", "discordbot-backup.service"):
                val = "inactive" if field == "ActiveState" else "/opt/pi-rollback/discordbot-watch/promote_approved_fix.py timer-ready"
        elif unit == "watch-web.service" and action == "stop":
            self.stop()
            val = "KILL" if self.fault == "after_stop" else ""
        elif unit == "watch-web.service" and action == "start":
            if self.fault == "start_failure":
                self.fault = None
            else:
                self.start()
                val = ""
        if val == "KILL":
            self.fault = None
        return json.dumps(val).encode()

    def draining(self):
        return self.slot.signed(self.port, self.key, "drain_status", {})["draining"]

    def check(self, release):
        deadline = time.monotonic() + 40
        while True:
            try:
                self.host.check(release)
                break
            except (OSError, ValueError):
                if time.monotonic() > deadline or self.show("MainPID") == "0":
                    raise
                time.sleep(.25)
        assert not self.pending.exists() and self.db.stat().st_uid == self.uid
        if release != LEGACY:
            assert not self.draining() and self.slot.inventory(self.home / release) == release
            assert json.loads(self.active.read_bytes())["current"] == release
        with closing(sqlite3.connect(self.db.as_uri()+"?mode=ro", uri=True)) as conn:
            assert conn.execute("SELECT 1 FROM v2_watch_owner WHERE lease>?", (time.time(),)).fetchone()
            assert conn.execute("PRAGMA integrity_check").fetchall() == [("ok",)]
            assert conn.execute("SELECT volume FROM music_settings WHERE guild_id=101").fetchone() == (0.5,)
        assert not list(self.home.glob("stage-*"))

    def run(self, name, action, current=None, *, fault=None, previous=False, credential="ok",
            post_credential="ok", direct=False, fail=False):
        self.step = name
        self.fault = fault
        prefix = "previous-" if previous else ""
        if self.script.read_bytes() != (self.source / (prefix + "watch_slot.py")).read_bytes():
            self.script.write_bytes((self.source / (prefix + "watch_slot.py")).read_bytes())
        self.script.chmod(0o550)
        text = (self.source / (prefix + "watch-transition.service")).read_text().replace("\\\n", " ")
        entries = [s.split("=", 1) for s in text.splitlines() if "=" in s and not s.startswith("#")]
        unit = dict(entries)
        args = [action]
        if action != "reconcile":
            args += ["--bot", LEGACY, "--current", current, "--verified-marker-sha256",
                     "0" * 64 if name == "preflight_failure" else self.slot.digest(self.marker)]
            if action in ("bootstrap", "install"):
                package = self.package if action == "bootstrap" else self.alternate
                args += ["--archive", str(package), "--sha256", self.slot.digest(package)]
        request = self.root / "request.env"
        request.write_text("WATCH_ARGS=" + " ".join(args) + "\n")
        assert unit["ExecStart"].endswith(LAUNCHER + " $WATCH_ARGS")

        def adapt(prop, key):
            if prop.startswith("LoadCredential="):
                if key == "none":
                    return None
                f = {"ok": self.control, "invalid": self.root / "invalid.sock",
                     "absent": self.root / "missing.sock"}[key]
                return "LoadCredential=control_key:" + str(f)
            return prop.replace("=/opt/watch-relay/pending.json", "=" + str(self.pending)).replace(
                "=-/opt/watch-relay/request.env", "=" + str(request))

        main = [adapt(k + "=" + v, credential) for k, v in entries
                if k not in ("Description", "After", "ExecStart", "ExecStopPost")]
        main = [x for x in main if x] + self.isolation
        if not direct:
            post = shlex.split(unit["ExecStopPost"])
            if not previous:
                assert post[0] == "/usr/bin/systemd-run" and post[-2:] == [LAUNCHER, "reconcile"]
                child = post.index("/usr/bin/python3")
                post = [adapt(v, post_credential) for v in post[:child]] + props(self.isolation) + post[child:]
            main.append("ExecStopPost=" + shlex.join(post))
        unit_name = self.root.name + "-" + name + ".service"
        cmd = RUN + ["--unit=" + unit_name, "--wait", "--pipe"] + props(main)
        result = execute(cmd + shlex.split(unit["ExecStart"]), ok=False)
        self.tests.append(dict(case=name, exit=result.returncode, pending=self.pending.exists(),
                               starts=self.starts, injected=fault is not None and self.fault is None))
        for token in ("FileNotFoundError", "PermissionError", "ValueError", "CalledProcessError",
                      "lock busy", "credential directory missing", "control credential unreadable",
                      "Failed to parse", "Failed to start", "NAMESPACE", "EXEC", "KILL", "SIGKILL"):
            if token.encode() in result.stderr + result.stdout:
                self.tests[-1].setdefault("diagnostics", []).append(token)
        if previous:
            assert result.returncode != 0 and b"FileNotFoundError" in result.stderr + result.stdout
            return result
        assert (result.returncode != 0) == fail and self.fault is None
        if fault and fault != "start_failure":
            # systemd-run --wait can return 255 for a killed process. Verify PID 1's
            # exit record for this unique unit instead of inferring a signal from it.
            execute(["journalctl", "--sync"])
            events = execute(["journalctl", "-b", "_PID=1", "UNIT=" + unit_name,
                              "-o", "json", "--output-fields=EXIT_CODE,EXIT_STATUS"])
            records = [json.loads(line) for line in events.stdout.splitlines()]
            assert any(e.get("EXIT_CODE") == "killed" and e.get("EXIT_STATUS") == "9" for e in records)
            self.tests[-1]["signal"] = "SIGKILL"
        if credential in ("none", "invalid") and fail:
            assert b"control credential unreadable" in result.stderr or b"credential directory missing" in result.stderr
        if name == "lock_contention":
            assert b"lock busy" in result.stderr
        return result

    def scenarios(self):
        self.run("before_no_pending", "reconcile", previous=True, fail=True)
        self.run("no_pending", "reconcile")
        self.run("no_pending_without_key", "reconcile", direct=True, credential="none")
        self.run("preflight_failure", "bootstrap", LEGACY, fail=True)
        self.check(LEGACY)
        self.run("bootstrap", "bootstrap", LEGACY)
        self.check(self.a)
        self.run("python_rollback", "rollback", self.a)
        self.check(LEGACY)
        assert json.loads(self.active.read_bytes())["current"] == LEGACY
        self.run("second_bootstrap", "bootstrap", LEGACY)
        self.check(self.a)
        starts = self.starts
        self.run("after_gate", "install", self.a, fault="after_gate", fail=True)
        self.check(self.a)
        assert self.starts == starts
        self.run("after_stop", "install", self.a, fault="after_stop", fail=True)
        self.check(self.a)
        self.run("start_failure", "install", self.a, fault="start_failure", fail=True)
        self.check(self.a)
        self.run("post_key_unavailable", "install", self.a, fault="after_gate",
                 post_credential="absent", fail=True)
        assert self.pending.is_file() and self.draining()
        saved = self.pending.read_bytes(), self.active.read_bytes(), self.starts
        for mode in ("none", "invalid"):
            self.run("credential_" + mode, "reconcile", direct=True, credential=mode, fail=True)
            assert self.pending.is_file() and self.draining()
        with self.lock.open("rb") as busy:
            fcntl.flock(busy, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.run("lock_contention", "reconcile", direct=True, fail=True)
        assert saved == (self.pending.read_bytes(), self.active.read_bytes(), self.starts)
        self.run("retry_reconcile", "reconcile")
        self.check(self.a)
        self.run("duplicate", "reconcile")
        assert saved[2] == self.starts
        self.check(self.a)
        self.run("after_commit", "install", self.a, fault="after_commit", fail=True)
        self.check(self.b)
        assert self.slot.digest(self.home / (self.a + ".tar.gz")) == json.loads(
            self.active.read_bytes())["previous"]["sha256"]
        self.run("previous_csharp", "rollback", self.b)
        self.check(self.a)
        assert len(list(self.home.glob("*.tar.gz"))) == 1


def test(source):
    assert __debug__ and os.geteuid() == 0 and sys.flags.isolated and sys.dont_write_bytecode
    assert source.is_dir() and source.stat().st_uid == 0 and not source.stat().st_mode & 0o022
    os.umask(0o077)
    spec = importlib.util.spec_from_file_location("slot", source / "watch_slot.py")
    slot = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(slot)
    report = {"passed": False}
    with tempfile.TemporaryDirectory(dir="/opt", prefix="watch-recovery-lab-") as tmp:
        lab = Lab(Path(tmp), source, slot)
        report["cases"] = lab.tests
        with ExitStack() as stack:
            try:
                lab.prepare(stack)
                lab.scenarios()
                report["passed"] = True
            except Exception as error:
                import traceback
                report.update(case=lab.step, error=type(error).__name__,
                              lines=[f.lineno for f in traceback.extract_tb(error.__traceback__)])
            finally:
                lab.stop()
    report["clean"] = not Path(tmp).exists()
    print(json.dumps(report), flush=True)
    return report["passed"]


if __name__ == "__main__":
    sys.exit(0 if test(Path(__file__).resolve().parent) else 1)
