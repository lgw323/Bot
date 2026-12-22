using System.Diagnostics;

namespace DiscordBot.Tests;

public sealed class ParentExitTests
{
    [Fact]
    public async Task WindowsJobReapsAfterParentLossAsync()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Directory.CreateTempSubdirectory("bot-lab6.");
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { typeof(Program).Assembly.Location, "--tree-lab" }
            };
            using var parent = Process.Start(start)!;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var path = Path.Combine(root.FullName, "children");
                while (!File.Exists(path) || new FileInfo(path).Length == 0)
                {
                    Assert.False(parent.HasExited);
                    await Task.Delay(30, timeout.Token);
                }
                var pids = File.ReadAllText(path).Trim().Split(' ').Select(int.Parse).ToArray();
                using var child = Process.GetProcessById(pids[0]);
                using var grandchild = Process.GetProcessById(pids[1]);
                parent.Kill();
                Assert.True(parent.WaitForExit(3000) && child.WaitForExit(3000) && grandchild.WaitForExit(3000));
            }
            finally { if (!parent.HasExited) { parent.Kill(true); parent.WaitForExit(); } }
        }
        finally { root.Delete(true); }
    }
}
