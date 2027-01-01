"""Synthetic evidence only. No SSH, Discord or deployment access."""
from datetime import datetime, timezone
from pathlib import Path
import runpy

import pytest

checker = runpy.run_path(str(Path(__file__).resolve().parents[1] / "check_worker_docs.py"))


def evidence(reverse=False):
    job = dict(mode="rollback" if reverse else "promote", job="test", approved="a" * 40,
               previous="b" * 40, source="c" * 40)
    prior = dict(approved="b" * 40, source="d" * 40)
    result = dict(job="test", approved=job["approved"], done=True, stage="complete",
                  success=True, deployed=True, restored=True)
    a, b = (prior, job) if reverse else (job, prior)
    live, old = ["r-" + row["approved"][:16] + "-" + "e" * 16 for row in (a, b)]
    now = datetime.now(timezone.utc).isoformat()
    proof = dict(state="fresh", collected=now, age_s=0, transaction="settled", bot_pending=False,
                 watch_pending=False, building=False, same_bot=True, previous_present=True,
                 source=a["approved"], bot=live, previous=old)
    data = dict(bot=live, active_jobs=0, protected=proof, receipt_matches=True)
    sample = dict(releases=dict(state="sampled", at=now, data=data),
                  services=dict(state="sampled", at=now, data={"discord-bot.service": dict(ready="ready")}))
    snap = (f"## Worker 운영 스냅샷\n| 실행 | `{a['source'][:12]}` | `{live}` |\n"
            f"| 직전 | `{b['source'][:12]}` | `{old}` |\n")
    registry = [dict(id="discord-bot", piRef=live, lifecycle="active", githubRef="main:docs-only")]
    return dict(sample=sample, job=job, prior=prior, result=result, registry=registry,
                public=snap.replace(f" `{live}` |", "").replace(f" `{old}` |", ""), private=snap, original="## 미배포\n- Feature. Pending",
                changelog="## 미배포\n- Later\n## 2026-12-31\n- Feature. Released")


@pytest.mark.parametrize("reverse", [True, False])
def test_direction_and_unrelated_history(reverse):
    inputs = evidence(reverse)
    inputs["public"] += "## 과거\n" + evidence(not reverse)["public"].split("\n", 1)[1]
    assert checker["compare"](**inputs) == (0, "matched")


@pytest.mark.parametrize("field", ["private", "public", "registry", "changelog", "receipt", "live"])
def test_mismatch(field):
    inputs = evidence()
    if field in ("private", "public"):
        inputs[field] = inputs[field].replace("d" * 12, "f" * 12)
    elif field == "registry":
        inputs[field][0]["piRef"] = "other"
    elif field == "receipt":
        inputs["result"]["job"] = "other"
    elif field == "live":
        inputs["sample"]["releases"]["data"]["receipt_matches"] = False
    else:
        inputs["changelog"] = inputs["original"]
    assert checker["compare"](**inputs) == (1, field)


def test_private_release_mismatch():
    inputs = evidence()
    inputs["private"] = inputs["private"].replace("b" * 16, "f" * 16)
    assert checker["compare"](**inputs) == (1, "private")


def test_missing_snapshot_and_incomplete_receipt():
    inputs = evidence()
    inputs["result"]["stage"] = "ready"
    assert checker["compare"](**inputs) == (2, "receipt")
    with pytest.raises(ValueError):
        checker["snapshot"]("## 과거 전환 기록")


def test_incomplete_evidence_and_safe_output(tmp_path):
    inputs = evidence()
    inputs["sample"]["releases"]["data"]["protected"]["age_s"] = 181
    assert checker["compare"](**inputs)[0] == 2
    inputs = evidence()
    inputs["changelog"] = ""
    assert checker["compare"](**inputs)[0] == 2
    assert checker["check"]([str(tmp_path / "private-value")] * 4) == (2, "input")
