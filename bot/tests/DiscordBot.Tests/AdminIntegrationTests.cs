using System.Net;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class AdminIntegrationTests
{
    [Fact]
    public void WatchOnlyInApprovedServiceGuilds()
    {
        var trial = new TestServer { App = 1, Guild = 11, AdminChannel = 21, General = 30 };
        Assert.True(trial.AllowsWatch(11, 30));
        Assert.False(trial.AllowsWatch(11, 31));
        var live = new TestServer
        {
            LiveBinding = new DiscordBinding(new Settings(6, new Dictionary<long, long> { [11] = 32 },
                new Dictionary<long, long> { [11] = 30 }), 21, 22),
            App = 1,
            Guild = 11,
            Management = 12,
            AdminChannel = 21,
            ProductionLog = 22,
            Codex = 23
        };
        Assert.Equal(22UL, live.PanelChannel);
        Assert.Equal(21UL, live.AdminChannel);
        Assert.True(live.AllowsWatch(11, 30));
        Assert.False(live.AllowsWatch(12, 33));
        Assert.False(live.AllowsWatch(13, 30));
        Assert.False(live.AllowsWatch(12, 21));
        Assert.False(live.AllowsWatch(12, 22));
        Assert.False(live.AllowsWatch(12, 23));
        Assert.Equal("미확인", BotSnapshot.Capture(13, true, null, "private").Version);
        const string C_Release = "r-1111111111111111-2222222222222222";
        Assert.Equal(C_Release, BotSnapshot.Capture(13, true, null, C_Release).Version);
    }

    [Fact]
    public void ReadOnlyCollectorUsesBotEvidenceWithoutInferringIdle()
    {
        using var f = new Fixture();
        var path = new FileInfo(Path.Combine(f.Root.FullName, "status.json"));
        var inbox = new FileInfo(Path.Combine(f.Root.FullName, "manual-request.json"));
        var collector = StatusCollector.FromFile(f.Clock, path, inbox);
        Assert.Equal(Backup.Unknown, collector.Read().Backup);
        var now = f.Clock.Now;
        var condition = new { result = "exec-condition", last = now };
        var sample = new
        {
            version = 2,
            time = now,
            manual_pending = false,
            watch_python_protected = true,
            timers = new Dictionary<string, object>
            {
                ["discordbot-update.timer"] = condition,
                ["discordbot-manual.timer"] = condition,
                ["discordbot-backup.timer"] = new { next = now.AddHours(4), result = "success", state = "active", last = now },
                ["other.timer"] = new { result = "private" }
            },
            extensions = new
            {
                projection = now,
                backups = new
                {
                    discordbot = new
                    {
                        status = "waiting",
                        data = now.AddHours(-3),
                        verified = now.AddHours(-2),
                        attempted = now.AddSeconds(-10),
                        due = now.AddMinutes(5)
                    }
                }
            }
        };
        File.WriteAllText(path.FullName, JsonSerializer.Serialize(sample));
        var evidence = collector.Read();
        Assert.Contains("조건", evidence.Update);
        Assert.Contains("조건", evidence.Manual);
        Assert.Null(evidence.Pending);
        Assert.Equal("대기 요청 없음", evidence.Inbox);
        var request = JsonSerializer.Serialize(new { operation = "restart", result = "pending", receipt = new string('a', 64) });
        File.WriteAllText(inbox.FullName, request);
        Assert.Equal("재시작 · 처리 대기", collector.Read().Inbox);
        Assert.Equal(request, File.ReadAllText(inbox.FullName));
        File.WriteAllText(inbox.FullName, request.Replace("pending", "private"));
        Assert.Equal("미확인", collector.Read().Inbox);
        Assert.True(evidence.Blocked);
        Assert.Contains("KST", evidence.Backup.Next);
        Assert.Contains("예약", evidence.Backup.Retry);
        Assert.Equal("시간 조건 충족", evidence.Backup.Deployment);
        var snapshot = BotSnapshot.Capture(123, true, f.Log.Report(new IOException("private"), Operation.Database, Guid.NewGuid()));
        var card = Admin.Panel("bot", evidence.Backup, true, null, true, _bot: snapshot);
        var fields = string.Join(" ", card.Embed.Fields.Select(_field => _field.Value));
        Assert.Contains("123 ms", fields);
        Assert.Contains("CPU", fields);
        Assert.Contains("RSS", fields);
        Assert.Contains("최종 실패", fields);
        Assert.DoesNotContain("private", fields);
        f.Clock.Advance(61);
        Assert.Contains("오래된 관측", collector.Read().Backup.Result);
        Assert.Equal("미확인", collector.Read().Manual);
        File.WriteAllText(path.FullName, "{");
        Assert.Null(collector.Read().Blocked);
    }

    [Fact]
    public async Task LostReceiptReconcilesWithoutRepostAndRetainsConcurrentRecoveryAsync()
    {
        using var f = new Fixture();
        IncidentStore Open() => new(f.Root, 11, 22, f.Clock);
        var store = Open();
        var log = f.Log;
        var incident = log.Report(new TimeoutException("private"), Operation.Watch, Watch.IncidentId("close", new string('a', 64)), Recovery.Uncertain);
        store.Record(incident);
        store.Record(incident);
        await Assert.ThrowsAsync<TimeoutException>(() => store.DeliverAsync(store.Snapshot().Single(), _ => throw new TimeoutException()));
        Assert.DoesNotContain("private", File.ReadAllText(Path.Combine(f.Root.FullName, "admin-incidents.json")));
        Assert.Throws<InvalidDataException>(() => new IncidentStore(f.Root, 11, 23, f.Clock).Snapshot());
        store = Open();
        f.Clock.Advance(30);
        await store.DeliverAsync(store.Snapshot().Single(), _row =>
        {
            Assert.True(_row.Searching);
            return Task.FromResult<ulong?>(null);
        });
        Assert.True(Open().Snapshot().Single().Searching);
        f.Clock.Advance(30);
        await store.DeliverAsync(store.Snapshot().Single(), _row =>
        {
            Assert.True(_row.Searching);
            store.Record(log.Transition(incident, Recovery.Recovered, 2));
            return Task.FromResult<ulong?>(33);
        });
        store = Open();
        var recovered = store.Snapshot().Single();
        Assert.True(recovered.Pending);
        Assert.Equal(Recovery.Recovered, recovered.Item.State);
        await store.DeliverAsync(recovered, _row => Task.FromResult(_row.Message));
        Assert.False(Open().Snapshot().Single().Pending);
        Assert.Null(store.Detail(incident.CorrelationId, 34));
        Assert.NotNull(store.Detail(incident.CorrelationId, 33));
        f.Clock.Advance(600);
        Assert.Null(store.Detail(incident.CorrelationId, 33));
        f.Clock.Advance(7 * 86400);
        Assert.Empty(Open().Snapshot());
    }

    [Fact]
    public async Task OfflineOutagePreservesFirstFailureAndEditsSameMessageAfterRestartAsync()
    {
        using var f = new Fixture();
        var store = new IncidentStore(f.Root, 11, 22, f.Clock);
        var first = f.Log.Report(new IOException(), Operation.Gateway, Guid.NewGuid(), Recovery.First);
        store.Record(first);
        f.Clock.Advance(7200);
        store.Record(f.Log.Transition(first, Recovery.Recovered, 1));
        store = new IncidentStore(f.Root, 11, 22, f.Clock);
        List<(Recovery, ulong?)> deliveries = [];
        await store.DeliverAsync(store.Snapshot().Single(), _row =>
        {
            deliveries.Add((_row.Item.State, _row.Message));
            return Task.FromResult<ulong?>(33);
        });
        Assert.Equal(new (Recovery, ulong?)[] { (Recovery.First, null), (Recovery.Recovered, 33) }, deliveries);
        Assert.False(store.Snapshot().Single().Pending);
        Assert.Equal(Recovery.Recovered, store.Detail(first.CorrelationId, 33)!.State);
    }

    [Fact]
    public void BoundedJournalAndCorruptInput()
    {
        using var f = new Fixture();
        var store = new IncidentStore(f.Root, 1, 2, f.Clock);
        var incident = f.Log.Report(new IOException(), Operation.Audio, Guid.NewGuid(), Recovery.First, 1, 3);
        for (int i = 0; i < 130; i++)
        {
            store.Record(incident with { CorrelationId = Guid.NewGuid(), KoreanTime = f.Clock.GetUtcNow() });
            f.Clock.Advance(1);
        }
        Assert.Equal(128, store.Snapshot().Length);
        var planned = f.Log.Transition(incident, Recovery.Scheduled, 1, TimeSpan.FromSeconds(3));
        Assert.Contains("다음 시도", Admin.Detail(planned));
        Assert.Null(f.Log.Transition(planned, Recovery.Cancelled, 1).Next);
        File.WriteAllText(Path.Combine(f.Root.FullName, "admin-incidents.json"), "{");
        Assert.Throws<JsonException>(() => new IncidentStore(f.Root, 1, 2, f.Clock).Snapshot());
    }

    private sealed class Relay : HttpMessageHandler
    {
        internal int Acks { get; private set; }
        internal List<string> Closed { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token)
        {
            using var doc = JsonDocument.Parse(await _request.Content!.ReadAsStringAsync(_token));
            var correlation = doc.RootElement.GetProperty("correlation").GetString();
            object data = new { };
            if (_request.RequestUri!.Segments.Last() == "close")
            {
                Closed.Add(doc.RootElement.GetProperty("data").GetProperty("session_id").GetString()!);
            }
            else if (_request.RequestUri!.Segments.Last() == "ack") { Acks++; }
            else
            {
                var row = new { session_id = new string('a', 64), channel = 1, message = 2, admin_channel = 3, admin_message = 4 };
                data = new { items = Acks > 0 ? Array.Empty<object>() : [row] };
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { correlation, data })) };
        }
    }

    [Fact]
    public async Task OnlyTheDeactivatedGuildLosesItsWatchSessionAsync()
    {
        using var f = new Fixture();
        var relay = new Relay();
        using var watch = new Watch(new("http://127.0.0.1:39752"), new string('k', 32), f.Clock, relay);
        foreach (long guild in new long[] { 7, 9, 10 })
        {
            string room = guild.ToString("x64");
            await f.Db.WriteAsync(_db => _db.Execute(
                "INSERT INTO watch_sessions(session_id,guild_id,created_by) VALUES($0,$1,42);" +
                "INSERT INTO v2_watch_intents VALUES($0,$1,42,1,10,0,1,2,3,4,0)", room, guild), default);
        }
        await watch.CloseInactiveAsync(f.Db, _guild => _guild == 9, default);
        Assert.Equal(9.ToString("x64"), Assert.Single(relay.Closed));
    }

    [Fact]
    public async Task PartialCleanupRestoresOneIncidentUntilTwoSuccessfulProbesAsync()
    {
        using var f = new Fixture();
        var relay = new Relay();
        var close = Watch.IncidentId("close", new string('a', 64));
        var button = "watch:close:" + new string('a', 64);
        Assert.True(Panel.IsControl(button, "함께 시청 · 관리자 제어"));
        Assert.False(Panel.IsControl(button, "다른 메시지"));
        Assert.False(Panel.IsControl(button + "x", "함께 시청 · 관리자 제어"));
        var confirmations = new List<Guid>();
        using var watch = new Watch(new("http://127.0.0.1:39752"), new string('k', 32), f.Clock, relay) { Cleaned = confirmations.Add };
        var log = f.Log;
        var journal = new IncidentStore(f.Root, 11, 22, f.Clock);
        log.Changed += _item => journal.Record(_item);
        var health = new Health(log, Operation.Watch);
        Task ProbeAsync(bool _fail) => health.CheckAsync(_ct => watch.CleanupAsync(
            (_message, _) => _message.Channel == 1 && _fail ? throw new UnauthorizedAccessException() : Task.CompletedTask, _ct, true), default);
        await ProbeAsync(true);
        Assert.Equal(0, relay.Acks);
        var first = journal.Snapshot().Single().Item;
        Assert.Equal("Health", first.Handler?.Class);
        Assert.Contains("Watch.cs", Admin.Detail(first));
        journal = new IncidentStore(f.Root, 11, 22, f.Clock);
        health = new Health(log, Operation.Watch);
        health.Restore(journal.Snapshot().Select(_row => _row.Item));
        await ProbeAsync(true);
        await ProbeAsync(false);
        Assert.Equal(close, confirmations.Single());
        Assert.Contains("1/2", health.Status);
        await ProbeAsync(false);
        var final = journal.Snapshot().Single().Item;
        Assert.Equal(first.CorrelationId, final.CorrelationId);
        Assert.Equal(Recovery.Recovered, final.State);
        Assert.Equal(1, relay.Acks);
    }
}
