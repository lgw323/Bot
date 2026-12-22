using System.Text.Json;
using Discord;

namespace DiscordBot.Worker;

// Read only the Discord projection. The existing launcher retains ownership of paths,
// credentials, backup destinations and permission to start the production service.
internal sealed record DiscordBinding(Settings Settings, long AdminChannel, long? LogChannel)
{
    internal static DiscordBinding Validate(string _config, string? _logging, ulong _approvedApp, ulong _testApp,
        ulong _credentialApp, IReadOnlyCollection<string> _credentials, IReadOnlyDictionary<long, long> _channelGuilds,
        long _adminGuild)
    {
        if (_config.Length > 65536 || _logging?.Length > 1024 || _approvedApp is <= 5 or > long.MaxValue ||
            _testApp == 0 || _approvedApp == _testApp || _credentialApp != _approvedApp || _adminGuild <= 5 ||
            !_credentials.Order(StringComparer.Ordinal).SequenceEqual(["control_key", "discord_token"]))
        {
            throw new UnauthorizedAccessException();
        }
        var options = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 };
        using var config = JsonDocument.Parse(_config, options);
        var row = config.RootElement;
        if (row.GetProperty("version").GetInt32() != 1 || row.GetProperty("environment").GetString() != "production")
        {
            throw new InvalidDataException();
        }
        long master = row.GetProperty("master").GetInt64();
        long admin = row.GetProperty("admin_channel").GetInt64();
        bool Matches(long _channel, long _guild) => _channel > 5 && _guild > 5 && _channelGuilds.TryGetValue(_channel, out var actual) && _guild == actual;
        if (master <= 5 || !Matches(admin, _adminGuild)) { throw new UnauthorizedAccessException(); }
        long? log = null;
        if (_logging != null)
        {
            using var logging = JsonDocument.Parse(_logging, options);
            var fields = logging.RootElement;
            log = fields.GetProperty("channel_id").GetInt64();
            if (fields.EnumerateObject().Count() != 2 || fields.GetProperty("version").GetInt32() != 1 ||
                !Matches(log.Value, _adminGuild)) { throw new UnauthorizedAccessException(); }
        }
        HashSet<long> channels = [admin, log ?? admin];
        Dictionary<long, long> Read(string _name)
        {
            var pairs = row.GetProperty(_name);
            if (pairs.GetArrayLength() is < 1 or > 4) { throw new InvalidDataException(); }
            Dictionary<long, long> result = [];
            foreach (var pair in pairs.EnumerateArray())
            {
                if (pair.GetArrayLength() != 2 || !Matches(pair[1].GetInt64(), pair[0].GetInt64()) ||
                    !channels.Add(pair[1].GetInt64()) || !result.TryAdd(pair[0].GetInt64(), pair[1].GetInt64()))
                {
                    throw new UnauthorizedAccessException();
                }
            }
            return result;
        }
        var settings = new Settings(master, Read("music_channels"), Read("main_channels")) { ManagementGuild = _adminGuild };
        return new(settings.Validate(), admin, log);
    }

    internal static bool Allows(ChannelPermissions _permissions, bool _voice) =>
        _permissions.ViewChannel && (_voice ? _permissions.Connect && _permissions.Speak :
            _permissions.SendMessages && _permissions.EmbedLinks && _permissions.ReadMessageHistory);
}
