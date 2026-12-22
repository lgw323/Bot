using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordBot.Worker;

internal sealed record GuildOptions(long Guild, long Revision = 0, bool Approved = false, long Main = 0,
    long Music = 0, long Birthday = 0, bool ChatXp = false, bool VoiceXp = false, bool Birthdays = false,
    bool Playback = false, bool Watch = false, bool Speech = false, bool? BirthdayEveryone = null)
{
    internal long Announcement => Birthdays ? Birthday == 0 ? Main : Birthday : 0;
    internal long Player => Playback ? Music : 0;

    internal GuildOptions Change(string _action, long _channel, bool _owner) => _action switch
    {
        "approve" when _owner && !Approved => this with { Approved = true },
        "revoke" when _owner && Approved => this with { Approved = false },
        "approve" or "revoke" => throw new UnauthorizedAccessException(),
        _ when !Approved => throw new UnauthorizedAccessException(),
        "main" when _channel > 0 && _channel != Music => this with { Main = _channel },
        "music" when _channel > 0 && _channel != Main && _channel != Birthday => this with { Music = _channel },
        "birthday" when _channel != Music || _channel == 0 => this with { Birthday = _channel },
        "chat" => this with { ChatXp = !ChatXp },
        "voice" => this with { VoiceXp = !VoiceXp },
        "birth" => this with { Birthdays = !Birthdays },
        "everyone" => this with { BirthdayEveryone = BirthdayEveryone != true },
        "play" => this with { Playback = !Playback },
        "watch" => this with { Watch = !Watch },
        "speech" => this with { Speech = !Speech },
        _ => throw new ArgumentException("channel or action")
    };
}

// Readers take a complete snapshot. Publish only after a durable, same-directory replacement.
internal sealed class GuildSettings
{
    private sealed record Saved(int Version, long Management, GuildOptions[] Servers);
    private readonly string M_Path;
    private readonly long M_Management;
    private readonly Lock M_Gate = new();
    private volatile Dictionary<long, GuildOptions> M_Rows;
    private static readonly JsonSerializerOptions S_Format = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        IgnoreReadOnlyProperties = true
    };

    internal GuildSettings(DirectoryInfo _root, Settings _settings)
    {
        M_Path = Path.Combine(_root.FullName, "guilds.json");
        M_Management = _settings.ManagementGuild ?? throw new InvalidDataException();
        var file = new FileInfo(M_Path);
        if (_root.LinkTarget != null || file.LinkTarget != null || file.Exists && file.Length > 1048576)
        { throw new InvalidDataException(); }
        M_Rows = _settings.Birthdays.Where(_p => _p.Key != M_Management).ToDictionary(_p => _p.Key,
            _p => new GuildOptions(_p.Key, 0, true, _p.Value, _settings.Music.GetValueOrDefault(_p.Key), 0, true, true, true, true, true, true, BirthdayEveryone: true));
        if (!file.Exists) { return; }
        var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(M_Path), S_Format);
        if (saved is not { Version: 1 } || saved.Management != M_Management || saved.Servers.Length > 1000)
        { throw new InvalidDataException(); }
        // Older settings omit the option. Only the original birthday guild inherits opt-in.
        var rows = saved.Servers.ToDictionary(_r => _r.Guild,
            _r => _r with { BirthdayEveryone = _r.BirthdayEveryone ?? M_Rows.ContainsKey(_r.Guild) });
        if (M_Rows.Keys.Except(rows.Keys).Any() || rows.Values.Any(_r => _r.Guild <= 0 || _r.Guild == M_Management ||
            _r.Revision < 0 || _r.Main < 0 || _r.Music < 0 || _r.Birthday < 0 ||
            _r.Music != 0 && (_r.Main == _r.Music || _r.Birthday == _r.Music)))
        { throw new InvalidDataException(); }
        M_Rows = rows;
    }

    internal GuildOptions Get(long _guild) => M_Rows.GetValueOrDefault(_guild) ?? new(_guild, BirthdayEveryone: false);
    internal IEnumerable<GuildOptions> Active => M_Rows.Values.Where(_r => _r.Approved);
    internal bool CanEdit(long _guild, bool _owner, bool _admin) => _guild > 0 && _guild != M_Management &&
        (_owner || _admin && Get(_guild).Approved);

    internal GuildOptions Update(long _guild, long _revision, string _action, long _channel, Func<(bool Owner, bool Admin)> _rights)
    {
        lock (M_Gate)
        {
            var current = Get(_guild);
            var (owner, admin) = _rights();
            if (!CanEdit(_guild, owner, admin) || current.Revision != _revision) { throw new UnauthorizedAccessException(); }
            var changed = current.Change(_action, _channel, owner) with { Revision = checked(_revision + 1) };
            var next = new Dictionary<long, GuildOptions>(M_Rows) { [_guild] = changed };
            if (next.Count > 1000) { throw new InvalidOperationException(); }
            Publish(next, true);
            return changed;
        }
    }

    internal void Initialize(Database _database)
    {
        lock (M_Gate)
        {
            if (File.Exists(M_Path)) { return; }
            if (_database.Read(_db => _db.GetValue("SELECT 1 FROM favorites WHERE rowid>$0 LIMIT 1", MusicShelf.C_Base)) != null)
            { throw new InvalidDataException("legacy favorite order requires review"); }
            Publish(M_Rows, false);
        }
    }

    private void Publish(Dictionary<long, GuildOptions> _next, bool _replace)
    {
        string temp = M_Path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new Saved(1, M_Management, [.. _next.Values]), S_Format);
                file.Flush(true);
            }
            File.Move(temp, M_Path, _replace);
            M_Rows = _next;
        }
        finally { File.Delete(temp); }
    }
}
