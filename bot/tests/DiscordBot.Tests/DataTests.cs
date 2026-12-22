using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class DataTests
{
    [Fact]
    public async Task ReadOnlyAndRollbackAsync()
    {
        using var f = new Fixture();
        using var reader = Database.OpenReadOnly(f.FileName);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.WriteAsync(_db => _db.Execute("DELETE FROM users"), default));
        Assert.Throws<SqliteException>(() => reader.Read(_db => _db.Execute("DELETE FROM users")));
        await Assert.ThrowsAsync<SqliteException>(() => f.Db.WriteAsync(_db =>
        {
            _db.Execute("INSERT INTO users(user_id,guild_id) VALUES(1,7)");
            return _db.Execute("INSERT INTO users(user_id,guild_id) VALUES(1,7)");
        }, default));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Db.WriteAsync(_db =>
        {
            _db.Execute("INSERT INTO users(user_id,guild_id) VALUES(1,7)");
            cancel.Cancel();
            return 0;
        }, cancel.Token));
        Assert.Empty(f.Service.GetRanking(7));
        Assert.True(await f.MessageAsync(1));
        Assert.Equal(1L, reader.Read(_db => _db.GetValue("SELECT count(*) FROM users")));
    }

    [Fact]
    public async Task RuntimeProbeIsIndependentOfWriterAsync()
    {
        using var f = new Fixture();
        using var reader = Database.OpenReadOnly(f.FileName);
        using var writer = f.Open();
        using (var transaction = writer.BeginTransaction())
        {
            new Session(writer, transaction).Execute("DELETE FROM v2_migrations WHERE version=5");
            Assert.True(await reader.RuntimeProbeAsync(default));
            transaction.Commit();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Db.RuntimeProbeAsync(default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Db.RuntimeProbeAsync(new(true)));
    }

    [Fact]
    public async Task RepeatedOpenAndCloseAsync()
    {
        using var f = new Fixture();
        for (int cycle = 0; cycle < 8; cycle++)
        {
            var result = await Task.WhenAll(Enumerable.Range(1, 64).Select(_i => f.MessageAsync(64 * cycle + _i)));
            Assert.All(result, _applied => Assert.True(_applied));
            using var read = Database.OpenReadOnly(f.FileName);
            Assert.Equal((cycle + 1) * 384, new Community(read, f.Config, f.Clock).GetProfile(7, 1).Xp);
        }
        using var exclusive = new FileStream(f.FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Theory]
    [InlineData("DELETE FROM v2_migrations WHERE version=5")]
    [InlineData("UPDATE v2_migrations SET checksum='x' WHERE version=5")]
    [InlineData("DROP INDEX v2_engagement_expiry")]
    [InlineData("UPDATE v2_migrations SET applied_at='invalid'")]
    [InlineData("INSERT INTO users VALUES(0,1,0,1,0,NULL,NULL)")]
    [InlineData("INSERT INTO users VALUES(1,1,0,1,0,1,NULL)")]
    [InlineData("INSERT INTO users VALUES(1,1,1.5,1,0,NULL,NULL)")]
    [InlineData("INSERT INTO v2_engagement_birthday VALUES(1,'2026-02-29','claimed')")]
    [InlineData("CREATE TRIGGER bad AFTER INSERT ON users BEGIN DELETE FROM users; END")]
    public void RejectUnknownSchemaOrBadRow(string _mutation)
    {
        using var f = new Fixture();
        using var connection = f.Open();
        new Session(connection).Execute(_mutation);
        Assert.Throws<InvalidDataException>(() => Database.OpenReadOnly(f.FileName));
    }

    [Theory]
    [InlineData("WAL")]
    [InlineData("DELETE")]
    public async Task WatchContentionAsync(string _mode)
    {
        using var f = new Fixture();
        using var watch = f.Open();
        var db = new Session(watch);
        Assert.Equal(_mode.ToLowerInvariant(), db.GetValue("PRAGMA journal_mode=" + _mode));
        await f.MessageAsync(1);
        using (var transaction = watch.BeginTransaction())
        {
            new Session(watch, transaction).Execute("INSERT INTO watch_sessions(session_id,guild_id,created_by) VALUES('room',7,2)");
            using var backup = new SqliteConnection("Data Source=:memory:");
            backup.Open();
            using var reader = f.Open();
            reader.BackupDatabase(backup);
            Assert.Null(new Session(backup).GetValue("SELECT 1 FROM watch_sessions"));
            Assert.Equal(6L, new Session(backup).GetValue("SELECT xp FROM users"));
            Assert.Empty(new Library(f.Db).GetInvitations(7));
            Assert.Equal(6, f.Service.GetProfile(7, 1).Total);
            var error = await Assert.ThrowsAsync<SqliteException>(() => f.MessageAsync(2));
            Assert.Equal(5, error.SqliteErrorCode);
            transaction.Commit();
        }
        Assert.True(await f.MessageAsync(2));
        Assert.Single(new Library(f.Db).GetInvitations(7));
        Assert.Equal(_mode.ToLowerInvariant(), db.GetValue("PRAGMA journal_mode"));
        Assert.Equal(12, f.Service.GetProfile(7, 1).Total);
    }

    [Fact]
    public async Task ReleaseDiagnosticsAsync()
    {
        using var f = new Fixture();
        var ex = await Assert.ThrowsAsync<SqliteException>(() => f.Db.WriteAsync(_db =>
            _db.Execute("SELECT * FROM secret_123456789"), default));
        var record = f.Log.Report(new InvalidOperationException("leak C:/private", ex), Operation.Command,
            Guid.NewGuid(), Recovery.Scheduled, 2, 3);
        Assert.Equal(2, record.Causes.Count);
        Assert.Equal("bot/Database.cs", record.Causes[1].Origin?.File);
        Assert.True(record.Causes[1].Origin?.Line > 0);
        Assert.Null(record.Handler);
        Assert.Equal(TimeSpan.FromHours(9), record.KoreanTime.Offset);
        string json = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("123456789", json);
        Assert.DoesNotContain("Users", json);
    }

    private sealed class Capture : ILogger<Diagnostics>
    {
        internal string Message { get; private set; } = "";
        public IDisposable? BeginScope<TState>(TState _state) where TState : notnull => null;
        public bool IsEnabled(LogLevel _level) => true;
        public void Log<TState>(LogLevel _level, EventId _id, TState _state, Exception? _error,
            Func<TState, Exception?, string> _format) => Message = _format(_state, _error);
    }

    [Fact]
    public async Task CommandHandlerLocationAsync()
    {
        using var f = new Fixture();
        using var connection = f.Open();
        new Session(connection).Execute("DROP TABLE users");
        var logger = new Capture();
        var commands = new Commands(f.Service, new Diagnostics(logger, f.Clock));
        List<Reply> replies = [];
        await commands.HandleAsync(new("랭킹", 7, "server", new Person(1, "sensitive"), _ => null), _reply =>
        {
            replies.Add(_reply);
            return Task.CompletedTask;
        }, default);
        Assert.True(replies.Last().Private);
        Assert.Contains("bot/Commands.cs", logger.Message);
        Assert.Contains("HandleAsync", logger.Message);
        Assert.DoesNotContain("sensitive", logger.Message);
        Assert.DoesNotContain("no such table", logger.Message);
    }

    [Fact]
    public void EmbeddedSymbols()
    {
        string path = Environment.GetEnvironmentVariable("BOT_ASSEMBLY") ?? typeof(Database).Assembly.Location;
        using var pe = new PEReader(File.OpenRead(path));
        var entry = pe.ReadDebugDirectory().Single(_e => _e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
        using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
        var symbols = provider.GetMetadataReader();
        var docs = symbols.Documents.Select(_d => symbols.GetString(symbols.GetDocument(_d).Name).Replace('\\', '/')).ToArray();
        Assert.Contains("/bot/Commands.cs", docs);
        Assert.DoesNotContain(docs, _d => _d.Contains("Users", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(symbols.MethodDebugInformation, _m =>
            symbols.GetMethodDebugInformation(_m).GetSequencePoints().Any(_p => !_p.IsHidden && _p.StartLine > 0));
    }

    [Fact]
    public async Task HostAndSafeEntryAsync()
    {
        Assert.Equal(2, await Program.Main([]));
        Assert.Equal(0, await Program.Main(["--self-test"]));
        using var f = new Fixture();
        Assert.Throws<ArgumentException>(() => (f.Config with { Master = 0 }).Validate());
    }
}
