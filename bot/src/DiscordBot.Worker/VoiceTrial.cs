using Discord;
using Discord.Audio;
using Discord.Net.Udp;
using Discord.WebSocket;
using System.Diagnostics;
using System.Text.Json;

namespace DiscordBot.Worker;

// Count successful local RTP sends only. Never retain keys, packets or voice payloads.
internal sealed class MeteredUdp(IUdpSocket _inner, VoiceTrial _trial) : IUdpSocket
{
    public event Func<byte[], int, int, Task> ReceivedDatagram
    {
        add => _inner.ReceivedDatagram += value;
        remove => _inner.ReceivedDatagram -= value;
    }
    public ushort Port => _inner.Port;
    public void SetCancelToken(CancellationToken _token) => _inner.SetCancelToken(_token);
    public void SetDestination(string _host, int _port) => _inner.SetDestination(_host, _port);
    public Task StartAsync() => _inner.StartAsync();
    public Task StopAsync() => _inner.StopAsync();
    public void Dispose() => _inner.Dispose();

    public async Task SendAsync(byte[] _data, int _index, int _count)
    {
        bool audio = _count > 12 && (_data[_index] & 0xc0) == 0x80 && (_data[_index + 1] & 0x7f) == 120;
        if (audio && _trial.Permit?.Invoke() != true)
        {
            throw new UnauthorizedAccessException();
        }
        await _inner.SendAsync(_data, _index, _count);
        if (audio)
        {
            _trial.Sent();
        }
    }
}

internal sealed class VoiceTrial
{
    private long M_Packets;
    private int M_Version;
    private int M_Changes;
    internal Func<bool>? Permit { get; set; }
    internal long Packets => Interlocked.Read(ref M_Packets);
    internal void ResetVersion() => Volatile.Write(ref M_Version, 0);
    internal int Version => Volatile.Read(ref M_Version);
    internal int Changes => Volatile.Read(ref M_Changes);
    internal Action? OnPacket { get; set; }
    internal void Sent() { Interlocked.Increment(ref M_Packets); OnPacket?.Invoke(); }

    internal void Observe(string _json)
    {
        try
        {
            using var doc = JsonDocument.Parse(_json);
            var frame = doc.RootElement;
            int op = frame.GetProperty("op").GetInt32();
            if (op == 4)
            {
                Volatile.Write(ref M_Version, frame.GetProperty("d").TryGetProperty("dave_protocol_version", out var version)
                    && version.TryGetInt32(out int n) ? n : 0);
            }
            if (op == 9)
            {
                Volatile.Write(ref M_Version, 0);
                Interlocked.Increment(ref M_Resumes);
            }
            if (op == 22)
            {
                Interlocked.Increment(ref M_Changes);
            }
            if (op is 9 or 11 or 13 or 21 or 22 or 24)
            {
                Console.WriteLine($"Voice Gateway op={op}");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // Diagnostics must never interfere with SDK frame delivery.
            Volatile.Write(ref M_Version, 0);
        }
    }

    // A resumed WebSocket does not prove the state of the SDK's native DAVE encryptor.
    // Never retain a PCM stream across the interruption. Require fresh op 4 before sending.
    private int M_Resumes;
    internal int Resumes => Volatile.Read(ref M_Resumes);

    internal async Task ResumeAsync(SocketGuild _guild, TestServer _site, Func<bool> _safe,
        Func<Task> _interrupt, CancellationToken _token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        var channel = _guild.GetVoiceChannel(_site.VoiceChannel);
        bool Here() => !ct.IsCancellationRequested && _safe() && _guild.CurrentUser.VoiceChannel?.Id == channel.Id;
        bool resumed = false;
        foreach (bool retry in new[] { false, true })
        {
            if (!_safe() || _guild.CurrentUser.VoiceChannel != null)
            {
                throw new UnauthorizedAccessException();
            }
            Volatile.Write(ref M_Version, 0);
            try
            {
                await Audio.WithClientAsync(channel, async _audio =>
                {
                    if (!Here() || Version <= 0)
                    {
                        throw new InvalidDataException("voice handshake");
                    }
                    Console.WriteLine($"음성 A 접속 · DAVE v{Version}");
                    if (!retry)
                    {
                        int before = Resumes;
                        Volatile.Write(ref M_Version, 0);
                        await _interrupt().WaitAsync(ct);
                        for (int i = 0; i < 200 && Here(); i++)
                        {
                            if (Resumes > before && _audio.ConnectionState == ConnectionState.Connected)
                            {
                                resumed = true;
                                break;
                            }
                            await Task.Delay(100, ct);
                        }
                        Console.WriteLine(resumed ? "음성 소켓 재개 확인" : "음성 소켓 재개 미확인");
                        return;
                    }
                    long start = Packets;
                    Permit = () => Here() && Version > 0 && _audio.ConnectionState == ConnectionState.Connected;
                    using var output = _audio.CreatePCMStream(AudioApplication.Music, bitrate: 96000, bufferMillis: 200);
                    await Audio.ToneAsync(output, ct);
                    await output.FlushAsync(ct);
                    await Task.Delay(1200, ct);
                    if (!Permit() || Packets <= start)
                    {
                        throw new InvalidDataException("send");
                    }
                    Console.WriteLine($"새 협상 이후 로컬 RTP 송신 {Packets - start}");
                }, ct);
            }
            finally
            {
                Permit = null;
            }
            await Task.Delay(2500, ct);
            if (_guild.CurrentUser.VoiceChannel != null)
            {
                throw new InvalidDataException("leave");
            }
            Console.WriteLine("음성 A 퇴장 확인");
        }
        if (!resumed)
        {
            throw new InvalidDataException("resume");
        }
    }

    internal async Task RunAsync(DiscordSocketClient _client, TestServer _site, Gateway _gateway, CancellationToken _token)
    {
        await ExerciseAsync(_client, _site, _site.Rounds, () => _gateway.Live && _site.Safe(_client), _token);
    }

    internal async Task ExerciseAsync(DiscordSocketClient _client, TestServer _site, int _rounds,
        Func<bool> _allowed, CancellationToken _token)
    {
        bool Safe() => !_token.IsCancellationRequested && _allowed();
        var guild = _client.GetGuild(_site.Guild);
        for (int round = 1; round <= _rounds; round++)
        {
            foreach (var id in new[] { _site.VoiceChannel, _site.MoveChannel })
            {
                _token.ThrowIfCancellationRequested();
                if (!Safe())
                {
                    throw new UnauthorizedAccessException();
                }
                var channel = guild.GetVoiceChannel(id);
                var label = id == _site.VoiceChannel ? "A" : "B";
                Volatile.Write(ref M_Version, 0);
                long before = Packets;
                bool Here() => Safe() && guild.CurrentUser.VoiceChannel?.Id == id && Version > 0;
                Permit = Here;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(48));
                    var ct = deadline.Token;
                    await Audio.WithClientAsync(channel, async _audio =>
                    {
                        Console.WriteLine($"음성 {label} 접속 · DAVE v{Version}");
                        if (!Here())
                        {
                            throw new InvalidDataException("DAVE or channel");
                        }
                        using var output = _audio.CreatePCMStream(AudioApplication.Music, bitrate: 96000, bufferMillis: 200);
                        for (int i = 0; i < 3; i++)
                        {
                            if (!Here() || _audio.ConnectionState != ConnectionState.Connected)
                            {
                                throw new InvalidOperationException("voice state");
                            }
                            await Audio.ToneAsync(output, ct);
                            await output.FlushAsync(ct);
                            await Task.Delay(3000, ct);
                        }
                        Console.WriteLine($"음성 {label} 로컬 RTP 송신 {Packets - before} · 전환 이벤트 누계 {Changes} · 청취 별도 확인");
                        if (Packets == before || !Here())
                        {
                            throw new InvalidDataException("voice delivery");
                        }
                        if (id == _site.VoiceChannel)
                        {
                            // Send our own Voice State Update without moving any other member.
                            await guild.GetVoiceChannel(_site.MoveChannel).ConnectAsync(selfDeaf: true, selfMute: false,
                                external: true, disconnect: false).WaitAsync(TimeSpan.FromSeconds(8), ct);
                            for (int i = 0; i < 80 && Safe() && guild.CurrentUser.VoiceChannel?.Id != _site.MoveChannel; i++)
                            {
                                await Task.Delay(100, ct);
                            }
                            if (!Safe() || guild.CurrentUser.VoiceChannel?.Id != _site.MoveChannel)
                            {
                                throw new InvalidDataException("move");
                            }
                            Console.WriteLine("음성 A → B 상태 확인 · 퇴장 후 B에서 새 연결");
                        }
                    }, ct);
                }
                finally
                {
                    Permit = null;
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"음성 {round}/{_rounds} {label} · RSS {process.WorkingSet64} · 핸들 {process.HandleCount} · GC2 {GC.CollectionCount(2)}");
                }
                await Task.Delay(2500, _token);
            }
        }
    }
}
