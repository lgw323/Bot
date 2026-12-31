using System.Text.Json.Nodes;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    [Fact]
    public async Task Phase10GuildIsolationAsync()
    {
        using var f = new Fixture();
        foreach (var (guild, length) in new[] { (7, 111), (8, 2) })
        {
            Assert.True(await f.Service.HandleMessageAsync(guild, 42, 11, 1, new string('a', length), f.Clock.Now, false, default));
            Assert.False(await f.Service.HandleMessageAsync(guild, 42, 11, 1, "again", f.Clock.Now, false, default));
            Assert.True(await f.Service.HandleMessageAsync(guild, 43, 11, 2, new string('b', 90), f.Clock.Now, false, default));
        }
        using var first = new Voice(f.Db, f.Config, f.Clock);
        await first.StartAsync(default);
        await first.ReadyAsync("a", [new(7, 42, 70, false), new(8, 42, 80, false)], default);
        f.Clock.Advance(35);
        await first.HandleAsync("a", 1, new(8, 42, 81, false), default);
        f.Clock.Advance(30);
        await first.HandleAsync("a", 2, new(8, 42, null, false), default);
        Assert.Equal(0, f.Service.GetProfile(7, 42).Seconds);
        Assert.Equal(65, f.Service.GetProfile(8, 42).Seconds);
        first.SetDisconnected();
        f.Clock.Advance(900);
        first.SetResumed();
        f.Clock.Advance(55);
        await first.HandleAsync("a", 3, new(7, 42, 71, false), default);
        await first.HandleAsync("a", 4, new(8, 42, 82, false), default);
        f.Clock.Advance(70);
        await first.HandleAsync("a", 5, new(8, 42, 83, false), default);
        await first.ReadyAsync("b", [new(8, 42, 83, false)], default);
        Assert.Equal(120, f.Service.GetProfile(7, 42).Seconds);
        f.Clock.Advance(5);
        await first.StopAsync(default);
        Assert.Equal(140, f.Service.GetProfile(8, 42).Seconds);
        using var second = new Voice(f.Db, f.Config, f.Clock);
        await second.StartAsync(default);
        await second.ReadyAsync("c", [new(8, 42, 80, false)], default);
        f.Clock.Advance(61);
        await second.HandleAsync("c", 1, new(8, 42, 81, false), default);
        f.Clock.Advance(500);
        using var restarted = new Voice(f.Db, f.Config, f.Clock);
        await restarted.StartAsync(default);
        await restarted.StopAsync(default);
        Assert.Equal(new Member(42, 111, 120), f.Service.GetProfile(7, 42));
        Assert.Equal(new Member(42, 2, 201), f.Service.GetProfile(8, 42));
        Assert.Equal(2, f.Service.GetProfile(7, 42).Level);
        Assert.Equal(1, f.Service.GetProfile(8, 42).Level);
        Assert.Equal([42L, 43L], f.Service.GetRanking(7).Select(_m => _m.User));
        Assert.Equal([43L, 42L], f.Service.GetRanking(8).Select(_m => _m.User));
    }

    [Fact]
    public async Task Phase10ProductionXpPolicyAsync()
    {
        using var f = new Fixture();
        Assert.True(await f.Service.HandleMessageAsync(8, 42, 10, 1, new string('a', 111), f.Clock.Now, false, default));
        using var old = new Voice(f.Db, f.Config, f.Clock);
        await old.StartAsync(default);
        await old.ReadyAsync("before", [new(8, 42, 80, false)], default);
        f.Clock.Advance(120);
        await old.HandleAsync("before", 1, new(8, 42, null, false), default);
        await old.HandleAsync("before", 2, new(8, 42, 80, false), default);
        f.Clock.Advance(90);
        await old.HandleAsync("before", 3, new(8, 42, 81, false), default);
        var config = f.Config with { ManagementGuild = 8 };
        var service = new Community(f.Db, config, f.Clock);
        Assert.False(await service.HandleMessageAsync(8, 42, 10, 2, "admin", f.Clock.Now, false, default));
        Assert.False(await service.HandleMessageAsync(9, 42, 10, 3, "unknown", f.Clock.Now, false, default));
        Assert.True(await service.HandleMessageAsync(7, 42, 10, 2, "friend", f.Clock.Now, false, default));
        using var voice = new Voice(f.Db, config, f.Clock);
        await voice.StartAsync(default);
        await voice.ReadyAsync("new", [new(7, 42, 70, false), new(8, 42, 80, false)], default);
        f.Clock.Advance(66);
        Assert.False(await voice.HandleAsync("new", 1, new(8, 42, 81, false), default));
        Assert.False(await voice.HandleAsync("new", 2, new(8, 42, null, false), default));
        Assert.Equal(0L, f.Db.Read(_s => _s.GetValue("SELECT count(*) FROM v2_engagement_voice WHERE guild_id=8")));
        await voice.StopAsync(default);
        Assert.Equal(new Member(42, 6, 66), service.GetProfile(7, 42));
        Assert.Equal(new Member(42, 111, 120), Assert.Single(service.GetRanking(8)));
        Assert.True((config with { Birthdays = new Dictionary<long, long> { [7] = 88, [9] = 98 } }).AwardsXp(9));
    }

    private static TestServer Phase10Site()
    {
        var row = JsonNode.Parse(Config().Replace(".demo." + new string('a', 24), ".aaaaaa." + new string('a', 38)))!;
        row["Register"] = true;
        row["Relay"] = true;
        row["Codex"] = 100000000000000090UL;
        row.AsObject().Remove("Tester");
        var site = TestServer.Parse(row.ToJsonString());
        site.Combined = true;
        return site;
    }
    private const ulong C_Old = 100000000000000099;

    [Fact]
    public async Task Phase10SyntheticMembersAsync()
    {
        using var f = new Fixture();
        var site = Phase10Site();
        var run = new TrialRun(site, new() { Original = C_Old }, true, f.Root.FullName, new byte[32]);
        await site.SeedAsync(f.Db, default);
        var service = new Community(f.Db, site.Settings, f.Clock);
        long g = (long)site.Guild;
        Assert.Equal([110, 109, 90, 80, 79, 55, 35, 20, 10, 5], service.GetRanking(g).Select(_r => _r.Level));
        var rows = service.Standings(g, TestServer.Lookup(13), false, TestServer.Lookup);
        Assert.Equal(11, rows.Count);
        Assert.Equal(rows[9].Data.Total, rows[10].Data.Total);
        Assert.True(rows[10].Mine);
        Assert.Equal(3, service.GetBirthdays(g).Count(_m => _m.IsDue(new(2099, 2, 28))));
        foreach (int level in new[] { 1, 79, 80, 90, 109, 110 }) { await run.LevelAsync(f.Db, level, default); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => run.LevelAsync(f.Db, 10000, default));
    }

    [Fact]
    public void Phase10RejectsAmbiguity()
    {
        using var f = new Fixture();
        var s = Phase10Site();
        TrialRun Run(TrialOptions _o) => new(s, _o, false, f.Root.FullName, new byte[32]);
        Assert.Throws<UnauthorizedAccessException>(() => Run(new() { Original = s.Guild }));
        Assert.Throws<UnauthorizedAccessException>(() => Run(new() { Original = C_Old, Mention = true }));
        Assert.Throws<UnauthorizedAccessException>(() => Run(new() { Original = C_Old, Media = true }));
        Assert.Throws<InvalidOperationException>(() => Run(new() { Original = C_Old, Recover = true, Cleanup = true }));
        Run(new() { Original = C_Old });
        Assert.False(s.GuildsAllowed([C_Old]));
        Assert.False(s.GuildsAllowed([C_Old, s.Guild, 999]));
        Assert.True(s.GuildsAllowed([C_Old, s.Guild]));
        Assert.False(TrialRun.PinnedChannel(s.Codex));
        Assert.False(s.Allows(s.Guild, s.Codex, s.AdminChannel));
        Assert.Equal(14, TrialRun.Missing([]).Length);
        Assert.Equal(13, TrialRun.Missing(["mp_save", "other"]).Length);
        Assert.Throws<InvalidDataException>(() => TrialRun.Missing(["mp_save", "MP_SAVE"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Phase10CodexSequence(bool _ping)
    {
        var all = TrialRun.Alerts(42, _ping, DateTimeOffset.UtcNow).ToArray();
        Assert.Equal(11, all.Length);
        Assert.Equal(4, all.Count(_x => _x.Edit > 0));
        Assert.Equal(1, all[1].Edit);
        Assert.Equal(_ping ? 1 : 0, all.Count(_x => _x.Message.Text.Contains("<@42>")));
        Assert.All(all, _x =>
        {
            Assert.StartsWith("[시험]", _x.Message.Text);
            Assert.StartsWith("[시험]", _x.Message.Card.Embed.Title);
            if (_x.Edit != 0) { Assert.DoesNotContain("@", _x.Message.Text); }
        });
        Assert.Equal(5, all[5].Edit);
        Assert.Contains("종료", all.Last().Message.Card.Embed.Title);
    }

    [Fact]
    public void ReportReviewUsesSyntheticCardsAndMatchingEdits()
    {
        var samples = TrialRun.ReportSamples(DateTimeOffset.UtcNow);
        Assert.Equal(16, samples.Count);
        foreach (var (key, (card, previous)) in samples)
        {
            Assert.Equal(key != "legacy", card.Report);
            if (previous != null)
            {
                string Id(Card _card) => _card.Embed.Description.Split("Correlation ID\n")[1].Split('\n')[0];
                Assert.Equal(Id(samples[previous].Card), Id(card));
            }
            if (card.Report) { Assert.Single(PanelLayout.Build(card, Picture.Banner(card.Banner!).Name, null).Components); }
        }
        Assert.Contains("RESUMED", samples["resumed"].Card.Embed.Description);
        Assert.Contains("30초 지속", samples["stable"].Card.Embed.Description);
        Assert.Contains("미확인", samples["unknown"].Card.Embed.Title);
    }

    [Fact]
    public void Phase10SimulatedDiagnostics()
    {
        using var f = new Fixture();
        Assert.Equal("http_403", TrialRun.Fault(f.Log, "http").Code);
        Assert.Equal("tool_text_403_unconfirmed", TrialRun.Fault(f.Log, "tool").Code);
        Assert.Equal("database_busy", TrialRun.Fault(f.Log, "lock").Code);
        foreach (var name in new[] { "backup", "gateway", "invite", "cleanup", "retry", "exhaust", "prepare" })
        {
            var fault = TrialRun.Fault(f.Log, name);
            Assert.StartsWith("[모의 장애]", Admin.Error(fault).Embed.Title);
            Assert.Contains("실제 재생과 무관", Admin.Detail(fault));
            var actual = fault with { Handler = new("bot/MusicPlayer.cs", 1, "CycleAsync") };
            Assert.DoesNotContain("모의 장애", Admin.Error(actual).Embed.Title);
            Assert.DoesNotContain("실제 재생과 무관", Admin.Detail(actual));
            Assert.True(fault.Handler is { Line: > 0, Method: "Fault" });
            Assert.Equal("bot/TrialCases.cs", fault.Causes.Single().Origin?.File);
        }
    }

    [Theory]
    [InlineData("production")]
    [InlineData("extra")]
    [InlineData("public")]
    [InlineData("owner")]
    [InlineData("log")]
    [InlineData("codex")]
    [InlineData("openAlert")]
    [InlineData("otherHuman")]
    [InlineData("absent")]
    [InlineData("missingChannel")]
    public async Task Phase10UnsafeGuildAsync(string _reason)
    {
        using var f = new Fixture();
        var site = Phase10Site();
        bool personal = _reason is "log" or "codex" or "openAlert" or "otherHuman" or "absent" or "missingChannel";
        var run = new TrialRun(site, new() { Personal = personal, Original = personal ? site.Guild : C_Old, Codex = true }, false, f.Root.FullName, new byte[32]);
        var wire = new Wire(site) { Private = true, HiddenCode = _reason == "missingChannel" ? 10003 : 0, ProductionPresent = _reason == "production" || personal && _reason != "absent" };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => wire,
            AlwaysDownloadDefaultStickers = false
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
        await client.LoginAsync(Discord.TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(limit.Token);
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            var frame = System.Text.Json.JsonSerializer.SerializeToNode(wire.Ready())!;
            var guild = frame["guilds"]![0]!;
            if (_reason == "log" || _reason == "codex")
            {
                int index = _reason == "log" ? 7 : 6;
                guild["channels"]![index]!["permission_overwrites"]![1]!["allow"] = "1024";
            }
            if (_reason == "openAlert") { guild["channels"]![3]!["permission_overwrites"]![0]!["deny"] = "0"; }
            if (_reason == "otherHuman") { guild["member_count"] = 4; }
            if (_reason == "extra") { guild["member_count"] = 3; }
            if (_reason == "owner") { guild["owner_id"] = site.Production; }
            if (_reason == "public") { guild["channels"]![1]!["permission_overwrites"]![0]!["deny"] = "0"; }
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = frame });
            await ready.Task.WaitAsync(limit.Token);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => run.CheckAsync(client, new() { CancelToken = limit.Token }));
            Assert.False(run.Verified);
            Assert.Equal(0, wire.Creates + wire.Edits + wire.Deletes);
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, true, 50001)]
    public async Task Phase10PrivateWireAsync(bool _recover, bool _personal, int _hiddenCode = 0)
    {
        using var f = new Fixture();
        var site = Phase10Site();
        site.State = f.Root;
        var run = new TrialRun(site, new() { Personal = _personal, Original = _personal ? site.Guild : C_Old, Cleanup = !_recover, Codex = true }, false, f.Root.FullName, new byte[32]);
        await site.SeedAsync(f.Db, default);
        var wire = new Wire(site) { Samples = true, Private = true, HiddenCode = _hiddenCode, ProductionPresent = _personal };
        using var host = Program.CreateHost(f.Db, site.Settings, site, _trialTransport: _config =>
        {
            _config.GatewayHost = "wss://local.invalid/?v=10&encoding=json";
            _config.WebSocketProvider = () => wire;
            _config.RestClientProvider = _ => wire;
            _config.AlwaysDownloadDefaultStickers = false;
            _config.ConnectionTimeout = 5000;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(42));
        var log = host.Services.GetRequiredService<Diagnostics>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        log.Changed += _e => errors.Enqueue(_e.Code + " " + _e.Causes.FirstOrDefault()?.Origin);
        string receipt = Path.Combine(f.Root.FullName, "pending.bin");
        await host.StartAsync(timeout.Token);
        try
        {
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            for (int i = 0; i < 160 && !site.MusicReady && errors.IsEmpty; i++) { await Task.Delay(100, timeout.Token); }
            Assert.True(site.MusicReady && run.Verified && site.Started, string.Join(",", errors));
            if (_recover)
            {
                // A fresh instance only gets an authenticated receipt, never the old in-memory ownership list.
                var restore = new TrialRun(site, new() { Personal = _personal, Original = _personal ? site.Guild : C_Old, Cleanup = true, Recover = true }, false, f.Root.FullName, new byte[32]);
                var client = host.Services.GetRequiredService<DiscordSocketClient>();
                await restore.CheckAsync(client, new Discord.RequestOptions { CancelToken = timeout.Token });
            }
            else
            {
                await run.ActAsync(host.Services, "icons.text", timeout.Token);
                Assert.True(run.TextOnly);
                await run.ActAsync(host.Services, "icons.normal", timeout.Token);
                Assert.False(run.TextOnly);
                await run.ActAsync(host.Services, "codex", timeout.Token);
                await run.ActAsync(host.Services, "codex", timeout.Token);
                Assert.Equal(17, wire.Creates);
                Assert.True(wire.Edits >= 6);
            }
            Assert.True(File.Exists(receipt));
            Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => new TrialRun(Phase10Site(),
                new() { Original = C_Old, Cleanup = true, Recover = true }, false, f.Root.FullName, Enumerable.Repeat((byte)1, 32).ToArray()));
        }
        finally { await host.StopAsync(timeout.Token); }
        Assert.Equal(_recover ? 10 : 17, wire.Deletes);
        Assert.False(File.Exists(receipt));
    }
}
