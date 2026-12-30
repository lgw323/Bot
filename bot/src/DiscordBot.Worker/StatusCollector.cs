using System.Text.Json;
using System.Globalization;

namespace DiscordBot.Worker;

// The sampler provides allowlisted values. No shell, service control or backup path in the Bot.
internal sealed class StatusCollector(TimeProvider _clock, Func<StatusCollector.Sample> _read)
{
    internal sealed record Exit(string Unit, string Result, long Finished);
    internal sealed record Sample(long Observed, string Summary, string Timers, bool Active,
        bool? Protected, bool? Pending, Exit[] Jobs, string Update = "미확인", string Manual = "미확인", string? Inbox = null, ReleaseStatus? Release = null);

    // pi-service-status v2 projection, read from a local read-only copy. Ignore unrelated jobs.
    internal static StatusCollector FromFile(TimeProvider _time, FileInfo _file, FileInfo? _inbox = null) => new(_time, () =>
    {
        _file.Refresh();
        if (!_file.Exists || _file.Length is < 1 or > 32768 || _file.LinkTarget != null)
        {
            throw new InvalidDataException();
        }
        using var file = _file.OpenRead();
        if (file.Length > 32768) { throw new InvalidDataException(); }
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
        var root = doc.RootElement;
        static JsonElement Get(JsonElement _row, string _key) =>
            _row.ValueKind == JsonValueKind.Object && _row.TryGetProperty(_key, out var value) ? value : default;
        static long? Time(JsonElement _row, string _key)
        {
            var value = Get(_row, _key);
            return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: >= 17 } raw &&
                (raw.EndsWith('Z') || raw[^6] is '+' or '-') && value.TryGetDateTimeOffset(out var stamp) ? stamp.ToUnixTimeSeconds() : null;
        }
        if (Get(root, "version").GetInt32() != 2 || Time(root, "time") is not long observed) { throw new InvalidDataException(); }
        bool? Flag(string _key) => Get(root, _key).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
        JsonElement Timer(string _key) => Get(Get(root, "timers"), "discordbot-" + _key + ".timer");
        static string? Text(JsonElement _row, string _key) =>
            Get(_row, _key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        string Result(JsonElement _row, bool _empty = false)
        {
            string job = Text(_row, "result") switch
            {
                "exec-condition" when _empty => "요청 없음 · 최근 실행 조건 미충족",
                "exec-condition" => "실행 조건 미충족 · 원인 미확인",
                "success" when Time(_row, "last") is long last && last <= observed => "최근 실행 성공",
                "failed" or "exit-code" or "timeout" or "signal" or "oom-kill" or "watchdog" or "core-dump" => "최근 실행 실패",
                _ => "미확인"
            };
            string timer = Text(_row, "state") switch
            {
                "active" => "활성",
                "inactive" => "비활성",
                "failed" => "실패",
                _ => "미확인"
            };
            string enabled = Text(_row, "enabled") switch
            {
                "enabled" => "활성",
                "disabled" or "masked" => "비활성",
                _ => "미확인"
            };
            string stamp = Time(_row, "last") is long at && at <= observed
                ? $"\n최근 실행  {DateTimeOffset.FromUnixTimeSeconds(at).ToOffset(TimeSpan.FromHours(9)):MM.dd HH:mm:ss} KST" : "";
            return job == "미확인" && timer == "미확인" && enabled == "미확인" && stamp.Length == 0 ? "미확인" :
                $"{job}\n타이머 {timer} · 부팅 시 자동 시작 {enabled}{stamp}";
        }
        var backup = Timer("backup");
        var extensions = Get(root, "extensions");
        var report = Get(Get(extensions, "backups"), "discordbot");
        if (Time(extensions, "projection") is long projected && observed - projected is < 0 or > 180)
        {
            report = default;
        }
        string summary = JsonSerializer.Serialize(new
        {
            status = Text(report, "status"),
            attempted = Time(report, "attempted"),
            verified = Time(report, "verified"),
            success = Time(report, "success"),
            data = Time(report, "data"),
            due = Time(report, "due"),
            phase = Text(report, "phase"),
            reason = Text(report, "reason"),
            attempt = Get(report, "attempt") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out int n) ? n : (int?)null,
            daily = Get(report, "daily").ValueKind == JsonValueKind.True
        });
        var timers = JsonSerializer.Serialize(new[] { new { unit = "discordbot-backup.timer", next = Time(backup, "next") * 1000000 } });
        var release = Get(extensions, "release");
        var status = new ReleaseStatus(Text(release, "current"), Text(release, "previous"),
            Text(release, "source_full") ?? Text(release, "source"), Text(release, "transaction"),
            Time(release, "completed") is long done && done <= observed ? DateTimeOffset.FromUnixTimeSeconds(done) : null);
        var manual = Timer("manual");
        bool? pending = Flag("manual_pending");
        if (Text(manual, "result") == "exec-condition" && pending == false) { pending = null; }
        string? inbox = _inbox == null ? null : ReadInbox(_inbox);
        return new(observed, summary, timers, Text(backup, "state") == "active", Flag("watch_python_protected"), pending,
            [new("discordbot-backup.service", Text(backup, "result") ?? "", Time(backup, "last") ?? 0)],
            Result(Timer("update")), Result(manual, inbox == "대기 요청 없음" && Flag("watch_python_protected") == false), inbox, status);
    });

    // Same status vocabulary as Python RequestInbox._snapshot. Never return receipt/history or accept requests.
    private static string ReadInbox(FileInfo _file)
    {
        try
        {
            _file.Refresh();
            if (_file.LinkTarget != null) { return "미확인"; }
            using var stream = _file.OpenRead();
            if (stream.Length is < 1 or > 131072) { return "미확인"; }
            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 6 });
            var row = doc.RootElement;
            if (!row.TryGetProperty("operation", out var op) || op.GetString() is not ("update" or "restart") ||
                !row.TryGetProperty("receipt", out var receipt) || receipt.GetString() is not { Length: 64 } id ||
                !id.All(char.IsAsciiHexDigitLower) || !row.TryGetProperty("result", out var result))
            {
                return "미확인";
            }
            string? label = result.GetString() switch
            {
                "pending" => "처리 대기",
                "in_progress" => "처리 중",
                "ok" => "완료",
                "failed" => "실패",
                "ok_cleanup_failed" => "완료 · 정리 실패",
                _ => null
            };
            if (label == null) { return "미확인"; }
            return (op.GetString() == "restart" ? "재시작" : "업데이트") + " · " + label;
        }
        catch (FileNotFoundException) { return "대기 요청 없음"; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return "미확인";
        }
    }

    // LC_ALL=C, TZ=UTC, systemctl show and list-timers --output=json.
    internal static Sample FromSystemd(long _observed, string _summary, string _show, string _timers,
        bool? _protected, bool? _pending)
    {
        if (_show.Length > 65536) { throw new InvalidDataException(); }
        bool active = false;
        List<Exit> jobs = [];
        HashSet<string> seen = [];
        foreach (string block in _show.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            Dictionary<string, string> fields = [];
            foreach (string line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pair = line.Split('=', 2);
                if (pair.Length != 2 || !fields.TryAdd(pair[0], pair[1])) { throw new InvalidDataException(); }
            }
            if (!fields.TryGetValue("Id", out var unit) || !seen.Add(unit)) { throw new InvalidDataException(); }
            if (unit == "discordbot-backup.timer")
            {
                active = fields.GetValueOrDefault("LoadState") == "loaded" && fields.GetValueOrDefault("ActiveState") == "active";
            }
            else if (unit is "discordbot-backup.service" or "discordbot-backup-daily.service" or "discordbot-backup-retry.service"
                && fields.TryGetValue("Result", out var result) && DateTimeOffset.TryParseExact(fields.GetValueOrDefault("ExecMainExitTimestamp"),
                    ["ddd yyyy-MM-dd HH:mm:ss 'UTC'", "ddd yyyy-MM-dd HH:mm:ss.FFFFFF 'UTC'"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
            {
                jobs.Add(new(unit, result, stamp.ToUnixTimeSeconds()));
            }
        }
        return new(_observed, _summary, _timers, active, _protected, _pending, jobs.ToArray());
    }

    internal static StatusCollector Synthetic(TimeProvider _time)
    {
        long start = _time.GetUtcNow().ToUnixTimeSeconds();
        string summary = JsonSerializer.Serialize(new
        {
            attempted = start - 120,
            data = start - 115,
            verified = start - 110,
            status = "success",
            daily = true
        });
        long next = (start + 18000) / 86400 * 86400 + 86400 - 18000;
        var timers = JsonSerializer.Serialize(new[] { new { unit = "discordbot-backup.timer", next = next * 1000000 } });
        return new(_time, () => new(_time.GetUtcNow().ToUnixTimeSeconds(), summary, timers, true, true, true, []));
    }

    internal Evidence Read()
    {
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        try
        {
            var sample = _read();
            if (now - sample.Observed is < 0 or > 60)
            {
                return new(Backup.Unknown with { Result = "오래된 관측 또는 시각 불일치" }, null, null);
            }
            var backup = Backup.Read(sample.Summary, sample.Observed, now, Next(sample.Timers), sample.Active);
            var job = sample.Jobs.Where(_x => (_x.Unit is "discordbot-backup.service" or "discordbot-backup-retry.service" or
                "discordbot-backup-daily.service") && _x.Result != "exec-condition" && _x.Finished > 0 && _x.Finished <= sample.Observed)
                .MaxBy(_x => _x.Finished);
            if (backup.Signal?.Waiting != true && job?.Result is "failed" or "exit-code" or "timeout" or "oom-kill" or "signal" or "core-dump" && sample.Summary.Length <= 4096)
            {
                using var doc = JsonDocument.Parse(sample.Summary, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (!doc.RootElement.TryGetProperty("data", out var point) || point.ValueKind != JsonValueKind.Number ||
                    job.Finished > point.GetDouble())
                {
                    backup = backup with
                    {
                        Result = "백업 서비스 실패",
                        Checks = backup.Signal is { Success: false } ? backup.Checks : Backup.Unknown.Checks,
                        Signal = backup.Signal is { Success: true } ? null : backup.Signal
                    };
                }
            }
            return new(backup, sample.Protected, sample.Pending, sample.Update, sample.Manual, sample.Inbox, sample.Release, DateTimeOffset.FromUnixTimeSeconds(sample.Observed));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            return new(Backup.Unknown, null, null);
        }
    }

    private static long? Next(string _timers)
    {
        if (_timers.Length > 8192)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(_timers, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var timer = doc.RootElement.EnumerateArray().SingleOrDefault(_t =>
                _t.TryGetProperty("unit", out var unit) && unit.GetString() == "discordbot-backup.timer");
            return timer.ValueKind == JsonValueKind.Object && timer.TryGetProperty("next", out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long us) && us is > 0 and < 253402300799000000 ? us / 1000000 : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
