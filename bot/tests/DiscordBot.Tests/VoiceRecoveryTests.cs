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
        guild.Connected();
        Assert.Equal(3, guild.Attempts);
        Assert.Equal(1, guild.Successes);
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationSeparatesFailureFromCurrentAttemptAsync(bool _user)
    {
        using var f = new Fixture();
        var log = f.Log;
        var recovery = new VoiceRecovery(f.Clock);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Incident? last = null;
        log.Changed += _item => last = _item;
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _frame, CancellationToken _ct)
        {
            Assert.True(recovery.Admit());
            if (_s.Attempt == 1)
            {
                recovery.Lost();
                throw new VoiceFault("voice_lost", "gw_Disconnected_4006_1_0_0_0_0", "rtp_0_0_0_0_0_0_0_0") { Close = 4006 };
            }
            recovery.Connected();
            await _frame(new byte[3840], _ct);
            resumed.SetResult();
            await Task.Delay(-1, _ct);
        }
        var saved = MusicTests.S_Empty with { Voice = 11, Current = MusicTests.S_Song, Session = "test" };
        await using var player = new MusicPlayer(saved, new Library(f.Db), log, (_, _, _, _) => throw new InvalidOperationException(),
            PlayAsync, (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask, _recovery: recovery);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (_user) { Assert.True(player.Control(player.State.Revision, () => true, "leave")); }
        player.Stop();
        await player.Completion;
        Assert.Equal(Recovery.Cancelled, last!.State);
        Assert.Equal("voice_lost", last.Code);
        Assert.NotEqual(last.WorkId, last.Audio!.FirstWork);
        Assert.True(last.Audio.Sent);
        Assert.Equal(_user, last.Audio.User);
        Assert.Contains("재생 주기 누적 시도 1 / 재접속 성공 1", Admin.Detail(last));
        Assert.Contains(_user ? "사용자 취소" : "시스템 취소", Admin.Detail(last));
    }

    [Theory]
    [InlineData(4014)]
    [InlineData(4021)]
    [InlineData(4022)]
    public async Task VoiceCloseCannotScheduleASecondAttemptAsync(int _close)
    {
        using var f = new Fixture();
        var meter = new VoiceTrial();
        meter.Closed(new Discord.Net.WebSocketClosedException(_close, "private"));
        meter.Closed(new IOException());
        Assert.Equal(_close, meter.Close);
        var recovery = new VoiceRecovery(f.Clock);
        var log = f.Log;
        List<Incident> events = [];
        log.Changed += events.Add;
        int joins = 0;
        Task Play(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            joins++;
            throw new VoiceFault(VoiceFault.Classify(meter.Close, false, "voice_lost"),
                $"gw_Disconnected_{meter.Close}_1_97_0_0_0_{meter.DaveFacts}", meter.Summary())
            { Close = _close };
        }
        var saved = MusicTests.S_Empty with { Voice = 11, Current = MusicTests.S_Song, Queue = [MusicTests.S_Song], Session = "test", Elapsed = 17 };
        await using var player = new MusicPlayer(saved, new Library(f.Db), log, (_, _, _, _) => throw new InvalidOperationException(),
            Play, (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask, _recovery: recovery);
        using var timeout = new CancellationTokenSource(3000);
        while (!player.State.Paused) { await Task.Delay(10, timeout.Token); }
        var item = Assert.Single(events);
        Assert.Equal(Recovery.Failed, item.State);
        Assert.Equal(1, joins);
        Assert.Equal(0, item.Audio!.Attempts);
        Assert.Equal(17, player.State.Elapsed);
        Assert.Single(player.State.Queue);
        Assert.Contains("재생", player.State.Status);
        Assert.Contains(VoiceFault.Meaning(_close), Admin.Detail(item));
        Assert.Contains("자동 재접속 차단", Admin.Detail(item));
    }

    [Theory]
    [InlineData("voice_removed")]
    [InlineData("voice_permission")]
    [InlineData("voice_limit")]
    [InlineData("voice_rate_limited")]
    [InlineData("voice_terminated")]
    [InlineData("voice_dave_loop")]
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
        Assert.Equal(1, attempts);
        Assert.Single(player.State.Queue);
        Assert.True(player.Control(player.State.Revision, () => true, "volume", .7));
        Assert.True(player.Control(player.State.Revision, () => true, "pause"));
        await stop.Task.WaitAsync(timeout.Token);
        Assert.Equal(2, attempts);
        Assert.True(player.Control(player.State.Revision, () => true, "leave"));
        Assert.Empty(player.State.Queue);
    }
}
