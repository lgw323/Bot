using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal sealed partial class TrialRun
{
    private readonly Stopwatch M_Watch = Stopwatch.StartNew();
    private readonly Dictionary<string, int> M_Counts = [];
    private readonly Dictionary<string, string[]> M_Answers = [];
    private string M_Phase = "start";
    private string M_Failure = "";
    private string M_Busy = "";
    private string? M_Report;
    private int M_Writes;
    private long M_LastPacket;
    private int M_Peak, M_Packets, M_Buffer;
    private bool M_Ducking;
    private volatile bool M_Opened;
    private readonly Lock M_Meter = new();
    private const string C_Origin = "http://127.0.0.1:39754";

    private void Record(string _kind, object _value)
    {
        lock (M_Gate)
        {
            M_Report ??= Path.Combine(M_Directory, $"trial-{(Offline ? "offline" : "windows")}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
            File.AppendAllText(M_Report, JsonSerializer.Serialize(new { ms = M_Watch.ElapsedMilliseconds, kind = _kind, value = _value }) + "\n");
        }
    }

    internal void Mark(string _key, int _count = 1)
    {
        lock (M_Gate)
        {
            if (_key == "music.ready") { M_Opened = true; }
            M_Counts[_key] = M_Counts.GetValueOrDefault(_key) + _count;
            if (_key.StartsWith("error.", StringComparison.Ordinal)) { M_Failure = _key; }
            Record("auto", new { name = _key, n = _count });
        }
    }
    internal void Gain(double _gain)
    {
        if (_gain == .25 && !M_Ducking) { M_Ducking = true; Mark("duck"); }
        if (_gain == 1 && M_Ducking) { M_Ducking = false; Mark("restore"); }
    }
    internal void BeginStream(VoiceTrial _probe)
    {
        lock (M_Meter)
        {
            M_Writes = M_Buffer = 0;
            M_LastPacket = 0;
            _probe.OnPacket = () =>
            {
                lock (M_Meter)
                {
                    long now = M_Watch.ElapsedMilliseconds;
                    if (M_LastPacket > 0) { M_Peak = Math.Max(M_Peak, (int)(now - M_LastPacket)); }
                    M_LastPacket = now;
                    M_Packets++;
                }
            };
        }
    }
    internal void Frame(long _sent)
    {
        lock (M_Meter) { M_Buffer = (int)Math.Max(0, ++M_Writes - _sent); }
    }
    private async Task SampleAsync(Gateway _gateway, CancellationToken _ct)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMilliseconds(400), MaxResponseContentBufferSize = 8192 };
        bool two = false;
        int changes = 0;
        while (await timer.WaitForNextTickAsync(_ct))
        {
            process.Refresh();
            if (_gateway.AudioProbe.Changes > changes) { changes = _gateway.AudioProbe.Changes; Mark("voice.change"); }
            int peak, count, buffer;
            lock (M_Meter)
            {
                peak = M_Peak; count = M_Packets; buffer = M_Buffer;
                M_Peak = M_Packets = 0;
            }
            Record("windows", new
            {
                cpuMs = (long)process.TotalProcessorTime.TotalMilliseconds,
                rss = process.WorkingSet64,
                rtp = count,
                maxGapMs = peak,
                bufferedEstimate = buffer,
                dave = _gateway.AudioProbe.Version,
                changes = _gateway.AudioProbe.Changes
            });
            if (Options.Watch && !Offline)
            {
                try
                {
                    string data = await http.GetStringAsync("http://127.0.0.1:39753/metrics", _ct);
                    if (!two && data.Contains("watch_clients 2\n", StringComparison.Ordinal)) { two = true; Mark("watch.two"); }
                    if (two && data.Contains("watch_sessions 0\n", StringComparison.Ordinal)) { two = false; Mark("watch.empty"); }
                }
                catch (Exception error) when (!_ct.IsCancellationRequested && error is HttpRequestException or TaskCanceledException)
                { Mark("error.relay"); }
            }
        }
    }

    internal static bool IsSimulated(Incident _item) =>
        _item.Handler is { File: "bot/TrialCases.cs", Method: "Fault" };

    internal async Task RunAsync(IHost _host, CancellationTokenSource _stop, string _mode)
    {
        var services = _host.Services;
        var log = services.GetRequiredService<Diagnostics>();
        log.Changed += _item =>
        {
            bool simulated = IsSimulated(_item);
            Mark((simulated ? "sim." : "error.") + _item.Code);
            if (!simulated && _item.Event == Operation.Audio && _item.State is Recovery.First or Recovery.Failed)
            {
                // Count failures separately from edits. Never record the song, IDs or exception text.
                Mark("audio.failure");
                var site = _item.Causes.FirstOrDefault()?.Origin;
                Record("audio.failure", new { _item.Code, _item.Attempt, File = site?.File, Line = site?.Line });
            }
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        var token = linked.Token;
        Record("scope", new { Offline, Options.Personal, Options.Media, Options.Tts, Options.Watch, Options.Codex, Options.Mention, Options.Icons, Options.Faults, Options.Cleanup, Options.Recover });
        Mark("native.ffmpeg");
        if (Offline) { await RehearseAsync(services, token); }
        if (_mode == "--guide-check")
        {
            foreach (var action in new[] { "level.79", "level.80", "level.109", "level.110", "birthday", "codex", "fault.http", "fault.tool", "fault.retry" })
            { await ActAsync(services, action, token); }
            Mark("offline.done");
            Console.WriteLine("합성 DB · 카드 · FFmpeg · 두 WebSocket · 생일 · Codex · 모의 장애 확인");
            return;
        }
        using var server = new TcpListener(IPAddress.Loopback, 39754);
        server.ExclusiveAddressUse = true;
        server.Start(8);
        var sample = SampleAsync(services.GetRequiredService<Gateway>(), token);
        var serve = ServeAsync(server, services, _stop, token);
        try
        {
            if (!Options.Recover && _mode != "--guide-browser")
            { Process.Start(new ProcessStartInfo(C_Origin) { UseShellExecute = true })?.Dispose(); }
            Console.WriteLine("10차 진행 화면 " + C_Origin + " · 안전 종료 또는 Ctrl+C");
            if (!Offline) { await _host.StartAsync(token); }
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(250, token);
                if (serve.IsCompleted || sample.IsCompleted) { await (serve.IsCompleted ? serve : sample); break; }
                if (!Offline && (!M_Site.Started || !M_Site.MusicReady) && M_Watch.Elapsed.TotalSeconds > 120 && !M_Opened) { throw new TimeoutException(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            linked.Cancel();
            try { await Task.WhenAll(serve, sample); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (!Offline) { await _host.StopAsync(TimeSpan.FromSeconds(100)); }
                Record("end", new { mode = Offline ? "offline" : "windows", pending = M_Assets.Count, auto = M_Counts, human = M_Answers });
                Console.WriteLine($"시험 종료 · 정리 보류 {M_Assets.Count}건 · 결과 {Path.GetFileName(M_Report)}");
            }
        }
    }

    private sealed record Input(string Op, string Id, string Choice, string Note);
    private async Task ServeAsync(TcpListener _server, IServiceProvider _services, CancellationTokenSource _stop, CancellationToken _token)
    {
        using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("Trial.html")!);
        var page = await reader.ReadToEndAsync(_token);
        Task action = Task.CompletedTask;
        try
        {
            while (!_token.IsCancellationRequested)
            {
                using var client = await _server.AcceptTcpClientAsync(_token);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
                limit.CancelAfter(2000);
                var ct = limit.Token;
                bool stop = false;
                try
                {
                    using var stream = client.GetStream();
                    var bytes = new byte[8192];
                    int n = 0, end;
                    while ((end = bytes.AsSpan(0, n).IndexOf("\r\n\r\n"u8)) < 0)
                    {
                        int read = await stream.ReadAsync(bytes.AsMemory(n), ct);
                        if (read == 0) { break; }
                        n += read;
                    }
                    if (end < 0) { continue; }
                    string[] lines = Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n");
                    bool html = lines[0] == "GET / HTTP/1.1";
                    if (!lines.Contains("Host: 127.0.0.1:39754", StringComparer.OrdinalIgnoreCase)) { continue; }
                    if (!html)
                    {
                        if (lines[0] != "POST /run HTTP/1.1" || !lines.Contains("Origin: " + C_Origin, StringComparer.OrdinalIgnoreCase) ||
                            !lines.Contains("X-Trial: 10", StringComparer.OrdinalIgnoreCase)) { continue; }
                        var header = lines.FirstOrDefault(_l => _l.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase));
                        if (!int.TryParse(header?[16..], out int size) || size is < 1 or > 1024 || end + 4 + size > bytes.Length) { continue; }
                        if (n < end + 4 + size) { await stream.ReadExactlyAsync(bytes.AsMemory(n, end + 4 + size - n), ct); }
                        var input = JsonSerializer.Deserialize<Input>(bytes.AsSpan(end + 4, size));
                        if (input?.Id == null || !Regex.IsMatch(input.Id, @"\A[a-z.0-9]{1,28}\z")) { continue; }
                        if (input.Op == "stop") { stop = true; }
                        if (input.Op == "mark") { Mark("audible.gap"); }
                        if (input.Op == "save" && input.Choice is "정상" or "이상 있음" or "건너뛰기" or "" &&
                            input.Note is { Length: <= 120 } && !Regex.IsMatch(input.Note, @"[a-zA-Z0-9_-]{12}|\d{7}|://|@|[<>]"))
                        {
                            M_Phase = input.Id;
                            M_Answers[input.Id] = [input.Choice, input.Note];
                            Record("human", new { step = input.Id, result = input.Choice, note = input.Note });
                        }
                        if (input.Op == "act" && action.IsCompleted && !Options.Recover)
                        {
                            M_Busy = input.Id;
                            action = PerformAsync(input.Id);
                        }
                    }
                    string body;
                    lock (M_Gate)
                    {
                        body = html ? page : JsonSerializer.Serialize(new
                        {
                            offline = Offline,
                            ready = Offline || M_Site.Started && M_Site.MusicReady,
                            seconds = (int)M_Watch.Elapsed.TotalSeconds,
                            options = new
                            {
                                Options.Personal,
                                Options.Media,
                                Options.Tts,
                                Options.Codex,
                                Options.Mention,
                                Options.Watch,
                                Options.Faults,
                                multi = M_Site.Tester != 0
                            },
                            icons = IconCount,
                            counts = M_Counts,
                            answers = M_Answers,
                            step = M_Phase,
                            error = M_Failure,
                            busy = M_Busy,
                            stop
                        });
                    }
                    var data = Encoding.UTF8.GetBytes(body);
                    string headers = $"HTTP/1.1 200 OK\r\nContent-Type: {(html ? "text/html" : "application/json")}; charset=utf-8\r\nContent-Length: {data.Length}\r\n" +
                        "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                    await stream.WriteAsync(data, ct);
                }
                catch (Exception error) when (error is IOException or SocketException or JsonException or OperationCanceledException) { }
                finally { if (stop) { _stop.Cancel(); } }
            }
        }
        finally { await action; }

        async Task PerformAsync(string _id)
        {
            try { await ActAsync(_services, _id, _token); }
            catch (Exception) when (!_token.IsCancellationRequested) { Mark("error." + _id); }
            finally { M_Busy = ""; }
        }
    }
}
