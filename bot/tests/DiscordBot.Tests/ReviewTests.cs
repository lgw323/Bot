using System.Text.Json;
using Discord;

namespace DiscordBot.Tests;

public sealed class ReviewTests
{
    private static object[] Components(MessageComponent? _components)
    {
        List<object> controls = [];
        foreach (var row in _components?.Components.OfType<ActionRowComponent>() ?? [])
        {
            foreach (var component in row.Components)
            {
                if (component is ButtonComponent button)
                {
                    controls.Add(new { label = button.Label, style = button.Style.ToString(), disabled = button.IsDisabled });
                }
                if (component is SelectMenuComponent menu)
                {
                    controls.Add(new { menu = menu.Options.Select(_o => new { label = _o.Label, value = _o.Value, selected = _o.IsDefault }) });
                }
            }
        }
        return controls.ToArray();
    }

    [Fact]
    public async Task RenderAsync()
    {
        using var f = new Fixture();
        var names = new[] { "나래", "윤슬", "선우", "여름" };
        for (int i = 1; i <= 4; i++)
        {
            await f.MessageAsync(i, i, 2, new string('한', i * 27));
            await f.Service.SetBirthdayAsync(42, 7, i, (i * 2, 4 + i), default);
        }
        List<object> items = [];
        void Add(string _group, string _scope, string _id, Embed? _embed = null, string? _text = null, MessageComponent? _components = null, string? _detail = null)
        {
            items.Add(new
            {
                group = _group,
                scope = _scope,
                id = _id,
                title = _embed?.Title,
                body = _text ?? _embed?.Description,
                footer = _embed?.Footer?.Text,
                fields = _embed?.Fields.Select(_field => new { name = _field.Name, value = _field.Value, inline = _field.Inline }),
                detail = _detail,
                controls = Components(_components)
            });
        }
        foreach (string command in new[] { "내정보", "랭킹", "생일목록" })
        {
            var request = new Request(command, 7, "친구들의 방", new(2, names[1]), _id => new(_id, names[_id - 1]));
            await f.Commands.HandleAsync(request, _reply =>
            {
                if (!_reply.Defer)
                {
                    Add("커뮤니티", _reply.Private ? "나만 보기" : "공개", command, _reply.Card, _reply.Text);
                }
                return Task.CompletedTask;
            }, default);
        }
        Add("커뮤니티", "메인 채널", "축하", Commands.GetAnnouncements([2]).Single());
        long now = f.Clock.Now.ToUnixTimeSeconds();
        var backup = Backup.Read(JsonSerializer.Serialize(new
        {
            attempted = now - 5,
            status = "waiting",
            due = now + 295,
            phase = "verify",
            data = now - 32400,
            verified = now - 32000,
            daily = false
        }), now, now, now + 10800, true);
        foreach (string key in Admin.S_Menu.Keys)
        {
            var card = Admin.Panel(key, backup, true, false, true, _nonce: new string('a', 24));
            Add("운영 제어판", "관리 채널", key, card.Embed, _components: card.Components);
        }
        var room = new Room(new string('a', 64), new string('b', 43), now + 21600, false);
        foreach (bool admin in new[] { false, true })
        {
            var card = Admin.Invite(room, admin, "https://example.invalid", 2, 7);
            Add("함께 시청", admin ? "관리 채널" : "공개", admin ? "종료" : "초대", card.Embed, _components: card.Components);
        }
        var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            f.Db.WriteAsync(_db => _db.Execute("SELECT * FROM never_expose_this"), default));
        var log = f.Log;
        Incident? failure = null;
        log.Changed += _item => failure = _item;
        await new Commands(f.Service, log).HandleAsync(new("내정보", 7, "친구들의 방", new(2, names[1]), _ => null), _reply =>
        {
            if (_reply.Defer)
            {
                throw new TimeoutException("hidden", error);
            }
            Add("오류와 복구", "나만 보기", "실패", _text: _reply.Text);
            return Task.CompletedTask;
        }, default);
        Assert.NotNull(failure?.Handler);
        var item = failure with
        {
            CorrelationId = Guid.Parse("de000000-0000-0000-0000-000000000001"),
            WorkId = Guid.Parse("af000000-0000-0000-0000-000000000002"),
            State = Recovery.First,
            Limit = 3
        };
        foreach (var state in new[] { Recovery.First, Recovery.Scheduled, Recovery.Retrying, Recovery.Recovered, Recovery.Cancelled, Recovery.Failed })
        {
            var stage = item with { State = state, Attempt = state == Recovery.Failed ? 3 : state is Recovery.Retrying or Recovery.Recovered ? 2 : 1 };
            var card = Admin.Error(stage,
                "https://discord.com/channels/7/8/9");
            Add("오류와 복구", "관리 채널", Admin.Stage(state), card.Embed, _components: card.Components, _detail: Admin.Detail(stage));
        }
        var container = Assert.IsType<ContainerComponent>(Admin.DetailView(item).Components.Single());
        Add("오류와 복구", "관리자 개인 · V2", "상세", _text: Assert.IsType<TextDisplayComponent>(container.Components.Single()).Content);
        Add("권한과 만료", "나만 보기", "권한 거부", _text: Admin.C_Denied);
        Add("권한과 만료", "나만 보기", "만료", _text: Admin.C_Expired);
        string json = JsonSerializer.Serialize(items);
        Assert.DoesNotContain("never_expose_this", json);
        Assert.DoesNotContain(room.Capability, json);
        Assert.Equal(20, items.Count);
        var integrated = Environment.GetEnvironmentVariable("BOT_REVIEW95");
        var phase8 = integrated ?? Environment.GetEnvironmentVariable("BOT_REVIEW8");
        if (phase8 != null)
        {
            int originalCount = items.Count;
            if (integrated != null)
            {
                var snapshot = new BotSnapshot("CPU 4.0% · RSS 121 MiB · 가동 02:15:00", "시험 릴리스", 52, true, "Watch 초대 정리 · 복구");
                foreach (var key in Admin.S_Menu.Keys)
                {
                    var sample = Admin.Panel(key, backup, true, null, true, _database: "정상", _watch: "정상", _bot: snapshot,
                        _update: "실행 조건 미충족", _manual: "미확인");
                    Add("통합 상태", "관리 채널 · 합성", key, sample.Embed, _components: sample.Components);
                }
            }
            Add("도움말", "공개", "기본 도움말", Registration.Help());
            Add("도움말", "공개 · 시험", "시험 도움말", Registration.Help(true, integrated != null));
            foreach (var state in new[] { "정상", "장애", "회복 확인 중 · 1/2" })
            {
                var view = Admin.Panel("bot", backup, true, false, true, _database: state, _watch: "정상");
                Add("상태 변화", "관리 채널", "DB " + state, view.Embed, _components: view.Components);
            }
            Add("상태 변화", "관리 채널", "이전 패널", new EmbedBuilder().WithTitle("이전 시험 제어판").Build(), _components: Admin.Latest());
            var outage = log.Report(new IOException(), Operation.Watch, Guid.NewGuid(), Recovery.First, 1, 0);
            foreach (var observation in new[] { outage, log.Transition(outage, Recovery.Recovered, 2) })
            {
                var card = Admin.Error(observation, "https://discord.com/channels/7/8/9");
                Add("Watch 연동", "관리 채널", "초대 정리 " + Admin.Stage(observation.State), card.Embed,
                    _components: card.Components, _detail: Admin.Detail(observation));
            }
            var interrupted = log.Report(new IOException(), Operation.Gateway, Guid.NewGuid(), Recovery.First);
            f.Clock.Advance(7200);
            var resumed = log.Transition(interrupted, Recovery.Recovered, 1);
            var connection = Admin.Error(resumed, "https://discord.com/channels/7/8/9");
            Add("상태 변화", "관리 채널", "세션 재개", connection.Embed, _components: connection.Components, _detail: Admin.Detail(resumed));
            var trial = Admin.Panel("manual", backup, true, false, true, true);
            Add("상태 변화", "시험 · 관리 채널", "모의 요청", trial.Embed, _components: trial.Components);
            string html = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Review.txt"));
            html = html.Replace("6차 메시지", "8차 메시지").Replace("　06", "　08")
                .Replace("<h1>메시지 검토", "<h1>도움말과 운영 알림")
                .Replace("else note(", "else if(c.label.endsWith('· 모의'))note('Watch Python 복귀판 보호로 차단되었습니다.');else note(")
                .Replace("const data=__MESSAGES__", "const data=" + JsonSerializer.Serialize(items.Skip(originalCount).Concat(items.Take(originalCount))));
            if (integrated != null) { html = html.Replace("8차 메시지", "9.5차 메시지").Replace("　08", "　09.5"); }
            await File.WriteAllTextAsync(phase8, html);
        }
        var path = Environment.GetEnvironmentVariable("BOT_REVIEW");
        if (path != null)
        {
            string template = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Review.txt"));
            await File.WriteAllTextAsync(path, template.Replace("__MESSAGES__", json));
        }
    }
}
