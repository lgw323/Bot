using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;

namespace DiscordBot.Worker;

internal sealed record CodexRoute(DiscordBinding Binding, ulong Guild, ulong Channel, DirectoryInfo Root)
{
    internal ulong Owner => (ulong)Binding.Settings.Master;

    internal bool Allows(ulong _guild, ulong _channel, ulong _user, bool _bot, bool _text) =>
        Guild > 5 && Channel > 5 && Binding.Settings.Master > 5 && _guild == Guild && _channel == Channel &&
        _user == Owner && !_bot && _text && Channel != Owner && Guild != Channel && Guild != Owner &&
        Binding.AdminChannel > 5 && Binding.LogChannel > 5 && (ulong)Binding.AdminChannel != Channel &&
        (ulong)Binding.LogChannel != Channel && !Binding.Settings.Music.Values.Contains((long)Channel) &&
        !Binding.Settings.Birthdays.Values.Contains((long)Channel);
}

internal sealed record CodexMessage(string Text, AllowedMentions Mentions, Card Card)
{
    internal const string C_Usage = "https://chatgpt.com/codex/settings/usage";

    internal const string C_Title = "Codex · 혜택 알림";
    internal const string C_Footer = "KST  ·  개인 적용 여부는 사용량에서 확인  ·  ";

    internal static bool Matches(IMessage _row, ulong _app, ulong _channel, string _receipt)
    {
        if (_row.Author.Id != _app || _row.Channel.Id != _channel || _row.Source != MessageSource.Bot ||
            !Regex.IsMatch(_receipt, @"\A[a-f0-9]{16}\z")) { return false; }
        var legacy = _row.Embeds.ToArray() is [var embed] && embed.Title?.StartsWith("Codex ", StringComparison.Ordinal) == true
            ? embed.Footer?.Text : null;
        if ((legacy ?? PanelLayout.Footer(_row, C_Title)) != C_Footer + _receipt) { return false; }
        var controls = PanelLayout.Controls(PanelLayout.Rows(_row)).ToArray();
        return controls.Length is >= 2 and <= 4 && controls.All(_c => _c is ButtonComponent { Style: ButtonStyle.Link }) &&
            controls.Cast<ButtonComponent>().Any(_b => _b.Url == C_Usage) &&
            controls.Cast<ButtonComponent>().Any(_b => _b.Url == CodexSource.C_Site);
    }

    internal Task<IUserMessage> SendAsync(IMessageChannel _channel, IUserMessage? _old, bool _attach,
        RequestOptions _options, MessageFlags _flags = MessageFlags.None)
    {
        var body = Card.Embed.ToEmbedBuilder().WithTitle(C_Title);
        if (Text.Length > 0) { body.WithDescription(Text + "\n" + body.Description); }
        return ChannelMessage.WriteAsync(_channel, _old, Card with { Embed = body.Build() }, _attach, _options, Mentions, _flags);
    }

    private static string Plain(string _value)
    {
        string text = Regex.Replace(_value, @"(?:https?://|www\.)\S+|(?m:^[ \t]*[-+]+[ \t]+)", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"(?<!\d)\.|\.(?!\d)|[^\p{L}\p{N}\p{M} .%+,!'’():/-]", " ");
        text = Regex.Replace(text, " +", " ").Trim().TrimStart('-', '+', ' ');
        return text.Length > 180 ? text[..179] + "…" : text;
    }

    internal static CodexMessage Build(CodexCase _case, CodexDelivery _job, ulong _owner, DateTimeOffset _now, string? _panel = null)
    {
        var item = _case.Current;
        string? url = CodexSource.Link(item.Url);
        string source = url switch
        {
            _ when item.External && item.Confirmed == null => "외부 계정 관측",
            _ when url != null && Regex.IsMatch(url, @"^https://(?:x|twitter)\.com/thsottiaux/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) => "Tibo · 관계자 발언",
            _ when url != null && Regex.IsMatch(url, @"^https://(?:x|twitter)\.com/OpenAI/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                url?.Contains("openai.com/", StringComparison.Ordinal) == true => "OpenAI · 공식 발표",
            _ => "Codex Reset · 커뮤니티 분류"
        };
        const uint C_Orange = 0xff9148, C_Gold = 0xffc65c, C_Green = 0x63e1b2;
        var action = _job.Action == CodexAction.Edit && _case.DeadlineEdit ? CodexAction.Change :
            _job.Action == CodexAction.Edit
                ? _case.History.LastOrDefault(_h => _h.Receipt == _job.Receipt && _h.Action != CodexAction.Edit)?.Action
                : _job.Action;
        var (key, title, body, color) = item.Kind switch
        {
            CodexKind.Watch when action == CodexAction.Change => ("change", "리셋 기한 변경", "새 기한에 맞춰 남은 예약을 조정했습니다.", C_Orange),
            CodexKind.Watch when action == CodexAction.OneHour => ("one", "리셋 임박 · 마지막 알림", "", 0xff6359u),
            CodexKind.Watch when action == CodexAction.SixHours => ("six", "리셋 임박 · 사용량 확인", "", C_Orange),
            CodexKind.Watch => ("watch", "사용량 리셋 예고", "", C_Orange),
            CodexKind.Closed => ("closed", "리셋 예고 종료", "예고가 만료되었거나 철회됐습니다.", 0xa3abb6u),
            CodexKind.Statement => ("statement", "리셋 완료 발언", "관계자 발언 단계입니다. 외부 관측은 아직 없습니다.", C_Green),
            CodexKind.Pending => ("pending", "리셋 진행 소식", "진행 발언이 나왔습니다. 완료 여부를 확인하고 있습니다.", C_Orange),
            CodexKind.Observed => ("seen", "외부 계정 리셋 관측", "다른 계정에서 초기화가 관측됐습니다.", C_Green),
            CodexKind.Confirmed => ("done", "초기화 완료 발표", "내 계정 반영 여부는 직접 확인해 주세요.", C_Green),
            CodexKind.Verified => ("done", "사용량 리셋 확인", "Codex Reset이 리셋으로 분류했습니다.", C_Green),
            CodexKind.BankAnnounced => ("bank", "Banked Reset 예고", "저장해 두고 쓸 수 있는 리셋 지급이 예고됐습니다.", C_Gold),
            CodexKind.BankArriving => ("arriving", "Banked Reset 지급 중", "저장형 리셋을 순차 지급하고 있습니다.", C_Gold),
            CodexKind.BankAvailable => ("grant", "Banked Reset 사용 가능", "저장형 리셋을 사용할 수 있다는 소식입니다.", C_Gold),
            CodexKind.Boost => ("boost", "사용량 한도 확대", "", C_Orange),
            CodexKind.Unlock => ("benefit", "추가 혜택 공개", "", C_Gold),
            CodexKind.Credits => ("benefit", "추가 크레딧", "지급 대상과 이용 조건을 원문에서 확인하세요.", C_Gold),
            _ => throw new InvalidDataException()
        };
        string detail = Plain(item.Summary);
        if (item.Kind == CodexKind.Boost)
        {
            // Highlight a single explicit usage multiplier, never a date, a price or a predicted value.
            var factors = Regex.Matches(item.Summary,
                @"(?<![\w.,/+-])(?:[2-9]|[1-9][0-9]{1,2}|[1-9][0-9]{0,2}\.\d{1,2})\s*(?:[x×](?=\s+(?:codex\s+)?(?:usage|limits?|rate|capacity)\b)|배(?=\s*(?:증가|확대|상향)))",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (factors.Count == 1 && !Regex.IsMatch(item.Summary, @"[?？]|\b(?:not|maybe|could|rumor|up to|prediction)\b|예상|추정|최대|아님",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                title += " · " + factors[0].Value.Trim();
            }
        }
        static string Kst(DateTimeOffset _at) => _at.ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd HH:mm 'KST'");
        bool watch = item.Kind == CodexKind.Watch;
        string icon = key switch
        {
            "done" => "✅",
            "closed" => "⏹️",
            "seen" => "🔎",
            "one" => "⚠️",
            "watch" or "six" or "change" => "🕒",
            _ => "📢"
        };
        var embed = new EmbedBuilder().WithTitle("Codex " + title).WithColor(color)
            .WithDescription($"## {icon} {title}" + (body.Length > 0 ? "\n" + body : ""))
            .WithFooter(C_Footer + _job.Receipt);
        if (watch)
        {
            if (action == CodexAction.Change && _case.PreviousDeadline is { } before)
            {
                embed.AddField("이전 기한", Kst(before), true);
            }
            string headline = action switch
            {
                CodexAction.Change => "새 기한",
                CodexAction.OneHour => "마지막 알림",
                CodexAction.SixHours => "사용량 확인",
                _ => "예고 기한"
            };
            embed.WithDescription($"## {icon} {headline}" +
                (item.Deadline is { } deadline && deadline > _now ?
                    $"  <t:{deadline.ToUnixTimeSeconds()}:R>\n{Kst(deadline)}까지 · 조기 초기화 가능" :
                    "\n기한 미정 · 예약 알림 없음"));
        }
        List<(DateTimeOffset At, string Label)> times = [];
        if ((_case.FirstAnnounced ?? _case.Announced) is { } announced) { times.Add((announced, "최초 예고")); }
        if (item.Observed is { } observation) { times.Add((observation, "외부 관측")); }
        if (item.Confirmed is { } confirmation) { times.Add((confirmation, "완료 발표")); }
        if (item.Observed == null && item.Confirmed == null && item.Kind != CodexKind.Closed &&
            (!watch || times.Count == 0 || action == CodexAction.Change && item.At != times[0].At))
        {
            times.Add((item.At, item.External ? "외부 관측" : action == CodexAction.Change ? "변경 발표" : "기록 시각"));
        }
        embed.AddField(watch ? "발표" : "출처", source, true);
        if (times.Count > 0)
        {
            foreach (var time in times.OrderBy(_e => _e.At))
            {
                embed.AddField(time.Label, Kst(time.At), true);
            }
        }
        if (detail.Length > 0 && !item.Reset)
        {
            embed.AddField("혜택과 대상 · 원문 발췌", detail);
        }
        var buttons = new ComponentBuilder();
        buttons.WithButton("내 사용량", style: ButtonStyle.Link, emote: new Emoji("📊"), url: C_Usage);
        if (url != null) { buttons.WithButton("원문", style: ButtonStyle.Link, emote: new Emoji("🔗"), url: url); }
        buttons.WithButton("Codex Reset", style: ButtonStyle.Link, url: CodexSource.C_Site);
        if (_panel != null) { buttons.WithButton("감시", style: ButtonStyle.Link, emote: new Emoji("🎯"), url: _panel); }
        bool silent = _job.Action == CodexAction.Edit || item.Kind == CodexKind.BankArriving;
        return new(silent ? "" : $"<@{_owner}>", silent ? AllowedMentions.None : new AllowedMentions(null) { UserIds = [_owner] },
            new(embed.Build(), buttons.Build()) { Panel = true, Banner = "alert-" + key });
    }
}

internal interface ICodexChannel
{
    Task ValidateAsync(CancellationToken _token);
    Task<ulong?> FindAsync(string _receipt, CancellationToken _token);
    Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token);
}

internal sealed partial class CodexDiscord(DiscordSocketClient _client, CodexRoute _route, Gateway? _gateway = null) : ICodexChannel
{
    private static RequestOptions Options(CancellationToken _token) =>
        new() { Timeout = 5000, CancelToken = _token, RetryMode = RetryMode.AlwaysFail };

    private SocketTextChannel Channel()
    {
        var guild = _client.GetGuild(_route.Guild);
        if (_gateway?.Live == false || _client.ConnectionState != ConnectionState.Connected || guild == null ||
            guild.GetChannel((ulong)_route.Binding.AdminChannel) is not SocketTextChannel ||
            _route.Binding.LogChannel is not { } log || guild.GetChannel((ulong)log) is not SocketTextChannel ||
            guild.GetChannel(_route.Channel) is not SocketTextChannel channel || channel.GetType() != typeof(SocketTextChannel) ||
            channel.GetPermissionOverwrite(guild.EveryoneRole)?.ViewChannel != PermValue.Deny ||
            channel.PermissionOverwrites.Any(_o => _o.Permissions.ViewChannel == PermValue.Allow &&
                (_o.TargetType != PermissionTarget.User || _o.TargetId != guild.CurrentUser.Id && _o.TargetId != _route.Owner)) ||
            !DiscordBinding.Allows(guild.CurrentUser.GetPermissions(channel), false))
        {
            throw new UnauthorizedAccessException();
        }
        return channel;
    }

    public async Task ValidateAsync(CancellationToken _token)
    {
        var channel = Channel();
        var user = await _client.Rest.GetGuildUserAsync(_route.Guild, _route.Owner, Options(_token));
        if (user == null || !_route.Allows(channel.Guild.Id, channel.Id, user.Id, user.IsBot, true) ||
            !user.GetPermissions(channel).ViewChannel) { throw new UnauthorizedAccessException(); }
    }

    public async Task<ulong?> FindAsync(string _receipt, CancellationToken _token)
    {
        var channel = Channel();
        var messages = await channel.GetMessagesAsync(100, options: Options(_token)).FlattenAsync();
        return messages.SingleOrDefault(_m => CodexMessage.Matches(_m, _client.CurrentUser.Id, channel.Id, _receipt))?.Id;
    }

    public async Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token)
    {
        var channel = Channel();
        IUserMessage? old = null;
        if (_edit is ulong id)
        {
            old = await ((IMessageChannel)channel).GetMessageAsync(id, CacheMode.AllowDownload, Options(_token)) as IUserMessage;
            if (old == null) { throw new FileNotFoundException("missing Codex notification"); }
            string receipt = _message.Card.Embed.Footer!.Value.Text[CodexMessage.C_Footer.Length..];
            if (old.Id != id || !CodexMessage.Matches(old, _client.CurrentUser.Id, channel.Id, receipt))
            {
                throw new InvalidDataException("Codex notification receipt");
            }
        }
        channel = Channel();
        var row = await _message.SendAsync(channel, old, channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token));
        return row.Id;
    }
}
