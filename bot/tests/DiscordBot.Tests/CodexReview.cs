using System.Text.Json;
using Discord;

namespace DiscordBot.Tests;

public sealed partial class CodexTests
{
    [Fact]
    public void CodexReview()
    {
        List<object> rows = [];
        var at = S_Start.AddSeconds(-43);
        var deadline = DateTimeOffset.Parse("2026-12-20T00:00:00Z");
        var watch = Watch() with { At = at, Deadline = deadline };
        void Add(string _group, string _name, string _note, CodexEvent _item, DateTimeOffset _now,
            CodexAction _action = CodexAction.Notify, bool _announced = false)
        {
            var entry = new CodexCase
            {
                Current = _item,
                Keys = [_item.Id],
                Announced = _announced || _item.Kind is CodexKind.Watch or CodexKind.Closed ? at : null
            };
            var job = new CodexDelivery(_action, (rows.Count + 1).ToString("x16"));
            var msg = CodexMessage.Build(entry, job, 42, _now);
            var card = msg.Card.Embed;
            var buttons = msg.Card.Components!.Components.OfType<ActionRowComponent>().Single().Components.OfType<ButtonComponent>();
            Assert.All(buttons, _button => Assert.Equal(ButtonStyle.Link, _button.Style));
            Assert.Contains(buttons, _button => _button.Url == CodexSource.C_Site);
            Assert.Contains(buttons, _button => _button.Url == CodexMessage.C_Usage);
            rows.Add(new
            {
                group = _group,
                name = _name,
                note = _note,
                time = _now.ToOffset(TimeSpan.FromHours(9)).ToString("MM.dd  HH:mm"),
                now = _now.ToUnixTimeSeconds(),
                ping = msg.Text.Length != 0,
                title = card.Title,
                text = card.Description,
                color = "#" + card.Color!.Value.RawValue.ToString("x6"),
                fields = card.Fields.Select(_field => new { label = _field.Name, text = _field.Value, inline = _field.Inline }),
                footer = card.Footer!.Value.Text,
                buttons = buttons.Select(_button => new { label = _button.Label, url = _button.Url })
            });
        }

        const string C_Flow = "리셋 흐름", C_Bank = "추가 혜택", C_Change = "변경과 예외";
        Add(C_Flow, "사전 예고", "명확한 기한을 확인하면 즉시 알리고 두 번의 리마인더를 예약합니다.", watch, at);
        Add(C_Flow, "6시간 전", "새 메시지로 한 번 더 알립니다. 기한 이전에 초기화될 수 있습니다.", watch, deadline.AddHours(-6), CodexAction.SixHours);
        Add(C_Flow, "1시간 전", "마지막 리마인더입니다. 이미 지난 알림은 몰아서 보내지 않습니다.", watch, deadline.AddHours(-1), CodexAction.OneHour);
        var observed = new CodexEvent("b", CodexKind.Observed, deadline.AddMinutes(-40), "observed", C_Url,
            Observed: deadline.AddMinutes(-40), External: true);
        Add(C_Flow, "외부 계정 관측", "관측된 계정과 내 계정의 상태는 다를 수 있습니다. 남은 예약은 취소합니다.", observed, observed.At, _announced: true);
        var done = observed with { Kind = CodexKind.Confirmed, Confirmed = deadline.AddMinutes(-15), Url = "https://x.com/thsottiaux/status/2134413765903069224" };
        Add(C_Flow, "완료 발표", "관측 알림에 발표 시각과 원문을 추가합니다. 다시 멘션하지 않습니다.", done, done.Confirmed!.Value, CodexAction.Edit, true);
        var bank = new CodexEvent("c", CodexKind.BankAnnounced, at, "One banked reset for Plus and Pro.", C_Url);
        Add(C_Bank, "저장형 리셋 예고", "일반 사용량 초기화와 별도로 추적합니다.", bank, at);
        Add(C_Bank, "순차 지급", "기존 예고를 수정하며 다시 멘션하지 않습니다.", bank with { Kind = CodexKind.BankArriving, At = at.AddHours(2) }, at.AddHours(2), CodexAction.Edit);
        Add(C_Bank, "사용 가능", "외부 계정에서 확인한 예입니다. 원문 URL이 없으면 원문 버튼을 생략합니다.",
            bank with { Kind = CodexKind.BankAvailable, Url = null, Observed = at.AddHours(5), External = true, Summary = "Available on monitoring accounts." }, at.AddHours(5));
        Add(C_Bank, "배수 증가", "명시된 수치와 대상을 원문에서 확인합니다.", bank with { Kind = CodexKind.Boost, Summary = "2x usage for Pro this weekend." }, at);
        Add(C_Bank, "한도 확대", "출처가 OpenAI 공식 계정일 때 표시하는 예입니다.", bank with { Kind = CodexKind.Boost, Summary = "Usage limits increased by 50% for Plus.", Url = "https://x.com/OpenAI/status/123" }, at);
        Add(C_Bank, "이용 범위 확대", "커뮤니티가 unlock으로 분류한 혜택입니다.", bank with { Kind = CodexKind.Unlock, Summary = "Codex access unlocked for Free users.", Url = null }, at);
        Add(C_Bank, "무료 크레딧", "크레딧으로 명시된 경우만 구분합니다.", bank with { Kind = CodexKind.Credits, Summary = "Free credits for eligible users." }, at);
        Add(C_Change, "기한 변경", "바뀐 기한을 한 번 알리고 아직 지나지 않은 시점만 다시 예약합니다.", watch with { Deadline = deadline.AddHours(-3) }, at.AddHours(1), CodexAction.Change);
        Add(C_Change, "철회 또는 만료", "사유를 단정하지 않고 최근 알림을 수정합니다.", watch with { Kind = CodexKind.Closed, Deadline = null }, at.AddHours(2), CodexAction.Edit);
        Add(C_Change, "기한 미정", "감시 중 새 예고가 나와도 확률이나 통계 시각으로 예약하지 않습니다.", watch with { Deadline = null }, at);
        Add(C_Change, "예고 없는 리셋", "사전 예고가 없어도 확인된 사건은 한 번 알립니다.", done with { Observed = null, External = false }, deadline);
        Add(C_Change, "진행 발언", "운영자의 관측 전 단계입니다. 완료로 표시하지 않습니다.", watch with { Kind = CodexKind.Pending, Deadline = null }, at);
        Add(C_Change, "조기 초기화", "6시간 전 알림보다 먼저 관측되면 두 예약 모두 취소합니다.", observed with { Observed = at.AddHours(2) }, at.AddHours(2), _announced: true);
        if (Environment.GetEnvironmentVariable("BOT_REVIEW9") is not { } path) { return; }
        string template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Codex.html"));
        File.WriteAllText(path, template.Replace("/*DATA*/", JsonSerializer.Serialize(rows)));
    }
}
