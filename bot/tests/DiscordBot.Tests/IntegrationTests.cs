using System.Text.Json;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    [Fact]
    public void IntegratedProductionGraphAndPinning()
    {
        using var f = new Fixture();
        var s = TestServer.Parse(Config());
        var pin = new Approval(s.App, s.Production, s.Guild, s.Category, s.Master, s.General, s.Music, s.AdminChannel,
            s.ProductionLog, s.Codex, "https://watch.local.test", 9001, false);
        string config = JsonSerializer.Serialize(new
        {
            version = 1,
            environment = "production",
            master = s.Master,
            admin_channel = s.AdminChannel,
            paths = new
            {
                database = ProductionSite.C_Database,
                state = ProductionSite.C_State,
                cache = ProductionSite.C_Cache,
                release_root = "/opt/discordbot",
                backups = "/var/lib/discordbot/backups",
                audit = "/var/lib/discordbot/audit",
                operation_lock = "/var/lib/discordbot/operations.lock"
            },
            key_id = "approved",
            limits = new { },
            backup_remote = (string?)null,
            main_channels = new[] { new[] { s.Guild, s.General } },
            music_channels = new[] { new[] { s.Guild, s.Music } },
            public_origin = pin.Origin,
            ports = new { control = 9001, discord_health = 9010, watch_health = 9011, @public = 9000 }
        });
        string log = JsonSerializer.Serialize(new { version = 1, channel_id = s.ProductionLog });
        TestServer Bind(Approval _approval, string? _json = null, string? _secret = null) =>
            ProductionSite.Bind(_approval, _json ?? config, log, s.Secret, _secret ?? new string('x', 32));
        foreach (var mismatch in new[] { pin with { Owner = s.Tester }, pin with { App = s.Production },
            pin with { TrialApp = s.App }, pin with { App = s.Tester }, pin with { Guild = s.Tester }, pin with { Management = s.Guild },
            pin with { Music = s.General, Main = s.Music }, pin with { Log = s.AdminChannel }, pin with { Codex = s.Music },
            pin with { Control = 39752 }, pin with { Origin = "http://localhost" } })
        { Assert.Throws<UnauthorizedAccessException>(() => Bind(mismatch)); }
        Assert.Throws<InvalidDataException>(() => Bind(pin, config.Replace("production", "staging")));
        Assert.Throws<UnauthorizedAccessException>(() => Bind(pin, config.Replace("bot_database.db", "fixture.db")));
        Assert.Throws<UnauthorizedAccessException>(() => Bind(pin, _secret: "short"));
        foreach (var invalid in new[] { """{"executor_workers":5}""", """{"unknown":1}""", """{"task_capacity":0}""" })
        { Assert.Throws<UnauthorizedAccessException>(() => Bind(pin, config.Replace("{}", invalid))); }
        const string C_Remote = """{"kind":"git-ssh","ref":"refs/heads/db-backup","repository":"synthetic"}""";
        var withRemote = config.Replace("null", C_Remote);
        Assert.Throws<UnauthorizedAccessException>(() => Bind(pin, withRemote));
        var pinned = pin with { BackupRepository = "synthetic" };
        Assert.True(Bind(pinned, withRemote).LiveSite);
        Assert.Throws<UnauthorizedAccessException>(() => Bind(pinned, withRemote.Replace("db-backup", "main")));
        Assert.Throws<UnauthorizedAccessException>(() => Bind(pinned));
        var live = Bind(pin);
        live.State = f.Root;
        Assert.False(live.Enabled);
        Assert.True(live.LiveSite);
        Assert.True(live.Allows(pin.Management, pin.Log, live.PanelChannel));
        Assert.False(live.Allows(pin.Guild, pin.Log, live.PanelChannel));
        Assert.False(live.AllowsWatch(pin.Management, pin.Codex));
        Assert.True(live.AllowsWatch(pin.Guild, pin.Main));
        Assert.False(live.AllowGlobalCreate);
        var settings = live.LiveBinding!.Settings;
        Assert.True(settings.AwardsXp((long)pin.Guild));
        Assert.False(settings.AwardsXp((long)pin.Management));
        Assert.False(settings.AwardsXp((long)s.Tester));
        Assert.Throws<UnauthorizedAccessException>(() => Program.CreateHost(f.Db, f.Config, live));
        Assert.Throws<UnauthorizedAccessException>(() => Program.CreateHost(f.Db, settings, live, _trialTransport: _ => { }));
        using var host = Program.CreateHost(f.Db, settings, live);
        var workers = host.Services.GetServices<IHostedService>().ToArray();
        Assert.Single(workers.OfType<DiscordAdapter>());
        Assert.Single(workers.OfType<MusicWorker>());
        Assert.Single(workers.OfType<CodexWorker>());
        Assert.Single(workers.OfType<HealthServer>());
        Assert.Single(workers.OfType<DatabaseHeartbeat>());
        Assert.Equal(pin.Codex, host.Services.GetRequiredService<CodexRoute>().Channel);
        Assert.Single(host.Services.GetServices<DiscordSocketClient>());
        Assert.Equal("하나둘셋넷다섯여섯일...님이 입장하셨습니다.", MusicWorker.Welcome("하나둘셋넷다섯여섯일곱"));
    }

    [Fact]
    public void ProductionDirectoryIsBoundToServiceUserAndGroup()
    {
        Assert.True(Credential.IsServiceDirectory(0x45f8, 42, 43, 42, 43));
        Assert.True(Credential.IsServiceDirectory(0x41c0, 42, 43, 42, 43));
        Assert.False(Credential.IsServiceDirectory(0x45f8, 42, 44, 42, 43));
        Assert.False(Credential.IsServiceDirectory(0x45f8, 1, 43, 42, 43));
        Assert.False(Credential.IsServiceDirectory(0x45ff, 42, 43, 42, 43));
        Assert.False(Credential.IsServiceDirectory(0xa5f8, 42, 43, 42, 43));
        Assert.False(Credential.IsServiceDirectory(0x45f8, 0, 0, 0, 0));
    }

    [Fact]
    public void IntegratedCredentialsRequireExactAcl()
    {
        byte[] acl = Convert.FromHexString("0200000001000400FFFFFFFF020004002A00000004000000FFFFFFFF10000400FFFFFFFF20000000FFFFFFFF");
        Assert.True(Credential.IsPrivate(0x8120, 0, 42, acl));
        Assert.True(Credential.IsPrivate(0x8100, 42, 42, []));
        Assert.False(Credential.IsPrivate(0x8100, 23, 42, []));
        Assert.False(Credential.IsPrivate(0x8120, 0, 41, acl));
        Assert.False(Credential.IsPrivate(0x8120, 0, 42, []));
        Assert.False(Credential.IsPrivate(0x8124, 0, 42, acl));
        Assert.False(Credential.IsPrivate(0x4120, 0, 42, acl));
        for (int i = 0; i < acl.Length; i++)
        {
            acl[i] ^= 1;
            Assert.False(Credential.IsPrivate(0x8120, 0, 42, acl));
            acl[i] ^= 1;
        }
    }

    [Fact]
    public void GlobalPreviewDetectsDriftWithoutMutation()
    {
        var commands = Registration.CommandsFor(false);
        var rows = commands.Select((_c, _i) => Registration.Expected(7, null, (ulong)_i + 1, _c)).ToArray();
        Assert.All(Registration.Preview(7, rows), _c => Assert.Equal("유지", _c.Action));
        var changes = Registration.Preview(7, [rows[1] with { Options = "[]" }, rows[2] with { Name = "obsolete" }, rows[3] with { Permissions = 1 }]);
        Assert.Equal(6, changes.Count(_c => _c.Action == "추가"));
        Assert.Equal(2, changes.Count(_c => _c.Action.Contains("보류")));
        Assert.Single(changes, _c => _c.Action.Contains("삭제 금지"));
        Assert.Throws<InvalidDataException>(() => Registration.Preview(8, rows));
        Assert.Throws<InvalidDataException>(() => Registration.Preview(7, [rows[0], rows[0]]));
        Assert.All(Registration.CommandsFor(true, true), _c => Assert.StartsWith("시험-", _c.Name.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CombinedHostOpensBothPanelsAndStopsAsync(bool _restore)
    {
        using var f = new Fixture();
        var site = TestServer.Parse(Config().Replace(".demo." + new string('a', 24), ".aaaaaa." + new string('a', 38)).Replace("{", "{\"Register\":true,"));
        site.Combined = true;
        site.State = f.Root;
        var wire = new Wire(site) { Samples = true };
        if (_restore) { wire.SeedPythonPanel(f.Root); }
        using var host = Program.CreateHost(f.Db, site.Settings, site, _trialTransport: _config =>
        {
            _config.GatewayHost = "wss://local.invalid/?v=10&encoding=json";
            _config.WebSocketProvider = () => wire;
            _config.RestClientProvider = _ => wire;
            _config.AlwaysDownloadDefaultStickers = false;
            _config.ConnectionTimeout = 5000;
        });
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<CodexWorker>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var gateway = host.Services.GetRequiredService<Gateway>();
        var client = host.Services.GetRequiredService<DiscordSocketClient>();
        var log = host.Services.GetRequiredService<Diagnostics>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        client.Log += _log =>
        {
            if (_log.Exception != null) { errors.Enqueue(_log.Exception.GetType().Name + " " + _log.Exception.TargetSite?.Name); }
            return Task.CompletedTask;
        };
        log.Changed += _e => errors.Enqueue(_e.Code + " " + _e.Causes.FirstOrDefault()?.Origin?.File + " " + _e.Causes.FirstOrDefault()?.Origin?.Line);
        await host.StartAsync(timeout.Token);
        try
        {
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            for (int i = 0; i < 170 && !site.MusicReady && errors.Count == 0; i++) { await Task.Delay(100, timeout.Token); }
            Assert.True(site.MusicReady && site.Started && gateway.Live, $"music={site.MusicReady} started={site.Started} live={gateway.Live} connected={client.ConnectionState} stream={gateway.Stream != null} roles={site.ProductionRoles != null} {string.Join(",", errors)}");
            Assert.True(wire.RateLimited);
            if (_restore)
            {
                var saved = new PanelStore(f.Root, site.PanelChannel).Read()!;
                Assert.Equal(1400000000000000999UL, saved.Message);
                var channel = (IMessageChannel)client.GetChannel(site.PanelChannel);
                var panel = (IUserMessage)(await channel.GetMessageAsync(saved.Message.GetValueOrDefault()))!;
                Assert.Empty(panel.Embeds);
                Assert.NotNull(PanelLayout.Box(panel));
                Assert.Equal(saved.Nonce, PanelStore.Generation(PanelLayout.Footer(panel, "Discord Bot · 운영 상태")));
            }
            Assert.Equal(8, (await client.Rest.GetGuildApplicationCommands(site.Guild)).Count);
            Assert.Empty(await client.Rest.GetGlobalApplicationCommands());
            Assert.True(site.MusicCommand > 0);
            Assert.True(File.Exists(Path.Combine(f.Root.FullName, "combined", "discord-music.json")));
            Assert.True(await host.Services.GetRequiredService<Community>().HandleMessageAsync((long)site.Guild, 1, (long)site.General, 42, "가각", DateTimeOffset.UtcNow, false, timeout.Token));
        }
        finally { await host.StopAsync(timeout.Token); }
        Assert.False(site.MusicReady);
        Assert.False(site.Started);
        Assert.NotNull(new MusicFile(f.Root.CreateSubdirectory("combined")).Restore((long)site.Guild, (long)site.Music, _ => false, true));
        Assert.Equal(0, wire.Deletes);
    }
}
