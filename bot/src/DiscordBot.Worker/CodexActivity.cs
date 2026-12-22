using System.Security.Cryptography;
using System.Text;

namespace DiscordBot.Worker;

internal sealed record CodexPanelId(string Nonce, ulong? Message)
{
    internal bool Valid => Nonce.Length == 24 && Nonce.All(char.IsAsciiHexDigitLower) &&
        Message is not (0 or > long.MaxValue);
}

internal enum CodexFault { None, Http, Timeout, Limited, Format, Judgment, Interrupted, Delivery }

internal sealed class CodexProbe
{
    public DateTimeOffset? Attempt { get; set; }
    public DateTimeOffset? Success { get; set; }
    public DateTimeOffset? Failure { get; set; }
    public CodexFault Fault { get; set; }
    public int Consecutive { get; set; }

    internal bool Valid => Consecutive >= 0 && Enum.IsDefined(Fault) && Failure.HasValue == (Fault != CodexFault.None);
}

internal sealed record CodexPost(string Key, DateTimeOffset Seen, DateTimeOffset? NewAt, bool Selected);
internal sealed record CodexChange(DateTimeOffset At, CodexKind Kind, DateTimeOffset? Deadline, bool Target);

internal sealed class CodexActivity
{
    public CodexProbe Feed { get; init; } = new();
    public CodexProbe Forecast { get; init; } = new();
    public DateOnly Day { get; set; }
    public int Attempts { get; set; }
    public int Successes { get; set; }
    public bool? InFlightFeed { get; set; }
    public DateTimeOffset? Partial { get; set; }
    public DateTimeOffset? DeliveryFailure { get; set; }
    public bool DeliveryBlocked { get; set; }
    public bool EditFailed { get; set; }
    public List<CodexPost> Posts { get; set; } = [];
    public List<CodexChange> Changes { get; init; } = [];

    internal bool Valid => Feed.Valid && Forecast.Valid && Attempts is >= 0 and <= 2000 && Successes >= 0 &&
        Successes + (InFlightFeed.HasValue ? 1 : 0) <= Attempts && Posts.Count <= 2048 && Changes.Count <= 512 &&
        Posts.All(_p => _p is { Key.Length: 24 } && _p.Key.All(char.IsAsciiHexDigit)) &&
        Posts.DistinctBy(_p => _p.Key).Count() == Posts.Count && Changes.All(_c => _c != null && Enum.IsDefined(_c.Kind));

    internal static DateOnly Today(DateTimeOffset _now) => DateOnly.FromDateTime(_now.UtcDateTime.AddHours(9));
    internal DateTimeOffset? Latest => Feed.Success > Forecast.Success ? Feed.Success : Forecast.Success ?? Feed.Success;
    internal CodexProbe Probe(bool _feed) => _feed ? Feed : Forecast;

    internal void Begin(bool _feed, DateTimeOffset _now)
    {
        if (InFlightFeed.HasValue) { Fail(CodexFault.Interrupted, _now); }
        if (Latest == null || Latest < _now.AddMinutes(-4)) { Partial = _now; }
        if (Day != Today(_now)) { Day = Today(_now); Attempts = Successes = 0; }
        Attempts++;
        InFlightFeed = _feed;
        Probe(_feed).Attempt = _now;
    }

    internal void Fail(CodexFault _fault, DateTimeOffset _now)
    {
        if (InFlightFeed is not bool feed) { return; }
        var probe = Probe(feed);
        probe.Failure = Partial = _now;
        probe.Fault = _fault;
        probe.Consecutive++;
        InFlightFeed = null;
    }

    internal void Complete(CodexSnapshot _snapshot, DateTimeOffset _now)
    {
        var probe = Probe(_snapshot.Feed);
        if (_snapshot.Feed)
        {
            var posts = Posts.Where(_p => _p.Seen > _now.AddDays(-2)).ToDictionary(_p => _p.Key);
            var selected = _snapshot.Events.Select(_e => _e.Id).ToHashSet();
            if (_snapshot.Incomplete) { Partial = _now; }
            foreach (string id in _snapshot.PostIds)
            {
                string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 12));
                bool match = selected.Contains(id);
                posts[key] = posts.TryGetValue(key, out var old)
                    ? old with { Seen = _now, Selected = old.Selected || match }
                    : new(key, _now, probe.Success == null ? null : _now, match);
            }
            if (posts.Count > 2048) { Partial = _now; }
            Posts = posts.Values.OrderByDescending(_p => _p.Seen).Take(2048).ToList();
        }
        Successes++;
        probe.Success = _now;
        probe.Consecutive = 0;
        InFlightFeed = null;
    }

    internal void Record(CodexEvent _item, DateTimeOffset _now, bool _target)
    {
        Changes.RemoveAll(_c => _c.At <= _now.AddDays(-30));
        if (Changes.Count == 512)
        {
            if (Changes[0].At > _now.AddHours(-24)) { Partial = _now; }
            Changes.RemoveAt(0);
        }
        Changes.Add(new(_now, _item.Kind, _item.Deadline, _target));
    }
}
