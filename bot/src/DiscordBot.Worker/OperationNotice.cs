using Discord;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

// The CLI owns the result and Python owns its receipt. C# only writes its own notification cursor.
internal sealed class OperationNotice
{
    private sealed record Outcome(int Version, string Id, string Operation, string Source, string Result,
        string Stage, string Release, string Timestamp, string? Receipt);
    private sealed record Receipt(int Version, string Key, string Phase);
    private sealed record Cursor(int Version, string Key, string Phase, DateTimeOffset At, ulong App, ulong Channel);
    private static readonly JsonSerializerOptions S_Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 3
    };
    private static readonly Dictionary<string, string> S_Stages = new()
    {
        ["accepted"] = "접수",
        ["build"] = "빌드",
        ["preflight"] = "사전 검사",
        ["test"] = "검사",
        ["compatibility"] = "호환성 검사",
        ["backup"] = "백업",
        ["publish"] = "배포 준비",
        ["stop"] = "서비스 중지",
        ["activate"] = "버전 전환",
        ["start"] = "시작",
        ["readiness"] = "준비 확인",
        ["smoke"] = "기능 확인",
        ["audit"] = "결과 기록",
        ["retention"] = "보존본 정리",
        ["complete"] = "완료 확인",
        ["unchanged"] = "변경 없음",
        ["checkpoint"] = "상태 보존",
        ["interrupted"] = "중단 확인",
        ["unknown"] = "미확인"
    };
    private const string C_Cursor = "csharp-operation-notice.json";
    private readonly TestServer M_Site;
    private readonly DirectoryInfo M_State;
    private readonly TimeProvider M_Clock;
    private DateTimeOffset M_Next;
    private int M_Busy;
    internal string? Summary { get; private set; }

    private OperationNotice(TestServer _site, DirectoryInfo _state, TimeProvider _clock)
    {
        M_Site = _site;
        M_State = _state;
        M_Clock = _clock;
    }

    internal static OperationNotice? For(TestServer _site, DirectoryInfo _state, TimeProvider _clock) =>
        _site.LiveSite ? new(_site, _state, _clock) : null;

    private T? Read<T>(string _name) where T : class
    {
        var file = new FileInfo(Path.Combine(M_State.FullName, _name));
        try
        {
            if (M_State.LinkTarget != null || file.LinkTarget != null || file.Length is < 1 or > 4096)
            {
                throw new InvalidDataException();
            }
            using var stream = file.OpenRead();
            if (stream.Length is < 1 or > 4096) { throw new InvalidDataException(); }
            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return JsonSerializer.Deserialize<T>(bytes, S_Options) ?? throw new InvalidDataException();
        }
        catch (FileNotFoundException) { return null; }
    }

    private static bool ValidReceipt(int _version, string _key, string _phase) =>
        _version == 1 && Regex.IsMatch(_key, @"\A[a-f0-9]{32}:(ok|failed|ok_cleanup_failed)\z") &&
        _phase is "claimed" or "delivered" or "rejected";

    private static DateTimeOffset Validate(Outcome _row)
    {
        if (_row.Version != 1 || !Regex.IsMatch(_row.Id, @"\A[a-f0-9]{32}\z") ||
            _row.Operation is not ("update" or "restart") || _row.Source is not ("manual" or "operator" or "scheduled" or "unknown") ||
            _row.Result is not ("in_progress" or "ok" or "failed" or "ok_cleanup_failed") || !S_Stages.ContainsKey(_row.Stage) ||
            _row.Receipt != null && !Regex.IsMatch(_row.Receipt, @"\A[a-f0-9]{64}\z") ||
            !Regex.IsMatch(_row.Release, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,95}\z") ||
            _row.Result == "ok" && !(_row.Stage == "complete" || _row.Stage == "unchanged" && _row.Operation == "update") ||
            _row.Result == "ok_cleanup_failed" && (_row.Operation != "update" || _row.Stage != "retention") ||
            _row.Timestamp.Length is < 17 or > 40 || !(_row.Timestamp.EndsWith('Z') || _row.Timestamp[^6] is '+' or '-') ||
            !DateTimeOffset.TryParseExact(_row.Timestamp, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time))
        {
            throw new InvalidDataException();
        }
        return time;
    }

    private static Embed Build(Outcome _row, DateTimeOffset _time)
    {
        string action = _row.Operation == "update" ? "업데이트" : "재시작";
        var (title, detail, style) = _row.Result switch
        {
            "ok" when _row.Stage == "unchanged" => ("업데이트 확인 · 변경 없음",
                "현재 배포본과 후보가 같아 업데이트·재시작을 실행하지 않았습니다. 서비스 건강 상태를 검증했다는 뜻은 아닙니다.", ReportStyle.S_Record),
            "ok" => ($"{action} 완료 검증", "운영 작업의 실제 완료 검증 기록을 확인했습니다.", ReportStyle.S_Resolved),
            "ok_cleanup_failed" => ($"{action} 완료 · 정리 확인 필요", "서비스는 완료 검증을 통과했지만 이전 파일 정리가 실패했습니다.", ReportStyle.S_Attention),
            "failed" => ($"{action} 실패", "운영 작업이 실패했습니다. 정상 서비스 복구 여부는 상태 화면에서 확인하세요.", ReportStyle.S_Failure),
            _ => throw new InvalidDataException()
        };
        string version = Regex.IsMatch(_row.Release, @"\Ar-[0-9a-f]{16}-[0-9a-f]{16}\z")
            ? $"{_row.Release[2..10]}… / {_row.Release[19..27]}…" :
            Regex.IsMatch(_row.Release, @"\A[a-f0-9]{40}\z") ? _row.Release[..8] + "…" : "미확인";
        string source = _row.Source switch { "manual" => "수동 요청", "scheduled" => "정기 실행", "operator" => "운영자 실행", _ => "경로 미확인" };
        string next = _row.Result switch
        {
            "failed" => "복구 여부 미확인 · 배포 상태와 직전판을 대조하세요.",
            "ok_cleanup_failed" => "보존본과 남은 저장 공간을 확인하세요.",
            _ => "추가 조치 없음"
        };
        string body = detail + $"\n**권장 조치**  {next}\n\n**단계**  {S_Stages[_row.Stage]} · {source}\n" +
            $"**결과 기록**  {ReportStyle.Observed(_time)}\n\n**기술 진단**\n```text\n" +
            $"작업 {_row.Operation} · {_row.Result}\n단계 {_row.Stage}\n작업 추적 {_row.Id[..8]}…\n버전 {version}\n{_time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC\n```";
        return new EmbedBuilder().WithTitle(style.Icon + " " + title).WithDescription(body).WithColor(style.Color)
            .WithFooter($"작업 기록 버전 {version} · {_time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC").Build();
    }

    internal static Card Message(Embed _embed) => new(_embed, Admin.Latest())
    {
        Report = true,
        Banner = _embed.Color?.RawValue == ReportStyle.S_Failure.Color ? ReportStyle.S_Failure.Banner :
            _embed.Color?.RawValue == ReportStyle.S_Attention.Color ? ReportStyle.S_Attention.Banner :
            _embed.Color?.RawValue == ReportStyle.S_Resolved.Color ? ReportStyle.S_Resolved.Banner : ReportStyle.S_Record.Banner
    };

    private void Save(Cursor _cursor)
    {
        string target = Path.Combine(M_State.FullName, C_Cursor);
        string part = target + "." + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        try
        {
            using (var stream = new FileStream(part, options))
            {
                JsonSerializer.Serialize(stream, _cursor, S_Options);
                stream.Flush(true);
            }
            File.Move(part, target, true);
        }
        finally { File.Delete(part); }
    }

    internal async Task PollAsync(Func<Embed, CancellationToken, Task> _send, CancellationToken _token)
    {
        if (Interlocked.Exchange(ref M_Busy, 1) != 0) { return; }
        try
        {
            _token.ThrowIfCancellationRequested();
            var now = M_Clock.GetUtcNow();
            if (now < M_Next) { return; }
            M_Next = now.AddSeconds(5);
            Summary = null;
            var row = Read<Outcome>("operation-result.json");
            if (row == null) { return; }
            var at = Validate(row);
            if ((now - at).TotalSeconds is < -60 or > 86400) { return; }
            if (row.Result == "in_progress")
            {
                if (now - at <= TimeSpan.FromMinutes(10)) { Summary = "진행 중 · 최종 완료 검증 대기"; }
                return;
            }
            string key = row.Id + ":" + row.Result;
            var card = Build(row, at);
            Summary = $"{card.Title} · {at.ToOffset(TimeSpan.FromHours(9)):MM.dd HH:mm:ss} KST";
            var python = Read<Receipt>("operation-notice.json");
            if (python != null)
            {
                if (!ValidReceipt(python.Version, python.Key, python.Phase)) { throw new InvalidDataException(); }
                if (python.Key == key) { return; }
            }
            var last = Read<Cursor>(C_Cursor);
            if (last != null)
            {
                if (!ValidReceipt(last.Version, last.Key, last.Phase) || last.App != M_Site.App || last.Channel != M_Site.PanelChannel)
                {
                    throw new InvalidDataException();
                }
                if (last.Key == key || last.At > at) { return; }
            }
            var claim = new Cursor(1, key, "claimed", at, M_Site.App, M_Site.PanelChannel);
            Save(claim);
            _token.ThrowIfCancellationRequested();
            try { await _send(card, _token); }
            catch (Discord.Net.HttpException error) when ((int)error.HttpCode is >= 400 and < 500)
            {
                Save(claim with { Phase = "rejected" });
                throw;
            }
            Save(claim with { Phase = "delivered" });
        }
        catch
        {
            M_Next = M_Clock.GetUtcNow().AddSeconds(60);
            throw;
        }
        finally { Volatile.Write(ref M_Busy, 0); }
    }
}
