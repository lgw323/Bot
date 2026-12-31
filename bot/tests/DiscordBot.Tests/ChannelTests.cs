using Discord;
using Discord.WebSocket;
using System.Diagnostics;
using Xunit.Abstractions;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task IncidentReceiptAcrossRestartAsync(int _embeds)
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, ImagePermission = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => new ChannelRest(wire),
            AlwaysDownloadDefaultStickers = false
        });
        await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            site.ProductionRoles = (await client.Rest.GetGuildUserAsync(site.Guild, site.Production)).RoleIds;
            using var f = new Fixture();
            using var voice = new Voice(f.Db, f.Config, f.Clock);
            var channel = client.GetGuild(site.Guild).GetTextChannel(site.AdminChannel);
            IncidentStore Open() => new(f.Root, site.App, channel.Id, f.Clock);
            Panel Restart() => new(client, site, f.Clock, f.Log, new Gateway(voice, f.Log), StatusCollector.Synthetic(f.Clock), f.Root);
            var journal = Open();
            var first = f.Log.Report(new IOException(), Operation.Audio, Guid.NewGuid(), Recovery.First, 1, 3, Guid.NewGuid(), Guid.NewGuid());
            journal.Record(first);
            var card = Admin.Error(first, "panel:latest");
            ulong id = 0;
            // The same journal can be reopened by the compatibility release after an unacknowledged POST.
            await Assert.ThrowsAsync<IOException>(() => journal.DeliverAsync(Assert.Single(journal.Snapshot()), async _ =>
            {
                var sent = _embeds == 0
                    ? await ChannelMessage.WriteAsync(channel, null, card, true, new())
                    : await channel.SendMessageAsync(embeds: _embeds == 1 ? [card.Embed] :
                        [new EmbedBuilder().WithImageUrl("https://local.invalid/old.png").Build(), card.Embed],
                        components: card.Components, allowedMentions: AllowedMentions.None);
                id = sent.Id;
                throw new IOException();
            }));
            var retry = first with { State = Recovery.Retrying, Attempt = 2, WorkId = Guid.NewGuid() };
            journal.Record(retry);
            f.Clock.Advance(31);
            using (var reader = Restart())
            {
                await reader.StartAsync(default);
                await reader.TickAsync(default);
            }
            var row = Assert.Single(Open().Snapshot());
            Assert.Equal(id, row.Message);
            Assert.False(row.Pending);
            var recovered = retry with { State = Recovery.Recovered, Code = "voice_lost_stable" };
            if (_embeds == 0)
            {
                using var guard = Restart();
                await guard.StartAsync(default);
                guard.Enqueue(recovered);
                wire.WrongOwner = true;
                int edits = wire.Edits;
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => guard.TickAsync(default));
                Assert.Equal(edits, wire.Edits);
                wire.WrongOwner = false;
                f.Clock.Advance(31);
            }
            using (var reader = Restart())
            {
                await reader.StartAsync(default);
                reader.Enqueue(recovered);
                if (_embeds == 0)
                {
                    wire.LoseReportEdit = true;
                    await Assert.ThrowsAnyAsync<Exception>(() => reader.TickAsync(default));
                    Assert.False(wire.LoseReportEdit);
                    Assert.True(Assert.Single(Open().Snapshot()).Pending);
                }
                else { await reader.TickAsync(default); }
            }
            if (_embeds == 0)
            {
                f.Clock.Advance(31);
                using var replay = Restart();
                await replay.StartAsync(default);
                int before = wire.Uploads;
                await replay.TickAsync(default);
                Assert.Equal(before, wire.Uploads);
                Assert.False(Assert.Single(Open().Snapshot()).Pending);
            }
            var edited = Assert.IsAssignableFrom<IUserMessage>(await channel.GetMessageAsync(id));
            var body = PanelLayout.ReportBody(edited)!;
            Assert.True(Admin.MatchesIncident(body, recovered));
            Assert.Contains(first.WorkId!.Value.ToString("N"), body.Description);
            Assert.Contains(retry.WorkId!.Value.ToString("N"), body.Description);
            Assert.Contains("30초 지속", body.Description);
            Assert.Equal(_embeds == 0, PanelLayout.Box(edited) != null);
            Assert.Equal(_embeds, edited.Embeds.Count);
            Assert.Equal(id, Assert.Single(Open().Snapshot()).Message);
            Assert.Single(await channel.GetMessagesAsync(100).FlattenAsync(), _m => PanelLayout.ReportBody(_m)?.Footer?.Text == Admin.C_IncidentFooter);
            if (_embeds == 0)
            {
                using var guard = Restart();
                await guard.StartAsync(default);
                var another = first with { CorrelationId = Guid.NewGuid() };
                guard.Enqueue(another);
                await guard.TickAsync(default);
                var sent = Assert.Single(Open().Snapshot(), _r => _r.Item.CorrelationId == another.CorrelationId);
                await channel.DeleteMessageAsync(sent.Message!.Value);
                guard.Enqueue(another with { State = Recovery.Failed });
                int count = wire.Creates;
                await guard.TickAsync(default);
                Assert.Equal(count, wire.Creates);
                Assert.True(Assert.Single(Open().Snapshot(), _r => _r.Item.CorrelationId == another.CorrelationId).Pending);
            }
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanelWireAsync(bool _usage)
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, Codex = _usage, ImagePermission = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => new ChannelRest(wire),
            AlwaysDownloadDefaultStickers = false
        });
        await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var channel = client.GetGuild(site.Guild).GetTextChannel(_usage ? site.Codex : site.AdminChannel);
            var now = new Clock().Now;
            var state = new CodexState { Version = 1, Destination = "test", Started = now.AddDays(-2) };
            var a = state.Activity;
            a.Feed.Success = a.Forecast.Success = now;
            a.Day = CodexActivity.Today(now);
            var bot = new BotSnapshot("CPU 2%", "test", 40, true, "기록 없음")
            { Observed = now, Cpu = 2, Rss = 127, MusicReady = true, Uptime = TimeSpan.FromHours(84) };
            var cache = new TrendCache(_usage ? 15 : 5);
            var samples = new MonitorSamples();
            int renders = 0;
            using var art = new CardArt();
            async Task<Picture?> RenderAsync(DateTimeOffset _at)
            {
                var picture = await cache.ReadAsync(_at, () =>
                {
                    renders++;
                    using var canvas = new CardCanvas(art, [], default);
                    if (_usage) { return canvas.ActivityImage(samples.Read(a, _at), _at, now); }
                    var point = bot with { Observed = _at, Latency = 40 + renders };
                    return canvas.ConsoleImage([point], Build(0, point).Body!);
                }, null, default);
                return _usage ? picture : Picture.Graph(picture!.Bytes, "bot-body");
            }
            Card Build(int _n, BotSnapshot? _point = null)
            {
                a.Successes = a.Attempts = _n;
                return _usage ? CodexPanel.Build(state, new string('a', 24), now) :
                    Admin.Panel("bot", Backup.Unknown, null, null, true, _database: "정상", _watch: "정상",
                        _bot: _point ?? bot with { Recent = $"사건 {_n}회" });
            }
            Task<IUserMessage> WriteAsync(IUserMessage? _previous, Card _card, bool _can = true) =>
                ChannelMessage.WriteAsync(channel, _previous, _card, _can, new RequestOptions { RetryMode = RetryMode.AlwaysFail });
            var card = Build(0) with { Trend = await RenderAsync(now) };
            var sent = await WriteAsync(null, card);
            long bannerBytes = Picture.Banner(card.Banner!).Bytes.Length;
            static Dictionary<string, ulong> AttachmentIds(IUserMessage _message) =>
                _message.Attachments.ToDictionary(_a => _a.Filename, _a => _a.Id);
            var original = AttachmentIds(sent);
            Assert.Equal(new long[] { bannerBytes, card.Trend!.Bytes.Length }, wire.FileSizes);
            async Task<IUserMessage> EmbeddedAsync()
            {
                wire.EmbeddedOnly = true;
                var result = (IUserMessage)await channel.GetMessageAsync(sent.Id);
                wire.EmbeddedOnly = false;
                Assert.Empty(result.Attachments);
                return result;
            }
            sent = await EmbeddedAsync();
            await WriteAsync(sent, card);
            Assert.Equal(0, wire.Edits);
            for (int i = 1; i <= 100; i++)
            {
                card = Build(i) with { Trend = await RenderAsync(now.AddSeconds(i)) };
                sent = await WriteAsync(sent, card);
                await WriteAsync(sent, card);
                Assert.Equal(i, wire.Edits);
            }
            Assert.Equal(1, renders);
            Assert.Equal(2, wire.Files.Count);
            Assert.Equal(original, AttachmentIds(sent));
            var next = now.AddMinutes(_usage ? 15 : 5);
            sent = await EmbeddedAsync();
            card = card with { Trend = await RenderAsync(next) };
            await WriteAsync(sent, card);
            Assert.Equal(2, renders);
            Assert.Equal(3, wire.Files.Count);
            Assert.Equal(card.Trend!.Name, wire.Files.Last());
            Assert.Equal(card.Trend.Bytes.Length, wire.FileSizes.Last());
            Assert.Equal(2, sent.Attachments.Count);
            Assert.Equal(original[wire.Files[0]], AttachmentIds(sent)[wire.Files[0]]);
            Assert.NotEqual(original[wire.Files[1]], AttachmentIds(sent)[card.Trend.Name]);
            string failure = _usage ? "offline" : "database";
            await WriteAsync(sent, card with { Banner = failure });
            Assert.Equal(Picture.Banner(failure).Name, wire.Files[3]);
            await WriteAsync(sent, card, false);
            Assert.Single(sent.Attachments);
            Assert.Equal(card.Trend.Name, sent.Attachments.Single().Filename);
            await WriteAsync(sent, card);
            Assert.Equal(5, wire.Files.Count);
            wire.OmitTrend = true;
            var missing = (IUserMessage)await channel.GetMessageAsync(sent.Id);
            Assert.Single(missing.Attachments);
            wire.OmitTrend = false;
            await WriteAsync(missing, card);
            Assert.Equal(card.Trend.Name, wire.Files[5]);
            var moved = await WriteAsync(null, card);
            Assert.Equal(8, wire.Files.Count);
            Assert.Equal(2, wire.Creates);
            Assert.Equal(105, wire.Edits);
            Assert.Equal(new long[] { Picture.Banner(failure).Bytes.Length, bannerBytes, card.Trend.Bytes.Length, bannerBytes, card.Trend.Bytes.Length },
                wire.FileSizes.Skip(3));
            Assert.Equal(2, renders);
            Assert.NotEqual(sent.Id, moved.Id);
            wire.RejectImage = true;
            var newer = card with { Trend = await RenderAsync(next.AddMinutes(16)), Embed = Build(120).Embed };
            await WriteAsync(moved, newer);
            Assert.DoesNotContain(moved.Attachments, _a => _a.Filename == card.Trend.Name);
            Assert.DoesNotContain(PanelLayout.Images(PanelLayout.Box(moved)!), _url => _url.EndsWith(card.Trend.Name, StringComparison.Ordinal));
            var fallback = string.Join("\n", PanelLayout.Box(moved)!.Components.OfType<TextDisplayComponent>().Select(_t => _t.Content));
            Assert.Contains(newer.Embed.Fields[1].Value, fallback);
            if (_usage)
            {
                Assert.True(wire.Mentions!["users"]?.AsArray().Count is null or 0);
                Assert.Equal(moved.Id, CodexDiscord.Identify(moved, site.App, channel.Id)!.Message);
            }
            else
            {
                Assert.Contains("Gateway", fallback);
                Assert.Contains("CPU", fallback);
                Assert.Contains("RSS", fallback);
                Assert.Contains("Watch", fallback);
                wire.RejectImage = false;
                await WriteAsync(moved, newer);
                Assert.Contains(moved.Attachments, _a => _a.Filename == newer.Trend!.Name);
                foreach (var key in new[] { "backup", "bot", "manual", "update", "backup" })
                {
                    var page = key == "bot" ? card : Admin.Panel(key, Backup.Unknown, null, null, true);
                    if (key == "backup")
                    {
                        using var canvas = new CardCanvas(art, [], default);
                        page = page with { Trend = Picture.Graph(canvas.BackupImage(page.Body!), "backup-body") };
                    }
                    int before = wire.Files.Count;
                    int edits = wire.Edits;
                    await WriteAsync(moved, page);
                    await WriteAsync(moved, page);
                    var expected = new List<string> { Picture.Banner(page.Banner!).Name };
                    if (page.Trend != null) { expected.Add(page.Trend.Name); }
                    Assert.Equal(edits + 1, wire.Edits);
                    Assert.Equal(expected, wire.Files.Skip(before));
                    Assert.Equal(expected.Order(), moved.Attachments.Select(_a => _a.Filename).Order());
                    Assert.Equal(expected, PanelLayout.Images(PanelLayout.Box(moved)!).Select(_url => _url.Split('/')[^1]));
                }
                await WriteAsync(moved, card, false);
                Assert.Empty(moved.Attachments);
                Assert.NotEmpty(moved.Components);
                await WriteAsync(moved, card);
                Assert.Equal(2, moved.Attachments.Count);
                using var fixture = new Fixture();
                var log = fixture.Log;
                var journal = new IncidentStore(fixture.Root, site.App, channel.Id, fixture.Clock);
                log.Changed += journal.Record;
                var health = new Health(log, Operation.Database);
                await health.CheckAsync(_ =>
                {
                    new PanelStore(fixture.Root, channel.Id).Published("unknown", 12);
                    return Task.CompletedTask;
                }, default);
                var row = journal.Snapshot().Single();
                wire.RejectImage = false;
                await journal.DeliverAsync(row, async _entry =>
                {
                    var message = await WriteAsync(null, Admin.Error(_entry.Item, "panel:latest"));
                    Assert.Empty(message.Embeds);
                    Assert.Equal("12", wire.LastReport!["components"]![0]!["components"]![0]!["type"]!.ToString());
                    Assert.Single(PanelLayout.Images(PanelLayout.Box(message)!));
                    string trace = PanelLayout.ReportBody(message)!.Description.Split("[Source]")[1].Split("[Timeline]")[0];
                    Assert.Contains("PanelStore.Published", trace);
                    Assert.Contains("Health.CheckAsync", trace);
                    Assert.Contains("PanelStore.cs L", trace);
                    Assert.DoesNotContain("panel changed", trace);
                    Assert.DoesNotContain("미확인", trace);
                    int uploads = wire.Files.Count;
                    int edits = wire.Edits;
                    await WriteAsync(message, Admin.Error(_entry.Item, "panel:latest"));
                    Assert.Equal(edits, wire.Edits);
                    var original = Assert.Single(message.Attachments).Id;
                    await WriteAsync(message, Admin.Error(_entry.Item with { KoreanTime = now.AddSeconds(2) }, "panel:latest"));
                    Assert.Equal(original, Assert.Single(message.Attachments).Id);
                    Assert.Equal(uploads, wire.Files.Count);
                    var ok = _entry.Item with { State = Recovery.Recovered, Started = now, KoreanTime = now.AddMinutes(2) };
                    wire.RejectImage = true;
                    var plain = await WriteAsync(message, Admin.Error(ok, "panel:latest"));
                    Assert.Empty(plain.Attachments);
                    Assert.Empty(PanelLayout.Images(PanelLayout.Box(plain)!));
                    Assert.True(Admin.MatchesIncident(PanelLayout.ReportBody(plain)!, ok));
                    wire.RejectImage = false;
                    var restored = await WriteAsync(plain, Admin.Error(ok, "panel:latest"));
                    Assert.Equal(message.Id, restored.Id);
                    Assert.Equal(Picture.Banner("incident-ok").Name, Assert.Single(restored.Attachments).Filename);
                    var missing = await WriteAsync(null, Admin.Error(ok, "panel:latest") with { Banner = "missing-asset" });
                    Assert.True(Admin.MatchesIncident(PanelLayout.ReportBody(missing)!, ok));
                    var denied = await WriteAsync(null, Admin.Error(ok, "panel:latest"), false);
                    Assert.Empty(PanelLayout.Images(PanelLayout.Box(denied)!));
                    Assert.True(Admin.MatchesIncident(PanelLayout.ReportBody(denied)!, ok));
                    return message.Id;
                });
                var at = now.ToUnixTimeSeconds();
                var backup = new BackupSignal("backup_failure", "publish", at, 0, 0, 0, 1, false);
                var initialFailure = backup.Change(null)!;
                var retry = (backup with { Attempted = at + 1, Due = at + 60 }).Change(initialFailure)!;
                var verified = (backup with { Attempted = at + 60, Verified = at + 90, Point = at + 60, Success = true }).Change(retry)!;
                IUserMessage? current = null;
                foreach (var step in new[] { initialFailure, retry, verified })
                {
                    var report = Admin.Error(step, "panel:latest");
                    var updatedBackup = await WriteAsync(current, report);
                    if (current != null) { Assert.Equal(current.Id, updatedBackup.Id); }
                    Assert.True(Admin.MatchesIncident(PanelLayout.ReportBody(updatedBackup)!, initialFailure));
                    Assert.Equal(Picture.Banner(report.Banner!).Name, Assert.Single(updatedBackup.Attachments).Filename);
                    Assert.Single(PanelLayout.Images(PanelLayout.Box(updatedBackup)!));
                    current = updatedBackup;
                }
                foreach (var (action, result, stage) in new[] { ("update", "ok", "complete"), ("restart", "failed", "start"),
                    ("update", "ok_cleanup_failed", "retention"), ("update", "ok", "unchanged") })
                {
                    using var operation = new Fixture();
                    File.WriteAllText(Path.Combine(operation.Root.FullName, "operation-result.json"),
                        OperationNoticeTests.Result(operation, result, stage, action).ToJsonString());
                    int before = wire.Creates;
                    await OperationNoticeTests.Open(operation).PollAsync(async (_embed, _) =>
                    {
                        var report = OperationNotice.Message(_embed);
                        var notice = await WriteAsync(null, report);
                        Assert.Empty(notice.Embeds);
                        Assert.Equal(_embed.Description, PanelLayout.ReportBody(notice)!.Description);
                        Assert.Equal(Picture.Banner(report.Banner!).Name, Assert.Single(notice.Attachments).Filename);
                    }, default);
                    Assert.Equal(before + 1, wire.Creates);
                }
            }
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }
}

public sealed class ChannelTests(ITestOutputHelper _output)
{
    [Fact]
    public async Task BoundedRenderAndAudioMixAsync()
    {
        var now = new Clock().Now;
        var points = Enumerable.Range(0, 61).Select(_i => new BotSnapshot("sample", "test", _i == 42 ? 480 : 30 + _i % 10, true, "")
        {
            Observed = now.AddSeconds((_i - 60) * 30),
            Cpu = _i == 30 ? 93 : 2 + Math.Sin(_i),
            Rss = 124 + .2 * _i
        }).ToArray();
        var samples = new MonitorSamples();
        for (int i = 1329; i >= 0; i--) { samples.Record(now.AddSeconds(-65 * i), i is not (4 or 5 or 6)); }
        var a = new CodexActivity();
        using var art = new CardArt();
        using var process = Process.GetCurrentProcess();
        byte[] Draw(bool _usage)
        {
            using var canvas = new CardCanvas(art, [], default);
            return _usage ? canvas.ActivityImage(samples.Read(a, now), now, now) :
                canvas.ConsoleImage(points, Admin.Panel("bot", Backup.Unknown, null, null, true, _bot: points[^1]).Body!);
        }
        foreach (bool usage in new[] { false, true })
        {
            var initial = Draw(usage);
            int size = initial.Length;
            Assert.InRange(size, 1000, 500000);
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long rss = process.WorkingSet64;
            for (int i = 0; i < 40; i++) { Assert.Equal(size, Draw(usage).Length); }
            var elapsed = Stopwatch.GetElapsedTime(start);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            process.Refresh();
            _output.WriteLine($"usage={usage} bytes={size} mean={elapsed.TotalMilliseconds / 40:F2}ms " +
                $"cpu={(process.TotalProcessorTime - cpu).TotalMilliseconds / 40:F2}ms allocated={allocated / 40} rssDelta={process.WorkingSet64 - rss}");
        }
        var cache = new TrendCache(5);
        var first = await cache.ReadAsync(now, () => Draw(false), null, default);
        Assert.NotNull(first);
        Assert.Null(await cache.ReadAsync(now.AddMinutes(5), () => throw new IOException(), null, default));
        Assert.NotNull(await cache.ReadAsync(now.AddMinutes(5).AddSeconds(30), () => Draw(false), null, default));
        var mixing = new DiscordBot.Worker.MusicMix();
        var pcm = new byte[3840];
        var times = new double[5000];
        var rendering = Task.Run(() =>
        {
            for (int i = 0; i < 10; i++) { Draw(i % 2 == 0); }
        });
        for (int i = 0; i < times.Length; i++)
        {
            if (i % 100 == 0) { Assert.True(mixing.Offer(new byte[38400])); }
            long tick = Stopwatch.GetTimestamp();
            mixing.Mix(pcm, .6);
            times[i] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
        }
        await rendering;
        Array.Sort(times);
        _output.WriteLine($"mix p99={times[4950]:F4}ms max={times[^1]:F4}ms over20={times.Count(_t => _t > 20)}");
    }

    [Fact]
    public void IntervalCpuDoesNotInventDataAcrossGaps()
    {
        var now = new Clock().Now;
        var samples = new PanelSamples();
        BotSnapshot Sample(int _sec, int _cpu) => new("test", "test", 10, true, "")
        { Observed = now.AddSeconds(_sec), Cpu = 2, ProcessorTime = TimeSpan.FromSeconds(_cpu) };
        Assert.Null(samples.Read(Sample(0, 0))[^1].IntervalCpu);
        Assert.Equal(90, samples.Read(Sample(30, 27))[^1].IntervalCpu);
        Assert.Null(samples.Read(Sample(120, 28))[^1].IntervalCpu);
        Assert.Single(samples.Read(Sample(2000, 29)));
    }

    [Fact]
    public void UsageStatusFollowsEvidenceAndReceipts()
    {
        var now = new Clock().Now;
        var state = new CodexState { Version = 1, Destination = "test" };
        Card View() => CodexPanel.Build(state, new string('a', 24), now);
        Assert.Equal("delayed", View().Banner);
        var a = state.Activity;
        a.Feed.Success = a.Forecast.Success = now;
        Assert.Equal("quiet", View().Banner);
        a.Feed.Success = now.AddMinutes(-6);
        Assert.Equal("delayed", View().Banner);
        Assert.DoesNotContain("예고가 없습니다", View().Embed.Description);
        a.Feed.Consecutive = 3;
        Assert.Equal("offline", View().Banner);
        a.Feed.Failure = a.Feed.Success = now;
        a.Feed.Consecutive = 0;
        Assert.Equal("resumed", View().Banner);
        a.DeliveryBlocked = true;
        Assert.Equal("delivery", View().Banner);
        a.DeliveryBlocked = false;
        var item = new CodexCase { Current = new("sample", CodexKind.Watch, now, "", null), Keys = ["sample"] };
        state.Cases.Add(item);
        Assert.Equal("undated", View().Banner);
        item.Current = item.Current with { Deadline = now.AddHours(8) };
        item.Schedule(now);
        item.Pending = new(CodexAction.Notify, "test", true);
        Assert.Equal("watch", View().Banner);
        Assert.Contains("최초 결과 미확인", View().Embed.Description);
        item.Finish(now, 100);
        Assert.Contains("최초 발송", View().Embed.Description);
        Assert.Contains("6시간 전 예정", View().Embed.Description);
        item.MissingSince = now;
        Assert.Equal("delayed", View().Banner);
        Assert.DoesNotContain("6시간 전 예정", View().Embed.Description);
        item.Current = item.Current with { Kind = CodexKind.Observed, Deadline = null };
        Assert.Equal("observed", View().Banner);
        item.Current = item.Current with { Kind = CodexKind.Confirmed };
        Assert.Equal("confirmed", View().Banner);
    }

    [Fact]
    public void HourlyPollsAndPartialHistory()
    {
        var now = new DateTimeOffset(2027, 1, 1, 0, 1, 0, TimeSpan.FromHours(9));
        var a = new CodexActivity();
        var samples = new MonitorSamples();
        for (int i = 100000; i >= 0; i--) { samples.Record(now.AddSeconds(-65L * i), i is not (3 or 4 or 5)); }
        var hours = samples.Read(a, now);
        Assert.Equal(24, hours.Length);
        Assert.DoesNotContain(hours, _h => _h.Gap);
        Assert.Equal(3, hours[^1].Failure);
        Assert.Equal(1330, hours.Sum(_h => _h.Success + _h.Failure));
        Assert.All(hours, _h => Assert.Equal(0, _h.Targets));
        a.Posts.Add(new("post", now, now.AddHours(-2), false));
        a.Changes.AddRange([new(now, CodexKind.Watch, null, true), new(now.AddSeconds(-30), CodexKind.Boost, null, true)]);
        var partial = new MonitorSamples().Read(a, now);
        Assert.All(partial, _h => Assert.True(_h.Gap));
        Assert.Equal(2, partial[^1].Targets);
        Assert.Equal(1, partial[^3].Posts);
        Assert.All(samples.Read(a, now.AddDays(1)), _h => Assert.True(_h.Gap && _h.Success + _h.Failure + _h.Targets == 0));
    }

    [Fact]
    public void WaitingIsNotFinalAndMissingDiagnosticsAreNotGuessed()
    {
        long now = new Clock().Now.ToUnixTimeSeconds();
        var row = Backup.Read($$"""{"attempted":{{now}},"status":"waiting","phase":"publish"}""", now, now, null, false);
        var item = row.Signal!.Change(null)!;
        Assert.Equal(Recovery.Scheduled, item.State);
        Assert.Equal(0, item.Attempt);
        Assert.Contains("미확인", row.Signal.Summary);
        Assert.Contains("Worker", BackupSignal.Reason("backup_conflict_worker_state_changed"));
        Assert.DoesNotContain("Worker", BackupSignal.Reason("backup_conflict_remote_readback"));
        var snapshot = new BotSnapshot("test", "test", 40, true, "test") { Cpu = 1, Rss = 150 };
        var card = Admin.Panel("bot", row, null, null, true, _database: "정상", _watch: "정상",
            _bot: snapshot, _now: snapshot.Observed.AddSeconds(61));
        Assert.Equal("pending", card.Banner);
        Assert.DoesNotContain("공유 DB  정상", card.Embed.Fields[0].Value);
    }
}
