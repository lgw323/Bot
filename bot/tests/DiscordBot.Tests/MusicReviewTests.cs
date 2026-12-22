using Discord;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordBot.Tests;

public sealed class MusicReviewTests
{
    [Fact]
    public async Task RenderMusicAsync()
    {
        using var f = new Fixture();
        var songs = MusicSource.S_Tones;
        var current = MusicTests.S_Empty with { Current = songs[0], Session = "test", Queue = songs[1..], Status = "재생 중", Volume = .6, Elapsed = 9, Voice = 11 };
        List<(Song Song, long Count)> top = songs.Select((_t, _i) => (new Song(_t.Url, _t.Title), 12L - _i)).ToList();
        List<object> views = [];
        void Show(string _key, string _name, MusicView _view, string _scope = "음악 채널")
        {
            var built = _view.Build("m7:review:");
            var box = Assert.IsType<ContainerComponent>(Assert.Single(built.Components));
            var buttons = box.Components.OfType<ActionRowComponent>().SelectMany(_x => _x.Components).OfType<ButtonComponent>().ToArray();
            Assert.Equal(_view.Rows.SelectMany(_r => _r).Select(_b => _b.Label), buttons.Select(_b => _b.Label));
            var text = Assert.Single(box.Components.OfType<TextDisplayComponent>()).Content;
            Assert.Contains(_view.Heading, text);
            Assert.True(buttons.All(_x => _x.CustomId.Length <= 100));
            views.Add(new { id = _key, name = _name, scope = _scope, view = _view });
        }
        const string C_Private = "나만 보기";
        void State(string _key, string _name, Playing _state) => Show(_key, _name, MusicUi.Panel(_state, top));
        State("play", "재생 중", current);
        State("pause", "일시정지", current with { Status = "일시정지", Paused = true });
        State("loop", "한 곡 반복", current with { Loop = Repeat.SONG });
        State("auto", "전체 반복과 추천", current with { Auto = true, Loop = Repeat.QUEUE });
        State("mute", "음소거", current with { Volume = 0 });
        State("idle", "대기", MusicTests.S_Empty);
        foreach (string name in new[] { "search", "queue", "shelf" })
        {
            var page = new MusicPage(name, name == "queue" ? current.Queue : songs, 1);
            if (name != "search") { page.Change("pick", ["0"]); }
            var view = page.Render();
            Show(name, view.Heading, view, C_Private);
            if (name == "shelf")
            {
                page.Change("mode"); page.Change("all");
                Show("mode", "보관함 삭제", page.Render(), C_Private);
            }
        }
        foreach (string op in new[] { "delete", "clear", "leave" })
        {
            var view = MusicUi.Confirm(op, current, op == "delete" ? 3 : 2);
            Show(op, view.Heading, view, C_Private);
        }
        State("prepare", "음원 준비", current with { Status = "준비 중", Elapsed = 0 });
        State("retry", "재시도 대기", current with { Status = "3초 후 재시도", Elapsed = 0 });
        State("failure", "재생 실패", MusicTests.S_Empty with { Status = "재생 실패" });
        Show("denied", "권한 거부", new("조작 권한", MusicUi.C_Denied, []), C_Private);
        Show("expired", "유효시간 만료", new("만료", MusicUi.C_Stale, []), C_Private);
        var log = f.Log;
        var evidence = new TaskCompletionSource<Incident>(TaskCreationOptions.RunContinuationsAsynchronously);
        log.Changed += _e => evidence.TrySetResult(_e);
        await using var player = new MusicPlayer(current, new(f.Db), log, (_, _, _, _) => Task.FromResult(songs),
            (_, _, _t) => MusicSource.ForbiddenAsync(_t), (_, _) => Task.CompletedTask);
        Incident item = await evidence.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(item.Handler);
        Assert.NotNull(item.Causes[0].Origin);
        foreach (var state in new[] { Recovery.First, Recovery.Scheduled, Recovery.Retrying, Recovery.Recovered, Recovery.Failed })
        {
            var e = item with { State = state, Attempt = state == Recovery.Failed ? 3 : state is Recovery.Retrying or Recovery.Recovered ? 2 : 1 };
            var card = Admin.Error(e);
            Show("card" + state, "진단 · " + Admin.Stage(state), new(card.Embed.Title, card.Embed.Description + "\n" + card.Embed.Footer!.Value.Text, [[new("details", "상세 보기", ButtonStyle.Primary)]]), "시험 로그");
        }
        Show("details", "관리자 상세", new("오류 상세", Admin.Detail(item), []), "관리자 개인 응답");
        foreach (string name in new[] { "search", "volume" })
        {
            var modal = MusicUi.Form(name, "review", .6);
            views.Add(new { id = "form" + name, name = modal.Title + " 입력", scope = C_Private, form = modal.Title });
        }
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } };
        string data = JsonSerializer.Serialize(views, options);
        Assert.DoesNotContain("private-test-string", data);
    }
}
