"""Run with python -IB against an explicit Python src tree, using a disposable SQLite DB."""
import asyncio
from datetime import datetime, timezone
from pathlib import Path
import sys
import tempfile

sys.path.insert(0, str(Path(sys.argv[1]).resolve(strict=True)))
from discordbot.engagement.adapters.authorization import MasterAuthorization
from discordbot.engagement.adapters.event_repository import SqliteEngagementEvents
from discordbot.engagement.adapters.sqlite_repository import SqliteEngagementRepository
from discordbot.engagement.application.service import EngagementService
from discordbot.engagement.ports.events import EngagementConfig, VoicePresence
from discordbot.storage.adapters.execution import SqliteDatabase
from discordbot.storage.adapters.recovery import DataRecovery
from discordbot.storage.ports.contracts import DatabaseConfig, DatabaseRequest


class Clock:
    tick = 1000

    def monotonic(self):
        return self.tick

    def now(self):
        return datetime.fromtimestamp(self.tick + 1700000000, timezone.utc)


async def exercise(db):
    clock = Clock()

    async def start(epoch):
        service = EngagementService(SqliteEngagementRepository(db), SqliteEngagementEvents(db),
                                    MasterAuthorization(42), EngagementConfig(42), clock, epoch)
        await service.start()
        return service

    service = await start("one")
    for guild, n in ((7, 111), (8, 2)):
        assert await service.message(guild, 42, "same", "a" * n, clock.now())
        assert not await service.message(guild, 42, "same", "a", clock.now())
        assert await service.message(guild, 43, "other", "b" * 90, clock.now())
    assert [m.user_id for m in await service.ranking(7)] == [42, 43]
    assert [m.user_id for m in await service.ranking(8)] == [43, 42]
    service.gateway_session("a")
    await service.voice_ready("a", (VoicePresence(7, 42, 70, False), VoicePresence(8, 42, 80, False)))
    clock.tick += 35
    await service.voice(8, 42, "a", 1, 81, False)
    clock.tick += 30
    await service.voice(8, 42, "a", 2, None, False)
    assert (await service.profile(7, 42)).seconds == 0
    assert (await service.profile(8, 42)).seconds == 65
    service.gateway_disconnected()
    clock.tick += 900
    service.gateway_resumed()
    clock.tick += 55
    await service.voice(7, 42, "a", 3, 71, False)
    await service.voice(8, 42, "a", 4, 82, False)
    clock.tick += 70
    await service.voice(8, 42, "a", 5, 83, False)
    service.gateway_session("b")
    await service.voice_ready("b", (VoicePresence(8, 42, 83, False),))
    assert (await service.profile(7, 42)).seconds == 120
    clock.tick += 5
    await service.stop()
    service = await start("two")
    assert (await service.profile(8, 42)).seconds == 140
    service.gateway_session("c")
    await service.voice(8, 42, "c", 1, 80, False)
    clock.tick += 61
    await service.voice(8, 42, "c", 2, 81, False)
    clock.tick += 500
    # Simulated abrupt restart. Only the 61 observed seconds survive.
    service = await start("three")
    for guild, expected in ((7, (111, 120, 121, 2)), (8, (2, 201, 17, 1))):
        progress = await service.profile(guild, 42)
        assert (progress.text, progress.seconds, progress.total, progress.level) == expected
        assert (await service.profile(guild, 43)).total == 90
        assert not await service.message(guild, 42, "same", "again", clock.now())
    assert [m.user_id for m in await service.ranking(7)] == [42, 43]
    assert [m.user_id for m in await service.ranking(8)] == [43, 42]
    await service.stop()


async def main():
    with tempfile.TemporaryDirectory() as folder:
        db = SqliteDatabase(DatabaseConfig(Path(folder) / "synthetic.db"))
        await DataRecovery(db).bootstrap(DatabaseRequest.within(5))
        await db.start()
        try:
            await exercise(db)
        finally:
            await db.stop()
    print("PASS guild isolation: 111+10 / 2+15, levels 2/1, ranks 1/2")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Assertions required")
    asyncio.run(main())
