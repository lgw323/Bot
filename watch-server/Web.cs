using Microsoft.AspNetCore.WebUtilities;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

sealed partial class Relay
{
    readonly Rate M_Http = new(80);
    static readonly HttpClient S_Metadata = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 2 })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 65536
    };
    static readonly SemaphoreSlim S_Slots = new(6);
    static readonly string S_Page = ReadPage();
    static readonly string S_Revision = Digest(S_Page);
    static string ReadPage()
    {
        using var reader = new StreamReader(typeof(Relay).Assembly.GetManifestResourceStream("player.html")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
    public static bool InvalidPayload(Exception _e) => _e is JsonException or InvalidOperationException or FormatException or NullReferenceException or OverflowException or ArgumentException;
    static JsonObject Parse(ReadOnlySpan<byte> _bytes)
    {
        return JsonNode.Parse(_bytes, documentOptions: new JsonDocumentOptions
        {
            MaxDepth = 8,
            AllowDuplicateProperties = false
        })!.AsObject();
    }
    static string Display(JsonObject _data, string _key, int _max, string _fallback)
    {
        var value = Text(_data, _key);
        Require(value.EnumerateRunes().Count() <= _max);
        return value.Trim() is { Length: > 0 } clean ? clean : _fallback;
    }
    public static async Task<byte[]> BodyAsync(HttpRequest _request)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_request.HttpContext.RequestAborted);
        limit.CancelAfter(5000);
        var buffer = new byte[8193]; int n = 0;
        while (n < buffer.Length)
        {
            int read = await _request.Body.ReadAsync(buffer.AsMemory(n), limit.Token);
            if (read == 0)
            {
                break;
            }

            n += read;
        }
        Require(n <= 8192, 413); return buffer[..n];
    }
    public object Health(string _release, bool _private)
    {
        lock (M_Gate)
        {
            return _private ? new { ready = IsReady, release = _release, service = "watch-web" } : new { ready = IsReady };
        }
    }
    public string Metrics()
    {
        lock (M_Gate)
        {
            var age = M_Backup is not null && File.Exists(M_Backup)
                ? (long)Math.Max(0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(M_Backup)).TotalSeconds) : -1;
            return $"process_ready {(IsReady ? 1 : 0)}\nbackup_age_seconds {age}\nbackup_rpo_exceeded {(age is < 0 or > 21600 ? 1 : 0)}\n" +
                $"database_probe_recovery_pending {(M_Contention ? 1 : 0)}\nwatch_sessions {M_Rooms.Count}\nwatch_clients {M_Rooms.Values.Sum(_r => _r.Peers.Count)}\nwatch_diagnostic_pending {M_Reports.Count}\nwatch_diagnostic_dropped {M_Dropped}\n";
        }
    }
    public void Admit() { lock (M_Gate) { Require(Ready, 503); M_Http.Take(); } }
    public IResult Page(HttpContext _ctx)
    {
        var token = _ctx.Request.Query["session"].ToString();
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var headers = _ctx.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        var page = S_Page;
        int status = 200;
        try { lock (M_Gate) { Resolve(token).Limit.Take(); } }
        catch (BadHttpRequestException e) when (e.StatusCode == 404)
        {
            page = (page.Split("<!-- relay-live -->")[0] + page.Split("<!-- relay-view -->")[1]).Replace("<body>", "<body data-expired>");
            status = 404;
        }
        headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'nonce-{nonce}' https://www.youtube.com https://s.ytimg.com; style-src 'self' 'unsafe-inline'; img-src 'self' data: https://i.ytimg.com https://img.youtube.com; frame-src https://www.youtube.com; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers["X-Watch-Client-Revision"] = S_Revision;
        return Results.Content(page.Replace("__WATCH_NONCE__", nonce), "text/html; charset=utf-8", statusCode: status);
    }
    static string VideoId(string _value)
    {
        Require(_value.Length <= 2048);
        if (!Uri.TryCreate(_value.Trim(), UriKind.Absolute, out var url))
        {
            throw new BadHttpRequestException("URL", 400);
        }

        Require(url.Scheme is "http" or "https" && url.UserInfo == "" && url.Port is 80 or 443 &&
            url.Host is "youtube.com" or "www.youtube.com" or "music.youtube.com" or "m.youtube.com" or "youtu.be");
        var path = url.AbsolutePath.Trim('/').Split('/');
        var id = url.Host == "youtu.be" ? path[0] : url.AbsolutePath == "/watch" ? QueryHelpers.ParseQuery(url.Query).GetValueOrDefault("v").FirstOrDefault() :
            path.Length >= 2 && path[0] is "embed" or "live" or "shorts" ? path[1] : "";
        Require(id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z")); return id!;
    }
    async Task<string> TitleAsync(string _id)
    {
        string FailedTitle()
        {
            lock (M_Gate) { Report("watch.metadata", "unavailable", "external_temporary"); }
            return "알 수 없는 유튜브 비디오";
        }

        Require(S_Slots.Wait(0), 429);
        try
        {
            using var response = await S_Metadata.GetAsync("https://www.youtube.com/oembed?format=json&url=https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3D" + _id);
            if (!response.IsSuccessStatusCode)
            {
                return FailedTitle();
            }

            var title = Text(Parse(await response.Content.ReadAsByteArrayAsync()), "title").Trim();
            return title.Length == 0 ? FailedTitle() : string.Concat(title.EnumerateRunes().Take(200));
        }
        catch (Exception e) when (InvalidPayload(e) || e is HttpRequestException or OperationCanceledException) { return FailedTitle(); }
        finally { S_Slots.Release(); }
    }
    public async Task<object> PlaylistAsync(HttpRequest _request, string _token, string _action, string _origin)
    {
        lock (M_Gate)
        {
            var room = Resolve(_token); room.Limit.Take();
            if (_action == "list")
            {
                return new { playlist = Rows("SELECT video_url,video_title,added_by,order_index FROM watch_playlists WHERE session_id=$0 ORDER BY order_index", room.Id) };
            }
        }
        Require(_request.Headers.Origin == _origin && _request.Headers["X-Watch-CSRF"] == "1", 403);
        var data = await BodyAsync(_request);
        if (_action == "remove")
        {
            Require(data.Length == 0 && _request.Query.Count == 1);
            var url = _request.Query["video_url"].ToString(); VideoId(url);
            lock (M_Gate)
            {
                var room = Resolve(_token);
                Write(() => Execute("DELETE FROM watch_playlists WHERE session_id=$0 AND video_url=$1", room.Id, url));
                room.Broadcast(_revision => new { revision = _revision, type = "playlist_change", message = "비디오가 대기열에서 제거되었습니다." });
                return new { status = "success" };
            }
        }
        Require(_action == "add" && _request.ContentType?.Split(';')[0] == "application/json");
        var fields = Parse(data); Shape(fields, "video_url", "added_by");
        var link = Text(fields, "video_url").Trim(); var by = Display(fields, "added_by", 50, "임시유저");
        var title = await TitleAsync(VideoId(link));
        lock (M_Gate)
        {
            var room = Resolve(_token);
            Write(() =>
            {
                Require(Count("SELECT count(*) FROM watch_playlists WHERE session_id=$0 AND video_url<>$1", room.Id, link) < 100, 429);
                Execute("INSERT OR REPLACE INTO watch_playlists SELECT $0,$1,$2,$3,COALESCE(MAX(order_index),0)+1 FROM watch_playlists WHERE session_id=$0", room.Id, link, title, by);
            });
            room.Broadcast(_revision => new { revision = _revision, type = "playlist_change", message = by + "님이 새 비디오를 추가했습니다." });
            return new { status = "success", title };
        }
    }
}
