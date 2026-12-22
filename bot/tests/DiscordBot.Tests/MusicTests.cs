using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit.Abstractions;
using Mix = DiscordBot.Worker.MusicMix;

namespace DiscordBot.Tests;

public sealed class MusicTests(ITestOutputHelper _out)
{
    internal static readonly Track S_Song = new("https://youtu.be/aaaaaaaaaaa", "calm jazz night", 120, 1, "A");
    internal static readonly Playing S_Empty = new(7, 99, null, null, [], null, 0, 0, .5, Repeat.NONE, false, false, "대기");
    private static Task<Track[]> Find(string _q, long _u, int _max, CancellationToken _ct) => Task.FromResult(new[] { S_Song });
    private static Task Write(byte[] _data, CancellationToken _ct) => Task.CompletedTask;
    private static Task<bool> AddAsync(MusicPlayer _player, ulong _id = 1) => _player.RequestAsync(_id, 1, () => 11, _ => Task.FromResult(new[] { S_Song }), default);
    private static async Task UntilAsync(Func<bool> _condition)
    {
        using var timeout = new CancellationTokenSource(5000);
        while (!_condition()) { await Task.Delay(5, timeout.Token); }
    }

    [Theory]
    [InlineData(" <https://youtu.be/abcdefghijk> ", true)]
    [InlineData("https://music.youtube.com/playlist?list=abc", true)]
    [InlineData("https://youtube.com/watch?v=abc 설명", false)]
    [InlineData("https://youtube.com/watch?v=ahttps://youtu.be/b", false)]
    [InlineData("https://youtube.com.evil.org/x", false)]
    [InlineData("https://x@youtube.com/watch", false)]
    [InlineData("file:///data", false)]
    public void LinkRules(string _input, bool _valid)
    {
        Assert.Equal(_valid, Track.Link(_input) != null);
        Assert.Null(Track.Link(_input, true)); Assert.Null(Track.Link(_input, false, true));
    }

    [Fact]
    public void PythonContract()
    {
        using var f = new Fixture();
        var file = new MusicFile(f.Root);
        var current = S_Empty with { Voice = 11, Current = S_Song, Elapsed = 7, Session = "test", Revision = 10, Paused = true };
        file.Save(current);
        Assert.Throws<IOException>(() => file.Save(current with { Revision = 11 }, () => throw new IOException()));
        Assert.Null(file.Restore(7, 99, _ => true, false));
        Assert.Throws<InvalidDataException>(() => file.Restore(7, 99, _ => false, true));
        Assert.Equal(7, file.Restore(7, 99, _v => _v == 11, true)!.Elapsed);
        string data = """
            {"url":"https://youtu.be/bbbbbbbbbbb","title":"jazz track","duration":120,"uploader":"B"}
            {"url":"bad","title":"missing"}
            {"url":"https://youtu.be/ccccccccccc","title":"calm song","duration":130,"uploader":"C"}
            """;
        File.WriteAllText(Path.Combine(f.Root.FullName, "rows"), data);
        InteropTests.Run(f.FileName, "music7");
        var next = file.Restore(7, 99, _ => true, true)!;
        Assert.True(next.Auto && !next.Paused);
        Assert.Equal(Repeat.QUEUE, next.Loop); Assert.Equal(8, next.Elapsed); Assert.Equal("second", next.Session);
        var items = MediaTools.Parse(data, 1, 3);
        Assert.Equal(items, next.Queue);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(f.Root.FullName, "metadata")));
        var expected = doc.RootElement;
        Assert.Equal(expected[0].Deserialize<string[]>(), items.Select(_t => _t.Url));
        Assert.Equal(expected[1].Deserialize<string[]>(), Suggest.Queries(S_Song));
        Assert.Equal(expected[2].GetString(), Suggest.Choose(S_Song, items, [], [])!.Url);
        Assert.Null(Suggest.Choose(S_Song, [S_Song, items[0] with { Duration = 90 }, items[1] with { Duration = 600 }], [], []));
        Assert.Throws<InvalidDataException>(() => file.Save(current));
        File.WriteAllText(Path.Combine(f.Root.FullName, "music_state.json"), "{");
        Assert.ThrowsAny<JsonException>(() => file.Restore(7, 99, _ => true, true));
        Assert.ThrowsAny<JsonException>(() => file.Save(current));
    }

    [Fact]
    public async Task ShelfRollbackAsync()
    {
        using var f = new Fixture();
        var shelf = new MusicShelf(f.Db); await shelf.EnableAsync(default);
        Assert.True(await shelf.SaveAsync(1, S_Song, default));
        Assert.False(await shelf.SaveAsync(1, S_Song, default));
        var old = shelf.List(1);
        var second = S_Song with { Url = "https://youtu.be/bbbbbbbbbbb" };
        Assert.True(await shelf.SaveAsync(1, second, default));
        Assert.Empty(shelf.List(2)); Assert.Equal(second.Url, shelf.List(1)[0].Url);
        Assert.False(await shelf.DeleteAsync(1, old, [0], default));
        Assert.True(await shelf.DeleteAsync(1, shelf.List(1), [0], default));
        await shelf.RollbackAsync(default);
        using var back = Database.OpenReadOnly(f.FileName);
        Assert.Equal(old, new Library(back).GetFavorites(1));
    }

    [Fact]
    public async Task RetryAndCountAsync()
    {
        using var f = new Fixture(); var library = new Library(f.Db);
        var log = f.Log; List<Incident> incidents = []; log.Changed += incidents.Add;
        List<double> waits = [];
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _frame, CancellationToken _ct)
        {
            if (_s.Attempt == 1) { throw new HttpRequestException("secret", null, HttpStatusCode.Forbidden); }
            Assert.Empty(library.GetPlayCounts(7));
            if (_s.Attempt == 2) { throw new ToolFailure(true); }
            await _frame(new byte[3840], _ct);
        }
        await using var player = new MusicPlayer(S_Empty, library, log, Find, PlayAsync, Write, (_time, _) => { waits.Add(_time.TotalSeconds); return Task.CompletedTask; });
        Assert.True(await AddAsync(player));
        await UntilAsync(() => player.State is { Current: null, Queue.Length: 0 });
        Assert.Equal([3d, 8d], waits); Assert.Equal(1, library.GetPlayCounts(7).Single().Count);
        Assert.Single(incidents.Select(_i => _i.CycleId).Distinct());
        Assert.Equal(3, incidents.Select(_i => _i.WorkId).Distinct().Count());
        Assert.Equal("http_403", incidents[0].Code);
        Assert.Contains(incidents, _i => _i.Code == "tool_text_403_unconfirmed");
        Assert.Equal(Recovery.Recovered, incidents[^1].State);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(incidents));
    }

    [Theory]
    [InlineData("ERROR: [youtube] id: Private video. Sign in", "private_reported")]
    [InlineData("ERROR: Video unavailable. This video has been removed", "removed_reported")]
    [InlineData("ERROR: Video unavailable", "unavailable_reported")]
    [InlineData("ERROR: Sign in to confirm your age", "login_reported")]
    [InlineData("ERROR: Not available in your country", "restricted_reported")]
    [InlineData("ERROR: HTTP Error 503", "provider_temporary")]
    [InlineData("WARNING: Private video\nERROR: extractor failed", null)]
    public void ProviderEvidence(string _text, string? _expected) => Assert.Equal(_expected, MediaFailure.ProviderCode(_text));

    [Theory]
    [InlineData("private_reported", 1)]
    [InlineData("removed_reported", 1)]
    [InlineData("unavailable_reported", 3)]
    public async Task FailureSurvivesNextStartAsync(string _code, int _attempts)
    {
        using var f = new Fixture();
        var log = f.Log;
        List<Incident> incidents = [];
        log.Changed += incidents.Add;
        var next = S_Song with { Url = "https://youtu.be/bbbbbbbbbbb" };
        await using var player = new MusicPlayer(S_Empty, new(f.Db), log, Find, async (_s, _send, _ct) =>
        {
            if (_s.Current == S_Song) { throw new MediaFailure(_code); }
            await _send(new byte[3840], _ct);
            await Task.Delay(Timeout.Infinite, _ct);
        }, Write, (_, _) => Task.CompletedTask);
        Assert.True(await player.RequestAsync(1, 1, () => 11, _ => Task.FromResult(new[] { S_Song, next }), default));
        await UntilAsync(() => player.State.Status == "재생 중");
        Assert.Equal(next, player.State.Current);
        Assert.Contains(MediaFailure.Reason(_code)!, MusicUi.Panel(player.State, []).Body);
        var last = incidents[^1];
        Assert.Equal(_attempts, last.Attempt);
        Assert.Equal(Recovery.Failed, last.State);
        Assert.Equal("음원 확보", Admin.Caption(last));
        Assert.NotNull(last.WorkId);
        Assert.NotNull(last.CycleId);
        Assert.Null(last.Audio);
        var store = new IncidentStore(f.Root, 1, 2, f.Clock);
        store.Record(last);
        Assert.Equal(_code, Assert.Single(new IncidentStore(f.Root, 1, 2, f.Clock).Snapshot()).Item.Code);
    }

    [Fact]
    public async Task FailureThenNextAsync()
    {
        using var f = new Fixture(); var library = new Library(f.Db);
        var log = f.Log; List<Incident> incidents = []; log.Changed += incidents.Add;
        await using var player = new MusicPlayer(S_Empty, library, log, Find,
            (_s, _send, _ct) => _s.Current == S_Song ? throw new TimeoutException() : _send(new byte[3840], _ct), Write, (_, _) => Task.CompletedTask);
        Assert.True(await player.RequestAsync(1, 1, () => 11, _ => Task.FromResult(new[] { S_Song, S_Song with { Title = "다음" } }), default));
        await UntilAsync(() => player.State is { Current: null, Queue.Length: 0 });
        Assert.Equal("다음", library.GetPlayCounts(7).Single().Song.Title);
        Assert.Equal(Recovery.Failed, incidents[^1].State);
        Assert.DoesNotContain(incidents, _i => _i.State == Recovery.Recovered);
    }

    [Fact]
    public async Task StaleAndConcurrentAsync()
    {
        using var f = new Fixture(); var lib = new Library(f.Db);
        Func<byte[], CancellationToken, Task>? stale = null;
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            stale ??= _send;
            await _send(new byte[3840], _ct);
            await Task.Delay(Timeout.Infinite, _ct);
        }
        await using var player = new MusicPlayer(S_Empty, lib, f.Log, Find, PlayAsync, Write);
        Assert.Single(await player.SearchAsync("calm", 1, default)); Assert.Null(player.State.Voice);
        Assert.True(await AddAsync(player));
        await UntilAsync(() => lib.GetPlayCounts(7).Count > 0);
        Assert.False(await AddAsync(player));
        Assert.False(await player.RequestAsync(20, 1, () => 12, _ => Task.FromResult(new[] { S_Song }), default));
        var old = player.State;
        Assert.False(player.Control(old.Revision, () => false, "skip"));
        Assert.True(player.Control(old.Revision, () => true, "pause"));
        Assert.False(player.Control(old.Revision, () => true, "skip"));
        Assert.True(player.Control(player.State.Revision, () => true, "pause"));
        Assert.All(await Task.WhenAll(Enumerable.Range(2, 6).Select(_i => AddAsync(player, (ulong)_i))), Assert.True);
        Assert.True(player.Control(player.State.Revision, () => true, "remove", _indices: [0, 1]));
        Assert.True(player.Control(player.State.Revision, () => true, "skip"));
        await UntilAsync(() => player.State.Status == "재생 중" && player.State.Session != old.Session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale!(new byte[3840], default));
        Assert.Equal(3, player.State.Queue.Length);
        Assert.True(player.Control(player.State.Revision, () => true, "leave"));
        Assert.Null(player.State.Voice); Assert.Empty(player.State.Queue);
    }

    [Fact]
    public async Task CancelRetryAsync()
    {
        using var f = new Fixture(); var log = f.Log;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.Changed += _e => { if (_e.State == Recovery.Cancelled) { cancelled.TrySetResult(); } };
        await using var player = new MusicPlayer(S_Empty, new(f.Db), log, Find, (_, _, _) => throw new HttpRequestException(), Write);
        await AddAsync(player);
        await UntilAsync(() => player.State.Status.StartsWith("3초 후 재시도", StringComparison.Ordinal));
        Assert.True(player.Control(player.State.Revision, () => true, "skip"));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(player.Announce(null, new byte[4]));
    }

    [Fact]
    public async Task CacheAndCancellationAsync()
    {
        using var f = new Fixture(); using var cache = new MediaCache(f.Root); int calls = 0;
        Task<byte[]> Make(CancellationToken _ct) { calls++; return Task.FromResult(new byte[] { 1 }); }
        Task UseAsync() => cache.UseAsync("test", Make, (_file, _) => { Assert.Equal(1, new FileInfo(_file).Length); return Task.CompletedTask; }, default);
        await Task.WhenAll(UseAsync(), UseAsync()); Assert.Equal(1, calls);
        var dir = f.Root.GetDirectories("media7").Single();
        File.SetLastWriteTimeUtc(dir.GetFiles("*.media").Single().FullName, DateTime.UtcNow.AddDays(-2));
        await UseAsync(); Assert.Equal(2, calls);
        await Assert.ThrowsAsync<ToolFailure>(() => cache.UseAsync("test", Make, (_, _) => throw new ToolFailure(), default));
        await UseAsync(); Assert.Equal(3, calls);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaTools.PumpAsync(MediaTools.Sine(440, 30), (_, _) => { stop.Cancel(); return Task.CompletedTask; }, stop.Token));
        await Assert.ThrowsAsync<MediaFailure>(() => MediaTools.RunAsync("ffmpeg", MediaTools.Sine(100, 2), 5, 16, default));
        Assert.Empty(dir.GetFiles("*.part"));
    }
    [Fact]
    public void MixerOutput()
    {
        using var f = new Fixture();
        InteropTests.Run(f.FileName, "pcm");
        byte[] Load(string _name) => File.ReadAllBytes(Path.Combine(f.Root.FullName, _name + ".pcm"));
        var raw = Load("song"); var voice = Load("speech"); var expected = Load("reference");
        var mixed = raw.ToArray(); var plain = raw.ToArray();
        var mix = new Mix();
        for (int i = 0; i < 100; i++)
        {
            if (i == 15) { Assert.True(mix.Offer(voice)); }
            mix.Mix(mixed.AsSpan(i * 3840, 3840), .6);
        }
        Assert.True(expected.SequenceEqual(mixed));
        var original = MemoryMarshal.Cast<byte, short>(raw).ToArray();
        var speech = MemoryMarshal.Cast<byte, short>(voice).ToArray();
        var before = MemoryMarshal.Cast<byte, short>(plain.AsSpan());
        var after = MemoryMarshal.Cast<byte, short>(mixed).ToArray();
        double gain = Math.Min(2, 22000d / speech.Max(_s => Math.Abs((int)_s)));
        int Voice(int _i) => _i >= 52800 && _i < 52800 + speech.Length ? (int)Math.Floor(speech[_i - 52800] * gain) : 0;
        for (int i = 0; i < before.Length; i++) { before[i] = (short)Math.Clamp(Math.Floor(original[i] * .6) + Voice(i), short.MinValue, short.MaxValue); }
        double Ratio(int _start)
        {
            double sum = 0, src = 0;
            for (int i = _start; i < _start + 19200; i++) { sum += Math.Pow(after[i] - Voice(i), 2); src += Math.Pow(original[i], 2); }
            return Math.Sqrt(sum / src);
        }
        int peak = after.Max(_s => Math.Abs((int)_s));
        _out.WriteLine($"RMS {Ratio(0):P4} {Ratio(60000):P4} {Ratio(168000):P4} peak {peak} raw {before.ToArray().Max(_s => Math.Abs((int)_s))}");
        Assert.InRange(Ratio(0), .599, .601); Assert.InRange(Ratio(60000), .149, .151); Assert.InRange(Ratio(168000), .599, .601);
        Assert.True(peak <= 32761);
        if (Environment.GetEnvironmentVariable("BOT_WAVE") is string path)
        {
            using var wav = new BinaryWriter(File.Create(path));
            int bytes = plain.Length + mixed.Length + 76800;
            wav.Write("RIFF"u8); wav.Write(36 + bytes); wav.Write("WAVEfmt "u8); wav.Write(16); wav.Write((short)1); wav.Write((short)2);
            wav.Write(48000); wav.Write(192000); wav.Write((short)4); wav.Write((short)16); wav.Write("data"u8); wav.Write(bytes);
            wav.Write(plain); wav.Write(new byte[76800]); wav.Write(mixed);
        }
    }

    [Fact]
    public void AdjacentAnnouncements()
    {
        var mix = new Mix(); byte[] pcm = new byte[3840];
        byte[] speech = Enumerable.Repeat((byte)127, 3840).ToArray();
        for (int i = 0; i < 4; i++) { Assert.True(mix.Offer(speech)); }
        Assert.False(mix.Offer(speech));
        for (int i = 0; i < 13; i++) { mix.Mix(pcm, .6); }
        Assert.Equal(.25, mix.Gain); Assert.Equal(22000, BitConverter.ToInt16(pcm, 1920));
        mix.Mix(pcm, 0); Assert.True(pcm.All(_v => _v == 0));
        for (int i = 0; i < 30; i++) { mix.Mix(pcm, .8); }
        Assert.Equal(1, mix.Gain);
    }
    [Fact]
    public async Task SyntheticDecodeAnd403Async()
    {
        using var f = new Fixture();
        using var cache = new MediaCache(f.Root);
        var source = new MusicSource(new("unused"), cache, true);
        int count = 0;
        await source.PlayAsync(S_Empty with { Current = MusicSource.S_Tones[0], Elapsed = 23 }, (_data, _) => { count++; return Task.CompletedTask; }, default);
        Assert.Equal(50, count);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => MusicSource.ForbiddenAsync(default));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }
    [Fact]
    public async Task BufferedStartAsync()
    {
        using var f = new Fixture();
        var library = new Library(f.Db);
        int frames = 0;
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            for (int i = 0; i < 7; i++)
            {
                await _send(new byte[3840], _ct);
                if (i < 6) { Assert.Empty(library.GetPlayCounts(7)); }
            }
        }
        await using var player = new MusicPlayer(S_Empty, library, f.Log, Find, PlayAsync, (_, _) => { frames++; return Task.CompletedTask; }, _started: () => frames >= 7);
        Assert.True(await AddAsync(player));
        await UntilAsync(() => player.State is { Current: null, Queue.Length: 0 });
        Assert.Equal(7, frames);
        Assert.Equal(1, library.GetPlayCounts(7).Single().Count);
    }
    [Fact]
    public async Task RestartAndRollbackAsync()
    {
        using var f = new Fixture();
        var root = f.Root.CreateSubdirectory("music7");
        var file = new MusicFile(root);
        using (var initial = await Database.OpenMusicTrialAsync(root, default))
        {
            await new MusicShelf(initial).SaveAsync(1, S_Song, default);
            await new Library(initial).RecordStartAsync(7, "continued", new(S_Song.Url, S_Song.Title), default);
            file.Save(S_Empty with { Current = S_Song, Session = "continued", Elapsed = 13, Paused = true, Voice = 11, Revision = 3 });
        }
        using var reopened = await Database.OpenMusicTrialAsync(root, default);
        Assert.Single(new MusicShelf(reopened).List(1));
        var lib = new Library(reopened);
        var checkpoint = file.Restore(7, 99, _v => _v == 11, true)!;
        int offset = -1;
        await using (var player = new MusicPlayer(checkpoint, lib, f.Log, Find, (_s, _send, _ct) =>
        {
            offset = _s.Elapsed;
            return _send(new byte[3840], _ct);
        }, Write, _deferStart: true))
        {
            Assert.Equal(-1, offset);
            player.Start();
            Assert.Equal("일시정지", player.State.Status);
            Assert.Equal(-1, offset);
            Assert.True(player.Control(player.State.Revision, () => true, "pause"));
            await UntilAsync(() => player.State.Current == null);
            Assert.Equal(13, offset);
            Assert.Equal(1, lib.GetPlayCounts(7).Single().Count);
        }
        await new MusicShelf(reopened).RollbackAsync(default);
        using var legacy = Database.OpenReadOnly(Path.Combine(root.FullName, "fixture.db"));
        Assert.Single(new Library(legacy).GetFavorites(1));
    }

    [Fact]
    public void PagingAndExpiry()
    {
        var shelf = new MusicPage("shelf", Enumerable.Repeat(S_Song, 50).ToArray(), 2);
        Assert.True(shelf.Change("page")); Assert.Equal(25, shelf.Selected.Count);
        Assert.True(shelf.Change("next"));
        Assert.False(shelf.Change("pick", ["24"]));
        Assert.True(shelf.Change("pick", ["25"])); Assert.Equal(26, shelf.Selected.Count);
        Assert.True(shelf.Change("all")); Assert.Equal(50, shelf.Selected.Count);
        Assert.True(shelf.Change("none")); Assert.Empty(shelf.Selected);
        Assert.False(new MusicPage("shelf", Enumerable.Repeat(S_Song, 51).ToArray(), 2).Change("all"));
        var now = DateTimeOffset.UtcNow;
        var ticket = new MusicTicket(1, 2, 3, "leave", null, now.AddSeconds(30));
        Assert.True(ticket.Valid(1, 2, 3, now.AddMilliseconds(29999)));
        Assert.False(ticket.Valid(1, 2, 3, now.AddSeconds(30)));
        Assert.False(ticket.Valid(2, 2, 3, now));
        Assert.False(ticket.Valid(1, 3, 3, now));
        Assert.False(ticket.Valid(1, 2, 4, now));
    }

    [Fact]
    public async Task PendingLookupCannotReviveAfterLeaveAsync()
    {
        using var f = new Fixture();
        var hold = new TaskCompletionSource<Track[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var player = new MusicPlayer(S_Empty, new(f.Db), f.Log, Find, (_, _, _ct) => Task.Delay(Timeout.Infinite, _ct), Write);
        var task = player.RequestAsync(2, 1, () => 11, _ => hold.Task, default);
        Assert.True(player.Control(0, () => true, "leave"));
        hold.SetResult([S_Song]);
        Assert.False(await task); Assert.Null(player.State.Voice);
        Assert.False(await player.RequestAsync(3, 1, () => null, _ => Task.FromResult(new[] { S_Song }), default));
        Assert.False(await player.RequestAsync(4, 1, () => 11, _ => Task.FromResult(Enumerable.Repeat(S_Song, 51).ToArray()), default));
    }

    [Theory]
    [InlineData((int)Repeat.SONG, false, "A")]
    [InlineData((int)Repeat.SONG, true, "B")]
    [InlineData((int)Repeat.QUEUE, false, "B")]
    [InlineData((int)Repeat.QUEUE, true, "B")]
    [InlineData((int)Repeat.NONE, false, "B")]
    public async Task RepeatCyclesAsync(int _raw, bool _skip, string _expected)
    {
        using var f = new Fixture();
        Repeat mode = (Repeat)_raw;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = S_Song with { Title = "A" };
        var b = S_Song with { Title = "B", Url = "https://youtu.be/bbbbbbbbbbb" };
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _t)
        {
            await _send(new byte[3840], _t);
            if (_s.Session == "one") { await hold.Task.WaitAsync(_t); }
            else { await Task.Delay(Timeout.Infinite, _t); }
        }
        await using var player = new MusicPlayer(S_Empty with { Voice = 11, Loop = mode, Session = "one", Current = a, Queue = [b] }, new(f.Db), f.Log, Find, PlayAsync, Write);
        await UntilAsync(() => player.State.Status == "재생 중");
        if (_skip) { Assert.True(player.Control(player.State.Revision, () => true, "skip")); }
        else { hold.TrySetResult(); }
        await UntilAsync(() => player.State.Status == "재생 중" && player.State.Session != "one");
        Assert.Equal(_expected, player.State.Current!.Title);
        Assert.Equal(mode == Repeat.NONE || mode == Repeat.SONG && _skip ? 0 : 1, player.State.Queue.Length);
    }

    [Fact]
    public async Task ManualWinsOverSlowSuggestionAsync()
    {
        using var f = new Fixture();
        var lookup = new TaskCompletionSource<Track[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pick = S_Song with { Url = "https://youtu.be/ccccccccccc", Title = "manual" };
        await using var player = new MusicPlayer(S_Empty with { Auto = true, Voice = 11, Current = S_Song, Session = "first" }, new(f.Db), f.Log,
            (_, _, _, _) => { called.TrySetResult(); return lookup.Task; },
            (_s, _send, _ct) => _s.Session == "first" ? _send(new byte[3840], _ct) : Task.Delay(Timeout.Infinite, _ct), Write);
        await called.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await player.RequestAsync(1, 1, () => 11, _ => Task.FromResult(new[] { pick }), default));
        lookup.TrySetResult([S_Song with { Title = "calm choice", Url = "https://youtu.be/bbbbbbbbbbb" }]);
        await UntilAsync(() => player.State.Current == pick);
        Assert.Empty(player.State.Queue);
    }

    [Fact]
    public async Task FirstPacketReleasesBufferedFrameTimeAsync()
    {
        using var f = new Fixture();
        int frames = 0;
        await using var player = new MusicPlayer(S_Empty, new(f.Db), f.Log, Find, async (_, _send, _ct) =>
        {
            for (int i = 0; i < 50; i++) { await _send(new byte[3840], _ct); }
            await Task.Delay(Timeout.Infinite, _ct);
        }, Write, _started: () => ++frames >= 7);
        Assert.True(await AddAsync(player));
        await UntilAsync(() => player.State.Elapsed == 1);
        Assert.Equal("재생 중", player.State.Status);
    }

    [Fact]
    public async Task LostVoiceRewindsOnlyFractionAsync()
    {
        using var f = new Fixture();
        List<int> starts = [];
        Func<byte[], CancellationToken, Task>? late = null;
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            starts.Add(_s.Elapsed);
            if (late != null) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late(new byte[3840], _ct)); }
            late = _send;
            int frames = _s.Attempt == 1 ? 99 : 25;
            for (int i = 0; i < frames; i++) { await _send(new byte[3840], _ct); }
            if (_s.Attempt <= 2) { throw new MediaFailure("voice_lost"); }
        }
        var library = new Library(f.Db);
        await using var player = new MusicPlayer(S_Empty, library, f.Log, Find, PlayAsync, Write, (_, _) => Task.CompletedTask);
        Assert.True(await AddAsync(player));
        await UntilAsync(() => player.State is { Current: null, Queue.Length: 0 });
        Assert.Equal([0, 1, 1], starts);
        Assert.Equal(1, library.GetPlayCounts(7).Single().Count);
        Assert.False(player.Announce("old", new byte[3840]));
    }

    [Fact]
    public async Task VoiceLossMidstreamAsync()
    {
        using var f = new Fixture();
        var lib = new Library(f.Db);
        int count = 0;
        var log = f.Log;
        List<Incident> evidence = []; log.Changed += evidence.Add;
        async Task PlayAsync(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
        {
            await _send(new byte[3840], _ct);
            if (++count == 1) { throw new MediaFailure("voice_lost"); }
        }
        await using var player = new MusicPlayer(S_Empty, lib, log, Find, PlayAsync, Write, (_, _) => Task.CompletedTask);
        await AddAsync(player);
        await UntilAsync(() => player.State is { Current: null, Queue.Length: 0 });
        Assert.Equal(2, count);
        Assert.Equal(1, lib.GetPlayCounts(7).Single().Count);
        Assert.Equal(Recovery.Recovered, evidence[^1].State);
    }

    [Fact]
    public async Task YtDlpLocalFixtureAsync()
    {
        using var f = new Fixture();
        using var stop = new CancellationTokenSource(20000);
        var ct = stop.Token;
        string python = Environment.GetEnvironmentVariable("BOT_PYTHON")!;
        var data = await MediaTools.RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-c:a", "libmp3lame", "-f", "mp3", "pipe:1"], 6, 1048576, ct);
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        async Task ServeAsync()
        {
            while (!ct.IsCancellationRequested)
            {
                using var peer = await listener.AcceptTcpClientAsync(ct);
                try
                {
                    var stream = peer.GetStream();
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    var line = await reader.ReadLineAsync(ct);
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                    if (line is not ("GET /fixture.mp3 HTTP/1.1" or "HEAD /fixture.mp3 HTTP/1.1")) { continue; }
                    var response = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(response, ct);
                    if (line.StartsWith("GET", StringComparison.Ordinal)) { await stream.WriteAsync(data, ct); }
                }
                catch (IOException) { /* the metadata request may close after headers */ }
            }
        }
        var server = ServeAsync();
        try
        {
            var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/fixture.mp3";
            var file = await MediaTools.RunAsync(python, ["-I", "-B", "-m", "yt_dlp", "--ignore-config", "--no-cache-dir", "--no-remote-components", "--proxy", "", "--no-playlist", "--quiet", "--no-part", "--max-filesize", "33554432", "-o", "-", "--", url], 15, 33554432, ct);
            Assert.True(file.SequenceEqual(data));
            string media = Path.Combine(f.Root.FullName, "media");
            await File.WriteAllBytesAsync(media, file, ct);
            int frames = 0;
            await MediaTools.PumpAsync(MediaTools.Decode(media), (_, _) => { frames++; return Task.CompletedTask; }, ct);
            Assert.InRange(frames, 50, 55);
            Assert.Null(Track.Link(url));
        }
        finally
        {
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task IsolatedGuildsAndLimitsAsync()
    {
        using var f = new Fixture();
        var lib = new Library(f.Db);
        static Task Play(Playing _s, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct) => Task.Delay(Timeout.Infinite, _ct);
        await using var a = new MusicPlayer(S_Empty, lib, f.Log, Find, Play, Write);
        await using var b = new MusicPlayer(S_Empty with { Guild = 9 }, lib, f.Log, Find, Play, Write);
        Assert.True(await AddAsync(a));
        await UntilAsync(() => a.State.Current != null);
        var pages = Enumerable.Repeat(S_Song, 50).ToArray();
        for (ulong i = 2; i <= 11; i++) { Assert.True(await a.RequestAsync(i, 1, () => 11, _ => Task.FromResult(pages), default)); }
        Assert.False(await AddAsync(a, 12));
        Assert.True(a.Control(a.State.Revision, () => true, "shuffle"));
        Assert.Equal(500, a.State.Queue.Length);
        Assert.Empty(b.State.Queue); Assert.Null(b.State.Voice);
        Assert.True(await AddAsync(b));
        Assert.True(a.Control(a.State.Revision, () => true, "clear"));
        Assert.Equal(11, b.State.Voice);
    }

    [Fact]
    public async Task ExpiryAndCleanupAsync()
    {
        using var f = new Fixture();
        string path = Path.Combine(f.Root.CreateSubdirectory("media7").FullName, "orphan.part");
        File.WriteAllBytes(path, [1]);
        using var cache = new MediaCache(f.Root);
        Assert.False(File.Exists(path));
        await Assert.ThrowsAsync<TimeoutException>(() => MediaTools.RunAsync("ffmpeg",
            ["-re", .. MediaTools.Sine(440, 10)], 1, 3000000, default));
        await Assert.ThrowsAsync<ToolFailure>(() => MediaTools.RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-invalid-option"], 4, 32, default));
        await Assert.ThrowsAsync<MediaFailure>(() => cache.UseAsync("empty", _ => Task.FromResult(Array.Empty<byte>()), (_, _) => Task.CompletedTask, default));
    }
    [Fact]
    public async Task RecommendationAndFallbackAsync()
    {
        using var f = new Fixture();
        using var cache = new MediaCache(f.Root);
        var source = new MusicSource(new MediaTools("unused"), cache, true);
        var seed = MusicSource.S_Tones[0];
        var candidates = await source.FindAsync(Suggest.Queries(seed).First(), 1, 20, default);
        var chosen = Suggest.Choose(seed, candidates, [seed], []);
        Assert.Equal(96, chosen!.Duration);
        int frames = 0;
        await source.PlayAsync(S_Empty with { Current = chosen, Elapsed = 95 }, (_, _) => { frames++; return Task.CompletedTask; }, default);
        Assert.Equal(50, frames);
        int calls = 0;
        await using var player = new MusicPlayer(S_Empty with { Auto = true, Voice = 11, Current = seed, Session = "first" }, new(f.Db), f.Log,
            (_, _, _, _) => ++calls == 1 ? throw new ToolFailure() : Task.FromResult(candidates),
            (_s, _send, _ct) => _s.Session == "first" ? _send(new byte[3840], _ct) : Task.Delay(Timeout.Infinite, _ct), Write);
        await UntilAsync(() => player.State.Current == chosen);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task LookupListBoundAsync()
    {
        using var f = new Fixture();
        int limit = 0;
        await using var p = new MusicPlayer(S_Empty, new(f.Db), f.Log, (_, _, _limit, _) =>
        {
            limit = _limit; return Task.FromResult(Enumerable.Repeat(S_Song, 60).ToArray());
        }, (_, _, _) => Task.CompletedTask, Write);
        Assert.Equal(3, (await p.SearchAsync("테스트", 1, default)).Length);
        Assert.Equal(3, limit);
        Assert.Equal(50, (await p.SearchAsync("https://www.youtube.com/playlist?list=example", 1, default)).Length);
        Assert.Equal(50, limit);
        Assert.Null(p.State.Voice);
        foreach (var link in new[] { "https://music.youtube.com/watch?v=aaaaaaaaaaa&list=RDabc",
            "https://m.youtube.com/watch?si=abc&v=aaaaaaaaaaa", "https://youtu.be/aaaaaaaaaaa?list=abc",
            "https://www.youtube.com/watch?v=aaaaaaaaaaa&index=3&list=PLabc" })
        {
            Assert.Single(await p.SearchAsync(link, 1, default));
            Assert.Equal(1, limit);
        }
    }

    [Fact]
    public void AccessAndCommandScope()
    {
        var trial = MusicAccess.Trial(77);
        Assert.Equal("시험-재생", trial.Command().Name.Value);
        Assert.Equal(1, trial.Member(77));
        Assert.Equal(0, trial.Member(78));
        Assert.False(trial.Controls(78, true, 12, 12));
        Assert.False(trial.Controls(77, false, null, null));
        Assert.True(trial.Controls(77, false, 12, 12));
        Assert.False(trial.Controls(77, false, 11, 12));
        Assert.False(MusicAccess.Trial(0).Controls(77, true, 12, 12));
        var policy = MusicAccess.Community(77);
        Assert.Equal("재생", policy.Command().Name.Value);
        Assert.True(policy.Controls(77, false, null, 12));
        Assert.False(policy.Controls(78, true, 13, 12));
        Assert.True(policy.Controls(78, false, 12, 12));
        Assert.NotEqual(policy.Member(77), policy.Member(78));
    }

    [Fact]
    public async Task MembersInOneQueueAsync()
    {
        using var f = new Fixture();
        var policy = MusicAccess.Community(77);
        var first = policy.Member(77);
        var second = policy.Member(78);
        var shelf = new MusicShelf(f.Db);
        await shelf.EnableAsync(default);
        await using var p = new MusicPlayer(S_Empty, new(f.Db), f.Log, Find,
            (_, _, _ct) => Task.Delay(Timeout.Infinite, _ct), Write);
        Task<bool> AddMemberAsync(long _id, ulong _receipt, long _voice) => p.RequestAsync(_receipt, _id, () => _voice,
            _ => Task.FromResult(new[] { S_Song with { User = _id } }), default);
        Assert.True(await AddMemberAsync(first, 21, 11));
        await UntilAsync(() => p.State.Current != null);
        Assert.False(await AddMemberAsync(second, 22, 12));
        Assert.True(await AddMemberAsync(second, 23, 11));
        Assert.Equal(first, p.State.Current!.User);
        Assert.Equal(second, Assert.Single(p.State.Queue).User);
        Assert.True(await shelf.SaveAsync(second, p.State.Current!, default));
        Assert.Empty(shelf.List(first));
        Assert.Single(shelf.List(second));
    }
    [Fact]
    public async Task ShelfMetadataUsesOneLookupPerVideoAndKeepsOwnershipAsync()
    {
        using var f = new Fixture();
        using var cache = new MediaCache(f.Root);
        var source = new MusicSource(new(""), cache, true);
        var shelf = new MusicShelf(f.Db);
        var saved = S_Song with { Url = "https://music.youtube.com/watch?v=aaaaaaaaaaa&list=PLtest" };
        Assert.True(await shelf.SaveAsync(1, saved, default));
        var rows = shelf.List(1);
        var stub = Assert.Single(MusicUi.Shelf(rows, 1, S_Empty));
        var state = S_Empty with { Current = stub, Session = "one", Voice = 11 };
        var file = new MusicFile(f.Root);
        file.Save(state);
        var restored = file.Restore(7, 99, _ => true, true)!;
        var audio = Path.Combine(f.Root.FullName, "sample.wav");
        var wav = await MediaTools.RunAsync("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "sine=duration=2",
            "-f", "wav", "pipe:1"], 5, 300000, default);
        File.WriteAllBytes(audio, wav);
        int calls = 0;
        Task<Track[]> LookupAsync(string _url, long _user, int _count, CancellationToken _ct)
        {
            Assert.Equal("https://www.youtube.com/watch?v=aaaaaaaaaaa", _url);
            Assert.Equal(1, _count);
            calls++;
            return Task.FromResult(new[] { S_Song with { Thumbnail = "https://i.ytimg.com/vi/aaaaaaaaaaa/maxresdefault.jpg" } });
        }
        Track? result = null;
        source.Details += (_, _song) => result = _song;
        await source.CompleteAsync(restored, audio, LookupAsync, default);
        Assert.Equal(stub with { Duration = 2, Artist = "A", Thumbnail = "https://i.ytimg.com/vi/aaaaaaaaaaa/maxresdefault.jpg" }, result);
        await source.CompleteAsync(state with { Current = stub with { Url = S_Song.Url, User = 2, Title = "두 번째" } }, audio, LookupAsync, default);
        Assert.Equal(1, calls);
        Assert.Equal(2, result!.User);
        Assert.Equal("두 번째", result.Title);
        Assert.Equal(2, result.Duration);
        Assert.Equal(rows, shelf.List(1));
        Assert.Empty(shelf.List(2));
        var other = stub with { Url = "https://youtu.be/bbbbbbbbbbb", Duration = 10 };
        await source.CompleteAsync(state with { Current = other }, audio, (_, _, _, _) => Task.FromResult(new[] { S_Song }), default);
        Assert.Equal(other, result);
    }

    [Fact]
    public void PartialPlaylist()
    {
        var songs = MediaTools.Parse("""
           {"url":"https://youtu.be/aaaaaaaaaaa","title":"A"}
           {"url":"https://youtu.be/bbbbbbbbbbb","title":"B","availability":"private"}
           null
           {"url":"https://youtu.be/ccccccccccc","title":"C","availability":"public"}
           """, 12, 50);
        Assert.Equal(new[] { "A", "C" }, songs.Select(_s => _s.Title));
        Assert.All(songs, _song => Assert.Equal(12, _song.User));
    }
}
