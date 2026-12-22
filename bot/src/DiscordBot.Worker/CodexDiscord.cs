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

    private static string Plain(string _value)
    {
        string text = Regex.Replace(_value, @"https?://\S+", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"(?<!\d)\.|\.(?!\d)|[^\p{L}\p{N}\p{M} .%+,!'’():/-]", " ");
        text = Regex.Replace(text, " +", " ").Trim();
        return text.Length > 180 ? text[..179] + "…" : text;
    }

    internal static CodexMessage Build(CodexCase _case, CodexDelivery _job, ulong _owner, DateTimeOffset _now, string? _panel = null)
    {
        var item = _case.Current;
        string? url = CodexSource.Link(item.Url);
        string source = url switch
        {
            _ when item.External && item.Confirmed == null => "외부 계정 관측",
            _ when url?.StartsWith("https://x.com/thsottiaux/", StringComparison.OrdinalIgnoreCase) == true => "Tibo · 관계자 발언",
            _ when url?.StartsWith("https://x.com/OpenAI/", StringComparison.OrdinalIgnoreCase) == true ||
                url?.Contains("openai.com/", StringComparison.Ordinal) == true => "OpenAI · 공식 발표",
            _ => "Codex Reset · 커뮤니티 분류"
        };
        bool urgent = _job.Action is CodexAction.OneHour or CodexAction.SixHours || item.Deadline <= _now.AddHours(1);
        var (title, body, color) = item.Kind switch
        {
            CodexKind.Watch when _job.Action == CodexAction.Change => ("사용량 리셋 기한 변경", "예고 기한 정보가 바뀌었습니다.", 0x939BA8u),
            CodexKind.Watch when urgent => ("사용량 리셋 임박", "남은 사용량을 확인하세요.", 0xED4245u),
            CodexKind.Watch => ("사용량 리셋 예고", "사용량 초기화가 예고됐습니다.", 0xF58B37u),
            CodexKind.Closed => ("리셋 예고 종료", "예고가 만료되었거나 더 이상 유효하지 않습니다. 남은 알림을 취소했습니다.", 0x939BA8u),
            CodexKind.Statement => ("사용량 리셋 완료 발언", "관계자가 리셋 완료를 알렸습니다. 외부 관측은 아직 없습니다.", 0x35B77Cu),
            CodexKind.Pending => ("리셋 진행 소식", "관계자 발언이 있습니다. 외부 확인을 기다리고 있습니다.", 0xF58B37u),
            CodexKind.Observed => ("사용량 리셋 관측", "외부 계정에서 사용량 초기화가 관측됐습니다.", 0x35B77Cu),
            CodexKind.Confirmed => ("사용량 리셋 완료 발표", "리셋 완료 소식이 확인됐습니다.", 0x35B77Cu),
            CodexKind.Verified => ("사용량 리셋 확인", "Codex Reset이 리셋으로 분류했습니다.", 0x35B77Cu),
            CodexKind.BankAnnounced => ("Banked Reset 예고", "저장해 두고 쓸 수 있는 리셋 지급이 예고됐습니다.", 0xE4B340u),
            CodexKind.BankArriving => ("Banked Reset 지급 중", "저장형 리셋이 순차 지급 중입니다.", 0xE4B340u),
            CodexKind.BankAvailable => ("Banked Reset 사용 가능", "저장형 리셋이 사용 가능 상태로 확인됐습니다.", 0xE4B340u),
            CodexKind.Boost => ("사용량 한도 확대", "추가 사용량 혜택이 등록됐습니다.", 0xE4B340u),
            CodexKind.Unlock => ("추가 혜택 공개", "새로운 이용 혜택이 등록됐습니다.", 0xE4B340u),
            _ => ("추가 크레딧", "크레딧 혜택이 등록됐습니다.", 0xE4B340u)
        };
        var embed = new EmbedBuilder().WithTitle("Codex " + title).WithColor(color)
            .WithDescription(body + "\n" + source)
            .WithFooter("KST  ·  개인 적용 여부는 사용량에서 확인  ·  " + _job.Receipt);
        void AddTime(string _label, DateTimeOffset _at) =>
            embed.AddField(_label, _at.ToOffset(TimeSpan.FromHours(9)).ToString("M월 d일 HH:mm"), true);
        if (_case.Announced is { } announced) { AddTime("예고 발표", announced); }
        if (item.Observed is { } observation) { AddTime("외부 관측", observation); }
        if (item.Confirmed is { } confirmation) { AddTime("완료 발표", confirmation); }
        if (item.Observed == null && item.Confirmed == null && item.Kind is not (CodexKind.Watch or CodexKind.Closed))
        {
            AddTime(item.External ? "외부 관측 기록" : "기록 시각", item.At);
        }
        if (item.Kind == CodexKind.Watch)
        {
            if (item.Deadline is { } deadline && deadline > _now)
            {
                var local = deadline.ToOffset(TimeSpan.FromHours(9));
                embed.AddField("예고 기한 (KST)", $"{local:M월 d일 HH:mm} · <t:{deadline.ToUnixTimeSeconds()}:R>");
            }
            else { embed.AddField("예고 기한", "명확한 기한 없음 · 예약 알림 없음"); }
            embed.AddField("확인 사항", "예고보다 일찍 초기화될 수 있습니다. 남은 사용량을 확인하세요.");
        }
        if ((!item.Reset || item.Kind == CodexKind.Pending) && Plain(item.Summary) is { Length: > 0 } detail) { embed.AddField(item.Reset ? "발언 발췌" : "혜택과 대상 · 원문 발췌", detail); }
        var buttons = new ComponentBuilder();
        if (url != null) { buttons.WithButton("원문 확인", style: ButtonStyle.Link, url: url); }
        buttons.WithButton("사용량 확인", style: ButtonStyle.Link, url: C_Usage)
            .WithButton("Data: codex-reset.com", style: ButtonStyle.Link, url: CodexSource.C_Site);
        if (_panel != null) { buttons.WithButton("감시 상태", style: ButtonStyle.Link, url: _panel); }
        bool silent = _job.Action == CodexAction.Edit || item.Kind == CodexKind.BankArriving;
        return new(silent ? "" : $"<@{_owner}>", silent ? AllowedMentions.None : new AllowedMentions(null) { UserIds = [_owner] },
            new(embed.Build(), buttons.Build()));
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
        var messages = await Channel().GetMessagesAsync(100, options: Options(_token)).FlattenAsync();
        return messages.FirstOrDefault(_m => _m.Author.Id == _client.CurrentUser.Id &&
            _m.Embeds.Any(_e => _e.Footer?.Text?.EndsWith(" ·  " + _receipt, StringComparison.Ordinal) == true))?.Id;
    }

    public async Task<ulong> PublishAsync(CodexMessage _message, ulong? _edit, CancellationToken _token)
    {
        var channel = Channel();
        if (_edit is ulong id)
        {
            await channel.ModifyMessageAsync(id, _p =>
            {
                _p.Content = "";
                _p.Embed = _message.Card.Embed;
                _p.Components = _message.Card.Components!;
                _p.AllowedMentions = AllowedMentions.None;
            }, Options(_token));
            return id;
        }
        return (await channel.SendMessageAsync(_message.Text, embed: _message.Card.Embed, options: Options(_token),
            allowedMentions: _message.Mentions, components: _message.Card.Components)).Id;
    }
}
