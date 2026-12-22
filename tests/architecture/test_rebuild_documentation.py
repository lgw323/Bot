"""Check the actual documentation tree, including instructions outside docs/."""
from __future__ import annotations

import re
import subprocess
from pathlib import Path
from urllib.parse import unquote, urlsplit

import pytest

ROOT = Path(__file__).resolve().parents[2]
LINK = re.compile(r"!?\[[^]]*\]\(([^)]+)\)")
HEADING = re.compile(r"^#{1,6}\s+(.+?)\s*$", re.MULTILINE)


def _anchor(text: str) -> str:
    value = re.sub(r"[`*_~]", "", text.strip().casefold())
    return re.sub(r"[^\w\- ]", "", value).replace(" ", "-")


def _check(root: Path, documents: set[str]) -> None:
    pending = [root / "README.md"]
    seen = set()
    while pending:
        path = pending.pop()
        if path in seen:
            continue
        seen.add(path)
        assert path.is_file(), f"missing document: {path.name}"
        for target in LINK.findall(path.read_text(encoding="utf-8")):
            link = urlsplit(target.strip().strip("<>"))
            if link.scheme:
                continue
            dest = (path.parent / unquote(link.path)).resolve() if link.path else path
            assert dest.is_relative_to(root) and dest.exists(), f"{path.name}: missing {target}"
            if dest.suffix.lower() == ".md":
                assert dest.relative_to(root).as_posix() in documents, f"untracked document: {target}"
                pending.append(dest)
                if link.fragment:
                    heads = HEADING.findall(dest.read_text(encoding="utf-8"))
                    assert unquote(link.fragment).casefold() in map(_anchor, heads), f"missing anchor: {target}"
    unreachable = documents - {p.relative_to(root).as_posix() for p in seen}
    assert not unreachable, f"unreachable documents: {sorted(unreachable)}"


def test_verification_assets_are_in_the_source_tree() -> None:
    tools = ROOT / "scripts/review/rebuild"
    assert (tools / "a8r4-test-runner.py").is_file()
    assert (tools / "import_probe_guard.py").is_file()
    assert (ROOT / "tests/fixtures/a9-local-example.UNAPPROVED.json").is_file()
    assert not list((ROOT / "docs").rglob("*.py"))


def test_project_documents_are_reachable() -> None:
    files = subprocess.check_output(["git", "ls-files", "-z", "*.md"], cwd=ROOT)
    documents = set(files.decode("utf-8").rstrip("\0").split("\0"))
    assert {"README.md", "AGENTS.md", "CHANGELOG.md", "docs/product-spec.md", "docs/operations.md",
            "deploy/runbooks/approved-operators.md", "deploy/runbooks/watch-independent.md",
            "watch-server/README.md"} <= documents
    _check(ROOT, documents)


def test_heading_anchor_preserves_spaces_around_removed_punctuation() -> None:
    assert _anchor("Final completion verdict — 2026-09-20") == "final-completion-verdict--2026-09-20"


def test_links_allow_cycles_and_korean_headings(tmp_path: Path) -> None:
    (tmp_path / "README.md").write_text("[Go](a.md#사용-방법)", encoding="utf-8")
    (tmp_path / "a.md").write_text("# 사용 방법\n[Back](README.md)", encoding="utf-8")
    _check(tmp_path.resolve(), {"README.md", "a.md"})


@pytest.mark.parametrize("link,reason", [
    ("missing.md", "missing"), ("a.md#unknown", "missing anchor"),
    ("#unknown", "missing anchor"), ("README.md", "unreachable"), ("../README.md", "missing"),
])
def test_reject_invalid_routes(tmp_path: Path, link: str, reason: str) -> None:
    (tmp_path / "README.md").write_text(f"[Go]({link})", encoding="utf-8")
    (tmp_path / "a.md").write_text("[Self](a.md)", encoding="utf-8")
    with pytest.raises(AssertionError, match=reason):
        _check(tmp_path.resolve(), {"README.md", "a.md"})
