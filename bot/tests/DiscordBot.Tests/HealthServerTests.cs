using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DiscordBot.Tests;

public sealed class HealthServerTests
{
    [Fact]
    public async Task LocalProbesAndShutdownAsync()
    {
        using var f = new Fixture();
        using var host = Program.CreateHost(f.Db, f.Config);
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<HealthServer>());
        var site = new TestServer
        {
            HealthPort = 0,
            Release = "r-aaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb",
            State = f.Root,
            Started = true,
            MusicReady = true,
            CommandsReady = true
        };
        using var client = new DiscordSocketClient();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        var gateway = new Gateway(voice, f.Log);
        using var panel = new Panel(client, site, f.Clock, f.Log, gateway, StatusCollector.Synthetic(f.Clock), f.Root);
        using var server = new HealthServer(site, gateway, panel, f.Clock, f.Db);
        await voice.StartAsync(default);
        try
        {
            await server.StartAsync(default);
            var address = server.Address;
            Assert.Equal(IPAddress.Loopback, address.Address);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://{address}"),
                Timeout = TimeSpan.FromSeconds(4)
            };
            async Task CheckAsync(string _flag, bool _value)
            {
                using var response = await http.GetAsync("/health/" + _flag);
                Assert.Equal(_value ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
                using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                var body = data.RootElement;
                Assert.Equal(3, body.EnumerateObject().Count());
                Assert.Equal(_value, body.GetProperty(_flag).GetBoolean());
                Assert.Equal("discord-bot", body.GetProperty("service").GetString());
                Assert.Equal(site.Release, body.GetProperty("release").GetString());
            }

            await CheckAsync("live", true);
            await CheckAsync("ready", false);
            await gateway.ReceiveAsync("""{"op":0,"s":1,"t":"READY","d":{"session_id":"fixture"}}""");
            await gateway.SeedAsync([]);
            await panel.DatabaseHealth.CheckAsync(f.Db.ProbeAsync, default);
            site.LastProbe = f.Clock.Now.ToUnixTimeSeconds();
            await CheckAsync("ready", true);
            string metrics = await http.GetStringAsync("/metrics");
            Assert.Contains("process_ready 1\n", metrics);
            Assert.Contains("backup_age_seconds 115\n", metrics);
            Assert.Contains("database_recent_failures 0\n", metrics);
            Assert.Contains("database_write_admitted 0\n", metrics);
            Assert.Contains("music_cache_bytes 0\n", metrics);
            site.MusicReady = false;
            await CheckAsync("ready", false);
            site.MusicReady = true;
            site.CommandsReady = false;
            await CheckAsync("ready", false);
            site.CommandsReady = true;
            f.Clock.Advance(15);
            await CheckAsync("ready", false);
            site.LastProbe = f.Clock.Now.ToUnixTimeSeconds();
            gateway.Disconnect();
            await CheckAsync("ready", false);
            using var unknown = await http.GetAsync("/unknown");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var slow = new TcpClient();
            await slow.ConnectAsync(address);
            await slow.GetStream().WriteAsync("GET /health/live "u8.ToArray());
            await CheckAsync("live", true);
            await server.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
            using var after = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(() => after.ConnectAsync(address));
        }
        finally
        {
            await server.StopAsync(default);
            await voice.StopAsync(default);
        }
    }
}
