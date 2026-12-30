using Microsoft.Data.Sqlite;

namespace DiscordBot.Tests;

public sealed partial class CodexTests
{
    [Fact]
    public async Task IntegratedSpeechWhilePausedPreservesTimeAndPlayCountAsync()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var library = new Library(f.Db);
        var state = new Playing(7, 99, 3, MusicSource.S_Tones[0], [], "paused", 1, 12, .6, Repeat.NONE, false, true, "일시정지");
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var player = new MusicPlayer(state, library, f.Log, (_, _, _, _) => throw new InvalidOperationException(),
            (_, _send, _ct) => _send(new byte[DiscordBot.Worker.MusicMix.C_Frame], _ct), (_pcm, _) =>
            {
                if (_pcm.Any(_x => _x != 0)) { heard.TrySetResult(); }
                return Task.CompletedTask;
            });
        Assert.True(player.Announce("paused", Enumerable.Repeat((byte)1, 3840).ToArray()));
        await heard.Task.WaitAsync(limit.Token);
        Assert.Equal(12, player.State.Elapsed);
        Assert.True(player.State.Paused);
        Assert.Empty(library.GetPlayCounts(7));
        player.Stop();
        await player.Completion.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task IntegratedPlaybackWhileBackupBirthdayCodexAndVoiceRunAsync()
    {
        using var f = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        f.Clock.Now = S_Start;
        using var cards = new CommunityCards(f.Clock);
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var channel = new Channel();
        var monitor = new CodexMonitor(Route(f), f.Clock, http, channel);
        var now = f.Clock.Now.ToOffset(TimeSpan.FromHours(9));
        await f.Service.SetBirthdayAsync(42, 7, 5, (now.Month, now.Day), ct);
        var initial = new Playing(7, 99, 3, MusicSource.S_Tones[0], [], "session", 0, 0, .6, Repeat.NONE, false, false, "대기");
        int frames = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _token)
        {
            while (true)
            {
                await _send(new byte[DiscordBot.Worker.MusicMix.C_Frame], _token);
                await Task.Delay(5, _token);
            }
        }
        await using var player = new MusicPlayer(initial, new Library(f.Db), f.Log,
            (_, _, _, _) => throw new TimeoutException(), PlayAsync, (_pcm, _) =>
            {
                if (Interlocked.Increment(ref frames) == 4) { started.TrySetResult(); }
                return Task.CompletedTask;
            });
        await started.Task.WaitAsync(ct);
        Assert.True(player.Announce("session", new byte[DiscordBot.Worker.MusicMix.C_Frame * 50]));
        Assert.False(player.Announce("stale", new byte[DiscordBot.Worker.MusicMix.C_Frame]));
        var birthdayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var birthday = f.Service.NotifyAsync(7, async (_guild, _room, _users, _token) =>
        {
            Assert.Equal(88, _room);
            Assert.Equal([5L], _users);
            birthdayStarted.SetResult();
            await release.Task.WaitAsync(_token);
        }, ct);
        await birthdayStarted.Task.WaitAsync(ct);
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(ct);
        await voice.ReadyAsync("s", [new(7, 3, 9, false)], ct);
        var snapshot = Task.Run(async () =>
        {
            using var source = f.Open();
            using var target = new SqliteConnection("Data Source=:memory:");
            target.Open();
            await Lab.CopySnapshotAsync(() => source.BackupDatabase(target));
            using var check = target.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", check.ExecuteScalar());
        }, ct);
        var image = cards.BirthdayAsync([new Person(5, "겨울")], ct);
        var attempts = Task.WhenAll(Enumerable.Range(1, 32).Select(_n => f.MessageAsync(_n, _n % 4 + 1)));
        await monitor.TickAsync(ct);
        Assert.Single(channel.Sent);
        Assert.False(birthday.IsCompleted);
        release.SetResult();
        Assert.True(await birthday);
        await Assert.ThrowsAsync<TimeoutException>(() => player.SearchAsync("검색", 1, ct));
        for (int i = 1; i <= 30; i++)
        {
            f.Clock.Advance(1);
            await voice.HandleAsync("s", i, new(7, 3, i % 2 == 1 ? null : 9, false), ct);
        }
        await voice.StopAsync(ct);
        await snapshot;
        Assert.All(await attempts, _ok => Assert.True(_ok));
        Assert.NotNull(await image);
        Assert.True(Volatile.Read(ref frames) > 4);
        player.Stop();
        await player.Completion.WaitAsync(ct);
        Assert.Equal("session", player.State.Session);
        Assert.False(await f.Service.NotifyAsync(7, (_, _, _, _) => throw new InvalidOperationException(), ct));
    }
}
