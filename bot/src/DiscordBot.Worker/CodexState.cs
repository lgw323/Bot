using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace DiscordBot.Worker;

internal enum CodexAction { Notify, Change, SixHours, OneHour, Edit }

internal sealed record CodexDelivery(CodexAction Action, string Receipt, bool Attempted = false);

internal sealed record CodexReceipt(DateTimeOffset At, CodexAction Action, string Receipt, ulong? Message);

internal sealed class CodexCase
{
    public required CodexEvent Current { get; set; }
    public required List<string> Keys { get; init; }
    public DateTimeOffset? Announced { get; set; }
    public DateTimeOffset? FirstAnnounced { get; set; }
    public DateTimeOffset? PreviousDeadline { get; set; }

    // The embed-only Worker must never PATCH a V2 notification. Keep its edit slot empty
    // while sharing the original history, attempted sends and reminder schedule.
    [JsonPropertyName("Message")]
    public ulong? LegacyMessage { get; set; }
    public ulong? ComponentMessage { get; set; }
    [JsonIgnore]
    public ulong? Message
    {
        get => ComponentMessage ?? LegacyMessage;
        set { LegacyMessage = null; ComponentMessage = value; }
    }
    [JsonPropertyName("Pending")]
    public CodexDelivery? Delivery { get; set; }
    public CodexDelivery? ComponentEdit { get; set; }
    [JsonIgnore]
    public CodexDelivery? Pending
    {
        get => ComponentEdit ?? Delivery;
        set
        {
            if (value?.Action == CodexAction.Edit && Message is { } id)
            {
                Message = id;
                ComponentEdit = value;
                Delivery = null;
            }
            else { Delivery = value; ComponentEdit = null; }
        }
    }
    public DateTimeOffset? MissingSince { get; set; }
    public int NextHours { get; set; }

    public List<CodexReceipt> History { get; init; } = [];

    internal void Finish(DateTimeOffset _now, ulong? _message)
    {
        Message = _message;
        History.Add(new(_now, Pending!.Action, Pending.Receipt, _message));
        if (History.Count > 16) { History.RemoveAt(0); }
        Pending = null;
    }

    internal void Queue(CodexAction _action)
    {
        if (_action == CodexAction.Edit && Message == null)
        {
            if (Pending == null) { return; }
            _action = Pending.Action;
        }
        Pending = new(_action, _action == CodexAction.Edit && History.LastOrDefault() is { } previous
            ? previous.Receipt : Receipt(_action));
    }

    // The panel matches reminders against the same deadline-specific key used for delivery.
    internal string Receipt(CodexAction _action)
    {
        string stage = Current.Result ? "result" : Current.Kind.ToString();
        string key = FormattableString.Invariant($"{Keys[0]}:{stage}:{_action}:{Current.Deadline?.UtcTicks}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 8));
    }

    internal void Schedule(DateTimeOffset _now)
    {
        NextHours = Current.Deadline > _now.AddHours(6) ? 6 : Current.Deadline > _now.AddHours(1) ? 1 : 0;
    }
}

internal sealed class CodexState
{
    public required int Version { get; init; }
    public required string Destination { get; init; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset NextPoll { get; set; }
    public bool FeedNext { get; set; }
    public DateTimeOffset? ForecastAt { get; set; }
    public DateTimeOffset? FeedAt { get; set; }
    public CodexActivity Activity { get; init; } = new();
    public CodexRepost? Repost { get; set; }
    public CodexPanelId? Panel { get; set; }
    public List<CodexCase> Cases { get; init; } = [];

    private CodexCase? Find(CodexEvent _item)
    {
        bool Related(CodexEvent _other) => _other.Kind == _item.Kind ||
            _other.Reset && _item.Reset || _other.Bank && _item.Bank;
        var exact = Cases.Find(_case => Related(_case.Current) && _case.Keys.Contains(_item.Id));
        if (exact != null || _item.Separate) { return exact; }
        // Different publications can describe the same observation. Time proximity alone is ambiguous.
        return Cases.LastOrDefault(_case =>
        {
            var other = _case.Current;
            if (other.Separate || !Related(other)) { return false; }
            if (other.Url != null && other.Url == _item.Url && other.Url.Contains("/status/", StringComparison.Ordinal))
            {
                return true;
            }
            if (!_item.Result || !other.Result) { return false; }
            var observation = other.Observed ?? (other.Kind == CodexKind.Observed ? other.At : (DateTimeOffset?)null);
            var incoming = _item.Observed ?? (_item.Kind == CodexKind.Observed ? _item.At : (DateTimeOffset?)null);
            return observation != null && observation == incoming ||
                other.Confirmed != null && other.Confirmed == _item.Confirmed;
        });
    }

    internal void Apply(CodexSnapshot _data, DateTimeOffset _now)
    {
        Started ??= _now;
        var last = _data.Feed ? FeedAt : ForecastAt;
        if (_data.Updated < last) { throw new InvalidDataException(); }
        if (_data.Feed) { FeedAt = _data.Updated; }
        else { ForecastAt = _data.Updated; }
        Cases.RemoveAll(_case => _case.Current.Latest < _now.AddDays(-30) && !(_case.Current.Deadline > _now));
        foreach (var item in _data.Events)
        {
            if (item.Deadline > _now.AddDays(30)) { throw new InvalidDataException(); }
            if (item.Latest < _now.AddDays(-30) && !(item.Deadline > _now)) { continue; }
            var entry = Find(item);
            bool newSinceStart = last != null || item.Latest > Started;
            bool active = item.Kind == CodexKind.Watch && (item.Deadline == null || item.Deadline > _now);
            bool recent = item.Latest >= _now.AddHours(-24);
            if (entry == null)
            {
                if (Cases.Count >= 512) { throw new InvalidDataException(); }
                entry = new() { Current = item, Keys = [item.Id] };
                Cases.Add(entry);
                if (active) { entry.Announced = item.At; }
                if ((active && (item.Deadline != null || newSinceStart && recent)) ||
                    (newSinceStart && recent && item.Kind is not (CodexKind.Watch or CodexKind.Closed)))
                {
                    Activity.Record(item, _now, true);
                    entry.Queue(CodexAction.Notify);
                    entry.Schedule(_now);
                }
                continue;
            }
            var old = entry.Current;
            if (old.Kind == CodexKind.Watch && item.Kind == CodexKind.Watch && old.Deadline != null && item.Deadline == null)
            {
                continue;
            }
            if (old == item || old.Kind == CodexKind.Closed && item.Kind == CodexKind.Watch && !active ||
                old.Result && (!item.Result || item.Kind == CodexKind.Statement && old.Kind != CodexKind.Statement) ||
                old.Bank && item.Bank && item.Kind < old.Kind ||
                old.Kind == CodexKind.Confirmed && item.Kind != CodexKind.Confirmed ||
                _data.Feed && old.Result && item.Result && ((old.Kind == item.Kind && old.Latest == item.Latest) || item.Kind == CodexKind.Verified) ||
                item.Latest < old.Latest && !item.Result) { continue; }
            if (!entry.Keys.Contains(item.Id))
            {
                // Preserve the original delivery key while rotating the oldest alias.
                if (entry.Keys.Count == 16) { entry.Keys.RemoveAt(1); }
                entry.Keys.Add(item.Id);
            }
            if (old.Id != item.Id && old.Kind == item.Kind && old.Summary == item.Summary &&
                old.Deadline == item.Deadline && old.Latest >= item.Latest && entry.Keys.Contains(old.Id)) { continue; }
            entry.Current = item;
            if (old.Kind == CodexKind.Statement && item.Kind == CodexKind.Observed)
            {
                entry.Current = item with { Kind = CodexKind.Confirmed, Confirmed = old.Confirmed, Url = old.Url };
            }
            else if (item.Kind == CodexKind.Confirmed && item.Observed == null && old.Observed != null)
            {
                entry.Current = item with { Observed = old.Observed };
            }
            bool changed = old.Kind != item.Kind || old.Deadline != item.Deadline;
            if (changed)
            {
                entry.Schedule(_now);
                Activity.Record(entry.Current, _now, false);
            }
            if (item.Kind == CodexKind.Closed || item.Kind == CodexKind.Watch && !active)
            {
                entry.Pending = null;
                if (entry.Message != null) { entry.Queue(CodexAction.Edit); }
            }
            else if (changed && item.Reset && entry.Message != null && Repost?.Message == entry.Message)
            {
                entry.Queue(CodexAction.Edit);
            }
            else if (active && changed)
            {
                entry.FirstAnnounced ??= entry.Announced ?? item.At;
                entry.PreviousDeadline = old.Deadline;
                entry.Announced = item.At;
                entry.Queue(entry.Message == null ? CodexAction.Notify : CodexAction.Change);
            }
            else if (item.Kind == CodexKind.BankArriving && entry.Message != null && changed)
            {
                entry.Queue(CodexAction.Edit);
            }
            else if (recent && changed && (newSinceStart || entry.Message != null) &&
                (item.Result && !old.Result || item.Bank || !item.Reset || item.Kind == CodexKind.Pending))
            {
                entry.Queue(CodexAction.Notify);
            }
            else if (entry.Pending == null && (old.Summary != item.Summary || changed ||
                old.Url != item.Url || old.Observed != entry.Current.Observed || old.Confirmed != entry.Current.Confirmed))
            {
                entry.Queue(CodexAction.Edit);
            }
        }
        if (_data.Feed) { return; }
        foreach (var entry in Cases.Where(_entry => _entry.Current.Kind == CodexKind.Watch))
        {
            var item = entry.Current;
            bool present = _data.Events.Any(_e => _e.Kind == CodexKind.Watch && entry.Keys.Contains(_e.Id) &&
                _e.Deadline == item.Deadline);
            if (present) { entry.MissingSince = null; }
            else
            {
                entry.MissingSince ??= _data.Updated;
                // Suppress delivery without discarding the schedule on an incomplete or repeated publication.
                if (!(item.Deadline <= _now) && (entry.MissingSince >= _data.Updated || _data.Events.Count != 0)) { continue; }
            }
            if (!present || item.Deadline <= _now)
            {
                entry.Current = item with { Kind = CodexKind.Closed, Deadline = null };
                Activity.Record(entry.Current, _now, false);
                entry.NextHours = 0;
                entry.Pending = null;
                if (entry.Message != null) { entry.Queue(CodexAction.Edit); }
                continue;
            }
            if (item.Deadline == null || entry.NextHours == 0 || item.Deadline > _now.AddHours(entry.NextHours)) { continue; }
            if (entry.Pending == null || entry.Pending.Action is CodexAction.Edit or CodexAction.SixHours)
            {
                entry.Queue(item.Deadline <= _now.AddHours(1) ? CodexAction.OneHour : CodexAction.SixHours);
            }
            entry.Schedule(_now);
        }
    }
}
