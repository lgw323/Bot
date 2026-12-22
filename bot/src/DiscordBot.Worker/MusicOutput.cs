using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// Contention is resolved between tracks. A queued guild gets a turn before a repeat.
internal sealed class VoiceCapacity
{
    private readonly SemaphoreSlim M_Slots = new(2, 2);
    private int M_Waiters;
    internal bool Full => M_Slots.CurrentCount == 0;
    internal bool HasWaiters => Volatile.Read(ref M_Waiters) > 0;

    internal async Task EnterAsync(CancellationToken _ct)
    {
        var slot = M_Slots.WaitAsync(_ct);
        if (slot.IsCompletedSuccessfully) { return; }
        Interlocked.Increment(ref M_Waiters);
        try { await slot; }
        finally { Interlocked.Decrement(ref M_Waiters); }
    }

    internal void Release() => M_Slots.Release();
}

// One writer per guild. Keep the negotiated voice connection across tracks but never a stale PCM stream.
internal sealed class MusicOutput(SocketGuild _guild, VoiceTrial _meter, MusicSource _source, Func<bool> _safe, TrialRun? _run = null, Gateway? _gateway = null) : IAsyncDisposable
{
    private static readonly VoiceCapacity S_Connections = new();
    private bool M_HoldsSlot;
    internal event Action? Waiting;
    private IAudioClient? M_Audio;
    private AudioOutStream? M_Stream;
    private SocketVoiceChannel? M_Channel;
    private readonly SemaphoreSlim M_Owner = new(1, 1);
    private int M_Buffered;
    private long M_Before;
    internal bool Started => _meter.Packets > M_Before;
    internal event Action<string>? Joined;
    private bool Here() => _safe() && M_Channel != null && _guild.CurrentUser.VoiceChannel?.Id == M_Channel.Id &&
        M_Audio?.ConnectionState == ConnectionState.Connected && _meter.Version > 0;

    private async Task DropAsync()
    {
        var channel = M_Channel;
        M_Channel = null;
        _meter.Permit = null;
        try
        {
            if (channel != null) { await channel.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(6)); }
        }
        finally
        {
            try { M_Audio?.Dispose(); }
            finally
            {
                M_Audio = null;
                if (M_HoldsSlot) { M_HoldsSlot = false; S_Connections.Release(); }
            }
        }
    }

    internal async Task DisconnectAsync()
    {
        await M_Owner.WaitAsync();
        try { await DropAsync(); }
        finally { M_Owner.Release(); }
    }

    internal async Task ReleaseIdleAsync(Func<bool> _idle)
    {
        if (!M_HoldsSlot || !S_Connections.Full || !await M_Owner.WaitAsync(0)) { return; }
        try { if (_idle()) { await DropAsync(); } }
        finally { M_Owner.Release(); }
    }

    internal async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
    {
        await M_Owner.WaitAsync(_ct);
        try
        {
            if (!_safe() || _state.Voice is not long id || _guild.GetVoiceChannel((ulong)id) is not { } channel) { throw new UnauthorizedAccessException(); }
            if (M_Channel != null && M_Channel.Id != channel.Id) { throw new MediaFailure("other_voice_channel"); }
            if (!Here() || S_Connections.HasWaiters)
            {
                await DropAsync();
                _ct.ThrowIfCancellationRequested();
                if (!_safe() || _guild.CurrentUser.GetPermissions(channel) is not { ViewChannel: true, Connect: true, Speak: true } ||
                    _guild.CurrentUser.VoiceChannel is { } other && other.Id != channel.Id) { throw new UnauthorizedAccessException(); }
                if (S_Connections.Full) { Waiting?.Invoke(); }
                await S_Connections.EnterAsync(_ct);
                M_HoldsSlot = true;
                _ct.ThrowIfCancellationRequested();
                if (!_safe() || _guild.CurrentUser.GetPermissions(channel) is not { ViewChannel: true, Connect: true, Speak: true })
                { throw new UnauthorizedAccessException(); }
                Audio.SilenceNative();
                _meter.ResetVersion();
                M_Channel = channel;
                try
                {
                    Task<IAudioClient> JoinAsync()
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (!_safe()) { throw new UnauthorizedAccessException(); }
                        return channel.ConnectAsync(selfDeaf: true, selfMute: false);
                    }
                    M_Audio = _gateway == null ? await JoinAsync().WaitAsync(TimeSpan.FromSeconds(20), _ct)
                        : await _gateway.ConnectAsync(_meter, JoinAsync, _ct);
                }
                catch (Exception error) when (!_ct.IsCancellationRequested) { throw new MediaFailure("voice_connect", error); }
                if (!Here()) { throw new MediaFailure("voice_negotiation"); }
                _meter.Permit = Here;
                Console.WriteLine($"음성 연결 · DAVE v{_meter.Version}");
                _run?.Mark("voice.join");
                Joined?.Invoke(_state.Session!);
            }
            M_Buffered = 0;
            M_Before = _meter.Packets;
            _run?.BeginStream(_meter);
            using var output = M_Audio!.CreatePCMStream(AudioApplication.Music, bitrate: 96000, bufferMillis: 120);
            M_Stream = output;
            try
            {
                await _source.PlayAsync(_state, _send, _ct);
                await output.FlushAsync(_ct).WaitAsync(TimeSpan.FromSeconds(4), _ct);
            }
            finally { M_Stream = null; }
        }
        catch (Exception) when (!_ct.IsCancellationRequested || !Here())
        {
            await DropAsync(); throw;
        }
        finally { M_Owner.Release(); }
    }
    internal async Task SpeakIdleAsync(byte[] _speech, Func<bool> _idle, CancellationToken _token)
    {
        if (!await M_Owner.WaitAsync(0, _token)) { return; }
        try
        {
            if (!Here() || !_idle()) { return; }
            using var output = M_Audio!.CreatePCMStream(AudioApplication.Music, bitrate: 96000, bufferMillis: 120);
            var chunk = new byte[MusicMix.C_Frame];
            for (int i = 0; i < _speech.Length; i += chunk.Length)
            {
                if (!_idle() || !Here()) { return; }
                Array.Clear(chunk);
                Buffer.BlockCopy(_speech, i, chunk, 0, Math.Min(chunk.Length, _speech.Length - i));
                await output.WriteAsync(chunk, 0, chunk.Length, _token).WaitAsync(TimeSpan.FromSeconds(4), _token);
            }
            await output.FlushAsync(_token).WaitAsync(TimeSpan.FromSeconds(4), _token);
        }
        finally { M_Owner.Release(); }
    }

    internal async Task SendAsync(byte[] _data, CancellationToken _ct)
    {
        if (!Here() || M_Stream == null) { throw new MediaFailure("voice_lost"); }
        await M_Stream.WriteAsync(_data, 0, _data.Length, _ct).WaitAsync(TimeSpan.FromSeconds(4), _ct);
        _run?.Frame(_meter.Packets - M_Before);
        // Allow the SDK's 120 ms buffer to fill before requiring RTP evidence.
        if (++M_Buffered >= 7 && !Started)
        {
            for (int i = 0; i < 100 && Here() && !Started; i++) { await Task.Delay(10, _ct); }
            if (!Here() || !Started) { throw new MediaFailure("voice_no_rtp"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisconnectAsync(); }
        finally { M_Owner.Dispose(); }
    }
}
