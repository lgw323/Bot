using Discord;
using System.Net;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class MusicUiTests
{
    private const string C_Cover = "https://i.ytimg.com/vi/aaaaaaaaaaa/maxresdefault.jpg";
    private static readonly Track[] S_Tracks = [
        new("https://youtu.be/aaaaaaaaaaa", "파도가 잠든 밤", 238, 42, "윤해", C_Cover),
        new("https://youtu.be/bbbbbbbbbbb", "Afterglow", 201, 42, "Mira Lane"),
        new("https://youtu.be/ccccccccccc", "여름의 끝에서", 267, 42, "모래시계"),
        new("https://youtu.be/ddddddddddd", "부서지는 빛", 214, 42, "하루온"),
        new("https://youtu.be/eeeeeeeeeee", "작은 항해", 194, 42, "선우림"),
        new("https://youtu.be/fffffffffff", "Blue Hour", 241, 42, "August Park")];
    private static readonly Playing S_Play = MusicTests.S_Empty with
    { Current = S_Tracks[0], Session = "review", Queue = S_Tracks[1..3], Status = "재생 중", Volume = .6, Elapsed = 98, Voice = 11 };
    private static readonly MusicIcons S_Icons = new(MusicIcons.S_Names.Select((_s, _i) => Emote.Parse($"<:mp_{_s}:{100000000000000000UL + (ulong)_i}>")));

    [Fact]
    public void GalleryAndTransport()
    {
        var view = MusicUi.Panel(S_Play, [], false);
        var box = Assert.IsType<ContainerComponent>(Assert.Single(view.Build("m7:test:", S_Icons).Components));
        Assert.Equal([12, 10, 1, 1, 14, 9], box.Components.Select(_x => (int)_x.Type));
        var first = box.Components.OfType<ActionRowComponent>().First().Components.Cast<ButtonComponent>().ToArray();
        Assert.Equal(["mp_loop", "mp_save", "mp_pause", "mp_skip", "mp_volume"], first.Select(_b => _b.Emote.Name));
        Assert.Equal(ButtonStyle.Primary, first[2].Style);
        Assert.All(first, _b => Assert.True(string.IsNullOrEmpty(_b.Label)));
        var next = Assert.Single(box.Components.OfType<SectionComponent>());
        Assert.Equal("m7:test:queue", Assert.IsType<ButtonComponent>(next.Accessory).CustomId);
        Assert.DoesNotContain(view.Rows.SelectMany(_r => _r), _b => _b.Id is "leave" or "queue" or "previous");
        Assert.Contains("Mira Lane", view.UpNext);
        var empty = S_Play with { Queue = [] };
        Assert.Null(MusicUi.Panel(empty, []).UpNext);
        Assert.Contains(MusicUi.More(empty).Rows.Single(), _b => _b.Id == "queue");
        var mixed = new MusicIcons([Emote.Parse("<:mp_pause:100000000000000011>"), Emote.Parse("<:skip:100000000000000012>")]);
        var row = ((ContainerComponent)view.Build("m:", mixed).Components.Single()).Components.OfType<ActionRowComponent>().First();
        Assert.Single(row.Components.Cast<ButtonComponent>(), _b => _b.Emote != null);
        Assert.All(row.Components.Cast<ButtonComponent>(), _b => Assert.True(_b.Emote != null || !string.IsNullOrWhiteSpace(_b.Label)));
    }

    [Fact]
    public void MetadataAndSelection()
    {
        var list = MusicUi.Shelf([new(S_Tracks[0].Url, "기존 제목"), new(S_Tracks[4].Url, "다른 곡")], 13, S_Play);
        Assert.Equal("기존 제목", list[0].Title);
        Assert.Equal(13, list[0].User);
        Assert.Equal("윤해 · 3:58", MusicUi.Byline(list[0]));
        Assert.Empty(MusicUi.Byline(list[1]));
        Assert.Equal(0, list[1].Duration);
        Assert.Null(list[1].Thumbnail);
        Assert.Equal(C_Cover, MusicUi.Shelf([new("https://music.youtube.com/watch?v=aaaaaaaaaaa&list=abc", "저장")], 13, S_Play)[0].Thumbnail);
        var page = new MusicPage("shelf", Enumerable.Repeat(list[0], 51).ToArray(), 7);
        Assert.True(page.Change("page") && page.Change("next") && page.Change("page"));
        Assert.True(page.Change("next"));
        Assert.False(page.Change("page"));
        Assert.Equal(50, page.Selected.Count);
        Assert.False(page.Change("pick", ["1"]));
        Assert.True(page.Change("none"));
        Assert.Single(page.Render().Choices!);
        Assert.Contains("길이 미상", MusicUi.Progress(-20, 0));
        Assert.Contains("1:00:00  ━━━━━━━━━━━━●", MusicUi.Progress(int.MaxValue, 3600));
        Assert.Contains("0:00  ●", MusicUi.Progress(-1, 5));
        Assert.DoesNotContain("@", MusicUi.Label("<@123>", 10));
        foreach (string op in new[] { "leave", "delete", "clear" })
        {
            var confirm = MusicUi.Confirm(op, S_Play, 2);
            Assert.Contains("30초", confirm.Body);
            Assert.Equal("yes", confirm.Rows.Single().Single(_b => _b.Style == ButtonStyle.Danger).Id);
            var now = DateTimeOffset.UtcNow;
            var ticket = new MusicTicket(1, 2, 3, op, null, now.AddSeconds(30));
            Assert.True(ticket.Valid(1, 2, 3, now));
            Assert.False(ticket.Valid(1, 2, 3, now.AddSeconds(30)));
            Assert.False(ticket.Valid(1, 2, 4, now));
        }
    }

    [Fact]
    public void FlatPlaylistImagesAndTitleBoundaries()
    {
        const string C_Flat = """
            {"url":"https://youtu.be/aaaaaaaaaaa","title":"a","thumbnails.-1.url":"https://i.ytimg.com/vi/aaaaaaaaaaa/maxresdefault.jpg"}
            {"url":"https://youtu.be/bbbbbbbbbbb","title":"b","thumbnail":"https://i.ytimg.com/vi/bbbbbbbbbbb/hq720.jpg","thumbnails.-1.url":"unused"}
            {"url":"https://youtu.be/ccccccccccc","title":"c"}
            """;
        var tracks = MediaTools.Parse(C_Flat, 42, 3);
        Assert.Equal(C_Cover, tracks[0].Thumbnail);
        Assert.EndsWith("/hq720.jpg", tracks[1].Thumbnail);
        Assert.Null(MusicUi.Cover(tracks[2].Thumbnail));
        Assert.Equal("ab…", MusicUi.Label("ab🎵cd", 4));
        Assert.Equal("ab🎵…", MusicUi.Label("ab🎵cd", 5));
        var view = MusicUi.Panel(S_Play with { Auto = true, Loop = Repeat.SONG }, [], false);
        Assert.Contains("자동 추천 켜짐", view.Status);
        Assert.Contains("한 곡 반복", view.Body);
        Assert.Contains("[원곡]", view.Body);
        Assert.DoesNotContain("[원곡]", MusicUi.Panel(S_Play, [], true).Body);
        var next = MusicUi.Panel(S_Play with { Queue = tracks }, []);
        Assert.Contains("3곡", next.UpNext);
        Assert.DoesNotContain("`3`", next.UpNext);
    }

    [Theory]
    [InlineData(45, 12)]
    [InlineData(238, 7)]
    [InlineData(4932, 7)]
    [InlineData(0, 7)]
    public void ProgressCadence(int _duration, int _expected)
    {
        var play = S_Play with { Current = S_Tracks[0] with { Duration = _duration } };
        int last = 0, edits = 0;
        for (int second = 1; second <= 60; second++)
        {
            if (!MusicDesk.ProgressDue(play with { Elapsed = second }, last, TimeSpan.FromSeconds(second - last))) { continue; }
            edits++;
            last = second;
        }
        Assert.Equal(_expected, edits);
        Assert.False(MusicDesk.ProgressDue(play with { Paused = true }, 0, TimeSpan.FromMinutes(1)));
        Assert.False(MusicDesk.ProgressDue(play, play.Elapsed, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task ArtNeverCrossesVideosAsync()
    {
        var probe = new Probe();
        using var client = new HttpClient(probe);
        var cover = new MusicCover();
        Assert.Equal(C_Cover, await cover.ResolveAsync(S_Tracks[0] with { Thumbnail = null }, default, client));
        Assert.Equal(MusicArt.C_Url, await cover.ResolveAsync(S_Tracks[1] with { Thumbnail = C_Cover }, default, client));
        Assert.Null(await cover.ResolveAsync(null, default, client));
        Assert.Equal(3, probe.Calls);
        Assert.InRange(MusicArt.S_Image.Length, 1000, 500000);
    }

    private sealed class Probe : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _ct)
        {
            Assert.Equal(HttpMethod.Head, _request.Method);
            Calls++;
            if (Calls == 3) { throw new HttpRequestException(); }
            var result = new HttpResponseMessage(Calls == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            result.Content.Headers.ContentType = new("image/jpeg");
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task CoverFailureAndReuseAsync()
    {
        var check = new MusicCover();
        var probe = new Probe();
        using var client = new HttpClient(probe);
        foreach (string? bad in new[] { null, "", "file:///a", C_Cover.Replace("https:", "http:"), C_Cover.Replace("com/", "com.evil/"), C_Cover.Replace("vi/", "api/") })
        { Assert.Null(await check.CheckAsync(bad, default, client)); }
        Assert.Equal(C_Cover, await check.CheckAsync(C_Cover + "?test=1", default, client));
        Assert.Equal(C_Cover, await check.CheckAsync(C_Cover, default, client));
        Assert.Equal(1, probe.Calls);
        foreach (string quality in new[] { "hq", "hq", "sd" })
        { Assert.Null(await check.CheckAsync(C_Cover.Replace("maxres", quality), default, client)); }
        Assert.Equal(3, probe.Calls);
    }

    // Project the Discord.Net objects, including section accessories, after Build().
    private static object Node(IMessageComponent _c) => _c switch
    {
        ContainerComponent c => new { type = 17, accent_color = c.AccentColor?.RawValue, components = c.Components.Select(Node) },
        MediaGalleryComponent c => new { type = 12, items = c.Items.Select(_i => new { media = new { url = _i.Media.Url }, description = _i.Description }) },
        TextDisplayComponent c => new { type = 10, content = c.Content },
        ActionRowComponent c => new { type = 1, components = c.Components.Select(Node) },
        SectionComponent c => new { type = 9, components = c.Components.Select(Node), accessory = Node(c.Accessory) },
        SeparatorComponent c => new { type = 14, divider = c.IsDivider },
        ButtonComponent c => new { type = 2, style = (int)c.Style, label = c.Label, disabled = c.IsDisabled, custom_id = c.CustomId, emoji = c.Emote == null ? null : new { name = c.Emote.Name } },
        SelectMenuComponent c => new
        {
            type = 3,
            custom_id = c.CustomId,
            placeholder = c.Placeholder,
            min_values = c.MinValues,
            max_values = c.MaxValues,
            options = c.Options.Select(_o => new { label = _o.Label, value = _o.Value, description = _o.Description, @default = _o.IsDefault })
        },
        LabelComponent c => new { type = 18, label = c.Label, description = c.Description, component = Node(c.Component) },
        TextInputComponent c => new { type = 4, custom_id = c.CustomId, max_length = c.MaxLength, value = c.Value, placeholder = c.Placeholder },
        _ => throw new NotSupportedException(_c.GetType().Name)
    };

    private static Dictionary<string, object> Capture(MusicIcons? _icons)
    {
        Dictionary<string, object> data = [];
        void Add(string _key, MusicView _view, bool _private = true)
        {
            var built = _view.Build(_private ? "p7:sample:" : "m7:sample:", _icons);
            data.Add(_key, built.Components.Select(Node).ToArray());
        }
        long[] counts = [58, 37, 22];
        var top = S_Tracks[1..4].Select((_t, _i) => (new Song(_t.Url, _t.Title), counts[_i])).ToArray();
        void Main(string _key, Playing _s) => Add(_key, MusicUi.Panel(_s, top, false, _key == "connect"), false);
        Track[] Many(int _start, int _n) => Enumerable.Range(_start, _n).Select(_i =>
        {
            var t = S_Tracks[_i % 6];
            return _i < 6 ? t : t with { Title = $"{t.Title} · {_i + 1}" };
        }).ToArray();
        Main("play", S_Play);
        var sample = new Track("https://youtu.be/YE7VzlLtp-4", "Big Buck Bunny", 597, 42, "Blender", "https://i.ytimg.com/vi/YE7VzlLtp-4/maxresdefault.jpg");
        Main("blender", S_Play with { Current = sample });
        Main("idle", MusicTests.S_Empty with { Volume = .6 });
        Main("connect", S_Play with { Status = "준비 중", Elapsed = 0 });
        Main("prepare", S_Play with { Status = "준비 중", Elapsed = 0 });
        Main("pause", S_Play with { Status = "일시정지", Paused = true });
        Main("retry", S_Play with { Status = "3초 후 재시도" });
        Main("fail", MusicTests.S_Empty with { Status = "재생 실패", Volume = .6, Voice = 11, Failure = "재생 실패 · 비공개 영상으로 표시됩니다." });
        Main("afterFailure", S_Play with { Failure = "재생 실패 · 비공개 영상으로 표시됩니다." });
        Main("empty", S_Play with { Queue = [] });
        Main("many", S_Play with { Queue = Many(1, 31) });
        Main("mute", S_Play with { Volume = 0 });
        Main("loop", S_Play with { Loop = Repeat.SONG });
        Main("all", S_Play with { Loop = Repeat.QUEUE });
        Main("auto", S_Play with { Auto = true });
        Main("long", S_Play with { Current = S_Tracks[0] with { Title = "우리가 처음 만났던 그 여름, 바다 끝에서 너를 기다리며 (Live at the Seaside · Extended Session with the Midnight Ensemble)", Artist = "윤해 & 오래된 필름 속의 우리들 feat. The Midnight Chamber Orchestra and Friends" } });
        Main("hour", S_Play with { Current = S_Tracks[0] with { Duration = 4932 }, Elapsed = 2523 });
        Main("missing", S_Play with { Current = S_Tracks[0] with { Thumbnail = null, Artist = "", Duration = 0 } });
        Main("unknown", S_Play with { Current = S_Tracks[0] with { Duration = 0 } });
        Add("more", MusicUi.More(S_Play));
        Add("moreEmpty", MusicUi.More(S_Play with { Queue = [] }));
        Add("denied", MusicUi.Notice(MusicUi.C_Denied));
        Add("expired", MusicUi.Notice(MusicUi.C_Stale));
        foreach (var op in new[] { "clear", "delete", "leave" }) { Add(op, MusicUi.Confirm(op, S_Play, 2)); }
        Add("search", new MusicPage("search", S_Tracks[..3], 0).Render());
        Add("queue", new MusicPage("queue", S_Play.Queue, 0).Render());
        Add("queueEmpty", new MusicPage("queue", [], 0).Render());
        Add("shelfEmpty", new MusicPage("shelf", [], 0).Render());
        var shelf = new MusicPage("shelf", Many(0, 28), 0);
        Add("shelf", shelf.Render());
        shelf.Change("mode"); shelf.Change("all");
        Add("mode", shelf.Render());
        foreach (string kind in new[] { "volume", "search" })
        {
            var modal = MusicUi.Form(kind, "p7:sample:" + kind, .6);
            data.Add(kind == "volume" ? "volume" : "form", new { title = modal.Title, components = modal.Component.Components.Select(Node) });
        }
        return data;
    }

    [Fact]
    public void OfflineReview()
    {
        var on = Capture(S_Icons);
        var off = Capture(null);
        Assert.Equal(on.Keys, off.Keys);
        Assert.DoesNotContain("mp_", JsonSerializer.Serialize(off));
        if (Environment.GetEnvironmentVariable("BOT_MUSIC_REVIEW") is not string path) { return; }
        Assert.Equal("discordbot-phase7.6.html", Path.GetFileName(path));
        var folder = Path.Combine(Path.GetDirectoryName(path)!, "..", "bot", "assets", "music");
        var icons = new Dictionary<string, string>();
        foreach (string name in MusicIcons.S_Names)
        {
            string key = "mp_" + name;
            Assert.True(File.Exists(Path.Combine(folder, key + ".svg")));
            byte[] bytes = File.ReadAllBytes(Path.Combine(folder, key + ".png"));
            Assert.InRange(bytes.Length, 32, 256 * 1024);
            Assert.Equal(128, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)));
            Assert.Equal(128, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
            icons[key] = "data:image/png;base64," + Convert.ToBase64String(bytes);
        }
        icons[MusicArt.C_Url] = "data:image/png;base64," + Convert.ToBase64String(MusicArt.S_Image);
        var html = File.ReadAllText(path);
        const string C_Start = "const finalData=";
        int begin = html.IndexOf(C_Start, StringComparison.Ordinal);
        int end = html.IndexOf(";/*end-data*/", StringComparison.Ordinal);
        Assert.True(begin > 0 && end > begin);
        File.WriteAllText(path, html[..(begin + C_Start.Length)] + JsonSerializer.Serialize(new { on, off, icons }) + html[end..]);
    }
}
