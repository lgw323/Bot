using Discord;
using Discord.WebSocket;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordBot.Worker;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class TrialOptions
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong Original { get; init; }
    public bool Personal { get; init; }
    public bool Cleanup { get; init; }
    public bool Recover { get; init; }
    public bool Media { get; init; }
    public bool Tts { get; init; }
    public bool Watch { get; init; }
    public bool Codex { get; init; }
    public bool Mention { get; init; }
    public bool Icons { get; init; }
    public bool Faults { get; init; }
}

internal sealed partial class TrialRun
{
    // Pin the forbidden destination without publishing the private channel number.
    internal static bool PinnedChannel(ulong _channel) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(
            _channel.ToString(System.Globalization.CultureInfo.InvariantCulture)))) ==
        "8BD81C0810F7819BFD46258FF1653FAC7E51727A83D3EA453E0A09F6E068ABE7";
    internal const int C_Minutes = 55;
    private readonly TestServer M_Site;
    internal TrialOptions Options { get; }
    internal bool Offline { get; }
    internal string Python { get; }
    internal bool Verified { get; private set; }
    private ulong[] M_Denied = [];
    internal bool Hidden(SocketGuild _guild, ulong _id)
    {
        if (_guild.Id != Options.Original) { return false; }
        var channel = _guild.GetChannel(_id);
        return channel == null ? Options.Personal && M_Denied.Contains(_id)
            : channel is SocketTextChannel text && text.CategoryId != M_Site.Category &&
              !_guild.CurrentUser.GetPermissions(text).ViewChannel;
    }
    internal int ExpectedMembers => Options.Personal || M_Site.Tester != 0 ? 3 : 2;
    private readonly string M_Directory;
    private readonly byte[] M_Key;
    private readonly Lock M_Gate = new();
    private sealed record Asset(ulong Channel, ulong Id, string Kind);
    private readonly List<Asset> M_Assets = [];
    private readonly HashSet<ulong> M_Before = [];
    private string Receipt => Path.Combine(M_Directory, "pending.bin");
    private byte[] Target => JsonSerializer.SerializeToUtf8Bytes(new[] { M_Site.App, M_Site.Guild, M_Site.Master,
        M_Site.General, M_Site.Music, M_Site.AdminChannel, M_Site.Category, M_Site.VoiceChannel, M_Site.MoveChannel });
    internal TrialRun(TestServer _site, TrialOptions _options, bool _offline, string _directory, byte[] _key, string _python = "")
    {
        if (!_site.Enabled || !_site.Combined || _site.Rotate || _site.Example || !_site.Register || !_site.Relay || _site.Rounds != 0 ||
            _site.Codex == 0 || _options.Original < 10000000000000000 || _options.Personal != (_options.Original == _site.Guild) ||
            _options.Personal && _site.Tester != 0 ||
            _options.Codex && _site.Tester != 0 || _options.Mention && !_options.Codex || _options.Recover && !_options.Cleanup || _key.Length != 32 ||
            !_offline && (_options.Media || _options.Tts) && (!Path.IsPathFullyQualified(_python) || !File.Exists(_python)))
        { throw new UnauthorizedAccessException(); }
        M_Site = _site;
        Options = _options;
        Offline = _offline;
        Python = _python;
        M_Key = _key;
        M_Directory = _directory;
        if (!_offline && File.Exists(Receipt) != Options.Recover) { throw new InvalidOperationException("review pending receipts"); }
        if (Options.Recover)
        {
            byte[] bytes = File.ReadAllBytes(Receipt);
            using var cipher = new AesGcm(M_Key, 16);
            byte[] data = new byte[bytes.Length - 28];
            cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), data, Target);
            M_Assets.AddRange(JsonSerializer.Deserialize<Asset[]>(data)!);
        }
        _site.Run = this;
    }

    private void Save()
    {
        if (Offline) { return; }
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(M_Assets);
        byte[] bytes = new byte[28 + data.Length];
        using var cipher = new AesGcm(M_Key, 16);
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        cipher.Encrypt(bytes.AsSpan(0, 12), data, bytes.AsSpan(28), bytes.AsSpan(12, 16), Target);
        File.WriteAllBytes(Receipt + ".new", bytes);
        File.Move(Receipt + ".new", Receipt, true);
    }

    internal async Task CheckAsync(DiscordSocketClient _client, RequestOptions _request)
    {
        Verified = false;
        M_Denied = [];
        var s = M_Site;
        var guild = _client.GetGuild(s.Guild);
        if (!s.GuildsAllowed(_client.Guilds.Select(_g => _g.Id)) || _client.CurrentUser.Id != s.App ||
            guild == null || guild.OwnerId != s.Master || guild.MemberCount != ExpectedMembers ||
            (await _client.Rest.GetGlobalApplicationCommands(options: _request)).Count != 0)
        { throw new UnauthorizedAccessException(); }
        s.ProductionRoles = [];
        if (!Options.Personal)
        {
            // A separate guild must not contain the production bot.
            try
            {
                if (await _client.Rest.GetGuildUserAsync(s.Guild, s.Production, _request) != null) { throw new UnauthorizedAccessException(); }
            }
            catch (Discord.Net.HttpException error) when ((int?)error.DiscordCode == 10007) { }
        }
        foreach (var id in new[] { s.Master, s.Tester }.Where(_id => _id != 0))
        {
            var member = await _client.Rest.GetGuildUserAsync(s.Guild, id, _request);
            if (member == null || member.Id != id || member.IsBot || id == s.Tester && member.GuildPermissions.Administrator)
            { throw new UnauthorizedAccessException(); }
            foreach (var target in new[] { s.General, s.AdminChannel, s.Music, s.VoiceChannel, s.MoveChannel })
            {
                var permissions = member.GetPermissions(guild.GetChannel(target));
                if (!permissions.ViewChannel || (s.IsVoice(target) ? !permissions.Connect : !permissions.SendMessages))
                { throw new UnauthorizedAccessException(); }
            }
        }
        if (_client.GetGuild(Options.Original) is { } original)
        {
            var other = await _client.Rest.GetGuildUserAsync(Options.Original, s.Production, _request);
            if (other?.IsBot != true || other.Id != s.Production || original.OwnerId == s.Production ||
                original.Roles.Any(_r => (_r.Id == original.Id || other.RoleIds.Contains(_r.Id)) && _r.Permissions.Administrator))
            { throw new UnauthorizedAccessException(); }
            if (Options.Personal)
            {
                s.ProductionRoles = other.RoleIds;
                // Discord may omit private channels. Absence alone is never proof of denial.
                foreach (ulong id in new[] { s.ProductionLog, s.Codex })
                {
                    if (original.GetChannel(id) != null) { continue; }
                    try { await _client.Rest.GetChannelAsync(id, _request); }
                    catch (Discord.Net.HttpException error) when (error.HttpCode == System.Net.HttpStatusCode.Forbidden &&
                        (int?)error.DiscordCode == 50001)
                    {
                        M_Denied = [.. M_Denied, id];
                        continue;
                    }
                    throw new UnauthorizedAccessException();
                }
            }
        }
        else if (Options.Personal) { throw new UnauthorizedAccessException(); }
        Verified = true;
        if (!s.Safe(_client)) { Verified = false; throw new UnauthorizedAccessException(); }
        Mark("scope");
    }

    private static RequestOptions Request(CancellationToken _token) =>
        new() { CancelToken = _token, Timeout = 5000, RetryMode = RetryMode.AlwaysFail };

    internal async Task SnapshotAsync(DiscordSocketClient _client, CancellationToken _token)
    {
        var s = M_Site;
        var request = Request(_token);
        if (!s.Safe(_client)) { throw new UnauthorizedAccessException(); }
        var commands = await _client.Rest.GetGuildApplicationCommands(s.Guild, options: request);
        foreach (var command in commands)
        {
            var expected = Registration.CommandsFor(true, true).Single(_c => _c.Name.Value == command.Name);
            if (Registration.Remote.Read(command) != Registration.Expected(s.App, s.Guild, command.Id, expected))
            { throw new InvalidDataException(); }
            M_Before.Add(command.Id);
        }
        foreach (var command in commands) { Mark("before." + command.Name); }
        Mark("before.commands", commands.Count);
        foreach (var id in new[] { s.General, s.Music, s.AdminChannel })
        {
            var channel = _client.GetGuild(s.Guild).GetTextChannel(id);
            var recent = (await channel.GetMessagesAsync(100, options: request).FlattenAsync()).ToArray();
            foreach (var item in recent) { M_Before.Add(item.Id); }
            string slot = id == s.General ? "general" : id == s.Music ? "music" : "admin";
            Mark("before." + slot, recent.Length);
            Mark("before.panels." + slot, recent.Count(_m => _m.Author.Id == s.App && _m.Components.Count > 0));
        }
        var icons = await _client.Rest.GetApplicationEmotesAsync(request);
        foreach (var icon in icons) { M_Before.Add(icon.Id); }
        var missing = Missing(icons.Select(_e => _e.Name));
        foreach (var name in missing) { Mark("missing." + name); }
        Mark("icons.before", 14 - missing.Length);
        if (Options.Icons)
        {
            foreach (var name in missing)
            {
                if (!s.Safe(_client)) { throw new UnauthorizedAccessException(); }
                using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "icons", name + ".png"));
                var created = await _client.Rest.CreateApplicationEmoteAsync(name, new Image(stream), request);
                if (created.Name != name || created.Id == 0) { throw new InvalidDataException(); }
                Add(new(0, created.Id, "icon." + name));
                Mark("icons.created");
            }
            missing = Missing((await _client.Rest.GetApplicationEmotesAsync(request)).Select(_e => _e.Name));
            if (missing.Length != 0) { throw new InvalidDataException(); }
        }
        Mark("icons.missing", missing.Length);
        Mark("snapshot");
    }

    internal static string[] Missing(IEnumerable<string> _names)
    {
        var names = _names.ToArray();
        if (names.GroupBy(_n => _n, StringComparer.OrdinalIgnoreCase).Any(_g => _g.Count() > 1 && _g.Key.StartsWith("mp_", StringComparison.OrdinalIgnoreCase)))
        { throw new InvalidDataException(); }
        var expected = MusicIcons.S_Names.Select(_n => "mp_" + _n).ToArray();
        if (names.Any(_n => expected.Contains(_n, StringComparer.OrdinalIgnoreCase) && !expected.Contains(_n))) { throw new InvalidDataException(); }
        return expected.Except(names).ToArray();
    }

    private void Add(Asset _asset)
    {
        lock (M_Gate)
        {
            if (_asset.Id == 0 || M_Before.Contains(_asset.Id) || !Verified || Options.Recover) { throw new UnauthorizedAccessException(); }
            if (M_Assets.Contains(_asset)) { return; }
            M_Assets.Add(_asset);
            Save();
        }
        Mark("owned." + _asset.Kind);
    }
    internal void Own(IMessage _message)
    {
        var id = _message.Channel.Id;
        if (_message.Author.Id != M_Site.App || !Text(id)) { throw new UnauthorizedAccessException(); }
        Add(new(id, _message.Id, "message"));
    }
    private bool Text(ulong _channel) => _channel != M_Site.Codex && _channel != M_Site.ProductionLog &&
        (_channel == M_Site.General || _channel == M_Site.AdminChannel || _channel == M_Site.Music);
    internal bool Owns(IMessage _message)
    {
        lock (M_Gate) { return _message.Author.Id == M_Site.App && M_Assets.Contains(new(_message.Channel.Id, _message.Id, "message")); }
    }
    internal void OwnCommand(Registration.Remote _row)
    {
        var command = Registration.CommandsFor(true, true).Single(_c => _c.Name.Value == _row.Name);
        if (_row != Registration.Expected(M_Site.App, M_Site.Guild, _row.Id, command)) { throw new InvalidDataException(); }
        Add(new(0, _row.Id, _row.Name));
    }

    internal async Task FinishAsync(DiscordSocketClient _client)
    {
        if (!Options.Cleanup || !Verified) { Mark("cleanup.held"); return; }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var s = M_Site;
        try
        {
            var request = Request(limit.Token);
            request.RetryMode = RetryMode.RetryRatelimit;
            if (!s.Safe(_client)) { throw new UnauthorizedAccessException(); }
            var commands = await _client.Rest.GetGuildApplicationCommands(s.Guild, options: request);
            foreach (var asset in M_Assets.ToArray().Reverse())
            {
                if (!s.Safe(_client)) { throw new UnauthorizedAccessException(); }
                if (asset.Channel == 0 && asset.Kind.StartsWith("icon.mp_", StringComparison.Ordinal))
                {
                    var icon = (await _client.Rest.GetApplicationEmotesAsync(request)).SingleOrDefault(_i => _i.Id == asset.Id);
                    if (icon != null)
                    {
                        if (!s.Safe(_client) || asset.Kind != "icon." + icon.Name ||
                            !MusicIcons.S_Names.Contains(icon.Name[3..])) { throw new InvalidDataException(); }
                        await _client.Rest.DeleteApplicationEmoteAsync(icon.Id, request);
                    }
                }
                else if (asset.Channel == 0)
                {
                    var row = commands.SingleOrDefault(_r => _r.Id == asset.Id);
                    if (row != null)
                    {
                        var expected = Registration.CommandsFor(true, true).Single(_c => _c.Name.Value == asset.Kind);
                        if (Registration.Remote.Read(row) != Registration.Expected(s.App, s.Guild, asset.Id, expected))
                        { throw new InvalidDataException(); }
                        await row.DeleteAsync(request);
                    }
                }
                else
                {
                    if (!Text(asset.Channel)) { throw new UnauthorizedAccessException(); }
                    var channel = (IMessageChannel)_client.GetGuild(s.Guild).GetTextChannel(asset.Channel);
                    try
                    {
                        var message = await channel.GetMessageAsync(asset.Id, CacheMode.AllowDownload, request);
                        if (message != null)
                        {
                            if (!s.Safe(_client) || message.Id != asset.Id || message.Channel.Id != asset.Channel || !Owns(message) || message.IsPinned)
                            { throw new UnauthorizedAccessException(); }
                            await message.DeleteAsync(request);
                        }
                    }
                    catch (Discord.Net.HttpException error) when ((int?)error.DiscordCode == 10008) { }
                }
                lock (M_Gate) { M_Assets.Remove(asset); Save(); }
                Mark("cleanup.confirmed");
            }
            if (!Offline && M_Assets.Count == 0 && File.Exists(Receipt)) { File.Delete(Receipt); }
            Mark("cleanup.done");
        }
        catch (Exception) { Mark("error.cleanup"); Console.Error.WriteLine("정리 미완료 · 복구 모드에서 영수증 재검사 필요"); Environment.ExitCode = 1; }
    }
}
