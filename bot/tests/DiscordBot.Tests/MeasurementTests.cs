using System.Diagnostics;
using Xunit.Abstractions;

namespace DiscordBot.Tests;

public sealed class MeasurementTests(ITestOutputHelper _output)
{
    private static int Calculate(int _count)
    {
        int value = 0;
        for (int i = 0; i < _count; i++)
        {
            value += new Member(1, Member.GetTextXp("테스트 채팅 🎵! 가각"), i % 3600).Level;
        }
        return value;
    }

    [Fact]
    public async Task IsolatedPolicyComparisonAsync()
    {
        if (Environment.GetEnvironmentVariable("BOT_BENCH") != "1")
        {
            Assert.True(Calculate(100) >= 100);
            return;
        }
        using var f = new Fixture();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("BOT_PYTHON") ?? throw new InvalidOperationException())
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = f.Root.FullName,
            ArgumentList = { "-IB", "-X", "utf8", Path.Combine(AppContext.BaseDirectory, "reference.py"), "benchmark" }
        };
        using var self = Process.GetCurrentProcess();
        using var python = Process.Start(info) ?? throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            // Windows 가상환경 실행기가 만든 실제 인터프리터 프로세스를 측정한다.
            string? pid = await python.StandardOutput.ReadLineAsync(timeout.Token);
            using var interpreter = Process.GetProcessById(int.Parse(pid ?? throw new InvalidDataException()));
            Calculate(20000);
            for (int i = 0; i < 3; i++)
            {
                interpreter.Refresh();
                var before = interpreter.TotalProcessorTime;
                long rss = interpreter.WorkingSet64;
                await python.StandardInput.WriteLineAsync("go");
                string? result = await python.StandardOutput.ReadLineAsync(timeout.Token);
                interpreter.Refresh();
                _output.WriteLine($"Python cpu {(interpreter.TotalProcessorTime - before).TotalMilliseconds} rss {rss} -> {interpreter.WorkingSet64}");
                self.Refresh();
                before = self.TotalProcessorTime;
                rss = self.WorkingSet64;
                int value = Calculate(300000);
                self.Refresh();
                _output.WriteLine($"C# cpu {(self.TotalProcessorTime - before).TotalMilliseconds} rss {rss} -> {self.WorkingSet64}");
                Assert.Equal(value.ToString(), result);
            }
            await python.StandardInput.WriteLineAsync("stop");
            await python.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, python.ExitCode);
        }
        finally
        {
            if (!python.HasExited)
            {
                python.Kill(true);
                await python.WaitForExitAsync();
            }
        }
    }
}
