using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    private static JsonNode TwoGuilds(Wire _wire, TestServer _site)
    {
        var ready = JsonSerializer.SerializeToNode(_wire.Ready())!;
        var template = ready["guilds"]![0]!;
        JsonNode Guild(ulong _guild, params ulong[] _channels)
        {
            var row = template.DeepClone();
            row["id"] = _guild;
            row["roles"]![0]!["id"] = _guild;
            row["members"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                user = new { id = _site.Master, username = "owner", bot = false, discriminator = "0001" },
                roles = Array.Empty<string>()
            }));
            var channels = new JsonArray();
            foreach (var id in _channels)
            {
                var channel = JsonSerializer.SerializeToNode(_wire.Channel(id, true))!;
                channel["type"] = 0;
                channel["guild_id"] = _guild;
                channel["parent_id"] = null;
                channel["permission_overwrites"]![0]!["id"] = _guild;
                channels.Add(channel);
            }
            row["channels"] = channels;
            return row;
        }
        ready["guilds"] = new JsonArray(Guild(_site.Guild, _site.General, _site.Music),
            Guild(_site.AdminGuild, _site.AdminChannel, _site.PanelChannel, _site.Codex),
            Guild(9001, 9101), Guild(9002, 9102), Guild(9003, 9103));
        return ready;
    }

    [Fact]
    public async Task ProductionRoutesEnforceFiveGuildBoundariesAsync()
    {
        using var fixture = new Fixture();
        var draft = TestServer.Parse(Config());
        var settings = new Settings((long)draft.Master,
            new Dictionary<long, long> { [(long)draft.Guild] = (long)draft.Music },
            new Dictionary<long, long> { [(long)draft.Guild] = (long)draft.General });
        var site = new TestServer
        {
            App = draft.App,
            Master = draft.Master,
            Guild = draft.Guild,
            Management = draft.Category,
            General = draft.General,
            Music = draft.Music,
            AdminChannel = draft.AdminChannel,
            ProductionLog = draft.ProductionLog,
            Codex = draft.Codex,
            State = fixture.Root,
            AllowGlobalCreate = true,
            LiveBinding = new(settings, (long)draft.AdminChannel, (long)draft.ProductionLog)
        };
        settings = settings with { ManagementGuild = (long)site.AdminGuild };
        var servers = settings.Servers = new GuildSettings(fixture.Root, settings);
        site.LiveBinding!.Settings.Servers = servers;
        foreach (long id in new long[] { 9001, 9002 })
        {
            servers.Update(id, 0, "approve", 0, () => (true, false));
            servers.Update(id, 1, "watch", 0, () => (false, true));
        }
        var wire = new Wire(site) { Samples = true, Global = true, Codex = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => wire,
            AlwaysDownloadDefaultStickers = false
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        Assert.False(site.Safe(client));
        await client.LoginAsync(TokenType.Bot, draft.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(stop.Token);
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = TwoGuilds(wire, site) });
            await ready.Task.WaitAsync(stop.Token);
            Assert.True(site.Safe(client));
            Assert.Equal(5, client.Guilds.Count);
            Assert.False(site.InGuild(site.AdminGuild));
            Assert.False(site.AllowsWatch(9003, 9103));
            Assert.True(site.AllowsWatch(9001, 9101));
            Assert.True(site.AllowsWatch(9002, 9102));
            servers.Update(9001, 2, "revoke", 0, () => (true, false));
            Assert.False(site.AllowsWatch(9001, 9101));
            Assert.True(site.AllowsWatch(9002, 9102));
            Assert.True(site.Safe(client));
            var registration = new Registration();
            var refusal = await Record.ExceptionAsync(() => registration.VerifyAsync(site, client, stop.Token));
            Assert.True(wire.RateLimited);
            if (refusal != null)
            {
                Assert.False(site.CommandsReady);
                await Task.Delay(1200, stop.Token);
                await registration.VerifyAsync(site, client, stop.Token);
            }
            Assert.True(site.CommandsReady && site.MusicCommand != 0);
            await registration.VerifyAsync(site, client, stop.Token);
            Assert.Equal(8, wire.Creates);
            var clock = TimeProvider.System;
            var log = new Diagnostics(NullLogger<Diagnostics>.Instance, clock);
            using var voice = new Voice(fixture.Db, settings, clock);
            var gateway = new Gateway(voice, log, site);
            var collector = StatusCollector.FromFile(clock, new(Path.Combine(fixture.Root.FullName, "missing.json")));
            using var panel = new Panel(client, site, clock, log, gateway, collector);
            await panel.StartAsync(stop.Token);
            Assert.NotNull(new PanelStore(fixture.Root, site.PanelChannel).Read()?.Message);
            Assert.Throws<InvalidDataException>(() => new PanelStore(fixture.Root, site.AdminChannel).Read());
            await new CodexDiscord(client, new(site.LiveBinding, site.AdminGuild, site.Codex, fixture.Root)).ValidateAsync(stop.Token);
            Assert.Equal(9, wire.Creates);
            Assert.Equal(0, wire.Deletes);
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }
}
