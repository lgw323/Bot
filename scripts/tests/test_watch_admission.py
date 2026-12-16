"""Race the real Watch writer contract against the first admission barrier on synthetic data."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
import sqlite3
import sys
from threading import Barrier
import time

import pytest

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "deploy/tools"), str(ROOT / "src")]
import watch_slot as slot
from discordbot.platform.errors import ConflictError
from discordbot.watch.adapters.writer import SqliteWatchWriter


@pytest.fixture
def database(tmp_path):
    path = tmp_path / "synthetic.db"
    with closing(sqlite3.connect(path)) as db:
        db.executescript("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE v2_migrations(state);
            INSERT INTO v2_migrations VALUES ('applied'),('applied'),('applied'),('applied'),('applied');
            CREATE TABLE watch_sessions(id);
            CREATE TABLE watch_playlists(id);
            CREATE TABLE v2_watch_intents(closed,cleaned);
            CREATE TABLE v2_watch_owner(id PRIMARY KEY,epoch,lease);
            INSERT INTO v2_watch_owner VALUES(1,'old',9999999999);
        """)
    return path


@pytest.mark.parametrize("event", [
    "INSERT INTO watch_playlists VALUES(10)",
    "INSERT INTO watch_sessions VALUES(1)",
    "INSERT INTO v2_watch_intents VALUES(1,0)",
    "INSERT INTO v2_watch_intents VALUES(0,0)",
])
def test_after_initial_check_preserves_activity(database, event):
    slot.empty_rooms(database, stopped=False)
    with closing(sqlite3.connect(database)) as db:
        db.executescript(event)
        before = tuple(db.iterdump())
        with pytest.raises(ValueError, match="rooms"):
            slot.fence_legacy(database)
        assert tuple(db.iterdump()) == before


def test_queued_request_cannot_renew_or_create_after_cutoff(database):
    issued = time.time()
    slot.fence_legacy(database)
    with closing(sqlite3.connect(database)) as db:
        with pytest.raises(ConflictError):
            SqliteWatchWriter(None).own(db, "old", issued)
        assert db.execute("SELECT * FROM v2_watch_owner").fetchall() == [(1, "old", 0)]
    with pytest.raises(ValueError, match="not live"):
        slot.fence_legacy(database)


def test_simultaneous_creation_and_deploy_are_mutually_exclusive(database):
    barrier = Barrier(2)

    def create():
        issued = time.time()
        barrier.wait(timeout=5)
        with closing(sqlite3.connect(database)) as db:
            db.execute("BEGIN IMMEDIATE")
            try:
                SqliteWatchWriter(None).own(db, "old", issued)
            except ConflictError:
                return False
            db.execute("INSERT INTO watch_sessions VALUES(101)")
            db.commit()
            return True

    with ThreadPoolExecutor(1) as pool:
        admission = pool.submit(create)
        barrier.wait(timeout=5)
        try:
            slot.fence_legacy(database)
            fenced = True
        except ValueError as exc:
            assert "rooms" in str(exc)
            fenced = False
        assert admission.result(timeout=5) != fenced
    assert slot.live_owner(database) != fenced
    with closing(sqlite3.connect(database)) as db:
        assert db.execute("SELECT count(*) FROM watch_sessions").fetchone()[0] == int(not fenced)


def test_missing_database_never_created(tmp_path):
    path = tmp_path / "absent.db"
    with pytest.raises(sqlite3.OperationalError):
        slot.fence_legacy(path)
    assert not path.exists()


def test_no_implicit_legacy_launch_while_fenced(tmp_path):
    old = "r-" + "0"*16 + "-" + "1"*16
    slots = slot.Slots(tmp_path, None, old)
    item = dict(bot=old, legacy=True, before=dict(current=old), phase="preparing")
    slots.pending.write_text(slot.json.dumps(item))
    with pytest.raises(ValueError, match="fenced"):
        slots.launch()
    item["phase"] = "restoring"
    slots.pending.write_text(slot.json.dumps(item))
    assert slots.launch() == (old, False)



@pytest.mark.parametrize("suffix", ["", ".tar.gz"])
def test_lost_receipt_cannot_switch_to_python(tmp_path, suffix):
    old = "r-" + "0"*16 + "-" + "1"*16
    slots = slot.Slots(tmp_path, None, old)
    (tmp_path / ("watch-" + "a"*64 + suffix)).touch()
    with pytest.raises(ValueError, match="receipt missing"):
        slots.launch()
