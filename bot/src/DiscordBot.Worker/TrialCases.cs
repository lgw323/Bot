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
                mention ? raw.Mentions : AllowedMentions.None, new(embed, raw.Card.Components)), edit);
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
            if (edit == 0)
            {
                var row = await channel.SendMessageAsync(message.Text, embed: message.Card.Embed, components: message.Card.Components,
                    allowedMentions: message.Mentions, options: Request(_ct),
                    flags: message.Text.Contains("<@", StringComparison.Ordinal) ? MessageFlags.None : MessageFlags.SuppressNotification);
                Own(row);
                sent.Add(row);
                Mark("codex.send");
            }
            else
            {
                var row = sent[edit - 1];
                if (!Owns(row)) { throw new UnauthorizedAccessException(); }
                await row.ModifyAsync(_m =>
                {
                    _m.Content = message.Text;
                    _m.Embed = message.Card.Embed;
                    _m.Components = message.Card.Components;
                    _m.AllowedMentions = AllowedMentions.None;
                }, Request(_ct));
                sent.Add(row);
                Mark("codex.edit");
            }
            await Task.Delay(1400, _ct);
        }
        Mark("codex.done");
    }

    private readonly HashSet<string> M_Used = [];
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
