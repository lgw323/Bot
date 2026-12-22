using Discord;
using Discord.Audio;

namespace DiscordBot.Worker;

internal static class Audio
{
    // Native verbose output contains untrusted paths and protocol payloads. Only report managed outcomes.
    private static readonly Lazy<bool> S_Silent = new(() =>
    {
        Discord.LibDave.Dave.SetLogSink(static (_, _, _, _) => { });
        return true;
    });
    internal static void SilenceNative() => _ = S_Silent.Value;

    internal static bool CanJoin(bool _view, bool _connect, bool _speak) => _view && _connect && _speak;

    // One scoped PCM producer. Movement and a fresh join use the same stop / release boundary.
    internal static async Task TransmitAsync(IVoiceChannel _channel, Func<Stream, CancellationToken, Task> _produce,
        CancellationToken _token)
    {
        await WithClientAsync(_channel, async _client =>
        {
            using var stream = _client.CreatePCMStream(AudioApplication.Music, bitrate: 96000);
            await _produce(stream, _token);
            await stream.FlushAsync(_token);
        }, _token);
    }

    internal static async Task WithClientAsync(IVoiceChannel _channel, Func<IAudioClient, Task> _work, CancellationToken _token)
    {
        _token.ThrowIfCancellationRequested();
        SilenceNative();
        var me = await _channel.Guild.GetCurrentUserAsync(options: new RequestOptions { CancelToken = _token });
        var access = me.GetPermissions(_channel);
        if (!CanJoin(access.ViewChannel, access.Connect, access.Speak))
        {
            throw new UnauthorizedAccessException();
        }
        try
        {
            using var client = await _channel.ConnectAsync(selfDeaf: true, selfMute: false).WaitAsync(TimeSpan.FromSeconds(20), _token);
            await _work(client);
        }
        finally
        {
            await _channel.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    internal static Task ToneAsync(Stream _output, CancellationToken _token) =>
        MediaTools.PumpAsync(MediaTools.Sine(440, 1),
            (_frame, _ct) => _output.WriteAsync(_frame, 0, _frame.Length, _ct), _token);
}
