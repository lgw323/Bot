using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DiscordBot.Tests;

public sealed partial class CodexTests
{
    private sealed class Api(Clock _clock) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal string? Override { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token)
        {
            Assert.Equal(HttpMethod.Get, _request.Method);
            Assert.Contains("github.com/lgw323/Bot", _request.Headers.UserAgent.ToString());
            string path = _request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var now = _clock.Now;
            var response = Response(now, Override ?? (path == "/api/forecast" ? Forecast(now) :
                JsonSerializer.Serialize(new { fetched_at = now, stale = false, tweets = Array.Empty<object>(), events = Array.Empty<object>() })));
            response.StatusCode = Status;
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            return Task.FromResult(response);
        }
    }

    private sealed class Channel : ICodexChannel
    {
        internal bool FailValidation { get; set; }
        internal bool LoseResponse { get; set; }
        internal bool Found { get; set; } = true;
        internal List<CodexMessage> Sent { get; } = [];
        internal int Searches { get; private set; }
        public Task ValidateAsync(CancellationToken _token) => FailValidation ? throw new UnauthorizedAccessException() : Task.CompletedTask;
        public Task<ulong?> FindAsync(string _receipt, CancellationToken _token)
        {
            if (!Sent.Any(_msg => _msg.Card.Embed.Footer!.Value.Text.EndsWith(_receipt, StringComparison.Ordinal)))
            {
                return Task.FromResult<ulong?>(null);
            }
            Searches++;
            return Task.FromResult<ulong?>(Found ? 50UL : null);
        }
        public Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token)
        {
            Sent.Add(_message);
            return LoseResponse ? throw new TimeoutException() : Task.FromResult(50UL);
        }
    }

    private static CodexRoute Route(Fixture _fixture) => new(new(_fixture.Config, 12, 13), 7, 55, _fixture.Root);

    [Fact]
    public async Task FailClosedAsync()
    {
        using var f = new Fixture();
        var route = Route(f);
        Assert.True(route.Allows(7, 55, 42, false, true));
        Assert.False(route.Allows(8, 55, 42, false, true));
        Assert.False(route.Allows(7, 54, 42, false, true));
        Assert.False(route.Allows(7, 55, 43, false, true));
        Assert.False(route.Allows(7, 55, 42, true, true));
        Assert.False(route.Allows(7, 55, 42, false, false));
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var channel = new Channel();
        foreach (ulong id in new ulong[] { 0, 7, 12, 13, 42, 88, 99 })
        {
            var monitor = new CodexMonitor(route with { Channel = id }, f.Clock, http, channel);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => monitor.TickAsync(default));
        }
        Assert.Empty(api.Paths);
        using var host = Program.CreateHost(f.Db, f.Config);
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<CodexWorker>());
        using var wired = Program.CreateHost(f.Db, f.Config, _codex: route);
        Assert.Single(wired.Services.GetServices<IHostedService>().OfType<CodexWorker>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartAfterLostResponseAsync(bool _found)
    {
        using var f = new Fixture();
        f.Clock.Now = S_Start;
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var channel = new Channel { LoseResponse = true, Found = _found };
        Task RestartAsync() => new CodexMonitor(Route(f), f.Clock, http, channel).TickAsync(default);
        await Assert.ThrowsAsync<TimeoutException>(RestartAsync);
        await RestartAsync();
        Assert.Single(api.Paths);
        f.Clock.Advance(65);
        channel.LoseResponse = false;
        if (_found) { await RestartAsync(); }
        else { await Assert.ThrowsAsync<InvalidDataException>(RestartAsync); }
        f.Clock.Advance(65);
        await RestartAsync();
        Assert.Single(channel.Sent);
        Assert.Equal(1, channel.Searches);
        Assert.Equal(["/api/forecast", "/api/feed", "/api/forecast"], api.Paths);
        f.Clock.Now = S_Start.AddHours(12);
        await RestartAsync();
        f.Clock.Advance(65);
        await RestartAsync();
        Assert.Equal(2, channel.Sent.Count);
        Assert.Contains("임박", channel.Sent.Last().Card.Embed.Title);
        Assert.Empty(f.Root.GetFiles("*.part"));
    }

    [Fact]
    public async Task ThrottleAndOutageAsync()
    {
        using var f = new Fixture();
        f.Clock.Now = S_Start;
        using var api = new Api(f.Clock) { Status = HttpStatusCode.TooManyRequests };
        using var http = new HttpClient(api);
        var channel = new Channel();
        Task TickAsync() => new CodexMonitor(Route(f), f.Clock, http, channel).TickAsync(default);
        await Assert.ThrowsAsync<HttpRequestException>(TickAsync);
        f.Clock.Advance(299);
        await TickAsync();
        Assert.Single(api.Paths);
        f.Clock.Advance(1);
        api.Status = HttpStatusCode.BadGateway;
        await Assert.ThrowsAsync<HttpRequestException>(TickAsync);
        f.Clock.Advance(65);
        api.Status = HttpStatusCode.OK;
        api.Override = "{";
        await Assert.ThrowsAnyAsync<JsonException>(TickAsync);
        Assert.Empty(channel.Sent);
        api.Override = null;
        f.Clock.Advance(65);
        await TickAsync();
        f.Clock.Advance(65);
        channel.FailValidation = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(TickAsync);
        Assert.Empty(channel.Sent);
        channel.FailValidation = false;
        f.Clock.Advance(65);
        await TickAsync();
        f.Clock.Advance(65);
        await TickAsync();
        Assert.Single(channel.Sent);
        using var gate = File.Open(Path.Combine(f.Root.FullName, "codex-alerts.json.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<IOException>(TickAsync);
    }
    [Fact]
    public async Task RestoreAndCorruptionAsync()
    {
        using var f = new Fixture();
        f.Clock.Now = S_Start;
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var channel = new Channel();
        Task TickAsync() => new CodexMonitor(Route(f), f.Clock, http, channel).TickAsync(default);
        string file = Path.Combine(f.Root.FullName, "codex-alerts.json");
        await TickAsync();
        byte[] backup = File.ReadAllBytes(file);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
        f.Clock.Now = S_Start.AddHours(12);
        await TickAsync();
        f.Clock.Advance(65);
        await TickAsync();
        Assert.Equal(2, channel.Sent.Count);
        File.WriteAllBytes(file, backup);
        await TickAsync();
        f.Clock.Advance(65);
        await TickAsync();
        Assert.Equal(2, channel.Sent.Count);
        Assert.Equal(1, channel.Searches);
        int polls = api.Paths.Count;
        File.WriteAllText(file, "{");
        await Assert.ThrowsAnyAsync<JsonException>(TickAsync);
        Assert.Equal("{", File.ReadAllText(file));
        var wrong = JsonSerializer.Deserialize<CodexState>(backup)!;
        wrong.Cases[0].NextHours = 9;
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(wrong));
        await Assert.ThrowsAsync<InvalidDataException>(TickAsync);
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new CodexState { Version = 1, Destination = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(TickAsync);
        File.WriteAllBytes(file, new byte[4194305]);
        await Assert.ThrowsAsync<InvalidDataException>(TickAsync);
        Assert.Equal(polls, api.Paths.Count);
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(file, backup);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            await Assert.ThrowsAsync<InvalidDataException>(TickAsync);
        }
    }
}
