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

// One writer and one SDK packet clock per negotiated connection, including idle speech.
internal sealed class MusicOutput(SocketGuild _guild, VoiceTrial _meter, MusicSource _source, Func<bool> _safe, TrialRun? _run = null, Gateway? _gateway = null, VoiceRecovery? _recovery = null) : IAsyncDisposable
{
    private static readonly VoiceCapacity S_Connections = new();
    private readonly VoiceRecovery M_Recovery = _recovery ?? new(TimeProvider.System);
    private bool M_HoldsSlot;
    private long M_FrameTime;
    private int M_MaxWrite;
    private int M_Transitions;
    internal event Action? Waiting;
    private IAudioClient? M_Audio;
    private AudioOutStream? M_Stream;
    private SocketVoiceChannel? M_Channel;
    private ulong? M_EmptyChannel;
    private DateTimeOffset M_LeaveAt;
    private int M_LeaveAttempts;
    private readonly SemaphoreSlim M_Owner = new(1, 1);
    private int M_Buffered;
    private long M_Before;
    internal bool Started => _meter.Packets > M_Before;
    internal event Action<string>? Joined;
    private bool Allowed(SocketVoiceChannel _channel) => _safe() && !_guild.CurrentUser.IsMuted &&
        _guild.CurrentUser.GetPermissions(_channel) is { ViewChannel: true, Connect: true, Speak: true };
    private bool Here() => M_Channel is { } channel && Allowed(channel) && _guild.CurrentUser.VoiceChannel?.Id == channel.Id &&
        M_Audio?.ConnectionState == ConnectionState.Connected && _meter.Version > 0 && _meter.Close == 0 && !_meter.Blocked;

    private VoiceFault Fault(string _code, Exception? _error = null)
    {
        var state = M_Audio?.ConnectionState.ToString() ?? "None";
        int close = _meter.Close;
        if (M_Channel is { } channel)
        {
            var actual = _guild.CurrentUser.VoiceChannel;
            if (close == 4014 || actual != null && actual.Id != channel.Id ||
                actual == null && M_Audio != null && close == 0) { _code = "voice_removed"; }
            else if (!Allowed(channel)) { _code = "voice_permission"; }
        }
        long frame = M_FrameTime == 0 ? 0 : 1 + Environment.TickCount64 - M_FrameTime;
        string facts = $"gw_{state}_{(close < 0 ? "unknown" : close)}_{_meter.Version}_{_meter.Changes - M_Transitions}_{M_Recovery.Count}_{frame}_{M_MaxWrite}";
        return new(VoiceFault.Classify(close, _meter.Blocked, _code), facts + "_" + _meter.DaveFacts, _meter.Summary(), _error) { Close = close };
    }

    private AudioOutStream Stream() => M_Stream ??= M_Audio!.CreatePCMStream(AudioApplication.Music, bitrate: 96000, bufferMillis: 120);

    private async Task DropAsync(SocketVoiceChannel? _observed = null)
    {
        var channel = _observed ?? M_Channel;
        M_Channel = null;
        _meter.Permit = null;
        try
        {
            var stream = M_Stream;
            M_Stream = null;
            stream?.Dispose();
            if (channel != null && (_guild.CurrentUser.VoiceChannel is not { } current || current.Id == channel.Id))
            { await channel.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(6)); }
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

    internal async Task LeaveEmptyAsync(MusicPlayer _player, TimeProvider _clock)
    {
        var state = _player.State;
        // Gateway 재개 후에는 새 출력기에 이전 연결이 없어도 봇이 채널에 남아 있을 수 있다.
        var actual = _guild.CurrentUser.VoiceChannel;
        var channel = actual ?? (state.Voice is long id && !_player.Halted ? _guild.GetVoiceChannel((ulong)id) : null);
        if (M_LeaveAttempts > 0 && actual == null)
        {
            Console.WriteLine("voice_empty_disconnected");
            M_LeaveAttempts = 0;
        }
        bool Empty() => _safe() && _guild.CurrentUser.VoiceChannel?.Id == actual?.Id &&
            channel != null && !channel.ConnectedUsers.Any(_u => !_u.IsBot);
        if (channel == null || !Empty())
        {
            M_EmptyChannel = null;
            M_LeaveAttempts = 0;
            return;
        }
        if (M_EmptyChannel != channel.Id)
        {
            M_EmptyChannel = channel.Id;
            M_LeaveAt = _clock.GetUtcNow().AddSeconds(2);
            M_LeaveAttempts = 0;
        }
        if (_clock.GetUtcNow() < M_LeaveAt) { return; }

        // 강제 이동과 장애 보류 시에는 재생 상태를 지우지 않는다.
        if (state.Voice == (long)channel.Id && !_player.Halted)
        {
            if (!_player.Control(state.Revision, Empty, "leave", _automatic: true)) { return; }
            state = _player.State;
            if (state.Voice != null) { return; }
        }
        if (!await M_Owner.WaitAsync(0)) { return; }
        try
        {
            if (_player.State.Revision != state.Revision || !Empty()) { return; }
            // 다음 관측에서 여전히 같은 채널에 남은 경우에만 재시도한다.
            if (actual != null)
            {
                M_LeaveAttempts++;
                M_LeaveAt = _clock.GetUtcNow().AddSeconds(M_LeaveAttempts < 3 ? 6 : 60);
                Console.WriteLine($"voice_empty_leave attempt={M_LeaveAttempts}");
            }
            await DropAsync(actual);
        }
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
            M_FrameTime = M_MaxWrite = M_Buffered = 0;
            M_Transitions = _meter.Changes;
            if (!_safe() || _state.Voice is not long id || _guild.GetVoiceChannel((ulong)id) is not { } channel) { throw Fault("voice_permission"); }
            if (M_Channel != null && !Here()) { throw Fault("voice_lost"); }
            if (M_Channel != null && M_Channel.Id != channel.Id) { throw Fault("voice_removed"); }
            if (!Here() || S_Connections.HasWaiters)
            {
                await DropAsync();
                _ct.ThrowIfCancellationRequested();
                if (!Allowed(channel)) { throw Fault("voice_permission"); }
                if (_guild.CurrentUser.VoiceChannel is { } other && other.Id != channel.Id) { throw Fault("voice_removed"); }
                if (S_Connections.Full) { Waiting?.Invoke(); }
                await S_Connections.EnterAsync(_ct);
                M_HoldsSlot = true;
                _ct.ThrowIfCancellationRequested();
                if (!Allowed(channel)) { throw Fault("voice_permission"); }
                if (_guild.CurrentUser.VoiceChannel is { } moved && moved.Id != channel.Id) { throw Fault("voice_removed"); }
                if (!M_Recovery.Admit()) { throw Fault("voice_limit"); }
                Audio.SilenceNative();
                // Late close callbacks and UDP completions belong to the old socket.
                if (_gateway != null) { _meter = new VoiceTrial(); M_Transitions = 0; }
                else { _meter.ResetVersion(); }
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
                catch (Exception error) when (!_ct.IsCancellationRequested) { throw Fault("voice_connect", error); }
                if (!Here()) { throw Fault("voice_negotiation"); }
                M_Recovery.Connected();
                _meter.Permit = Here;
                Console.WriteLine($"음성 연결 · DAVE v{_meter.Version}");
                _run?.Mark("voice.join");
                Joined?.Invoke(_state.Session!);
            }
            M_Before = _meter.Packets;
            _run?.BeginStream(_meter);
            await _source.PlayAsync(_state, _send, _ct);
            await FlushAsync(_ct);
        }
        catch (Exception error)
        {
            if (error is not VoiceFault && Here())
            {
                if (M_Stream != null) { await M_Stream.ClearAsync(CancellationToken.None); }
                throw;
            }
            var fault = error as VoiceFault ?? Fault("voice_lost", error);
            if (!_ct.IsCancellationRequested && !fault.Halt) { M_Recovery.Lost(); }
            try { await DropAsync(); }
            catch (Exception cleanup)
            {
                // Preserve the send origin and report cleanup separately without exception text.
                Console.WriteLine($"voice_cleanup_failed timeout={cleanup is TimeoutException}");
                if (!_ct.IsCancellationRequested && !fault.Halt) { throw Fault("voice_cleanup", error); }
            }
            if (!_ct.IsCancellationRequested && !fault.Halt && (_meter.Close is 4014 or 4021 or 4022 || _meter.Blocked))
            { throw Fault(fault.Code, error); }
            if (_ct.IsCancellationRequested || ReferenceEquals(error, fault)) { throw; }
            throw fault;
        }
        finally { M_Owner.Release(); }
    }
    internal async Task SpeakIdleAsync(byte[] _speech, Func<bool> _idle, CancellationToken _token)
    {
        if (!await M_Owner.WaitAsync(0, _token)) { return; }
        try
        {
            if (!Here() || !_idle()) { return; }
            var chunk = new byte[MusicMix.C_Frame];
            for (int i = 0; i < _speech.Length; i += chunk.Length)
            {
                if (!_idle() || !Here())
                {
                    if (M_Stream != null) { await M_Stream.ClearAsync(CancellationToken.None); }
                    return;
                }
                Array.Clear(chunk);
                Buffer.BlockCopy(_speech, i, chunk, 0, Math.Min(chunk.Length, _speech.Length - i));
                await WriteAsync(chunk, _token);
            }
            await FlushAsync(_token);
        }
        catch (VoiceFault fault)
        {
            if (!fault.Halt) { M_Recovery.Lost(); }
            await DropAsync();
            throw;
        }
        finally { M_Owner.Release(); }
    }

    private async Task FlushAsync(CancellationToken _ct)
    {
        if (M_Stream == null) { return; }
        try { await M_Stream.FlushAsync(_ct).WaitAsync(TimeSpan.FromSeconds(4), _ct); }
        catch (Exception error) when (!_ct.IsCancellationRequested) { throw Fault("voice_flush", error); }
    }

    private async Task WriteAsync(byte[] _data, CancellationToken _ct)
    {
        if (!Here()) { throw Fault("voice_lost"); }
        long before = Environment.TickCount64;
        try { await Stream().WriteAsync(_data, 0, _data.Length, _ct).WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (Exception error) when (!_ct.IsCancellationRequested)
        {
            throw Fault(error switch
            {
                OperationCanceledException => "voice_sdk_cancel",
                TimeoutException => "voice_write_timeout",
                _ => "voice_write"
            }, error);
        }
        M_FrameTime = Environment.TickCount64;
        M_MaxWrite = Math.Max(M_MaxWrite, (int)(M_FrameTime - before));
    }

    internal async Task SendAsync(byte[] _data, CancellationToken _ct)
    {
        if (M_Buffered == 0) { M_Before = _meter.Packets; }
        await WriteAsync(_data, _ct);
        _run?.Frame(_meter.Packets - M_Before);
        // Allow the SDK's 120 ms buffer to fill before requiring RTP evidence.
        if (++M_Buffered >= 7 && !Started)
        {
            for (int i = 0; i < 100 && Here() && !Started; i++) { await Task.Delay(10, _ct); }
            if (!Here() || !Started) { throw Fault("voice_no_rtp"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await DisconnectAsync(); }
        finally { M_Owner.Dispose(); }
    }
}
