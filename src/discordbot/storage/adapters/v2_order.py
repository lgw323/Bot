"""Candidate V2 writer for pinned, validated SQLite snapshots. No path or network operations."""
from contextlib import closing
from itertools import zip_longest
import sqlite3

from discordbot.platform.errors import DataIntegrityError
from discordbot.storage.adapters import backup_codec as codec
from discordbot.storage.adapters.execution import checked_validation, require_valid, WorkControl


def restore_order(before: sqlite3.Connection, rewritten: sqlite3.Connection, control: WorkControl) -> None:
    """Reconcile a private rewritten copy from its exact, immutable pre-rewrite snapshot."""
    if before is rewritten or rewritten.in_transaction:
        raise DataIntegrityError("separate idle copy required")
    rows = "SELECT user_id,url,title FROM favorites ORDER BY user_id,url"
    rewritten.execute("BEGIN IMMEDIATE")
    try:
        for old, new in zip_longest(before.execute(rows), rewritten.execute(rows)):
            control.checkpoint()
            if old != new:
                raise DataIntegrityError("changed favorites")
        rewritten.execute("DELETE FROM favorites")
        for row in before.execute("SELECT rowid,user_id,url,title FROM favorites ORDER BY rowid"):
            control.checkpoint()
            rewritten.execute("INSERT INTO favorites(rowid,user_id,url,title) VALUES (?,?,?,?)", row)
        verify_order(before, rewritten, control)
        rewritten.commit()
    except BaseException:
        rewritten.rollback()
        raise


def dump(snapshot: sqlite3.Connection):
    # iterdump omits explicit keys. Replace just this table's INSERTs, never parse quoted values.
    emitted = False
    for statement in snapshot.iterdump():
        if statement.startswith('INSERT INTO "favorites" VALUES('):
            if not emitted:
                emitted = True
                rows = snapshot.execute(
                    "SELECT rowid,user_id,quote(url),quote(title) FROM favorites ORDER BY rowid")
                for seq, user, url, title in rows:
                    yield f'INSERT INTO "favorites"(rowid,user_id,url,title) VALUES({seq},{user},{url},{title});'
        else:
            yield statement


def verify_order(source: sqlite3.Connection, restored: sqlite3.Connection, control: WorkControl) -> None:
    sql = "SELECT rowid,user_id,url,title FROM favorites ORDER BY rowid"
    for left, right in zip_longest(source.execute(sql), restored.execute(sql)):
        control.checkpoint()
        if left != right:
            raise DataIntegrityError("favorite order reconciliation failed")


def encode(snapshot: sqlite3.Connection, key: bytes, maximum: int, control: WorkControl) -> bytes:
    """Call only on the private snapshot from recovery.snapshot. Caller owns publication and cleanup."""
    cipher = codec.cipher_from(key)
    before = require_valid(checked_validation(snapshot))
    if before.migration_version != 5:
        raise DataIntegrityError("schema 5 required")
    content = bytearray()
    for line in dump(snapshot):
        control.checkpoint()
        content.extend((line + "\n").encode("utf8"))
        if len(content) > (maximum - 256) * 3 // 4:
            raise DataIntegrityError("backup size exceeded")
    payload = codec.BACKUP_HEADER + cipher.encrypt(bytes(content))
    sql, legacy = codec.decode(payload, key, maximum)
    with closing(sqlite3.connect(":memory:")) as restored:
        codec.restore_script(restored, sql, legacy=legacy, key=key, control=control)
        after = require_valid(checked_validation(restored))
        if (before.data_checksum, before.metadata_checksum, before.counts, before.migration_version) != (
                after.data_checksum, after.metadata_checksum, after.counts, after.migration_version):
            raise DataIntegrityError("V2 reconciliation failed")
        verify_order(snapshot, restored, control)
    control.checkpoint()
    return payload
