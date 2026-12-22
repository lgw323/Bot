using Discord;

namespace DiscordBot.Worker;

internal static class CodexPanel
{
    internal const string C_Title = "CODEX ┃ 사용량 혜택 감시";
    internal const string C_Prefix = "codex:history:";
    private static string Relative(DateTimeOffset? _at) => _at is { } at ? $"<t:{at.ToUnixTimeSeconds()}:R>" : "기록 없음";
    private static string Local(DateTimeOffset _at) => $"{_at.ToOffset(TimeSpan.FromHours(9)):MM.dd HH:mm}";

    private static string Label(CodexKind _kind) => _kind switch
    {
        CodexKind.Watch => "사용량 리셋 예고",
        CodexKind.Closed => "예고 종료",
        CodexKind.Statement => "리셋 완료 발언",
        CodexKind.Observed => "외부 계정 리셋 관측",
        CodexKind.Confirmed => "리셋 완료 발표",
        CodexKind.Verified => "리셋 확인",
        CodexKind.Pending => "리셋 진행 소식",
        CodexKind.BankAnnounced => "Banked Reset 예고",
        CodexKind.BankArriving => "Banked Reset 지급 시작",
        CodexKind.BankAvailable => "Banked Reset 사용 가능 소식",
        CodexKind.Boost => "한도 확대 · 배수 혜택",
        CodexKind.Unlock => "추가 혜택 공개",
        _ => "추가 크레딧"
    };

    private static string Reason(CodexFault _fault) => _fault switch
    {
        CodexFault.Timeout => "응답 지연",
        CodexFault.Http => "HTTP 오류",
        CodexFault.Limited => "호출 제한",
        CodexFault.Format => "응답 형식·유효기간 오류",
        CodexFault.Judgment => "사건 판정 실패",
        CodexFault.Interrupted => "조회 중단",
        CodexFault.Delivery => "발송 확인 중단",
        _ => "없음"
    };

    private static bool Active(CodexCase _case, DateTimeOffset _now) =>
        _case.Current.Kind == CodexKind.Watch && _case.MissingSince == null && !(_case.Current.Deadline <= _now);

    private static int Count(CodexCase _case) =>
        (_case.NextHours == 6 ? 2 : _case.NextHours == 1 ? 1 : 0) +
        (_case.Pending?.Action is CodexAction.SixHours or CodexAction.OneHour ? 1 : 0);

    internal static string Status(CodexState _state, DateTimeOffset _now)
    {
        var a = _state.Activity;
        if (a.InFlightFeed.HasValue) { return "이전 조회 중단 · 재확인 대기"; }
        CodexProbe[] probes = [a.Feed, a.Forecast];
        if (probes.Any(_p => _p.Consecutive > 0 && _p.Fault == CodexFault.Limited) && _state.NextPoll > _now)
        {
            return "호출 제한 · 재시도 대기";
        }
        if (probes.Any(_p => _p.Consecutive >= 3) || probes.All(_p => _p.Consecutive >= 2)) { return "감시 장애"; }
        if (probes.Any(_p => _p.Consecutive > 0 && _p.Fault == CodexFault.Timeout)) { return "외부 API 응답 지연"; }
        if (probes.All(_p => _p.Consecutive > 0)) { return "양쪽 API 조회 실패"; }
        if (probes.Any(_p => _p.Consecutive > 0)) { return "일부 API 조회 실패"; }
        if (probes.Any(_p => _p.Success < _now.AddMinutes(-5))) { return "관측 지연 · 현재 상태 미확인"; }
        return probes.Any(_p => !_p.Success.HasValue) ? "최초 확인 대기" : "정상 감시 중";
    }

    internal static string Priority(CodexState _state, DateTimeOffset _now) =>
        $"{Status(_state, _now)}|{_state.Activity.DeliveryBlocked}|{_state.Activity.Changes.LastOrDefault()}|" +
        $"{_state.Cases.Count(_c => Active(_c, _now))}|{_state.Cases.Sum(_c => _c.History.Count)}";

    internal static Card Build(CodexState _state, string _nonce, DateTimeOffset _now, bool _detail = false, bool _storage = false)
    {
        var a = _state.Activity;
        var embed = new EmbedBuilder().WithTitle(_detail ? "CODEX ┃ 상세 기록" : C_Title).WithColor(0xF58B37u);
        var active = _state.Cases.Where(_c => Active(_c, _now)).OrderBy(_c => _c.Current.Deadline ?? DateTimeOffset.MaxValue).ToArray();
        var first = active.FirstOrDefault()?.Current;
        string status = Status(_state, _now);
        var last = a.Feed.Success < a.Forecast.Success ? a.Feed.Success : a.Forecast.Success;
        if (a.Feed.Success == null || a.Forecast.Success == null) { last = null; }
        string health = _storage ? "상태 저장·복구 오류" : status;
        string description = $"**{health}**  ·  양쪽 정상 확인 {Relative(last)}";
        if (status != "정상 감시 중" && last < _now.AddMinutes(-5)) { description += "\n관측이 오래되어 현재 상태를 확인할 수 없습니다."; }
        if (a.DeliveryBlocked) { description += "\n**Discord 발송 경로 확인 필요**"; }
        if (status.Contains("재시도", StringComparison.Ordinal)) { description += $"\n재시도 가능 {Relative(_state.NextPoll)}"; }
        if (first != null)
        {
            string notice = "**사용량 리셋 예고**";
            if (first.Deadline is { } end)
            {
                notice += $"\n최대 기한  {Local(end)} KST  ·  {Relative(end)}\n예고보다 일찍 초기화될 수 있습니다.";
            }
            else { notice += "\n기한 미정 · 예약 알림 없음"; }
            string author = first.Url?.StartsWith("https://x.com/thsottiaux/", StringComparison.OrdinalIgnoreCase) == true ? "Tibo · " : "";
            description = $"{notice}\n{author}발표 {Local(first.At)} KST · 외부 관측 미확인\n\n{description}";
        }
        else if (_state.Cases.Any(_c => _c.Current.Kind == CodexKind.Watch && _c.MissingSince != null))
        {
            description += "\n예고 재확인 중 · 예약 발송 보류";
        }
        else if (status == "정상 감시 중" && !_storage) { description += "\n현재 확인된 리셋 예고가 없습니다."; }
        else { description += "\n마지막 확인 기준 · 현재 혜택 미확인"; }
        embed.WithDescription(description);

        string Probe(string _name, CodexProbe _p)
        {
            string label = _p.Consecutive > 0 ? Reason(_p.Fault) : _p.Success == null ? "대기" :
                _p.Success < _now.AddMinutes(-5) ? "오래됨" : "정상";
            string line = $"{_name}  **{label}** · 성공 {Relative(_p.Success)}";
            return !_detail ? line : line + $"\n시도 {Relative(_p.Attempt)} · 실패 {Relative(_p.Failure)} ({Reason(_p.Fault)})";
        }
        embed.AddField(a.DeliveryBlocked ? "감시 상태" : "감시 상태  ·  발송 권한 확인", Probe("게시물", a.Feed) + "\n" + Probe("예고", a.Forecast) +
            (_detail ? $"\n다음 조회 가능 {Relative(_state.NextPoll)}" : ""));
        var cutoff = _now.AddHours(-24);
        var posts = a.Posts.Where(_p => _p.NewAt > cutoff).ToArray();
        int attempts = a.Day == CodexActivity.Today(_now) ? a.Attempts : 0;
        int targets = a.Changes.Count(_c => _c.At > cutoff && _c.Target);
        string daily = attempts == 0 ? "오늘 조회 기록 없음" :
            $"오늘 **{attempts:N0}회** · 성공 {a.Successes} ({100.0 * a.Successes / attempts:F1}%) · 실패 {attempts - a.Successes - (a.InFlightFeed.HasValue ? 1 : 0)}";
        string rolling = a.Feed.Success == null ? "게시물 집계 대기" :
            $"신규 게시물 {posts.Length}건 · 미채택 {posts.Count(_p => !_p.Selected)}건";
        bool partial = a.Partial > cutoff || status != "정상 감시 중" || _storage;
        embed.AddField("감시 활동" + (partial ? "  ·  일부 기간만 집계" : ""), daily + $"\n24시간  {rolling}\n신규 알림 대상 사건 **{targets}건**");
        string Schedule(CodexCase _c)
        {
            string Stage(CodexAction _action, int _hours)
            {
                if (_c.Pending?.Action == _action) { return "발송 대기"; }
                if (_hours > 0 && _c.NextHours >= _hours) { return "예정"; }
                return _c.History.Any(_h => _h.Action == _action && _h.Message != null) ? "발송" : "없음";
            }
            return $"최초 {Stage(CodexAction.Notify, 0)} · 6시간 전 {Stage(CodexAction.SixHours, 6)} · 1시간 전 {Stage(CodexAction.OneHour, 1)}";
        }
        if (active.Length > 0 || _detail)
        {
            embed.AddField($"예고 {active.Length}건 · 리마인더 {active.Sum(Count)}건", active.Length == 0 ? "예약 없음" :
                string.Join("\n", active.Take(_detail ? 8 : 2).Select(_c =>
                    (active.Length > 1 ? (_c.Current.Deadline is { } at ? Local(at) : "미정") + "  " : "") + Schedule(_c))));
        }
        var recent = _state.Cases.Where(_c => !Active(_c, _now) && _c.Current.Kind != CodexKind.Watch)
            .OrderByDescending(_c => _c.Current.Latest).Take(_detail ? 8 : 3).Select(_c => $"{Local(_c.Current.Latest)}  {Label(_c.Current.Kind)}").ToArray();
        embed.AddField("최근 혜택 기록" + (active.Length == 0 && !_detail ? "  ·  예약 없음" : ""), recent.Length == 0 ? "확인된 기록 없음" : string.Join("\n", recent));
        if (_detail)
        {
            var changes = a.Changes.Where(_c => _c.At > _now.AddDays(-30)).Reverse().Take(10).Select(_c =>
                $"{Local(_c.At)}  {Label(_c.Kind)}" + (_c.Deadline is { } time ? $" · 기한 {Local(time)}" : "")).ToArray();
            embed.AddField("최근 감지와 변경", changes.Length == 0 ? "기록 없음" : string.Join("\n", changes));
            var history = _state.Cases.SelectMany(_c => _c.History).OrderByDescending(_h => _h.At).ToList();
            string Result(bool _edit) => history.FirstOrDefault(_h => (_h.Action == CodexAction.Edit) == _edit) is { } h
                ? (h.Message == null ? "결과 불명 " : "확인 ") + Relative(h.At) : "기록 없음";
            embed.AddField("혜택 알림", $"발송 {Result(false)} · 편집 {Result(true)}\n마지막 {(!a.EditFailed ? "발송" : "편집")} 오류 {Relative(a.DeliveryFailure)}");
            embed.AddField("게시물 판정 · 24시간", $"혜택 사건과 ID 일치 {posts.Count(_p => _p.Selected)}건 · 일치하는 사건 없음 {posts.Count(_p => !_p.Selected)}건");
        }
        embed.WithFooter("KST · Data: codex-reset.com · 개인 적용 여부는 사용량에서 확인");
        var buttons = new ComponentBuilder();
        if (CodexSource.Link(first?.Url) is { } url) { buttons.WithButton("원문 확인", style: ButtonStyle.Link, url: url); }
        buttons.WithButton("내 사용량 확인", style: ButtonStyle.Link, url: CodexMessage.C_Usage)
            .WithButton("Codex Reset", style: ButtonStyle.Link, url: CodexSource.C_Site)
            .WithButton("상세 기록", C_Prefix + _nonce, ButtonStyle.Secondary);
        return new(embed.Build(), buttons.Build());
    }
}
