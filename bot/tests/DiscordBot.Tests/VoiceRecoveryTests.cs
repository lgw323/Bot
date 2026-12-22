namespace DiscordBot.Tests;

public sealed class VoiceRecoveryTests
{
    [Fact]
    public async Task PartialStereoFrameIsPaddedOnceAfterTheAwaitedWriteAsync()
    {
        var args = new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "aevalsrc=0.5:s=48000",
            "-af", "atrim=end_sample=961", "-ac", "2", "-f", "s16le", "pipe:1" };
        var expected = await MediaTools.RunAsync("ffmpeg", args, 5, 8000, default);
        Assert.Equal(3844, expected.Length);
        List<byte> actual = [];
        await MediaTools.PumpAsync(args, async (_bytes, _ct) =>
        {
            Assert.Equal(3840, _bytes.Length);
            var pending = _bytes.ToArray();
            await Task.Delay(30, _ct);
            Assert.Equal(pending, _bytes);
            actual.AddRange(_bytes);
        }, default);
        Assert.Equal(7680, actual.Count);
        Assert.Equal(expected, actual.Take(3844));
        Assert.All(actual.Skip(3844), _value => Assert.Equal(0, _value));
    }

    [Fact]
    public void RollingBudgetSurvivesTrackChangesAndExpiresIndividually()
    {
        var time = new Clock();
        var guild = new VoiceRecovery(time);
        Assert.True(guild.Admit());
        guild.Lost();
        Assert.True(guild.Admit());
        time.Advance(50);
        guild.Lost();
        Assert.True(guild.Admit());
        guild.Lost();
        Assert.False(guild.Admit());
        Assert.True(new VoiceRecovery(time).Admit());
        time.Advance(249);
        Assert.False(guild.Admit());
        time.Advance(1);
        Assert.True(guild.Admit());
        Assert.Equal(2, guild.Count);
    }

    [Fact]
    public async Task VoiceFailureRetainsCachedMediaAndRecordsOnlyMeasurementsAsync()
    {
        using var f = new Fixture();
        using var cache = new MediaCache(f.Root);
        var meter = new VoiceTrial();
        meter.Sent(65535, uint.MaxValue - 959);
        meter.Sent(0, 0);
        meter.Closed(new Discord.Net.WebSocketClosedException(4021, "private"));
        meter.InvalidWelcome();
        var fault = new VoiceFault("voice_sdk_cancel", $"gw_Connected_{meter.Close}_1_3_1_17_21", meter.Summary(),
            new OperationCanceledException("private"));
        int downloads = 0;
        Task<byte[]> Make(CancellationToken _ct) { downloads++; return Task.FromResult(new byte[] { 1 }); }
        await Assert.ThrowsAsync<VoiceFault>(() => cache.UseAsync("test", Make, (_, _) => throw fault, default));
        await cache.UseAsync("test", Make, (_, _) => Task.CompletedTask, default);
        Assert.Equal(1, downloads);
        var item = f.Log.Report(fault, Operation.Audio, Guid.NewGuid());
        new IncidentStore(f.Root, 1, 2, f.Clock).Record(item);
        var detail = Admin.Detail(new IncidentStore(f.Root, 1, 2, f.Clock).Snapshot().Single().Item);
        Assert.Contains("4021", detail);
        Assert.Contains("불연속 0", detail);
        Assert.Contains("거절 송신 1", detail);
        Assert.DoesNotContain("private", detail);
        meter.ResetVersion();
        Assert.Equal(0, meter.Close);
    }

    [Fact]
    public async Task ResumedStreamCanFailAgainOnTheSameCardAsync()
    {
        using var f = new Fixture();
        var log = f.Log;
        var store = new IncidentStore(f.Root, 1, 2, f.Clock);
        List<Incident> events = [];
        log.Changed += _item => { store.Record(_item); events.Add(_item); };
        async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            if (_state.Attempt > 1) { await _send(new byte[3840], _ct); }
            throw new VoiceFault("voice_sdk_cancel", "gw_Connected_0_1_0_1_1_21_unknown", "rtp_0_0_0_0_0_0_0_0");
        }
        await using var player = new MusicPlayer(MusicTests.S_Empty, new Library(f.Db), log,
            (_, _, _, _) => throw new InvalidOperationException(), PlayAsync, (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);
        Assert.True(await player.RequestAsync(1, 1, () => 11, _ => Task.FromResult(new[] { MusicTests.S_Song }), default));
        using var timeout = new CancellationTokenSource(3000);
        while (!player.State.Paused) { await Task.Delay(10, timeout.Token); }
        Assert.Equal(Recovery.Failed, store.Snapshot().Single().Item.State);
        Assert.Equal(2, events.Count(_i => _i.Code.EndsWith("_resumed", StringComparison.Ordinal)));
        Assert.DoesNotContain(events, _i => _i.State == Recovery.Recovered);
        Assert.Single(events.Select(_i => _i.CorrelationId).Distinct());
    }

    [Theory]
    [InlineData("voice_removed")]
    [InlineData("voice_permission")]
    [InlineData("voice_limit")]
    public async Task TerminalVoiceFailureHoldsQueueUntilExplicitResumeAsync(string _code)
    {
        using var f = new Fixture();
        int attempts = 0;
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _frame, CancellationToken _token)
        {
            if (Interlocked.Increment(ref attempts) == 1) { throw new VoiceFault(_code, "gw_None_0_0_0_2_0_0", "rtp_0_0_0_0_0_0_0_0"); }
            stop.SetResult();
            await Task.Delay(-1, _token);
        }
        await using var player = new MusicPlayer(MusicTests.S_Empty, new Library(f.Db), f.Log,
            (_, _, _, _) => throw new InvalidOperationException(), PlayAsync, (_, _) => Task.CompletedTask);
        Assert.True(await player.RequestAsync(1, 1, () => 11, _ => Task.FromResult(new[] { MusicTests.S_Song, MusicTests.S_Song }), default));
        using var timeout = new CancellationTokenSource(3000);
        while (!player.State.Paused) { await Task.Delay(5, timeout.Token); }
        Assert.Single(player.State.Queue);
        Assert.True(player.Control(player.State.Revision, () => true, "volume", .7));
        Assert.True(player.Control(player.State.Revision, () => true, "pause"));
        await stop.Task.WaitAsync(timeout.Token);
        Assert.Equal(2, attempts);
        Assert.True(player.Control(player.State.Revision, () => true, "leave"));
        Assert.Empty(player.State.Queue);
    }
}
