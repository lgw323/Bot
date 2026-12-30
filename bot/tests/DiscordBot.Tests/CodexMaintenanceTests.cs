using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class CodexMaintenanceTests
{
    private sealed class Archive : ICodexArchive
    {
        internal List<CodexRow> Rows { get; } = [new(10, null, true, new string('a', 24)), new(11, null, false)];
        internal bool Lost { get; set; }
        internal bool Verified { get; set; }
        internal int Posts { get; private set; }
        internal ulong? Reject { get; set; }
        public Task ValidateAsync(CancellationToken _token) => Task.CompletedTask;
        public Task<CodexRow[]> ReadAsync(CancellationToken _token) => Task.FromResult(Rows.ToArray());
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
            M_Channel.Rows.Add(new(_id, c.History.Single().Receipt, _pinned));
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
        var before = JsonSerializer.Serialize(M_State);
        Assert.Equal(1, (await RunAsync("auto-v2")).Removed);
        Assert.Equal(0, (await RunAsync("auto-v2")).Removed);
        Assert.DoesNotContain(M_Channel.Rows, _r => _r.Id == 24);
        Assert.Equal(before, JsonSerializer.Serialize(M_State));
        Assert.Equal(0, M_Channel.Posts);
    }
}
