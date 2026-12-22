using Discord;
using Discord.WebSocket;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordBot.Worker;

// No ambient credentials, paths, hosts or command-line secrets.
internal sealed class TestServer
{
    public ulong App { get; init; }
    public ulong Production { get; init; }
    public ulong Guild { get; init; }
    public ulong Category { get; init; }
    public ulong Master { get; init; }
    public ulong Tester { get; init; }
    public ulong General { get; init; }
    public ulong Music { get; init; }
    public ulong AdminChannel { get; init; }
    public ulong VoiceChannel { get; init; }
    public ulong MoveChannel { get; init; }
    public ulong ProductionLog { get; init; }
    public ulong Codex { get; init; }
    public string Secret { get; init; } = "";
    public bool Register { get; init; }
    public bool Rotate { get; init; }
    public bool Relay { get; init; }
    public bool Example { get; init; }
    public int Rounds { get; init; }
    internal bool Enabled => App != 0 && !LiveSite;
    internal bool LiveSite => LiveBinding != null;
    internal DiscordBinding? LiveBinding { get; init; }
    internal ulong Management { get; init; }
    internal ulong AdminGuild => LiveSite ? Management : Guild;
    internal string Origin { get; init; } = C_Origin;
    internal Uri ControlUri { get; init; } = new("http://127.0.0.1:39752");
    internal ulong PanelChannel => LiveSite ? ProductionLog : AdminChannel;
    internal int HealthPort { get; init; }
    internal string Release { get; set; } = "";
    internal System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> Players { get; } = new();
    internal Func<long>? CacheBytes { get; set; }
    internal InteractionTasks? Tasks { get; set; }
    internal bool MusicReady { get; set; }
    internal bool Started { get; set; }
    internal long LastProbe { get; set; }
    internal TrialRun? Run { get; set; }
    internal bool GuildsAllowed(IEnumerable<ulong> _ids)
    {
        var ids = _ids.ToHashSet();
        if (LiveSite) { return ids.Contains(AdminGuild); }
        return Run is { Offline: false } run
            ? ids.SetEquals([Guild]) || ids.SetEquals([Guild, run.Options.Original])
            : ids.SetEquals([Guild, AdminGuild]);
    }
    internal bool Combined { get; set; }
    internal ulong MusicCommand { get; set; }
    internal bool AllowGlobalCreate { get; init; }
    internal bool CommandsReady { get; set; }
    internal DirectoryInfo? State { get; set; }
    internal const string C_Origin = "http://127.0.0.1:39751";
    internal string? ControlKey { get; set; }
    internal DirectoryInfo PanelRoot => State ?? new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiscordBot-Trial65", $"{App}-{Guild}-{AdminChannel}"));

    private static TestServer Decode(string _input)
    {
        if (_input.Length > 4096)
        {
            throw new InvalidDataException();
        }
        var site = JsonSerializer.Deserialize<TestServer>(_input, new JsonSerializerOptions
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException();
        ulong[] ids = [site.App, site.Guild, site.General, site.Music, site.AdminChannel, site.VoiceChannel, site.MoveChannel];
        if (ids.Any(_id => _id is < 10000000000000000 or > long.MaxValue) || ids.Distinct().Count() != ids.Length ||
            site.ProductionRoles != null || site.ControlKey != null ||
            site.Rounds is < 0 or > 5 || site.Secret is not { Length: >= 40 and <= 256 } ||
            site.Secret.Split('.') is not [string part, { Length: > 0 }, { Length: > 0 }] ||
            !site.Secret.All(_c => char.IsAsciiLetterOrDigit(_c) || _c is '-' or '_' or '.') ||
            Encoding.ASCII.GetString(Convert.FromBase64String(part.PadRight((part.Length + 3) / 4 * 4, '='))) != site.App.ToString())
        {
            throw new UnauthorizedAccessException();
        }
        return site;
    }

    internal static TestServer Parse(string _input)
    {
        var site = Decode(_input);
        ulong[] ids = [site.App, site.Production, site.Guild, site.Category, site.Master, site.General,
            site.Music, site.AdminChannel, site.VoiceChannel, site.MoveChannel, site.ProductionLog, site.Codex];
        if (ids.Any(_id => _id is < 10000000000000000 or > long.MaxValue) || ids.Distinct().Count() != ids.Length ||
            site.Tester != 0 && (site.Tester is < 10000000000000000 or > long.MaxValue || ids.Contains(site.Tester)))
        {
            throw new UnauthorizedAccessException();
        }
        return site;
    }

    internal static TestServer ReadOnly(string _input)
    {
        var site = Decode(_input);
        if (site.Register || site.Rotate || site.Relay || site.Example || site.Rounds != 0 || site.Production != 0 ||
            site.Category != 0 || site.Master != 0 || site.Tester != 0 || site.ProductionLog != 0 || site.Codex != 0)
        {
            throw new UnauthorizedAccessException();
        }
        return site;
    }

    internal long Alias(ulong _user) => LiveSite ? checked((long)_user) : _user == Master && Enabled ? 1 : _user == Tester && Tester != 0 ? 2 : 0;
    internal static Person? Lookup(long _alias) => _alias == 4 ? new(4, "아주 긴 별명을 가진 시험 멤버 달빛 아래 작은 음악회") : _alias is >= 1 and <= 16 ? new(_alias, $"시험 멤버 {_alias}") : null;
    internal bool InGuild(ulong? _guild) => Enabled && _guild == Guild || LiveSite && _guild is > 0 and <= long.MaxValue &&
        (LiveBinding!.Settings.Servers?.Get((long)_guild).Approved ?? _guild == Guild);
    internal bool AllowsWatch(ulong? _guild, ulong? _channel) => LiveSite
        ? InGuild(_guild) && LiveBinding!.Settings.Servers?.Get((long)_guild!.Value).Watch != false && _channel is > 5 && _channel != AdminChannel && _channel != PanelChannel && _channel != Codex
        : Allows(_guild, _channel, General);
    internal bool Allows(ulong? _guild, ulong? _channel, ulong _expected) =>
        (Enabled || LiveSite) && _guild == (_expected == AdminChannel || _expected == PanelChannel ? AdminGuild : Guild) && _channel == _expected && (LiveSite || _expected != ProductionLog) && _expected != Codex &&
        (_expected == General || _expected == Music || _expected == AdminChannel || _expected == PanelChannel || !LiveSite && IsVoice(_expected));
    internal bool IsVoice(ulong _id) => LiveSite ? _id is > 5 and <= long.MaxValue : Enabled && (_id == VoiceChannel || _id == MoveChannel);

    internal IReadOnlyCollection<ulong>? ProductionRoles { get; set; }

    internal bool Online(DiscordSocketClient _client) => LiveSite ? _client.CurrentUser?.Id == App : Safe(_client);

    internal bool Safe(DiscordSocketClient _client)
    {
        if (LiveSite) { return ProductionSite.Safe(this, _client); }
        if (!Enabled || _client.CurrentUser?.Id != App || !GuildsAllowed(_client.Guilds.Select(_g => _g.Id)) || _client.GetGuild(Guild) is not { } guild ||
            guild.CurrentUser is not { } me || me.GuildPermissions.Administrator ||
            guild.GetCategoryChannel(Category) == null || ProductionRoles == null ||
            guild.Roles.Any(_r => (ProductionRoles.Contains(_r.Id) || _r.Id == Guild) && _r.Permissions.Administrator))
        {
            return false;
        }
        bool personal = Run?.Options.Personal == true;
        if (Run != null)
        {
            if (!Run.Verified || personal && Run.Options.Original != guild.Id || guild.OwnerId != Master || guild.MemberCount != Run.ExpectedMembers ||
                !personal && (guild.GetUser(Production) != null || guild.GetChannel(ProductionLog) != null || guild.GetChannel(Codex) != null) ||
                personal && guild.GetUser(Production) is { } bot && (!bot.IsBot || bot.GuildPermissions.Administrator) ||
                guild.VoiceChannels.SelectMany(_v => _v.ConnectedUsers).Any(_u => _u.Id != App && Alias(_u.Id) == 0) ||
                _client.GetGuild(Run.Options.Original) is { } old && (old.CurrentUser.GuildPermissions.Administrator ||
                    new[] { ProductionLog, Codex }.Any(_id => !Run.Hidden(old, _id))))
            { return false; }
        }
        foreach (var id in Run == null ? new[] { ProductionLog, Codex } : Array.Empty<ulong>())
        {
            if (guild.GetChannel(id) is not SocketTextChannel hidden || hidden.CategoryId == Category || me.GetPermissions(hidden).ViewChannel)
            {
                return false;
            }
        }
        foreach (var id in new[] { General, Music, AdminChannel, VoiceChannel, MoveChannel })
        {
            if (guild.GetChannel(id) is not SocketTextChannel channel || channel.CategoryId != Category ||
                channel.GetType() != (IsVoice(id) ? typeof(SocketVoiceChannel) : typeof(SocketTextChannel)))
            { return false; }
            // A personal guild has exactly one human and two verified bots.
            // A real Codex simulation still needs an explicitly private destination.
            bool restricted = !personal || id == AdminChannel && Run!.Options.Codex;
            if (restricted && (channel.GetPermissionOverwrite(guild.EveryoneRole)?.ViewChannel != PermValue.Deny ||
                channel.PermissionOverwrites.Any(_o => _o.Permissions.ViewChannel == PermValue.Allow &&
                    (_o.TargetType != PermissionTarget.User || _o.TargetId != App && Alias(_o.TargetId) == 0)) ||
                !channel.PermissionOverwrites.Any(_o => _o.TargetId == Master && _o.Permissions.ViewChannel == PermValue.Allow) ||
                guild.GetUser(Production) is { } other && other.GetPermissions(channel).ViewChannel))
            {
                return false;
            }
            var p = me.GetPermissions(channel);
            if (!DiscordBinding.Allows(p, IsVoice(id)) || Run != null && (!IsVoice(id) && !p.AttachFiles ||
                Tester != 0 && !channel.PermissionOverwrites.Any(_o => _o.TargetId == Tester && _o.Permissions.ViewChannel == PermValue.Allow)))
            {
                return false;
            }
        }
        return true;
    }

    internal Settings Settings => new(1, new Dictionary<long, long> { [(long)Guild] = (long)Music },
        new Dictionary<long, long> { [(long)Guild] = (long)General });

    internal async Task SeedAsync(Database _database, CancellationToken _token)
    {
        if (Run != null)
        {
            await TrialRun.SeedAsync(_database, this, _token);
            return;
        }
        await _database.WriteAsync(_db =>
        {
            for (int i = 3; i <= 5; i++)
            {
                Community.SetProgress(_db, (long)Guild, i, 25 * i, i * 60);
            }
            return true;
        }, _token);
        await new Community(_database, Settings, TimeProvider.System).SetBirthdayAsync(1, (long)Guild, 3, (2, 29), _token);
    }
}
