using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SkiaSharp;
using static DiscordBot.Worker.CardArt;

namespace DiscordBot.Tests;

public sealed class CardReview
{
    internal const string C_Server = "친구들의 방";
    internal static Person User(int _id, string? _name = null) =>
        new(_id, _name ?? new[] { "여름", "선우", "윤슬", "나래", "가을", "波音", "리온", "새벽", "우주", "Rin", "노을" }[_id - 1],
            $"https://cdn.discordapp.com/avatars/{_id}/{_id:x32}.png?size=256");

    internal static Standing[] Board(int _n, bool _private = false) => Enumerable.Range(1, _n).Select(_i =>
        new Standing(User(_i), new Member(_i, _n <= 4 ? 81 * (5 - _i) :
            new long[] { 2651786, 884302, 315902, 161800, 90504, 28960, 9922, 3500, 1600, 324, 162 }[_i - 1], 0),
            _i, _private && _n == _i)).ToArray();

    // Synthetic original illustrations. No requests leave this handler.
    internal sealed class Portraits : HttpMessageHandler
    {
        internal readonly byte[][] M_Bytes = Enumerable.Range(1, 11).Select(Landscape).ToArray();
        internal int M_Count;
        internal bool Fail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token)
        {
            Interlocked.Increment(ref M_Count);
            if (Fail) { throw new HttpRequestException(); }
            int i = int.Parse(_request.RequestUri!.Segments[2].TrimEnd('/'));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(M_Bytes[i - 1]) };
            response.Content.Headers.ContentType = new("image/png");
            return Task.FromResult(response);
        }
    }

    internal static byte[] Landscape(int _id)
    {
        using var surface = SKSurface.Create(new SKImageInfo(300, 256));
        var canvas = surface.Canvas;
        var rand = new Random(94 + _id);
        string[] palette = (_id % 6) switch
        {
            1 => ["#49374a", "#ff985e", "#ffcf8c", "#ba5746", "#633340"],
            2 => ["#1f4a46", "#87c6a3", "#ffeead", "#437a72", "#214748"],
            3 => ["#553440", "#ef713b", "#ffc07a", "#b64234", "#522035"],
            4 => ["#453052", "#c897b5", "#f7d8b3", "#855774", "#483247"],
            5 => ["#1b3159", "#4888be", "#d8edf8", "#425589", "#263256"],
            _ => ["#403c49", "#deab60", "#ffdf88", "#af6444", "#5c3946"]
        };
        var colors = palette.Select(SKColor.Parse).ToArray();
        using var sky = SKShader.CreateLinearGradient(new(0, 0), new(0, 180), colors[..3], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = sky };
        canvas.DrawPaint(paint);
        paint.Shader = null;
        paint.Color = new SKColor(255, 246, 197);
        canvas.DrawCircle(80 + _id * 123 % 140, 92, 34, paint);
        paint.Color = paint.Color.WithAlpha(148);
        for (int i = 0; i < 45; i++) { canvas.DrawCircle(rand.Next(300), rand.Next(129), 1, paint); }
        for (int i = 0; i < 8; i++) { canvas.DrawRect(rand.Next(260), rand.Next(42, 130), rand.Next(15, 79), 1.6f, paint); }
        for (int j = 0; j < 3; j++)
        {
            using var layer = new SKPathBuilder();
            layer.MoveTo(0, 260);
            for (int x = 0; x <= 300; x += 4)
            {
                float y = 134 + j * 41 + (float)(Math.Sin(x * .032 + j + _id) * 15 + 9 * Math.Sin(x * .064 + _id));
                layer.LineTo(x + 2, y - rand.Next(3, j == 2 ? 29 : 8));
                layer.LineTo(x + 4, y);
            }
            layer.LineTo(300, 260);
            layer.Close();
            paint.Color = j == 2 ? new SKColor(19, 26, 33) : colors[3 + j];
            using var path = layer.Detach();
            canvas.DrawPath(path, paint);
        }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Vectors()
    {
        using var stream = new MemoryStream();
        using (var canvas = SKSvgCanvas.Create(new(0, 0, 900, 900), stream))
        {
            for (int i = 0; i < Levels.Length; i++)
            {
                Badge(canvas, i + 1, i % 3 * 300 + 150, i / 3 * 300 + 150, 260);
            }
        }
        return stream.ToArray();
    }

    [Fact]
    public void EditablePaths()
    {
        using var stream = new MemoryStream(Vectors());
        var svg = System.Xml.Linq.XDocument.Load(stream);
        Assert.True(svg.Descendants().Count(_x => _x.Name.LocalName == "path") >= 9);
        Assert.DoesNotContain(svg.Descendants(), _x => _x.Name.LocalName == "image");
    }

    private static byte[] Gallery()
    {
        using var surface = SKSurface.Create(new SKImageInfo(1200, 690));
        var canvas = surface.Canvas;
        canvas.Clear(S_Base);
        using var art = new CardArt();
        using var font = new SKFont(art.Digits, 40);
        using var paint = new SKPaint { IsAntialias = true };
        for (int i = 0; i < Levels.Length; i++)
        {
            float x = 400 * (i % 3), y = 230 * (i / 3);
            paint.Color = new(36, 40, 43);
            canvas.DrawRect(x + 6, y + 6, 388, 218, paint);
            Badge(canvas, i + 1, x + 140, y + 92, 138);
            Badge(canvas, i + 1, x + 289, y + 92, 60);
            paint.Color = S_Orange;
            canvas.DrawText($"{i + 1:00}", x + 58, y + 199, SKTextAlign.Left, font, paint);
            paint.Color = S_Paper;
            canvas.DrawText($"LV. {Levels[i]:00}" + (i == 8 ? "+" : $" – {Levels[i + 1] - 1:00}"), x + 335, y + 199, SKTextAlign.Right, font, paint);
        }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public async Task PerformanceAsync()
    {
        if (Environment.GetEnvironmentVariable("BOT_CARD_BENCH") != "1") { return; }
        await MeasureAsync();
    }

    private static async Task MeasureAsync()
    {
        using var process = Process.GetCurrentProcess();
        var clock = new Clock();
        var web = new Portraits();
        using var cards = new CommunityCards(clock, web);
        var top = Board(10);
        var one = Board(4)[2];
        Task<CardFile?> ProfileAsync() => cards.ProfileAsync(C_Server, one, default);
        Task<CardFile?> RankAsync() => cards.RankingAsync(C_Server, top, default);
        Task<CardFile?> CakeAsync() => cards.BirthdayAsync([one.Person], default);

        async Task<double> TimeAsync(Func<Task<CardFile?>> _job)
        {
            long start = Stopwatch.GetTimestamp();
            Assert.NotNull(await _job());
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        void Memory(string _label)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            Console.WriteLine($"{_label} rss={process.WorkingSet64} peak={process.PeakWorkingSet64} heap={GC.GetTotalMemory(false)} handles={process.HandleCount}");
        }
        Memory("start");
        foreach (var (name, job) in new (string, Func<Task<CardFile?>>)[] { ("profile", ProfileAsync), ("rank", RankAsync), ("birthday", CakeAsync) })
        {
            clock.Advance(301);
            int count = web.M_Count;
            double first = await TimeAsync(job);
            int miss = web.M_Count - count;
            var sample = await job();
            foreach (bool cold in new[] { true, false })
            {
                count = web.M_Count;
                var cpu = process.TotalProcessorTime;
                var times = new List<double>();
                for (int i = 0; i < 20; i++)
                {
                    if (cold) { clock.Advance(301); }
                    times.Add(await TimeAsync(job));
                }
                times.Sort();
                Console.WriteLine($"{name} first={first:F2} misses={miss} bytes={sample!.Png.Length} cold={cold} p50={times[9]:F2} p95={times[18]:F2} cpu={((process.TotalProcessorTime - cpu).TotalMilliseconds / 20):F2} calls={web.M_Count - count}");
            }
        }
        Memory("warm");
        for (int i = 1; i <= 60; i++)
        {
            await TimeAsync(ProfileAsync);
            await TimeAsync(RankAsync);
            await TimeAsync(CakeAsync);
            if (i % 30 == 0) { Memory($"post-{i * 3}"); }
        }
        var burst = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => TimeAsync(RankAsync)));
        Console.WriteLine("burst " + string.Join(" ", burst.Select(_t => _t.ToString("F1", System.Globalization.CultureInfo.InvariantCulture))));
        Memory("end");
    }

    [Fact]
    public async Task RenderAsync()
    {
        using var cards = new CommunityCards(TimeProvider.System, new Portraits());
        var four = Board(4);
        var profile = await cards.ProfileAsync(C_Server, four[2], default);
        Assert.NotNull(profile);
        Assert.Contains("20.5%", profile.Description);
        if (Environment.GetEnvironmentVariable("BOT_REVIEW85") is not { } path) { return; }
        var cases = new List<object>();
        void Add(string _group, string _label, CardFile? _file, object? _before = null, bool _mine = false)
        {
            Assert.NotNull(_file);
            cases.Add(new { group = _group, label = _label, png = Convert.ToBase64String(_file.Png), alt = _file.Description, before = _before, mine = _mine });
        }
        using var f = new Fixture();
        foreach (var item in four) { await f.MessageAsync(item.Person.Id, item.Person.Id, 2, new string('한', (int)item.Data.Xp / 3)); }
        async Task<object> BeforeAsync(string _name)
        {
            Reply? reply = null;
            await f.Commands.HandleAsync(new(_name, 7, C_Server, new(3, "윤슬"), _id => new(_id, User((int)_id).Name)),
                _r => { reply = _r; return Task.CompletedTask; }, default);
            var embed = reply!.Card!;
            return new { embed.Title, embed.Description, Footer = embed.Footer?.Text, Fields = embed.Fields.Select(_field => new { _field.Name, _field.Value }) };
        }
        Add("내정보", "윤슬 · Lv. 02", profile, await BeforeAsync("내정보"));
        foreach (var row in new Standing[] {
            new(User(4), new(4, 0, 0), null),
            new(User(2), new(2, 36541, 213120), 7),
            new(User(1), new(1, 9847120, 45678917), 1),
            new(User(6, "夜空☆루나👩‍🚀_Threee\u0301별빛이긴이름"), new(6, 7241, 0), 22),
            new(new Person(1, "봄날"), new(1, 110, 0), 10),
            new(User(5), new(5, 111, 0), 9) })
        {
            Add("내정보", row.Person.Id switch
            {
                4 => "첫 활동 전",
                2 => "중간 단계",
                6 => "긴 이름과 기호",
                5 => "레벨업 직후",
                _ => row.Person.Avatar == null ? "사진 누락 · 직전" : "최고 등급"
            }, await cards.ProfileAsync(C_Server, row, default));
        }
        Add("랭킹", "4명 · 공개", await cards.RankingAsync(C_Server, four, default), await BeforeAsync("랭킹"));
        Add("랭킹", "10명 · 공개", await cards.RankingAsync(C_Server, Board(10), default));
        Add("랭킹", "내 행 강조", await cards.RankingAsync(C_Server, Board(4, true), default), _mine: true);
        Add("랭킹", "11위 · 나만 보기", await cards.RankingAsync(C_Server, Board(11, true), default), _mine: true);
        Add("랭킹", "동점 · 0 XP", await cards.RankingAsync(C_Server, Board(3).Select(_r => _r with { Data = new(_r.Person.Id, 0, 0) }).ToArray(), default));
        object Greeting(List<long> _ids)
        {
            var card = Commands.GetAnnouncements(_ids).Single();
            string body = card.Description;
            foreach (long id in _ids) { body = body.Replace($"<@{id}>", "@" + User((int)id).Name); }
            return new { card.Title, Description = body };
        }
        Add("생일", "윤슬의 생일", await cards.BirthdayAsync([User(3)], default), Greeting([3]));
        Add("생일", "같은 날 두 명", await cards.BirthdayAsync([User(2), User(4)], default), Greeting([2, 4]));
        await f.Service.SetBirthdayAsync(42, 7, 3, (2, 28), default);
        await f.Service.SetBirthdayAsync(42, 7, 2, (3, 4), default);
        await f.Service.SetBirthdayAsync(42, 7, 1, (9, 21), default);
        cases.Add(new { group = "생일", label = "생일 목록", native = await BeforeAsync("생일목록") });
        Add("계급장", "9단계 비교", new("grades.png", Gallery(), "각 행 왼쪽부터 1~9단계의 프로필용 문장과 랭킹용 문장"));
        var levels = Enumerable.Range(1, new Member(1, long.MaxValue, 0).Level).Select(_l => new
        {
            level = _l,
            grade = Grade(_l),
            start = (_l == 1 ? 0 : Member.GetRequired(_l - 1)).ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
            cost = (Member.GetRequired(_l) - (_l == 1 ? 0 : Member.GetRequired(_l - 1))).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)
        });
        string template = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Cards.html"));
        await File.WriteAllTextAsync(path, template.Replace("/*DATA*/", JsonSerializer.Serialize(new { cases, levels, svg = Convert.ToBase64String(Vectors()) })));
    }
}
