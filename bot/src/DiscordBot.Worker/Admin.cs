using System.Text.Json;
using System.Text.RegularExpressions;
using Discord;

namespace DiscordBot.Worker;

internal sealed record Backup(string Result, string Point, string Next, string Retry, string Goal, string Deployment)
{
    internal PanelCheck[] Checks { get; init; } = Stages("", "미확인", false);
    internal string Steps => $"생성 {Checks[0].State} → 원격 게시 {Checks[1].State}\n복원 검증 {Checks[2].State} → 보존 정리 {Checks[3].State}";

    private static PanelCheck[] Stages(string _phase, string _result, bool _verified)
    {
        string[] labels = ["백업 생성", "원격 저장", "복원 검증", "보존 정리"];
        int active = _phase switch { "snapshot" => 0, "publish" => 1, "verify" => 2, "rotation" => 3, _ => -1 };
        PanelCheck Stage(int _i)
        {
            string status = _verified && (_i < 3 || active == 3) || active >= 2 && _i < active && _result != "성공" ? "확인" :
                _i != active ? "미확인" : _result == "실행 중" ? "진행 중" :
                _result.Contains("실패", StringComparison.Ordinal) ? "실패" : "미확인";
            return new(labels[_i], status);
        }
        return [Stage(0), Stage(1), Stage(2), Stage(3)];
    }

    internal BackupSignal? Signal { get; init; }
    internal string? Attempted { get; init; }
    internal string LastSuccess { get; init; } = "미확인";
    internal string Verified { get; init; } = "미확인";
    internal DateTimeOffset? PointAt { get; init; }
    internal DateTimeOffset? VerifiedAt { get; init; }
    internal DateTimeOffset? NextAt { get; init; }
    internal long Age { get; init; } = -1;
    internal static Backup Unknown { get; } = new("미확인", "미확인", "미확인", "미확인", "미확인", "미확인");

    // summary.json is a projection, not a restore receipt. Timer evidence is collected separately.
    internal static Backup Read(string _json, long _observed, long _now, long? _next, bool _timerActive)
    {
        if (_now - _observed is < 0 or > 60 || System.Text.Encoding.UTF8.GetByteCount(_json) > 4096)
        {
            return Unknown;
        }
        try
        {
            using var doc = JsonDocument.Parse(_json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 6 });
            var row = doc.RootElement;
            JsonElement Get(string _key) => row.TryGetProperty(_key, out var value) ? value : default;
            double Number(string _key) => Get(_key) is { ValueKind: JsonValueKind.Number } number &&
                number.TryGetDouble(out var value) && value is > 0 and < 4102444800 ? value : 0;
            string Stamp(double _time) => DateTimeOffset.FromUnixTimeSeconds((long)_time)
                .ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd HH:mm:ss 'KST'");
            double data = Number("data"), verified = Number("verified"), due = Number("due"), attempted = Number("attempted");
            double success = Number("success");
            bool valid = data > 0 && data <= verified && verified <= _observed;
            bool known = attempted > 0 && attempted <= _observed;
            string status = known && Get("status") is { ValueKind: JsonValueKind.String } state ? state.GetString()! : "";
            string phase = Get("phase") is { ValueKind: JsonValueKind.String } step ? step.GetString()! : "";
            long period = Get("daily").ValueKind == JsonValueKind.True ? 86400 : 43200;
            long offset = (period == 86400 ? 14400 : 0) - 32400;
            long slot = (_now - offset) / period * period + offset;
            bool waiting = status == "waiting" && attempted >= slot && due > 0 && _now <= due + 180;
            string result = status switch
            {
                "success" when attempted >= slot && _now - slot >= 1800 && (!valid || data < slot) => "이번 예약 복원 검증 미확인",
                "success" when valid => "성공",
                "success" => "복원 검증 미확인",
                "running" when _now - attempted <= 210 => "실행 중",
                "running" or "failed" or "waiting" => phase switch
                {
                    "publish" => "원격 게시 실패",
                    "verify" => "복원 검증 실패",
                    _ => "백업 실패"
                },
                _ => "미확인"
            };
            if (status == "waiting") { result += waiting ? " · 재시도 대기" : " · 재시도 결과 미확인"; }
            string next = _timerActive && _next is > 0 and < 4102444800
                ? _next > _now ? Stamp(_next.Value) : "예약 시각 경과 · 실행 미확인" : "미확인";
            if (_timerActive && _next > _now && Get("daily").ValueKind is JsonValueKind.False or JsonValueKind.True or JsonValueKind.Undefined)
            {
                if (status == "success" && attempted < slot && _now - slot >= 900 && (!valid || data < slot))
                {
                    next += " · 직전 예약 누락";
                }
            }
            return new(result, valid ? Stamp(data) : "미확인", next,
                waiting ? $"예약 · {Stamp(due)}" : status == "waiting" ? "기한 경과 또는 미확인" :
                    status is "success" or "failed" ? "대기 없음" : "미확인",
                !valid ? "미확인" : _now - data >= 90000 ? "복구 목표 도달 또는 초과" : "목표 이내",
                !valid ? "미확인" : _now - data < 21600 ? "시간 조건 충족" : "시간 조건 미충족")
            {
                Checks = known && result != "미확인" && !result.Contains("검증 미확인", StringComparison.Ordinal) ?
                    Stages(phase, result, result == "성공" && verified >= attempted) : Unknown.Checks,
                Attempted = known ? Stamp(attempted) : null,
                LastSuccess = success > 0 && success <= _observed ? Stamp(success) : "미확인",
                Verified = valid ? Stamp(verified) : "미확인",
                PointAt = valid ? DateTimeOffset.FromUnixTimeSeconds((long)data) : null,
                VerifiedAt = valid ? DateTimeOffset.FromUnixTimeSeconds((long)verified) : null,
                NextAt = _timerActive && _next > _now && _next < 4102444800 && !next.Contains("누락", StringComparison.Ordinal)
                    ? DateTimeOffset.FromUnixTimeSeconds(_next.Value) : null,
                Age = valid ? (long)(_now - data) : -1,
                Signal = known ? BackupSignal.Read(row, status, phase, (long)attempted, valid ? (long)verified : 0,
                    valid ? (long)data : 0, waiting ? (long)due : 0) : null
            };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return Unknown;
        }
    }
}

internal sealed record BotSnapshot(string Usage, string Version, int Latency, bool Registered, string Recent)
{
    internal bool? MusicReady { get; init; }
    internal TimeSpan? Uptime { get; init; }
    internal double? Cpu { get; init; }
    internal double? IntervalCpu { get; init; }
    internal TimeSpan? ProcessorTime { get; init; }
    internal double? Rss { get; init; }
    internal DateTimeOffset Observed { get; init; } = DateTimeOffset.UtcNow;
    internal string Duration => Uptime is { } up ? $"{up.Days}일 {up.Hours}시간 {up.Minutes}분" : "미확인";

    internal static BotSnapshot Capture(int _latency, bool _registered, Incident? _latest, string? _release = null)
    {
        string usage = "CPU · RSS 수집 실패";
        TimeSpan? uptime = null, processor = null;
        double? cpu = null, rss = null;
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var elapsed = DateTime.UtcNow - process.StartTime.ToUniversalTime();
            processor = process.TotalProcessorTime;
            double percent = 100 * processor.Value.TotalSeconds / Math.Max(1, elapsed.TotalSeconds);
            uptime = elapsed;
            cpu = percent;
            rss = process.WorkingSet64 / 1048576.0;
            usage = $"RSS {rss:F1} MiB\nCPU 평균 {cpu:F1}% · 1코어 기준";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Unavailable process metrics must not hide the operational status.
        }
        string version = _release == null ? typeof(Panel).Assembly.GetName().Version?.ToString() ?? "미확인" :
            System.Text.RegularExpressions.Regex.IsMatch(_release, @"\Ar-[0-9a-f]{16}-[0-9a-f]{16}\z") ? _release : "미확인";
        return new(usage, version, _latency, _registered,
            _latest == null ? "기록 없음" : $"{Admin.Caption(_latest)} · {Admin.Result(_latest)} · {_latest.KoreanTime:MM.dd HH:mm:ss} KST")
        { Uptime = uptime, ProcessorTime = processor, Cpu = cpu, Rss = rss };
    }
}

internal sealed record Card(Embed Embed, MessageComponent? Components = null)
{
    internal string? Banner { get; init; }
    internal bool Panel { get; init; }
    internal bool Report { get; init; }
    internal bool HasTrend { get; init; }
    internal PanelBody? Body { get; init; }
    internal Picture? Trend { get; init; }
}
internal static partial class Admin
{
    internal const string C_Denied = "이 버튼을 사용할 권한이 없습니다.";
    internal const string C_Expired = "확인이 만료되었거나 이미 처리되었습니다. 제어판에서 다시 확인해 주세요.";
    internal static readonly Dictionary<string, string> S_Menu = new()
    {
        ["bot"] = "봇 상태",
        ["backup"] = "백업 상태",
        ["update"] = "배포 상태",
        ["manual"] = "수동 요청"
    };

    internal static Card Panel(string _key, Backup _backup, bool? _blocked, bool? _pending, bool _connected, bool _simulate = false, string? _nonce = null, string _database = "미확인", string _watch = "미확인",
        BotSnapshot? _bot = null, string _update = "미확인", string _manual = "미확인", string? _inbox = null, string? _outcome = null, DateTimeOffset? _now = null, bool _restored = false,
        ReleaseStatus? _release = null, DateTimeOffset? _observed = null)
    {
        var embed = new EmbedBuilder().WithTitle(PanelLayout.C_Title).WithDescription($"**{S_Menu[_key]}**")
            .WithColor(0xf58232).WithFooter((_simulate ? "개발 시험 · 합성 상태 · 모의 요청 전용" : "조회 전용") + (_nonce == null ? "" : " · 패널: " + _nonce));
        PanelBody? body = null;
        string? banner = null;
        switch (_key)
        {
            case "bot":
                bool stale = _bot == null || ((_now ?? _bot.Observed) - _bot.Observed).TotalSeconds is < 0 or > 60;
                banner = stale ? "pending" : _database == "장애" ? "database" :
                    !_connected || _database != "정상" || _watch != "정상" || _bot?.Registered != true || _bot.MusicReady != true || _bot.Latency <= 0 ||
                    _bot.Cpu == null || _bot.Rss == null ? "pending" : _restored ? "restored" : "online";
                string connection = _bot != null && stale ? "관측 지연 · 재확인 필요" : _connected ? "연결됨" : "연결 미확인";
                embed.WithColor(banner switch { "database" => 0xff7764u, "pending" => 0xffc16au, "restored" => 0x63e1b2u, _ => 0xff9148u });
                string recovery = banner == "restored" ? "복구 확인 · " : "";
                string music = stale ? "미확인" : _bot?.MusicReady switch { true => "준비 완료", false => "준비 전", _ => "미확인" };
                body = PanelBody.Bot(_bot, stale, _connected, _database, _watch, music, recovery);
                embed.WithDescription($"## {recovery}Discord {connection}\n가동 **{_bot?.Duration ?? "미확인"}**  ·  음악 **{music}**")
                    .AddField("서비스", body.Services + "\n-# 실제 음악 청취 여부는 별도 확인", true);
                if (_bot != null)
                {
                    string latency = _connected && _bot.Latency > 0 ? $"{_bot.Latency} ms" : "미확인";
                    string usage = _bot is { Cpu: { } cpu, Rss: { } rss } ?
                        $"CPU **{cpu:F1}%**   ·   RSS **{rss:F1} MiB**\n-# 시작 후 CPU 평균은 1코어 기준" : _bot.Usage;
                    embed.AddField("실시간 지표", $"Gateway **{latency}**   ·   {usage}")
                        .AddField("최근 사건", string.IsNullOrWhiteSpace(_bot.Recent) ? "기록 없음" : _bot.Recent, true)
                        .AddField("릴리스", $"`{_bot.Version}`\n-# {Time(_bot.Observed)} KST · <t:{_bot.Observed.ToUnixTimeSeconds()}:R> · 1분 경과 시 재확인", true);
                }
                break;
            case "backup":
                var signal = _backup.Signal;
                bool failure = _backup.Result.Contains("실패", StringComparison.Ordinal);
                bool verified = signal?.Success == true && _backup.Result == "성공";
                bool overdue = _backup.Age >= 90000 || _backup.Next.Contains("누락", StringComparison.Ordinal);
                banner = failure && signal?.Waiting != true ? "vault-fault" : verified && !overdue ? "vault" : "vault-check";
                body = PanelBody.BackupReport(_backup, verified, failure, overdue, _observed, _now ?? _observed);
                string age = body.AgeText + " 경과";
                string headline = verified && overdue ? _backup.Age >= 90000 ? _backup.Goal : "직전 예약 누락" :
                    !verified && _backup.Result == "성공" ? "최근 검증 미확인" : _backup.Result;
                string reason = signal is { Success: false } ? "\n" + BackupSignal.Reason(signal.Code) : "";
                embed.WithDescription($"## 백업 · {headline}{reason}\n복원 가능 시점  **{_backup.Point}**")
                    .AddField("복구 목표 25시간", $"{age} · {_backup.Goal}\n배포 전 6시간 미만  ·  {_backup.Deployment}")
                    .AddField("처리 단계", _backup.Steps + $"\n-# 최근 복원 검증  {_backup.Verified}")
                    .AddField("최근 시도", $"{_backup.Attempted ?? "미확인"}\n**마지막 성공**  {_backup.LastSuccess}", true)
                    .AddField("다음 정기 예약", $"{_backup.Next}\n**자동 재시도**  {_backup.Retry}", true);
                break;
            default:
                bool manual = _key == "manual";
                string inbox = _inbox ?? (_pending == true ? "처리 대기" :
                    _blocked == false && _pending == false ? "대기 요청 없음" : "미확인");
                bool running = inbox.EndsWith("처리 중", StringComparison.Ordinal);
                bool busy = running || inbox.EndsWith("처리 대기", StringComparison.Ordinal);
                bool failed = inbox.EndsWith("실패", StringComparison.Ordinal);
                bool moving = _release?.Transaction == "in_progress";
                string guard = _blocked switch
                {
                    true => "Watch Python 복귀판 보호 · Bot 업데이트·재시작 차단",
                    false when moving => "배포 거래 진행 중 · 추가 전환 보류",
                    false => "복귀판 차단 없음 · 실행 전 별도 확인",
                    _ => "복귀판 보호 미확인 · 실행 가능 여부 미확인"
                };
                bool check = _blocked != false || moving;
                if (manual)
                {
                    bool serviceFailed = _manual.StartsWith("최근 실행 실패", StringComparison.Ordinal);
                    bool idle = inbox == "대기 요청 없음" && !check && !serviceFailed &&
                        _manual.Contains("타이머 활성", StringComparison.Ordinal);
                    bool completed = inbox.EndsWith("완료", StringComparison.Ordinal);
                    banner = check ? "console-check" : failed || serviceFailed ? "console-fault" : busy ? "console-busy" :
                        idle ? "console" : "console-check";
                    string summary = _blocked == true ? "보호 차단" : moving ? "배포 거래 진행 중" :
                        running ? "처리 중" : busy ? "요청 접수" : failed ? "처리 실패" :
                        serviceFailed ? "요청 확인 실패" : completed ? "실행 완료" : idle ? "정상 대기" : "상태 확인 필요";
                    embed.WithDescription($"## 수동 요청 · {summary}")
                        .AddField("실행 조건", guard, true)
                        .AddField("요청함", inbox, true)
                        .AddField("요청 확인 서비스", _manual);
                }
                else
                {
                    string current = _bot?.Version is { } version && Regex.IsMatch(version, @"\Ar-[0-9a-f]{16}-[0-9a-f]{16}\z") ? version : "미확인";
                    bool matched = _release?.Current is { Length: 16 } hash && current.StartsWith($"r-{hash}-", StringComparison.Ordinal);
                    string previous = matched && _release?.Previous is { } prior && prior != current &&
                        Regex.IsMatch(prior, @"\Ar-[0-9a-f]{16}-[0-9a-f]{16}\z") ? prior : "미확인";
                    string source = matched && _release?.Source is { } sha && Regex.IsMatch(sha, @"\A[0-9a-f]{12}([0-9a-f]{28})?\z") ? sha : "미확인";
                    bool settled = matched && _release?.Transaction == "settled";
                    string transaction = moving ? "전환 중" : settled ? "전환 완료" : "미확인";
                    if (settled && _release?.Completed is { } done) { transaction += $" · {Time(done)} KST"; }
                    bool ready = matched && source != "미확인" && _connected && _database == "정상" &&
                        _bot is { Registered: true, MusicReady: true } && ((_now ?? _bot.Observed) - _bot.Observed).TotalSeconds is >= 0 and <= 60;
                    string summary = moving ? "배포 진행 중" : ready ? "현재 운영판 정상" :
                        matched ? "운영판 확인 필요" : "설치 대조 미확인";
                    banner = check || busy || !ready || previous == "미확인" || _update.StartsWith("최근 실행 실패", StringComparison.Ordinal) ? "module-check" : "module";
                    static string Short(string _id) => _id.StartsWith("r-", StringComparison.Ordinal) && _id.Length == 35 ? _id[2..10] : _id;
                    embed.WithDescription($"## {summary}\n{(matched ? "실행판과 영수증 일치" : "실행판과 영수증 대조 미확인")} · 승인 소스 `{source[..Math.Min(8, source.Length)]}`")
                        .AddField("운영판", $"`{Short(current)}`   ←   직전 복귀판  `{Short(previous)}`", true)
                        .AddField("배포 거래", $"{transaction}\n**보호 조건**  {guard}" + (busy ? "\n수동 요청 " + inbox : ""), true)
                        .AddField("업데이트 서비스", _update + "\n-# 새 후보 여부는 미확인 · 별도 확인 필요");
                    if (_outcome != null) { embed.AddField("최근 결과", _outcome.Replace("ℹ️ ", "", StringComparison.Ordinal), true); }
                    embed.AddField("릴리스 식별자", $"```text\n[현재] {current}\n[직전] {previous}\n[소스] {source}\n```");
                }
                break;
        }
        if (_key != "bot")
        {
            embed.WithColor(banner.EndsWith("-fault", StringComparison.Ordinal) ? 0xff7764u :
                banner.EndsWith("-check", StringComparison.Ordinal) ? 0xffc16au : 0xff9148u);
            embed.AddField("마지막 관측", _observed is { } at ?
                $"{Time(at)} KST · <t:{at.ToUnixTimeSeconds()}:R>" : "미확인", true);
        }
        var select = new SelectMenuBuilder().WithCustomId("ops:v2:service").WithPlaceholder("Bot 관리 항목 선택");
        foreach (var item in S_Menu)
        {
            select.AddOption(item.Value, item.Key, emote: new Emoji(item.Key switch
            {
                "bot" => "📊",
                "backup" => "💾",
                "update" => "📦",
                _ => "🛠️"
            }), isDefault: item.Key == _key);
        }
        var components = new ComponentBuilder().WithSelectMenu(select)
            .WithButton("새로고침", "ops:v2:refresh", emote: new Emoji("🔄"), row: 1);
        if (_simulate)
        {
            components.WithButton("재시작 · 모의", "ops:v2:restart", ButtonStyle.Secondary, row: 1)
                .WithButton("업데이트 · 모의", "ops:v2:update", ButtonStyle.Secondary, row: 1)
                .WithButton("백업 · 비활성", "ops:v2:backup", ButtonStyle.Secondary, disabled: true, row: 1);
        }
        return new(embed.Build(), components.Build()) { Panel = true, Banner = banner, HasTrend = body != null, Body = body };
    }

    internal static Card Invite(Room _room, bool _admin, string _origin, ulong _owner, ulong _guild)
    {
        var embed = new EmbedBuilder().WithColor(0xf58232);
        var components = new ComponentBuilder();
        if (_admin)
        {
            embed.WithTitle("함께 시청 · 관리자 제어")
                .WithDescription("강제 종료하면 참여자 전원의 시청이 중단됩니다. 지정 관리자만 실행할 수 있습니다.")
                .AddField("서버 ID", _guild.ToString(), true).AddField("개설자", $"<@{_owner}>", true);
            components.WithButton("시청방 강제 종료", "watch:close:" + _room.Session, ButtonStyle.Danger);
        }
        else
        {
            embed.WithTitle("함께 시청 · 첫 입장은 35초 안에")
                .WithDescription($"**첫 입장 마감 <t:{_room.Deadline}:T>** · <t:{_room.Deadline}:R>\n개설 후 아무도 입장하지 않으면 방이 닫힙니다. 방은 개설 시점부터 최대 6시간 유지됩니다.")
                .AddField("링크 공유 전 확인", "링크를 가진 누구나 재생·일시정지·탐색과 대기열 변경이 가능합니다. 신뢰하는 사람에게만 공유하세요.")
                .AddField("개설자", $"<@{_owner}>", true).WithFooter("개설자도 같은 조작 권한을 가집니다. 일부 영상은 외부 재생이 제한됩니다.");
            components.WithButton("시청방 입장", style: ButtonStyle.Link, url: $"{_origin}/watch?session={_room.Capability}");
        }
        return new(embed.Build(), components.Build());
    }

    internal static MessageComponent DetailView(Incident _item) => new ComponentBuilderV2()
        .AddComponent(new ContainerBuilder().WithAccentColor(new Color(0xf58232))
            .AddComponent(new TextDisplayBuilder(Detail(_item)))).Build();

    internal static string Caption(Incident _item) =>
        _item.Event == Operation.Admin && _item.Code.StartsWith("backup_", StringComparison.Ordinal) ? "백업" :
        _item.Code == "birthday_mention_denied" ? "생일 전체 멘션 생략 · 채널 권한 부족" :
        (TrialRun.IsSimulated(_item) ? "[모의 장애] " : "") + Feature(_item);

    private static string Feature(Incident _item)
    {
        if (_item.Event != Operation.Audio) { return Feature(_item.Event); }
        string code = _item.Code.Split(["_resumed", "_ended", "_stable"], StringSplitOptions.None)[0];
        if (code == "ffmpeg_exit") { return "FFmpeg 디코딩"; }
        if (code == "no_pcm") { return "음원 디코딩"; }
        if (code == "voice_dave_loop") { return "DAVE 협상"; }
        if (code is "join_saved_channel_first" or "other_voice_channel" or "voice_connect" or "voice_negotiation" or "voice_permission" or "voice_removed" or "voice_lost"
            or "voice_protocol" or "voice_limit" or "voice_rate_limited" or "voice_terminated" or "voice_cleanup") { return "음성 연결"; }
        if (code.StartsWith("cache_", StringComparison.Ordinal)) { return "음원 캐시"; }
        if (code == "deadline_exceeded") { return "음악 처리"; }
        if (MediaFailure.Reason(code) != null) { return _item.CycleId == null ? "음원 조회" : "음원 확보"; }
        return code.StartsWith("voice_", StringComparison.Ordinal) ? "음성 송출" : "음악 처리";
    }

    internal static string Feature(Operation _operation) => _operation switch
    {
        Operation.Startup => "시작",
        Operation.Shutdown => "종료",
        Operation.Audio => "음성 송출",
        Operation.Watch => "함께 시청",
        Operation.Codex => "Codex 알림 감시",
        Operation.Database => "공유 DB",
        Operation.Birthday => "생일 알림",
        Operation.Voice => "음성 경험치",
        Operation.Message => "채팅 경험치",
        Operation.Command => "명령 처리",
        Operation.Admin => "관리자 제어판",
        _ => "Discord 연결"
    };

    private static string Attempt(Incident _item) =>
        _item is { Event: Operation.Gateway, Limit: 0 } ? $"WebSocket 재접속 시도 {_item.Attempt}회" :
        _item.Limit == 0 ? $"관측 {_item.Attempt}회" : $"시도 {_item.Attempt}/{_item.Limit}";

    private static string Diagnosis(Incident _item) => _item.Code switch
    {
        "birthday_mention_denied" => "생일 채널의 MENTION_EVERYONE 권한이 없어 전체 멘션을 생략했습니다. 축하 카드는 그대로 발송합니다.",
        "tool_text_403_unconfirmed" => "도구 출력 중 403 표기 · HTTP 거부 추정, 응답 미확인",
        var code when code.StartsWith("voice_sdk_cancel", StringComparison.Ordinal) => "재생·디코더 토큰 정상 · SDK 쓰기 취소 후 봇 연결 정리 · 최초 단절 원인 미확인",
        "voice_rate_limited" => "Discord 요청 제한 초과 · 자동 재접속 금지 · 잠시 후 수동 재생",
        "voice_terminated" => "통화 종료 · 자동 재접속 금지 · 채널 확인 후 수동 재생",
        "voice_dave_loop" => "DAVE 반복 협상 차단 · 관리자 확인 후 수동 재생",
        "voice_protocol" => "음성 프로토콜 또는 인증 오류 · 설정 확인 후 수동 재생",
        "voice_cleanup" => "기존 음성 연결 정리 미확인 · 중복 접속 차단",
        "voice_limit" => "5분간 재접속 2회 소진 · 추가 접속 차단 · 대기열 보존",
        "voice_removed" => "채널 변경 또는 음성 상태 해제 · 이동 주체 미확인 · 자동 재입장 중지",
        "voice_permission" => "송출 권한 또는 서버 사용 조건 미충족 · 자동 재입장 중지",
        "cache_item_limit" => "음원 크기가 캐시 허용 범위를 벗어났습니다.",
        "internal" or "transport" => "예외 확인 · 근본 원인 미확인",
        var code when _item.Event == Operation.Gateway && GatewayDiagnosis.Reason(code) is { } signal => signal,
        var code when MediaFailure.Reason(code) is { } reason => reason,
        _ => $"관측된 오류 코드 {_item.Code} · 근본 원인 별도 확인"
    };

    private static string AudioStage(Incident _item)
    {
        if (_item.Event != Operation.Audio) { return Stage(_item.State); }
        if (_item.State == Recovery.Cancelled && _item.Audio is { } trace) { return trace.User ? "사용자 취소" : "시스템 취소"; }
        if (_item.State == Recovery.Retrying && _item.Code.EndsWith("_resumed", StringComparison.Ordinal)) { return "첫 로컬 RTP · 지속 송출 확인 중"; }
        if (_item.State == Recovery.Recovered && _item.Code.EndsWith("_ended", StringComparison.Ordinal)) { return "재개 후 곡 종료"; }
        if (_item.State == Recovery.Recovered && _item.Code.EndsWith("_stable", StringComparison.Ordinal)) { return "30초 지속 송출 · 청취 미확인"; }
        if (_item.State == Recovery.Failed && _item.Causes.Any(_c => _c.Type.StartsWith("gw_", StringComparison.Ordinal))) { return "음성 복구 중단 · 일시정지"; }
        return Stage(_item.State);
    }

    private static string Evidence(Cause _cause)
    {
        static string Kind(string _op) => _op switch { "29" => "Commit", "30" => "Welcome", _ => "미확인" };
        static string Age(string _value) => long.TryParse(_value, out long n) && n > 0 ? $"{n - 1}ms 전" : "미확인";
        return _cause.Type.Split('_') switch
        {
            ["gw", var status, var number, var v, var transitions, var tries, var age, var maxWrite,
                var first, var last, var failures, var requests, var prevented, var resumes, var ffmpeg] =>
                $"실패 시점 Voice {status} · 종료 {(int.TryParse(number, out int n) && n > 0 ? $"{number} {VoiceFault.Meaning(n)}" : "미관측")} · DAVE v{v}\n" +
                $"전환 수신 {transitions} · 처리 실패 {failures} (최초 {Kind(first)}, 최근 {Kind(last)}) · 재참여 송신 완료 {requests}\n" +
                $"Worker 최근 5분 재접속 {tries}/2 · SDK 재접속 차단 {prevented} · RESUMED {resumes}\n" +
                $"마지막 쓰기 {Age(age)} · 최대 {maxWrite}ms · FFmpeg {ffmpeg}",
            ["gw", var state, var close, var version, var changes, var joins, var frame, var write, var decoder] =>
                $"실패 당시 Voice {state} · 종료 {(close == "0" ? "미관측" : close)} · DAVE v{version} · 전환 {changes} · 재접속 {joins}/2 (5분)\n" +
                $"마지막 쓰기 {Age(frame)} · 최대 {write}ms · FFmpeg {decoder}",
            ["rtp", var ago, var count, var mean, var p95, var p99, var max, var gaps, var invalid] =>
                $"로컬 RTP {Age(ago)} · 간격 {count}개 평균/p95/p99/최대 {mean}/{p95}/{p99}/{max}ms · 불연속 {gaps} · DAVE 거절 송신 {invalid}",
            _ => ""
        };
    }

    private static string Schedule(Incident _item) =>
        _item.State is Recovery.Scheduled or Recovery.First ?
            _item.Next is { } next ? $" · 다음 시도 {next:MM.dd HH:mm:ss} KST" : " · 다음 시각 미확인" : "";

    internal static string Detail(Incident _item)
    {
        static string Where(Location? _site) => _site == null ? "미확인" :
            $"{_site.Class}.{_site.Method} ({_site.File} L{_site.Line})";
        string chain = string.Join("\n", _item.Causes.Select(_cause => Evidence(_cause) is { Length: > 0 } facts
            ? facts : $"{_cause.Type} · {Where(_cause.Origin)}"));
        string notice = TrialRun.IsSimulated(_item) ? "[모의 장애] 알림 시험용입니다. 실제 재생과 무관합니다.\n" : "";
        static string Close(int _code) => _code > 0 ? _code.ToString() : "미관측";
        if (_item.Audio is { } a)
        {
            string policy = a.Halt ? "차단" : _item.State is Recovery.Cancelled or Recovery.Recovered ? "종료" : "제한적 허용";
            chain = $"최초 실패 {a.First} ({Close(a.FirstClose)}) · 작업 {a.FirstWork:N}\n최근 실패 {a.Last} ({Close(a.LastClose)}) · 작업 {a.LastWork:N}\n" +
                $"자동 재접속 {policy} · 재생 주기 누적 시도 {a.Attempts} / 재접속 성공 {a.Successes}\n" +
                $"현재 시도 첫 로컬 RTP {(Sent(_item) ? "관측" : "미확인")} · 지속 송출 {(_item.Code.EndsWith("_stable", StringComparison.Ordinal) ? "관측" : "미확인")}\n" + chain;
        }
        string text = notice + $"**{Feature(_item)} · {_item.Event} · {_item.Code}**\n{Diagnosis(_item)}\n발생 {chain}\n처리 {Where(_item.Handler)}\n" +
            $"Correlation ID {_item.CorrelationId:N}\nWork ID {_item.WorkId?.ToString("N") ?? "미확인"}\n재생 주기 {_item.CycleId?.ToString("N") ?? "해당 없음"}\n" +
            $"{Attempt(_item)} · {AudioStage(_item)}{Schedule(_item)} · {_item.KoreanTime:yyyy-MM-dd HH:mm:ss} KST";
        return text.Length <= 2000 ? text : text[..1980] + "\n이하 생략";
    }

    internal static string Stage(Recovery _state) => _state switch
    {
        Recovery.First => "최초 실패",
        Recovery.Scheduled => "재시도 예정",
        Recovery.Retrying => "재시도 중",
        Recovery.Recovered => "복구",
        Recovery.Cancelled => "취소",
        Recovery.Uncertain => "결과 미확인",
        _ => "최종 실패"
    };

    // The isolated music trial uses a separate channel without the production log access checks.
    internal static Card Error(Incident _item)
    {
        var embed = new EmbedBuilder().WithColor(0xf58232).WithTitle($"{Caption(_item)} · {AudioStage(_item)}")
            .WithDescription($"**{_item.Code}** · {Attempt(_item)}{Schedule(_item)}\n{_item.KoreanTime:MM.dd HH:mm:ss} KST")
            .WithFooter($"Correlation ID {_item.CorrelationId:N}");
        return new(embed.Build(), new ComponentBuilder().WithButton("상세 보기", "detail:" + _item.CorrelationId.ToString("N")).Build());
    }

    internal static MessageComponent Latest() =>
        new ComponentBuilder().WithButton("최신 제어판", "panel:latest", ButtonStyle.Secondary).Build();
}

internal sealed class Receipts(TimeProvider _clock)
{
    private readonly Dictionary<ulong, DateTimeOffset> M_Seen = [];
    private readonly Lock M_Gate = new();
    internal bool Claim(ulong _id, DateTimeOffset _created)
    {
        lock (M_Gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var key in M_Seen.Where(_x => _x.Value <= now).Select(_x => _x.Key).ToArray())
            {
                M_Seen.Remove(key);
            }
            return _id > 0 && _created > now.AddSeconds(-3) && _created <= now.AddSeconds(3) &&
                M_Seen.Count < 2048 && M_Seen.TryAdd(_id, now.AddMinutes(15));
        }
    }
}

internal sealed record ReleaseStatus(string? Current, string? Previous, string? Source, string? Transaction, DateTimeOffset? Completed = null);

internal sealed record Evidence(Backup Backup, bool? Blocked, bool? Pending, string Update = "미확인", string Manual = "미확인", string? Inbox = null,
    ReleaseStatus? Release = null, DateTimeOffset? Observed = null)
{
    internal static Evidence Parse(string? _projection, long _now)
    {
        var unknown = new Evidence(Backup.Unknown, null, null);
        string? projection = _projection;
        if (string.IsNullOrEmpty(projection) || projection.Length > 6000)
        {
            return unknown;
        }
        try
        {
            using var doc = JsonDocument.Parse(projection, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            var row = doc.RootElement;
            long observed = row.GetProperty("observed").GetInt64();
            if (_now - observed is < 0 or > 60)
            {
                return unknown;
            }
            bool? Flag(string _name) => row.TryGetProperty(_name, out var value) &&
                value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
            var backup = Backup.Read(row.TryGetProperty("summary", out var summary) ? summary.GetRawText() : "{}", observed, _now,
                row.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt64() : null,
                Flag("timer_active") == true);
            return new(backup, Flag("watch_python_protected"), Flag("manual_pending"));
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return unknown;
        }
    }
}

// Deliberately has no filesystem, service manager or process execution capability.
internal sealed class Simulation(TimeProvider _clock)
{
    private readonly Lock M_Lock = new();
    private (string Id, string Action, ulong Message, DateTimeOffset Until)? M_Pending;
    internal Modal? Begin(string _action, ulong _message)
    {
        lock (M_Lock)
        {
            if (_action is not ("ops:v2:restart" or "ops:v2:update") || M_Pending?.Until > _clock.GetUtcNow())
            {
                return null;
            }
            string name = _action == "ops:v2:update" ? "업데이트" : "재시작";
            string id = "simulation:" + Guid.NewGuid().ToString("N");
            M_Pending = (id, name, _message, _clock.GetUtcNow().AddSeconds(60));
            return new ModalBuilder().WithCustomId(id).WithTitle(name + " 모의 요청")
                .AddTextInput("실행 없이 확인하려면 ‘확인’을 입력하세요", "confirm", TextInputStyle.Short, maxLength: 2).Build();
        }
    }

    internal string Finish(string _id, ulong _message, string? _answer, bool _allowed, bool? _blocked)
    {
        lock (M_Lock)
        {
            if (!_allowed)
            {
                return Admin.C_Denied;
            }
            if (M_Pending is not { } pending || pending.Id != _id || pending.Message != _message || pending.Until <= _clock.GetUtcNow())
            {
                return Admin.C_Expired;
            }
            M_Pending = null;
            if (_answer != "확인")
            {
                return "모의 요청을 취소했습니다.";
            }
            return _blocked switch
            {
                true => "Watch Python 복귀판 보호로 차단되었습니다.",
                null => "보호 상태 미확인 · 요청을 보류합니다.",
                false => pending.Action + " 모의 요청 확인 · 실제 실행 없음"
            };
        }
    }
}
