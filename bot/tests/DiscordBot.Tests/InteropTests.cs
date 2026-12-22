using System.Diagnostics;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class InteropTests
{
    internal static void Run(string _path, string _mode, int _expectedExit = 0)
    {
        string python = Environment.GetEnvironmentVariable("BOT_PYTHON") ?? throw new InvalidOperationException("BOT_PYTHON");
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_path),
            ArgumentList = { "-IB", "-X", "utf8", Path.Combine(AppContext.BaseDirectory, "reference.py"), _mode }
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        if (!process.WaitForExit(20000))
        {
            process.Kill(true);
            process.WaitForExit();
            throw new TimeoutException();
        }
        Assert.Equal(_expectedExit, process.ExitCode);
    }

    [Fact]
    public async Task PythonToCSharpAndBackAsync()
    {
        using var f = new Fixture(_path => Run(_path, "seed"));
        var library = new Library(f.Db);
        Assert.Equal(2, f.Service.GetRanking(7)[0].User);
        Assert.Equal(59.5, f.Service.GetProfile(7, 1).Seconds);
        Assert.Equal(.6, library.GetVolume(7));
        Assert.Equal(4, library.GetInvitations(7).Single().Message);
        Assert.Equal("url", library.GetPlaylist(7, "sample").Single().Url);
        Assert.Empty(library.GetPlaylist(8, "sample"));
        Assert.Equal(["a", "z"], library.GetFavorites(1).Select(_s => _s.Url));
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(f.Root.FullName, "expected.json")));
        var data = expected.RootElement;
        Assert.Equal(data.GetProperty("xp").EnumerateArray().Select(_x => _x.GetInt32()),
            data.GetProperty("texts").EnumerateArray().Select(_x => Member.GetTextXp(_x.ToString())));
        Assert.Equal(data.GetProperty("levels").EnumerateArray().Select(_x => _x.GetDecimal()),
            Enumerable.Range(1, 420).Select(Member.GetRequired));
        Assert.Equal(data.GetProperty("due").EnumerateArray().Select(_x => _x.GetBoolean()),
            Enumerable.Range(2000, 101).Select(_y => new Member(1, 0, 0, 2, 29).IsDue(new DateOnly(_y, 2, 28))));
        Assert.True(await f.MessageAsync(101, _text: "가각가각가각가각"));
        await f.Service.SetBirthdayAsync(42, 7, 1, (4, 12), default);
        await library.SetVolumeAsync(7, .8, default);
        Assert.False(await library.RecordStartAsync(7, "session", new("url", "song"), default));
        Assert.True(await library.RecordStartAsync(7, "next", new("url", "song"), default));
        Assert.Equal(1, library.GetPlayCounts(7).Single().Count);
        string path = Path.Combine(f.Root.FullName, "state.json");
        var state = MusicState.Read(File.ReadAllBytes(path));
        Assert.Throws<InvalidDataException>(() => MusicState.GetCheckpoint(state, 7, 8, 51, false));
        File.WriteAllBytes(path, MusicState.GetCheckpoint(state, 7, 9, 52, false));
        state["7"]!["elapsed_seconds"] = 42;
        Assert.Throws<InvalidDataException>(() => MusicState.Read(JsonSerializer.SerializeToUtf8Bytes(state)));
        Assert.Single(MusicState.Read("{\"1\":{}}"u8));
        Run(f.FileName, "check");
        using var restored = Database.OpenReadOnly(Path.Combine(f.Root.FullName, "copy.db"));
        Assert.Equal(100, new Community(restored, f.Config, f.Clock).GetProfile(7, 1).Total);
    }

    [Fact]
    public async Task CompareVoiceTraceAsync()
    {
        using var f = new Fixture();
        Run(f.FileName, "voice");
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        Presence user = new(7, 1, 2, false);
        await voice.StartAsync(default);
        await voice.ReadyAsync("stream", [user], default);
        f.Clock.Advance(42);
        await voice.HandleAsync("stream", 1, user with { Muted = true }, default);
        f.Clock.Advance(90);
        await voice.HandleAsync("stream", 2, user with { Channel = 3 }, default);
        f.Clock.Advance(80);
        await voice.HandleAsync("stream", 3, user with { Channel = null }, default);
        await voice.StopAsync(default);
        Assert.Equal(f.Service.GetProfile(8, 1), f.Service.GetProfile(7, 1));
        Assert.Equal(122, f.Service.GetProfile(7, 1).Seconds);
    }

    [Fact]
    public async Task CSharpToPythonAndBackAsync()
    {
        using var f = new Fixture();
        await f.MessageAsync(101);
        Run(f.FileName, "created");
        Assert.Equal(12, f.Service.GetProfile(7, 1).Total);
    }
}
