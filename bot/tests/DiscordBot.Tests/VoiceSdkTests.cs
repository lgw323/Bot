using System.Runtime.InteropServices;
using Discord.Audio.Streams;

namespace DiscordBot.Tests;

public sealed class VoiceSdkTests
{
    [Fact]
    public void LibDave130UsesSessionRosterAndFiveArgumentProposals()
    {
        var api = typeof(Discord.LibDave.Binding.libdave);
        Assert.Equal(5, api.GetMethod("SessionProcessProposals")!.GetParameters().Length);
        Assert.Equal(3, api.GetMethod("SessionProcessWelcome")!.GetParameters().Length);
        Assert.Equal(2, typeof(Discord.LibDave.DaveSession).GetMethod("Recognize")!.GetParameters().Length);
    }

    [Fact]
    public void DaveTerminatesEveryNativeId()
    {
        foreach (ulong id in new ulong[] { ulong.MaxValue, 1, 1000000000000000001, 42 })
        {
            using var handle = Discord.LibDave.Utils.ToCString(id, out var digits);
            Assert.Equal(0, Marshal.ReadByte(handle.Pointer, digits.Length));
            Assert.Equal(id.ToString(), System.Text.Encoding.ASCII.GetString(digits));
        }
    }

    [Fact]
    public async Task SkipReturnsEveryQueueSlotAndConnectionCancellationStopsPendingWriteAsync()
    {
        using var connection = new CancellationTokenSource();
        using var playback = new CancellationTokenSource(2000);
        // Never reach preload. A real client would only be needed by the sender after six frames.
        using var output = new BufferedWriteStream(new Sink(), null!, 120, connection.Token);
        for (int repeat = 0; repeat < 4; repeat++)
        {
            for (int i = 0; i < 5; i++) { await output.WriteAsync([1], 0, 1, playback.Token); }
            await output.ClearAsync(playback.Token);
        }
        connection.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => output.WriteAsync([1], 0, 1, playback.Token));
        Assert.False(playback.IsCancellationRequested);
    }
}
