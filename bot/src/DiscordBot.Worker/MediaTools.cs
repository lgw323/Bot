using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DiscordBot.Worker;

internal sealed class MediaFailure(string _code, Exception? _inner = null) : Exception(_code, _inner)
{
    internal string Code { get; } = _code;
    internal bool Final => Code is "private_reported" or "removed_reported";
    internal static string? Reason(string _code) => _code switch
    {
        "private_reported" => "비공개 영상으로 표시됩니다.",
        "removed_reported" => "삭제된 영상으로 표시됩니다.",
        "login_reported" => "로그인이 필요한 영상입니다.",
        "restricted_reported" => "지역 또는 이용 권한이 제한된 영상입니다.",
        "unavailable_reported" => "YouTube에서 이용할 수 없는 영상입니다. 세부 사유는 확인되지 않았습니다.",
        "provider_temporary" => "YouTube 응답이 일시적으로 불안정합니다.",
        "extractor_exit" => "YouTube에서 음원 정보를 가져오지 못했습니다.",
        "ffmpeg_exit" or "no_pcm" => "음원을 재생할 수 있는 형식으로 변환하지 못했습니다.",
        "deadline_exceeded" => "곡 준비 또는 재생 시간이 초과됐습니다.",
        "tool_text_403_unconfirmed" => "음원에 접근하지 못했습니다.",
        "cache_full" or "cache_busy" => "음원 캐시를 사용할 수 없습니다.",
        "output_limit" or "cache_item_limit" => "음원 크기가 허용 범위를 넘었습니다.",
        "empty_media" => "가져온 음원이 비어 있습니다.",
        _ => null
    };

    internal static string? ProviderCode(string _diagnostic)
    {
        // Only explicit provider errors can end retries early. Never retain raw stderr.
        var error = _diagnostic.Split('\n').LastOrDefault(_line => _line.StartsWith("ERROR:", StringComparison.Ordinal));
        if (error == null) { return null; }
        bool Has(string _phrase) => error.Contains(_phrase, StringComparison.OrdinalIgnoreCase);
        if (Has(": Private video.") || error.TrimEnd().EndsWith(": Private video", StringComparison.OrdinalIgnoreCase) || Has("This video is private")) { return "private_reported"; }
        if (Has("video has been removed") || Has("video has been deleted") || Has("removed by the uploader")) { return "removed_reported"; }
        if (Has("not available in your country") || Has("members-only") || Has("members only") || Has("premium only")) { return "restricted_reported"; }
        if (Has("sign in to confirm") || Has("login required") || Has("sign in to watch")) { return "login_reported"; }
        if (Has("temporarily unavailable") || Has("HTTP Error 503") || Has("HTTP Error 502") || Has("HTTP Error 429")) { return "provider_temporary"; }
        return Has("Video unavailable") ? "unavailable_reported" : null;
    }
}

internal sealed class MediaTools(string _python)
{
    private static int S_Processes;
    internal static int Processes => Volatile.Read(ref S_Processes);
    private static readonly SemaphoreSlim S_Slots = new(6, 6);
    private static readonly SemaphoreSlim S_Decoders = new(4, 4);
    private string[] Provider => ["-I","-B","-X","utf8","-m","yt_dlp","--ignore-config","--no-plugin-dirs","--no-cache-dir","--no-js-runtimes",
        "--js-runtimes","deno:"+Path.Combine(Path.GetDirectoryName(_python)!,OperatingSystem.IsWindows()?"deno.exe":"deno"),
        "--no-remote-components","--force-ipv4","--socket-timeout","10","--retries","1"];
    private static async Task<byte[]> ReadAsync(Stream _source, int _limit, CancellationToken _ct)
    {
        using var sink = new MemoryStream();
        byte[] part = new byte[16384];
        while (true)
        {
            int n = await _source.ReadAsync(part, _ct);
            if (n == 0) { return sink.ToArray(); }
            if (sink.Length + n > _limit) { throw new MediaFailure("output_limit"); }
            sink.Write(part, 0, n);
        }
    }

    internal static async Task<byte[]> RunAsync(string _exe, string[] _args, int _seconds, int _limit, CancellationToken _token,
        Func<Stream, CancellationToken, Task>? _consume = null, string? _input = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_seconds));
        var ct = timeout.Token;
        var slots = _consume == null ? S_Slots : S_Decoders;
        bool started = false;
        bool entered = false;
        try
        {
            await slots.WaitAsync(ct);
            entered = true;
            var start = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "PATH", "HOME", "USERPROFILE", "TEMP", "TMP", "TMPDIR", "LOCALAPPDATA", "LANG" })
            {
                if (Environment.GetEnvironmentVariable(name) is { } value) { start.Environment[name] = value; }
            }
            foreach (var arg in _args) { start.ArgumentList.Add(arg); }
            ct.ThrowIfCancellationRequested();
            using var child = Process.Start(start) ?? throw new ToolFailure();
            started = true;
            Interlocked.Increment(ref S_Processes);
            void Kill()
            {
                try { if (!child.HasExited) { child.Kill(true); } }
                catch (InvalidOperationException) when (child.HasExited) { }
            }
            using var stop = ct.Register(Kill);
            using var err = child.StandardError;
            using var output = child.StandardOutput;
            async Task<string> DrainAsync()
            {
                char[] buf = new char[1024];
                StringBuilder text = new();
                int length;
                while ((length = await err.ReadAsync(buf.AsMemory(), ct)) != 0)
                {
                    if (text.Length < 16384) { text.Append(buf, 0, length); }
                }
                return text.ToString();
            }
            var diagnostic = DrainAsync();
            try
            {
                using var job = MediaJob.Own(child);
                if (_input != null) { await child.StandardInput.WriteAsync(_input.AsMemory(), ct); }
                child.StandardInput.Close();
                byte[] bytes = [];
                if (_consume == null) { bytes = await ReadAsync(output.BaseStream, _limit, ct); }
                else { await _consume(output.BaseStream, ct); }
                await child.WaitForExitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (child.ExitCode != 0)
                {
                    string text = await diagnostic;
                    if (_args.Contains("yt_dlp") && MediaFailure.ProviderCode(text) is { } code) { throw new MediaFailure(code); }
                    if (_args.Contains("yt_dlp") && text.Contains("403", StringComparison.Ordinal)) { throw new ToolFailure(true); }
                    throw new ToolFailure(_source: Path.GetFileNameWithoutExtension(_exe) == "ffmpeg" ? "ffmpeg" :
                        _args.Contains("yt_dlp") ? "extractor" : null);
                }
                if (_consume == null && bytes.Length == 0) { throw new MediaFailure("empty_media"); }
                return bytes;
            }
            catch (VoiceFault error)
            {
                error.Decoder = child.HasExited ? $"exit{unchecked((uint)child.ExitCode)}" : "running";
                throw;
            }
            finally
            {
                Kill();
                await child.WaitForExitAsync();
                await diagnostic;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _token.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }
        finally
        {
            if (started) { Interlocked.Decrement(ref S_Processes); }
            if (entered) { slots.Release(); }
        }
    }

    internal Task<Track[]> LookupAsync(string _query, long _user, int _max, CancellationToken _ct) =>
        FindAsync(_query, _user, _max, _ct);

    private async Task<Track[]> FindAsync(string _query, long _user, int _max, CancellationToken _ct)
    {
        if (_max is < 1 or > 50 || _query.Length is 0 or > 2048 || !(_query.StartsWith("ytsearch3:", StringComparison.Ordinal) || _query.StartsWith("ytsearch10:", StringComparison.Ordinal) || Track.Link(_query) != null)) { throw new ArgumentException(); }
        var data = await RunAsync(_python, [.. Provider, .. (_max > 3 ? new[] { "--ignore-errors" } : Array.Empty<string>()), _max == 1 ? "--no-playlist" : "--flat-playlist",
            "--skip-download", "--print", "%(.{webpage_url,url,title,duration,artist,uploader,channel,thumbnail,availability,thumbnails.-1.url})j", "--no-warnings", "--playlist-end", _max.ToString(), "--", _query], 30, 1048576, _ct);
        return Parse(Encoding.UTF8.GetString(data), _user, _max);
    }

    internal static Track[] Parse(string _lines, long _user, int _max)
    {
        List<Track> result = [];
        foreach (string line in _lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(_max))
        {
            using var doc = JsonDocument.Parse(line);
            var item = doc.RootElement;
            if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("availability", out var access) && access.ValueKind == JsonValueKind.String && access.GetString() is "private" or "premium_only" or "subscriber_only") { continue; }
            string Field(string _key) => item.TryGetProperty(_key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var url = Field("webpage_url");
            if (url == "") { url = Field("url"); }
            double duration = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
            string id = Track.VideoId(url);
            string thumbnail = MusicUi.Cover(Field("thumbnail"), id) ?? MusicUi.Cover(Field("thumbnails.-1.url"), id) ?? "";
            string artist = new[] { Field("artist"), Field("uploader"), Field("channel") }
                .FirstOrDefault(_name => !string.IsNullOrWhiteSpace(_name) && _name.Length <= 512) ?? "";
            var song = new Track(url, Field("title"), duration is > 0 and <= 86400 ? (int)Math.Round(duration) : 0, _user, artist, thumbnail);
            if (song.Valid) { result.Add(song); }
        }
        return result.ToArray();
    }

    internal Task<byte[]> DownloadAsync(Track _song, CancellationToken _ct)
    {
        if (!_song.Valid) { throw new ArgumentException(); }
        return RunAsync(_python, [.. Provider, "--no-playlist", "--no-part", "--no-progress", "--no-warnings", "--quiet", "--max-filesize", "33554432", "--fragment-retries", "1", "-f", "bestaudio[ext=m4a]/bestaudio", "-o", "-", "--", Track.Single(_song.Url)], 60, 33554432, _ct);
    }

    internal Task<byte[]> SpeakAsync(string _text, CancellationToken _ct)
    {
        if (_text.Length is 0 or > 200) { throw new ArgumentException(); }
        return RunAsync(_python, ["-I", "-B", "-c", "import sys;from gtts import gTTS;gTTS(sys.stdin.buffer.read().decode('utf8'),lang='ko',timeout=(5,10)).write_to_fp(sys.stdout.buffer)"], 20, 2097152, _ct, _input: _text);
    }

    internal static string[] Decode(string _path, int _offset = 0) =>
        ["-nostdin", "-v", "error", "-threads", "1", "-protocol_whitelist", "file,pipe", "-ss", _offset.ToString(), "-i", _path, "-vn", "-ar", "48000", "-ac", "2", "-f", "s16le", "pipe:1"];
    internal static string[] Sine(int _hz, int _seconds) =>
        ["-nostdin", "-v", "error", "-f", "lavfi", "-i", $"sine=frequency={_hz}:duration={_seconds}", "-ar", "48000", "-ac", "2", "-f", "s16le", "pipe:1"];

    internal static async Task PumpAsync(string[] _args, Func<byte[], CancellationToken, Task> _frame, CancellationToken _ct)
    {
        int count = 0;
        await RunAsync("ffmpeg", _args, 86400, 0, _ct, async (_stream, _cancel) =>
        {
            byte[] buffer = new byte[MusicMix.C_Frame];
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(_cancel);
            while (true)
            {
                int total = 0;
                stall.CancelAfter(15000);
                try
                {
                    while (total < buffer.Length)
                    {
                        int n = await _stream.ReadAsync(buffer.AsMemory(total), stall.Token);
                        if (n == 0) { break; }
                        total += n;
                    }
                }
                catch (OperationCanceledException) when (!_cancel.IsCancellationRequested) { throw new TimeoutException(); }
                stall.CancelAfter(Timeout.Infinite);
                if (total == 0) { return; }
                buffer.AsSpan(total).Clear();
                await _frame(buffer, _cancel);
                count++;
            }
        });
        if (count == 0) { throw new MediaFailure("no_pcm"); }
    }
}

// Each directory is dedicated to this cache. Leases prevent eviction while a decoder reads.
internal sealed class MediaCache : IDisposable
{
    private readonly DirectoryInfo M_Root;
    private readonly FileStream M_Lock;
    private readonly SemaphoreSlim M_Gate = new(1, 1);
    private readonly Dictionary<string, int> M_Pins = [];
    private readonly HashSet<string> M_Bad = [];
    private long M_Size;
    internal long Size => Interlocked.Read(ref M_Size);

    internal MediaCache(DirectoryInfo _parent)
    {
        M_Root = _parent.CreateSubdirectory("media7");
        if (M_Root.LinkTarget != null) { throw new InvalidDataException(); }
        M_Lock = new(Path.Combine(M_Root.FullName, "owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (var file in M_Root.GetFiles("*.part")) { file.Delete(); }
            foreach (var file in M_Root.GetFiles("*.media"))
            {
                if (file.Length is <= 0 or > 33554432 || DateTime.UtcNow - file.LastWriteTimeUtc >= TimeSpan.FromDays(1))
                {
                    file.Delete();
                }
            }
            M_Size = M_Root.GetFiles("*.media").Sum(_file => _file.Length);
        }
        catch { M_Lock.Dispose(); throw; }
    }
    internal async Task UseAsync(string _key, Func<CancellationToken, Task<byte[]>> _create, Func<string, CancellationToken, Task> _use, CancellationToken _ct)
    {
        var path = Path.Combine(M_Root.FullName, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_key))) + ".media");
        var download = M_Downloads[(uint)path.GetHashCode(StringComparison.Ordinal) % M_Downloads.Length];
        await download.WaitAsync(_ct);
        try { await PinAsync(path, _create, _ct); }
        finally { download.Release(); }
        bool invalid = false;
        try { await _use(path, _ct); }
        catch (Exception error) when (!_ct.IsCancellationRequested && error is not VoiceFault) { invalid = true; throw; }
        finally
        {
            await M_Gate.WaitAsync();
            try
            {
                if (invalid) { M_Bad.Add(path); }
                if (--M_Pins[path] == 0) { M_Pins.Remove(path); if (M_Bad.Remove(path)) { File.Delete(path); Interlocked.Exchange(ref M_Size, M_Root.GetFiles("*.media").Sum(_f => _f.Length)); } }
            }
            finally { M_Gate.Release(); }
        }
    }
    // Serialize identical downloads, but never hold the eviction lock across network I/O.
    private readonly SemaphoreSlim[] M_Downloads = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];
    private async Task PinAsync(string _path, Func<CancellationToken, Task<byte[]>> _create, CancellationToken _ct)
    {
        var path = _path;
        await M_Gate.WaitAsync(_ct);
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length is > 0 and <= 33554432 &&
                DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromDays(1) && !M_Bad.Contains(path))
            {
                M_Pins[path] = M_Pins.GetValueOrDefault(path) + 1;
                return;
            }
            if (M_Pins.ContainsKey(path)) { throw new MediaFailure("cache_busy"); }
            file.Delete();
            M_Bad.Remove(path);
        }
        finally { M_Gate.Release(); }
        var bytes = await _create(_ct);
        await M_Gate.WaitAsync(_ct);
        try
        {
            if (bytes.Length is 0 or > 33554432) { throw new MediaFailure("cache_item_limit"); }
            var files = M_Root.GetFiles("*.media");
            long size = files.Sum(_f => _f.Length);
            int n = files.Length;
            foreach (var old in files.OrderBy(_f => _f.LastWriteTimeUtc))
            {
                if (n < 128 && size + bytes.Length <= 268435456) { break; }
                if (M_Pins.ContainsKey(old.FullName)) { continue; }
                size -= old.Length;
                old.Delete(); n--;
            }
            if (n >= 128 || size + bytes.Length > 268435456) { throw new MediaFailure("cache_full"); }
            try { await File.WriteAllBytesAsync(path + ".part", bytes, _ct); File.Move(path + ".part", path); }
            finally { File.Delete(path + ".part"); }
            Interlocked.Exchange(ref M_Size, size + bytes.Length);
            M_Pins[path] = 1;
        }
        finally { M_Gate.Release(); }
    }
    public void Dispose()
    {
        M_Lock.Dispose();
        M_Gate.Dispose();
        foreach (var gate in M_Downloads) { gate.Dispose(); }
    }
}
