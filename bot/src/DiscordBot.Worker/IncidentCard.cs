using Discord;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal static partial class Admin
{
    internal static string Result(Incident _item) => _item.Event == Operation.Audio ? AudioStage(_item) : Stage(_item.State);
    private static string Time(DateTimeOffset _time) => _time.ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd HH:mm:ss");

    // Journal strings are bounded, but only diagnostic vocabulary is suitable for a channel.
    private static string Code(string _code)
    {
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
        return $"{type}.{method}\nbot/src/DiscordBot.Worker/{_site.File[4..]} L{_site.Line}";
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

    private static string Trace(Incident _item)
    {
        var lines = _item.Causes.Where(_c => !_c.Type.StartsWith("gw_", StringComparison.Ordinal) &&
            !_c.Type.StartsWith("rtp_", StringComparison.Ordinal)).Select(_c =>
        {
            string kind = _c.Type is "VoiceFault" or "MediaFailure" or "ToolFailure" or "HttpException" or "SqliteException"
                or "HttpRequestException" or "InvalidDataException" or "TaskCanceledException" or "IOException"
                || Regex.IsMatch(_c.Type, @"\A[A-Za-z]{1,70}Exception\z") &&
                    Type.GetType("System." + _c.Type)?.IsSubclassOf(typeof(Exception)) == true ? _c.Type : "Exception";
            return $"{kind} · 발생 {Site(_c.Origin)}";
        });
        if (_item.Causes is [var cause, var gateway, var rtp] && cause.Type != "VoiceFault" &&
            gateway.Type.StartsWith("gw_", StringComparison.Ordinal) && rtp.Type.StartsWith("rtp_", StringComparison.Ordinal))
        {
            lines = lines.Prepend($"VoiceFault · 발생 {Site(gateway.Origin)}");
        }
        return string.Join("\n", lines.Append($"처리 {Site(_item.Handler)}"));
    }

    internal const string C_IncidentFooter = "DiscordBot · 사건 기록";
    internal static string Identity(Guid _id) => $"Correlation ID\n`{_id:N}`";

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
        string feature = Feature(item);
        string status = Result(item);
        string impact = backup ? recovered ? "새 복원 지점을 검증했습니다" :
            item.State == Recovery.Scheduled ? "백업 중간 실패 · 재시도 대기" :
            item.Code.StartsWith("backup_conflict_", StringComparison.Ordinal) ? "백업 중 충돌이 발생했습니다" : "백업을 완료하지 못했습니다" :
            recovered ? ended ? "송신 재개 후 곡이 끝났습니다" : $"{feature} 복구" :
            cancelled ? $"{feature} 작업이 취소됐습니다" :
            resumed ? "음악 송신을 재개했습니다" :
            item.State == Recovery.Retrying ? $"{feature} 재시도 중" :
            item.Audio is { LastClose: > 0 } voice ? $"음성 연결이 끊겼습니다 · {voice.LastClose}" :
            feature == "음원 확보" ? failed && item.Attempt == 3 ? "음원 확보 실패 · 3회 소진" : "음원을 확보하지 못했습니다" :
            feature == "FFmpeg 디코딩" ? "FFmpeg 디코딩 실패" :
            feature == "음원 디코딩" ? "음원을 디코딩하지 못했습니다" :
            item.Code == "birthday_mention_denied" ? "전체 멘션을 생략했습니다" :
            $"{feature}에 문제가 발생했습니다";
        string action = recovered ? "필요 없음" : cancelled ? "자동 처리 종료" :
            item.State == Recovery.Scheduled ? "자동 재시도 대기" + Schedule(item) :
            item.State == Recovery.Retrying ? "자동 처리 중" :
            backup ? "게시 기록과 격리 복원 결과를 대조해 주세요." :
            item.Audio is { Halt: true } ? "자동 재접속 차단 · " + Diagnosis(item).Replace("자동 재접속 금지 · ", "", StringComparison.Ordinal) :
            feature == "음원 확보" && failed ? "곡의 이용 가능 여부를 확인해 주세요." :
            item.State == Recovery.First ? "후속 결과를 확인 중입니다." : $"{feature}의 진단 기록을 확인해 주세요.";
        string badge = verified ? "✅" : failed ? "⛔" : cancelled || ended ? "⏹" : "⏳";
        string count = backup ? item.Attempt > 0 ? $"시도 {item.Attempt}회" : "시도 횟수 미확인" : Attempt(item);
        var prior = (_trail ?? []).Where(_x => _x.CorrelationId == item.CorrelationId && _x.Event == item.Event &&
            _x.CycleId == item.CycleId && _x.KoreanTime <= item.KoreanTime && _x != _item).OrderBy(_x => _x.KoreanTime).ToArray();
        bool counted = item.Attempt > 1 && item.Started != null;
        string progress = item.Started == null ? $"감지 → {status}" :
            $"최초 실패 → {(counted ? count + " → " : "")}{status}";
        string summary = counted ? "" : " · " + count;
        string prefix = TrialRun.IsSimulated(item) || item.Code == "synthetic_timeout" ||
            item.Handler is { File: "bot/Panel.cs", Method: "StartAsync" } && item.Event == Operation.Audio ? "[모의 장애] " : "";
        var embed = new EmbedBuilder().WithTitle(prefix + impact)
            .WithColor(verified ? 0x42bd87u : failed ? 0xef6059u : cancelled || ended ? 0x98a3b0u : 0xff973eu)
            .WithDescription($"{badge} **{progress}**\n`{item.Code}`{summary}\n**조치**  {action}")
            .WithFooter(C_IncidentFooter);
        string ids = Identity(item.CorrelationId);
        var previousIds = _previous?.Fields.FirstOrDefault(_f => _f.Name == "식별자").Value ?? "";
        IEnumerable<Guid> known = previousIds.StartsWith(ids + "\nWork ID · 시도 순\n", StringComparison.Ordinal)
            ? previousIds.Split('\n').Skip(3).TakeWhile(_s => Regex.IsMatch(_s, @"\A\x60[a-f0-9]{32}\x60\z"))
                .Take(10).Select(_s => Guid.ParseExact(_s[1..^1], "N")) : [];
        var work = known.Concat(prior.Select(_p => _p.WorkId).Append(item.Audio?.FirstWork).Append(item.Audio?.LastWork)
            .Append(item.WorkId).OfType<Guid>()).Where(_id => _id != Guid.Empty).Distinct().ToArray();
        if (work.Length > 0) { ids += "\nWork ID · 시도 순\n" + string.Join("\n", work.Select(_id => $"`{_id:N}`")); }
        if (item.CycleId is { } cycle) { ids += $"\n재생 주기 ID\n`{cycle:N}`"; }
        var timeline = new List<string>();
        if (item.Started is { } start && (prior.Length == 0 || prior[0].KoreanTime > start))
        { timeline.Add($"{Time(start)}  최초 실패 · 중간 기록 생략"); }
        foreach (var step in prior)
        {
            string changed = Code(step.Code) == item.Code ? "" : $" · {Code(step.Code)}";
            timeline.Add($"{Time(step.KoreanTime)}  {Result(step)}" + (step.Attempt > 0 ? $" · {step.Attempt}회" : "") + changed);
        }
        timeline.Add($"{Time(item.KoreanTime)}  {status}");
        if (timeline.Count > 5) { timeline = [timeline[0], "… 중간 경과 생략", .. timeline.TakeLast(3)]; }
        embed.AddField("경과 · KST", string.Join("\n", timeline));
        if (backup)
        {
            embed.AddField("게시 · 복원", BackupSignal.Facts(item) +
                (recovered ? "\n직전 장애 · " + BackupSignal.Reason(item.Code) : item.Next == null ? "\n재시도 예약 미확인" : ""));
        }
        else
        {
            var first = prior.FirstOrDefault(_p => _p.State is Recovery.First or Recovery.Failed && _p.KoreanTime == item.Started);
            string facts = "";
            if (item.Event == Operation.Audio)
            {
                string delivery = Sent(item) ? "첫 로컬 RTP 확인" : "첫 로컬 RTP 미확인";
                if (item.CycleId != null && item.Attempt > 0) { facts = $"현재 시도 {item.Attempt}회차 · {delivery}"; }
                if (item.Audio is { } audio)
                {
                    string joins = audio.Attempts == 0 ? "자동 재접속 기록 없음" :
                        $"자동 재접속 {audio.Attempts}회 · " + (audio.Successes == 0 ? "성공 기록 없음" : $"성공 {audio.Successes}회");
                    facts += $"\n재생 주기 누적 · {joins}";
                }
                if (!stable) { facts += "\n실제 청취 미확인"; }
            }
            if (!recovered && !cancelled && !resumed && item.State != Recovery.Retrying && item.Audio?.Halt != true)
            { facts += "\n" + Diagnosis(item); }
            if (!string.IsNullOrWhiteSpace(facts)) { embed.AddField("관측", facts.Trim()); }
            string Read(Incident _event) => string.Join("\n", _event.Causes.Select(VoiceEvidence).Where(_s => _s.Length > 0))
                .Replace("실패 시점 Voice ", "Voice ", StringComparison.Ordinal)
                .Replace("실패 당시 Voice ", "Voice ", StringComparison.Ordinal)
                .Replace(" · FFmpeg ", "\nFFmpeg ", StringComparison.Ordinal)
                .Replace(" · 간격 ", "\n간격 ", StringComparison.Ordinal);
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
            if (initial.Length > 0) { embed.AddField("최초 실패 당시", initial); }
            if (last.Length > 0) { embed.AddField("최근 실패 당시", last); }
            string trace = Trace(item);
            if (trace.Length > 1024)
            {
                trace = string.Join("\n", trace.Split('\n').Take(2)) + "\n… 예외 경로 일부 생략\n처리 " + Site(item.Handler);
            }
            embed.AddField(item.Event == Operation.Audio ? "개발 추적 · 실패 당시" : "개발 추적", trace);
        }
        embed.AddField("식별자", ids);
        string banner = backup && recovered ? "backup" : stable ? "stable" : ended || cancelled ? "stop" :
            resumed ? "first" : recovered ? "fixed" : item.Audio is { Halt: true, LastClose: 4021 } ? "blocked" :
            item.State == Recovery.Scheduled ? "retry" : failed && feature == "음원 확보" ? "source" : failed ? "fault" : "check";
        return new(embed.Build(), string.IsNullOrEmpty(_panel) ? null : Latest()) { Banner = banner };
    }
}
