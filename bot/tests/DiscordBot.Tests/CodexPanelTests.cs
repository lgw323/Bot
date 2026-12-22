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
        internal bool Timeout { get; set; }
        internal int Posts { get; private set; }
        internal int Edits { get; private set; }
        public Task ValidateAsync(CancellationToken _token) => Deny ? throw new UnauthorizedAccessException() : Task.CompletedTask;
        public Task<CodexPanelId?> LocateAsync(CodexPanelId? _expected, CancellationToken _token) => Task.FromResult(Row);
        public Task PinAsync(ulong _id, CancellationToken _token) => Task.CompletedTask;
        public Task<ulong> PutAsync(ulong? _id, Card _card, CancellationToken _token)
        {
            var buttons = _card.Components!.Components.OfType<ActionRowComponent>().Single().Components.OfType<ButtonComponent>();
            string key = buttons.Single(_b => _b.Style != ButtonStyle.Link).CustomId;
            if (_id.HasValue) { Edits++; }
            Row = new(key[CodexPanel.C_Prefix.Length..], _id ?? (ulong)++Posts);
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
        await Assert.ThrowsAsync<TimeoutException>(() => Restart().RefreshAsync(1, default));
        Assert.Null(monitor.Snapshot().Panel!.Message);
        var posted = board.Row;
        board.Row = null;
        board.Timeout = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => Restart().RefreshAsync(1, default));
        board.Row = posted;
        var publisher = Restart();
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
        foreach (bool detail in new[] { true, false })
        {
            var view = CodexPanel.Build(state, new string('a', 24), S_Start, detail);
            Assert.True(view.Embed.Length <= 6000);
            Assert.True(view.Embed.Fields.Length <= 25);
            Assert.All(view.Embed.Fields, _f => Assert.True(_f.Value.Length <= 1024));
            Assert.DoesNotContain("@everyone", view.Embed.Description + string.Join("", view.Embed.Fields.Select(_f => _f.Value)));
            Assert.True(view.Components!.Components.Count <= 5);
        }
    }
}
