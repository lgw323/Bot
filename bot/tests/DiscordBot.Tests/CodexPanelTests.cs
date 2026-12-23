using System.Net;
using System.Text.Json;
using Discord;

namespace DiscordBot.Tests;

public sealed partial class CodexTests
{
    private sealed class Board : ICodexPanelChannel
    {
        internal CodexPanelId? Row { get; set; }
        internal bool Deny { get; set; }
        internal bool Limited { get; set; }
        internal bool Timeout { get; set; }
        internal int Posts { get; private set; }
        internal int Edits { get; private set; }
        public Task ValidateAsync(CancellationToken _token) => Deny ? throw new UnauthorizedAccessException() : Task.CompletedTask;
        public Task<CodexPanelId?> LocateAsync(CodexPanelId? _expected, CancellationToken _token) => Task.FromResult(Row);
        public Task PinAsync(ulong _id, CancellationToken _token) => Task.CompletedTask;
        public Task<ulong> PutAsync(ulong? _id, Card _card, CancellationToken _token)
        {
            if (Limited) { throw new Discord.Net.RateLimitedException(null!); }
            var buttons = _card.Components!.Components.OfType<ActionRowComponent>().Single().Components.OfType<ButtonComponent>();
            Assert.All(buttons, _b => Assert.Equal(ButtonStyle.Link, _b.Style));
            string key = PanelStore.Generation(_card.Embed.Footer?.Text)!;
            Assert.NotNull(key);
            if (_id.HasValue) { Edits++; }
            Row = new(key, _id ?? (ulong)++Posts);
            return Timeout ? throw new TimeoutException() : Task.FromResult(Row.Message ?? throw new InvalidDataException());
        }
    }

    [Fact]
    public async Task PanelDeliveryAndIsolationAsync()
    {
        using var f = new Fixture();
        f.Clock.Now = S_Start;
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var alerts = new Channel();
        var monitor = new CodexMonitor(Route(f), f.Clock, http, alerts);
        await monitor.TickAsync(default);
        var board = new Board { Timeout = true };
        CodexPublisher Restart() => new(monitor, board, f.Clock);
        using var initial = Restart();
        board.Limited = true;
        await Assert.ThrowsAsync<Discord.Net.RateLimitedException>(() => initial.RefreshAsync(1, default));
        Assert.Null(monitor.Snapshot().Panel);
        board.Limited = false;
        await Assert.ThrowsAsync<TimeoutException>(() => initial.RefreshAsync(1, default));
        Assert.Null(monitor.Snapshot().Panel!.Message);
        var posted = board.Row;
        board.Row = null;
        board.Timeout = false;
        using var uncertain = Restart();
        await Assert.ThrowsAsync<InvalidDataException>(() => uncertain.RefreshAsync(1, default));
        board.Row = posted;
        using var publisher = Restart();
        await publisher.RefreshAsync(1, default);
        Assert.Equal(posted, monitor.Snapshot().Panel);
        await publisher.RefreshAsync(1, default);
        Assert.Equal(1, board.Edits);
        board.Deny = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => publisher.RefreshAsync(2, default));
        board.Deny = false;
        board.Timeout = true;
        await Assert.ThrowsAsync<TimeoutException>(() => publisher.RefreshAsync(2, default));
        f.Clock.Advance(65);
        await monitor.TickAsync(default);
        Assert.Equal(2, api.Paths.Count);
        Assert.Single(alerts.Sent);
        Assert.Single(monitor.Snapshot().Cases.Single().History);
        Assert.Equal(1, board.Posts);
        board.Row = null;
        board.Timeout = false;
        await publisher.RefreshAsync(2, default);
        Assert.Equal(2, board.Posts);
        Assert.NotEqual(posted!.Nonce, monitor.Snapshot().Panel!.Nonce);
        Assert.Equal(2, monitor.Snapshot().Activity.Successes);
        File.WriteAllText(Path.Combine(f.Root.FullName, "codex-alerts.json"), "{");
        await Assert.ThrowsAnyAsync<JsonException>(() => monitor.TickAsync(default));
        await publisher.RefreshAsync(3, default);
        Assert.Equal(2, board.Posts);
        Assert.Equal("{", File.ReadAllText(Path.Combine(f.Root.FullName, "codex-alerts.json")));
    }

    [Fact]
    public async Task StatisticsRestartAndFailuresAsync()
    {
        using var f = new Fixture();
        f.Clock.Now = S_Start;
        using var api = new Api(f.Clock);
        using var http = new HttpClient(api);
        var channel = new Channel();
        CodexMonitor Restart() => new(Route(f), f.Clock, http, channel);
        await Restart().TickAsync(default);
        f.Clock.Advance(65);
        api.Override = "{";
        await Assert.ThrowsAnyAsync<JsonException>(() => Restart().TickAsync(default));
        var state = Restart().Snapshot();
        Assert.Equal(CodexFault.Format, state.Activity.Feed.Fault);
        Assert.Equal(1, state.Activity.Successes);
        Assert.Equal("일부 API 조회 실패", CodexPanel.Status(state, f.Clock.Now));
        Assert.Contains("리셋 예고", CodexPanel.Build(state, "test", f.Clock.Now).Embed.Description);
        f.Clock.Advance(65);
        api.Status = HttpStatusCode.TooManyRequests;
        await Assert.ThrowsAsync<HttpRequestException>(() => Restart().TickAsync(default));
        state = Restart().Snapshot();
        Assert.Equal(3, state.Activity.Attempts);
        Assert.Contains("재시도", CodexPanel.Status(state, f.Clock.Now));
        Assert.Equal(S_Start, state.Activity.Forecast.Success);
        Assert.Equal(f.Clock.Now, state.Activity.Forecast.Attempt);
        Assert.Single(state.Activity.Changes);
    }

    [Fact]
    public void PostBaselineAndCalendar()
    {
        var now = DateTimeOffset.Parse("2026-12-31T14:59:30Z");
        var a = new CodexActivity();
        var snapshot = new CodexSnapshot(true, now, []);
        snapshot.PostIds.Add("previous");
        a.Begin(true, now);
        a.Complete(snapshot, now);
        Assert.Null(Assert.Single(a.Posts).NewAt);
        now = now.AddSeconds(65);
        snapshot.PostIds.UnionWith(["new", "new", "other"]);
        snapshot.Events.Add(new("new", CodexKind.Boost, now, "2x", null));
        a.Begin(true, now);
        a.Complete(snapshot, now);
        Assert.Equal(new DateOnly(2027, 1, 1), a.Day);
        Assert.Equal(1, a.Attempts);
        a = JsonSerializer.Deserialize<CodexActivity>(JsonSerializer.Serialize(a))!;
        a.Begin(true, now.AddSeconds(130));
        a.Complete(snapshot, now.AddSeconds(130));
        Assert.Equal(3, a.Posts.Count);
        Assert.Equal(2, a.Posts.Count(_p => _p.NewAt == now));
        Assert.Single(a.Posts, _p => _p.Selected);
        Assert.DoesNotContain("previous", JsonSerializer.Serialize(a));
        a.Begin(true, now.AddSeconds(260));
        a.Fail(CodexFault.Timeout, now.AddSeconds(272));
        Assert.Equal(2, a.Successes);
        Assert.Equal(3, a.Attempts);
    }

    [Fact]
    public void CurrentReminderAndPastReceiptRemainSeparate()
    {
        var state = Empty();
        state.Activity.Feed.Success = state.Activity.Forecast.Success = S_Start;
        var older = new CodexCase { Current = new("past", CodexKind.Boost, S_Start.AddHours(-4), "", null), Keys = ["past"] };
        older.History.Add(new(S_Start.AddHours(-4), CodexAction.Notify, "past", 1));
        older.History.Add(new(S_Start.AddHours(-3), CodexAction.Edit, "edit", 1));
        older.History.Add(new(S_Start.AddHours(-2), CodexAction.Notify, "unknown", null));
        var watch = new CodexCase { Current = Watch(), Keys = ["event"] };
        watch.Queue(CodexAction.Notify);
        watch.Finish(S_Start, 2);
        watch.Schedule(S_Start);
        state.Cases.AddRange([older, watch]);
        Card Build() => CodexPanel.Build(state, new string('a', 24), S_Start);
        var view = Build();
        Assert.Contains("최초 발송", view.Embed.Description);
        var buttons = view.Components!.Components.OfType<ActionRowComponent>().SelectMany(_r => _r.Components).OfType<ButtonComponent>().ToArray();
        Assert.All(buttons, _b => Assert.Equal(ButtonStyle.Link, _b.Style));
        Assert.Contains(buttons, _b => _b.Url == CodexMessage.C_Usage);
        Assert.Contains(buttons, _b => _b.Url == CodexSource.C_Site);
        var past = view.Embed.Fields.Single(_f => _f.Name == "이전 이벤트 · 마지막 발송").Value;
        Assert.Contains("한도 확대", past);
        Assert.Contains(S_Start.AddHours(-4).ToUnixTimeSeconds().ToString(), past);
        Assert.DoesNotContain(S_Start.AddHours(-3).ToUnixTimeSeconds().ToString(), past);
        Assert.DoesNotContain(S_Start.ToUnixTimeSeconds().ToString(), past);
        watch.Queue(CodexAction.SixHours);
        watch.Finish(S_Start, 3);
        watch.NextHours = 1;
        Assert.Contains("6시간 전 발송", Build().Embed.Description);
        watch.Current = watch.Current with { Deadline = S_Start.AddHours(4) };
        Assert.DoesNotContain("6시간 전 발송", Build().Embed.Description);
        state.Activity.DeliveryBlocked = true;
        Assert.Contains("정상 감시 중", Build().Embed.Description);
        Assert.Contains("알림 전달 실패", Build().Embed.Description);
        state.Activity.Feed.Consecutive = 3;
        Assert.Contains("감시 장애", Build().Embed.Description);
        Assert.DoesNotContain("예고가 없습니다", Build().Embed.Description);
    }

    [Fact]
    public void BoundedPrivateProjection()
    {
        var state = Empty();
        Assert.Contains("대기", CodexPanel.Status(state, S_Start));
        var snapshot = new CodexSnapshot(false, S_Start, [Watch() with { Summary = "@everyone /private/token", Deadline = null }]);
        state.Apply(snapshot, S_Start);
        var card = CodexPanel.Build(state, "test", S_Start);
        Assert.Contains("기한 미정", card.Embed.Description);
        Assert.DoesNotContain("100%", card.Embed.Fields[1].Value);
        state.Activity.Feed.Success = state.Activity.Forecast.Success = S_Start;
        Assert.Contains("미확인", CodexPanel.Status(state, S_Start.AddMinutes(6)));
        for (int i = 0; i < 30; i++)
        {
            var item = Watch() with { Id = i.ToString(), Summary = "@everyone", Url = null, Separate = true };
            state.Apply(new(true, S_Start, [item]), S_Start);
        }
        state.Activity.Feed.Consecutive = 3;
        Assert.Contains("장애", CodexPanel.Status(state, S_Start));
        foreach (bool storage in new[] { true, false })
        {
            var view = CodexPanel.Build(state, new string('a', 24), S_Start, _storage: storage);
            Assert.True(view.Embed.Length <= 6000);
            Assert.True(view.Embed.Fields.Length <= 25);
            Assert.All(view.Embed.Fields, _f => Assert.True(_f.Value.Length <= 1024));
            Assert.DoesNotContain("@everyone", view.Embed.Description + string.Join("", view.Embed.Fields.Select(_f => _f.Value)));
            Assert.True(view.Components!.Components.Count <= 5);
        }
    }
}
