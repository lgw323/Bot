using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal sealed record Track([property: JsonPropertyName("webpage_url")] string Url, string Title, int Duration,
    [property: JsonPropertyName("requester_id")] long User, [property: JsonPropertyName("uploader")] string Artist = "", string? Thumbnail = null)
{
    internal static string? Link(string _text, bool _attachment = false, bool _pinned = false)
    {
        string value = _text.Trim();
        if (value.StartsWith('<') && value.EndsWith('>')) { value = value[1..^1]; }
        if (_attachment || _pinned || value.Length > 2048 || !Regex.IsMatch(value, @"^https?://[^\s<>/\\]+/[^\s<>\\]+$") ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Port is not (80 or 443) ||
            uri.Host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be") ||
            Regex.Matches(value, "://").Count != 1) { return null; }
        return value;
    }
    internal bool Valid => Url != null && Link(Url) == Url && Title is { Length: > 0 and <= 512 } && User > 0 && Duration is >= 0 and <= 86400 && Artist is { Length: <= 512 } && Thumbnail?.Length is not > 2048;
    internal bool MissingArtist => string.IsNullOrWhiteSpace(Artist) || Artist == "알 수 없는 아티스트";
    internal static string VideoId(string _link)
    {
        if (Link(_link) == null) { return ""; }
        var uri = new Uri(_link);
        if (uri.Host == "youtu.be" || uri.AbsolutePath != "/watch")
        {
            return Regex.Match(uri.AbsolutePath, uri.Host == "youtu.be" ? @"^/([A-Za-z0-9_-]{11})/?$" :
                @"^/(?:shorts|live|embed)/([A-Za-z0-9_-]{11})/?$").Groups[1].Value;
        }
        return Regex.Match(uri.Query, @"(?:^\?|&)v=([A-Za-z0-9_-]{11})(?:&|$)").Groups[1].Value;
    }
    internal string Id => VideoId(Url);
    internal static string Single(string _link) => VideoId(_link) is { Length: 11 } id
        ? $"https://www.youtube.com/watch?v={id}" : _link;
    internal static bool Playlist(string _link) => new Uri(_link) is { Host: not "youtu.be", AbsolutePath: "/playlist" } uri &&
        Regex.IsMatch(uri.Query, @"(?:^\?|&)list=[A-Za-z0-9_-]+(?:&|$)");
}
internal enum Repeat { NONE, SONG, QUEUE }
internal sealed record Playing(long Guild, long Text, long? Voice, Track? Current, Track[] Queue, string? Session,
    long Revision, int Elapsed, double Volume, Repeat Loop, bool Auto, bool Paused, string Status, int Attempt = 0)
{
    // Transient panel feedback, intentionally not part of MusicFile.
    internal string? Failure { get; init; }
}

internal sealed class MusicFile(DirectoryInfo _directory)
{
    private readonly string M_Path = Path.Combine(_directory.FullName, "music_state.json");
    private readonly object M_Gate = new();
    private static readonly JsonSerializerOptions S_Format = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal Playing? Restore(long _guild, long _text, Func<long, bool> _allowed, bool _approved, bool _retarget = false)
    {
        lock (M_Gate)
        {
            if (!_approved || !File.Exists(M_Path)) { return null; }
            var r = MusicState.Read(File.ReadAllBytes(M_Path))[_guild.ToString()]?.AsObject();
            if (r == null) { return null; }
            var meta = r["_v2"];
            var now = r["current_song"]?.Deserialize<Track>(S_Format);
            var queue = r["queue"]?.Deserialize<Track[]>(S_Format) ?? [];
            long? voice = r["voice_channel_id"]?.GetValue<long>();
            int elapsed = r["elapsed_seconds"]?.GetValue<int>() ?? 0;
            double volume = r["volume"]?.GetValue<double>() ?? .5;
            if (!_retarget && r["text_channel_id"]?.GetValue<long>() != _text || voice.HasValue && !_allowed(voice.Value) ||
                !voice.HasValue && (now != null || queue.Length > 0) || queue.Length > 500 || queue.Any(_t => _t?.Valid != true) || now?.Valid == false ||
                elapsed is < 0 or > 86400 || !double.IsFinite(volume) || volume < 0 ||
                !Enum.TryParse<Repeat>(r["loop_mode"]?.GetValue<string>() ?? "NONE", out var loop) || !Enum.IsDefined(loop))
            { throw new InvalidDataException(); }
            string? id = meta?["session_id"]?.GetValue<string>();
            if (id == null && now != null) { id = MusicState.LegacyId(r) + ":" + _guild; }
            return new(_guild, _text, voice, now, queue, id, meta?["revision"]?.GetValue<long>() ?? 0, elapsed, volume, loop,
                r["auto_play_enabled"]?.GetValue<bool>() ?? false, meta?["paused"]?.GetValue<bool>() ?? false, "복원");
        }
    }

    internal void Save(Playing _state, Action? _beforeMove = null)
    {
        lock (M_Gate)
        {
            JsonObject root = File.Exists(M_Path) ? MusicState.Read(File.ReadAllBytes(M_Path)) : new();
            string key = _state.Guild.ToString();
            if (root[key]?["_v2"]?["revision"]?.GetValue<long>() > _state.Revision) { throw new InvalidDataException(); }
            var meta = new JsonObject
            {
                ["version"] = 2,
                ["revision"] = _state.Revision,
                ["identity"] = Guid.NewGuid().ToString("N"),
                ["session_id"] = _state.Session,
                ["paused"] = _state.Paused
            };
            var row = new JsonObject
            {
                ["text_channel_id"] = _state.Text,
                ["voice_channel_id"] = _state.Voice,
                ["volume"] = _state.Volume,
                ["loop_mode"] = _state.Loop.ToString(),
                ["auto_play_enabled"] = _state.Auto,
                ["elapsed_seconds"] = _state.Elapsed,
                ["current_song"] = JsonSerializer.SerializeToNode(_state.Current, S_Format),
                ["queue"] = JsonSerializer.SerializeToNode(_state.Queue, S_Format),
                ["_v2"] = meta
            };
            meta["checksum"] = MusicState.GetDigest(row);
            root[key] = row;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(root);
            MusicState.Read(bytes);
            string temp = M_Path + ".part";
            File.Delete(temp);
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
                _beforeMove?.Invoke();
                File.Move(temp, M_Path, true);
            }
            finally { File.Delete(temp); }
        }
    }
}
