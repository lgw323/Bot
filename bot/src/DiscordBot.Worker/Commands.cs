using Discord;
using static System.FormattableString;

namespace DiscordBot.Worker;

internal sealed record Person(long Id, string? Name, string? Avatar = null);
internal sealed record Request(string Name, long? Guild, string Server, Person Caller, Func<long, Person?> Resolve,
    Person? Target = null, bool Private = false, int Month = 0, int Day = 0, bool Attach = true, Func<bool>? BirthdayAdmin = null);
internal sealed record Reply(bool Private, string? Text = null, Embed? Card = null, bool Defer = false, CardFile? File = null);

internal sealed class Commands(Community _service, Diagnostics _diagnostics, CommunityCards? _cards = null)
{
    internal static SlashCommandProperties[] GetCommands(string _prefix = "")
    {
        SlashCommandBuilder Create(string _name, string _description) =>
            new SlashCommandBuilder().WithName(_prefix + _name).WithDescription(_description);
        return [
            Create("내정보", "나의 현재 레벨과 경험치 진행도를 확인합니다.").AddOption("user", ApplicationCommandOptionType.User, _prefix == "" ? "…" : "멤버").Build(),
            Create("랭킹", "서버 내 경험치 랭킹 TOP 10을 확인합니다.").AddOption("ephemeral", ApplicationCommandOptionType.Boolean, _prefix == "" ? "…" : "나만 보기").Build(),
            Create("생일목록", "서버에 등록된 생일 목록을 확인합니다.").AddOption("ephemeral", ApplicationCommandOptionType.Boolean, _prefix == "" ? "…" : "나만 보기").Build(),
            Create("생일등록", "[어드민 전용] 멤버의 생일을 등록합니다.").AddOption("user", ApplicationCommandOptionType.User, "생일을 등록할 멤버", true)
                .AddOption("month", ApplicationCommandOptionType.Integer, "월 (1~12)", true).AddOption("day", ApplicationCommandOptionType.Integer, "일 (1~31)", true).Build(),
            Create("생일삭제", "[어드민 전용] 멤버의 생일 정보를 삭제합니다.").AddOption("user", ApplicationCommandOptionType.User, "생일을 삭제할 멤버", true).Build()
        ];
    }

    private static string GetName(Person? _person)
    {
        if (string.IsNullOrWhiteSpace(_person?.Name))
        {
            return "알 수 없는 멤버";
        }
        return Format.Sanitize(_person.Name).Replace("@", "@\u200b");
    }

    private static EmbedBuilder GetEmbed(string _title, string _body) =>
        new EmbedBuilder().WithColor(0xf58232).WithTitle(_title).WithDescription(_body);

    private static Embed GetProfile(Standing _row)
    {
        var person = _row.Person;
        var progressData = _row.Data;
        if (_row.Rank == null)
        {
            return GetEmbed($"{GetName(person)}님의 정보", "아직 활동 기록이 없습니다.").Build();
        }
        int level = progressData.Level;
        var progress = Progress.From(progressData);
        decimal current = progress.Earned, total = progress.Needed;
        double ratio = progress.Ratio;
        int filled = (int)(ratio * 8);
        string bar = new string('■', filled) + new string('□', 8 - filled);
        var card = GetEmbed($"{GetName(person)}님의 정보",
            Invariant($"**레벨 {level}** · 다음 레벨까지 **{total - current:N0} XP**\n`{bar}`  {progress.Percent}"))
            .AddField("현재 레벨 진행도", Invariant($"{current:N0} / {total:N0} XP"), true)
            .AddField("총 누적 경험치", Invariant($"**{progressData.Total:N0} XP**"), true)
            .AddField("서버 순위", $"#{_row.Place} · 계급 {CardArt.Grade(level)}", true)
            .AddField("채팅 활동", Invariant($"약 {CommunityCards.EstimatedCharacters(progressData.Xp):N0}자 · 공백 등 XP 미지급 문자 제외"))
            .AddField("경험치 상세", Invariant($"채팅 {progressData.Xp:N0} XP · 음성 {progressData.Voice:N0} XP"))
            .AddField("음성 채널 누적 체류", $"**{(long)(progressData.Seconds / 3600)}시간 {(int)(progressData.Seconds % 3600 / 60)}분**");
        if (person.Avatar != null && CommunityCards.Allowed().IsMatch(person.Avatar))
        {
            card.WithThumbnailUrl(person.Avatar);
        }
        return card.Build();
    }

    private static IEnumerable<string> GetChunks(IEnumerable<string> _lines, int _limit)
    {
        string page = "";
        foreach (string line in _lines)
        {
            if (page.Length + line.Length + 1 > _limit && page.Length != 0)
            {
                yield return page;
                page = "";
            }
            page += (page.Length > 0 ? "\n" : "") + line;
        }
        if (page.Length > 0)
        {
            yield return page;
        }
    }

    internal static IEnumerable<Embed> GetAnnouncements(List<long> _users) =>
        Announcements(_users).Select(_page => _page.Card);

    internal static IEnumerable<(Embed Card, List<long> Users)> Announcements(List<long> _users)
    {
        int offset = 0;
        foreach (string mentions in GetChunks(_users.Select(_id => $"<@{_id}>"), 3000))
        {
            int count = mentions.Count(_c => _c == '\n') + 1;
            var card = GetEmbed("오늘의 생일", $"오늘은 {mentions.Replace("\n", ", ")} 님의 생일입니다!\n함께 축하해 주세요!").Build();
            yield return (card, _users.GetRange(offset, count));
            offset += count;
        }
    }

    internal async Task HandleAsync(Request _request, Func<Reply, Task> _send, CancellationToken _token)
    {
        var request = _request;
        _token.ThrowIfCancellationRequested();
        if (request.Guild is not > 0)
        {
            await _send(new(true, "이 명령어는 서버 내에서만 사용할 수 있습니다."));
            return;
        }
        long guild = request.Guild.Value;
        try
        {
            switch (request.Name)
            {
                case "내정보":
                    await _send(new(true, Defer: true));
                    var person = _service.IsMaster(request.Caller.Id) && request.Target != null ? request.Target : request.Caller;
                    var profile = _service.Standings(guild, person, true, request.Resolve).Single();
                    var file = !request.Attach || _cards == null ? null : await _cards.ProfileAsync(request.Server, profile, _token);
                    await _send(new(true, Card: GetProfile(profile), File: file));
                    break;
                case "랭킹":
                    await _send(new(request.Private, Defer: true));
                    var ranking = _service.Standings(guild, request.Private ? request.Caller : null, false, request.Resolve);
                    var board = !request.Attach || _cards == null || ranking.Count == 0 ? null : await _cards.RankingAsync(request.Server, [.. ranking], _token);
                    string lines = string.Concat(ranking.Select(_row =>
                        Invariant($"**{_row.Rank}위**  {GetName(_row.Person)} · 레벨 {_row.Data.Level} ({_row.Data.Total:N0} XP)\n")));
                    await _send(new(request.Private, Card: GetEmbed($"{request.Server} · 경험치 상위 10명",
                        lines.Length > 0 ? lines : "이 서버에 경험치가 기록된 유저가 없습니다.").Build(), File: board));
                    break;
                case "생일목록":
                    var today = _service.Today;
                    string BirthdayLine(Member _row)
                    {
                        string when = _row.IsDue(today) ? "오늘" : Enumerable.Range(1, 7).Any(_n => _row.IsDue(today.AddDays(_n))) ? "7일 이내" : "";
                        string tag = when.Length == 0 ? "" : $"  ·  **{when}**";
                        return $"`{_row.Month:00} / {_row.Day:00}`  **{GetName(request.Resolve(_row.User))}**{tag}";
                    }
                    for (int offset = 0; ; offset += 100)
                    {
                        _token.ThrowIfCancellationRequested();
                        var rows = offset == 0
                            ? await Task.Run(() => _service.GetBirthdays(guild), _token).WaitAsync(TimeSpan.FromSeconds(2), _token)
                            : _service.GetBirthdays(guild, offset);
                        if (offset == 0 && rows.Count == 0)
                        {
                            await _send(new(true, "아직 등록된 생일이 없어요."));
                        }
                        foreach (string body in GetChunks(rows.Select(BirthdayLine), 3500))
                        {
                            await _send(new(request.Private, Card: GetEmbed("생일 목록", body).WithFooter("월 / 일  ·  한국 시간 기준").Build()));
                        }
                        if (rows.Count < 100)
                        {
                            return;
                        }
                    }
                case "생일등록":
                case "생일삭제":
                    if (!_service.IsMaster(request.Caller.Id) && request.BirthdayAdmin?.Invoke() != true)
                    {
                        await _send(new(true, "생일 등록과 삭제는 관리자 권한이 필요합니다."));
                        return;
                    }
                    bool register = request.Name == "생일등록";
                    if (request.Target is not { } target)
                    {
                        await _send(new(true, "입력값을 확인해 주세요."));
                        return;
                    }
                    if (register && !Member.IsDate(request.Month, request.Day))
                    {
                        await _send(new(true, "올바른 날짜를 입력해 주세요."));
                        return;
                    }
                    await _send(new(true, Defer: true));
                    bool changed = await _service.SetBirthdayAsync(request.Caller.Id, guild, target.Id,
                        register ? (request.Month, request.Day) : null, _token, request.BirthdayAdmin);
                    string name = GetName(target);
                    await _send(new(true, register
                        ? $"{name}님의 생일을 {request.Month}월 {request.Day}일로 등록했습니다. 생일 목록과 공개 축하에 표시됩니다."
                        : changed ? $"{name}님의 생일은 더 이상 목록에 표시되지 않습니다." : $"{name}님의 등록된 생일 정보가 없습니다."));
                    break;
                default:
                    throw new ArgumentException("command");
            }
        }
        catch (Exception error) when (error is InvalidDataException or Microsoft.Data.Sqlite.SqliteException or TimeoutException)
        {
            _diagnostics.Report(error, Operation.Command, Guid.NewGuid());
            await _send(new(true, "요청을 처리하지 못했습니다. 잠시 후 다시 시도해 주세요."));
        }
    }
}
