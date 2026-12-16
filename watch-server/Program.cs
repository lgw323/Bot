using System.Net;
using Microsoft.Data.Sqlite;

var origin = Relay.Setting("WATCH_ORIGIN");
var release = Relay.Setting("WATCH_RELEASE");
var web = int.Parse(Relay.Setting("WATCH_PUBLIC_PORT"));
var control = int.Parse(Relay.Setting("WATCH_CONTROL_PORT"));
var health = int.Parse(Relay.Setting("WATCH_HEALTH_PORT"));
var ports = new[] { web, control, health };
Relay.Require(ports.Distinct().Count() == 3 && ports.All(_x => _x is >= 1024 and <= 65535));
var uri = new Uri(origin);
Relay.Require(uri.GetLeftPart(UriPartial.Authority) == origin && uri.UserInfo.Length == 0 && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback));
Relay.Require(Relay.Setting("WATCH_CONTROL_KEY").Length >= 32 && Relay.Setting("WATCH_CAPABILITY_KEY").Length >= 32);
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(_o =>
{
    _o.AddServerHeader = false;
    _o.Limits.MaxRequestBodySize = 8192;
    _o.Limits.MaxConcurrentUpgradedConnections = 72;
    foreach (var port in ports)
    {
        _o.Listen(IPAddress.Loopback, port);
    }
});
using var relay = new Relay(Relay.Setting("WATCH_DB"));
await using var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
using var gate = new SemaphoreSlim(32);
using var internalGate = new SemaphoreSlim(8);
app.Use(async (_ctx, _next) =>
{
    var port = _ctx.Connection.LocalPort;
    var path = _ctx.Request.Path;
    var allowed = path.StartsWithSegments("/internal") ? port == control :
        path == "/metrics" ? port == health : path.StartsWithSegments("/health") ? port == health || port == web : port == web;
    if (!allowed) { _ctx.Response.StatusCode = 404; return; }
    _ctx.Response.Headers.CacheControl = "no-store";
    _ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    var limit = port == control ? internalGate : gate;
    bool taken = false;
    try
    {
        if (!_ctx.WebSockets.IsWebSocketRequest && port != health) { taken = limit.Wait(0); Relay.Require(taken, 429); }
        if (port == web && !path.StartsWithSegments("/health"))
        {
            relay.Admit();
        }

        await _next(_ctx);
    }
    catch (Exception e) when (!_ctx.Response.HasStarted)
    {
        var status = e switch
        {
            BadHttpRequestException error => error.StatusCode,
            OperationCanceledException => 408,
            SqliteException => 503,
            _ when Relay.InvalidPayload(e) => 400,
            _ => 503
        };
        if (status == 503)
        {
            Console.Error.WriteLine("Watch request unavailable: " + e.GetType().Name);
        }

        _ctx.Response.StatusCode = status;
        await _ctx.Response.WriteAsJsonAsync(new { code = status switch { 400 => "validation", 403 => "authorization", 429 => "capacity", 404 => "closed", _ => "unavailable" }, detail = "요청을 처리할 수 없습니다." });
    }
    finally
    {
        if (taken)
        {
            limit.Release();
        }
    }
});
app.MapGet("/watch", (HttpContext _ctx) => relay.Page(_ctx));
app.MapGet("/health/live", (HttpContext _ctx) => _ctx.Connection.LocalPort == health
    ? Results.Json(new { live = true, release, service = "watch-web" })
    : Results.Json(new { live = true }));
app.MapGet("/health/ready", (HttpContext _ctx) => Results.Json(relay.Health(release, _ctx.Connection.LocalPort == health), statusCode: relay.IsReady ? 200 : 503));
app.MapGet("/metrics", () => Results.Text(relay.Metrics(), "text/plain"));
app.MapPost("/internal/watch/{_operation}", async (HttpRequest _req, string _operation) => relay.Control(_req, _operation, await Relay.BodyAsync(_req)));
app.MapGet("/api/playlist/{_session}", (HttpRequest _req, string _session) => relay.PlaylistAsync(_req, _session, "list", origin));
app.MapPost("/api/playlist/{_session}/{_action}", (HttpRequest _req, string _session, string _action) =>
{
    Relay.Require(_action is "add" or "remove", 404); return relay.PlaylistAsync(_req, _session, _action, origin);
});
app.MapGet("/ws/{_session}", (HttpContext _ctx, string _session) => relay.ConnectAsync(_ctx, _session, origin));
relay.Start();
await app.StartAsync();
using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
try
{
    while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
    {
        relay.Tick();
    }
}
catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
finally { await app.StopAsync(TimeSpan.FromSeconds(3)); }
