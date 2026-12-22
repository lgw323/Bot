using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// A separate, read-only operator approval binds the Python config to the intended resources.
internal sealed record Approval(ulong App, ulong TrialApp, ulong Guild, ulong Management, ulong Owner,
    ulong Main, ulong Music, ulong Admin, ulong Log, ulong Codex, string Origin, int Control, bool Register, string? BackupRepository = null);

internal static class ProductionSite
{
    internal const string C_State = "/var/lib/discordbot/state";
    internal const string C_Cache = "/var/lib/discordbot/cache";
    internal const string C_Database = "/var/lib/discordbot/data/bot_database.db";
    internal const string C_Python = "/opt/discordbot/current/.venv/bin/python";

    private static bool ValidOptions(JsonElement _row, string? _approvedRepository)
    {
        foreach (var option in _row.GetProperty("limits").EnumerateObject())
        {
            int max = option.Name switch
            {
                "task_capacity" => 256,
                "telemetry_queue_capacity" => 8192,
                "metrics_series_capacity" => 4096,
                "executor_workers" => 4,
                "executor_queue_capacity" => 64,
                _ => -1
            };
            if (option.Value.ValueKind != JsonValueKind.Number || !option.Value.TryGetInt32(out int value) ||
                value > max || value < (option.Name == "executor_queue_capacity" ? 0 : 1)) { return false; }
        }
        // The Python backup operator remains the sole authority for the recipient and keys.
        var target = _row.GetProperty("backup_remote");
        if (target.ValueKind == JsonValueKind.Null) { return _approvedRepository == null; }
        return target.ValueKind == JsonValueKind.Object && _approvedRepository is { Length: > 0 } &&
            target.EnumerateObject().Select(_p => _p.Name).ToHashSet().SetEquals(["kind", "ref", "repository"]) &&
            target.GetProperty("kind").GetString() == "git-ssh" && target.GetProperty("ref").GetString() == "refs/heads/db-backup" &&
            target.GetProperty("repository").GetString() == _approvedRepository;
    }

    internal static TestServer Bind(Approval _pin, string _config, string _logging, string _token, string _key)
    {
        static bool Placeholder(string _text) =>
            new[] { "replace_with", "replace_me", "censored", "your_", "changeme", "placeholder" }
                .Any(_marker => _text.Contains(_marker, StringComparison.OrdinalIgnoreCase));
        ulong[] ids = [_pin.App, _pin.TrialApp, _pin.Guild, _pin.Management, _pin.Owner, _pin.Main, _pin.Music, _pin.Admin, _pin.Log, _pin.Codex];
        if (ids.Any(_id => _id is < 10000000000000000 or > long.MaxValue) || ids.Distinct().Count() != ids.Length - (_pin.Admin == _pin.Log ? 1 : 0) ||
            _token.Length is < 40 or > 256 || _token.Split('.') is not [string part, { Length: > 0 }, { Length: > 0 }] ||
            !_token.All(_c => char.IsAsciiLetterOrDigit(_c) || _c is '-' or '_' or '.') ||
            Encoding.ASCII.GetString(Convert.FromBase64String(part.PadRight((part.Length + 3) / 4 * 4, '='))) != _pin.App.ToString() ||
            _key.Length is < 32 or > 4096 || Placeholder(_key) || _key.Any(_ch => char.IsControl(_ch) || char.IsWhiteSpace(_ch)) || _key == _token || _key.StartsWith("fake-", StringComparison.Ordinal))
        { throw new UnauthorizedAccessException(); }
        Dictionary<long, long> channels = new()
        {
            [(long)_pin.Main] = (long)_pin.Guild,
            [(long)_pin.Music] = (long)_pin.Guild,
            [(long)_pin.Admin] = (long)_pin.Management,
            [(long)_pin.Log] = (long)_pin.Management
        };
        var binding = DiscordBinding.Validate(_config, _logging, _pin.App, _pin.TrialApp, _pin.App,
            ["control_key", "discord_token"], channels, (long)_pin.Management);
        using var doc = JsonDocument.Parse(_config);
        var row = doc.RootElement;
        string[] expected = ["version", "environment", "paths", "master", "admin_channel", "main_channels", "music_channels",
            "public_origin", "ports", "key_id", "limits", "backup_remote"];
        var key = row.GetProperty("key_id").GetString();
        if (!row.EnumerateObject().Select(_p => _p.Name).Where(_name => _name != "gemini_model").ToHashSet().SetEquals(expected) ||
            string.IsNullOrWhiteSpace(key) || Placeholder(key) || key.StartsWith("staging", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("phase9-synthetic", StringComparison.OrdinalIgnoreCase) || Placeholder(_pin.Origin) ||
            row.GetProperty("limits").ValueKind != JsonValueKind.Object || !ValidOptions(row, _pin.BackupRepository) ||
            !System.Text.RegularExpressions.Regex.IsMatch(key, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,95}\z"))
        { throw new UnauthorizedAccessException(); }
        var paths = row.GetProperty("paths");
        var ports = row.GetProperty("ports");
        var portNumbers = ports.EnumerateObject().Select(_p => _p.Value.GetInt32()).ToArray();
        if ((ulong)binding.Settings.Master != _pin.Owner || (ulong)binding.AdminChannel != _pin.Admin ||
            binding.LogChannel != (long)_pin.Log || binding.Settings.Music.Single().Value != (long)_pin.Music ||
            binding.Settings.Birthdays.Single().Value != (long)_pin.Main ||
            paths.EnumerateObject().Count() != 7 || paths.GetProperty("backups").GetString() != "/var/lib/discordbot/backups" ||
            paths.GetProperty("operation_lock").GetString() != "/var/lib/discordbot/operations.lock" ||
            paths.GetProperty("audit").GetString() != "/var/lib/discordbot/audit" ||
            !ports.EnumerateObject().Select(_p => _p.Name).ToHashSet().SetEquals(["public", "control", "discord_health", "watch_health"]) ||
            paths.GetProperty("database").GetString() != C_Database || paths.GetProperty("state").GetString() != C_State ||
            paths.GetProperty("cache").GetString() != C_Cache || paths.GetProperty("release_root").GetString() != "/opt/discordbot" ||
            ports.GetProperty("control").GetInt32() != _pin.Control || portNumbers.Length != 4 ||
            portNumbers.Distinct().Count() != 4 || portNumbers.Any(_p => _p is < 1024 or > 65535) ||
            row.GetProperty("public_origin").GetString() != _pin.Origin || !Uri.TryCreate(_pin.Origin, UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.IsLoopback || origin.UserInfo != "" || origin.GetLeftPart(UriPartial.Authority) != _pin.Origin ||
            origin.Host == "watch.yourdomain.com" || origin.Host.EndsWith(".localhost", StringComparison.Ordinal) ||
            origin.Host.EndsWith(".invalid", StringComparison.Ordinal) || origin.Host.EndsWith(".example", StringComparison.Ordinal))
        { throw new UnauthorizedAccessException(); }
        return new TestServer
        {
            LiveBinding = binding,
            App = _pin.App,
            Guild = _pin.Guild,
            Management = _pin.Management,
            Master = _pin.Owner,
            General = _pin.Main,
            Music = _pin.Music,
            AdminChannel = _pin.Admin,
            ProductionLog = _pin.Log,
            Codex = _pin.Codex,
            Secret = _token,
            ControlKey = _key,
            Origin = _pin.Origin,
            ControlUri = new Uri($"http://127.0.0.1:{_pin.Control}"),
            State = new(C_State),
            HealthPort = ports.GetProperty("discord_health").GetInt32(),
            AllowGlobalCreate = _pin.Register
        };
    }

    internal static bool Safe(TestServer _site, DiscordSocketClient _client)
    {
        if (_client.CurrentUser?.Id != _site.App || _client.GetGuild(_site.AdminGuild) is not { } admin ||
            admin.GetUser(_site.Master) is not { IsBot: false })
        { return false; }
        static bool Text(SocketGuild _guild, ulong _id) =>
            _guild.GetChannel(_id) is SocketTextChannel text && text.GetType() == typeof(SocketTextChannel) &&
            DiscordBinding.Allows(_guild.CurrentUser.GetPermissions(text), false);
        return Text(admin, _site.AdminChannel) &&
            Text(admin, _site.ProductionLog) && new[] { _site.AdminChannel, _site.ProductionLog }.All(_id =>
            {
                var channel = admin.GetTextChannel(_id);
                return admin.GetUser(_site.Master).GetPermissions(channel).ViewChannel &&
                    channel.GetPermissionOverwrite(admin.EveryoneRole)?.ViewChannel == Discord.PermValue.Deny &&
                    !channel.PermissionOverwrites.Any(_entry => _entry.Permissions.ViewChannel == Discord.PermValue.Allow &&
                        (_entry.TargetType != Discord.PermissionTarget.User || _entry.TargetId != _site.Master && _entry.TargetId != _site.App));
            });
    }

    internal static TestServer Load()
    {
        const string C_Credentials = "/run/credentials/discord-bot.service";
        if (!OperatingSystem.IsLinux() || Environment.UserName != "discordbot" || Environment.CurrentDirectory != "/var/lib/discordbot" ||
            Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY") != C_Credentials ||
            !Directory.EnumerateFileSystemEntries(C_Credentials).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .SequenceEqual(["control_key", "discord_token"]))
        { throw new UnauthorizedAccessException(); }
        foreach (var path in new[] { C_State, C_Cache, "/var/lib/discordbot/data" }) { Credential.CheckPath(path, true); }
        foreach (var path in new[] { C_Credentials, "/etc/discordbot" })
        {
            if (new DirectoryInfo(path).LinkTarget != null ||
                (File.GetUnixFileMode(path) & (UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) != 0)
            { throw new UnauthorizedAccessException(); }
        }
        static string Read(string _path)
        {
            Credential.CheckPath(_path, false);
            var file = new FileInfo(_path);
            if (!OperatingSystem.IsLinux() || file.LinkTarget != null || file.Length is <= 0 or > 65536 ||
                (File.GetUnixFileMode(_path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.OtherRead)) != 0)
            { throw new UnauthorizedAccessException(); }
            return File.ReadAllText(_path).TrimEnd('\r', '\n');
        }
        var pin = JsonSerializer.Deserialize<Approval>(Read("/etc/discordbot/csharp-approved.json"), new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true
        }) ?? throw new InvalidDataException();
        var release = new DirectoryInfo("/opt/discordbot/current").ResolveLinkTarget(true) as DirectoryInfo;
        if (release?.Parent?.FullName != "/opt/discordbot/releases" ||
            !System.Text.RegularExpressions.Regex.IsMatch(release.Name, @"^r-[0-9a-f]{16}-[0-9a-f]{16}\z") ||
            !Path.GetFullPath(AppContext.BaseDirectory).StartsWith(release.FullName + "/", StringComparison.Ordinal))
        { throw new UnauthorizedAccessException(); }
        var site = Bind(pin, Read("/etc/discordbot/config.json"), Read("/etc/discordbot/logging.json"),
            Credential.Read(C_Credentials + "/discord_token"), Credential.Read(C_Credentials + "/control_key"));
        site.Release = release.Name;
        return site;
    }
}
