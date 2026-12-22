using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscordBot.Worker;

internal static partial class Lab
{
    private sealed class LabClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FaultApi(LabClock _clock) : HttpMessageHandler, ICodexChannel
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token)
        {
            if (++Calls == 1) { throw new HttpRequestException(); }
            var now = _clock.Now;
            string json = _request.RequestUri!.AbsolutePath == "/api/feed"
                ? JsonSerializer.Serialize(new { fetched_at = now, events = Array.Empty<int>(), tweets = Array.Empty<int>(), stale = false })
                : JsonSerializer.Serialize(new { updated_at = now, official_signal = (object?)null, latest_alert = (object?)null });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            response.Headers.Add("x-published-checked-at", now.AddSeconds(-10).ToString("O"));
            response.Headers.Add("x-published-expires-at", now.AddMinutes(2).ToString("O"));
            return Task.FromResult(response);
        }

        public Task ValidateAsync(CancellationToken _token) => throw new InvalidOperationException();
        public Task<ulong?> FindAsync(string _receipt, CancellationToken _token) => throw new InvalidOperationException();
        public Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token) => throw new InvalidOperationException();
    }

    private static async Task VerifyIsolationAsync(DirectoryInfo _root, Database _db, CancellationToken _token)
    {
        var clock = new LabClock();
        var settings = new Settings(42, new Dictionary<long, long>(), new Dictionary<long, long>());
        var route = new CodexRoute(new(settings, 12, 13), 7, 55, new(Path.Combine(_root.FullName, "codex")));
        using var api = new FaultApi(clock);
        using var http = new HttpClient(api);
        var health = new Health(new Diagnostics(NullLogger<Diagnostics>.Instance, clock), Operation.Codex);
        foreach (string state in new[] { "장애", "회복 확인 중 · 1/2", "정상" })
        {
            await health.CheckAsync(new CodexMonitor(route, clock, http, api).TickAsync, _token);
            Check(health.Status == state);
            clock.Now = clock.Now.AddSeconds(65);
        }
        Check(api.Calls == 3);
        if (OperatingSystem.IsLinux())
        {
            Check(File.GetUnixFileMode(Path.Combine(route.Root.FullName, "codex-alerts.json")) ==
                (UnixFileMode.UserRead | UnixFileMode.UserWrite));
        }
        Check(await new MusicShelf(_db).SaveAsync(7, MusicSource.S_Tones[0], _token));
        string target = Path.Combine(_root.FullName, "snapshot.db");
        using (var source = new SqliteConnection("Data Source=fixture.db;Mode=ReadOnly;Pooling=False"))
        using (var dest = new SqliteConnection($"Data Source={target};Pooling=False"))
        {
            source.Open();
            dest.Open();
            source.BackupDatabase(dest);
        }
        using var restored = Database.OpenReadOnly(target);
        Check(new MusicShelf(restored).List(7).Single().Url == MusicSource.S_Tones[0].Url);
        Console.WriteLine("Codex offline failure and recovery, SQLite backup and restore ok");
    }
}
