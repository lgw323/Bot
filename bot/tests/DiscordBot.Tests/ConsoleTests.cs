using Discord;
using SkiaSharp;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class ConsoleTests
{
    private static string Body(Card _card) => _card.Embed.Title + _card.Embed.Description +
        string.Join("\n", _card.Embed.Fields.Select(_f => _f.Value));

    [Theory]
    [InlineData("bot")]
    [InlineData("backup")]
    public void HybridPanelsKeepFullWidthImagesAndNativeControls(string _key)
    {
        var card = Admin.Panel(_key, Backup.Unknown, null, null, true, _nonce: new string('b', 24));
        var banner = Picture.Banner(card.Banner!);
        var image = Picture.Graph([1, 2], _key + "-body");
        card = card with { Trend = image };
        var view = PanelLayout.Build(card, banner.Name, image.Name);
        var box = Assert.IsType<ContainerComponent>(Assert.Single(view.Components));
        var parts = box.Components.ToArray();
        Assert.IsType<MediaGalleryComponent>(parts[0]);
        var section = Assert.IsType<SectionComponent>(parts[1]);
        var button = Assert.IsType<ButtonComponent>(section.Accessory);
        Assert.Equal("ops:v2:refresh", button.CustomId);
        Assert.Equal("새로고침", button.Label);
        Assert.IsType<SeparatorComponent>(parts[2]);
        Assert.IsType<MediaGalleryComponent>(parts[3]);
        Assert.IsType<TextDisplayComponent>(parts[^2]);
        var menu = Assert.IsType<SelectMenuComponent>(Assert.Single(Assert.IsType<ActionRowComponent>(parts[^1]).Components));
        Assert.Equal("ops:v2:service", menu.CustomId);
        Assert.Equal(_key, PanelLayout.Selection(parts));
        Assert.Equal(_key, Assert.Single(menu.Options, _o => _o.IsDefault == true).Value);
        Assert.Equal(["attachment://" + banner.Name, "attachment://" + image.Name], PanelLayout.Images(box));
        foreach (var gallery in parts.OfType<MediaGalleryComponent>())
        {
            Assert.False(string.IsNullOrWhiteSpace(Assert.Single(gallery.Items).Description));
        }
        Assert.True(PanelLayout.Same(box, view));
        Assert.False(PanelLayout.Same(box, PanelLayout.Build(card, banner.Name, null)));
        Assert.False(PanelLayout.Same(box, PanelLayout.Build(card, image.Name, banner.Name)));
        var fallback = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(card, null, null).Components));
        Assert.Empty(PanelLayout.Images(fallback));
        Assert.Equal(ChannelMessage.Controls(parts), ChannelMessage.Controls(fallback.Components));
        var text = string.Join("\n", fallback.Components.OfType<TextDisplayComponent>().Select(_t => _t.Content));
        Assert.Contains(_key == "bot" ? "Watch" : "보존 정리", text);
        Assert.Contains("미확인", text);
    }

    [Theory]
    [InlineData(0, 0, true, false)]
    [InlineData(18000, 5, true, false)]
    [InlineData(21599, 6, true, false)]
    [InlineData(21600, 6, false, false)]
    [InlineData(89999, 25, false, false)]
    [InlineData(90000, 25, false, true)]
    [InlineData(97200, 25, false, true)]
    public void BackupGaugeAndPolicyUseVerifiedDataAge(int _seconds, int _filled, bool _deploy, bool _urgent)
    {
        var at = new Clock().Now;
        long now = at.ToUnixTimeSeconds();
        long data = now - _seconds;
        var row = Backup.Read(JsonSerializer.Serialize(new
        {
            attempted = data - 1,
            data,
            verified = Math.Min(data + 480, now),
            status = "success",
            phase = "rotation",
            daily = true
        }), now, now, now + 3600, true);
        var card = Admin.Panel("backup", row, null, null, true, _observed: at);
        Assert.Equal(_seconds, card.Body!.Age);
        Assert.Equal(_deploy, row.Deployment == "시간 조건 충족");
        Assert.Equal(_urgent, row.Goal.Contains("초과"));
        string text = Body(card);
        Assert.Contains("6시간", text);
        Assert.Contains(card.Embed.Fields, _f => _f.Name.Contains("25시간"));
        Assert.DoesNotContain("▰", text);
        if (_seconds > 90000) { Assert.Contains("27시간", text); }
        using var art = new CardArt();
        using var canvas = new CardCanvas(art, [], default);
        using var bitmap = SKBitmap.Decode(canvas.BackupImage(card.Body));
        Assert.Equal(904, bitmap.Width);
        // 25개 막대의 중심에서 빈 칸과 채운 칸을 판독한다.
        var empty = new SKColor(0x40, 0x41, 0x49);
        for (int i = 0; i < 25; i++)
        {
            Assert.Equal(i >= _filled, bitmap.GetPixel(45 + 34 * i, 195) == empty);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void MissingOrFutureRestoreNeverShowsZeroAge(int? _offset)
    {
        long now = new Clock().Now.ToUnixTimeSeconds();
        var row = Backup.Read(JsonSerializer.Serialize(new
        {
            attempted = now - 60,
            data = now + _offset,
            verified = now,
            status = "success"
        }), now, now, null, false);
        Assert.Equal("미확인", row.Point);
        Assert.Equal("미확인", row.Deployment);
        Assert.Equal("미확인", row.Goal);
        var card = Admin.Panel("backup", row, null, null, true);
        Assert.Equal(-1, card.Body!.Age);
        Assert.NotEqual("vault", card.Banner);
        Assert.DoesNotContain("0시간", Body(card));
    }

    [Fact]
    public void BackupFailureKeepsPreviousPointAndNeverAssumesRotation()
    {
        var at = new Clock().Now;
        long now = at.ToUnixTimeSeconds();
        Backup Read(string _status) => Backup.Read(JsonSerializer.Serialize(new
        {
            attempted = _status == "failed" ? now - 70 : now - 18005,
            data = now - 18000,
            verified = now - 17520,
            success = now - 17510,
            status = _status,
            phase = _status == "failed" ? "publish" : "verify",
            daily = true
        }), now, now, now + 3600, true);
        var previous = Read("success");
        var latest = Read("failed");
        Assert.Contains("보존 정리 미확인", previous.Steps);
        var card = Admin.Panel("backup", latest, null, null, true, _observed: at);
        Assert.Equal("vault-fault", card.Banner);
        Assert.Equal(18000, card.Body!.Age);
        Assert.Contains("생성 미확인", latest.Steps); // publish also covers the remote preflight.
        Assert.Contains("원격 게시 실패", latest.Steps);
        Assert.Equal(previous.Point, latest.Point);
        Assert.NotEqual(latest.Point, latest.Verified);
        Assert.NotEqual(latest.Point, latest.LastSuccess);
        string text = Body(card);
        Assert.Contains("실패", text);
        Assert.Contains("마지막 성공", text);
        Assert.Contains("04:00", text);
        Assert.Contains("04:08", text);
    }

    [Fact]
    public void ServiceChangesAreVisibleWithTheSameMeasurements()
    {
        var at = new Clock().Now;
        var bot = new BotSnapshot("", "test", 32, true, "기록 없음")
        { Observed = at, Cpu = 1.2, Rss = 86, MusicReady = true, Uptime = TimeSpan.FromHours(84) };
        Card Create(string _database, bool _restored = false) =>
            Admin.Panel("bot", Backup.Unknown, null, null, true, _database: _database, _watch: "정상",
                _bot: bot, _now: at, _restored: _restored);
        using var art = new CardArt();
        Picture Image(Card _card)
        {
            using var canvas = new CardCanvas(art, [], default);
            return Picture.Graph(canvas.ConsoleImage([bot], _card.Body!), "bot-body");
        }
        var normal = Create("정상");
        var failed = Create("장애");
        var delayed = Create("관측 지연");
        var restored = Create("정상", true);
        Assert.Equal("online", normal.Banner);
        Assert.Equal("database", failed.Banner);
        Assert.Equal("pending", delayed.Banner);
        Assert.Equal("restored", restored.Banner);
        var image = Image(normal);
        Assert.Equal(image.Name, Image(Create("정상")).Name);
        Assert.NotEqual(image.Name, Image(failed).Name);
        Assert.NotEqual(image.Name, Image(delayed).Name);
        Assert.Equal(image.Name, Image(restored).Name);
        Assert.NotEqual(image.Name, Picture.Graph(image.Bytes, "backup-body").Name);
    }

    [Fact]
    public void MenusUseOnlyObservedEvidenceAndHaveNoBotTrend()
    {
        using var f = new Fixture();
        var at = f.Clock.Now;
        long now = at.ToUnixTimeSeconds();
        var row = Backup.Read($$"""{"attempted":{{now - 100}},"data":{{now - 90}},"verified":{{now - 60}},"status":"success"}""",
            now, now, now + 3600, true);
        var live = new BotSnapshot("", "r-aaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb", 1, true, "");
        var release = new ReleaseStatus("aaaaaaaaaaaaaaaa", "r-cccccccccccccccc-bbbbbbbbbbbbbbbb", "eeeeeeeeeeee", "settled");
        Card Build(string _key, string _inbox, bool? _blocked = false) =>
            Admin.Panel(_key, row, _blocked, null, true, _bot: live, _manual: "타이머 활성", _inbox: _inbox,
                _release: release, _observed: at);
        Assert.Equal("console", Build("manual", "대기 요청 없음").Banner);
        Assert.Equal("console-check", Build("manual", "대기 요청 없음", true).Banner);
        Assert.Equal("console-check", Build("manual", "미확인").Banner);
        Assert.Equal("console-busy", Build("manual", "재시작 · 처리 중").Banner);
        Assert.Equal("console-fault", Build("manual", "재시작 · 실패").Banner);
        var backup = Build("backup", "");
        Assert.Contains("경과", Body(backup));
        Assert.Contains("원격 게시 확인", Body(backup));
        Assert.Contains("eeeeeeeeeeee", Body(Build("update", "")));
        Assert.DoesNotContain("eeeeeeeeeeee", Body(Admin.Panel("update", row, false, null, true, _release: release)));
        foreach (var key in new[] { "manual", "update", "backup" })
        {
            var card = Build(key, "미확인");
            Assert.Equal(key == "backup", card.HasTrend);
            Assert.Equal(key == "backup", card.Body != null);
            Assert.NotNull(card.Banner);
            Assert.Contains("KST", Body(card));
        }
    }

    [Fact]
    public void ReleaseHealthUsesObservedWorkerAndApprovalIndependentlyOfCandidate()
    {
        var now = DateTimeOffset.UtcNow;
        var bot = new BotSnapshot("", "r-aaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb", 44, true, "") { Observed = now, MusicReady = true };
        var release = new ReleaseStatus("aaaaaaaaaaaaaaaa", "r-cccccccccccccccc-bbbbbbbbbbbbbbbb", new string('d', 40), "settled", now);
        Card Build(BotSnapshot _live, ReleaseStatus _status) => Admin.Panel("update", Backup.Unknown, false, false,
            true, _bot: _live, _database: "정상", _now: now, _release: _status, _observed: now);
        var current = Build(bot, release);
        Assert.StartsWith("## 현재 운영판 정상", current.Embed.Description);
        Assert.Contains("후보 여부는 미확인", Body(current));
        Assert.Contains($"[현재] {bot.Version}\n[직전] {release.Previous}\n[소스] {release.Source}", Body(current));
        Assert.DoesNotContain("운영판 정상", Body(Build(bot with { MusicReady = false }, release)));
        Assert.DoesNotContain("운영판 정상", Body(Build(bot with { Observed = now.AddMinutes(-2) }, release)));
        Assert.DoesNotContain(release.Source!, Body(Build(bot, release with { Current = "cccccccccccccccc" })));
        Assert.DoesNotContain("secret", Body(Build(bot, release with { Source = "secret" })));
        Assert.Contains("배포 진행 중", Build(bot, release with { Transaction = "in_progress" }).Embed.Description);
    }

    [Theory]
    [InlineData("실행 중", "verify", "복원 검증 진행 중")]
    [InlineData("원격 게시 실패", "publish", "원격 게시 실패")]
    [InlineData("미확인", "verify", "보존 정리 미확인")]
    public void BackupDistinguishesCurrentStepsFromEarlierRestore(string _result, string _phase, string _expected)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string status = _result switch { "실행 중" => "running", "미확인" => "unknown", _ => "failed" };
        var backup = Backup.Read(JsonSerializer.Serialize(new
        {
            attempted = now - 25,
            verified = now - 18000,
            data = now - 18100,
            status,
            phase = _phase
        }), now, now, now + 1800, true);
        Assert.Equal(_result, backup.Result);
        Assert.Contains(_expected, backup.Steps);
        Assert.DoesNotContain("복원 검증 확인", backup.Steps);
        Assert.NotEqual("미확인", backup.Point);
    }

    [Theory]
    [InlineData("업데이트 · 처리 중", "처리 중")]
    [InlineData("재시작 · 완료", "실행 완료")]
    [InlineData("재시작 · 처리 대기", "요청 접수")]
    [InlineData("대기 요청 없음", "정상 대기")]
    [InlineData("미확인", "상태 확인 필요")]
    public void ManualSummaryAndControlsSurviveMissingImages(string _inbox, string _summary)
    {
        var card = Admin.Panel("manual", Backup.Unknown, false, null, true, _nonce: new string('a', 24),
            _manual: "타이머 활성", _inbox: _inbox);
        Assert.Contains(_summary, card.Embed.Description);
        var parts = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(card, null, null).Components)).Components;
        Assert.Empty(parts.OfType<MediaGalleryComponent>());
        Assert.Contains(_summary, Assert.IsType<TextDisplayComponent>(Assert.Single(Assert.Single(parts.OfType<SectionComponent>()).Components)).Content);
        Assert.Equal(["ops:v2:refresh", "ops:v2:service"], PanelLayout.Controls(parts).Select(_item => _item is ButtonComponent b ? b.CustomId : ((SelectMenuComponent)_item).CustomId));
    }

    [Fact]
    public void SingleBlockPreservesLegacyWorkAndRejectsUnrelatedCards()
    {
        using var f = new Fixture();
        var work = Guid.NewGuid();
        var item = f.Log.Report(new IOException("private"), Operation.Watch, Guid.NewGuid()) with
        { WorkId = Guid.NewGuid(), CycleId = Guid.NewGuid() };
        string ids = $"Correlation ID\n`{item.CorrelationId:N}`\nWork ID · 시도 순\n`{work:N}`\n재생 주기 ID\n`{item.CycleId:N}`";
        var old = new EmbedBuilder().WithFooter(Admin.C_IncidentFooter).AddField("식별자", ids).Build();
        Assert.True(Admin.MatchesIncident(old, item));
        var card = Admin.Error(item, "latest", [], old).Embed;
        Assert.Empty(card.Fields);
        Assert.True(Admin.MatchesIncident(card, item));
        Assert.False(Admin.MatchesIncident(card, item with { CycleId = Guid.NewGuid() }));
        Assert.False(Admin.MatchesIncident(card, item with { CorrelationId = Guid.NewGuid() }));
        Assert.False(Admin.MatchesIncident(card.ToEmbedBuilder().WithFooter("other").Build(), item));
        Assert.False(Admin.MatchesIncident(card.ToEmbedBuilder().WithDescription(card.Description + "extra").Build(), item));
        Assert.Equal(6, card.Description.Count(_c => _c == '`'));
        Assert.Contains(work.ToString("N"), card.Description);
        Assert.DoesNotContain("private", card.Description);
        Assert.Contains(item.WorkId.Value.ToString("N"), Admin.Error(item, "latest", [], card).Embed.Description);
    }

    [Fact]
    public void LongDiagnosticKeepsLocationsAndIdsInOneClosedBlock()
    {
        var location = new Location("bot/" + new string('F', 96) + ".cs", int.MaxValue, new string('M', 128), new string('C', 128));
        var ids = Enumerable.Range(0, 64).Select(_i => Guid.NewGuid()).ToArray();
        var item = new Incident(Operation.Audio, "voice_lost", Guid.NewGuid(), 3, 3, Recovery.Failed,
            DateTimeOffset.UtcNow, location, Enumerable.Repeat(new Cause("InvalidOperationException", location), 3).ToList(),
            ids[^1], Guid.NewGuid());
        var prior = Admin.Error(item with { Causes = [], Handler = null }, "latest").Embed;
        string description = prior.Description.Replace(ids[^1].ToString("N"), string.Join("\n", ids.Select(_id => _id.ToString("N"))));
        var old = prior.ToEmbedBuilder().WithDescription(description).Build();
        var trail = Enumerable.Range(1, 4).Select(_i => item with
        { Code = _i % 2 == 0 ? "voice_lost_resumed" : "voice_write_timeout", KoreanTime = item.KoreanTime.AddSeconds(-_i) }).ToArray();
        trail[^1] = trail[^1] with
        {
            State = Recovery.First,
            Causes = [new("gw_Disconnected_4021_1_3_0_17_21_30_30_1_1_2_0_running", null),
                new("rtp_18_56_20_21_24_34_0_1", null)]
        };
        item = item with { Started = trail[^1].KoreanTime, Audio = new("voice_lost", 4006, ids[0], "voice_lost", 4021, ids[^1], 2, 1, true) };
        var card = Admin.Error(item, "latest", trail, old);
        var next = card.Embed;
        var box = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(card, Picture.Banner(card.Banner!).Name, null).Components));
        Assert.InRange(box.Components.OfType<TextDisplayComponent>().Sum(_t => _t.Content.Length), 1, 4000);
        Assert.Contains("생략", next.Description);
        Assert.Contains("처리 ", next.Description);
        Assert.Contains("발생 " + location.Class, next.Description);
        Assert.All(ids, _id => Assert.Contains(_id.ToString("N"), next.Description));
        Assert.True(Admin.MatchesIncident(next, item));
    }

    [Fact]
    public async Task RateLimitIsNotAnUnknownSendAndImageFailureLeavesTextAsync()
    {
        using var f = new Fixture();
        var store = new IncidentStore(f.Root, 1, 2, f.Clock);
        var item = f.Log.Report(new IOException(), Operation.Database, Guid.NewGuid());
        store.Record(item);
        await Assert.ThrowsAsync<Discord.Net.RateLimitedException>(() => store.DeliverAsync(store.Snapshot().Single(),
            _ => throw new Discord.Net.RateLimitedException(null!)));
        var row = store.Snapshot().Single();
        Assert.False(row.Searching);
        Assert.True(row.Retry > f.Clock.Now);
        f.Clock.Advance(31);
        await store.DeliverAsync(row, _ => Task.FromResult<ulong?>(90));
        Assert.Equal(90UL, store.Snapshot().Single().Message);
        var panels = new PanelStore(f.Root, 2);
        var active = panels.Published(panels.Claim().Nonce, 100);
        var claim = panels.Rotate(active);
        panels.Rejected(claim, active);
        Assert.Equal(active, panels.Read());
        Assert.Throws<InvalidOperationException>(() => panels.Rejected(claim, active));
        Assert.Null(await PanelSamples.RenderAsync(() => throw new InvalidDataException("private"), f.Log, default));
        var card = Admin.Panel("bot", Backup.Unknown, null, null, false, _bot: BotSnapshot.Capture(-1, false, item));
        Assert.Contains("연결 미확인", Body(card));
        Assert.NotNull(card.Components);
        Assert.Null(card.Embed.Image);
    }

    [Fact]
    public void BoundedSamplesDoNotConnectMissingOrOldMeasurements()
    {
        var samples = new PanelSamples();
        var clock = new Clock();
        BotSnapshot Push(double? _cpu) => new("시험", "시험", -1, false, "기록 없음") { Observed = clock.Now, Cpu = _cpu };
        string State(BotSnapshot[] _points) => PanelSamples.Condition(_points, _b => _b.Cpu, clock.Now);
        Assert.Equal("표본 부족", State(samples.Read(Push(0))));
        Assert.Single(samples.Read(Push(3)));
        clock.Advance(30);
        var points = samples.Read(Push(null));
        Assert.Equal("수집 실패", State(points));
        clock.Advance(61);
        Assert.Equal("오래된 표본", State(points));
        Assert.Equal("표본 부족", State(samples.Read(Push(1))));
        clock.Advance(90);
        Assert.Equal("관측 공백", State(samples.Read(Push(1))));
        for (int i = 0; i < 200; i++)
        {
            clock.Advance(30);
            points = samples.Read(Push(i));
        }
        Assert.Equal(61, points.Length);
        Assert.Equal("", State(points));
        using var art = new CardArt();
        using var canvas = new CardCanvas(art, [], default);
        var card = Admin.Panel("bot", Backup.Unknown, null, null, true, _bot: points[^1]);
        var bytes = canvas.ConsoleImage(points, card.Body!);
        Assert.InRange(bytes.Length, 1000, 500000);
    }

    [Fact]
    public async Task ProjectedWorkerConflictReachesIncidentAsync()
    {
        using var f = new Fixture();
        var now = DateTimeOffset.UtcNow;
        f.Clock.Now = now;
        string source = Environment.GetEnvironmentVariable("BOT_REFERENCE_SRC")!;
        var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("BOT_PYTHON")!)
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            ArgumentList = { "-IB", Path.Combine(source, "..", "bot", "project_status.py"), f.Root.FullName }
        };
        var sample = new
        {
            version = 2,
            time = now,
            backups = new
            {
                discordbot = new
                {
                    status = "waiting",
                    attempted = now,
                    attempt = 1,
                    reason = "ConflictError/worker_state_changed",
                    phase = "snapshot",
                    due = now.AddMinutes(15),
                    daily = true
                }
            }
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(sample));
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, process.ExitCode);
        var result = StatusCollector.FromFile(f.Clock, new FileInfo(Path.Combine(f.Root.FullName, "bot-status.json"))).Read();
        var item = result.Backup.Signal!.Change(null)!;
        Assert.Equal(2, item.Attempt);
        Assert.Equal(Recovery.Scheduled, item.State);
        string card = Body(Admin.Error(item, "latest"));
        Assert.Contains("스냅샷 중 Worker 상태 변경", card);
        Assert.Contains("원격 게시 미실행", card);
    }

    [Fact]
    public async Task BackupConflictWaitsForNewVerifiedEvidenceAsync()
    {
        using var f = new Fixture();
        IncidentStore Open() => new(f.Root, 11, 22, f.Clock);
        var store = Open();
        long start = f.Clock.Now.ToUnixTimeSeconds();
        BackupSignal Sample(string _state, long _verified, string _reason = "ConflictError/remote_readback")
        {
            long now = f.Clock.Now.ToUnixTimeSeconds();
            string json = JsonSerializer.Serialize(new
            {
                status = _state,
                attempted = now - 2,
                attempt = 1,
                reason = _reason,
                phase = "publish",
                data = _verified - 15,
                verified = _verified,
                daily = true,
                due = now + 90
            });
            return Backup.Read(json, now, now, null, false).Signal!;
        }
        var failure = Sample("failed", start - 100);
        var first = failure.Change(null)!;
        Assert.Contains("원격 기준 변경", Body(Admin.Error(first, "latest")));
        Assert.Null(failure.Change(first));
        Assert.Null(Sample("success", start - 100));
        store.Record(first);
        await store.DeliverAsync(store.Snapshot().Single(), _ => Task.FromResult<ulong?>(333));
        f.Clock.Advance(30);
        var retry = Sample("waiting", start - 100).Change(first)!;
        store.Record(retry);
        Assert.Equal(Recovery.Scheduled, retry.State);
        Assert.NotNull(retry.Next);
        f.Clock.Advance(30);
        var last = Sample("failed", start - 100).Change(retry)!;
        store.Record(last);
        Assert.Equal(Recovery.Failed, last.State);
        Assert.DoesNotContain("private", Sample("failed", start - 100, "@everyone/private").Summary);
        f.Clock.Advance(120);
        var success = Sample("success", start + 180);
        store = Open();
        store.Record(success.Change(store.Snapshot().Single().Item)!);
        var row = Open().Snapshot().Single();
        Assert.Equal(333UL, row.Message);
        Assert.Equal(first.KoreanTime, row.Item.Started);
        Assert.Equal(Recovery.Recovered, row.Item.State);
        Assert.Contains("원격 게시 확인", Body(Admin.Error(row.Item, "latest")));
        Assert.Null(success.Change(row.Item));
    }

    [Fact]
    public void SeparateCyclesAndBoundDiagnosticsWithoutDroppingIdentifiers()
    {
        using var f = new Fixture();
        var store = new IncidentStore(f.Root, 1, 2, f.Clock);
        var first = f.Log.Report(new MediaFailure("unavailable_reported", new IOException("@everyone https://private/")),
            Operation.Audio, Guid.NewGuid(), Recovery.First, 1, 3, Guid.NewGuid(), Guid.NewGuid());
        var next = first with { CorrelationId = Guid.NewGuid(), CycleId = Guid.NewGuid() };
        store.Record(first);
        store.Record(next);
        store.Record(first with { CycleId = next.CycleId, State = Recovery.Recovered });
        var site = new Location("bot/MusicPlayer.cs", 45, new string('A', 128), new string('B', 128));
        for (int i = 0; i < 14; i++)
        {
            f.Clock.Advance(1);
            store.Record(first with
            {
                State = i == 13 ? Recovery.Failed : i % 2 == 0 ? Recovery.Scheduled : Recovery.Retrying,
                KoreanTime = f.Clock.Now,
                Attempt = i == 13 ? 3 : 2,
                Handler = site,
                WorkId = Guid.NewGuid(),
                Causes = Enumerable.Repeat(new Cause("InvalidOperationException", site), 3).ToList()
            });
        }
        store.Record(next with { State = Recovery.Recovered });
        var row = store.Snapshot().Single(_r => _r.Item.CorrelationId == first.CorrelationId);
        var card = Admin.Error(row.Item, "latest", row.Trail);
        Assert.Equal(Recovery.Failed, row.Item.State);
        Assert.Contains("3회 소진", card.Embed.Title);
        string text = Body(card);
        Assert.Contains("생략", text);
        var restarted = Admin.Error(row.Item, "latest", [], card.Embed);
        Assert.Contains(first.WorkId!.Value.ToString("N"), Body(restarted));
        Assert.Contains(first.WorkId!.Value.ToString("N"), text);
        Assert.Contains(row.Item.WorkId!.Value.ToString("N"), text);
        Assert.Contains(first.CycleId!.Value.ToString("N"), text);
        Assert.DoesNotContain(next.CorrelationId.ToString("N"), text);
        Assert.DoesNotContain("private", text);
        Assert.True(card.Embed.Length <= 6000);
        Assert.InRange(card.Embed.Description.Length, 1, 4096);
        Assert.EndsWith("\n```", card.Embed.Description);
        Assert.True(Admin.MatchesIncident(card.Embed, row.Item));
        Assert.All(card.Embed.Fields, _f => Assert.InRange(_f.Value.Length, 1, 1024));
        Assert.DoesNotContain(card.Components!.Components.OfType<ActionRowComponent>().SelectMany(_a => _a.Components)
            .OfType<ButtonComponent>(), _b => _b.CustomId.StartsWith("detail:", StringComparison.Ordinal));
        var invalid = first with
        {
            Code = "secret",
            Handler = new("C:/private/foo.cs", 3, "secret", "secret"),
            Causes = [new("gw_private_4021_1_1_1_1_1_unknown", null), new("secret", null)]
        };
        string safe = Body(Admin.Error(invalid, "latest"));
        Assert.DoesNotContain("secret", safe);
        Assert.DoesNotContain("private", safe);
    }

    internal static async Task<IncidentStore.Row> PlaybackAsync(string _scenario, DateTimeOffset? _at = null)
    {
        using var fixture = new Fixture();
        if (_at.HasValue) { fixture.Clock.Now = _at.Value; }
        using var cache = new MediaCache(fixture.Root);
        var log = fixture.Log;
        var journal = new IncidentStore(fixture.Root, 1, 2, fixture.Clock);
        var recovery = new VoiceRecovery(fixture.Clock);
        var ready = new TaskCompletionSource<IncidentStore.Row>(TaskCreationOptions.RunContinuationsAsynchronously);
        log.Changed += _item =>
        {
            journal.Record(_item);
            if (_item.State == Recovery.Failed || _item.Code.EndsWith("_resumed", StringComparison.Ordinal))
            { ready.TrySetResult(journal.Snapshot().Single()); }
        };
        async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            if (_scenario == "cache")
            {
                await cache.UseAsync("fixture", _ => Task.FromResult(Array.Empty<byte>()), (_, _) => Task.CompletedTask, _ct);
                return;
            }
            if (_scenario == "source") { throw new MediaFailure("unavailable_reported"); }
            Assert.True(recovery.Admit());
            if (_state.Attempt == 1)
            {
                recovery.Lost();
                throw new VoiceFault("voice_lost", "gw_Disconnected_4006_1_0_0_0_0", "rtp_0_0_0_0_0_0_0_0") { Close = 4006 };
            }
            recovery.Connected();
            await _send(new byte[3840], _ct);
            await Task.Delay(-1, _ct);
        }
        var saved = MusicTests.S_Empty with { Voice = 11, Current = MusicTests.S_Song, Session = "test" };
        await using var player = new MusicPlayer(saved, new(fixture.Db), log, (_, _, _, _) => throw new InvalidOperationException(),
            PlayAsync, (_, _) => Task.CompletedTask, (_wait, _) =>
            {
                fixture.Clock.Advance((int)_wait.TotalSeconds);
                return Task.CompletedTask;
            }, _recovery: recovery);
        return await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PlaybackEvidenceMatchesCurrentAttemptAsync()
    {
        var row = await PlaybackAsync("resume");
        Assert.True(row.Item.Audio!.Sent);
        Assert.Equal(1, row.Item.Audio.Successes);
        var card = Admin.Error(row.Item, "latest", row.Trail);
        string current = Body(card);
        Assert.Contains("현재 시도 2회차 · 첫 로컬 RTP 확인", current);
        Assert.Contains("종료 4006", current.Split("[최초 실패 당시]")[1].Split("[최근 실패 당시]")[0]);
        Assert.Contains("자동 재접속 1회 · 성공 1회", current);
        Assert.DoesNotContain("현재 시도 첫 RTP 미확인", current);
        var mixed = row.Item with { Audio = row.Item.Audio with { Sent = false, Successes = 0 } };
        var text = Body(Admin.Error(mixed, "latest"));
        Assert.Contains("현재 시도 2회차 · 첫 로컬 RTP 확인", text);
        Assert.Contains("자동 재접속 1회 · 성공 기록 없음", text);
        Assert.DoesNotContain("연결 성공 0회", text);
        var source = await PlaybackAsync("source");
        var failure = Body(Admin.Error(source.Item, "latest", source.Trail));
        Assert.Contains("음원 확보 실패", failure);
        Assert.Contains("MediaFailure · 발생 미확인", failure);
        Assert.DoesNotContain("VoiceFault", failure);
        var cache = await PlaybackAsync("cache");
        var trace = Body(Admin.Error(cache.Item, "latest", cache.Trail));
        Assert.Contains("캐시 허용 범위", trace);
        Assert.Contains("MediaCache.PinAsync", trace);
        Assert.Contains("MusicPlayer.CycleAsync", trace);
        Assert.Contains("MediaTools.cs L", trace);
        Assert.Contains("MusicPlayer.cs L", trace);
    }

    [Theory]
    [InlineData("voice_connect", "음성 연결")]
    [InlineData("voice_write", "음성 송출")]
    [InlineData("voice_dave_loop", "DAVE")]
    [InlineData("ffmpeg_exit", "FFmpeg")]
    public void FailureStageUsesReportedCode(string _code, string _stage)
    {
        using var f = new Fixture();
        Exception error = _code == "ffmpeg_exit" ? new ToolFailure(false, "ffmpeg") :
            new VoiceFault(_code, "gw_Disconnected_0_1_0_0_0_0", "rtp_0_0_0_0_0_0_0_0", new IOException("private"));
        var item = f.Log.Report(error, Operation.Audio, Guid.NewGuid(), _cycle: Guid.NewGuid());
        var card = Admin.Error(item, "latest");
        Assert.Contains(_stage, card.Embed.Title);
        Assert.Contains(_code == "ffmpeg_exit" ? "ToolFailure" : "VoiceFault", Body(card));
        if (error is VoiceFault) { Assert.Contains("IOException", Body(card)); }
        Assert.DoesNotContain("private", Body(card));
    }

    [Fact]
    public void VoiceStagesSeparateCurrentAttemptFromFirstMeasurements()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid();
        var fault = new VoiceFault("voice_rate_limited", "gw_Disconnected_4021_1_3_0_17_21_30_30_1_1_2_0", "rtp_18_56_20_21_24_34_0_1")
        { Decoder = "running" };
        var blocked = f.Log.Report(fault, Operation.Audio, Guid.NewGuid(), Recovery.Failed, 1, 3, id, Guid.NewGuid(),
            new("voice_rate_limited", 4021, id, "voice_rate_limited", 4021, id, 0, 0, true));
        var text = Body(Admin.Error(blocked, "latest"));
        foreach (var key in new[] { "4021", "차단", "DAVE", "RTP", "FFmpeg", "청취 미확인" }) { Assert.Contains(key, text); }
        var resumed = blocked with
        {
            State = Recovery.Retrying,
            Code = "voice_lost_resumed",
            Attempt = 2,
            Audio = blocked.Audio! with { Halt = false, Attempts = 1, Successes = 1, Sent = true }
        };
        Assert.Contains("첫 로컬 RTP", Body(Admin.Error(resumed, "latest")));
        Assert.Contains("30초 지속", Body(Admin.Error(resumed with { Code = "voice_lost_stable", State = Recovery.Recovered }, "latest")));
        Assert.Contains("사용자 취소", Body(Admin.Error(resumed with { State = Recovery.Cancelled, Audio = resumed.Audio! with { User = true } }, "latest")));
    }
}
