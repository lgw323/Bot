namespace DiscordBot.Tests;

public sealed class CommunityTests
{
    [Fact]
    public async Task TextEventsAsync()
    {
        using var f = new Fixture();
        var service = f.Service;
        Assert.False(await service.HandleMessageAsync(null, 1, 2, 1, "a", f.Clock.Now, false, default));
        Assert.False(await service.HandleMessageAsync(7, 1, 2, 1, "a", f.Clock.Now, true, default));
        Assert.False(await service.HandleMessageAsync(7, 1, 2, 1, "a", f.Clock.Now.AddDays(-7), false, default));
        Assert.False(await service.HandleMessageAsync(7, 1, 2, 1, "a", f.Clock.Now.AddSeconds(301), false, default));
        Assert.True(await f.MessageAsync(1, _channel: 99));
        Assert.False(await f.MessageAsync(1));
        Assert.Empty(service.GetRanking(7));
        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(_n => f.MessageAsync(2 + _n % 20)));
        Assert.Equal(20, results.Count(_v => _v));
        Assert.Equal(120, service.GetProfile(7, 1).Total);
        Assert.Equal(2, service.GetProfile(7, 1).Level);
        using var reopened = Database.OpenReadOnly(f.FileName);
        Assert.Equal(2L, reopened.Read(_db => _db.GetValue("SELECT level FROM users")));
        Assert.Equal(7, Member.GetTextXp("가각\t \u001c😀!"));
        Assert.True(await service.HandleMessageAsync(8, 1, 99, 1, "가", f.Clock.Now.AddSeconds(300), false, default));
        Assert.Equal(2, service.GetProfile(8, 1).Xp);
        var small = new Community(f.Db, f.Config with { ReceiptCapacity = 1 }, f.Clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => small.HandleMessageAsync(7, 1, 2, 33, "a", f.Clock.Now, false, default));
        f.Clock.Advance(8 * 86400);
        Assert.True(await small.HandleMessageAsync(7, 1, 2, 33, "a", f.Clock.Now, false, default));
    }

    [Fact]
    public async Task VoiceReplayAndDisconnectAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        Presence user = new(7, 1, 2, false);
        await voice.ReadyAsync("a", [user, user with { User = 4, Bot = true }], default);
        f.Clock.Advance(35);
        Assert.True(await voice.HandleAsync("a", 3, user with { Channel = 3 }, default));
        Assert.False(await voice.HandleAsync("a", 2, user with { Channel = null }, default));
        f.Clock.Advance(5);
        voice.SetDisconnected();
        f.Clock.Advance(600);
        voice.SetDisconnected();
        await voice.HandleAsync("a", 4, user with { Muted = true }, default);
        voice.SetResumed();
        f.Clock.Advance(100);
        await voice.HandleAsync("a", 5, user, default);
        f.Clock.Advance(20);
        var leave = user with { Channel = null };
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => voice.HandleAsync("a", 6, leave, default)));
        Assert.Single(results, _value => _value);
        await voice.ReadyAsync("a", [user], default);
        f.Clock.Advance(61);
        await voice.StopAsync(default);
        Assert.Equal(60, f.Service.GetProfile(7, 1).Seconds);
        Assert.Equal(5, f.Service.GetProfile(7, 1).Voice);
        Assert.Single(f.Service.GetRanking(7));
        await Assert.ThrowsAsync<InvalidOperationException>(() => voice.HandleAsync("a", 7, user, default));
    }

    [Fact]
    public async Task RebaseAndCrashAsync()
    {
        using var f = new Fixture();
        using var first = new Voice(f.Db, f.Config, f.Clock);
        await first.StartAsync(default);
        Presence user = new(7, 1, 2, false);
        await first.ReadyAsync("a", [user, user with { User = 2 }], default);
        f.Clock.Advance(59);
        await first.HandleAsync("a", 1, user, default);
        f.Clock.Advance(2);
        await first.HandleAsync("a", 2, user with { User = 2 }, default);
        first.SetDisconnected();
        f.Clock.Advance(600);
        await first.ReadyAsync("b", [user], default);
        Assert.Equal(61, f.Service.GetProfile(7, 2).Seconds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.HandleAsync("a", 3, user, default));
        f.Clock.Advance(1);
        await first.HandleAsync("b", 1, user, default);
        f.Clock.Advance(600);
        using var second = new Voice(f.Db, f.Config, f.Clock);
        await second.StartAsync(default);
        await second.StartAsync(default);
        await first.StopAsync(default);
        Assert.Equal(60, f.Service.GetProfile(7, 1).Seconds);
        await second.ReadyAsync("c", [user], default);
        f.Clock.Advance(59);
        await second.StopAsync(default);
        Assert.Equal(60, f.Service.GetProfile(7, 1).Seconds);
    }

    [Fact]
    public async Task StopKeepsFirstBoundaryAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        await voice.ReadyAsync("stream", [new(7, 1, 2, false)], default);
        f.Clock.Advance(67);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => voice.StopAsync(new CancellationToken(true)));
        f.Clock.Advance(120);
        await voice.StopAsync(default);
        Assert.Equal(67, f.Service.GetProfile(7, 1).Seconds);
    }

    [Fact]
    public async Task CancellationPreservesClaimAsync()
    {
        using var f = new Fixture();
        await f.Service.SetBirthdayAsync(42, 7, 1, (2, 28), default);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.NotifyAsync(7, (_, _, _, _token) =>
        {
            cancel.Cancel();
            return Task.FromCanceled(_token);
        }, cancel.Token));
        Assert.Equal("claimed", f.Db.Read(_db => _db.GetValue("SELECT status FROM v2_engagement_birthday")));
        var restarted = new Community(f.Db, f.Config, f.Clock);
        Assert.False(await restarted.NotifyAsync(7, (_, _, _, _) => throw new InvalidOperationException(), default));
    }

    [Fact]
    public async Task FaultFreezesExtrapolationAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        Presence user = new(7, 1, 2, false);
        await voice.ReadyAsync("a", [user], default);
        f.Clock.Advance(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            voice.HandleAsync("a", 1, user, new CancellationToken(true)));
        await voice.StopAsync(default);
        Assert.Empty(f.Service.GetRanking(7));
    }

    [Fact]
    public async Task RankingAndVisibilityAsync()
    {
        using var f = new Fixture();
        Assert.Equal(5, Commands.GetCommands().Length);
        Request request = new("랭킹", 7, "서버", new Person(1, "나"), _ => null);
        Assert.False((await GetRepliesAsync(f, request)).Last().Private);
        Assert.True((await GetRepliesAsync(f, request with { Guild = null })).Single().Private);
        for (int i = 12; i > 0; i--)
        {
            await f.MessageAsync(i, i);
        }
        const long C_Unknown = 1234567890123456789;
        await f.MessageAsync(13, C_Unknown, _text: "가각가각");
        Assert.Equal(new long[] { C_Unknown, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, f.Service.GetRanking(7).Select(_x => _x.User));
        foreach (bool hidden in new[] { false, true })
        {
            var replies = await GetRepliesAsync(f, request with { Private = hidden });
            Assert.All(replies, _reply => Assert.Equal(hidden, _reply.Private));
            string body = replies.Last().Card?.Description ?? "";
            Assert.Contains("**1위**  알 수 없는 멤버", body);
            Assert.DoesNotContain(C_Unknown.ToString(), body);
        }
        request = request with { Name = "내정보", Target = new Person(2, "상대") };
        var profile = await GetRepliesAsync(f, request);
        Assert.All(profile, _r => Assert.True(_r.Private));
        Assert.Equal("나님의 정보", profile.Last().Card?.Title);
        Assert.Equal("상대님의 정보", (await GetRepliesAsync(f, request with { Caller = new(42, "관리자") })).Last().Card?.Title);
    }

    private static async Task<List<Reply>> GetRepliesAsync(Fixture _f, Request _request)
    {
        List<Reply> replies = [];
        await _f.Commands.HandleAsync(_request, _r =>
        {
            replies.Add(_r);
            return Task.CompletedTask;
        }, default);
        return replies;
    }

    [Fact]
    public async Task BirthdayCommandsAsync()
    {
        using var f = new Fixture();
        Request request = new("생일목록", 7, "서버", new Person(2, "손님"), _ => new(1, new string('가', 30)));
        Assert.True((await GetRepliesAsync(f, request)).Single().Private);
        var set = request with { Name = "생일등록", Target = new(1, "@everyone"), Month = 2, Day = 29 };
        Assert.Contains("권한", (await GetRepliesAsync(f, set)).Single().Text);
        set = set with { Caller = new(42, "관리자") };
        Assert.Contains("올바른", (await GetRepliesAsync(f, set with { Day = 30 })).Single().Text);
        var result = await GetRepliesAsync(f, set);
        Assert.All(result, _r => Assert.True(_r.Private));
        Assert.DoesNotContain("@everyone", result.Last().Text, StringComparison.Ordinal);
        await GetRepliesAsync(f, set with { Month = 1, Day = 1 });
        Assert.Equal(1, f.Service.GetProfile(7, 1).Month);
        Assert.False((await GetRepliesAsync(f, request)).Single().Private);
        Assert.True((await GetRepliesAsync(f, request with { Private = true })).Single().Private);
        var delete = set with { Name = "생일삭제" };
        for (int i = 0; i < 2; i++)
        {
            Assert.Contains("더 이상", (await GetRepliesAsync(f, delete)).Last().Text);
        }
        Assert.DoesNotContain("더 이상", (await GetRepliesAsync(f, delete with { Target = new(3, "없음") })).Last().Text);
        await f.Db.WriteAsync(_db => _db.Execute("WITH RECURSIVE n(i) AS (VALUES(2) UNION ALL SELECT i+1 FROM n WHERE i<102) INSERT INTO users(user_id,guild_id,birth_month,birth_day) SELECT i,7,1,1 FROM n"), default);
        var pages = await GetRepliesAsync(f, request);
        Assert.True(pages.Count >= 3);
        Assert.All(pages, _r => Assert.InRange(_r.Card?.Description.Length ?? 0, 1, 3500));
        Assert.Equal(101, pages.Sum(_r => _r.Card?.Description.Split('\n').Length));
    }

    [Fact]
    public async Task CalendarAndDurableClaimAsync()
    {
        using var f = new Fixture();
        await f.Service.SetBirthdayAsync(42, 7, 1, (2, 29), default);
        int sent = 0;
        Task SendAsync(long _guild, long _channel, List<long> _users, CancellationToken _token)
        {
            Assert.Equal(7, _guild);
            Assert.Equal(88, _channel);
            Assert.Contains("<@1>", Commands.GetAnnouncements(_users).Single().Description);
            Interlocked.Increment(ref sent);
            return Task.CompletedTask;
        }
        f.Clock.Advance(-1);
        Assert.False(await f.Service.NotifyAsync(7, SendAsync, default));
        f.Clock.Advance(1);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => f.Service.NotifyAsync(7, SendAsync, default)));
        var restart = new Community(f.Db, f.Config, f.Clock);
        Assert.False(await restart.NotifyAsync(7, SendAsync, default));
        f.Clock.Now = f.Clock.Now.AddYears(1);
        Assert.False(await restart.NotifyAsync(7, SendAsync, default));
        f.Clock.Advance(86400);
        Assert.True(await restart.NotifyAsync(7, SendAsync, default));
        Assert.Equal(2, sent);
        f.Clock.Now = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await restart.SetBirthdayAsync(42, 7, 1, (1, 1), default);
        await Assert.ThrowsAsync<IOException>(() => restart.NotifyAsync(7, (_, _, _, _) => throw new IOException(), default));
        Assert.Equal("uncertain", f.Db.Read(_db => _db.GetValue("SELECT status FROM v2_engagement_birthday")));
        Assert.False(await restart.NotifyAsync(7, SendAsync, default));
    }
}
