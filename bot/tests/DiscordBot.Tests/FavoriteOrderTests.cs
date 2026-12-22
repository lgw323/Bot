using Microsoft.Data.Sqlite;

namespace DiscordBot.Tests;

public sealed class FavoriteOrderTests
{
    private static Track Create(int _index) => MusicTests.S_Song with
    {
        Url = $"https://youtu.be/{_index:D11}",
        Title = "새 노래 '제목'\n두 번째 줄"
    };

    [Theory]
    [InlineData("WAL")]
    [InlineData("DELETE")]
    public async Task CandidateAndFallbackAsync(string _mode)
    {
        using var f = new Fixture(_path => InteropTests.Run(_path, "seed-v2"));
        using (var watch = f.Open())
        {
            Assert.Equal(_mode.ToLowerInvariant(), new Session(watch).GetValue("PRAGMA journal_mode=" + _mode));
        }
        var shelf = new MusicShelf(f.Db);
        string[] GetUrls() => shelf.List(1).Select(_item => _item.Url).ToArray();
        Assert.Equal(["a", "z"], GetUrls());
        await f.Db.WriteAsync(_db => _db.Execute("CREATE TRIGGER reject_order AFTER INSERT ON favorites BEGIN SELECT RAISE(ABORT,'reject'); END"), default);
        await Assert.ThrowsAsync<SqliteException>(() => shelf.SaveAsync(1, Create(1), default));
        Assert.Equal(["a", "z"], GetUrls());
        await f.Db.WriteAsync(_db => _db.Execute("DROP TRIGGER reject_order"), default);

        using var peer = Database.OpenExisting(f.FileName);
        var other = new MusicShelf(peer);
        Assert.True(await shelf.SaveAsync(1, Create(1), default));
        var saved = await Task.WhenAll(Enumerable.Range(0, 32).Select(_i =>
            (_i % 3 == 0 ? other : shelf).SaveAsync(1, Create(10 + _i % 8), default)));
        Assert.Equal(8, saved.Count(_saved => _saved));
        Assert.True(await shelf.SaveAsync(1, Create(2), default));
        Assert.False(await other.SaveAsync(1, Create(1), default));
        Assert.Equal(Create(2).Url, GetUrls()[0]);
        Assert.True(await shelf.DeleteAsync(1, shelf.List(1), [9], default));
        Assert.True(await shelf.SaveAsync(1, Create(1), default));
        var expected = GetUrls();
        Assert.Equal(12, expected.Length);
        Assert.Equal([Create(1).Url, Create(2).Url], expected[..2]);
        Assert.Equal(["a", "z"], expected[^2..]);
        Assert.Equal(["a"], shelf.List(2).Select(_s => _s.Url));
        Assert.Equal(4, new Library(f.Db).GetInvitations(7).Single().Message);
        using (var storage = f.Open())
        {
            new Session(storage).Execute("VACUUM");
        }
        using var reopened = Database.OpenExisting(f.FileName);
        Assert.Equal(expected, new Library(reopened).GetFavorites(1).Select(_s => _s.Url));
        InteropTests.Run(f.FileName, "order");
        using var restored = Database.OpenReadOnly(Path.Combine(f.Root.FullName, "ordered.db"));
        Assert.Equal(shelf.List(1), new MusicShelf(restored).List(1));
        InteropTests.Run(f.FileName, "abort-write", 71);
        InteropTests.Run(f.FileName, "fallback");
        Assert.Equal(expected, GetUrls());
        using var recovered = Database.OpenExisting(f.FileName);
        Assert.Equal(_mode.ToLowerInvariant(), recovered.Read(_db => _db.GetValue("PRAGMA journal_mode")));
        Assert.Null(recovered.Read(_db => _db.GetValue("SELECT 1 FROM favorites WHERE user_id=987")));
    }

    [Fact]
    public void LegacyLayoutKeepsItsConstraints()
    {
        using var f = new Fixture();
        using var connection = f.Open();
        var db = new Session(connection);
        db.Execute("""
            DROP TABLE favorites;
            CREATE TABLE "favorites" (
                user_id INTEGER, -- V1 user
                url TEXT,
                title TEXT,
                PRIMARY KEY(user_id, url)
            );
            """);
        using var legacy = Database.OpenExisting(f.FileName);
        db.Execute("ALTER TABLE favorites RENAME TO old_favorites; ALTER TABLE old_favorites RENAME TO favorites;");
        using var renamed = Database.OpenExisting(f.FileName);
        db.Execute("DROP TABLE favorites; CREATE TABLE favorites (user_id INTEGER, url TEXT, title TEXT, PRIMARY KEY(url,user_id));");
        Assert.Throws<InvalidDataException>(() => Database.OpenExisting(f.FileName));
    }

    [Fact]
    public async Task ExistingPreservesValidatedJournalAsync()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidDataException>(() => Database.OpenExisting("relative.db"));
        string missing = Path.Combine(f.Root.FullName, "missing.db");
        Assert.Throws<InvalidDataException>(() => Database.OpenExisting(missing));
        Assert.False(File.Exists(missing));
        using var connection = f.Open();
        var db = new Session(connection);
        Assert.Equal("delete", db.GetValue("PRAGMA journal_mode=DELETE"));
        using var existing = Database.OpenExisting(f.FileName);
        Assert.Equal("delete", db.GetValue("PRAGMA journal_mode"));
        db.Execute("PRAGMA application_id=770007");
        Assert.Throws<InvalidDataException>(() => Database.OpenExisting(f.FileName));
        db.Execute("PRAGMA application_id=0");
        Assert.Equal("wal", db.GetValue("PRAGMA journal_mode=WAL"));
        db.Execute("PRAGMA application_id=770007");
        Assert.Throws<InvalidDataException>(() => Database.OpenExisting(f.FileName));
        using var read = Database.OpenReadOnly(f.FileName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MusicShelf(read).SaveAsync(1, Create(1), default));
    }

    [Fact]
    public async Task TrialUpgradePreservesOrderAsync()
    {
        using var f = new Fixture();
        var root = f.Root.CreateSubdirectory("music7");
        using (var old = Database.CreateFixture(root))
        {
            await old.WriteAsync(_db => _db.Execute("PRAGMA application_id=770007;" + MusicShelf.C_Order +
                ";INSERT INTO favorites VALUES(1,'b','B'),(1,'a','A'),(1,'z','Z');" +
                "INSERT INTO candidate_order VALUES(1,1,'z'),(4,1,'b')"), default);
        }
        using var db = await Database.OpenMusicTrialAsync(root, default);
        Assert.Equal(["b", "z", "a"], new MusicShelf(db).List(1).Select(_s => _s.Url));
        Assert.True(await db.ProbeAsync(default));
        using var reopened = await Database.OpenMusicTrialAsync(root, default);
        Assert.Equal(["b", "z", "a"], new MusicShelf(reopened).List(1).Select(_s => _s.Url));
    }
}
