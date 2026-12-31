using Discord;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal sealed record ReportStyle(string Icon, uint Color, string Banner)
{
    internal static readonly ReportStyle S_Failure = new("⛔", 0xEF6059, "incident-open");
    internal static readonly ReportStyle S_Attention = new("⚠️", 0xFF9852, "incident-action");
    internal static readonly ReportStyle S_Progress = new("🔄", 0x619CFF, "incident-retry");
    internal static readonly ReportStyle S_Resolved = new("✅", 0x68E2B9, "incident-ok");
    internal static readonly ReportStyle S_Record = new("◽", 0xA3ABB6, "incident-wait");

    internal static string Observed(DateTimeOffset _at) =>
        $"{_at.ToOffset(TimeSpan.FromHours(9)):MM.dd HH:mm:ss} KST · <t:{_at.ToUnixTimeSeconds()}:R>";
}

internal static partial class Admin
{
    internal static string Result(Incident _item) => _item.Event == Operation.Audio ? AudioStage(_item) : Stage(_item.State);
    private static string Time(DateTimeOffset _time) => _time.ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd HH:mm:ss");

    // Journal strings are bounded, but only diagnostic vocabulary is suitable for a channel.
    private static string Code(string _code)
    {
        if (GatewayDiagnosis.Reason(_code) != null) { return _code; }
        string root = _code.Split(["_resumed", "_ended", "_stable"], StringSplitOptions.None)[0];
        return (_code == root || _code == root + "_resumed" || _code == root + "_ended" || _code == root + "_stable") &&
            (MediaFailure.Reason(root) != null || root is "internal" or "authorization" or "validation" or "transport" or "cancellation"
            or "deadline_exceeded" or "data_integrity" or "database_unavailable" or "database_readonly" or "database_busy" or "birthday_mention_denied"
            or "tool_exit" or "other_voice_channel" or "join_saved_channel_first" or "trial_only" or "synthetic_timeout"
            or "voice_sdk_cancel" or "voice_rate_limited" or "voice_terminated" or "voice_removed" or "voice_limit"
            or "voice_permission" or "voice_connect" or "voice_negotiation" or "voice_lost" or "voice_no_rtp" or "voice_cleanup"
            or "voice_protocol" or "voice_dave_loop" or "voice_write" or "voice_write_timeout" or "voice_flush" or "backup_failure"
            || Regex.IsMatch(root, @"\A(http_[1-5][0-9]{2}|backup_conflict_(worker_state_changed|remote_readback|remote_identity|remote_capacity|local_capacity|operation_lock|restore_download|restore_target|unknown))\z"))
            ? _code : "unclassified";
    }

    private static string Site(Location? _site)
    {
        if (_site is not { Line: > 0, Class: { } type, Method: { } method } ||
            !Regex.IsMatch(_site.File, @"\Abot/[A-Za-z0-9_]{1,96}\.cs\z") ||
            !Regex.IsMatch(type, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z") ||
            !Regex.IsMatch(method, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z")) { return "미확인"; }
        return $"{type}.{method}\n{_site.File} L{_site.Line}";
    }

    private static string VoiceEvidence(Cause _cause)
    {
        if (!Regex.IsMatch(_cause.Type, @"\A(gw_(None|Connecting|Connected|Disconnecting|Disconnected)_(unknown|[0-9]+)(_[0-9]+){5}((_[0-9]+){6})?_(unknown|running|exit[0-9]+)|rtp(_[0-9]+){8})\z"))
        { return ""; }
        if (_cause.Type.Split('_') is ["rtp", var age, "0", _, _, _, _, var gaps, var rejects])
        {
            return $"로컬 RTP {(age == "0" ? "미관측" : "간격 표본 부족")} · 불연속 {gaps} · DAVE 거절 송신 {rejects}";
        }
        return Evidence(_cause);
    }

    // MusicPlayer emits these transitions only after the first local RTP. Reconnection counts are independent.
    private static bool Sent(Incident _item) => _item.Audio?.Sent == true ||
        _item.State == Recovery.Retrying && _item.Code.EndsWith("_resumed", StringComparison.Ordinal) ||
        _item.State == Recovery.Recovered && (_item.Code.EndsWith("_stable", StringComparison.Ordinal) ||
            _item.Code.EndsWith("_ended", StringComparison.Ordinal));

    private static string Trace(Incident _item, bool _compact = false)
    {
        var lines = _item.Causes.Where(_c => _c.Type is not ("gateway_ready" or "gateway_resumed") &&
            !_c.Type.StartsWith("gw_", StringComparison.Ordinal) &&
            !_c.Type.StartsWith("rtp_", StringComparison.Ordinal)).Select(_c =>
        {
            string kind = _c.Type is "VoiceFault" or "MediaFailure" or "ToolFailure" or "HttpException" or "SqliteException"
                or "GatewayReconnectException" or "WebSocketClosedException" or "WebSocketException" or "SocketException"
                or "HttpRequestException" or "InvalidDataException" or "TaskCanceledException" or "IOException"
                || Regex.IsMatch(_c.Type, @"\A[A-Za-z]{1,70}Exception\z") &&
                    Type.GetType("System." + _c.Type)?.IsSubclassOf(typeof(Exception)) == true ? _c.Type : "Exception";
            return _c.Origin == null ? $"{kind} · 발생 미확인" : $"{kind}\n발생 {Site(_c.Origin)}";
        });
        if (_item.Causes is [var cause, var gateway, var rtp] && cause.Type != "VoiceFault" &&
            gateway.Type.StartsWith("gw_", StringComparison.Ordinal) && rtp.Type.StartsWith("rtp_", StringComparison.Ordinal))
        {
            lines = lines.Prepend($"VoiceFault\n발생 {Site(gateway.Origin)}");
        }
        if (_compact) { lines = lines.Take(1).Append("… 예외 경로 일부 생략"); }
        return string.Join("\n", lines.Append($"처리 {Site(_item.Handler)}"));
    }

    internal const string C_IncidentFooter = "DiscordBot · 사건 기록";
    private const string C_Start = "```text\n[DiscordBot Incident]\n";
    private const string C_Ids = "\n[Identifiers]\n";

    internal static bool MatchesIncident(IEmbed _body, Incident _item) => ReadIds(_body, _item) != null;

    // Only import typed IDs from an owned receipt. Never copy arbitrary previous message text.
    private static Guid[]? ReadIds(IEmbed? _body, Incident _item)
    {
        if (_body?.Footer?.Text != C_IncidentFooter) { return null; }
        string raw;
        if (_body.Fields.Length == 0)
        {
            string text = _body.Description ?? "";
            var sections = text.Split(C_Ids);
            if (sections.Length != 2 || sections[1].Length < 4 || !sections[0].Contains("\n" + C_Start, StringComparison.Ordinal) ||
                !text.EndsWith("\n```", StringComparison.Ordinal) || text.Count(_c => _c == '`') != 6) { return null; }
            raw = sections[1][..^4];
        }
        else
        {
            if (_body.Fields.Where(_f => _f.Name == "식별자").ToArray() is not [var field] ||
                !Regex.IsMatch(field.Value, @"\ACorrelation ID\n`[a-f0-9]{32}`(\nWork ID · 시도 순(\n`[a-f0-9]{32}`)+)?(\n재생 주기 ID\n`[a-f0-9]{32}`)?\z"))
            { return null; }
            raw = field.Value.Replace("`", "", StringComparison.Ordinal);
        }
        var lines = raw.Split('\n');
        if (lines.Length < 2 || lines[0] != "Correlation ID" || lines[1] != _item.CorrelationId.ToString("N")) { return null; }
        if (_item.CycleId is { } cycle)
        {
            if (lines[^2] != "재생 주기 ID" || lines[^1] != cycle.ToString("N")) { return null; }
            lines = lines[..^2];
        }
        if (lines.Length == 2) { return []; }
        if (lines.Length < 4 || lines[2] != "Work ID · 시도 순") { return null; }
        List<Guid> work = [];
        foreach (string line in lines.Skip(3))
        {
            if (!Guid.TryParseExact(line, "N", out var id) || id == Guid.Empty || id.ToString("N") != line) { return null; }
            work.Add(id);
        }
        return work.ToArray();
    }

    internal static Card Error(Incident _item, string _panel, IReadOnlyList<Incident>? _trail = null, IEmbed? _previous = null)
    {
        var item = _item with { Code = Code(_item.Code) };
        bool backup = item.Event == Operation.Admin && item.Code.StartsWith("backup_", StringComparison.Ordinal);
        bool recovered = item.State == Recovery.Recovered;
        bool failed = item.State == Recovery.Failed;
        bool cancelled = item.State == Recovery.Cancelled;
        bool ended = recovered && item.Code.EndsWith("_ended", StringComparison.Ordinal);
        bool resumed = item.State == Recovery.Retrying && item.Code.EndsWith("_resumed", StringComparison.Ordinal);
        bool stable = recovered && item.Code.EndsWith("_stable", StringComparison.Ordinal);
        bool verified = recovered && (item.Event != Operation.Audio || stable);
        bool warning = item.Code == "birthday_mention_denied";
        bool unknown = item.State == Recovery.Uncertain || backup && item.State == Recovery.Scheduled && item.Next == null;
        bool probe = item.Limit == 0 && item.Event is Operation.Database or Operation.Watch or Operation.Codex;
        bool retry = item.State is Recovery.Scheduled or Recovery.Retrying && !unknown;
        var style = item.Audio?.Halt == true && failed ? ReportStyle.S_Attention : verified ? ReportStyle.S_Resolved : cancelled || unknown || recovered ? ReportStyle.S_Record :
            retry ? ReportStyle.S_Progress : warning ? ReportStyle.S_Attention : ReportStyle.S_Failure;
        string feature = backup ? "백업·복원" : probe && item.Event == Operation.Watch ? "Watch 초대 정리" : Feature(item);
        string status = unknown ? "결과 미확인" : Result(item);
        string impact = unknown ? backup ? "백업 재시도 결과 미확인" : $"{feature} 결과 미확인" :
            item.Event == Operation.Gateway && item.State == Recovery.First ? "Discord Gateway 연결 끊김" :
            probe && !recovered ? $"{feature} 상태 확인 실패" :
            backup ? recovered ? "새 복원 지점을 검증했습니다" :
            item.State == Recovery.Scheduled ? "백업 중간 실패 · 재시도 대기" :
            item.Code.StartsWith("backup_conflict_", StringComparison.Ordinal) ? "백업 중 충돌이 발생했습니다" : "백업을 완료하지 못했습니다" :
            recovered ? ended ? "송신 재개 후 곡이 끝났습니다" : stable ? "음악 송출 정상화" : $"{feature} 복구" :
            cancelled ? $"{feature} 작업이 취소됐습니다" :
            resumed ? "음악 송출 부분 복구 · 지속 확인 중" :
            item.State == Recovery.Scheduled ? $"{feature} 재시도 예정" :
            item.State == Recovery.Retrying ? $"{feature} 재시도 중" :
            item.Audio is { LastClose: > 0 } voice ? $"음성 연결이 끊겼습니다 · {voice.LastClose}" :
            feature == "음원 확보" ? failed && item.Attempt == 3 ? "음원 확보 실패 · 3회 소진" : "음원을 확보하지 못했습니다" :
            feature == "FFmpeg 디코딩" ? "FFmpeg 디코딩 실패" :
            feature == "음원 디코딩" ? "음원을 디코딩하지 못했습니다" :
            item.Code == "birthday_mention_denied" ? "전체 멘션을 생략했습니다" :
            $"{feature} 실패";
        string action = verified ? stable ? "청취 여부는 음성 채널에서 확인하세요." :
            "추가 조치 없음 · 해당 기능 기준" :
            cancelled || ended ? "자동 처리가 종료됐습니다." :
            unknown ? backup ? "백업 상태에서 예약과 최근 검증본을 대조하세요." : "재실행 전에 실제 반영 여부를 확인하세요." :
            retry ? "자동 복구 결과를 기다려 주세요." :
            warning ? "전체 멘션이 필요하면 생일 채널 권한을 확인하세요." :
            backup ? "게시 기록과 격리 복원 결과를 대조하세요." :
            item.Audio is { Halt: true } ? item.Code switch
            {
                "voice_rate_limited" => "자동 재접속 차단 · 잠시 후 수동 재생",
                "voice_permission" => "자동 재접속 차단 · 연결과 말하기 권한을 확인하세요.",
                _ => "자동 재접속 차단 · 채널과 연결 상태 확인 후 수동으로 재생하세요."
            } :
            feature == "음원 확보" && failed ? "곡의 이용 가능 여부를 확인해 주세요." :
            item.Event switch
            {
                Operation.Gateway => "연결이 돌아오지 않으면 네트워크와 세션 상태를 확인하세요.",
                Operation.Database => "DB 접근 권한과 잠금 상태를 확인하세요.",
                Operation.Codex => "개인 사용량 채널에서 조회와 발송 결과를 확인하세요.",
                Operation.Watch => "초대 메시지와 채널 권한을 확인하세요.",
                Operation.Audio when item.State == Recovery.First => "다음 재생 시도 결과를 확인하세요.",
                _ => $"{feature}의 진단 기록을 확인하세요."
            };
        string count = backup ? item.Attempt > 0 ? $"시도 {item.Attempt}회" : "시도 횟수 미확인" : Attempt(item);
        var prior = (_trail ?? []).Where(_x => _x.CorrelationId == item.CorrelationId && _x.Event == item.Event &&
            _x.CycleId == item.CycleId && _x.KoreanTime <= item.KoreanTime && _x != _item).OrderBy(_x => _x.KoreanTime).ToArray();
        string prefix = TrialRun.IsSimulated(item) || item.Code == "synthetic_timeout" ||
            item.Handler is { File: "bot/Panel.cs", Method: "StartAsync" } && item.Event == Operation.Audio ? "[모의 장애] " : "";
        var embed = new EmbedBuilder().WithTitle(prefix + style.Icon + " " + impact)
            .WithColor(style.Color).WithFooter(C_IncidentFooter);
        var known = ReadIds(_previous, item) ?? [];
        var work = known.Concat(prior.Select(_p => _p.WorkId).Append(item.Audio?.FirstWork).Append(item.Audio?.LastWork)
            .Append(item.WorkId).OfType<Guid>()).Where(_id => _id != Guid.Empty).Distinct().ToArray();
        // The journal holds at most ten transitions. Bound imported history as well.
        bool shortened = work.Length > 64;
        if (shortened) { work = [work[0], .. work.TakeLast(63)]; }
        string Identifiers()
        {
            string ids = C_Ids + $"Correlation ID\n{item.CorrelationId:N}";
            if (work.Length > 0) { ids += "\nWork ID · 시도 순\n" + string.Join("\n", work.Select(_id => _id.ToString("N"))); }
            if (item.CycleId is { } cycle) { ids += $"\n재생 주기 ID\n{cycle:N}"; }
            return ids;
        }
        bool crossDay = item.Started is { } firstAt &&
            firstAt.ToOffset(TimeSpan.FromHours(9)).Date != item.KoreanTime.ToOffset(TimeSpan.FromHours(9)).Date;
        string Moment(DateTimeOffset _at) => _at.ToOffset(TimeSpan.FromHours(9)).ToString(crossDay ? "MM.dd HH:mm:ss" : "HH:mm:ss");
        var timeline = new List<string>();
        if (item.Started is { } start && (prior.Length == 0 || prior[0].KoreanTime > start))
        { timeline.Add($"{Moment(start)}  최초 실패 · 중간 기록 생략"); }
        string? previousCode = null;
        foreach (var step in prior)
        {
            string code = Code(step.Code);
            string changed = code == item.Code || code == previousCode ? "" : $"\n{code}";
            previousCode = code;
            timeline.Add($"{Moment(step.KoreanTime)}  {Result(step)}" + (step.Attempt > 0 ? $" · {step.Attempt}회" : "") + changed);
        }
        timeline.Add($"{Moment(item.KoreanTime)}  {status}");
        if (timeline.Count > 5) { timeline = [timeline[0], "… 중간 경과 생략", .. timeline.TakeLast(3)]; }
        var startTime = (item.Started ?? prior.FirstOrDefault()?.KoreanTime ?? item.KoreanTime).ToOffset(TimeSpan.FromHours(9));
        var updated = item.KoreanTime.ToOffset(TimeSpan.FromHours(9));
        string duration = updated < startTime ? "미확인" : (updated - startTime) switch
        {
            { Days: > 0 } d => $"{d.Days}일 {d.Hours}시간 {d.Minutes}분",
            { Hours: > 0 } d => $"{d.Hours}시간 {d.Minutes}분 {d.Seconds}초",
            { Minutes: > 0 } d => $"{d.Minutes}분 {d.Seconds}초",
            { TotalSeconds: > 0 and < 1 } => "1초 미만",
            var d => $"{d.Seconds}초"
        };
        string scope = backup ? verified ? "새 백업의 복원 검증" : "이번 백업의 복원 가능 여부" : warning ? "전체 멘션만 생략 · 축하 카드 발송은 별도" :
            item.Event switch
            {
                Operation.Gateway => "Discord 이벤트 수신과 명령 응답",
                Operation.Audio when item.CycleId != null => "현재 곡의 재생과 음성 송출",
                Operation.Database => "공유 DB를 사용하는 기능",
                Operation.Codex => "사용량 감시 또는 개인 알림 전달",
                Operation.Message => "해당 메시지의 경험치 적립",
                Operation.Voice => "음성 활동 시간 정산",
                Operation.Command => "해당 명령의 실행 결과",
                _ => feature
            };
        string method = item.Causes.LastOrDefault()?.Type switch
        {
            "gateway_ready" when item.Event == Operation.Gateway => "자동 재접속 · 새 세션 준비 확인 (READY)",
            "gateway_resumed" when item.Event == Operation.Gateway => "자동 재접속 · 기존 세션 재개 (RESUMED)",
            _ when stable => "자동 재시도 · 30초 지속 송출 확인",
            _ when backup => "새 복원 지점 검증 통과 · 실행 방식 미확인",
            _ when probe => "자동 점검 2회 연속 통과 · 복구 방식 미확인",
            _ => "정상화 확인 · 복구 방식 미확인"
        };
        string phase = verified ? method : cancelled || ended ? status : unknown ? "처리 결과 미확인" :
            resumed ? "첫 로컬 RTP 확인 · 지속 송출 검증 전" :
            probe ? "장애 지속 · 자동 점검 중" :
            item.State == Recovery.Scheduled ? "자동 재시도 대기" + Schedule(item) :
            retry ? "자동 재시도 중 · 복구 미확인" :
            warning ? "경고 · 알림 일부 제한" :
            failed ? item.Attempt > 1 ? "복구 실패" : item.Audio?.Halt == true ? "송출 중단" : "작업 실패" :
            item.Event == Operation.Gateway ? "연결 중단 · 세션 복구 대기" : "최초 실패 · 재시도 미확인";
        string evidence = backup ? BackupSignal.Reason(item.Code) :
            item.Code.StartsWith("database_", StringComparison.Ordinal) ? item.Code switch
            {
                "database_busy" => "DB 잠금 경합",
                "database_readonly" => "DB 쓰기 제한",
                _ => "DB 접근 실패 · 원인 미확인"
            } : item.Code == "deadline_exceeded" ? "처리 시간 초과 · 원인 미확인" :
            warning ? "전체 멘션 권한 부족" : Diagnosis(item);
        if (item.Audio?.Halt == true) { evidence = evidence.Split(" · ")[0]; }
        if (evidence.StartsWith("관측된 오류 코드 ", StringComparison.Ordinal)) { evidence = "근본 원인 미확인"; }
        if (item.Audio is { LastClose: > 0 } audioCode) { evidence = $"음성 연결 종료 {audioCode.LastClose} · " + evidence; }
        var original = prior.FirstOrDefault()?.Code ?? item.Audio?.First;
        string initialCode = original == null ? item.Code : Code(original);
        string actionLabel = verified || cancelled || ended ? "후속 조치" : retry ? "사용자 조치" : item.Audio?.Halt == true ? "직접 조치 필요" : "권장 조치";
        string timing = verified || cancelled || ended ?
            $"**발생**  {Time(startTime)} → **{(verified ? "복구" : "종료")}**  {Moment(updated)} KST · {duration}" :
            $"**발생**  {ReportStyle.Observed(startTime)}";
        string header = $"**{(impact.Contains(feature, StringComparison.Ordinal) ? "상태" : feature)}**  {phase}\n" +
            $"**{(verified ? "복구 범위" : "영향")}**  {scope}\n" +
            (item.Audio?.Halt == true ? "> " : "") + $"**{actionLabel}**  {action}\n\n" +
            $"**{(verified ? "장애 당시" : "관측")}**  {evidence}\n{timing}\n" +
            $"**기록**  {count}" + (verified || cancelled || ended ? "" : $" · {Moment(updated)} 갱신") +
            "\n\n**기술 진단**\n";
        string main = header + C_Start + prefix + $"발생 {startTime:yyyy-MM-dd HH:mm:ss} KST\n갱신 {updated:yyyy-MM-dd HH:mm:ss} KST\n" +
            $"상태 {status}\n기능 {(backup ? "백업" : item.Event == Operation.Audio ? "음악" : feature)}\n" +
            (item.Event == Operation.Audio ? $"단계 {feature}\n" : "") + count +
            (unknown || item.Event == Operation.Gateway ? "" : Schedule(item)).Replace(" · ", "\n", StringComparison.Ordinal) + $"\nCode\n{item.Code}\n";
        if (verified) { main += $"복구 {updated:yyyy-MM-dd HH:mm:ss} KST · {duration}\n{method}\n"; }
        if (initialCode != item.Code) { main += $"최초 오류 {initialCode}\n"; }
        string measurements = "";
        if (backup)
        {
            main += BackupSignal.Facts(item) +
                (recovered ? "\n직전 장애 · " + BackupSignal.Reason(item.Code) : item.Next == null ? "\n재시도 예약 미확인" : "");
        }
        else
        {
            var first = prior.FirstOrDefault(_p => _p.State is Recovery.First or Recovery.Failed && _p.KoreanTime == item.Started);
            string facts = "";
            if (item.Event == Operation.Gateway && recovered && item.Started != null)
            {
                facts = item.Causes.LastOrDefault()?.Type switch
                {
                    "gateway_ready" => "복구 방식 새 세션 연결 (READY)",
                    "gateway_resumed" => "복구 방식 기존 세션 재개 (RESUMED)",
                    _ => ""
                };
                if (updated >= startTime)
                {
                    facts += FormattableString.Invariant($"\n복구 소요 {(updated - startTime).TotalSeconds:F3}초");
                }
            }
            if (item.Event == Operation.Audio && (item.Audio != null || item.Code.StartsWith("voice_", StringComparison.Ordinal)))
            {
                string delivery = Sent(item) ? "첫 로컬 RTP 확인" : "첫 로컬 RTP 미확인";
                if (item.CycleId != null && item.Attempt > 0) { facts = $"현재 시도 {item.Attempt}회차 · {delivery}"; }
                if (item.Audio is { } audio)
                {
                    string joins = audio.Attempts == 0 ? "자동 재접속 기록 없음" :
                        $"자동 재접속 {audio.Attempts}회 · " + (audio.Successes == 0 ? "성공 기록 없음" : $"성공 {audio.Successes}회");
                    facts += $"\n재생 주기 누적\n{joins}";
                }
                if (!stable) { facts += "\n실제 청취 미확인"; }
            }
            string reason = Diagnosis(item).Replace(" · ", "\n", StringComparison.Ordinal);
            reason = reason.Replace(". ", ".\n", StringComparison.Ordinal);
            main += reason.StartsWith("관측된 오류 코드 ", StringComparison.Ordinal) ? "근본 원인 미확인" : reason;
            if (!string.IsNullOrWhiteSpace(facts)) { measurements = "\n" + facts.Trim(); }
            string Read(Incident _event) => string.Join("\n", _event.Causes.Select(VoiceEvidence).Where(_s => _s.Length > 0))
                .Replace("실패 시점 Voice ", "Voice ", StringComparison.Ordinal)
                .Replace("실패 당시 Voice ", "Voice ", StringComparison.Ordinal)
                .Replace(" · FFmpeg ", "\nFFmpeg ", StringComparison.Ordinal)
                .Replace(" · 간격 ", "\n간격 ", StringComparison.Ordinal)
                .Replace(" · ", "\n", StringComparison.Ordinal)
                .Replace(" 평균/p95/p99/최대 ", "\n평균/p95/p99/최대\n", StringComparison.Ordinal)
                .Replace(" (최초 ", "\n(최초 ", StringComparison.Ordinal);
            string initial = first == null ? "" : Read(first);
            string last = Read(item);
            if (item.Audio is { } history)
            {
                string Close(int _code) => _code > 0 ? $"종료 {_code}" : "종료 코드 미관측";
                if (history.FirstWork == history.LastWork && (first == null || first.WorkId == history.FirstWork))
                {
                    initial = last.Length > 0 ? last : Close(history.FirstClose);
                    last = "";
                }
                else
                {
                    if (initial.Length == 0) { initial = first == null ? Close(history.FirstClose) : Code(first.Code); }
                    if (last.Length == 0) { last = Close(history.LastClose); }
                }
            }
            if (initial.Length > 0) { measurements += "\n[최초 실패 당시]\n" + initial; }
            if (last.Length > 0) { measurements += "\n[최근 실패 당시]\n" + last; }
        }
        string Block(bool _compact, bool _omitTimeline = false) => main + (_compact ? "" : measurements) +
            (backup ? "" : "\n[Source]\n" + Trace(item, _compact)) +
            (_compact ? "\n… 관측·중간 경과 일부 생략" : _omitTimeline ? "\n… 중간 경과 생략" :
                "\n[Timeline]\n" + string.Join("\n", timeline)) +
            (shortened ? "\n… 중간 작업 ID 일부 생략" : "") + Identifiers() + "\n```";
        int budget = PanelLayout.ReportBudget("[시험] " + embed.Title, C_IncidentFooter);
        string description = Block(false);
        if (description.Length > budget) { description = Block(false, true); }
        if (description.Length > budget) { description = Block(true); }
        while (description.Length > budget && work.Length > 2)
        {
            shortened = true;
            work = [work[0], .. work[2..]];
            description = Block(true);
        }
        embed.WithDescription(description);
        return new(embed.Build(), string.IsNullOrEmpty(_panel) ? null : Latest()) { Report = true, Banner = style.Banner };
    }
}
