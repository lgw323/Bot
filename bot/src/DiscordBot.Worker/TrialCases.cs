using Discord;
using Discord.WebSocket;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace DiscordBot.Worker;

internal sealed partial class TrialRun
{
    internal Func<bool>? Say { get; set; }
    internal Func<Task>? Redraw { get; set; }
    internal bool TextOnly { get; private set; }
    internal int IconCount { get; set; }
    private sealed class BirthdayClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2099, 2, 28, 0, 0, 0, TimeSpan.Zero);
    }

    internal static long Points(int _level) => _level switch
    {
        1 => 0,
        79 => (long)Member.GetRequired(79) - 1,
        109 => (long)Member.GetRequired(109) - 1,
        _ => (long)Member.GetRequired(_level - 1)
    };

    internal static async Task SeedAsync(Database _db, TestServer _site, CancellationToken _ct)
    {
        int[] levels = [1, 1, 110, 109, 90, 80, 79, 55, 35, 20, 10, 5, 5, 2, 1];
        long guild = (long)_site.Guild;
        await _db.WriteAsync(_session =>
        {
            for (int i = 0; i < levels.Length; i++) { Community.SetProgress(_session, guild, i + 1, Points(levels[i]), 0); }
            return true;
        }, _ct);
        var service = new Community(_db, _site.Settings, new BirthdayClock());
        for (int id = 3; id <= 5; id++) { await service.SetBirthdayAsync(1, guild, id, (2, id == 5 ? 29 : 28), _ct); }
        if (service.GetRanking(guild).Count != 10 || service.GetProfile(guild, 4).Level != 109) { throw new InvalidDataException(); }
        _site.Run?.Mark("fixture");
    }

    internal async Task LevelAsync(Database _db, int _level, CancellationToken _ct)
    {
        if (_level is not (1 or 79 or 80 or 90 or 109 or 110) || !M_Site.Enabled || M_Site.Run != this)
        { throw new UnauthorizedAccessException(); }
        await _db.WriteAsync(_s => _s.Execute("UPDATE users SET xp=$0,level=$1,total_vc_seconds=0 WHERE guild_id=$2 AND user_id=1",
            Points(_level), _level, (long)M_Site.Guild), _ct);
        if (new Community(_db, M_Site.Settings, TimeProvider.System).GetProfile((long)M_Site.Guild, 1).Level != _level)
        { throw new InvalidDataException(); }
        Mark("level." + _level);
    }

    internal static Incident Fault(Diagnostics _log, string _name)
    {
        var op = _name switch
        {
            "lock" => Operation.Database,
            "backup" => Operation.Admin,
            "gateway" => Operation.Gateway,
            "invite" or "cleanup" => Operation.Watch,
            _ => Operation.Audio
        };
        try
        {
            throw _name switch
            {
                "prepare" => new MediaFailure("empty_media"),
                "http" => new HttpRequestException(null, null, System.Net.HttpStatusCode.Forbidden),
                "tool" => new ToolFailure(true, "extractor"),
                "retry" or "exhaust" or "cleanup" => new TimeoutException(),
                "lock" => new SqliteException("fixture", 5),
                "backup" => new InvalidDataException(),
                "gateway" or "invite" => new HttpRequestException(),
                _ => new ArgumentOutOfRangeException(nameof(_name))
            };
        }
        catch (Exception error) when (error is not ArgumentOutOfRangeException)
        {
            var retry = _name is "retry" or "exhaust";
            return _log.Report(error, op, Guid.NewGuid(), retry ? Recovery.First : Recovery.Failed, 1, retry ? 2 : 1);
        }
    }

    internal static IEnumerable<(CodexMessage Message, int Edit)> Alerts(ulong _owner, bool _ping, DateTimeOffset _now)
    {
        var state = new CodexState { Version = 1, Destination = "trial" };
        var watch = new CodexEvent("reset", CodexKind.Watch, _now, "", null, _now.AddHours(10));
        var shift = watch with { Deadline = _now.AddHours(9) };
        var observed = new CodexEvent("reset", CodexKind.Observed, _now, "", null, Observed: _now, External: true);
        var bank = new CodexEvent("bank", CodexKind.BankAnnounced, _now, "합성 지급 예시", null);
        var cancel = watch with { Id = "cancel", Deadline = _now.AddMinutes(2) };
        (CodexEvent Item, int Minutes)[] steps = [(watch,0), (watch,0), (shift,0), (shift,180), (shift,480),
            (observed,480), (observed with { Kind = CodexKind.Confirmed, Confirmed = _now.AddHours(8) },480),
            (bank,480), (bank with { Kind = CodexKind.BankArriving },480),
            (bank with { Kind = CodexKind.BankAvailable },480), (cancel with { Deadline = _now.AddHours(9) },480),
            (cancel with { Kind = CodexKind.Closed, Deadline = null },481)];
        int count = 0;
        foreach (var (item, minutes) in steps)
        {
            var now = _now.AddMinutes(minutes);
            state.Apply(new(false, now, [item]), now);
            var entry = state.Cases.Single(_e => _e.Keys.Contains(item.Id));
            if (entry.Pending is not { } job) { continue; }
            int edit = job.Action == CodexAction.Edit ? checked((int)entry.Message!.Value) : 0;
            var raw = CodexMessage.Build(entry, job, _owner, now);
            bool mention = _ping && count == 0 && edit == 0;
            var embed = raw.Card.Embed.ToEmbedBuilder().WithTitle("[시험] " + raw.Card.Embed.Title).Build();
            yield return (new("[시험] 실제 지급 없음" + (mention ? " " + raw.Text : ""),
                mention ? raw.Mentions : AllowedMentions.None, raw.Card with { Embed = embed }), edit);
            count++;
            entry.Finish(now, (ulong)(edit == 0 ? count : edit));
        }
        if (count != 11 || state.Cases.Any(_e => _e.NextHours != 0)) { throw new InvalidDataException(); }
    }

    private async Task AlertsAsync(DiscordSocketClient _client, CancellationToken _ct)
    {
        var s = M_Site;
        var channel = _client.GetGuild(s.Guild).GetTextChannel(s.AdminChannel);
        List<IUserMessage> sent = [];
        foreach (var (message, edit) in Alerts(s.Master, Options.Mention, DateTimeOffset.UtcNow).ToArray())
        {
            if (!s.Safe(_client) || !s.Allows(channel.Guild.Id, channel.Id, s.AdminChannel) || channel.Id == s.Codex)
            { throw new UnauthorizedAccessException(); }
            var old = edit == 0 ? null : sent[edit - 1];
            if (old != null && !Owns(old)) { throw new UnauthorizedAccessException(); }
            var row = await message.SendAsync(channel, old, channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles,
                Request(_ct), message.Text.Contains("<@", StringComparison.Ordinal) ? MessageFlags.None : MessageFlags.SuppressNotification);
            if (old == null) { Own(row); }
            sent.Add(row);
            Mark(old == null ? "codex.send" : "codex.edit");
            await Task.Delay(1400, _ct);
        }
        Mark("codex.done");
    }

    private readonly HashSet<string> M_Used = [];
    private Dictionary<string, (Card Card, string? Previous)>? M_Reports;
    private readonly Dictionary<string, ulong> M_Reviewed = [];

    // Synthetic inputs only. Neither the production journal nor the operation cursor is opened.
    internal static Dictionary<string, (Card Card, string? Previous)> ReportSamples(DateTimeOffset _now)
    {
        var start = _now.AddMinutes(-2);
        var gateway = new Incident(Operation.Gateway, "gateway_heartbeat_missed", Guid.NewGuid(), 0, 0,
            Recovery.First, start, null, [new("GatewayReconnectException", null)]);
        var resumed = gateway with
        {
            Attempt = 1,
            State = Recovery.Recovered,
            KoreanTime = start.AddSeconds(7),
            Started = start,
            Causes = [.. gateway.Causes, new("gateway_resumed", null)]
        };
        var legacy = gateway with { CorrelationId = Guid.NewGuid() };
        var work = Guid.NewGuid();
        var voice = new Incident(Operation.Audio, "voice_lost", Guid.NewGuid(), 1, 3, Recovery.First, start, null,
            [new("VoiceFault", null)], work, Guid.NewGuid(), Audio: new("voice_lost", 4006, work, "voice_lost", 4006, work, 0, 0, false));
        var retry = voice with
        {
            State = Recovery.Retrying,
            Attempt = 2,
            Started = start,
            KoreanTime = start.AddSeconds(3),
            WorkId = Guid.NewGuid(),
            Audio = voice.Audio! with { Attempts = 1 }
        };
        var stable = retry with
        {
            State = Recovery.Recovered,
            Code = "voice_lost_stable",
            KoreanTime = start.AddSeconds(34),
            Audio = retry.Audio! with { Sent = true, Successes = 1 }
        };
        var blocked = voice with
        {
            CorrelationId = Guid.NewGuid(),
            CycleId = Guid.NewGuid(),
            Code = "voice_rate_limited",
            State = Recovery.Failed,
            Audio = new("voice_rate_limited", 4021, work, "voice_rate_limited", 4021, work, 0, 0, true)
        };
        long at = start.ToUnixTimeSeconds();
        var signal = new BackupSignal("backup_conflict_remote_readback", "publish", at, 0, 0, 0, 1, false);
        var failed = signal.Change(null)!;
        var verified = (signal with { Attempted = at + 60, Verified = at + 90, Point = at + 60, Success = true, Attempt = 2 }).Change(failed)!;
        Card Result(string _action, string _result, string _stage) => OperationNotice.Message(OperationNotice.Build(
            new(1, Guid.NewGuid().ToString("N"), _action, "manual", _result, _stage,
                "r-0123456789abcdef-9876543210abcdef", _now.ToString("O"), null), _now));
        return new()
        {
            ["legacy"] = (Admin.Error(legacy, "panel:latest") with { Report = false }, null),
            ["legacyedit"] = (Admin.Error(resumed with { CorrelationId = legacy.CorrelationId }, "panel:latest", [legacy]), "legacy"),
            ["gateway"] = (Admin.Error(gateway, "panel:latest"), null),
            ["resumed"] = (Admin.Error(resumed, "panel:latest", [gateway]), "gateway"),
            ["voice"] = (Admin.Error(voice, "panel:latest"), null),
            ["retry"] = (Admin.Error(retry, "panel:latest", [voice]), "voice"),
            ["stable"] = (Admin.Error(stable, "panel:latest", [voice, retry]), "retry"),
            ["blocked"] = (Admin.Error(blocked, "panel:latest"), null),
            ["unknown"] = (Admin.Error(gateway with { CorrelationId = Guid.NewGuid(), State = Recovery.Uncertain }, "panel:latest"), null),
            ["backup"] = (Admin.Error(failed, "panel:latest"), null),
            ["verified"] = (Admin.Error(verified with { Started = start }, "panel:latest", [failed]), "backup"),
            ["update"] = (Result("update", "ok", "complete"), null),
            ["restart"] = (Result("restart", "ok", "complete"), null),
            ["failed"] = (Result("restart", "failed", "start"), null),
            ["unchanged"] = (Result("update", "ok", "unchanged"), null),
            ["cleanup"] = (Result("update", "ok_cleanup_failed", "retention"), null)
        };
    }

    private async Task ReviewReportAsync(DiscordSocketClient _client, string _name, CancellationToken _ct)
    {
        var site = M_Site;
        if (Offline || !Verified || !Options.Personal || !Options.Cleanup || !Options.Codex || !Options.Faults ||
            Options.Recover || site.LiveSite || site.Run != this || !site.Safe(_client)) { throw new UnauthorizedAccessException(); }
        var channel = _client.GetGuild(site.Guild).GetTextChannel(site.AdminChannel);
        if (!site.Allows(channel.Guild.Id, channel.Id, site.AdminChannel)) { throw new UnauthorizedAccessException(); }
        M_Reports ??= ReportSamples(DateTimeOffset.UtcNow);
        var (sample, previous) = M_Reports[_name];
        var card = sample with { Embed = sample.Embed.ToEmbedBuilder().WithTitle("[시험] " + sample.Embed.Title).Build() };
        async Task<IUserMessage> ReadAsync(ulong _id)
        {
            if (await channel.GetMessageAsync(_id, Request(_ct)) is not IUserMessage row || row.Id != _id ||
                row.Channel.Id != channel.Id || !Owns(row) || row.IsPinned || !site.Safe(_client))
            { throw new UnauthorizedAccessException(); }
            return row;
        }
        var old = previous == null ? null : await ReadAsync(M_Reviewed[previous]);
        if (old != null && PanelLayout.ReportBody(old)?.Description != M_Reports[previous!].Card.Embed.Description)
        { throw new InvalidDataException(); }
        var sent = await ChannelMessage.WriteAsync(channel, old, card, channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles,
            Request(_ct), _flags: MessageFlags.SuppressNotification);
        if (old == null) { Own(sent); }
        var found = await ReadAsync(sent.Id);
        var body = PanelLayout.ReportBody(found);
        if (body?.Title != card.Embed.Title || body.Description != card.Embed.Description || body.Footer?.Text != card.Embed.Footer?.Text ||
            !PanelLayout.Controls(PanelLayout.Rows(found)).OfType<ButtonComponent>().Any(_b => _b.CustomId == "panel:latest") ||
            found.Attachments.Count > 1 || found.Attachments.Any(_a => _a.Filename != Picture.Banner(card.Banner!).Name) ||
            (_name is "legacy" or "legacyedit" ? found.Embeds.Count != 2 :
                PanelLayout.Box(found) is not { } box || !PanelLayout.Same(box, PanelLayout.Build(card, Picture.Banner(card.Banner!).Name, null))))
        { throw new InvalidDataException("trial report readback"); }
        M_Reviewed.Add(_name, found.Id);
        Mark("review." + _name);
    }

    internal async Task ActAsync(IServiceProvider _services, string _action, CancellationToken _ct)
    {
        var s = M_Site;
        var client = _services.GetRequiredService<DiscordSocketClient>();
        var db = _services.GetRequiredService<Database>();
        bool Safe() => s.Started && s.Safe(client) && _services.GetRequiredService<Gateway>().Live;
        if (!Offline && !Safe()) { throw new UnauthorizedAccessException(); }
        if (_action.StartsWith("level.", StringComparison.Ordinal))
        {
            await LevelAsync(db, int.Parse(_action[6..]), _ct);
            return;
        }
        if (_action is "icons.text" or "icons.normal")
        {
            TextOnly = _action == "icons.text";
            if (!Offline) { await (Redraw ?? throw new InvalidOperationException())(); }
            Mark(Offline ? "mock." + _action : _action);
            return;
        }
        if (_action == "say")
        {
            if (Offline) { Mark("mock.say"); }
            else if (Say?.Invoke() != true) { throw new InvalidOperationException(); }
            return;
        }
        if (!M_Used.Add(_action)) { Mark("duplicate.held"); return; }
        if (_action.StartsWith("report.", StringComparison.Ordinal))
        {
            await ReviewReportAsync(client, _action[7..], _ct);
            return;
        }
        if (_action == "birthday")
        {
            var service = new Community(db, s.Settings, new BirthdayClock());
            if (!await service.NotifyAsync((long)s.Guild, async (_, _channel, _users, _token) =>
            {
                var cards = _services.GetRequiredService<CommunityCards>();
                if (Offline)
                {
                    if (await cards.BirthdayAsync(_users.Select(_u => TestServer.Lookup(_u)!).ToArray(), _token) == null)
                    { throw new InvalidDataException(); }
                    Mark("mock.birthday");
                }
                else
                {
                    await DiscordCommunity.CelebrateAsync(client.GetGuild(s.Guild).GetTextChannel((ulong)_channel), _users,
                        TestServer.Lookup, cards, true, Safe, _token, this);
                    Mark("birthday.sent");
                }
            }, _ct)) { throw new InvalidDataException(); }
            return;
        }
        if (_action == "codex" && Options.Codex)
        {
            if (Offline) { Mark("mock.codex", Alerts(s.Master, false, DateTimeOffset.UtcNow).Count()); }
            else { await AlertsAsync(client, _ct); }
            return;
        }
        if (_action.StartsWith("fault.", StringComparison.Ordinal) && Options.Faults)
        {
            var log = _services.GetRequiredService<Diagnostics>();
            var incident = Fault(log, _action[6..]);
            Mark(_action);
            if (incident.State == Recovery.First)
            {
                foreach (var stage in new[] { Recovery.Scheduled, Recovery.Retrying, _action == "fault.retry" ? Recovery.Recovered : Recovery.Failed })
                {
                    if (!Offline) { await Task.Delay(6500, _ct); }
                    incident = log.Transition(incident, stage, stage == Recovery.Scheduled ? 1 : 2);
                }
            }
            return;
        }
        throw new UnauthorizedAccessException();
    }
}
