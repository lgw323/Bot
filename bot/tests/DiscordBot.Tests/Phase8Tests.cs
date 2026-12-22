using Discord;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using System.Net;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class Phase8Tests
{
    [Fact]
    public async Task RestartHostWhileWritingAsync()
    {
        using var f = new Fixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (int i = 0; i < 12; i++)
        {
            using var host = Program.CreateHost(f.Db, f.Config);
            await host.StartAsync(timeout.Token);
            var voice = host.Services.GetRequiredService<Voice>();
            while (f.Db.Read(_db => _db.GetValue("SELECT epoch FROM v2_engagement_runtime")) == null)
            {
                await Task.Delay(10, timeout.Token);
            }
            await voice.ReadyAsync("test", [new(7, 1, 3, false)], timeout.Token);
            var pending = Enumerable.Range(0, 10).Select(_n => f.MessageAsync(1000 + i * 10 + _n)).ToArray();
            await host.StopAsync(timeout.Token);
            Assert.All(await Task.WhenAll(pending), _ok => Assert.True(_ok));
            Assert.Null(f.Db.Read(_db => _db.GetValue("SELECT epoch FROM v2_engagement_runtime")));
            Assert.Null(f.Db.Read(_db => _db.GetValue("SELECT epoch FROM v2_engagement_voice")));
        }
        Assert.Equal(120L, f.Db.Read(_db => _db.GetValue("SELECT count(*) FROM v2_engagement_events")));
    }

    [Fact]
    public async Task CrashBeforeAtomicMoveAsync()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        for (int i = 0; i < 3; i++)
        {
            var root = Directory.CreateTempSubdirectory("bot-crash8-");
            try
            {
                var info = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = root.FullName,
                    ArgumentList = { typeof(Program).Assembly.Location, "--music-lab", "0" }
                };
                using var worker = Process.Start(info)!;
                try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                finally
                {
                    if (!worker.HasExited) { worker.Kill(true); await worker.WaitForExitAsync(); }
                }
                Assert.NotEqual(0, worker.ExitCode);
                Assert.Single(root.GetFiles("*.part"));
                var state = new MusicFile(root);
                var restored = state.Restore(1, 2, _id => _id == 3, true);
                Assert.NotNull(restored);
                Assert.Equal(1, restored.Revision);
                Assert.Equal(5, restored.Elapsed);
                state.Save(restored with { Revision = 3 });
                Assert.Empty(root.GetFiles("*.part"));
            }
            finally { root.Delete(true); }
        }
    }

    [Fact]
    public async Task CancellationReapsHelperTreeAsync()
    {
        using var f = new Fixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string marker = Path.Combine(f.Root.FullName, "children");
        string python = Environment.GetEnvironmentVariable("BOT_PYTHON")!;
        const string C_Script = """
            import os,subprocess,sys,time
            proc=subprocess.Popen([sys.executable,'-IB','-c','import time; time.sleep(15)'])
            print(os.getpid(),proc.pid,file=open(sys.argv[1],'w'))
            time.sleep(15)
            """;
        var job = MediaTools.RunAsync(python, ["-IB", "-c", C_Script, marker], 14, 1000, timeout.Token);
        while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
        {
            if (job.IsCompleted) { await job; }
            await Task.Delay(20, timeout.Token);
        }
        var pids = File.ReadAllText(marker).Trim().Split(' ').Select(int.Parse).ToArray();
        Assert.Equal(2, pids.Length);
        using var child = Process.GetProcessById(pids[0]);
        using var descendant = Process.GetProcessById(pids[1]);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        Assert.True(child.WaitForExit(2000));
        Assert.True(descendant.WaitForExit(2000));
    }

    [Fact]
    public void ProductionProjectionRequiresIndependentEvidence()
    {
        const string C_Config = """{"version":1,"environment":"production","master":20,"admin_channel":30,"main_channels":[[80,40]],"music_channels":[[80,50]]}""";
        const string C_Log = """{"version":1,"channel_id":31}""";
        var channels = new Dictionary<long, long> { [30] = 90, [31] = 90, [40] = 80, [50] = 80 };
        DiscordBinding Read(ulong _credential = 11, string _config = C_Config, string _secretName = "discord_token") =>
            DiscordBinding.Validate(_config, C_Log, 11, 12, _credential, [_secretName, "control_key"], channels, 90);
        Assert.Equal(50, Read().Settings.Music[80]);
        Assert.Throws<UnauthorizedAccessException>(() => Read(12));
        Assert.Throws<UnauthorizedAccessException>(() => Read(_secretName: "db_key"));
        Assert.Throws<InvalidDataException>(() => Read(_config: C_Config.Replace("production", "staging")));
        Assert.Throws<UnauthorizedAccessException>(() => Read(_config: C_Config.Replace("50", "40")));
        channels[31] = 80;
        Assert.Throws<UnauthorizedAccessException>(() => Read());
    }

    [Fact]
    public void PublicMentionMatchesCatalog()
    {
        Assert.True(Registration.IsHelp("<@42> help", 42));
        Assert.True(Registration.IsHelp("<@!42> help ", 42));
        foreach (var input in new[] { "help", "<@43> help", "<@42> help me", "<@42>help" })
        {
            Assert.False(Registration.IsHelp(input, 42));
        }
        var body = string.Join(" ", Registration.Help().Fields.Select(_f => _f.Name + _f.Value));
        var names = Registration.CommandsFor(false).Select(_c => _c.Name.Value).ToHashSet();
        Assert.Equal(8, names.Count);
        Assert.All(names, _name => Assert.Contains("/" + _name, body));
        Assert.DoesNotContain("요약", body);
        Assert.Contains("보관함", body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncOnceAndValidateAsync(bool _trial)
    {
        ulong? guild = _trial ? 99UL : null;
        var sync = new Registration();
        List<Registration.Remote> rows = [];
        int writes = 0;
        Task<Registration.Remote[]> ReadAsync() => Task.FromResult(rows.ToArray());
        async Task<Registration.Remote> CreateAsync(SlashCommandProperties _command)
        {
            await Task.Yield();
            var row = Registration.Expected(7, guild, (ulong)++writes, _command);
            rows.Add(row);
            if (writes == 1) { throw new TimeoutException(); }
            return row;
        }
        Task RunAsync() => sync.SyncAsync(7, guild, ReadAsync, CreateAsync);
        await Assert.ThrowsAsync<TimeoutException>(RunAsync);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => RunAsync()));
        await RunAsync();
        Assert.Equal(_trial ? 6 : 8, writes);
        rows[0] = rows[0] with { App = 8 };
        await Assert.ThrowsAsync<InvalidDataException>(RunAsync);
        rows[0] = rows[0] with { App = 7, Guild = 44 };
        await Assert.ThrowsAsync<InvalidDataException>(RunAsync);
        rows[0] = rows[0] with { Guild = guild, Options = "[]" };
        await Assert.ThrowsAsync<InvalidDataException>(RunAsync);
        Assert.Equal(_trial ? 6 : 8, writes);
    }

    [Fact]
    public async Task CrashSettlesObservedOnlyOnceAsync()
    {
        using var f = new Fixture();
        InteropTests.Run(f.FileName, "epoch");
        using var old = new Voice(f.Db, f.Config, f.Clock);
        await old.StartAsync(default);
        var presence = new Presence(7, 1, 2, false);
        await old.ReadyAsync("first", [presence, presence], default);
        f.Clock.Advance(61);
        await old.HandleAsync("first", 2, presence with { Channel = 4 }, default);
        Assert.False(await old.HandleAsync("first", 1, presence, default));
        f.Clock.Advance(300);
        using var next = new Voice(f.Db, f.Config, f.Clock);
        await next.StartAsync(default);
        await next.StartAsync(default);
        await old.StopAsync(default);
        await next.ReadyAsync("second", [presence], default);
        f.Clock.Advance(64);
        next.SetDisconnected();
        f.Clock.Advance(3600);
        next.SetDisconnected();
        next.SetResumed();
        await next.StopAsync(default);
        await next.StopAsync(default);
        Assert.Equal(125, f.Service.GetProfile(7, 1).Seconds);
        Assert.Equal(f.Service.GetProfile(8, 1), f.Service.GetProfile(7, 1));
    }

    [Fact]
    public async Task ToolCodesExcludeRawDiagnosticsAsync()
    {
        using var f = new Fixture();
        var ffmpeg = await Assert.ThrowsAsync<ToolFailure>(() => MediaTools.RunAsync("ffmpeg",
            ["-nostdin", "-v", "error", "-unknown-option"], 5, 100, default));
        var extractor = await Assert.ThrowsAsync<ToolFailure>(() => MediaTools.RunAsync(
            Environment.GetEnvironmentVariable("BOT_PYTHON")!,
            ["-IB", "-c", "import sys;sys.exit('synthetic-private-text')", "yt_dlp"], 5, 100, default));
        Assert.Equal("ffmpeg_exit", f.Log.Report(ffmpeg, Operation.Audio, Guid.NewGuid()).Code);
        var failure = f.Log.Report(extractor, Operation.Audio, Guid.NewGuid());
        Assert.Equal("extractor_exit", failure.Code);
        Assert.DoesNotContain("synthetic-private-text", Admin.Detail(failure));
        Assert.Contains("bot/MediaTools.cs L", Admin.Detail(failure));
    }

    [Fact]
    public async Task DbFailureAndConsecutivePassesAsync()
    {
        using var f = new Fixture();
        List<Incident> items = [];
        var log = f.Log;
        log.Changed += items.Add;
        var health = new Health(log, Operation.Database);
        Task ProbeAsync() => health.CheckAsync(f.Db.ProbeAsync, default);
        await ProbeAsync();
        Assert.Equal("정상", health.Status);
        using (var other = f.Open())
        using (other.BeginTransaction(deferred: false))
        {
            await ProbeAsync();
            Assert.Equal("장애", health.Status);
            Assert.Equal("database_busy", items.Single().Code);
        }
        await ProbeAsync();
        Assert.Contains("1/2", health.Status);
        await f.Db.WriteAsync(_db => _db.Execute("PRAGMA user_version=1"), default);
        await ProbeAsync();
        Assert.Equal("장애", health.Status);
        await f.Db.WriteAsync(_db => _db.Execute("PRAGMA user_version=0"), default);
        await ProbeAsync();
        Assert.Contains("1/2", health.Status);
        await ProbeAsync();
        Assert.Equal("정상", health.Status);
        Assert.Equal(Recovery.Recovered, items.Last().State);
        Assert.Single(items.Select(_i => _i.CorrelationId).Distinct());
        using var readOnly = Database.OpenReadOnly(f.FileName);
        await health.CheckAsync(readOnly.ProbeAsync, default);
        Assert.Equal("장애", health.Status);
        await health.CheckAsync(_ => throw new UnauthorizedAccessException(), default);
        Assert.Equal("authorization", items.Last().Code);
        File.WriteAllBytes(f.FileName, new byte[4096]);
        await ProbeAsync();
        Assert.Equal("data_integrity", items.Last().Code);
        File.Delete(f.FileName);
        await ProbeAsync();
        Assert.False(File.Exists(f.FileName));
        Assert.Equal("장애", health.Status);
    }

    [Fact]
    public void PanelDeletionRotationAndReceipts()
    {
        using var f = new Fixture();
        PanelStore Open() => new(f.Root, 8);
        var entry = Open().Published(Open().Claim().Nonce, 100);
        for (ulong i = 101; i < 105; i++)
        {
            var pending = Open().Rotate(entry);
            Assert.Null(Open().Read()!.Message);
            entry = Open().Retire(Open().Published(pending.Nonce, i));
        }
        var deleted = Open().ReplaceDeleted(entry);
        Assert.Throws<InvalidOperationException>(() => Open().ReplaceDeleted(entry));
        Assert.Null(Open().Read()!.Message);
        Assert.NotEqual(entry.Nonce, deleted.Nonce);
        Assert.True(Open().ClaimRequest(99, f.Clock.Now));
        Assert.False(Open().ClaimRequest(99, f.Clock.Now));
        Assert.Equal("panel:latest", Admin.Latest().Components.OfType<ActionRowComponent>().Single()
            .Components.OfType<ButtonComponent>().Single().CustomId);
    }

    [Fact]
    public void ServiceCollectorReadsUtcAndTimerMicroseconds()
    {
        var clock = new Clock();
        long now = clock.Now.ToUnixTimeSeconds();
        string units = "Id=discordbot-backup.timer\nLoadState=loaded\nActiveState=active\n\n" +
            "Id=discordbot-backup-retry.service\nResult=timeout\nExecMainExitTimestamp=Sat 2027-02-27 23:59:58 UTC\n";
        string timers = JsonSerializer.Serialize(new[] { new { unit = "discordbot-backup.timer", next = (now + 10800) * 1000000 } });
        string json = JsonSerializer.Serialize(new { status = "success", data = now - 34000, verified = now - 33000, attempted = now - 35000 });
        var collector = new StatusCollector(clock, () => StatusCollector.FromSystemd(now, json, units, timers, true, null));
        var card = collector.Read().Backup;
        Assert.Contains("서비스 실패", card.Result);
        Assert.Contains("예약 누락", card.Next);
        Assert.Equal("목표 이내", card.Goal);
        Assert.Contains("미충족", card.Deployment);
        json = JsonSerializer.Serialize(new { status = "success", data = now - 34000, verified = now - 33000, attempted = now - 40 });
        units = units.Replace("Result=timeout", "Result=success");
        Assert.Contains("복원 검증 미확인", collector.Read().Backup.Result);
        units += "\nId=discordbot-backup.timer\n";
        Assert.Equal(Backup.Unknown, collector.Read().Backup);
    }

    private sealed class Relay : HttpMessageHandler
    {
        internal int Acks { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token)
        {
            using var doc = JsonDocument.Parse(await _request.Content!.ReadAsStringAsync(_token));
            var correlation = doc.RootElement.GetProperty("correlation").GetString();
            object data = new { items = new[] { new { session_id = new string('a', 64), channel = 1, message = 2, admin_channel = 3, admin_message = 4 } } };
            if (_request.RequestUri!.Segments.Last() == "ack") { Acks++; data = new { }; }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { correlation, data })) };
        }
    }

    [Fact]
    public async Task WatchRestartAndRecoveryAsync()
    {
        using var f = new Fixture();
        var log = f.Log;
        List<Incident> items = [];
        log.Changed += items.Add;
        var health = new Health(log, Operation.Watch);
        List<long> deleted = [];
        for (int i = 0; i < 6; i++)
        {
            var relay = new Relay();
            using var watch = new Watch(new("http://127.0.0.1:39752"), new string('k', 32), f.Clock, relay);
            await health.CheckAsync(_ct => watch.CleanupAsync((_ref, _) =>
            {
                if (i < 4 && _ref.Channel == 1) { throw new UnauthorizedAccessException(); }
                deleted.Add(_ref.Message);
                return Task.CompletedTask;
            }, _ct), default);
            Assert.Equal(i < 4 ? 0 : 1, relay.Acks);
            Assert.Equal(i == 5, health.Status == "정상");
        }
        Assert.Equal(6, deleted.Count(_id => _id == 4));
        Assert.Equal(Recovery.Recovered, items.Last().State);
        Assert.Single(items.Select(_i => _i.CorrelationId).Distinct());
    }

    [Fact]
    public async Task OrderAndPythonRecoveryAsync()
    {
        using var f = new Fixture();
        var shelf = new MusicShelf(f.Db);
        await shelf.EnableAsync(default);
        foreach (char key in "bca")
        {
            await shelf.SaveAsync(1, MusicTests.S_Song with { Url = "https://youtu.be/" + new string(key, 11) }, default);
        }
        var urls = shelf.List(1).Select(_s => _s.Url).ToArray();
        InteropTests.Run(f.FileName, "order");
        Assert.Equal(urls, shelf.List(1).Select(_s => _s.Url));
        await shelf.RollbackAsync(default);
        using var restored = Database.OpenReadOnly(f.FileName);
        Assert.Equal(3, new Library(restored).GetFavorites(1).Count);
    }
}
