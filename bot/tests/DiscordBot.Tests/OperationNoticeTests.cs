using System.Text.Json;
using System.Text.Json.Nodes;
using Discord;

namespace DiscordBot.Tests;

public sealed class OperationNoticeTests
{
    private const string C_Result = "operation-result.json";
    private const string C_Python = "operation-notice.json";
    private const string C_Cursor = "csharp-operation-notice.json";

    internal static OperationNotice Open(Fixture _fixture) =>
        OperationNotice.For(new TestServer
        {
            App = 11,
            AdminChannel = 21,
            ProductionLog = 22,
            LiveBinding = new DiscordBinding(_fixture.Config, 21, 22)
        }, _fixture.Root, _fixture.Clock)!;

    internal static JsonObject Result(Fixture _fixture, string _result = "ok", string _stage = "complete",
        string _operation = "update", int _age = 0, char _id = 'a') => new()
        {
            ["version"] = 1,
            ["id"] = new string(_id, 32),
            ["source"] = "manual",
            ["receipt"] = new string('e', 64),
            ["operation"] = _operation,
            ["stage"] = _stage,
            ["timestamp"] = _fixture.Clock.Now.AddSeconds(-_age).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz"),
            ["release"] = "r-0123456789abcdef-9876543210abcdef",
            ["result"] = _result
        };

    [Theory]
    [InlineData("update", "ok", "complete", "업데이트 완료")]
    [InlineData("update", "ok", "unchanged", "변경 없음")]
    [InlineData("update", "ok_cleanup_failed", "retention", "정리 확인 필요")]
    [InlineData("update", "failed", "activate", "실패")]
    [InlineData("restart", "failed", "start", "실패")]
    [InlineData("restart", "ok", "complete", "재시작 완료")]
    public async Task TerminalResultsAreReadOnlyAndSentOnceAsync(string _operation, string _result, string _stage, string _title)
    {
        using var f = new Fixture();
        Assert.Null(OperationNotice.For(new TestServer { App = 11 }, f.Root, f.Clock));
        string path = Path.Combine(f.Root.FullName, C_Result);
        string cursor = Path.Combine(f.Root.FullName, C_Cursor);
        string input = Result(f, _result, _stage, _operation).ToJsonString();
        File.WriteAllText(path, input);
        List<Embed> sent = [];
        Task SendAsync(Embed _embed, CancellationToken _token)
        {
            Assert.Contains("claimed", File.ReadAllText(cursor));
            sent.Add(_embed);
            return Task.CompletedTask;
        }
        var reader = Open(f);
        await reader.PollAsync(SendAsync, default);
        await Open(f).PollAsync(SendAsync, default);
        Assert.Contains(_title, reader.Summary);
        var card = Assert.Single(sent);
        var report = OperationNotice.Message(card);
        Assert.True(report.Report);
        var box = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(report, Picture.Banner(report.Banner!).Name, null).Components));
        Assert.Equal(card.Color, box.AccentColor);
        Assert.Equal(_result switch
        {
            "failed" => "incident-open",
            "ok_cleanup_failed" => "incident-action",
            _ when _stage == "unchanged" => "operation-unchanged",
            _ => "operation-ok"
        }, report.Banner);
        Assert.Single(PanelLayout.Images(box));
        Assert.Contains(box.Components.OfType<TextDisplayComponent>(), _t => _t.Content.Contains(card.Title));
        Assert.Equal("panel:latest", Assert.IsType<ButtonComponent>(Assert.Single(PanelLayout.Controls(box.Components))).CustomId);
        Assert.Contains(_title, card.Title);
        Assert.Equal("작업 기록 버전 01234567… / 98765432…", card.Footer!.Value.Text);
        Assert.Contains(" UTC", card.Description);
        if (_stage == "complete") { Assert.Contains("완료 검증", card.Description); }
        var output = card.Description + string.Join("", card.Fields.Select(_field => _field.Value));
        Assert.DoesNotContain(new string('e', 64), output);
        Assert.DoesNotContain(new string('a', 32), output);
        if (_stage == "unchanged") { Assert.Contains("실행하지 않았습니다", output); }
        Assert.Equal(input, File.ReadAllText(path));
        Assert.Contains("delivered", File.ReadAllText(cursor));
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, C_Python)));
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "manual-request.json")));
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("claimed")]
    [InlineData("rejected")]
    public async Task HonorsPythonReceiptWithoutMutatingItAsync(string _phase)
    {
        using var f = new Fixture();
        string path = Path.Combine(f.Root.FullName, C_Python);
        string receipt = JsonSerializer.Serialize(new { version = 1, key = new string('a', 32) + ":ok", phase = _phase });
        File.WriteAllText(path, receipt);
        File.WriteAllText(Path.Combine(f.Root.FullName, C_Result), Result(f).ToJsonString());
        await Open(f).PollAsync((_, _) => throw new InvalidOperationException(), default);
        Assert.Equal(receipt, File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, C_Cursor)));
    }

    [Fact]
    public async Task InvalidStaleAndInProgressAreNeverSentAsync()
    {
        using var f = new Fixture();
        string path = Path.Combine(f.Root.FullName, C_Result);
        Task NeverAsync(Embed _embed, CancellationToken _ct) => throw new InvalidOperationException();
        foreach (var row in new[] { Result(f, _age: 86401), Result(f, _age: -61), Result(f, "in_progress", "checkpoint") })
        {
            File.WriteAllText(path, row.ToJsonString());
            await Open(f).PollAsync(NeverAsync, default);
        }
        var invalid = Result(f);
        invalid["timestamp"] = "2027-02-28T00:00:00";
        foreach (var row in new[] { invalid, Result(f, "ok", "build"), Result(f, "ok", "unchanged", "restart"),
            Result(f, "ok_cleanup_failed", "complete"), Result(f, "failed", "private") })
        {
            File.WriteAllText(path, row.ToJsonString());
            await Assert.ThrowsAsync<InvalidDataException>(() => Open(f).PollAsync(NeverAsync, default));
        }
        File.WriteAllText(path, Result(f).ToJsonString());
        string receipt = Path.Combine(f.Root.FullName, C_Python);
        File.WriteAllText(receipt, """{"version":1,"version":1}""");
        await Assert.ThrowsAsync<JsonException>(() => Open(f).PollAsync(NeverAsync, default));
        File.WriteAllText(receipt, new string('x', 4097));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(f).PollAsync(NeverAsync, default));
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, C_Cursor)));
    }

    [Fact]
    public async Task ReadPythonOutcomeAndPreserveReceiptAsync()
    {
        using var f = new Fixture();
        var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("BOT_PYTHON") ??
            throw new InvalidOperationException("BOT_PYTHON"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = f.Root.FullName,
            ArgumentList =
            {
                "-IB", "-c", """
                import os, sys
                from datetime import datetime, timezone
                from pathlib import Path
                sys.path.insert(0, os.environ["BOT_REFERENCE_SRC"])
                from discordbot.operations.adapters.operation_results import OperationResults
                OperationResults(Path.cwd()).write("update", "scheduled", "ok", "unchanged", "release",
                    identity="b"*32, timestamp=datetime(2027, 2, 28, tzinfo=timezone.utc))
                """
            }
        };
        using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException();
        if (!process.WaitForExit(20000))
        {
            process.Kill(true);
            throw new TimeoutException();
        }
        Assert.Equal(0, process.ExitCode);
        var path = Path.Combine(f.Root.FullName, C_Python);
        string receipt = JsonSerializer.Serialize(new { version = 1, key = new string('a', 32) + ":ok", phase = "delivered" });
        File.WriteAllText(path, receipt);
        List<Embed> sent = [];
        await Open(f).PollAsync((_card, _) =>
        {
            sent.Add(_card);
            return Task.CompletedTask;
        }, default);
        Assert.Contains("변경 없음", Assert.Single(sent).Title);
        Assert.Equal(receipt, File.ReadAllText(path));
    }

    [Fact]
    public async Task LostResponseRestartAndOldSnapshotDoNotReplayAsync()
    {
        using var f = new Fixture();
        string path = Path.Combine(f.Root.FullName, C_Result);
        File.WriteAllText(path, Result(f).ToJsonString());
        var first = Open(f);
        await Assert.ThrowsAsync<TimeoutException>(() => first.PollAsync((_, _) => throw new TimeoutException(), default));
        Assert.Contains("claimed", File.ReadAllText(Path.Combine(f.Root.FullName, C_Cursor)));
        int sent = 0;
        Task SendAsync(Embed _embed, CancellationToken _ct) { sent++; return Task.CompletedTask; }
        await Open(f).PollAsync(SendAsync, default);
        File.WriteAllText(path, Result(f, _id: 'b', _age: 1).ToJsonString());
        await Open(f).PollAsync(SendAsync, default);
        Assert.Equal(0, sent);
        f.Clock.Advance(10);
        File.WriteAllText(path, Result(f, _id: 'c').ToJsonString());
        await Open(f).PollAsync(SendAsync, default);
        Assert.Equal(1, sent);
    }
}
