"""Initialize the Pi updater's local approved source from the live release bundle."""

import argparse
import ctypes
import errno
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile


COMMIT = "22d53d291706d07e6e5f0d5b610b974123ee49cd"
REF = "refs/heads/approved"
CONFIG = Path("/etc/discordbot")
BUNDLE = CONFIG / "approved-source.bundle"
POLICY = CONFIG / "update.json"
MIRROR = Path("/var/lib/discordbot/source")
MANIFEST = Path("/opt/discordbot/current/manifest.json")
GIT_ENV = {
    "PATH": "/usr/bin:/bin", "LC_ALL": "C", "HOME": "/nonexistent",
    "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null",
    "GIT_TERMINAL_PROMPT": "0", "GIT_ALLOW_PROTOCOL": "file",
}
POLICY_DATA = {"repository": str(MIRROR), "ref": REF}


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def git(repo: Path, *args: str) -> str:
    result = subprocess.run(
        ["/usr/bin/git", "-c", "core.hooksPath=/dev/null", *args], cwd=repo,
        env=GIT_ENV, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        text=True, check=False, timeout=120,
    )
    require(result.returncode == 0, f"git {args[0]} failed")
    return result.stdout.strip()


def verify_bundle(bundle: Path, empty_root: Path) -> None:
    git(empty_root, "init", "--bare", "--template=", "--quiet", ".")
    require(git(empty_root, "bundle", "list-heads", str(bundle)) == f"{COMMIT} {REF}",
            "bundle must advertise only the approved live commit and branch")
    git(empty_root, "bundle", "verify", str(bundle))
    git(empty_root, "-c", "fetch.fsckObjects=true", "fetch", "--no-tags",
        str(bundle), f"{REF}:{REF}")
    require(git(empty_root, "rev-parse", "--verify", REF + "^{commit}") == COMMIT,
            "bundle did not provide the approved commit")
    git(empty_root, "fsck", "--strict", "--no-dangling")


def file_digest(path: Path) -> bytes:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").digest()


def installed_file(path: Path, gid: int) -> bool:
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    require(stat.S_ISREG(info.st_mode) and info.st_uid == 0 and info.st_gid == gid
            and stat.S_IMODE(info.st_mode) == 0o640, f"unexpected owner or mode for {path}")
    return True


def publish_file(prepared: Path, destination: Path, gid: int) -> None:
    os.chown(prepared, 0, gid)
    prepared.chmod(0o640)
    try:
        os.link(prepared, destination)
    except FileExistsError:
        require(installed_file(destination, gid) and file_digest(prepared) == file_digest(destination),
                f"existing {destination} differs, refusing to replace it")


def rename_new_directory(source: Path, destination: Path) -> None:
    # A plain POSIX rename can replace another operator's empty source directory.
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.renameat2(-100, os.fsencode(source), -100, os.fsencode(destination), 1) != 0:
        code = ctypes.get_errno()
        if code != errno.EEXIST:
            raise OSError(code, os.strerror(code))


def mirror_config() -> str:
    return ('[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = true\n'
            f'[remote "origin"]\n\turl = {BUNDLE}\n\tfetch = {REF}:refs/remotes/origin/approved\n')


def verify_mirror() -> None:
    info = MIRROR.lstat()
    require(stat.S_ISDIR(info.st_mode) and info.st_uid == os.geteuid()
            and not info.st_mode & 0o077, "unexpected source directory owner or mode")
    config = MIRROR / "config"
    require(stat.S_ISREG(config.lstat().st_mode) and config.read_text() == mirror_config(),
            "existing mirror has a different configuration")
    require(git(MIRROR, "rev-parse", "--is-bare-repository") == "true", "source is not bare")
    git(MIRROR, "fetch", "--no-tags", "origin", REF)
    require(git(MIRROR, "rev-parse", "--verify", "FETCH_HEAD^{commit}") == COMMIT,
            "worker fetch did not resolve the approved live release")


def prepare_mirror(uid: int, gid: int) -> None:
    # Never run Git as root in the service user's writable tree.
    pid = os.fork()
    if pid == 0:
        try:
            os.setgroups([])
            os.setgid(gid)
            os.setuid(uid)
            os.chdir("/")
            os.umask(0o077)
            if not os.path.lexists(MIRROR):
                with tempfile.TemporaryDirectory(dir=MIRROR.parent, prefix=".approved-source-") as temp:
                    repo = Path(temp) / "mirror"
                    repo.mkdir(mode=0o700)
                    git(repo, "init", "--bare", "--template=", "--quiet", ".")
                    (repo / "config").write_text(mirror_config())
                    rename_new_directory(repo, MIRROR)
            verify_mirror()
        except Exception as exc:
            print(f"source mirror: {exc}", file=sys.stderr, flush=True)
            os._exit(1)
        os._exit(0)
    _, status = os.waitpid(pid, 0)
    require(os.waitstatus_to_exitcode(status) == 0, "deploy-user mirror verification failed")


def initialize(source: Path) -> None:
    import grp
    import pwd

    require(os.geteuid() == 0, "run as root on the Pi")
    gid = grp.getgrnam("discordbot").gr_gid
    uid = pwd.getpwnam("discordbot-deploy").pw_uid
    info = CONFIG.lstat()
    require(stat.S_ISDIR(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o022,
            "configuration directory must be root-owned and protected from other writers")
    require(json.loads(MANIFEST.read_bytes())["commit"] == COMMIT,
            "live release has changed since approval")
    policy_exists = installed_file(POLICY, gid)
    if policy_exists:
        require(POLICY.stat().st_size <= 8192 and json.loads(POLICY.read_bytes()) == POLICY_DATA,
                "existing update policy differs")
    os.umask(0o077)
    with tempfile.TemporaryDirectory(dir=CONFIG, prefix=".approved-source-") as work:
        root = Path(work)
        staged = root / "approved.bundle"
        fd = os.open(source, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
        with os.fdopen(fd, "rb") as incoming, staged.open("xb") as output:
            info = os.fstat(incoming.fileno())
            require(stat.S_ISREG(info.st_mode) and 0 < info.st_size <= 128 * 1024**2,
                    "input must be a regular Git bundle under 128 MiB")
            shutil.copyfileobj(incoming, output)
        verify_dir = root / "verify"
        verify_dir.mkdir()
        verify_bundle(staged, verify_dir)
        publish_file(staged, BUNDLE, gid)
        prepare_mirror(uid, gid)
        if not policy_exists:
            policy = root / "update.json"
            policy.write_text(json.dumps(POLICY_DATA) + "\n")
            publish_file(policy, POLICY, gid)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    args = parser.parse_args()
    try:
        initialize(args.bundle)
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        sys.exit(f"Approved source setup stopped: {error}")
    print(f"Approved local source verified at {COMMIT}")
