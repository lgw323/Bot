"""Synthetic producer checks. No installed observer, services or credentials are used."""

from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import runpy
import tempfile
import unittest

adapter = runpy.run_path(str(Path(__file__).with_name("project_status.py")))
project = adapter["project"]
publish = adapter["publish"]


class StatusTests(unittest.TestCase):
    def setUp(self):
        self.now = datetime(2026, 12, 21, 12, 15, tzinfo=timezone.utc)
        at = self.now.isoformat()
        self.sample = dict(version=2, time=at, host=dict(private=True),
                           timers={"discordbot-manual.timer": dict(result="exec-condition"),
                                   "discordbot-update.timer": dict(result="success", last=at),
                                   "other.timer": dict(result="private")},
                           backups=dict(discordbot=dict(status="waiting", data=at, verified=at, attempted=at,
                                                        due=(self.now + timedelta(minutes=5)).isoformat(),
                                                        reason="private", daily=False), other=dict(private=True)))

    def test_only_bot_fields_and_no_inferred_idle(self):
        result = project(self.sample, now=self.now)
        self.assertNotIn("private", json.dumps(result))
        self.assertNotIn("manual_pending", result)
        self.assertIsNone(result["watch_python_protected"])
        self.assertEqual(result["timers"]["discordbot-manual.timer"]["result"], "exec-condition")
        backup = result["extensions"]["backups"]["discordbot"]
        self.assertFalse(backup["daily"])
        self.assertIn("due", backup)
        self.sample["extensions"] = dict(backups=self.sample.pop("backups"))
        self.assertEqual(project(self.sample, now=self.now), result)

    def test_release_projection_is_bound_to_approved_pair(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            a, b, c = (k * 40 for k in 'abc')
            (root / 'active.json').write_text(json.dumps(dict(version=1, current=a, previous=b,
                for_commit=a, release='r-' + b[:16] + '-' + c[:16])))
            status = lambda: adapter['release_status'](root, root, root)
            self.assertEqual(status()['previous'], 'r-' + b[:16] + '-' + c[:16])
            job = root / ('discordbot-promotion-' + 'd' * 32)
            job.mkdir()
            receipt = job / 'receipt.json'
            note = dict(job='d' * 32, approved=a, done=False)
            receipt.write_text(json.dumps(note))
            self.assertEqual(status()['transaction'], 'in_progress')
            receipt.write_text(json.dumps(dict(note, done=True, success=True, stage='complete')))
            self.assertEqual(status()['transaction'], 'settled')
            review = root / 'worker' / a
            review.mkdir(parents=True)
            file = review / 'approved.json'
            file.write_text(json.dumps(dict(approved=a, source=c, secret='private')))
            self.assertEqual(status()['source'], c[:12])
            self.assertEqual(status()['source_full'], c)
            self.assertNotIn('private', json.dumps(status()))
            file.write_text(json.dumps(dict(approved=b, source=c)))
            self.assertNotIn('source', status())
            self.assertNotIn('source_full', status())
            (root / 'pending.json').touch()
            self.assertEqual(status(), {'transaction': 'in_progress'})

    def test_receipt_requires_stable_slot_and_matching_archive(self):
        import hashlib
        read = adapter["checked_receipt"]
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            other = "watch-" + "b" * 64
            row = dict(current="watch-" + "a" * 64,
                       previous=dict(release=other, sha256=hashlib.sha256(b"test").hexdigest()))
            (root / "active.json").write_text(json.dumps(row))
            archive = root / (other + ".tar.gz")
            self.assertIsNone(read(root))
            archive.write_bytes(b"test")
            self.assertEqual(read(root), row)
            (root / "pending.json").touch()
            self.assertIsNone(read(root))
            (root / "pending.json").unlink()
            archive.write_bytes(b"changed")
            self.assertIsNone(read(root))

    def test_conflict_is_correlated_and_filtered(self):
        row = self.sample["backups"]["discordbot"]
        row.update(attempt=1, phase="snapshot")
        report = dict(status="waiting", phase="snapshot", attempt=1, attempted=self.now.timestamp(),
                      reason="ConflictError/worker_state_changed")
        adapter["correlate"](self.sample, report)
        def result():
            return project(self.sample, now=self.now)["extensions"]["backups"]["discordbot"]
        self.assertEqual(result()["reason"], report["reason"])
        self.assertEqual(result()["attempt"], 1)
        for change in [dict(attempt=2), dict(phase="publish"), dict(attempted=1), dict(status="failed")]:
            row.pop("reason", None)
            adapter["correlate"](self.sample, report | change)
            self.assertNotIn("reason", result())
        row.update(reason="ConflictError/private", attempt=True)
        self.assertNotIn("reason", result())
        self.assertNotIn("attempt", result())

    def test_bad_results_and_age(self):
        for value in (False, "exec-condition ", [], "private"):
            self.sample["timers"]["discordbot-manual.timer"]["result"] = value
            result = project(self.sample, now=self.now)
            self.assertIsNone(result["timers"]["discordbot-manual.timer"]["result"])
            self.assertNotIn("manual_pending", result)
        for delta in (-1, 61):
            with self.assertRaises(ValueError):
                project(self.sample, now=self.now + timedelta(seconds=delta))
        with self.assertRaises(ValueError):
            json.loads('{"version":2,"version":2}', object_pairs_hook=adapter["unique"])

    def test_protection_and_atomic_replacement(self):
        relay = "watch-" + "a" * 64
        receipt = dict(current=relay, previous=dict(legacy=True, release="r-" + "1" * 16 + "-" + "2" * 16))
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "bot-status.json"
            publish(self.sample, path.parent, receipt=receipt, now=self.now)
            self.assertIs(json.loads(path.read_bytes())["watch_python_protected"], True)
            self.assertNotIn(relay, path.read_text())
            receipt["previous"] = dict(release=relay, sha256="c" * 64)
            self.assertIsNone(project(self.sample, receipt=receipt, now=self.now)["watch_python_protected"])
            receipt["previous"]["release"] = "watch-" + "b" * 64
            publish(self.sample, path.parent, receipt=receipt, now=self.now)
            before = path.read_bytes()
            self.assertIs(json.loads(before)["watch_python_protected"], False)
            with self.assertRaises(ValueError):
                publish({}, path.parent, now=self.now)
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual([path], list(path.parent.iterdir()))


if __name__ == "__main__":
    unittest.main()
