"""Synthetic contracts for 50b8a01 and the integrated V2 writer. InteropTests only."""
import asyncio
import json
import os
from pathlib import Path
import sqlite3
import sys
from contextlib import closing
from types import SimpleNamespace

if not __debug__ or not Path.cwd().name.startswith("bot-fixture-") or not Path("fixture.db").is_file():
    raise RuntimeError("isolated fixture required")
sys.path.insert(0, os.environ["BOT_REFERENCE_SRC"])
from discordbot.engagement.domain.policy import Progress, text_xp, required_xp, birthday_due
from discordbot.engagement.adapters.event_repository import SqliteEngagementEvents
from discordbot.engagement.ports.events import EngagementConfig, VoiceEvent
from discordbot.music.adapters.sqlite_repository import SqliteMusicRepository
from discordbot.music.ports.repository import Favorite
from discordbot.music.adapters.snapshots import SnapshotStore
from discordbot.music.domain.model import Projection, Track, LoopMode
from discordbot.storage.adapters import schema, migrations, backup_codec as codec
from discordbot.storage.adapters.execution import checked_validation, require_valid, WorkControl, DatabaseRequest
from cryptography.fernet import Fernet
from datetime import date


class Inline:
    config = SimpleNamespace(page_limit=100)

    async def run_retained(self, fn, *args):
        return fn(*args)

    async def write(self, request, mutation):
        with closing(sqlite3.connect("fixture.db")) as conn, conn:
            return mutation(conn)

    read = write


def check(c):
    assert require_valid(checked_validation(c)).migration_version == 5


async def main(mode):
    db = Inline()
    request = DatabaseRequest.within(5)
    events = SqliteEngagementEvents(db)
    store = SnapshotStore(Path("state.json").resolve(), db)
    if mode == "panel":
        from discordbot.operations.adapters.panel_store import PanelStore
        entry = PanelStore(Path.cwd(), 12).read()
        assert entry["state"] == "published" and entry["message"] == 13
        return
    if mode == "gateway":
        from datetime import datetime, timezone
        from discordbot.engagement.adapters.discord_runtime import VoiceGateway
        from discordbot.engagement.adapters.authorization import MasterAuthorization
        from discordbot.engagement.adapters.sqlite_repository import SqliteEngagementRepository
        from discordbot.engagement.application.service import EngagementService

        tick, sent = 0, []
        now = datetime(2027, 2, 28, tzinfo=timezone.utc)
        clock = SimpleNamespace(now=lambda: now, monotonic=lambda: tick)
        service = EngagementService(SqliteEngagementRepository(db), events, MasterAuthorization(42),
            EngagementConfig(42, ((7, 88),), music_channels=((7, 99),)), clock, "epoch")
        gateway = VoiceGateway(SimpleNamespace(guilds=[], get_guild=lambda guild: None), service)
        await service.start()
        trace = json.loads(Path("gateway.json").read_text(encoding="utf-8"))
        for tick, frame in trace:
            if frame == "disconnect":
                await gateway.disconnected()
            elif frame == "seed":
                await gateway.ready()
            else:
                await gateway.receive(frame)
        results = [await service.message(7, 1, str(event), "가각", now, channel_id=channel)
                   for event, channel in [(5, 2), (5, 2), (6, 99), (6, 2)]]
        await service.register_birthday(42, 7, 1, 2, 29)

        async def deliver(guild, channel, users):
            sent.append([guild, channel, *users])

        for _ in range(2):
            results.append(await service.notify_guild(7, 88, SimpleNamespace(send=deliver)))
        await service.stop()
        Path("out.json").write_text(json.dumps(dict(results=results, sent=sent, stream=gateway.stream)), encoding="utf-8")
        return
    if mode == "epoch":
        await events.begin_epoch("old", request)
        for seq, tick, channel in [(0, 0, 2), (2, 61, 4), (1, 61, 2)]:
            saved = await events.apply_voice(VoiceEvent(8, 1, "old", "first", seq, channel, False, tick), 100, request)
            assert saved == (seq != 1)
        await events.begin_epoch("new", request)
        await events.apply_voice(VoiceEvent(8, 1, "new", "second", 0, 2, False, 0), 100, request)
        await events.flush_voice("new", 64, request)
        return
    if mode == "abort-write":
        writer = sqlite3.connect("fixture.db")
        writer.execute("BEGIN IMMEDIATE")
        writer.execute("INSERT INTO favorites VALUES(987,'interrupted','ignore')")
        os._exit(71)  # no commit, rollback or connection finalizer
    if mode in ("order", "snapshot-abort"):
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        import v2_order
        from discordbot.storage.adapters.recovery import snapshot, DataRecovery, RecoveryCandidate
        from discordbot.storage.adapters.execution import SqliteDatabase
        from discordbot.storage.ports.contracts import DatabaseConfig
        import subprocess
        control = WorkControl(DatabaseRequest.within(10))
        source = Path("fixture.db").resolve()
        if mode == "snapshot-abort":
            snapshot(source, Path("partial.db").resolve(), control, progress=lambda *_: os._exit(71))
            raise AssertionError("snapshot should have stopped")
        key = Fernet.generate_key()
        with closing(sqlite3.connect(source)) as writer:
            writer.execute("BEGIN IMMEDIATE")
            writer.execute("INSERT INTO favorites VALUES(987,'uncommitted','ignore')")
            child = subprocess.run([sys.executable, "-IB", "-X", "utf8", __file__, "snapshot-abort"], timeout=8)
            assert child.returncode == 71 and not Path("ordered.db").exists()
            snapshot(source, Path("snapshot.db").resolve(), control)
            writer.rollback()
        with closing(sqlite3.connect("snapshot.db")) as snap:
            assert not snap.execute("SELECT 1 FROM favorites WHERE user_id=987").fetchone()
            assert snap.execute("SELECT count(*) FROM favorites WHERE rowid > ?", (1 << 60,)).fetchone()[0] >= 3
            payload = v2_order.encode(snap, key, 2**20, control)
            for damaged, wrong in [(payload[:-8], key), (payload, Fernet.generate_key())]:
                try:
                    codec.decode(damaged, wrong, 2**20)
                except codec.DataIntegrityError:
                    pass
                else:
                    raise AssertionError("unexpected backup acceptance")
            # The original Python restore reader must accept this without an overlay.
            archive = Path("remote.enc").resolve()
            archive.write_bytes(payload)
            isolated = SqliteDatabase(DatabaseConfig(Path("unused.db").resolve()))
            recovery = DataRecovery(isolated)
            try:
                await recovery.restore_copy(RecoveryCandidate(archive, key), Path("ordered.db").resolve(),
                                            DatabaseRequest.within(5))
            finally:
                await isolated.stop()
            with closing(sqlite3.connect("ordered.db")) as restored:
                check(restored)
                restored.execute("VACUUM")
                v2_order.verify_order(snap, restored, control)
                restored.execute("UPDATE favorites SET rowid=0 WHERE rowid=(SELECT max(rowid) FROM favorites)")
                try:
                    v2_order.verify_order(snap, restored, control)
                except codec.DataIntegrityError:
                    pass
                else:
                    raise AssertionError("order change not detected")
                restored.rollback()
                restored.executescript("""
                    CREATE TEMP TABLE temp_copy AS SELECT * FROM favorites ORDER BY url;
                    DELETE FROM favorites;
                    INSERT INTO favorites SELECT * FROM temp_copy;
                    DROP TABLE temp_copy;
                """)
                v2_order.restore_order(snap, restored, control)
                v2_order.verify_order(snap, restored, control)
                restored.execute("INSERT INTO favorites VALUES (314,'changed','changed')")
                restored.commit()
                try:
                    v2_order.restore_order(snap, restored, control)
                except codec.DataIntegrityError:
                    assert restored.execute("SELECT count(*) FROM favorites WHERE user_id=314").fetchone() == (1,)
                else:
                    raise AssertionError("changed rows accepted")
                restored.execute("DELETE FROM favorites WHERE user_id=314")
                restored.commit()
        return
    if mode == "voice":
        await events.begin_epoch("old", request)
        for seq, tick, channel, muted in [(0, 0, 2, False), (1, 42, 2, True),
                                          (2, 132, 3, False), (3, 212, None, False)]:
            event = VoiceEvent(8, 1, "old", "stream", seq, channel, muted, tick)
            assert await events.apply_voice(event, 100, request)
        await events.flush_voice("old", 212, request)
        return
    if mode == "benchmark":
        def measure(count):
            return sum(Progress(text_xp("테스트 채팅 🎵! 가각"), i % 3600).level for i in range(count))

        measure(20000)
        print(os.getpid(), flush=True)
        for _ in range(3):
            input()
            print(measure(300000), flush=True)
        input()
        return
    if mode == "music7":
        from discordbot.music.adapters.providers import YtDlpProvider
        from discordbot.music.domain.recommendations import choose, queries
        from discordbot.music.adapters.audio import MusicMix
        class Output:
            async def run(self, args, **kwargs):
                assert args[-1] == "ytsearch3:calm"
                return Path("rows").read_bytes()
        rows = await YtDlpProvider(Output()).lookup("ytsearch3:calm", 1, limit=3)
        seed = Track("seed", "https://youtu.be/aaaaaaaaaaa", "calm jazz night", 120, 1, "A")
        selected = choose(seed, rows, (seed,), ())
        Path("metadata").write_text(json.dumps([[t.url for t in rows], queries(seed), selected.url]), encoding="utf8")
        states = SnapshotStore(Path("music_state.json").resolve(), db)
        records, failed = await states.records()
        assert not failed and len(records) == 1
        item = records[0]
        assert item.session_id == "test" and item.paused and item.data["elapsed_seconds"] == 7
        assert Track.from_legacy(item.data["current_song"]).uploader == "A"
        await states.save(Projection(7, 11, 0, rows, seed, "second", None, "playing", 8,
                                     .75, LoopMode.QUEUE, True, 99, 11, None, None, False))
        return
    if mode == "pcm":
        import subprocess
        from discordbot.music.adapters.audio import MusicMix

        def pcm(hz, seconds):
            return subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-threads", "1",
                                   "-f", "lavfi", "-i", f"sine=frequency={hz}:duration={seconds}:sample_rate=48000",
                                   "-af", "volume=5.29", "-ac", "2", "-f", "s16le", "pipe:1"],
                                  timeout=8, check=True, stdout=subprocess.PIPE).stdout

        song, speech = pcm(440, 2), pcm(930, 0.6)
        Path("song.pcm").write_bytes(song)
        Path("speech.pcm").write_bytes(speech)
        mix = MusicMix(.6)
        with open("reference.pcm", "wb") as output:
            for i in range(100):
                if i == 15:
                    assert mix.offer(speech)
                output.write(mix.read(song[i*3840:(i+1)*3840]))
        return
    if mode == "seed-v2":
        from discordbot.storage.adapters.execution import SqliteDatabase
        from discordbot.storage.adapters.recovery import DataRecovery, RecoveryCandidate
        from discordbot.storage.ports.contracts import DatabaseConfig
        await main("seed")
        source = Path("legacy.db").resolve()
        Path("fixture.db").rename(source)
        archive = Path("legacy.enc").resolve()
        key = Fernet.generate_key()
        database = SqliteDatabase(DatabaseConfig(source))
        try:
            await database.start()
            recovery = DataRecovery(database)
            await recovery.backup(archive, key, DatabaseRequest.within(5))
        finally:
            await database.stop()
        isolated = SqliteDatabase(DatabaseConfig(Path("unused.db").resolve()))
        try:
            await DataRecovery(isolated).restore_copy(RecoveryCandidate(archive, key),
                                                      Path("fixture.db").resolve(), DatabaseRequest.within(5))
        finally:
            await isolated.stop()
        return
    if mode == "seed":
        with closing(sqlite3.connect("fixture.db")) as c:
            schema.create_legacy_schema(c)
            assert migrations.apply_pending(c, lambda: None) == 5
            c.executescript("""
              INSERT INTO users VALUES (1,7,80,7,59.5,2,29),(2,7,76,1,120,NULL,NULL),(1,8,20,1,0,NULL,NULL),(3,0,13,1,0,NULL,NULL);
              INSERT INTO music_settings VALUES (7,0.6);
              INSERT INTO favorites VALUES (1,'z','옛 곡'),(1,'a','옛 곡'),(2,'a','다른 사용자');
              INSERT INTO watch_sessions VALUES ('sample',7,2,CURRENT_TIMESTAMP,3,4);
              INSERT INTO watch_playlists VALUES ('sample','url','title','name',1);
              INSERT INTO v2_watch_owner VALUES(1,'sample',123);
              INSERT INTO v2_watch_intents VALUES('sample',7,2,100,120,0,3,4,NULL,NULL,0);
              INSERT INTO v2_music_starts VALUES(7,'session');
            """)
            check(c)
        songs = [Track(str(i), f"https://example.invalid/{i}", '한글😀 <&>\n' + str(i), 120, 1) for i in range(3)]
        await store.save(Projection(7,9,1,tuple(songs[1:]),songs[0],"session","try","paused",41,.6,LoopMode.QUEUE,True,11,12,None,None,True))
        texts = ["가각힣", "ㅏㄱ \u001c\t", "🐳✈️🇰🇷", "a\u200bb", "한글"*4]
        values = dict(texts=texts, xp=[text_xp(x) for x in texts],
                      levels=[required_xp(n) for n in range(1,421)],
                      due=[birthday_due(2,29,date(y,2,28)) for y in range(2000,2101)])
        Path("expected.json").write_text(json.dumps(values), encoding="utf8")
        return

    with closing(sqlite3.connect("fixture.db")) as c:
        check(c)
        if mode == "check":
            rows = await events.ranking(7, request)
            assert [(m.user_id, Progress(m.xp,m.total_vc_seconds).total) for m in rows] == [(1,100),(2,86)]
            assert c.execute("SELECT level,total_vc_seconds,birth_month,birth_day FROM users WHERE user_id=1 AND guild_id=7").fetchone()==(7,59.5,4,12)
            assert c.execute("SELECT xp FROM users WHERE guild_id=8").fetchone()==(20,)
            assert c.execute("SELECT volume FROM music_settings").fetchone()==(.8,)
            assert c.execute("SELECT play_count FROM music_play_counts").fetchone()==(1,)
            assert c.execute("SELECT channel_id,message_id FROM watch_sessions").fetchone()==(3,4)
            assert c.execute("SELECT epoch,lease FROM v2_watch_owner").fetchone()==("sample",123)
            assert c.execute("SELECT closed,cleaned FROM v2_watch_intents").fetchone()==(0,0)
            assert c.execute("SELECT order_index FROM watch_playlists").fetchone()==(1,)
            items,bad = await store.records()
            assert not bad and len(items)==1
            r = items[0]
            assert r.revision==10 and not r.paused and r.session_id=="session"
            assert r.data["elapsed_seconds"]==52 and r.data["loop_mode"]=="QUEUE" and r.data["auto_play_enabled"]
            assert [s["title"][-1] for s in r.data["queue"]]==["1","2"]
            assert not await events.apply_text(7,1,"101",20,1803772800,1803772800,EngagementConfig(42),request)
            key=Fernet.generate_key()
            body=codec.BACKUP_HEADER+codec.cipher_from(key).encrypt("\n".join(c.iterdump()).encode())
            sql, legacy=codec.decode(body,key,2**20)
            with closing(sqlite3.connect("copy.db")) as target:
                codec.restore_script(target,sql,legacy=legacy,key=key,control=WorkControl(DatabaseRequest.within(5)))
                check(target)
        elif mode == "created":
            assert c.execute("SELECT xp,level,birth_month,birth_day FROM users").fetchone()==(6,1,None,None)
            assert await events.apply_text(7,1,"222",text_xp("가각a"),1803772800,1803772800,EngagementConfig(42),request)
        elif mode == "fallback":
            repo=SqliteMusicRepository(db)
            old=await repo.list_favorites(1,request)
            assert len(old) == 12
            if (Path(os.environ["BOT_REFERENCE_SRC"]) / "discordbot/storage/adapters/v2_order.py").is_file():
                ranked = c.execute("SELECT rowid,url FROM favorites WHERE user_id=1").fetchall()
                recent = [url for key, url in sorted(ranked, reverse=True) if key > 1 << 60]
                legacy = sorted(url for key, url in ranked if key <= 1 << 60)
                assert len(recent) == 10 and legacy == ["a", "z"]
                assert [s.url for s in old] == recent + legacy
            else:
                assert [s.url for s in old] == sorted(s.url for s in old)
            await repo.put_favorite(1,Favorite("new","복귀"),request)
            assert await repo.remove_favorite(1,"new",request)
            assert await repo.list_favorites(1,request)==old
        else:
            raise ValueError("mode")


asyncio.run(main(sys.argv[1]))
