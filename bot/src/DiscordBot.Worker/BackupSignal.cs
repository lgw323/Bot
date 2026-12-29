using System.Text.Json;

namespace DiscordBot.Worker;

// Only the read-only status projection is available to the Worker. No backup commands or paths.
internal sealed record BackupSignal(string Code, string Phase, long Attempted, long Verified, long Point,
    long Due, int? Attempt, bool Success)
{
    private static readonly Dictionary<string, string> S_Conflicts = new()
    {
        ["worker_state_changed"] = "스냅샷 중 Worker 상태 변경",
        ["remote_readback"] = "원격 기준 변경",
        ["remote_identity"] = "원격 식별자 충돌",
        ["remote_capacity"] = "원격 보존 한도",
        ["local_capacity"] = "로컬 보존 한도",
        ["operation_lock"] = "작업 잠금 충돌",
        ["restore_download"] = "복원 다운로드 경로 충돌",
        ["restore_target"] = "복원 대상 충돌",
        ["unknown"] = "충돌 유형 미확인"
    };

    internal static BackupSignal? Read(JsonElement _row, string _status, string _phase, long _attempted,
        long _verified, long _point, long _due)
    {
        if (_status is not ("failed" or "waiting" or "success")) { return null; }
        bool success = _status == "success";
        if (success && _verified < _attempted) { return null; }
        var reason = _row.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        string code = !success && reason?.StartsWith("ConflictError/", StringComparison.Ordinal) == true
            ? "backup_conflict_" + (S_Conflicts.ContainsKey(reason[14..]) ? reason[14..] : "unknown") : "backup_failure";
        int? attempt = _row.TryGetProperty("attempt", out var number) && number.ValueKind == JsonValueKind.Number &&
            number.TryGetInt32(out int n) && n is >= 0 and <= 99 ? n + 1 : null;
        return new(code, _phase is "snapshot" or "publish" or "verify" or "rotation" ? _phase : "unknown",
            _attempted, _verified, _point, _due, attempt, success)
        { Waiting = _status == "waiting" };
    }

    internal bool Waiting { get; init; }

    private static DateTimeOffset Time(long _stamp) => DateTimeOffset.FromUnixTimeSeconds(_stamp).ToOffset(TimeSpan.FromHours(9));
    internal static string Reason(string _code) => _code.StartsWith("backup_conflict_", StringComparison.Ordinal)
        ? S_Conflicts.GetValueOrDefault(_code[16..], "충돌 유형 미확인") : "실패 원인 미확인";
    internal string Summary => Describe(true);
    internal string Describe(bool _includePoint)
    {
        string phase = Phase switch
        {
            "snapshot" => "스냅샷",
            "publish" => "게시",
            "verify" => "검증",
            "rotation" => "보존 정리",
            _ => "미확인"
        };
        string publication = Success || Phase is "verify" or "rotation" ? "확인" :
            Phase == "snapshot" ? "미실행" : "미확인";
        return $"단계 {phase} · 원격 게시 {publication}\n" +
            (Verified > 0 ? $"{(Success ? "복원" : "최근 복원")} 검증 {Time(Verified):MM.dd HH:mm:ss} KST" +
                (_includePoint ? $"\n데이터 {Time(Point):MM.dd HH:mm:ss} KST" : "") : "복원 검증 미확인") +
            (Success ? "" : "\n" + Reason(Code));
    }

    // Reuse the v1 journal's fixed-code evidence and admin category so the prior Worker can read the same file.
    internal Incident? Change(Incident? _last)
    {
        var time = Time(Success ? Verified : Attempted);
        if (_last != null && (time < _last.KoreanTime || _last.State == Recovery.Recovered && time == _last.KoreanTime)) { return null; }
        var active = _last is { State: not Recovery.Recovered } ? _last : null;
        if (Success && (active == null || time <= active.KoreanTime || Time(Attempted) < active.KoreanTime)) { return null; }
        var state = Success ? Recovery.Recovered : Waiting || Due > 0 ? Recovery.Scheduled : Recovery.Failed;
        string code = Success ? active!.Code : Code;
        if (active?.KoreanTime == time && active.Code == code && active.State == state &&
            (active.Next?.ToUnixTimeSeconds() ?? 0) == Due) { return null; }
        return new(Operation.Admin, code, active?.CorrelationId ?? Guid.NewGuid(), Attempt ?? 0, 0, state, time,
            null, [new($"backup_{Phase}_{Verified}_{Point}", null)], Next: Due > 0 ? Time(Due) : null);
    }

    internal static string Facts(Incident _item)
    {
        if (_item.Causes.FirstOrDefault()?.Type.Split('_') is ["backup", var phase, var verification, var point] &&
            long.TryParse(verification, out long v) && long.TryParse(point, out long p) && p >= 0 && p <= v && v < 4102444800)
        {
            return new BackupSignal(_item.Code, phase, 0, v, p, 0, null, _item.State == Recovery.Recovered).Summary;
        }
        return "게시 · 복원 검증 미확인";
    }
}
