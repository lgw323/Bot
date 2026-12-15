"""Code-only archive candidate. No operational path, scheduler, deploy or delete command."""
import hashlib
import os
from pathlib import PurePosixPath
import re
import shutil
import stat
import tarfile


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def member(name):
    path = PurePosixPath(name)
    require(path.parts and path.as_posix() == name and ":" not in name and "\\" not in name
            and ".." not in path.parts and path.parts[0] in {"app", ".venv", "manifest.json", "dependencies.lock"},
            "invalid archive path")
    require(path.name not in {".env", "config.json", "credentials", "operations.lock"}
            and path.suffix.lower() not in {".db", ".sqlite", ".sqlite3", ".key", ".enc"}, "non-release file")


def validate(store, release, trusted_manifest):
    require(re.fullmatch("r-[a-f0-9]{16}-[a-f0-9]{16}", release), "release id")
    path = store.path(release)
    require(sha(path / "manifest.json") == trusted_manifest, "manifest not approved")
    value = store.validate(release)
    require(release == "r-" + value["commit"][:16] + "-" + value["dependency_hash"][:16]
            and value["schema_min"] == value["schema_max"] == 5, "incompatible release")
    return value


def pack(store, release, trusted_manifest, output):
    """Write one new candidate outside the installation root. Never replace the trusted copy."""
    value = validate(store, release, trusted_manifest)
    root = store.path(release)
    require(not output.resolve().is_relative_to(store.root.resolve()), "outside install root required")
    with tarfile.open(output, "x:gz", compresslevel=5) as tar:
        for path in sorted(root.rglob("*")):
            name = path.relative_to(root).as_posix()
            member(name)
            mode = path.lstat().st_mode
            require(stat.S_ISDIR(mode) or (stat.S_ISREG(mode) and path.stat().st_nlink == 1 and
                    (name == "manifest.json" or name in value["files"])), "unexpected file or link")
            tar.add(path, arcname=name, recursive=False)
    return dict(release=release, manifest=trusted_manifest, archive=sha(output),
                root_mode=stat.S_IMODE(root.stat().st_mode) & 0o777)


def unpack(archive, receipt, staging):
    """staging must be a new private, disposable ReleaseStore. Never overwrite a slot."""
    require(sha(archive) == receipt["archive"], "archive hash mismatch")
    release = receipt["release"]
    require(re.fullmatch("r-[a-f0-9]{16}-[a-f0-9]{16}", release), "release id")
    root = staging.path(release)
    root.mkdir(mode=0o700, parents=True, exist_ok=False)
    modes = []
    size = 0
    with tarfile.open(archive, "r:gz") as tar:
        for index, entry in enumerate(tar):
            member(entry.name)
            size += entry.size
            require(index < 100000 and 0 <= size <= 1024**3, "archive limit")
            dest = root.joinpath(*PurePosixPath(entry.name).parts)
            if entry.isdir():
                dest.mkdir(mode=0o700)
            else:
                require(entry.isreg() and not entry.issparse(), "not a regular file")
                with tar.extractfile(entry) as src, dest.open("xb") as dst:
                    shutil.copyfileobj(src, dst)
            modes.append((dest, entry.mode & 0o777))
    for dest, mode in reversed(modes):
        os.chmod(dest, mode)
    os.chmod(root, receipt["root_mode"] & 0o777)
    return validate(staging, release, receipt["manifest"])
