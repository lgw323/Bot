using System.Net;
using System.Text;
using System.Text.Json;
using Discord;

namespace DiscordBot.Tests;

public sealed partial class CodexTests
{
    private static readonly DateTimeOffset S_Start = DateTimeOffset.Parse("2026-12-19T05:41:43Z");
    private const string C_Url = "https://x.com/thsottiaux/status/2134162240869916889";
    private static CodexState Empty() => new() { Version = 1, Destination = "test" };
    private static CodexEvent Watch(int _hours = 18) =>
        new("a", CodexKind.Watch, S_Start, "Reset landing", C_Url, S_Start.AddHours(_hours));

    private static HttpResponseMessage Response(DateTimeOffset _now, string _json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_json) };
        response.Headers.Add("x-published-checked-at", _now.AddMinutes(-1).ToString("O"));
        response.Headers.Add("x-published-expires-at", _now.AddMinutes(2).ToString("O"));
        return response;
    }

    private static CodexSnapshot Parse(string _json, bool _feed = false, int _age = 0)
    {
        using var response = Response(S_Start.AddMinutes(-_age), _json);
        return CodexSource.Read(response, Encoding.UTF8.GetBytes(_json), _feed, S_Start);
    }

    private static string Forecast(DateTimeOffset _now, string _target = "deadline", string _state = "active") =>
        JsonSerializer.Serialize(new
        {
            updated_at = _now,
            probabilities = new { rounded_24h = 99 },
            official_signal = new { },
            latest_alert = new
            {
                id = "a",
                kind = "watch",
                state = _state,
                source_at = S_Start,
                summary = "Reset landing",
                url = C_Url,
                window = new
                {
                    start_at = S_Start,
                    end_at = S_Start.AddHours(19),
                    target_kind = _target,
                    target_at = S_Start.AddHours(18)
                }
            }
        });

    [Fact]
    public void PublicResetProjection()
    {
        // Data: https://codex-reset.com/ · 2026-12-21, shortened public forecast with synthetic publication time.
        var item = Assert.Single(Parse("""
            {"updated_at":"2026-12-19T05:41:43Z","official_signal":null,
             "latest_alert":{"id":"2134162240869916889","kind":"reset","state":"confirmed",
              "source_at":"2026-12-18T21:56:02Z","summary":"Reset observed by operator; confirmed by Tibo.",
              "url":"https://x.com/thsottiaux/status/2134162240869916889","score":null,"window":null,"corrected":true,
              "observed_at":"2026-12-18T21:56:02Z","confirmed_at":"2026-12-18T22:21:11Z",
              "confirmation_url":"https://x.com/thsottiaux/status/2134413765903069224"}}
            """).Events);
        Assert.Equal(CodexKind.Confirmed, item.Kind);
        Assert.Equal(TimeSpan.FromMinutes(25) + TimeSpan.FromSeconds(9), item.Confirmed - item.Observed);
        Assert.EndsWith("2134413765903069224", item.Url);
    }

    [Fact]
    public void NoStatisticalDeadline()
    {
        Assert.Null(Assert.Single(Parse(Forecast(S_Start, "estimate")).Events).Deadline);
        Assert.Empty(Parse(Forecast(S_Start).Replace("\"official_signal\":{}", "\"official_signal\":null")).Events);
        Assert.Equal(Watch().Deadline, Assert.Single(Parse(Forecast(S_Start)).Events).Deadline);
        Assert.Equal(CodexKind.Closed, Assert.Single(Parse(Forecast(S_Start, _state: "expired")).Events).Kind);
        Assert.Empty(Parse("""{"updated_at":"2026-12-19T05:41:43Z","official_signal":null,"latest_alert":null,"probabilities":{"rounded_24h":100}}""").Events);
        Assert.Throws<InvalidDataException>(() => Parse(Forecast(S_Start), _age: 3));
        Assert.Throws<InvalidDataException>(() => Parse(Forecast(S_Start.AddMinutes(-11))));
        Assert.Throws<InvalidDataException>(() => Parse(Forecast(S_Start).Replace("+00:00", "")));
        Assert.ThrowsAny<JsonException>(() => Parse("{"));
        Assert.Throws<KeyNotFoundException>(() => Parse("{}"));
        Assert.Throws<InvalidDataException>(() => Parse("""{"fetched_at":"2026-12-19T05:41:43Z","stale":true}""", true));
    }

    [Fact]
    public void FeedContract()
    {
        var events = Parse("""
            {"fetched_at":"2026-12-19T05:41:43Z","stale":false,"tweets":[],"events":[
            {"id":"1","group":"boost","summary":"3x usage","announced_at":"2026-12-19T14:40:00+09:00","ends_at":"2026-12-20T05:40:00Z"},
            {"id":"2","group":"unlock","summary":"access","announced_at":"2026-12-19T05:40:00Z"},
            {"id":"3","group":"credits","summary":"free credits","announced_at":"2026-12-19T05:40:00Z"},
            {"id":"4","group":"reset","summary":"maybe","announcement_state":"none","announced_at":"2026-12-19T05:40:00Z"},
            {"id":"5","group":"reset","summary":"pending","announcement_state":"announced","confirmed":false,"announced_at":"2026-12-19T05:40:00Z"},
            {"id":"8","group":"reset","summary":"unverified","announcement_state":"announced","reset_verification_status":"pending","announced_at":"2026-12-19T05:40:00Z"},
            {"id":"6","group":"reset","summary":"observed","source":"operator-observed","announcement_state":"announced","announced_at":"2026-12-19T05:40:00Z"}],
            "banked_observations":[{"id":"7","banked_state":"available","at":"2026-12-19T05:40:00Z","after_announcement":false,"text":"available"}]}
            """, true).Events;
        Assert.Equal([CodexKind.Boost, CodexKind.Unlock, CodexKind.Credits, CodexKind.Observed, CodexKind.BankAvailable], events.Select(_e => _e.Kind));
        Assert.Equal(events[0].At.AddDays(1), events[0].Ends);
        Assert.Null(events[1].Ends);
        Assert.True(events.Last().Separate);
        Assert.Equal(events.First().At, events.Last().At);
    }

    private static void Delivered(CodexCase _entry)
    {
        _entry.Pending = null;
        _entry.Message = 35;
    }

    [Fact]
    public void EarlyObservationAndConfirmation()
    {
        var state = Empty();
        var watch = Watch();
        state.Apply(new(false, S_Start, [watch]), S_Start);
        var entry = Assert.Single(state.Cases);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Delivered(entry);
        var at = S_Start.AddHours(1);
        var result = new CodexEvent(watch.Id, CodexKind.Observed, at, "observed", null, Observed: at);
        state.Apply(new(true, at, [result]), at);
        Assert.Equal(0, entry.NextHours);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Delivered(entry);
        var confirmed = result with { Id = "c", Kind = CodexKind.Confirmed, Confirmed = at.AddMinutes(20) };
        state.Apply(new(false, at.AddHours(1), [confirmed]), at.AddHours(1));
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
        Delivered(entry);
        state.Apply(new(false, at.AddHours(12), [watch]), at.AddHours(12));
        Assert.Single(state.Cases);
        Assert.Null(entry.Pending);
        Assert.Equal(CodexKind.Confirmed, entry.Current.Kind);
    }

    [Fact]
    public void DeadlineChangesAndWithdrawal()
    {
        var state = Empty();
        var watch = Watch();
        void Apply(int _hours, params CodexEvent[] _rows) =>
            state.Apply(new(false, S_Start.AddHours(_hours), [.. _rows]), S_Start.AddHours(_hours));
        Apply(0, watch);
        var entry = Assert.Single(state.Cases);
        Delivered(entry);
        var moved = Watch(20);
        Apply(1, moved);
        Assert.Equal(CodexAction.Change, entry.Pending!.Action);
        Delivered(entry);
        Apply(12, moved);
        Assert.Null(entry.Pending);
        Apply(14, moved);
        Assert.Equal(CodexAction.SixHours, entry.Pending!.Action);
        Delivered(entry);
        Apply(15, moved);
        Assert.Null(entry.Pending);
        Apply(16);
        Assert.Null(entry.Pending);
        Assert.Equal(1, entry.NextHours);
        Apply(17);
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
        Assert.Equal(0, entry.NextHours);
        Delivered(entry);
        Apply(19);
        Assert.Null(entry.Pending);
        Assert.Throws<InvalidDataException>(() => Apply(17, moved));
    }

    [Theory]
    [InlineData(16, 17, (int)CodexAction.OneHour)]
    [InlineData(0, 17, (int)CodexAction.OneHour)]
    [InlineData(17, 18, (int)CodexAction.Edit)]
    public void LateDetection(int _first, int _next, int _expected)
    {
        var state = Empty();
        var now = S_Start.AddHours(_first);
        state.Apply(new(false, now, [Watch()]), now);
        var entry = Assert.Single(state.Cases);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Delivered(entry);
        now = S_Start.AddHours(_next);
        state.Apply(new(false, now, [Watch()]), now);
        Assert.Equal((CodexAction)_expected, entry.Pending!.Action);
    }

    [Fact]
    public void ColdStartMultipleStages()
    {
        var state = Empty();
        var grant = new CodexEvent("g", CodexKind.BankAnnounced, S_Start.AddHours(-2), "grant", C_Url);
        var applied = grant with { Id = "h", Kind = CodexKind.BankAvailable, At = S_Start.AddHours(-1) };
        state.Apply(new(true, S_Start, [grant, applied]), S_Start);
        var entry = Assert.Single(state.Cases);
        Assert.Equal(CodexKind.BankAvailable, entry.Current.Kind);
        Assert.Null(entry.Pending);
        state.Apply(new(true, S_Start, [grant, applied]), S_Start);
        Assert.Null(entry.Pending);
    }

    [Fact]
    public void BankedProgressAndHistory()
    {
        var state = Empty();
        var grant = new CodexEvent("grant", CodexKind.BankAnnounced, S_Start, "grant", C_Url);
        state.Apply(new(true, S_Start, [grant]), S_Start);
        var entry = Assert.Single(state.Cases);
        Assert.Null(entry.Pending);
        var arriving = grant with { Kind = CodexKind.BankArriving };
        state.Apply(new(true, S_Start, [arriving]), S_Start);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Assert.Empty(CodexMessage.Build(entry, entry.Pending!, 42, S_Start).Text);
        Delivered(entry);
        var available = grant with { Kind = CodexKind.BankAvailable, Id = "second", External = true };
        state.Apply(new(true, S_Start, [arriving, available]), S_Start);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Delivered(entry);
        state.Apply(new(true, S_Start, [arriving, available]), S_Start);
        Assert.Null(entry.Pending);
        Assert.Single(state.Cases);
        state.Apply(new(true, S_Start, [available with { Id = "another", Separate = true }]), S_Start);
        Assert.Equal(2, state.Cases.Count);
        for (int day = 1; day <= 730; day++)
        {
            var now = S_Start.AddDays(day);
            state.Apply(new(true, now, [grant with { At = now, Id = day.ToString(), Separate = true }]), now);
        }
        Assert.Equal(31, state.Cases.Count);
    }

    [Fact]
    public void SurpriseResetAndRevisions()
    {
        var state = Empty();
        state.Apply(new(false, S_Start, []), S_Start);
        var item = new CodexEvent("s", CodexKind.Confirmed, S_Start, "done", C_Url);
        state.Apply(new(false, S_Start, [item]), S_Start);
        var entry = Assert.Single(state.Cases);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Delivered(entry);
        state.Apply(new(false, S_Start, [item with { Id = "copy" }]), S_Start);
        Assert.Null(entry.Pending);
        state.Apply(new(false, S_Start, [item with { Summary = "updated" }]), S_Start);
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
    }

    [Fact]
    public void StatementBeforeObservation()
    {
        var state = Empty();
        var signal = Forecast(S_Start).Replace("\"state\":\"active\"", "\"state\":\"active\",\"pending\":\"done\"");
        var statement = Assert.Single(Parse(signal).Events);
        Assert.Equal(CodexKind.Statement, statement.Kind);
        state.Apply(new(false, S_Start, []), S_Start);
        state.Apply(new(false, S_Start, [statement]), S_Start);
        var entry = Assert.Single(state.Cases);
        Delivered(entry);
        var later = S_Start.AddMinutes(10);
        var observation = new CodexEvent(statement.Id, CodexKind.Observed, later, "observed", null, Observed: later);
        state.Apply(new(true, later, [observation]), later);
        Assert.Single(state.Cases);
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
        Assert.Equal(S_Start, entry.Current.Confirmed);
        Assert.Equal(later, entry.Current.Observed);
        Assert.Equal(later, entry.Current.Latest);
    }

    [Fact]
    public void BetweenFirstPolls()
    {
        var state = Empty();
        state.Apply(new(false, S_Start, []), S_Start);
        var later = S_Start.AddMinutes(1);
        var item = new CodexEvent("a", CodexKind.Boost, later, "new", null);
        state.Apply(new(true, later, [item with { Id = "old", At = S_Start.AddMinutes(-10), Summary = "old" }, item]), later);
        Assert.Null(state.Cases[0].Pending);
        Assert.Equal(CodexAction.Notify, state.Cases[1].Pending!.Action);
    }

    [Fact]
    public void RestrictedMentionsAndLinks()
    {
        var item = new CodexEvent("x", CodexKind.Boost, S_Start, "@everyone @here <@&4> <@1> [click](https://bad) **test** \u202E", "https://x.com@bad/");
        var message = CodexMessage.Build(new() { Current = item, Keys = ["x"] }, new(CodexAction.Notify, "test"), 42, S_Start);
        Assert.Equal("<@42>", message.Text);
        Assert.Equal([42UL], message.Mentions.UserIds);
        Assert.Null(message.Mentions.AllowedTypes);
        Assert.DoesNotMatch(@"[@<>\[\]*\u202E]", message.Card.Embed.Fields.Last().Value);
        Assert.Null(CodexSource.Link(item.Url));
        Assert.Equal(2, message.Card.Components!.Components.OfType<ActionRowComponent>().Single().Components.Count);
    }
    [Fact]
    public void IndependentEventsAndMissingData()
    {
        var state = Empty();
        var watch = Watch();
        state.Apply(new(false, S_Start, [watch]), S_Start);
        var entry = Assert.Single(state.Cases);
        var card = CodexMessage.Build(entry, entry.Pending!, 42, S_Start);
        Assert.Contains("예고 기한", card.Card.Embed.Description);
        Assert.Contains(":R>", card.Card.Embed.Description);
        Assert.DoesNotContain(card.Card.Embed.Fields, _f => _f.Value.Contains("시간"));
        Delivered(entry);
        var now = S_Start.AddHours(12);
        var observation = new CodexEvent("unrelated", CodexKind.Observed, now, "result", null, Observed: now);
        state.Apply(new(true, now, [observation]), now);
        Assert.Equal(2, state.Cases.Count);
        Assert.Equal(6, entry.NextHours);
        state.Apply(new(false, now, []), now);
        state.Apply(new(false, now, []), now);
        Assert.Null(entry.Pending);
        Assert.Equal(6, entry.NextHours);
        now = now.AddMinutes(2);
        state.Apply(new(false, now, [watch]), now);
        Assert.Equal(CodexAction.SixHours, entry.Pending!.Action);
        Delivered(entry);
        now = now.AddMinutes(2);
        state.Apply(new(false, now, [watch with { Deadline = null }]), now);
        Assert.Equal(1, entry.NextHours);
        Assert.Null(entry.Pending);
        now = now.AddMinutes(2);
        var done = new CodexEvent("another", CodexKind.Confirmed, now, "result", null, Confirmed: now);
        state.Apply(new(false, now, [done]), now);
        Assert.Equal(3, state.Cases.Count);
        Assert.Equal(CodexAction.Notify, state.Cases.Last().Pending!.Action);
    }

    [Fact]
    public void SamePostCorrectionWithoutRegressingFromConfirmation()
    {
        var state = Empty();
        var watch = Watch();
        state.Apply(new(false, S_Start, [watch]), S_Start);
        var entry = Assert.Single(state.Cases);
        entry.Finish(S_Start, 1);
        var now = S_Start.AddHours(2);
        var observed = new CodexEvent(watch.Id, CodexKind.Observed, now, "observed", null, Observed: now);
        state.Apply(new(true, now, [observed]), now);
        entry.Finish(now, 2);
        var corrected = observed with { Kind = CodexKind.Confirmed, Observed = now.AddMinutes(-1), Confirmed = now };
        state.Apply(new(false, now, [corrected]), now);
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
        Assert.Equal(2UL, entry.Message);
        entry.Finish(now, 2);
        state.Apply(new(true, now.AddMinutes(1), [observed]), now.AddMinutes(1));
        Assert.Null(entry.Pending);
        Assert.Equal(corrected, entry.Current);
        Assert.Single(state.Cases);
    }

    [Fact]
    public void BankArrivalEditsAndAvailabilityMentions()
    {
        var state = Empty();
        state.Apply(new(true, S_Start, []), S_Start);
        var grant = new CodexEvent("g", CodexKind.BankAnnounced, S_Start, "grant", C_Url);
        state.Apply(new(true, S_Start, [grant]), S_Start);
        var entry = Assert.Single(state.Cases);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        entry.Finish(S_Start, 35);
        var progress = grant with { Kind = CodexKind.BankArriving };
        state.Apply(new(true, S_Start, [progress]), S_Start);
        Assert.Equal(CodexAction.Edit, entry.Pending!.Action);
        Assert.Equal(entry.History.First().Receipt, entry.Pending!.Receipt);
        entry.Finish(S_Start, 35);
        state.Apply(new(true, S_Start, [grant with { Kind = CodexKind.BankAvailable }]), S_Start);
        Assert.Equal(CodexAction.Notify, entry.Pending!.Action);
        Assert.Equal("<@42>", CodexMessage.Build(entry, entry.Pending, 42, S_Start).Text);
        state.Apply(new(true, S_Start, [progress]), S_Start);
        Assert.Equal(CodexKind.BankAvailable, entry.Current.Kind);
    }

    [Fact]
    public void NotificationsUseCachedArtAndOneDeadline()
    {
        var entry = new CodexCase { Current = Watch(), Keys = ["a"] };
        foreach (var kind in Enum.GetValues<CodexKind>())
        {
            entry.Current = Watch() with { Kind = kind, Summary = "2x usage for Pro" };
            var msg = CodexMessage.Build(entry, new(CodexAction.Notify, "123456789abcdef0"), 42, S_Start);
            Assert.True(msg.Card.Panel);
            Assert.StartsWith("alert-", msg.Card.Banner);
            Assert.Same(Picture.Banner(msg.Card.Banner!), Picture.Banner(msg.Card.Banner!));
            Assert.Equal(kind != CodexKind.BankArriving, msg.Text.Length > 0);
            if (kind == CodexKind.Boost) { Assert.Contains("2x", msg.Card.Embed.Title); }
            var box = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(msg.Card, null, null).Components));
            Assert.Empty(PanelLayout.Images(box));
            Assert.Contains(box.Components, _p => _p is ActionRowComponent);
        }
        entry.Current = Watch();
        foreach (var (action, key) in new[] { (CodexAction.OneHour, "one"), (CodexAction.SixHours, "six"), (CodexAction.Notify, "watch") })
        {
            entry.Queue(action);
            var first = CodexMessage.Build(entry, entry.Pending!, 42, S_Start);
            entry.Finish(S_Start, 100);
            entry.Queue(CodexAction.Edit);
            var edit = CodexMessage.Build(entry, entry.Pending!, 42, S_Start);
            Assert.Equal("alert-" + key, first.Card.Banner);
            Assert.Equal(first.Card.Banner, edit.Card.Banner);
            Assert.Empty(edit.Text);
            var text = edit.Card.Embed.Description + string.Join("", edit.Card.Embed.Fields.Select(_f => _f.Value));
            Assert.Equal(2, text.Split(":R>").Length);
            Assert.Contains("12.20 08:41 KST", text);
        }
    }

    [Theory]
    [InlineData("up to 5x usage")]
    [InlineData("maybe 10x usage")]
    [InlineData("2x usage or 3x usage")]
    [InlineData("https://example.invalid/3x usage")]
    public void AmbiguousMultipliersStayOutOfHeadline(string _text)
    {
        var entry = new CodexCase { Current = Watch() with { Kind = CodexKind.Boost, Summary = _text }, Keys = ["a"] };
        Assert.Equal("Codex 사용량 한도 확대", CodexMessage.Build(entry, new(CodexAction.Notify, "test"), 42, S_Start).Card.Embed.Title);
    }

    [Fact]
    public void ComponentReceiptSurvivesRestartAndLeavesLegacyEditSlotEmpty()
    {
        var state = Empty();
        var now = S_Start;
        state.Apply(new(false, now, [Watch()]), now);
        var entry = Assert.Single(state.Cases);
        entry.Finish(now, 22);
        now = now.AddMinutes(5);
        state.Apply(new(false, now, [Watch(12) with { At = now }]), now);
        var changed = JsonSerializer.Deserialize<CodexCase>(JsonSerializer.Serialize(entry))!;
        var msg = CodexMessage.Build(changed, changed.Pending!, 42, now);
        Assert.Equal("alert-change", msg.Card.Banner);
        Assert.Contains(msg.Card.Embed.Fields, _f => _f.Name == "이전 기한" && _f.Value == "12.20 08:41 KST");
        Assert.Contains("새 기한", msg.Card.Embed.Description);
        Assert.Contains("12.20 02:41 KST", msg.Card.Embed.Description);
        Assert.Equal(S_Start, changed.FirstAnnounced);
        changed.Finish(now, 33);
        changed.Queue(CodexAction.Edit);
        string saved = JsonSerializer.Serialize(changed);
        using var doc = JsonDocument.Parse(saved);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Message").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Pending").ValueKind);
        var restored = JsonSerializer.Deserialize<CodexCase>(saved)!;
        Assert.Equal(33UL, restored.Message);
        Assert.Equal(changed.History.Last().Receipt, restored.Pending!.Receipt);
        Assert.Equal(CodexAction.Edit, restored.Pending.Action);
        Assert.Equal(6, restored.NextHours);
        var legacy = JsonSerializer.Deserialize<CodexCase>(JsonSerializer.Serialize(new
        {
            Current = Watch(),
            Keys = new[] { "a" },
            Message = 32,
            History = changed.History,
            NextHours = 1
        }))!;
        Assert.Equal(32UL, legacy.Message);
        legacy.Queue(CodexAction.Edit);
        Assert.Equal(32UL, legacy.ComponentMessage);
        Assert.Null(legacy.LegacyMessage);
    }
}
