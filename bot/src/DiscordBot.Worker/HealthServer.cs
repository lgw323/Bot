using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace DiscordBot.Worker;

// Only the existing loopback GET probes are supported. No proxy, body, redirects or connection reuse.
internal sealed class HealthServer(TestServer _site, Gateway _gateway, Panel _panel, TimeProvider _clock, Database? _database = null) : BackgroundService
{
    private readonly TcpListener M_Listener = new(IPAddress.Loopback, _site.HealthPort);
    internal IPEndPoint Address => (IPEndPoint)M_Listener.LocalEndpoint;

    public override Task StartAsync(CancellationToken _cancellationToken)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        M_Listener.Start(16);
        return base.StartAsync(_cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken _stoppingToken)
    {
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ServeAsync(_stoppingToken)));
        }
        finally { M_Listener.Stop(); }
    }

    private async Task ServeAsync(CancellationToken _token)
    {
        byte[] buffer = new byte[8192];
        while (!_token.IsCancellationRequested)
        {
            TcpClient connection;
            try { connection = await M_Listener.AcceptTcpClientAsync(_token); }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset)
            {
                continue;
            }
            using var client = connection;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var stream = client.GetStream();
                int length = 0;
                while (length < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token);
                    if (read == 0) { break; }
                    length += read;
                    if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) { continue; }
                    int end = buffer.AsSpan(0, length).IndexOf("\r\n"u8);
                    byte[] response = Reply(Encoding.ASCII.GetString(buffer, 0, end));
                    await stream.WriteAsync(response, limit.Token);
                    break;
                }
            }
            // A disconnected or slow probe must not affect the Host.
            catch (Exception error) when (error is IOException or SocketException ||
                error is OperationCanceledException && limit.IsCancellationRequested)
            {
                continue;
            }
        }
    }

    private byte[] Reply(string _request)
    {
        var age = _clock.GetUtcNow().ToUnixTimeSeconds() - _site.LastProbe;
        bool database = age is >= 0 and < 15 && _panel.DatabaseHealth.Status == "정상";
        bool ready = database && _gateway.Live && !_gateway.Shutdown.IsCancellationRequested &&
            _site.Started && _site.CommandsReady && (_site.MusicReady ||
                _site.LiveBinding?.Settings.Servers?.Active.Any(_s => _s.Player != 0) == false);
        string release = _site.Release;
        const string C_Service = "discord-bot";
        string status = "200 OK", type = "application/json";
        string body;
        switch (_request.Split(' '))
        {
            case ["GET", "/health/live", "HTTP/1.1" or "HTTP/1.0"]:
                body = JsonSerializer.Serialize(new { live = true, release, service = C_Service });
                break;
            case ["GET", "/health/ready", "HTTP/1.1" or "HTTP/1.0"]:
                if (!ready) { status = "503 Service Unavailable"; }
                body = JsonSerializer.Serialize(new { ready, release, service = C_Service });
                break;
            case ["GET", "/metrics", "HTTP/1.1" or "HTTP/1.0"]:
                type = "text/plain; version=0.0.4";
                long backup = _panel.BackupAge;
                body = $"process_ready {(ready ? 1 : 0)}\ndatabase_probe_ready {(database ? 1 : 0)}\n" +
                    $"music_actors {_site.Players.Count}\nmusic_processes {MediaTools.Processes}\n" +
                    $"music_cache_bytes {_site.CacheBytes?.Invoke() ?? 0}\n" +
                    $"tasks_active {_site.Tasks?.Active ?? 0}\ntask_capacity {InteractionTasks.C_Capacity}\n" +
                    $"database_probe_recovery_pending {(_panel.DatabaseHealth.Pending ? 1 : 0)}\n" +
                    $"backup_age_seconds {backup}\nbackup_rpo_exceeded {(backup is < 0 or >= 90000 ? 1 : 0)}\n" +
                    _database?.Metrics() +
                    $"guilds_approved {_site.LiveBinding?.Settings.Servers?.Active.Count() ?? 0}\n";
                break;
            default:
                status = "404 Not Found";
                body = "{}";
                break;
        }
        return Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
            $"Connection: close\r\nCache-Control: no-store\r\n\r\n{body}");
    }
}
