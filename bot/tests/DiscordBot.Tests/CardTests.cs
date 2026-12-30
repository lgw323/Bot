using System.Diagnostics;
using System.Reflection;
using Discord;
using SkiaSharp;
using static DiscordBot.Tests.CardReview;
using static DiscordBot.Worker.CardArt;

namespace DiscordBot.Tests;

public class CardTests
{
    [Fact]
    public async Task RendererSurvivesFailuresAndJoinsOnDisposeAsync()
    {
        Thread? first = null;
        using (var renderer = new CardRenderer())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => renderer.DrawAsync(() =>
            {
                first = Thread.CurrentThread;
                throw new InvalidDataException();
            }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                renderer.DrawAsync(() => throw new OperationCanceledException()));
            var file = await renderer.DrawAsync(() =>
            {
                Assert.Same(first, Thread.CurrentThread);
                Assert.False(Thread.CurrentThread.IsThreadPoolThread);
                return new("test", [1], "test");
            });
            Assert.Single(file.Png);
        }
        Assert.NotNull(first);
        Assert.False(first.IsAlive);
    }

    [Fact]
    public void BoundariesAndGraphemes()
    {
        for (int i = 1; i < Levels.Length; i++)
        {
            long edge = (long)Member.GetRequired(Levels[i] - 1);
            var before = new Member(1, edge - 1, 0);
            var after = new Member(1, edge, 0);
            Assert.Equal(i, Grade(before.Level));
            Assert.Equal(i + 1, Grade(after.Level));
            Assert.True(Progress.From(before).Ratio < 1);
            Assert.Equal(0, Progress.From(after).Ratio);
        }
        Assert.Equal(9, Grade(new Member(1, long.MaxValue, 0).Level));
        Assert.Equal("가…", CardCanvas.Shorten("가👨‍👨‍👧‍👦나", 7));
        Assert.Equal("a…", CardCanvas.Shorten("ae\u0301b", 3));
    }

    [Theory]
    [InlineData(" \t\n\u001c\u001f", 0, 0)]
    [InlineData("😀", 1, 0)]
    [InlineData("가", 2, 1)]
    [InlineData("각", 3, 1)]
    [InlineData("abc", 3, 1)]
    [InlineData("가 각😀!", 7, 3)]
    [InlineData("각각각각", 12, 5)]
    public void EstimateUsesOnlyAwardedXp(string _message, int _xp, long _estimate)
    {
        Assert.Equal(_xp, Member.GetTextXp(_message));
        Assert.Equal(_estimate, CommunityCards.EstimatedCharacters(_xp));
    }

    [Fact]
    public async Task ActivityProfileAsync()
    {
        using var cards = new CommunityCards(TimeProvider.System, new Portraits());
        var member = new Member(1, 295_320, (327 * 60 + 42) * 60);
        Assert.Equal(98_310, member.Voice);
        Assert.Equal(393_630, member.Total);
        Assert.Equal(91, member.Level);
        var progress = Progress.From(member);
        Assert.Equal(new Progress(11_166, 11_929), progress);
        Assert.Equal(763, progress.Needed - progress.Earned);
        Assert.Equal(128_400, CommunityCards.EstimatedCharacters(member.Xp));

        async Task<string> ProfileAsync(string _name, Standing _row, string _server = "친구 서버")
        {
            var file = await cards.ProfileAsync(_server, _row, default);
            Assert.NotNull(file);
            CheckCard(_name, file, 720);
            return file.Description.Replace(",", "");
        }

        var sample = new Standing(new Person(1, "NOVA23"), member, 1);
        string alt = await ProfileAsync("profile", sample);
        Assert.Matches("약|추정", alt);
        foreach (string value in new[] { "공백", "제외", "128400", "295320", "98310", "393630", "327시간", "42분", "11166", "11929", "763" })
        {
            Assert.Contains(value, alt);
        }
        var zero = new Standing(User(1), new Member(1, 0, 0), 1);
        string empty = await ProfileAsync("profile-empty", zero with { Rank = null });
        string recorded = await ProfileAsync("profile-zero", zero);
        Assert.DoesNotContain("0자", empty);
        Assert.Contains("0자", recorded);
        long edge = (long)Member.GetRequired(109);
        Assert.Contains("109", await ProfileAsync("profile-before", sample with { Data = new(1, edge - 1, 0) }));
        Assert.Contains("110", await ProfileAsync("profile-after", sample with { Data = new(1, edge, 0) }));
        var large = new Standing(User(1, new string('별', 28) + "🎵"), new(1, 9_999_999_999L, 1e15), 30000);
        Assert.Contains("9999999999", await ProfileAsync("profile-large", large, new string('밤', 96)));
        CheckCard("ranking", await cards.RankingAsync(C_Server, Board(4), default));
        CheckCard("birthday", await cards.BirthdayAsync([User(1)], default), 620);
    }

    private static void CheckCard(string _name, CardFile? _file, int? _height = null)
    {
        Assert.NotNull(_file);
        Assert.InRange(_file.Description.Length, 1, 990);
        using var bitmap = SKBitmap.Decode(_file.Png);
        Assert.Equal(1200, bitmap.Width);
        if (_height.HasValue) { Assert.Equal(_height.Value, bitmap.Height); }
        if (Environment.GetEnvironmentVariable("BOT_PROFILE_REVIEW") is not { Length: > 0 } path) { return; }
        File.WriteAllBytes(Path.Combine(path, _name + ".png"), _file.Png);
        foreach (int width in new[] { 480, 340 })
        {
            using var small = bitmap.Resize(new SKImageInfo(width, bitmap.Height * width / bitmap.Width),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            using var png = small.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(path, $"{_name}-{width}.png"), png.ToArray());
        }
    }

    private static async Task<Reply> ReplyAsync(Commands _commands, Request _request)
    {
        var replies = new List<Reply>();
        await _commands.HandleAsync(_request, _r => { replies.Add(_r); return Task.CompletedTask; }, default);
        if (_request.Name is "랭킹" or "내정보")
        {
            Assert.True(replies[0].Defer);
            Assert.Equal(2, replies.Count);
            Assert.Equal(replies[0].Private, replies[1].Private);
        }
        return replies.Last();
    }

    [Fact]
    public async Task BoardAndProfileAsync()
    {
        using var f = new Fixture();
        using var cards = new CommunityCards(f.Clock, new Portraits());
        var commands = new Commands(f.Service, f.Log, cards);
        var query = new Request("랭킹", 7, C_Server, User(11), _i => _i == 2 ? null : User((int)_i));
        var empty = await ReplyAsync(commands, query);
        Assert.Null(empty.File);
        Assert.Contains("없습니다", empty.Card!.Description);
        var self = query with { Name = "내정보", Target = User(1) };
        var noAttachment = await ReplyAsync(commands, self with { Attach = false });
        Assert.Null(noAttachment.File);
        Assert.NotNull(noAttachment.Card);
        Assert.True(noAttachment.Private);
        var first = await ReplyAsync(commands, self);
        Assert.True(first.Private);
        Assert.Contains("노을", first.File!.Description);
        Assert.DoesNotContain("여름", first.File.Description);
        Assert.Contains("여름", (await ReplyAsync(commands, self with { Caller = new(42, "운영") })).File!.Description);
        int height = 0;
        for (int i = 1; i <= 11; i++)
        {
            await f.Service.SetBirthdayAsync(42, 7, i, (2, 28), default);
            var reply = await ReplyAsync(commands, query);
            Assert.False(reply.Private);
            Assert.DoesNotContain("노을", reply.File!.Description);
            using var bitmap = SKBitmap.Decode(reply.File.Png);
            Assert.Equal(1200, bitmap.Width);
            if (i <= 10) { Assert.True(bitmap.Height > height); }
            else { Assert.Equal(height, bitmap.Height); }
            height = bitmap.Height;
            if (i >= 2) { Assert.Contains("02위 알 수 없는 멤버", reply.File.Description); }
        }
        var recorded = await ReplyAsync(commands, self with { Attach = false });
        Assert.True(recorded.Private);
        Assert.NotNull(recorded.Card);
        static string Text(Embed _card) => _card.Description + string.Join(" ", _card.Fields.Select(_f => _f.Value));
        Assert.DoesNotContain("0자", Text(noAttachment.Card));
        Assert.Contains("0자", Text(recorded.Card));
        var personal = await ReplyAsync(commands, query with { Private = true });
        Assert.True(personal.Private);
        Assert.Contains("11위 나 · 노을", personal.File!.Description);
        Assert.Contains("01위 나 · 여름", (await ReplyAsync(commands, query with { Caller = User(1), Private = true })).File!.Description);
        var list = await ReplyAsync(commands, query with { Name = "생일목록" });
        Assert.Contains("오늘", list.Card!.Description);
        f.Clock.Advance(-86400);
        Assert.Contains("7일 이내", (await ReplyAsync(commands, query with { Name = "생일목록" })).Card!.Description);
    }

    [Fact]
    public async Task CacheAndLimitsAsync()
    {
        var clock = new Clock();
        var wire = new Portraits();
        using var cards = new CommunityCards(clock, wire);
        var user = User(1);
        Task<CardFile?> RenderAsync(Person _p) => cards.BirthdayAsync([_p], default);
        var first = await RenderAsync(user);
        Assert.NotNull(first);
        Assert.Equal(first.Png, (await RenderAsync(user))!.Png);
        Assert.Equal(1, wire.M_Count);
        await RenderAsync(user with { Avatar = User(2).Avatar });
        Assert.Equal(2, wire.M_Count);
        clock.Advance(301);
        await RenderAsync(user);
        Assert.Equal(3, wire.M_Count);
        var missing = await RenderAsync(user with { Avatar = null });
        foreach (string url in new[] { "http://localhost/image", user.Avatar + "&extra=1", user.Avatar!.Replace(".com/", ".com.example/"), "file:///a" })
        {
            Assert.Equal(missing!.Png, (await RenderAsync(user with { Avatar = url }))!.Png);
        }
        Assert.Equal(3, wire.M_Count);
        wire.Fail = true;
        Assert.Equal(missing!.Png, (await RenderAsync(user with { Avatar = User(3).Avatar }))!.Png);
        wire.Fail = false;
        wire.M_Bytes[3] = new byte[262145];
        wire.M_Bytes[4] = [0, 1, 2, 3];
        using var surface = SKSurface.Create(new SKImageInfo(513, 100));
        surface.Canvas.Clear(SKColors.Red);
        using var snap = surface.Snapshot();
        using var data = snap.Encode(SKEncodedImageFormat.Png, 90);
        wire.M_Bytes[5] = data.ToArray();
        for (int i = 4; i <= 6; i++)
        {
            Assert.Equal(missing.Png, (await RenderAsync(user with { Avatar = User(i).Avatar }))!.Png);
        }
        using var blank = SKSurface.Create(new SKImageInfo(200, 256));
        blank.Canvas.Clear(SKColors.Transparent);
        using var image = blank.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        wire.M_Bytes[6] = png.ToArray();
        Assert.NotNull(await RenderAsync(User(7)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cards.BirthdayAsync([user], new(true)));
        Assert.NotNull(await cards.ProfileAsync(C_Server, new(user, new(1, 0, 1e15), 30000), default));
    }

    public class Capture : DispatchProxy
    {
        internal List<string> Calls { get; } = [];
        internal List<(string? Text, AllowedMentions Mentions)> Posts { get; } = [];
        internal string? Description { get; set; }
        internal bool Error { get; set; }
        internal string? Guild { get; set; }
        internal string? Global { get; set; }

        protected override object? Invoke(MethodInfo? _targetMethod, object?[]? _args)
        {
            string name = _targetMethod!.Name;
            Calls.Add(name);
            if (name is "SendFileAsync" or "SendMessageAsync")
            {
                Posts.Add((_args!.OfType<string>().SingleOrDefault(), _args!.OfType<AllowedMentions>().Single()));
                Assert.Equal(RetryMode.AlwaysFail, _args!.OfType<RequestOptions>().Single().RetryMode);
            }
            if (_args!.OfType<FileAttachment>().FirstOrDefault() is { FileName: not null } file)
            {
                Assert.True(file.Stream.Length > 1000);
                Description = file.Description;
            }
            if (Error) { throw new IOException(); }
            return name switch
            {
                "get_Id" => 1UL,
                "get_DisplayName" => "서버 별명",
                "GetGuildAvatarUrl" => Guild,
                "GetAvatarUrl" => Global,
                "GetDefaultAvatarUrl" => "https://cdn.discordapp.com/embed/avatars/2.png",
                "SendFileAsync" or "SendMessageAsync" or "FollowupWithFileAsync" or "FollowupAsync" => Task.FromResult<IUserMessage>(null!),
                "get_HasResponded" => true,
                _ => throw new InvalidOperationException(name)
            };
        }
    }

    [Fact]
    public async Task MultipleAnnouncementPagesAsync()
    {
        var users = Enumerable.Range(1, 1000).Select(_n => (long)_n).ToList();
        var pages = Commands.Announcements(users).ToArray();
        Assert.True(pages.Length > 1);
        Assert.Equal(users, pages.SelectMany(_x => _x.Users));
        var channel = DispatchProxy.Create<IMessageChannel, Capture>();
        await DiscordCommunity.CelebrateAsync(channel, users, _id => new(_id, "@here <@&1>"), null, false, () => true, default, _everyone: () => true);
        var sent = (Capture)channel;
        Assert.Equal(pages.Length, sent.Calls.Count);
        Assert.All(sent.Calls, _c => Assert.Equal("SendMessageAsync", _c));
        Assert.Equal("@everyone", sent.Posts[0].Text);
        Assert.Equal(AllowedMentionTypes.Everyone, sent.Posts[0].Mentions.AllowedTypes);
        Assert.All(pages, _p => Assert.DoesNotContain("@everyone", _p.Card.Description));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            DiscordCommunity.CelebrateAsync(channel, [1], _ => null, null, true, () => false, default));
        Assert.Equal(pages.Length, sent.Calls.Count);
        await DiscordCommunity.CelebrateAsync(channel, [1], _ => null, null, true, () => true, default, _everyone: () => true);
        await DiscordCommunity.CelebrateAsync(channel, [1], _ => null, null, false, () => true, default, _everyone: () => false);
        Assert.All(sent.Posts.Skip(1), _p =>
        {
            Assert.True(string.IsNullOrEmpty(_p.Text));
            Assert.Equal(AllowedMentions.None.AllowedTypes, _p.Mentions.AllowedTypes);
        });
    }

    [Fact]
    public void AvatarPriority()
    {
        var member = DispatchProxy.Create<IGuildUser, Capture>();
        var capture = (Capture)member;
        capture.Global = User(1).Avatar;
        capture.Guild = capture.Global!.Replace("/avatars/1/", "/guilds/2/users/1/avatars/");
        Assert.Matches(CommunityCards.Allowed(), capture.Guild);
        Assert.Equal(new Person(1, "서버 별명", capture.Guild), DiscordCommunity.Member(member));
        capture.Guild = null;
        Assert.Equal(capture.Global, DiscordCommunity.Member(member)!.Avatar);
        capture.Global = null;
        Assert.Matches(CommunityCards.Allowed(), DiscordCommunity.Member(member)!.Avatar!);
    }

    private sealed class Broken : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token) =>
            throw new InvalidDataException("synthetic");
    }

    [Fact]
    public async Task AttachmentsAndFailureAsync()
    {
        using var f = new Fixture();
        using var cards = new CommunityCards(f.Clock, new Portraits());
        using var broken = new CommunityCards(f.Clock, new Broken());
        var interaction = DispatchProxy.Create<IDiscordInteraction, Capture>();
        var capture = (Capture)interaction;
        var request = new Request("내정보", 7, C_Server, User(1), _ => null);
        foreach (var service in new[] { cards, broken })
        {
            var reply = await ReplyAsync(new(f.Service, f.Log, service), request);
            await DiscordCommunity.RespondAsync(interaction, reply, new());
            if (service == cards)
            {
                Assert.Equal("FollowupWithFileAsync", capture.Calls.Last());
                Assert.Equal(reply.File!.Description, capture.Description);
            }
            else
            {
                Assert.Equal("FollowupAsync", capture.Calls.Last());
                Assert.NotNull(reply.Card);
            }
        }
        var channel = DispatchProxy.Create<IMessageChannel, Capture>();
        var sent = (Capture)channel;
        Task SendAsync(CommunityCards _service, CancellationToken _token) =>
            DiscordCommunity.CelebrateAsync(channel, [1, 2], _id => User((int)_id), _service, false, () => true, _token, _everyone: () => true);
        await SendAsync(cards, default);
        Assert.Equal(["SendFileAsync"], sent.Calls);
        Assert.Equal("@everyone", sent.Posts[0].Text);
        Assert.Equal(AllowedMentionTypes.Everyone, sent.Posts[0].Mentions.AllowedTypes);
        Assert.Contains("여름, 선우", sent.Description);
        await SendAsync(broken, default);
        Assert.Equal("SendMessageAsync", sent.Calls.Last());
        sent.Error = true;
        await f.Service.SetBirthdayAsync(42, 7, 1, (2, 28), default);
        await Assert.ThrowsAsync<IOException>(() => f.Service.NotifyAsync(7, (_, _, _, _t) => SendAsync(cards, _t), default));
        var restart = new Community(f.Db, f.Config, f.Clock);
        Assert.False(await restart.NotifyAsync(7, (_, _, _, _t) => SendAsync(cards, _t), default));
        Assert.Equal(3, sent.Calls.Count);
    }
}
