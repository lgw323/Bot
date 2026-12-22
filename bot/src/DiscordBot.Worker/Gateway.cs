using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discord.Net.WebSockets;

namespace DiscordBot.Worker;

// The public provider also creates Voice sockets. Only the main JSON gateway opts out of zlib-stream.
internal sealed class GatewaySocket : IWebSocketClient
{
    private readonly IWebSocketClient M_Socket;
    private bool M_Main;
    private int M_Incoming;
    private readonly VoiceTrial? M_Audio;
    public event Func<string, Task>? TextMessage;
    public event Func<byte[], int, int, Task>? BinaryMessage;
    public event Func<Exception, Task>? Closed;

    internal GatewaySocket(IWebSocketClient _inner, Gateway _gateway)
        : this(_inner, _gateway.ReceiveAsync, _gateway.Connecting) { }

    internal GatewaySocket(IWebSocketClient _inner, Func<string, Task> _receive, VoiceTrial? _audio)
    {
        M_Socket = _inner;
        M_Audio = _audio;
        _inner.TextMessage += async _text =>
        {
            if (M_Main)
            {
                await _receive(_text);
            }
            else
            {
                _audio?.Observe(_text);
            }
            await (TextMessage?.Invoke(_text) ?? Task.CompletedTask);
        };
        _inner.BinaryMessage += async (_bytes, _start, _size) =>
        {
            // Discord.Net awaits each handler before consuming the next frame.
            M_Incoming = !M_Main && _size >= 3 ? _bytes[_start + 2] : 0;
            try { await (BinaryMessage?.Invoke(_bytes, _start, _size) ?? Task.CompletedTask); }
            finally { M_Incoming = 0; }
        };
        _inner.Closed += _error =>
        {
            if (!M_Main) { _audio?.Closed(_error); }
            return Closed?.Invoke(_error) ?? Task.CompletedTask;
        };
    }

    public Task ConnectAsync(string _host)
    {
        M_Main = new Uri(_host).Query.TrimStart('?').Split('&').Contains("encoding=json");
        if (!M_Main) { M_Audio?.Opening(); }
        return M_Socket.ConnectAsync(M_Main ? _host.Replace("&compress=zlib-stream", "", StringComparison.Ordinal) : _host);
    }

    internal async Task InterruptAsync(bool _voice = false)
    {
        if (M_Main == _voice || Closed == null)
        {
            throw new InvalidOperationException();
        }
        // The main Gateway can resume. Voice connections are single-use.
        await M_Socket.DisconnectAsync(4000);
        await (Closed?.Invoke(new System.Net.WebSockets.WebSocketException(System.Net.WebSockets.WebSocketError.ConnectionClosedPrematurely)) ?? Task.CompletedTask);
    }

    public Task DisconnectAsync(int _closeCode = 1000) => M_Socket.DisconnectAsync(_closeCode);
    public async Task SendAsync(byte[] _data, int _index, int _count, bool _isText)
    {
        bool invalid = false;
        if (!M_Main && !_isText && _count > 0 && _data[_index] == 26) { M_Audio?.CheckDave(26, M_Incoming); }
        if (!M_Main && _isText && M_Audio != null)
        {
            try
            {
                using var doc = JsonDocument.Parse(_data.AsMemory(_index, _count));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("op", out var op) &&
                    op.ValueKind == JsonValueKind.Number && op.TryGetInt32(out int n) && n == 31) { M_Audio.CheckDave(31, M_Incoming); invalid = true; }
            }
            catch (JsonException) { /* An unrecognised diagnostic frame must still reach the SDK transport. */ }
        }
        await M_Socket.SendAsync(_data, _index, _count, _isText);
        if (invalid) { M_Audio!.InvalidWelcome(); }
    }
    public void SetHeader(string _key, string _value) => M_Socket.SetHeader(_key, _value);
    public void SetCancelToken(CancellationToken _token) => M_Socket.SetCancelToken(_token);
    public void Dispose() => M_Socket.Dispose();
}

internal sealed class Gateway(Voice _voice, Diagnostics _log, TestServer? _site = null)
{
    internal VoiceTrial AudioProbe { get; } = new();
    // Discord.Net constructs UDP and voice WebSocket providers without a guild argument.
    // Serialize only negotiation. Each constructed transport retains its own meter.
    private readonly SemaphoreSlim M_Negotiation = new(1, 1);
    private volatile VoiceTrial? M_Connecting;
    internal VoiceTrial Connecting => M_Connecting ?? AudioProbe;
    internal async Task<T> ConnectAsync<T>(VoiceTrial _meter, Func<Task<T>> _connect, CancellationToken _ct)
    {
        await M_Negotiation.WaitAsync(_ct);
        try
        {
            M_Connecting = _meter;
            return await _connect().WaitAsync(TimeSpan.FromSeconds(20), _ct);
        }
        finally
        {
            M_Connecting = null;
            M_Negotiation.Release();
        }
    }
    internal string? Stream { get; private set; }
    internal CancellationToken Shutdown { get; set; }
    internal Func<long, long, bool?>? IsBot { get; set; }
    internal bool Live { get; private set; }
    internal long Connection { get; private set; }
    internal Func<bool>? Permit { get; set; }
    private readonly HashSet<long> M_Present = [];
    private long M_Last;
    private bool M_Incomplete;
    private bool M_Seeding;
    private Incident? M_Interruption;

    internal void Disconnect(Exception? _failure = null)
    {
        if (_failure != null && !Shutdown.IsCancellationRequested)
        {
            M_Interruption ??= _log.Report(_failure, Operation.Gateway, Guid.NewGuid(), Recovery.First);
        }
        Live = false;
        Connection++;
        if (_site?.LiveSite == true) { _site.CommandsReady = false; }
        M_Seeding = false;
        _voice.SetDisconnected();
    }

    private void Recover()
    {
        if (Live && M_Interruption != null)
        {
            _log.Transition(M_Interruption, Recovery.Recovered, 1);
            M_Interruption = null;
        }
    }

    internal async Task SeedAsync(Presence[] _members)
    {
        if (M_Seeding && !M_Incomplete && Stream is string stream)
        {
            M_Present.Clear();
            M_Present.UnionWith(_members.Select(_m => _m.User));
            await _voice.ReadyAsync(stream, _members, Shutdown);
            Live = Stream == stream && !M_Incomplete && M_Seeding;
            if (_site?.Enabled == true && Live)
            {
                Console.WriteLine("Gateway READY · 새 세션");
            }
            Recover();
            M_Seeding = false;
        }
    }

    internal async Task ReceiveAsync(string _text)
    {
        if (Shutdown.IsCancellationRequested)
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(_text);
            var root = doc.RootElement;
            if (root.GetProperty("op").GetInt32() != 0)
            {
                return;
            }
            var type = root.GetProperty("t").GetString();
            long sequence = root.GetProperty("s").GetInt64();
            var data = root.GetProperty("d");
            if (type == "READY")
            {
                string id = data.GetProperty("session_id").GetString()!;
                ArgumentException.ThrowIfNullOrWhiteSpace(id);
                string stream = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
                if (Stream != stream)
                {
                    Disconnect();
                    M_Present.Clear();
                    Stream = stream;
                    M_Incomplete = false;
                    M_Seeding = true;
                    M_Last = sequence;
                    await _voice.BeginAsync(stream, Shutdown);
                }
                return;
            }
            if (Stream == null || sequence <= M_Last || M_Incomplete)
            {
                return;
            }
            if (sequence > M_Last + 1)
            {
                M_Incomplete = true;
                Disconnect();
                _log.Report(new InvalidDataException(), Operation.Gateway, Guid.NewGuid(), Recovery.Uncertain);
                return;
            }
            M_Last = sequence;
            if (type == "RESUMED")
            {
                if (_site?.Enabled == true || _site?.LiveSite == true)
                {
                    if (M_Seeding || Permit?.Invoke() != true)
                    {
                        M_Incomplete = true;
                        Disconnect();
                        return;
                    }
                    if (_site.Enabled) { Console.WriteLine("Gateway RESUMED · 세션 재개"); }
                }
                _voice.SetResumed();
                Live = true;
                Recover();
            }
            if (type != "VOICE_STATE_UPDATE" || !data.TryGetProperty("guild_id", out var guildId))
            {
                return;
            }
            long guild = long.Parse(guildId.GetString()!);
            if (_site?.LiveSite == true && (!_site.InGuild((ulong)guild) || !_site.LiveBinding!.Settings.AwardsXp(guild) || Permit?.Invoke() != true)) { return; }
            long user = long.Parse(data.GetProperty("user_id").GetString()!);
            if (_site?.Enabled == true && (M_Seeding || (ulong)guild != _site.Guild || _site.Alias((ulong)user) == 0 || Permit?.Invoke() != true))
            {
                return;
            }
            bool Flag(JsonElement _item, string _key) => _item.TryGetProperty(_key, out var value) && value.GetBoolean();
            bool bot = data.TryGetProperty("member", out var member) && member.TryGetProperty("user", out var person)
                ? Flag(person, "bot") : IsBot?.Invoke(guild, user) ?? true;
            var channel = data.GetProperty("channel_id").GetString();
            if (_site?.Enabled == true)
            {
                user = _site.Alias((ulong)user);
                if (channel != null && _site.IsVoice(ulong.Parse(channel)) && !bot)
                {
                    M_Present.Add(user);
                }
                else if (M_Present.Remove(user))
                {
                    channel = null;
                    bot = false;
                }
                else
                {
                    return;
                }
            }
            bool muted = Flag(data, "mute") || Flag(data, "self_mute") || Flag(data, "deaf") || Flag(data, "self_deaf");
            await _voice.HandleAsync(Stream, sequence, new(guild, user, channel == null ? null : long.Parse(channel), muted, bot), Shutdown);
        }
        catch (OperationCanceledException) when (Shutdown.IsCancellationRequested)
        {
            // SDK receives the frame even when the application has stopped accepting work.
        }
        catch (Exception error)
        {
            M_Incomplete = true;
            Disconnect();
            _log.Report(error, Operation.Gateway, Guid.NewGuid(), Recovery.Uncertain);
        }
    }
}
