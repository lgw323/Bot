using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class CodexMaintenanceTests
{
    private sealed class Archive : ICodexArchive
    {
        internal List<CodexRow> Rows { get; } = [new(10, null, true, new string('a', 24)), new(11, null, false)];
        internal bool LostDelete { get; set; }
        internal bool Lost { get; set; }
        internal bool Verified { get; set; }
        internal int Posts { get; private set; }
        internal ulong? Reject { get; set; }
        public Task ValidateAsync(CancellationToken _token) => Task.CompletedTask;
        public Task<CodexRow[]> ReadAsync(CancellationToken _token) => Task.FromResult(Rows.ToArray());
        public Task<CodexRow[]> ReadPageAsync(ulong? _before, CancellationToken _token) =>
            Task.FromResult(Rows.OrderByDescending(_r => _r.Id).Where(_r => _before == null || _r.Id < _before).Take(100).ToArray());
        public Task<CodexRow?> LookupAsync(ulong _id, CancellationToken _token) =>
            Task.FromResult(Rows.SingleOrDefault(_r => _r.Id == _id));
        public Task<ulong?> FindAsync(string _receipt, CancellationToken _token) =>
            Task.FromResult(Rows.SingleOrDefault(_r => _r.Receipt == _receipt)?.Id);
        public Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token)
        {
            Assert.Empty(_message.Text);
            Assert.Null(_edit);
            Assert.Empty(_message.Mentions.UserIds ?? []);
            Posts++;
            Rows.Add(new(88, _message.Card.Embed.Footer!.Value.Text[^16..], false));
            if (Lost) { throw new TimeoutException(); }
            return Task.FromResult(88UL);
        }
        public Task<bool> VerifyAsync(ulong _id, CodexMessage _expected, CancellationToken _token) =>
            Task.FromResult(Verified && _id == 88 && _expected.Card.Banner == "alert-done");
        public Task<bool> RemoveAsync(CodexTarget _target, CancellationToken _token)
        {
            if (Reject == _target.Id) { return Task.FromResult(false); }
            Assert.Equal(1, Rows.RemoveAll(_r => _r.Id == _target.Id && !_r.Pinned && _r.Receipt == _target.Receipt));
            if (LostDelete) { throw new TimeoutException(); }
            return Task.FromResult(true);
        }
    }

    private readonly Archive M_Channel = new();
    private readonly DateTimeOffset M_Now = new Clock().Now;
    private CodexState M_State = new() { Version = 1, Destination = "7/55/42", Panel = new(new string('a', 24), 10) };
    private readonly CodexSnapshot M_Source;
    private string? M_Disk;

    public CodexMaintenanceTests()
    {
        M_State.Activity.Feed.Success = M_State.Activity.Forecast.Success = M_Now;
        void Add(ulong _id, CodexKind _kind, int _hours = 0, bool _pinned = false)
        {
            var key = _id.ToString();
            var at = M_Now.AddMinutes((int)_id - 40);
            var e = new CodexEvent(key, _kind, at, "", "https://x.com/OpenAI/status/1",
                _hours > 0 ? M_Now.AddHours(8) : null, Confirmed: _kind == CodexKind.Confirmed ? at : null);
            var c = new CodexCase { Current = e, Keys = [key], NextHours = _hours };
            c.Queue(CodexAction.Notify);
            c.Finish(at, _id);
            M_State.Cases.Add(c);
            M_Channel.Rows.Add(new(_id, c.History.Single().Receipt, _pinned, Completed: e.Completed));
        }
        Add(20, CodexKind.Watch);
        Add(21, CodexKind.Watch, 6);
        Add(22, CodexKind.Closed, _pinned: true);
        Add(23, CodexKind.Credits);
        Add(24, CodexKind.Closed);
        Add(25, CodexKind.Confirmed);
        M_Source = new(false, M_Now, [M_State.Cases.Last().Current]);
    }

    private Task<CodexReview> RunAsync(string _command) => CodexMaintenance.RunAsync(M_State, M_Source, M_Now, M_Channel,
        _command, () => M_Disk = JsonSerializer.Serialize(M_State, new JsonSerializerOptions { IgnoreReadOnlyProperties = true }), default);

    [Fact]
    public async Task ReconcileBeforeDeletionAndNeverRepeatAsync()
    {
        var review = await RunAsync("review-v2");
        Assert.NotNull(review.Plan);
        Assert.Equal((2, 6, 0), (review.Targets, review.Protected, review.Unknown));
        Assert.Null(M_Disk);
        string apply = "apply-v2 " + review.Plan;
        M_Channel.Lost = true;
        await Assert.ThrowsAsync<TimeoutException>(() => RunAsync(apply));
        M_State = JsonSerializer.Deserialize<CodexState>(M_Disk!)!;
        Assert.False((await RunAsync(apply)).Published);
        Assert.Equal(9, M_Channel.Rows.Count);
        M_Channel.Verified = true;
        M_Channel.Reject = 24;
        var result = await RunAsync(apply);
        Assert.Equal((1, 1, true), (result.Removed, result.Failed, result.Published));
        M_State = JsonSerializer.Deserialize<CodexState>(M_Disk!)!;
        M_Channel.Reject = null;
        Assert.Equal(1, (await RunAsync(apply)).Removed);
        Assert.Equal(0, (await RunAsync(apply)).Removed);
        Assert.Equal(1, M_Channel.Posts);
        Assert.Equal(6, M_State.Cases[1].NextHours);
        Assert.Equal([10UL, 11, 20, 21, 22, 23, 88], M_Channel.Rows.Select(_r => _r.Id));
        var entry = M_State.Cases.Last();
        Assert.Equal(88UL, entry.Message);
        Assert.Equal(2, entry.History.Count);
        entry.Queue(CodexAction.Edit);
        Assert.Equal(M_State.Repost!.Receipt, entry.Pending!.Receipt);
    }

    [Fact]
    public async Task UnknownAndChangedEvidenceStopPostingAsync()
    {
        var plan = (await RunAsync("review-v2")).Plan;
        M_Channel.Rows.Add(new(99, "aaaaaaaaaaaaaaaa", false));
        Assert.Equal(1, (await RunAsync("apply-v2 " + plan)).Unknown);
        M_Channel.Rows.RemoveAt(M_Channel.Rows.Count - 1);
        M_State.Cases[4].NextHours = 1;
        Assert.NotEqual(plan, (await RunAsync("apply-v2 " + plan)).Plan);
        M_Source.Events.Clear();
        Assert.Null((await RunAsync("review-v2")).Plan);
        Assert.Equal(0, M_Channel.Posts);
    }

    [Fact]
    public async Task AutomaticSweepPreservesReceiptsAndReservationsAsync()
    {
        var before = JsonSerializer.Serialize(M_State.Cases.Select(_c => new { _c.History, _c.NextHours }));
        Assert.Equal(1, (await RunAsync("auto-v2")).Removed);
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        Assert.DoesNotContain(M_Channel.Rows, _r => _r.Id == 24);
        Assert.Equal(before, JsonSerializer.Serialize(M_State.Cases.Select(_c => new { _c.History, _c.NextHours })));
        Assert.Equal(0, M_Channel.Posts);
    }

    private CodexCase Sent(ulong _id, CodexKind _kind, DateTimeOffset _at, DateTimeOffset? _ends = null)
    {
        var e = new CodexEvent(_id.ToString(), _kind, _at, "", null, Ends: _ends);
        var c = new CodexCase { Current = e, Keys = [e.Id] };
        c.Queue(CodexAction.Notify);
        c.Finish(_at, _id);
        M_State.Cases.Add(c);
        M_Channel.Rows.Add(new(_id, c.History.Single().Receipt, false, Completed: e.Completed));
        return c;
    }

    [Fact]
    public async Task VerifiedCompletionSupersedesRepostAndEarlierStagesAsync()
    {
        M_State.Cases.Clear();
        M_Channel.Rows.RemoveAll(_r => _r.Id > 11);
        var prior = Sent(31, CodexKind.Confirmed, M_Now.AddDays(-2));
        prior.History.Add(new(M_Now, CodexAction.Edit, prior.History.Single().Receipt, 31));
        M_State.Repost = new(new string('a', 64), prior.History.Last().Receipt, prior.Keys[0], 31, []);
        var entry = Sent(32, CodexKind.Watch, M_Now.AddHours(-9));
        foreach (var (id, action) in new[] { (33UL, CodexAction.SixHours), (34UL, CodexAction.OneHour) })
        {
            entry.Queue(action);
            entry.Finish(M_Now.AddHours(-1), id);
            M_Channel.Rows.Add(new(id, entry.History.Last().Receipt, false));
        }
        var done = entry.Current with { Kind = CodexKind.Confirmed, At = M_Now, Confirmed = M_Now };
        M_State.Apply(new(false, M_Now, [done]), M_Now);
        Assert.NotNull(entry.Pending);
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        entry.Finish(M_Now, 35);
        M_Channel.Rows.Add(new(35, entry.History.Last().Receipt, false));
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        M_Channel.Rows[^1] = M_Channel.Rows[^1] with { Completed = true };
        var next = Sent(36, CodexKind.Watch, M_Now);
        next.NextHours = 6;
        Sent(37, CodexKind.Observed, M_Now);
        Sent(38, CodexKind.Statement, M_Now);
        Assert.Equal(4, (await RunAsync("auto-v2")).Removed);
        Assert.Equal([10UL, 11, 35, 36, 37, 38], M_Channel.Rows.Select(_r => _r.Id));
        Assert.Equal(6, next.NextHours);
        Assert.Equal(0, M_Channel.Posts);
        Assert.Null(prior.Message);
        M_State.Apply(new(false, M_Now, [prior.Current with { Summary = "correction" }, done, next.Current]), M_Now);
        Assert.Null(prior.Pending);
    }

    [Fact]
    public async Task ExpiryNeedsExplicitEvidenceAndRestartResumesFailedDeletionAsync()
    {
        var expired = M_Now.AddMinutes(-1);
        Sent(30, CodexKind.Boost, M_Now.AddDays(-2), expired);
        Sent(31, CodexKind.Credits, M_Now.AddDays(-1), expired);
        Sent(32, CodexKind.BankAvailable, M_Now.AddDays(-1), expired);
        Sent(33, CodexKind.Unlock, M_Now.AddDays(-1), M_Now.AddDays(1));
        Sent(34, CodexKind.BankArriving, M_Now.AddDays(-1));
        M_Channel.Reject = 31;
        var result = await RunAsync("auto-v2");
        Assert.Equal((3, 1), (result.Removed, result.Failed));
        M_State = JsonSerializer.Deserialize<CodexState>(M_Disk!)!;
        Assert.NotNull(M_State.Cleanup.Failure);
        M_Channel.Reject = null;
        Assert.Equal(1, (await RunAsync("auto-v2")).Removed);
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        Assert.Equal(4, M_State.Cleanup.Removed);
        Assert.Contains(M_Channel.Rows, _r => _r.Id == 33);
        Assert.Contains(M_Channel.Rows, _r => _r.Id == 34);
        Assert.Contains(M_Channel.Rows, _r => _r.Id == 23);
    }

    [Fact]
    public async Task OldPageAndDisplacedReceiptsSurviveThirtyDaysAsync()
    {
        var then = M_Now.AddDays(-45);
        var entry = Sent(30, CodexKind.Closed, then);
        for (ulong id = 31; id <= 48; id++)
        {
            entry.Pending = new(CodexAction.Notify, id.ToString("x16"));
            entry.Finish(then, id);
            M_Channel.Rows.Add(new(id, entry.History.Last().Receipt, false));
        }
        for (ulong id = 100; id <= 215; id++) { M_Channel.Rows.Add(new(id, null, false)); }
        M_State.Apply(new(true, M_Now, []), M_Now);
        Assert.Equal(16, entry.History.Count);
        Assert.Equal(3, entry.Older.Count);
        Assert.Contains(entry, M_State.Cases);
        Assert.Equal(5, (await RunAsync("auto-v2")).Removed);
        M_State = JsonSerializer.Deserialize<CodexState>(M_Disk!)!;
        for (int i = 0; i < 3; i++) { Assert.Equal(5, (await RunAsync("auto-v2")).Removed); }
        Assert.Equal(20, M_State.Cleanup.Removed);
        Assert.DoesNotContain(M_Channel.Rows, _r => _r.Id is >= 30 and <= 48);
        Assert.Equal(116, M_Channel.Rows.Count(_r => _r.Id >= 100));
    }

    [Fact]
    public async Task MixedBacklogKeepsRepostAndUnresolvedReservationAsync()
    {
        M_Channel.Rows.RemoveAll(_r => _r.Id != 10);
        M_State.Cases.Clear();
        for (int i = 0; i < 3; i++)
        {
            ulong first = (ulong)(100 + i * 10);
            var entry = Sent(first, CodexKind.Watch, M_Now.AddDays(i - 5));
            if (i == 0)
            {
                entry.Queue(CodexAction.OneHour);
                entry.Finish(M_Now.AddDays(-4), first + 1);
                M_Channel.Rows.Add(new(first + 1, entry.History.Last().Receipt, false));
            }
            entry.Current = entry.Current with { Kind = i == 0 ? CodexKind.Confirmed : CodexKind.Observed };
            entry.Queue(CodexAction.Notify);
            entry.Finish(M_Now.AddDays(i - 4), first + 2);
            M_Channel.Rows.Add(new(first + 2, entry.History.Last().Receipt, false, Completed: i == 0));
        }
        var watch = Sent(150, CodexKind.Watch, M_Now.AddDays(-1));
        watch.NextHours = 6;
        watch.MissingSince = M_Now;
        watch.Current = watch.Current with { Deadline = M_Now.AddHours(2) };
        var latest = Sent(160, CodexKind.Verified, M_Now.AddHours(-1));
        M_State.Repost = new(new string('a', 64), latest.History.Last().Receipt, latest.Keys[0], 160, []);
        var result = await RunAsync("auto-v2");
        Assert.Equal((7, 3, 0, 5), (result.Targets, result.Protected, result.Unknown, result.Removed));
        Assert.Equal(2, (await RunAsync("auto-v2")).Removed);
        Assert.Equal([10UL, 150, 160], M_Channel.Rows.Select(_r => _r.Id));
        Assert.Equal(6, watch.NextHours);
        Assert.Equal(0, M_Channel.Posts);
    }

    [Fact]
    public async Task InterruptedDeleteIsReconciledWithoutReplayAsync()
    {
        M_Channel.LostDelete = true;
        await Assert.ThrowsAsync<TimeoutException>(() => RunAsync("auto-v2"));
        M_State = JsonSerializer.Deserialize<CodexState>(M_Disk!)!;
        Assert.Equal(24UL, M_State.Cleanup.Deleting!.Id);
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        Assert.Equal(1, M_State.Cleanup.Reconciled);
        Assert.Null(M_State.Cleanup.Deleting);
        Assert.Null(M_State.Cases[4].Message);
        Assert.Empty(M_State.Cases[4].Outstanding());
        Assert.Single(M_State.Cases[4].History);
    }

    [Fact]
    public async Task PendingNewResultOrStaleRepostCannotDisplaceTheLastResultAsync()
    {
        var old = Sent(30, CodexKind.Confirmed, M_Now.AddDays(-1));
        old.CompletedAt = old.Current.At;
        old.Current = old.Current with { Confirmed = M_Now.AddDays(1) };
        var latest = Sent(31, CodexKind.Confirmed, M_Now);
        latest.Pending = new(CodexAction.Edit, latest.History.Single().Receipt);
        await RunAsync("auto-v2");
        Assert.Contains(M_Channel.Rows, _r => _r.Id == 30);
        latest.Pending = null;
        Assert.Equal(2, (await RunAsync("auto-v2")).Removed);
        Assert.Contains(M_Channel.Rows, _r => _r.Id == 31);
        Assert.DoesNotContain(M_Channel.Rows, _r => _r.Id == 30);
    }

    [Fact]
    public async Task IncompleteOrUnprovenNeverDeletesAsync()
    {
        M_State.IncompleteFeed = true;
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        M_State.IncompleteFeed = false;
        M_State.Activity.Feed.Consecutive = 1;
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        M_State.Activity.Feed.Consecutive = 0;
        M_Source.Incomplete = true;
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        M_Source.Incomplete = false;
        M_Channel.Rows.RemoveAll(_r => _r.Id == 24);
        M_Channel.Rows.Add(new(24, "aaaaaaaaaaaaaaaa", false));
        M_Channel.Rows.Add(new(26, "bbbbbbbbbbbbbbbb", false));
        M_Channel.Rows.Add(new(27, null, true));
        var review = await RunAsync("auto-v2");
        Assert.Equal((0, 2), (review.Removed, review.Unknown));
        Assert.Equal(10, M_Channel.Rows.Count);
    }
}
