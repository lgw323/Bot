using System.Text.Json;
using Discord;

namespace DiscordBot.Worker;

internal sealed record Backup(string Result, string Point, string Next, string Retry, string Goal, string Deployment)
{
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
            string next = _timerActive && _next is > 0 and < 4102444800
                ? _next > _now ? Stamp(_next.Value) : "예약 시각 경과 · 실행 미확인" : "미확인";
            if (_timerActive && _next > _now && Get("daily").ValueKind is JsonValueKind.False or JsonValueKind.True or JsonValueKind.Undefined)
            {
                if (status == "success" && attempted < slot && _now - slot >= 900 && (!valid || data < slot))
                {
                    next += " · 직전 예약 누락";
                }
            }
            return new(known ? $"{result} · {Stamp(attempted)}" : result, valid ? Stamp(data) : "미확인", next,
                waiting ? $"예약 · {Stamp(due)}" : status == "waiting" ? "기한 경과 또는 미확인" :
                    status is "success" or "failed" ? "대기 없음" : "미확인",
                !valid ? "미확인" : _now - data >= 90000 ? "복구 목표 도달 또는 초과" : "목표 이내",
                !valid ? "미확인" : _now - data < 21600 ? "시간 조건 충족" : "시간 조건 미충족")
            { Age = valid ? (long)(_now - data) : -1 };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return Unknown;
        }
    }
}

internal sealed record BotSnapshot(string Usage, string Version, int Latency, bool Registered, string Recent)
{
    internal static BotSnapshot Capture(int _latency, bool _registered, Incident? _latest, string? _release = null)
    {
        string usage = "미확인";
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var elapsed = DateTime.UtcNow - process.StartTime.ToUniversalTime();
            double percent = 100 * process.TotalProcessorTime.TotalSeconds / Math.Max(1, elapsed.TotalSeconds);
            usage = $"CPU 평균 {percent:F1}% (1코어 기준) · RSS {process.WorkingSet64 / 1048576.0:F1} MiB\n가동 {elapsed.Days}일 {elapsed.Hours}시간 {elapsed.Minutes}분";
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Unavailable process metrics must not hide the operational status.
        }
        string version = _release == null ? typeof(Panel).Assembly.GetName().Version?.ToString() ?? "미확인" :
            System.Text.RegularExpressions.Regex.IsMatch(_release, @"\Ar-[0-9a-f]{16}-[0-9a-f]{16}\z") ? _release : "미확인";
        return new(usage, version, _latency, _registered,
            _latest == null ? "미확인" : $"{Admin.Caption(_latest)} · {_latest.Code} · {Admin.Stage(_latest.State)} · {_latest.KoreanTime:MM.dd HH:mm:ss} KST");
    }
}

internal sealed record Card(Embed Embed, MessageComponent? Components = null);
internal static class Admin
{
    internal const string C_Denied = "이 버튼을 사용할 권한이 없습니다.";
    internal const string C_Expired = "확인이 만료되었거나 이미 처리되었습니다. 제어판에서 다시 확인해 주세요.";
    internal static readonly Dictionary<string, string> S_Menu = new()
    {
        ["bot"] = "Discord Bot",
        ["backup"] = "백업",
        ["update"] = "업데이트",
        ["manual"] = "수동 요청"
    };

    internal static Card Panel(string _key, Backup _backup, bool? _blocked, bool? _pending, bool _connected, bool _simulate = false, string? _nonce = null, string _database = "미확인", string _watch = "미확인",
        BotSnapshot? _bot = null, string _update = "미확인", string _manual = "미확인", string? _inbox = null, string? _outcome = null)
    {
        var embed = new EmbedBuilder().WithTitle("Discord Bot · 운영 상태").WithDescription($"**{S_Menu[_key]}**")
            .WithColor(0xf58232).WithFooter((_simulate ? "개발 시험 · 합성 상태 · 모의 요청 전용" : "읽기 전용 제어판") + (_nonce == null ? "" : " · 패널: " + _nonce));
        switch (_key)
        {
            case "bot":
                embed.AddField("Discord", _connected ? "연결됨" : "연결 미확인")
                    .AddField("공유 DB", _database, true).AddField("Watch 초대 정리", _watch, true)
                    .AddField("검사 범위", "Gateway 연결 · 외부 API와 실제 음성 재생은 별도 확인");
                if (_bot != null)
                {
                    embed.AddField("Bot 프로세스", _bot.Usage)
                        .AddField("응답 지연", _connected && _bot.Latency > 0 ? $"{_bot.Latency} ms" : "미확인", true)
                        .AddField("실행 버전", _bot.Version, true)
                        .AddField("명령 등록", _bot.Registered ? "정의 확인 완료" : "미확인", true)
                        .AddField("최근 사건", _bot.Recent);
                }
                break;
            case "backup":
                embed.AddField("최근 실행", _backup.Result).AddField("최근 복원 가능 시점", _backup.Point)
                    .AddField("다음 예약", _backup.Next, true).AddField("자동 재시도", _backup.Retry, true)
                    .AddField("복구 목표 · 25시간", _backup.Goal).AddField("배포 전 검증 · 6시간 미만", _backup.Deployment);
                break;
            default:
                embed.AddField("보호 조건", _blocked switch
                {
                    true => "Watch Python 복귀판 보호 · Bot 업데이트·재시작 차단",
                    false => "복귀판 차단 없음",
                    _ => "미확인"
                });
                if (_key == "manual")
                {
                    embed.AddField("수동 요청함", _inbox ?? (_pending == true ? "처리 대기" :
                        _blocked == false && _pending == false ? "대기 요청 없음" : "미확인"));
                }
                embed.AddField("최근 작업", _key == "manual" ? _manual : _update);
                if (_outcome != null) { embed.AddField("최근 업데이트·재시작 기록", _outcome); }
                break;
        }
        var select = new SelectMenuBuilder().WithCustomId("ops:v2:service").WithPlaceholder("Bot 관리 항목 선택");
        foreach (var item in S_Menu)
        {
            select.AddOption(item.Value, item.Key, isDefault: item.Key == _key);
        }
        var components = new ComponentBuilder().WithSelectMenu(select)
            .WithButton("상태 새로고침", "ops:v2:refresh", row: 1)
            .WithButton(_simulate ? "재시작 · 모의" : "재시작 · 비활성", "ops:v2:restart", ButtonStyle.Secondary, disabled: !_simulate, row: 1)
            .WithButton(_simulate ? "업데이트 · 모의" : "업데이트 · 비활성", "ops:v2:update", ButtonStyle.Secondary, disabled: !_simulate, row: 1)
            .WithButton("백업 · 비활성", "ops:v2:backup", ButtonStyle.Secondary, disabled: true, row: 1);
        return new(embed.Build(), components.Build());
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
        _item.Code == "birthday_mention_denied" ? "생일 전체 멘션 생략 · 채널 권한 부족" :
        (TrialRun.IsSimulated(_item) ? "[모의 장애] " : "") + Feature(_item);

    private static string Feature(Incident _item)
    {
        if (_item.Event != Operation.Audio || _item.Audio != null) { return Feature(_item.Event); }
        string code = _item.Code.Split(["_resumed", "_ended", "_stable"], StringSplitOptions.None)[0];
        if (code is "ffmpeg_exit" or "no_pcm") { return "음원 디코딩"; }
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

    private static string Attempt(Incident _item) => _item.Limit == 0 ? $"관측 {_item.Attempt}회" : $"시도 {_item.Attempt}/{_item.Limit}";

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
        "internal" or "transport" => "예외 확인 · 근본 원인 미확인",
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
                $"자동 재접속 {policy} · 주기 내 Worker 시도 {a.Attempts} / 연결 성공 {a.Successes}\n" +
                $"현재 시도 첫 로컬 RTP {(a.Sent ? "관측" : "미확인")} · 지속 송출 {(_item.Code.EndsWith("_stable", StringComparison.Ordinal) ? "관측" : "미확인")}\n" + chain;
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

    internal static MessageComponent Latest() =>
        new ComponentBuilder().WithButton("최신 제어판", "panel:latest", ButtonStyle.Secondary).Build();

    internal static Card Error(Incident _item, string? _panel = null)
    {
        var embed = new EmbedBuilder().WithColor(0xf58232).WithTitle($"{Caption(_item)} · {AudioStage(_item)}")
            .WithDescription($"**{_item.Code}** · {Attempt(_item)}{Schedule(_item)}\n{_item.KoreanTime:MM.dd HH:mm:ss} KST")
            .WithFooter($"Correlation ID {_item.CorrelationId:N}");
        if (_item.Event == Operation.Gateway && _item.Started is { } start && _item.State == Recovery.Recovered)
        {
            embed.AddField("연결 중단 구간", $"{start:MM.dd HH:mm:ss} ~ {_item.KoreanTime:MM.dd HH:mm:ss} KST");
        }
        var buttons = new ComponentBuilder().WithButton("상세 보기", "detail:" + _item.CorrelationId.ToString("N"));
        if (_panel != null)
        {
            buttons.WithButton("최신 제어판", "panel:latest", ButtonStyle.Secondary);
        }
        return new(embed.Build(), buttons.Build());
    }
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

internal sealed record Evidence(Backup Backup, bool? Blocked, bool? Pending, string Update = "미확인", string Manual = "미확인", string? Inbox = null)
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
