using System.Globalization;

namespace DiscordBot.Worker;

internal sealed record PanelCheck(string Label, string State);
internal sealed record PanelBody(PanelCheck[] Checks, string Summary, string Details, long Age = -1)
{
    internal string AgeText => Age < 0 ? "미확인" :
        $"{Age / 3600}시간" + (Age / 60 % 60 == 0 ? "" : $" {Age / 60 % 60}분");
    internal string Services => string.Join(" · ", Checks.Select(_c => $"{_c.Label} {_c.State}"));
    internal string[] Values { get; init; } = [];
    internal string Alt => Services + (Values.Length == 0 ? $" · 데이터 경과 {AgeText} · 기준 25시간" :
        $" · 최근 30분 추세 · Gateway {Values[0]}, 구간 CPU {Values[1]}, RSS {Values[2]}");

    private static string Time(DateTimeOffset _at) => _at.ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd HH:mm:ss 'KST'");
    internal static double? Cpu(BotSnapshot _point) => _point.ProcessorTime == null ? _point.Cpu : _point.IntervalCpu;

    internal static PanelBody Bot(BotSnapshot? _bot, bool _stale, bool _connected, string _database, string _watch,
        string _music, string _recovery)
    {
        PanelCheck[] checks = [new("음악", _music), new("DB", _stale ? "미확인" : _database),
            new("명령 등록", !_stale && _bot?.Registered == true ? "완료" : "미확인"), new("Watch 초대 정리", _stale ? "미확인" : _watch)];
        string issue = _stale ? "관측 지연 · 재확인 필요" : !_connected ? "Discord 연결 미확인" :
            _database != "정상" ? $"공유 DB {_database}" : _watch != "정상" ? $"Watch 초대 정리 {_watch}" :
            _music != "준비 완료" ? "음악 " + _music : _bot?.Registered != true ? "명령 등록 미확인" :
            _bot.Latency <= 0 || _bot.Cpu == null || _bot.Rss == null ? "지표 수집 확인 필요" : "";
        string uptime = _bot?.Uptime is { } up ? (up.Days > 0 ? $"{up.Days}일 {up.Hours}시간" :
            up.Hours > 0 ? $"{up.Hours}시간 {up.Minutes}분" : $"{up.Minutes}분") + " 가동 중" : "가동 시간 미확인";
        string summary = issue.Length > 0 ? $"## ⚠️ {issue}" : $"## 🕒 {_recovery}{uptime}";
        string details = _bot == null ? "관측 미확인" :
            (string.IsNullOrEmpty(_bot.Recent) || _bot.Recent == "기록 없음" ? "ⓘ  최근 장애 없음" : $"ⓘ  최근 사건  {_bot.Recent}") +
            (issue.Length > 0 ? $"\n{uptime} · 서비스 상태를 확인하세요." : "") +
            $"\n\n-# CPU 1코어 · 시작 후 평균 {(_bot.Cpu is { } avg ? $"{avg:F1}%" : "미확인")} · 구간별 추세" +
            $"\n-# {Time(_bot.Observed)} 관측 · 릴리스 → 배포 상태";
        static string Value(double? _number, string _unit, string _format) =>
            _number?.ToString(_format, CultureInfo.InvariantCulture) is { } n ? n + _unit : "수집 중";
        var sample = _stale ? null : _bot;
        return new(checks, summary, details)
        {
            Values = [Value(_connected && sample?.Latency > 0 ? sample.Latency : null, " ms", "0"),
                Value(sample == null ? null : Cpu(sample), "%", "F1"), Value(sample?.Rss, " MiB", "0.#")]
        };
    }

    internal static PanelBody BackupReport(Backup _backup, bool _verified, bool _failure, bool _overdue, DateTimeOffset? _observed, DateTimeOffset? _now)
    {
        string Local(DateTimeOffset? _time, string _unknown)
        {
            if (_time == null || _now == null) { return _unknown; }
            var zone = TimeSpan.FromHours(9);
            var at = _time.Value.ToOffset(zone);
            string date = (at.Date - _now.Value.ToOffset(zone).Date).Days switch
            {
                -1 => "어제",
                0 => "오늘",
                1 => "내일",
                _ => at.ToString("MM.dd")
            };
            return $"{date} {at:HH:mm}";
        }
        string point = _backup.Point == "미확인" ? "복원 가능 시점 미확인" :
            (_verified ? "" : "이전 ") + Local(_backup.PointAt, _backup.Point) + " 데이터로 복원 가능";
        string alert = _failure ? "최근 시도 · " + _backup.Result :
            !_verified ? _backup.Result == "성공" ? "최근 검증 미확인" : _backup.Result :
            _overdue ? "백업 기한 확인 필요" : "";
        var body = new PanelBody(_backup.Checks, "## 💾 " + point, "", _backup.Age);
        string info = (alert.Length > 0 ? $"⚠️ **{alert}**\n최근 시도 {_backup.Attempted ?? "미확인"} · 마지막 성공 {_backup.LastSuccess}\n" : "") +
            (_backup.Checks.Any(_c => _c.State is "실패" or "진행 중" or "미확인") ?
                string.Join(" · ", _backup.Checks.Where(_c => _c.State != "확인").Select(_c => _c.Label + " " + _c.State)) + "\n" : "") +
            (_backup.Signal is { Success: false } signal ? BackupSignal.Reason(signal.Code) + "\n" : "") +
            (_backup.Age >= 90000 ? $"⚠️ {body.AgeText} 경과 · {_backup.Goal}\n" : "") +
            (_backup.Deployment == "시간 조건 충족" ? "✅" : "⚠️") + " 배포 전 6시간 미만 " + _backup.Deployment.Replace("시간 조건", "조건", StringComparison.Ordinal) +
            (_backup.Verified == "미확인" ? "\n\n❔ 복원 검증 미확인" : $"\n\n✅ {Local(_backup.VerifiedAt, _backup.Verified)} 복원 검증 통과") +
            $"\n\n🕒 다음 정기 백업 {Local(_backup.NextAt, _backup.Next)}\n\n-# 재시도 {_backup.Retry} · {(_observed is { } at ? Time(at) + " 기준" : "관측 미확인")}";
        return body with { Details = info };
    }
}
