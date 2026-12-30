using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal enum CodexKind
{
    Watch, Closed, Pending, Statement, Observed, Confirmed, Verified,
    BankAnnounced, BankArriving, BankAvailable, Boost, Unlock, Credits
}

internal sealed record CodexEvent(string Id, CodexKind Kind, DateTimeOffset At, string Summary, string? Url,
    DateTimeOffset? Deadline = null, DateTimeOffset? Observed = null, DateTimeOffset? Confirmed = null,
    bool External = false, bool Separate = false, DateTimeOffset? Ends = null)
{
    internal bool Reset => Kind <= CodexKind.Verified;
    internal bool Result => Kind is CodexKind.Statement or CodexKind.Observed or CodexKind.Confirmed or CodexKind.Verified;
    internal bool Completed => Kind is CodexKind.Confirmed or CodexKind.Verified;
    internal DateTimeOffset EventTime => Observed ?? Confirmed ?? At;
    internal bool Bank => Kind is >= CodexKind.BankAnnounced and <= CodexKind.BankAvailable;
    internal DateTimeOffset Latest => Observed > Confirmed ? Observed.Value : Confirmed ?? Observed ?? At;
}

internal sealed record CodexSnapshot(bool Feed, DateTimeOffset Updated, List<CodexEvent> Events)
{
    internal HashSet<string> PostIds { get; } = [];
    internal bool Incomplete { get; set; }
}

internal static class CodexSource
{
    internal const string C_Site = "https://codex-reset.com/";
    internal const string C_Agent = "DiscordBot/9.0 (+https://github.com/lgw323/Bot)";

    private static string Required(JsonElement _row, string _key, int _limit = 128) =>
        _row.GetProperty(_key).GetString() is { Length: > 0 } value && value.Length <= _limit &&
        !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException();

    private static string? Optional(JsonElement _row, string _key) =>
        _row.TryGetProperty(_key, out var value) ? value.GetString() : null;

    private static DateTimeOffset Instant(string _text)
    {
        if (!Regex.IsMatch(_text, @"T\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)\z") ||
            !DateTimeOffset.TryParse(_text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            throw new InvalidDataException();
        }
        return at.ToUniversalTime();
    }

    private static DateTimeOffset? Time(JsonElement _row, string _name) =>
        Optional(_row, _name) is string value ? Instant(value) : null;

    internal static string? Link(string? _url) => _url is { Length: <= 240 } &&
        Regex.IsMatch(_url, @"\Ahttps://(?:(?:x|twitter)\.com/[a-zA-Z0-9_]{1,32}/status/[0-9]{1,22}|(?:www\.)?openai\.com/[a-zA-Z0-9/_-]+)\z")
        ? _url : null;

    internal static CodexSnapshot Read(HttpResponseMessage _response, byte[] _body, bool _feed, DateTimeOffset _now)
    {
        DateTimeOffset Header(string _name) => _response.Headers.TryGetValues(_name, out var values)
            ? Instant(values.Single()) : throw new InvalidDataException();
        var check = Header("x-published-checked-at");
        var expiry = Header("x-published-expires-at");
        if (check > _now.AddSeconds(30) || check < _now.AddMinutes(-5) || expiry <= _now || expiry <= check)
        {
            throw new InvalidDataException();
        }
        using var doc = JsonDocument.Parse(_body, new() { MaxDepth = 24, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        var updated = Instant(Required(root, _feed ? "fetched_at" : "updated_at"));
        if (updated < _now.AddMinutes(-10) || updated > _now.AddSeconds(30)) { throw new InvalidDataException(); }
        List<CodexEvent> events = [];
        if (_feed) { ReadFeed(root, events); }
        else { ReadForecast(root, events); }
        if (events.Any(_event => _event.Latest > _now.AddSeconds(30) || _event.At > _now.AddSeconds(30)))
        {
            throw new InvalidDataException();
        }
        var snapshot = new CodexSnapshot(_feed, updated, events.OrderBy(_event => _event.Latest).ToList());
        if (_feed)
        {
            foreach (var post in root.GetProperty("tweets").EnumerateArray())
            {
                if (post.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                    id.GetString() is { Length: > 0 and <= 128 } key && snapshot.PostIds.Count < 2048)
                {
                    snapshot.PostIds.Add(key);
                }
                else { snapshot.Incomplete = true; }
            }
        }
        return snapshot;
    }

    private static void ReadForecast(JsonElement _root, List<CodexEvent> _events)
    {
        var signal = _root.GetProperty("official_signal").ValueKind;
        var row = _root.GetProperty("latest_alert");
        if (signal is not (JsonValueKind.Object or JsonValueKind.Null)) { throw new InvalidDataException(); }
        if (row.ValueKind == JsonValueKind.Null && signal == JsonValueKind.Null) { return; }
        string id = Required(row, "id"), summary = Required(row, "summary", 2048);
        var at = Instant(Required(row, "source_at"));
        var url = Link(Optional(row, "url"));
        switch (Required(row, "kind"), Required(row, "state"))
        {
            case ("reset", "confirmed"):
                var observed = Time(row, "observed_at");
                var confirmed = Time(row, "confirmed_at");
                var kind = confirmed != null ? CodexKind.Confirmed : observed != null ? CodexKind.Observed : CodexKind.Verified;
                _events.Add(new(id, kind, at, summary, Link(Optional(row, "confirmation_url")) ?? url,
                    Observed: observed, Confirmed: confirmed, External: observed != null));
                break;
            case ("watch", "expired"):
                _events.Add(new(id, CodexKind.Closed, at, summary, url));
                break;
            case ("watch", "active"):
                if (Optional(row, "pending") == "done")
                {
                    _events.Add(new(id, CodexKind.Statement, at, summary, url, Confirmed: at));
                    break;
                }
                if (Optional(row, "pending") == "on_its_way")
                {
                    _events.Add(new(id, CodexKind.Pending, at, summary, url));
                    break;
                }
                if (signal == JsonValueKind.Null)
                {
                    // An active row without its signal is incomplete, not an explicit expiry.
                    break;
                }
                var window = row.GetProperty("window");
                DateTimeOffset? deadline = null;
                if (window.ValueKind != JsonValueKind.Null)
                {
                    var start = Instant(Required(window, "start_at"));
                    var end = Instant(Required(window, "end_at"));
                    if (end < start) { throw new InvalidDataException(); }
                    if (Optional(window, "target_kind") == "deadline" && Time(window, "target_at") is { } target &&
                        target >= start && target <= end && target > at) { deadline = target; }
                }
                _events.Add(new(id, CodexKind.Watch, at, summary, url, deadline));
                break;
            default: throw new InvalidDataException();
        }
    }

    private static CodexKind? BankState(JsonElement _row) => Optional(_row, "banked_state") switch
    {
        "announced" => CodexKind.BankAnnounced,
        "arriving" => CodexKind.BankArriving,
        "available" => CodexKind.BankAvailable,
        _ => null
    };

    // Only a structured, unambiguous end instant may expire a grant. Never infer one from prose or absence.
    private static DateTimeOffset? End(JsonElement _row, DateTimeOffset _at)
    {
        var end = Time(_row, "ends_at");
        var expiry = Time(_row, "expires_at");
        DateTimeOffset? official = null;
        if (_row.TryGetProperty("official_window", out var window) && window.ValueKind == JsonValueKind.Object &&
            Time(window, "start_at") is { } start && Time(window, "end_at") is { } finish && finish > start)
        {
            official = finish;
        }
        var limit = official ?? end ?? expiry;
        return limit > _at && (end == null || end == limit) && (expiry == null || expiry == limit) ? limit : null;
    }

    private static void ReadFeed(JsonElement _root, List<CodexEvent> _events)
    {
        if (_root.GetProperty("stale").GetBoolean()) { throw new InvalidDataException(); }
        var rows = _root.GetProperty("events");
        if (rows.GetArrayLength() > 1024) { throw new InvalidDataException(); }
        HashSet<string> grants = [];
        foreach (var post in _root.GetProperty("tweets").EnumerateArray())
        {
            if (post.TryGetProperty("separate_grant", out var separate) && separate.ValueKind == JsonValueKind.True)
            {
                grants.Add(Required(post, "id"));
            }
        }
        foreach (var row in rows.EnumerateArray())
        {
            string group = Required(row, "group");
            if (row.TryGetProperty("preview", out var preview) && preview.GetBoolean()) { continue; }
            string id = Required(row, "id"), summary = Required(row, "summary", 2048);
            var at = Instant(Required(row, "announced_at"));
            if (group == "credits" && Optional(row, "text") is { Length: > 0 and <= 4096 } full)
            {
                // The announced audience is often in the last sentence, outside the short excerpt.
                summary = full.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(_line => _line.Contains("banked", StringComparison.OrdinalIgnoreCase) ||
                        _line.Contains("credit", StringComparison.OrdinalIgnoreCase)) ?? summary;
                if (summary.Length > 350) { summary = summary[..350]; }
            }
            bool observed = Optional(row, "source") is "observed" or "operator-observed";
            bool free = Regex.IsMatch(summary, @"\b(?:free|bonus|extra|complimentary)\s+(?:[\d$,]+\s+)?credits?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            CodexKind? kind = group switch
            {
                "reset" when Optional(row, "announcement_state") == "announced" &&
                    (row.TryGetProperty("confirmed", out var confirmed) ? confirmed.GetBoolean() :
                        observed || Optional(row, "reset_verification_status") != "pending") =>
                    observed ? CodexKind.Observed : CodexKind.Verified,
                "credits" or "boost" or "unlock" when free => CodexKind.Credits,
                "credits" => BankState(row),
                "boost" => CodexKind.Boost,
                "unlock" => CodexKind.Unlock,
                _ => null
            };
            if (kind != null)
            {
                _events.Add(new(id, kind.Value, at, summary, Link(Optional(row, "url")),
                    External: observed, Separate: grants.Contains(id), Ends: group == "reset" ? null : End(row, at)));
            }
        }
        foreach (var post in _root.GetProperty("tweets").EnumerateArray())
        {
            if (BankState(post) is not { } kind) { continue; }
            string id = Required(post, "id");
            if (_events.Any(_event => _event.Id == id && _event.Bank && _event.Kind >= kind)) { continue; }
            var at = Instant(Required(post, "at"));
            _events.Add(new(id, kind, at, Required(post, "text", 4096),
                Link(Optional(post, "url")), Separate: grants.Contains(id), Ends: End(post, at)));
        }
        if (!_root.TryGetProperty("banked_observations", out var observations)) { return; }
        foreach (var row in observations.EnumerateArray())
        {
            if (Optional(row, "banked_state") != "available") { continue; }
            string id = Required(row, "id");
            var at = Instant(Required(row, "at"));
            if (_events.Any(_event => _event.Id == id && _event.Kind == CodexKind.BankAvailable)) { continue; }
            _events.Add(new(id, CodexKind.BankAvailable, at, Required(row, "text", 2048), null,
                Observed: at, External: true, Separate: !row.GetProperty("after_announcement").GetBoolean(), Ends: End(row, at)));
        }
    }
}
