using System.Net;
using System.Net.Sockets;

namespace DiscordBot.Worker;

internal sealed class MusicSource(MediaTools _tools, MediaCache _cache, bool _synthetic)
{
    internal const string C_Welcome = "시험 음악방에 오신 것을 환영합니다.";
    internal static readonly Track[] S_Tones = [
        new("https://youtu.be/aaaaaaaaaaa","파도 · 잔잔한 재즈",24,1,"연습실"),
        new("https://youtu.be/bbbbbbbbbbb","달빛 · 차분한 피아노",24,1,"시험 합주"),
        new("https://youtu.be/ccccccccccc","산책 · 밝은 아침",24,1,"연습실")];

    internal static readonly Track[] S_Catalog = [.. S_Tones,
        new("https://youtu.be/ddddddddddd","수면 · 잔잔한 재즈",96,1,"시험 앙상블"),
        new("https://youtu.be/eeeeeeeeeee","오솔길 · 밝은 오후",96,1,"시험 독주")];

    internal Task<Track[]> FindAsync(string _query, long _user, int _limit, CancellationToken _ct)
    {
        if (!_synthetic) { return _tools.LookupAsync(_query, _user, _limit, _ct); }
        _ct.ThrowIfCancellationRequested();
        var catalog = _query == "ytsearch3:긴곡" ? S_Catalog[3..] : S_Catalog;
        var choices = catalog.Where(_t => _query.StartsWith("ytsearch", StringComparison.Ordinal) || _query == _t.Url || Track.VideoId(_query) == _t.Id ||
            _query.Contains("list=RD", StringComparison.Ordinal)).Take(_limit).Select(_t => _t with { User = _user }).ToArray();
        return Task.FromResult(choices);
    }

    internal async Task<byte[]> SpeechAsync(string _text, CancellationToken _ct)
    {
        if (_synthetic && _text != C_Welcome) { throw new ArgumentException(); }
        byte[]? bytes = null;
        await _cache.UseAsync("tts:" + _text, _t => _tools.SpeakAsync(_text, _t), async (_file, _t) =>
            bytes = await MediaTools.RunAsync("ffmpeg", MediaTools.Decode(_file), 10, 2097152, _t), _ct);
        return bytes!;
    }

    private static Task<byte[]> ToneAsync(Track _song, CancellationToken _ct)
    {
        int n = Array.FindIndex(S_Catalog, _t => _t.Url == _song.Url);
        if (n < 0) { throw new MediaFailure("trial_only"); }
        // Original three-note arpeggio, soft attack and decay on each beat.
        string expr = "0.12*sin(2*PI*" + new[] { 220, 262, 294, 196, 330 }[n] + "*t)*pow(sin(PI*2*t),2)+0.08*sin(2*PI*" + new[] { 330, 392, 440, 294, 494 }[n] + "*t)*pow(cos(PI*2*t),2)+0.04*sin(2*PI*" + new[] { 440, 524, 588, 392, 660 }[n] + "*t)";
        return MediaTools.RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "aevalsrc=" + expr.Replace(",", "\\,") + $":d={S_Catalog[n].Duration}:s=48000", "-ac", "2", "-f", "wav", "pipe:1"], 20, 24000000, _ct);
    }

    // One playback pump owns this bounded cache. Never reuse a requester or a saved title.
    private readonly Dictionary<string, (DateTimeOffset Until, int Duration, string Artist, string? Cover)> M_Metadata = [];
    internal event Action<Playing, Track>? Details;

    internal async Task CompleteAsync(Playing _state, string _path, Lookup _lookup, CancellationToken _ct)
    {
        var song = _state.Current!;
        var id = song.Id;
        var cover = MusicUi.Cover(song.Thumbnail, id);
        if (id == "" || song.Duration > 0 && !song.MissingArtist && cover != null) { return; }
        if (!M_Metadata.TryGetValue(id, out var info) || info.Until <= DateTimeOffset.UtcNow)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            limit.CancelAfter(12000);
            int duration = song.Duration;
            if (duration == 0)
            {
                try
                {
                    var bytes = await MediaTools.RunAsync("ffprobe", ["-v", "error", "-protocol_whitelist", "file,pipe",
                        "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", _path], 3, 128, limit.Token);
                    if (double.TryParse(System.Text.Encoding.UTF8.GetString(bytes), System.Globalization.CultureInfo.InvariantCulture,
                        out var seconds) && seconds is > 0 and <= 86400) { duration = (int)Math.Ceiling(seconds); }
                }
                catch (Exception error) when (Optional(error, _ct)) { /* Missing ffprobe or streaming input. */ }
                if (duration > 0) { Details?.Invoke(_state, song with { Duration = duration }); }
            }
            Track? found = null;
            if (duration == 0 || song.MissingArtist || cover == null)
            {
                try
                {
                    var rows = await _lookup(Track.Single(song.Url), song.User, 1, limit.Token);
                    found = rows.FirstOrDefault(_row => _row.Valid && _row.Id == id);
                }
                catch (Exception error) when (Optional(error, _ct)) { /* Metadata must never block cached playback. */ }
            }
            _ct.ThrowIfCancellationRequested();
            duration = duration > 0 ? duration : found?.Duration ?? 0;
            var artist = song.MissingArtist ? found?.Artist ?? "" : song.Artist;
            cover ??= MusicUi.Cover(found?.Thumbnail, id);
            var ttl = duration > 0 && artist.Length > 0 && cover != null ? 21600 : 60;
            if (M_Metadata.Count >= 128) { M_Metadata.Remove(M_Metadata.MinBy(_x => _x.Value.Until).Key); }
            M_Metadata[id] = info = (DateTimeOffset.UtcNow.AddSeconds(ttl), duration, artist, cover);
        }
        Details?.Invoke(_state, song with
        {
            Duration = song.Duration > 0 ? song.Duration : info.Duration,
            Artist = song.MissingArtist ? info.Artist : song.Artist,
            Thumbnail = cover ?? info.Cover
        });
    }

    private static bool Optional(Exception _error, CancellationToken _ct) => !_ct.IsCancellationRequested &&
        _error is ToolFailure or MediaFailure or TimeoutException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or IOException or OperationCanceledException;

    internal Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
    {
        var track = _state.Current!;
        return _cache.UseAsync((_synthetic ? "tone7:" : "music:") + Track.Single(track.Url),
            _t => _synthetic ? ToneAsync(track, _t) : _tools.DownloadAsync(track, _t),
            async (_file, _t) =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_t);
                var details = CompleteAsync(_state, _file, FindAsync, stop.Token);
                try { await MediaTools.PumpAsync(MediaTools.Decode(_file, _state.Elapsed), _send, _t); }
                finally
                {
                    stop.Cancel();
                    try { await details; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }, _ct);
    }

    internal static async Task ForbiddenAsync(CancellationToken _ct)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start(1);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(4) };
        var get = http.GetAsync($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/", _ct);
        using var client = await server.AcceptTcpClientAsync(_ct);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        while (await reader.ReadLineAsync(_ct) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _ct);
        using var response = await get;
        response.EnsureSuccessStatusCode();
    }

    internal static async Task<int> ProbeAsync(string _python)
    {
        var root = Directory.CreateTempSubdirectory("bot7-probe-");
        try
        {
            using var cache = new MediaCache(root);
            var tools = new MediaTools(_python);
            var source = new MusicSource(tools, cache, true);
            try
            {
                byte[] speech = await source.SpeechAsync(C_Welcome, default);
                Console.WriteLine($"gTTS Korean PCM {speech.Length} bytes");
            }
            catch (Exception error) { Console.WriteLine($"gTTS unavailable {error.GetType().Name}"); }
            try
            {
                var rows = await tools.LookupAsync("ytsearch3:youtube-dl test video", 1, 3, default);
                Console.WriteLine($"yt-dlp test metadata {rows.Length}");
            }
            catch (Exception error) { Console.WriteLine($"yt-dlp metadata unavailable {error.GetType().Name}"); }
            try
            {
                // Blender Foundation, Big Buck Bunny (CC BY). Local decode only, never broadcast.
                var song = new Track("https://www.youtube.com/watch?v=YE7VzlLtp-4", "Big Buck Bunny", 596, 1, "Blender");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var links = new[] { song.Url, "https://music.youtube.com/watch?v=YE7VzlLtp-4&list=RDYE7VzlLtp-4",
                    "https://youtu.be/YE7VzlLtp-4?si=sample", "https://m.youtube.com/watch?v=YE7VzlLtp-4&feature=share" };
                var covers = new MusicCover();
                foreach (string url in links)
                {
                    var single = (await tools.LookupAsync(Track.Single(url), 1, 1, timeout.Token)).Single();
                    if (single.Id != song.Id || single.Duration <= 0 || single.MissingArtist) { throw new InvalidDataException(); }
                    Console.WriteLine($"Single {new Uri(url).Host} duration {single.Duration} verified cover {await covers.ResolveAsync(single, timeout.Token) != MusicArt.C_Url}");
                }
                var playlist = await tools.LookupAsync("https://www.youtube.com/playlist?list=UUSMOQeBJ2RAnuFungnQOxLg", 1, 4, timeout.Token);
                if (playlist.Length < 2) { throw new InvalidDataException(); }
                Console.WriteLine($"Blender playlist metadata {playlist.Length}");
                int downloads = 0;
                for (int pass = 0; pass < 2; pass++)
                {
                    int frames = 0;
                    await cache.UseAsync("music:" + Track.Single(links[pass]), _ct =>
                    {
                        downloads++;
                        return tools.DownloadAsync(song, _ct);
                    }, (_file, _ct) => MediaTools.PumpAsync(MediaTools.Decode(_file), (_, _) =>
                    {
                        frames++;
                        return Task.CompletedTask;
                    }, _ct), timeout.Token);
                    if (frames == 0 || downloads != 1) { throw new InvalidDataException(); }
                    Console.WriteLine($"CC BY Blender PCM frames {frames} downloads {downloads}");
                }
                var live = new MusicSource(tools, cache, false);
                Track? enriched = null;
                live.Details += (_, _track) => enriched = _track;
                var saved = new Track(links[2], song.Title, 0, 1);
                var restored = new Playing(1, 2, 3, saved, [], "probe", 1, 10, .5, Repeat.NONE, false, false, "복원");
                await cache.UseAsync("music:" + Track.Single(saved.Url), _ => throw new InvalidDataException(),
                    (_path, _ct) => live.CompleteAsync(restored, _path, tools.LookupAsync, _ct), timeout.Token);
                int resumed = 0;
                await live.PlayAsync(restored, (_, _) => { resumed++; return Task.CompletedTask; }, timeout.Token);
                if (enriched is not { Duration: > 0 } || enriched.MissingArtist || enriched.Id != song.Id ||
                    resumed == 0 || !MusicUi.Panel(restored with { Current = enriched }, []).Build("m7:probe:").Components.Any())
                { throw new InvalidDataException(); }
                Console.WriteLine($"Saved song local duration {enriched.Duration} restored PCM frames {resumed}");
            }
            catch (Exception error)
            {
                string kind = error switch
                {
                    ToolFailure { MentionsForbidden: true } => "403 reported",
                    ToolFailure tool => tool.Tool ?? "process",
                    MediaFailure media => media.Code,
                    _ => error.GetType().Name
                };
                Console.WriteLine($"CC BY Blender media unavailable {kind}");
                return 1;
            }
            return 0;
        }
        finally { root.Delete(true); }
    }
}
