using Discord;
using Discord.Rest;

namespace DiscordBot.Worker;

internal sealed class Registration
{
    internal static SlashCommandProperties[] CommandsFor(bool _trial, bool _combined = false)
    {
        var prefix = _trial ? "시험-" : "";
        var watch = new SlashCommandBuilder().WithName(prefix + "시청")
            .WithDescription("외부 웹 브라우저에서 유튜브를 동시에 볼 수 있는 실시간 시청 방을 개설합니다.").Build();
        var commands = Commands.GetCommands(prefix).Append(watch);
        if (!_trial || _combined)
        {
            commands = commands.Append(new SlashCommandBuilder().WithName(prefix + "설정")
                .WithDescription("이 서버의 채널과 기능을 나만 보는 패널에서 설정합니다.").Build());
        }
        if (!_trial) { return commands.Append(MusicAccess.Community(0).Command()).ToArray(); }
        // The separate music trial owns its own command and cleanup receipt.
        var result = (_combined ? commands.Append(MusicAccess.Trial(0).Command()) : commands).ToArray();
        foreach (var command in result) { command.DefaultMemberPermissions = (GuildPermission)0; }
        return result;
    }

    internal static bool IsHelp(string _text, ulong _app) => _app != 0 && !string.IsNullOrWhiteSpace(_text) &&
        (_text.TrimEnd() == $"<@{_app}> help" || _text.TrimEnd() == $"<@!{_app}> help");

    internal static Embed Help(bool _trial = false, bool _combined = false, bool _external = false)
    {
        string p = _trial ? "시험-" : "";
        var help = new EmbedBuilder().WithTitle("봇 이용 안내").WithColor(0xf58232)
            .AddField($"음악 전용 채널 · /{p}재생", (_external ? "승인된 공개 음원만 신청하세요.\n" : _combined ? "시험에서는 합성곡만 신청할 수 있습니다.\n" : _trial ? "별도 음악 시험에서 합성곡만 신청할 수 있습니다.\n" : "") +
                "검색 결과는 나만 봅니다. 음성 채널에 들어가 곡을 선택하세요. 봇에 채널 보기·연결·말하기 권한이 필요합니다.\n" +
                (_trial ? "링크 시험 모드에서 " : "") + "YouTube 링크 하나만 보내면 자동 신청됩니다. 설명·첨부·여러 링크는 그대로 남습니다.\n" +
                "같은 음성 채널의 멤버와 지정 관리자가 함께 조작합니다. 저장한 곡은 내 보관함에서 여러 곡씩 추가하거나 삭제할 수 있습니다.")
            .AddField("커뮤니티", $"\u0060/{p}내정보\u0060 나만 보기\n\u0060/{p}랭킹\u0060 · \u0060/{p}생일목록\u0060 기본 공개, 나만 보기 선택 가능")
            .AddField($"함께 시청 · /{p}시청", "초대는 채널에 공개됩니다. 첫 입장은 35초 안에 해 주세요. 링크를 가진 사람도 재생을 조작할 수 있습니다.")
            .AddField("서버 관리자 전용", $"\u0060/{p}생일등록\u0060 · \u0060/{p}생일삭제\u0060 결과는 나만 봅니다. 등록한 생일은 목록과 축하 공지에 표시됩니다.");
        if (!_trial || _combined) { help.AddField($"/{p}설정", "서버 소유자와 관리자만 이 서버의 채널과 기능을 설정합니다. 봇 소유자가 먼저 승인해야 합니다."); }
        return help.Build();
    }

    internal sealed record Remote(ulong App, ulong? Guild, ulong Id, string Name, string Description,
        string Options, ulong Permissions, ApplicationCommandType Type = ApplicationCommandType.Slash)
    {
        internal static Remote Read(RestApplicationCommand _command) =>
            new(_command.ApplicationId, (_command as RestGuildCommand)?.GuildId, _command.Id, _command.Name, _command.Description,
                System.Text.Json.JsonSerializer.Serialize((_command.Options ?? []).Select(_o =>
                    new { _o.Name, _o.Description, _o.Type, Required = _o.IsRequired == true })),
                _command.DefaultMemberPermissions.RawValue, _command.Type);
    }

    internal static Remote Expected(ulong _app, ulong? _guild, ulong _id, SlashCommandProperties _command) =>
        new(_app, _guild, _id, _command.Name.Value, _command.Description.Value,
            System.Text.Json.JsonSerializer.Serialize((_command.Options.GetValueOrDefault() ?? []).Select(_o =>
                new { _o.Name, _o.Description, _o.Type, Required = _o.IsRequired == true })),
            (ulong)_command.DefaultMemberPermissions.GetValueOrDefault());

    internal sealed record Change(string Name, string Action);
    internal static Change[] Preview(ulong _app, Remote[] _rows)
    {
        if (_app == 0 || _rows.Any(_r => _r.App != _app || _r.Guild != null || _r.Id == 0) ||
            _rows.Select(_r => _r.Id).Distinct().Count() != _rows.Length)
        { throw new InvalidDataException(); }
        var actual = _rows.ToDictionary(_r => _r.Name);
        List<Change> result = [];
        foreach (var command in CommandsFor(false))
        {
            var name = command.Name.Value;
            string action = !actual.Remove(name, out var row) ? "추가" :
                row == Expected(_app, null, row.Id, command) ? "유지" : "정의 차이 · 보류";
            result.Add(new(name, action));
        }
        result.AddRange(actual.Select(_p => new Change(_p.Key, "목록 외 · 삭제 금지")));
        return result.ToArray();
    }

    internal async Task VerifyAsync(TestServer _site, Discord.WebSocket.DiscordSocketClient _client, CancellationToken _ct)
    {
        if (!_site.LiveSite || !_site.Online(_client)) { throw new UnauthorizedAccessException(); }
        var options = new RequestOptions { CancelToken = _ct, Timeout = 10000, RetryMode = RetryMode.AlwaysFail };
        Remote[] last = [];
        async Task<Remote[]> ReadAsync() =>
            last = (await _client.Rest.GetGlobalApplicationCommands(options: options)).Select(Remote.Read).ToArray();
        await SyncAsync(_site.App, null, ReadAsync, async _command =>
        {
            if (!_site.AllowGlobalCreate || !_site.Safe(_client)) { throw new UnauthorizedAccessException(); }
            return Remote.Read(await _client.Rest.CreateGlobalCommand(_command, options));
        });
        _site.MusicCommand = last.Single(_c => _c.Name == "재생").Id;
        _site.CommandsReady = true;
    }

    private int M_Running;
    internal async Task SyncAsync(ulong _app, ulong? _guild, Func<Task<Remote[]>> _read,
        Func<SlashCommandProperties, Task<Remote>> _create, bool _combined = false)
    {
        if (_app == 0 || _guild == 0) { throw new UnauthorizedAccessException(); }
        if (Interlocked.Exchange(ref M_Running, 1) != 0) { return; }
        try
        {
            var desired = CommandsFor(_guild.HasValue, _combined).ToDictionary(_c => _c.Name.Value);
            var seen = new Dictionary<string, ulong>();
            void Verify(Remote _row)
            {
                if (_row.Id == 0 || seen.ContainsValue(_row.Id) || !desired.TryGetValue(_row.Name, out var command) ||
                    _row != Expected(_app, _guild, _row.Id, command) || !seen.TryAdd(_row.Name, _row.Id))
                {
                    throw new InvalidDataException("command contract");
                }
            }
            foreach (var row in await _read()) { Verify(row); }
            if (seen.Count == desired.Count) { return; }
            foreach (var pair in desired.Where(_pair => !seen.ContainsKey(_pair.Key)))
            {
                var created = await _create(pair.Value);
                if (created.Name != pair.Key) { throw new InvalidDataException(); }
                Verify(created);
            }
            var issued = seen;
            seen = [];
            foreach (var row in await _read()) { Verify(row); }
            if (issued.Except(seen).Any()) { throw new InvalidDataException("command readback"); }
        }
        finally { Volatile.Write(ref M_Running, 0); }
    }
}
