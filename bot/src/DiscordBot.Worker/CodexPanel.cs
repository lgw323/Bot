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

    internal static Card Build(CodexState _state, string _nonce, DateTimeOffset _now, bool _storage = false)
    {
        var a = _state.Activity;
        var embed = new EmbedBuilder().WithTitle(C_Title).WithColor(0xF58B37u);
        var active = _state.Cases.Where(_c => Active(_c, _now)).OrderBy(_c => _c.Current.Deadline ?? DateTimeOffset.MaxValue).ToArray();
        var first = active.FirstOrDefault()?.Current;
        string status = Status(_state, _now);
        var last = a.Feed.Success < a.Forecast.Success ? a.Feed.Success : a.Forecast.Success;
        if (a.Feed.Success == null || a.Forecast.Success == null) { last = null; }
        string health = _storage ? "상태 저장·복구 오류" : status;
        var latestCase = _state.Cases.Where(_c => _c.Current.Kind is not (CodexKind.Watch or CodexKind.Closed) &&
                _c.Current.Latest > _now.AddDays(-1))
            .MaxBy(_c => _c.Current.Latest);
        var latest = latestCase?.Current;
        var current = active.FirstOrDefault() ?? latestCase;
        string banner = _storage ? "offline" : a.DeliveryBlocked ? "delivery" :
            status == "감시 장애" ? "offline" : status != "정상 감시 중" ? "delayed" :
            first != null ? first.Deadline == null ? "undated" : "watch" :
            _state.Cases.Any(_c => _c.Current.Kind == CodexKind.Watch && _c.MissingSince != null) ? "delayed" :
            latest?.Kind == CodexKind.Observed ? "observed" : latest?.Kind == CodexKind.Confirmed ? "confirmed" :
            new[] { a.Feed.Failure, a.Forecast.Failure }.Max() > _now.AddMinutes(-15) ? "resumed" : "quiet";
        embed.WithColor(banner switch
        {
            "offline" or "delivery" => 0xff7764u,
            "watch" or "undated" or "delayed" => 0xffc16au,
            "confirmed" or "observed" or "resumed" => 0x63e1b2u,
            _ => 0xff9148u
        });
        string description = $"**{health}**\n-# 양쪽 정상 확인 {Relative(last)}";
        if (status != "정상 감시 중" && last < _now.AddMinutes(-5)) { description += "\n관측이 오래되어 현재 상태를 확인할 수 없습니다."; }
        if (a.DeliveryBlocked) { description += "\n**Discord 발송 경로 확인 필요** · 알림 전달 실패"; }
        if (banner == "resumed") { description = $"**감시 복구** · 양쪽 정상 확인 {Relative(last)}"; }
        string basis = _storage || status != "정상 감시 중" ? "마지막 확인 기준 · " : "";
        if (first != null)
        {
            string notice = basis + "**사용량 리셋 예고**";
            if (first.Deadline is { } end)
            {
                notice += $"\n최대 기한  {Local(end)} KST  ·  {Relative(end)}\n예고보다 일찍 초기화될 수 있습니다.";
            }
            else { notice += "\n기한 미정 · 예약 알림 없음"; }
            string author = first.Url?.StartsWith("https://x.com/thsottiaux/", StringComparison.OrdinalIgnoreCase) == true ? "Tibo · " : "";
            description = $"{notice}\n-# {author}발표 {Local(first.At)} KST\n{Schedule(active[0])}\n{description}";
        }
        else if (_state.Cases.Any(_c => _c.Current.Kind == CodexKind.Watch && _c.MissingSince != null))
        {
            description += "\n예고 재확인 중 · 예약 발송 보류";
        }
        else if (current != null)
        {
            description = $"{basis}**{Label(latest!.Kind)}** · {Local(latest.Latest)} KST\n개인 계정 적용 여부 미확인\n{description}";
        }
        else if (status == "정상 감시 중" && !_storage) { description += "\n현재 확인된 리셋 예고가 없습니다."; }
        else { description += "\n마지막 확인 기준 · 현재 혜택 미확인"; }
        embed.WithDescription("### " + (banner is "offline" or "delivery" or "delayed" ? "⚠️ " : "🔎 ") + description);

        string Probe(string _name, CodexProbe _p)
        {
            string label = _p.Consecutive > 0 ? Reason(_p.Fault) : _p.Success == null ? "대기" :
                _p.Success < _now.AddMinutes(-5) ? "오래됨" : "정상";
            string line = $"{_name}  **{label}** · 성공 {Relative(_p.Success)}";
            return _p.Consecutive == 0 ? line : line + $" · 최근 실패 {Relative(_p.Failure)}";
        }
        embed.AddField("조회 경로", Probe("게시물", a.Feed) + (a.Feed.Consecutive + a.Forecast.Consecutive > 0 ? "\n" : "  ·  ") + Probe("예고", a.Forecast) +
            "\n다음 조회 가능 " + (_state.NextPoll == default ? "미정" : Relative(_state.NextPoll)));
        var cutoff = _now.AddHours(-24);
        var posts = a.Posts.Where(_p => _p.NewAt > cutoff && _p.NewAt <= _now).ToArray();
        int attempts = a.Day == CodexActivity.Today(_now) ? a.Attempts : 0;
        int targets = a.Changes.Count(_c => _c.At > cutoff && _c.At <= _now && _c.Target);
        int pending = attempts > 0 && a.InFlightFeed.HasValue ? 1 : 0;
        string daily = attempts == 0 ? "오늘 조회 기록 없음" :
            $"오늘 **{attempts:N0}회** · 성공 {a.Successes} · 실패 {attempts - a.Successes - pending} · 진행 중 {pending}";
        string rolling = a.Feed.Success == null ? "게시물 집계 대기" :
            $"신규 게시물 {posts.Length}건 · 미채택 {posts.Count(_p => !_p.Selected)}건";
        bool partial = _state.Started == null || _state.Started > cutoff || a.Partial > cutoff || status != "정상 감시 중" || _storage;
        string newEvents = targets == 0 && !partial ? "신규 혜택 알림 대상 없음" : $"신규 알림 대상 사건 **{targets}건**";
        embed.AddField("감시 활동" + (partial ? "  ·  일부 기간만 집계" : ""), daily + $"\n24시간  {rolling} · {newEvents}");
        string Schedule(CodexCase _c)
        {
            string Stage(CodexAction _action, int _hours)
            {
                if (_c.Pending?.Action == _action) { return _c.Pending.Attempted ? "결과 미확인" : "발송 대기"; }
                if (_hours > 0 && _c.NextHours >= _hours) { return "예정"; }
                if (_hours > 0 && _c.Current.Deadline == null) { return "없음"; }
                string? key = _hours == 0 ? null : _c.Receipt(_action);
                return _c.History.LastOrDefault(_h => _h.Action == _action && (key == null || _h.Receipt == key)) is { } receipt ?
                    receipt.Message == null ? "결과 미확인" : "발송" : "없음";
            }
            string initial = $"최초 {Stage(CodexAction.Notify, 0)}";
            if (_c.Pending?.Action == CodexAction.Change) { initial += $" · 변경 {Stage(CodexAction.Change, 0)}"; }
            if (_c.Current.Deadline == null) { return initial; }
            return $"{initial} · 6시간 전 {Stage(CodexAction.SixHours, 6)} · 1시간 전 {Stage(CodexAction.OneHour, 1)}";
        }
        if (active.Length > 1)
        {
            embed.AddField($"추가 예고 {active.Length - 1}건 · 전체 리마인더 {active.Sum(Count)}건",
                string.Join("\n", active.Skip(1).Take(8).Select(_c =>
                    (_c.Current.Deadline is { } at ? Local(at) : "미정") + "  " + Schedule(_c))));
        }
        static string Result(CodexReceipt _r) => (_r.Message == null ? "결과 미확인 " : "발송 확인 ") + Relative(_r.At);
        if (current != null && first == null)
        {
            string key = current.Receipt(CodexAction.Notify);
            var delivered = current.History.LastOrDefault(_r => _r.Action == CodexAction.Notify && _r.Receipt == key);
            embed.AddField("현재 혜택 · 알림", current.Pending is { Action: CodexAction.Notify } job
                ? job.Attempted ? "결과 미확인" : "발송 대기" : delivered == null ? "발송 기록 없음" : Result(delivered));
        }
        var earlier = _state.Cases.Where(_c => _c != current && _c.Current.Kind != CodexKind.Watch).ToArray();
        var recent = earlier.OrderByDescending(_c => _c.Current.Latest).Take(3)
            .Select(_c => $"{Local(_c.Current.Latest)}  {Label(_c.Current.Kind)}").ToArray();
        embed.AddField("최근 혜택 기록" + (active.Length == 0 ? "  ·  예약 없음" : ""),
            recent.Length == 0 ? "이전 기록 없음" : string.Join("\n", recent));
        var past = earlier.SelectMany(_c => _c.History.Where(_r => _r.Action != CodexAction.Edit && _r.Message != null)
            .Select(_r => new { _c.Current.Kind, Receipt = _r })).MaxBy(_r => _r.Receipt.At);
        embed.AddField("이전 이벤트 · 마지막 발송", past == null ? "기록 없음" :
            $"{Label(past.Kind)} · {Result(past.Receipt)}", true);
        if (a.DeliveryFailure != null)
        {
            embed.AddField(a.DeliveryBlocked ? "알림 전달 장애" : "최근 전달 오류",
                $"{(a.EditFailed ? "편집" : "발송")} 실패 {Relative(a.DeliveryFailure)}");
        }
        embed.WithFooter($"KST · codex-reset.com · 개인 적용은 사용량에서 확인 · 패널: {_nonce}");
        var buttons = new ComponentBuilder();
        if (CodexSource.Link(first != null ? first.Url : latest?.Url) is { } url) { buttons.WithButton("원문 확인", style: ButtonStyle.Link, url: url); }
        buttons.WithButton("내 사용량 확인", style: ButtonStyle.Link, url: CodexMessage.C_Usage)
            .WithButton("Codex Reset", style: ButtonStyle.Link, url: CodexSource.C_Site);
        return new(embed.Build(), buttons.Build()) { Panel = true, Banner = banner, HasTrend = true };
    }
}
