using System.Diagnostics;
using Discord.Audio;
using Discord.Audio.Streams;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscordBot.Worker;

internal static partial class Lab
{
    // An online copy can briefly conflict with the scheduled write on the other connection.
    internal static async Task<int> CopySnapshotAsync(Action _copy)
    {
        for (int retries = 0; ; retries++)
        {
            try { _copy(); return retries; }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 or 261 && retries < 4)
            { await Task.Delay(20 << retries); }
        }
    }

    internal static async Task<int> MusicAsync(int _rounds)
    {
        var root = new DirectoryInfo(Environment.CurrentDirectory);
        bool windowsCrash = OperatingSystem.IsWindows() && _rounds == 0 && root.LinkTarget == null &&
            root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
            root.Name.StartsWith("bot-crash8-", StringComparison.Ordinal) && !root.EnumerateFileSystemInfos().Any();
        if (!windowsCrash && (!OperatingSystem.IsLinux() || root.Parent?.FullName != "/tmp" ||
            !root.Name.StartsWith("bot-lab6.", StringComparison.Ordinal))) { return 2; }
        var file = new MusicFile(root);
        var track = new Track("https://youtu.be/aaaaaaaaaaa", "합성", 10, 1);
        var snapshot = new Playing(1, 2, 3, track, [track], "test", 1, 5, .6, Repeat.QUEUE, true, false, "재생");
        if (_rounds == 0)
        {
            file.Save(snapshot);
            file.Save(snapshot with { Revision = 2 }, () => Process.GetCurrentProcess().Kill());
            return 3;
        }
        Check(file.Restore(1, 2, _v => _v == 3, true) is { Revision: 1, Elapsed: 5 });
        Console.WriteLine("atomic kill restore ok");
        Native();
        await CheckAudioAsync(default);
        var diagnostic = new Diagnostics(NullLogger<Diagnostics>.Instance, TimeProvider.System);
        var speech = await MediaTools.RunAsync("ffmpeg", MediaTools.Sine(930, 1), 10, 300000, default);
        var music = await MediaTools.RunAsync("ffmpeg", MediaTools.Sine(440, 1), 10, 300000, default);
        File.WriteAllBytes("speech.pcm", speech);
        File.WriteAllBytes("music.pcm", music);
        using var proc = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();
        var mix = new MusicMix();
        var temp = new byte[3840];
        int sum = 0;
        double cpu = proc.TotalProcessorTime.TotalMilliseconds;
        for (int j = 0; j < 3000; j++)
        {
            if (j % 100 == 0) { Check(mix.Offer(speech)); }
            music.AsSpan(j % 50 * 3840, 3840).CopyTo(temp); mix.Mix(temp, .6); sum += temp[2];
        }
        Console.WriteLine($"mix3000 sum={sum} wall={watch.Elapsed.TotalMilliseconds:F2} cpu={proc.TotalProcessorTime.TotalMilliseconds - cpu:F2}");
        var times = new List<double>(_rounds * 500);
        int skips = 0, late = 0, failures = 0, frames = 0;
        int renderLate = 0, gcLate = 0, streak = 0, longest = 0, beyond = 0;
        int lastGc = GC.CollectionCount(0);
        double delay = 0, maxDelay = 0;
        var total = Stopwatch.StartNew();
        using var cards = new CommunityCards(TimeProvider.System);
        using var database = Database.CreateFixture(root);
        var community = new Community(database, new Settings(1, new Dictionary<long, long>(), new Dictionary<long, long> { [7] = 88 }), TimeProvider.System);
        var standings = Enumerable.Range(1, 10).Select(_i => new Standing(new Person(_i, $"합성 {_i}"), new Member(_i, 800 - _i, 90), _i)).ToArray();
        Program.ReserveAudioWorkers();
        var clock = new LabClock();
        var schedule = new LabClock { Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var scheduled = new Community(database, new Settings(1, new Dictionary<long, long>(),
            new Dictionary<long, long> { [8] = 89 }), schedule);
        int notifications = 0, backups = 0, backupRetries = 0, duringImage = 0, secondPeak = 0, secondBeyond = 0;
        double secondMax = 0;
        long allocated = GC.GetTotalAllocatedBytes();
        List<double> images = [];
        double dbPeak = 0, rankingPeak = 0, birthdayPeak = 0, copyPeak = 0;
        async Task RenderAsync(int _round)
        {
            var start = Stopwatch.GetTimestamp();
            var image = await cards.ProfileAsync("한글 검증", new(new Person(2, "시험 음악"), new Member(2, 123, 42), 1), default);
            Check(image?.Png.Length > 1024);
            images.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            Check(await community.HandleMessageAsync(7, 2, 3, _round, "가각", DateTimeOffset.UtcNow, false, default));
            Check(await database.ProbeAsync(default));
            dbPeak = Math.Max(dbPeak, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            Check((await cards.RankingAsync("합성", standings, default))?.Png.Length > 1024);
            rankingPeak = Math.Max(rankingPeak, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (_round % 6 == 1)
            {
                start = Stopwatch.GetTimestamp();
                Check((await cards.BirthdayAsync([new Person(2, "합성")], default))?.Png.Length > 1024);
                birthdayPeak = Math.Max(birthdayPeak, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                Check(TrialRun.Alerts(42, false, DateTimeOffset.UtcNow).Count() == 11);
                diagnostic.Report(new HttpRequestException("synthetic"), Operation.Audio, Guid.NewGuid());
                await scheduled.SetBirthdayAsync(1, 8, 2, (schedule.Now.Month, schedule.Now.Day), default);
                Task CelebrateAsync(long _guild, long _channel, List<long> _users, CancellationToken _ct)
                {
                    Check(_guild == 8 && _channel == 89 && _users.SequenceEqual([2L]));
                    notifications++;
                    return Task.CompletedTask;
                }
                var dispatch = scheduled.NotifyAsync(8, CelebrateAsync, default);
                using var source = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=fixture.db;Mode=ReadOnly;Pooling=False");
                using var target = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
                source.Open();
                target.Open();
                start = Stopwatch.GetTimestamp();
                backupRetries += await CopySnapshotAsync(() => source.BackupDatabase(target));
                copyPeak = Math.Max(copyPeak, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                using var check = target.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                Check(check.ExecuteScalar() is "ok");
                backups++;
                Check(await dispatch && !await scheduled.NotifyAsync(8, CelebrateAsync, default));
                schedule.Now = schedule.Now.AddDays(1);
                using var api = new FaultApi(clock);
                using var http = new HttpClient(api);
                var route = new CodexRoute(new(new Settings(42, new Dictionary<long, long>(),
                    new Dictionary<long, long>()), 12, 13), 7, 55, new(Path.Combine(root.FullName, "codex")));
                var health = new Health(diagnostic, Operation.Codex);
                foreach (string expected in new[] { "장애", "회복 확인 중 · 1/2", "정상" })
                {
                    await health.CheckAsync(new CodexMonitor(route, clock, http, api).TickAsync, default);
                    Check(health.Status == expected);
                    clock.Now = clock.Now.AddSeconds(65);
                }
                Check(api.Calls == 3);
            }
        }
        int secondFrames = 0, secondLate = 0;
        async Task OtherGuildAsync()
        {
            using var capture = new Counter();
            using var encoder = new OpusEncodeStream(capture, 96000, AudioApplication.Music, 0);
            var other = new MusicMix();
            int index = 0, consecutive = 0;
            var timer = new Stopwatch();
            await MediaTools.PumpAsync(MediaTools.Sine(660, 10), async (_pcm, _ct) =>
            {
                if (index == 0) { timer.Start(); }
                double wait = index * 20 - timer.Elapsed.TotalMilliseconds;
                if (wait >= 1) { await Task.Delay((int)wait, _ct); }
                if (index == 150) { Check(other.Offer(speech)); }
                other.Mix(_pcm, .4);
                await encoder.WriteAsync(_pcm, 0, 3840, _ct);
                double lag = timer.Elapsed.TotalMilliseconds - 20 * ++index;
                if (lag > 0) { secondLate++; }
                consecutive = lag > 0 ? consecutive + 1 : 0;
                secondPeak = Math.Max(secondPeak, consecutive);
                secondMax = Math.Max(secondMax, lag);
                if (lag > 120) { secondBeyond++; }
                secondFrames++;
            }, default);
            Check(capture.Packets == 500 && index == 500);
        }
        for (int round = 1; round <= _rounds; round++)
        {
            using var capture = new Counter();
            using var encoder = new OpusEncodeStream(capture, 96000, AudioApplication.Music, 0);
            mix = new MusicMix();
            using var cancel = new CancellationTokenSource();
            if (round % 6 == 1)
            {
                var ex = new HttpRequestException("synthetic", null, System.Net.HttpStatusCode.Forbidden);
                Check(diagnostic.Report(ex, Operation.Audio, Guid.NewGuid()).Code == "http_403"); failures++;
            }
            int i = 0;
            bool skip = round % 2 == 0;
            Task image = Task.CompletedTask;
            Task other = OtherGuildAsync();
            try
            {
                await MediaTools.PumpAsync(MediaTools.Sine(440, skip ? 20 : 10), async (_pcm, _ct) =>
                {
                    if (i == 0) { watch.Restart(); }
                    if (i == 50) { image = Task.Run(() => RenderAsync(round)); }
                    double wait = i * 20 - watch.Elapsed.TotalMilliseconds;
                    if (wait >= 1) { await Task.Delay((int)wait, _ct); }
                    long start = Stopwatch.GetTimestamp();
                    if (i % 200 == 0) { Check(mix.Offer(speech) && mix.Offer(speech)); }
                    mix.Mix(_pcm, i % 100 == 0 ? 0 : i % 100 < 50 ? .6 : .8);
                    await encoder.WriteAsync(_pcm, 0, 3840, _ct);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    times.Add(elapsed);
                    double lag = Math.Max(0, watch.Elapsed.TotalMilliseconds - 20 * (i + 1));
                    streak = lag > 0 ? streak + 1 : 0;
                    longest = Math.Max(longest, streak);
                    if (lag > 120) { beyond++; }
                    if (lag > 0)
                    {
                        late++;
                        if (!image.IsCompleted) { duringImage++; }
                        if (i is >= 50 and < 62) { renderLate++; }
                        if (GC.CollectionCount(0) != lastGc) { gcLate++; }
                        delay += lag;
                        maxDelay = Math.Max(maxDelay, lag);
                    }
                    lastGc = GC.CollectionCount(0);
                    frames++; i++;
                    if (skip && i == 500) { cancel.Cancel(); }
                }, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { skips++; }
            await Task.WhenAll(image, other);
            Check(capture.Packets == 500 && i == 500);
            file.Save(snapshot with { Revision = round + 1, Elapsed = 9 });
            if (round == 1 || round % 6 == 0 || round == _rounds)
            {
                Check(MediaTools.Processes == 0);
                proc.Refresh();
                Console.WriteLine($"peak_ms db={dbPeak:F2} copy={copyPeak:F2} profile={images.Max():F2} ranking={rankingPeak:F2} birthday={birthdayPeak:F2}");
                Console.WriteLine($"round={round} frames={frames} second={secondFrames} secondLate={secondLate} secondMax={secondMax:F2} secondStreak={secondPeak} secondOver120={secondBeyond} inRender={duringImage} notices={notifications} copies={backups} busyRetries={backupRetries} allocated={GC.GetTotalAllocatedBytes() - allocated} children={MediaTools.Processes} skips={skips} faults={failures} wall={total.Elapsed.TotalSeconds:F2} cpu={proc.TotalProcessorTime.TotalSeconds:F2} rss={proc.WorkingSet64} peak={proc.PeakWorkingSet64} handles={proc.HandleCount} fd={Directory.GetFiles("/proc/self/fd").Length} managed={GC.GetTotalMemory(false)}{GetNativeUsage()} threads={proc.Threads.Count} sockets={Directory.GetFiles("/proc/self/fd").Count(_f => new FileInfo(_f).LinkTarget?.StartsWith("socket:", StringComparison.Ordinal) == true)} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} late={late} streak={longest} over120={beyond} render={renderLate} gcLate={gcLate} maxlag={maxDelay:F2}");
            }
        }
        images.Sort();
        Console.WriteLine($"profile_ms p50={images[images.Count / 2]:F2} p95={images[images.Count * 95 / 100]:F2} n={images.Count} xp={community.GetProfile(7, 2).Xp}");
        times.Sort();
        Console.WriteLine($"late_near_render={renderLate} late_with_gc={gcLate}");
        Console.WriteLine($"frame_ms mean={times.Average():F4} p50={times[frames / 2]:F4} p95={times[frames * 95 / 100]:F4} p99={times[frames * 99 / 100]:F4} peak={times[^1]:F4} over20={times.Count(_x => _x > 20)} late_sum={delay:F3} maxlag={maxDelay:F3} drift={total.Elapsed.TotalMilliseconds - frames * 20:F2}");
        return 0;
    }
}
