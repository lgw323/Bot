using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;

namespace DiscordBot.Tests;

internal sealed class Clock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = new(2027, 2, 28, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    internal void Advance(int _seconds) => Now = Now.AddSeconds(_seconds);
}

internal sealed class Fixture : IDisposable
{
    internal DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("bot-fixture-");
    internal string FileName => Path.Combine(Root.FullName, "fixture.db");
    internal Database Db { get; }
    internal Clock Clock { get; } = new();
    internal Settings Config { get; } = new(42, new Dictionary<long, long> { [7] = 99 }, new Dictionary<long, long> { [7] = 88 });
    internal Community Service { get; }
    internal Commands Commands { get; }
    internal Diagnostics Log => new(NullLogger<Diagnostics>.Instance, Clock);
    internal Fixture(Action<string>? _seed = null)
    {
        try
        {
            Db = Database.CreateFixture(Root, _seed);
            Service = new(Db, Config, Clock);
            Commands = new(Service, Log);
        }
        catch
        {
            Root.Delete(true);
            throw;
        }
    }
    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={FileName};Mode=ReadWrite;Pooling=False");
        connection.Open();
        return connection;
    }
    internal Task<bool> MessageAsync(long _event, long _user = 1, long _channel = 2, string _text = "가각a") =>
        Service.HandleMessageAsync(7, _user, _channel, _event, _text, Clock.Now, false, default);
    public void Dispose()
    {
        Db.Dispose();
        Root.Delete(true);
    }
}
