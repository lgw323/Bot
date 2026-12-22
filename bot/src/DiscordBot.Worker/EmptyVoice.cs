using System.Text.Json;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// A bot-only run never invites listeners. A foreign join cancels this run even if the user leaves immediately.
internal sealed class EmptyVoice(TestServer _site, CancellationTokenSource _abort, ulong _listener = 0)
{
    internal bool Observed { get; private set; }

    internal Task InspectAsync(string _frame)
    {
        using var doc = JsonDocument.Parse(_frame);
        var root = doc.RootElement;
        if (root.GetProperty("op").GetInt32() != 0)
        {
            return Task.CompletedTask;
        }
        var data = root.GetProperty("d");
        bool Occupied(JsonElement _state) =>
            _state.TryGetProperty("channel_id", out var channel) && channel.ValueKind == JsonValueKind.String &&
            _site.IsVoice(ulong.Parse(channel.GetString()!)) &&
            _state.GetProperty("user_id").GetString() != _site.App.ToString() && (_listener == 0 || _state.GetProperty("user_id").GetString() != _listener.ToString());
        switch (root.GetProperty("t").GetString())
        {
            case "GUILD_CREATE":
                if (data.GetProperty("id").GetString() != _site.Guild.ToString() ||
                    data.GetProperty("voice_states").EnumerateArray().Any(Occupied))
                {
                    _abort.Cancel();
                }
                else
                {
                    Observed = true;
                }
                break;
            case "VOICE_STATE_UPDATE":
                if (data.TryGetProperty("guild_id", out var guild) && guild.GetString() == _site.Guild.ToString() && Occupied(data))
                {
                    _abort.Cancel();
                }
                break;
        }
        return Task.CompletedTask;
    }

    internal bool CanPlay(SocketGuild _guild)
    {
        if (_abort.IsCancellationRequested || !Observed || _guild.Id != _site.Guild)
        {
            return false;
        }
        foreach (var id in new[] { _site.VoiceChannel, _site.MoveChannel })
        {
            if (_guild.GetVoiceChannel(id) is not { } channel || channel.GetType() != typeof(SocketVoiceChannel) ||
                channel.ConnectedUsers.Any(_u => _u.Id != _site.App && _u.Id != _listener))
            {
                return false;
            }
            var access = _guild.CurrentUser.GetPermissions(channel);
            if (!Audio.CanJoin(access.ViewChannel, access.Connect, access.Speak))
            {
                return false;
            }
        }
        return true;
    }
}
