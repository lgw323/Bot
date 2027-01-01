"""Compare a fresh pi-status sample with local Worker receipts and dated documentation."""
import csv
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
SHA = re.compile(r"[a-f0-9]{40}")
RELEASE = re.compile(r"r-([a-f0-9]{16})-[a-f0-9]{16}")


def snapshot(text: str, *, private: bool = False) -> list[tuple[str, ...]]:
    sections = re.split(r"^## Worker 운영 스냅샷 *$", text, flags=re.M)
    if len(sections) != 2:
        raise ValueError
    block = re.split(r"^## ", sections[1], flags=re.M)[0]
    pattern = r"^\| (실행|직전) \| `([a-f0-9]{12})` \|"
    if private:
        pattern += r" `([^`\n]+)` \|"
    rows = re.findall(pattern + "$", block, re.M)
    if [r[0] for r in rows] != ["실행", "직전"]:
        raise ValueError
    return [row[1:] for row in rows]


def changes(text: str) -> tuple[list[str], list[str]]:
    pending, released = [], []
    parts = re.split(r"^## (.+)$", text, flags=re.M)
    for title, body in zip(parts[1::2], parts[2::2]):
        if title != "미배포" and not re.fullmatch(r"\d{4}-\d\d-\d\d", title):
            continue
        target = pending if title == "미배포" else released
        target.extend(line[2:].split(". ", 1)[0].rstrip(".") for line in body.splitlines() if line.startswith("- "))
    return pending, released


def compare(sample: dict, job: dict, prior: dict, result: dict, registry: list[dict],
            public: str, private: str, original: str, changelog: str) -> tuple[int, str]:
    release = sample["releases"]
    data = release["data"]
    proof = data["protected"]
    now = datetime.now(timezone.utc)
    if (sample["services"]["state"] != "sampled" or release["state"] != "sampled" or proof["state"] != "fresh" or
            not 0 <= proof["age_s"] <= 180 or
            any(not 0 <= (now - datetime.fromisoformat(t)).total_seconds() <= 180
                for t in (sample["services"]["at"], release["at"], proof["collected"])) or
            proof["transaction"] != "settled" or data["active_jobs"] != 0 or
            any(proof[k] is not False for k in ("bot_pending", "watch_pending", "building")) or
            sample["services"]["data"]["discord-bot.service"]["ready"] != "ready"):
        return 2, "sample"
    if (not job["job"] or job["approved"] == prior["approved"] or job["mode"] not in ("promote", "rollback") or result["stage"] != "complete" or
            not all(result[k] is True for k in ("done", "success", "deployed", "restored")) or
            not all(SHA.fullmatch(row[k]) for row in (job, prior) for k in ("source", "approved"))):
        return 2, "receipt"
    if (job["previous"] != prior["approved"] or result["job"] != job["job"] or
            result["approved"] != job["approved"]):
        return 1, "receipt"
    current, previous = (prior, job) if job["mode"] == "rollback" else (job, prior)
    pair = [(current["source"][:12], proof["bot"]), (previous["source"][:12], proof["previous"])]
    ids = [RELEASE.fullmatch(name) for _, name in pair]
    if not all(ids) or not SHA.fullmatch(proof["source"]):
        return 2, "release"
    if (data["receipt_matches"] is not True or data["bot"] != proof["bot"] or
            proof["same_bot"] is not True or proof["previous_present"] is not True or
            current["approved"] != proof["source"] or
            [match[1] for match in ids] != [row["approved"][:16] for row in (current, previous)]):
        return 1, "live"
    if snapshot(public) != [(source,) for source, _ in pair]:
        return 1, "public"
    if snapshot(private, private=True) != pair:
        return 1, "private"
    [bot] = [row for row in registry if row["id"] == "discord-bot"]
    if not bot["piRef"] or bot["piRef"] == "unverified":
        return 2, "registry"
    if bot["piRef"] != data["bot"] or bot["lifecycle"] != "active":
        return 1, "registry"
    if not changelog.strip() or not original.strip():
        return 2, "changelog"
    pending, dated = changes(changelog)
    for item in changes(original)[0]:
        if item in pending or dated.count(item) > 1:
            return 1, "changelog"
        if item not in dated:
            return 2, "changelog"
    return 0, "matched"


def check(args: list[str]) -> tuple[int, str]:
    try:
        job_path, prior_path, registry, private = map(Path, args)
        job = json.loads(job_path.read_bytes())["spec"]
        if not SHA.fullmatch(job["source"]):
            return 2, "source"
        # Compare the release notes at submission. HEAD may include unrelated work.
        original = subprocess.check_output(
            ["git", "show", job["source"] + ":CHANGELOG.md"], cwd=ROOT, stderr=subprocess.DEVNULL)
        with registry.open(encoding="utf-8-sig", newline="") as stream:
            return compare(json.load(sys.stdin), job, json.loads(prior_path.read_bytes())["spec"],
                           json.loads(job_path.with_suffix(".result.json").read_bytes()), list(csv.DictReader(stream)),
                           (ROOT / "docs/operations.md").read_text(encoding="utf-8"), private.read_text(encoding="utf-8-sig"),
                           original.decode(), (ROOT / "CHANGELOG.md").read_text(encoding="utf-8"))
    except (OSError, ValueError, TypeError, KeyError, OverflowError, RecursionError, csv.Error, subprocess.CalledProcessError):
        # Paths, receipt fields and parser errors can contain private data.
        return 2, "input"


if __name__ == "__main__":
    code, area = check(sys.argv[1:])
    print(("OK", "MISMATCH", "UNKNOWN")[code], area)
    sys.exit(code)
