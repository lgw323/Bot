using Microsoft.Extensions.Hosting;
using System.Diagnostics;

namespace DiscordBot.Worker;

internal static partial class Lab
{
    internal static async Task<int> LifecycleAsync(bool _tree)
    {
        var root = new DirectoryInfo(Environment.CurrentDirectory);
        if (root.LinkTarget != null || !root.Name.StartsWith("bot-lab6.", StringComparison.Ordinal) ||
            root.Parent?.FullName != (OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(Path.GetTempPath()) : "/tmp"))
        { return 2; }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(32));
        if (_tree)
        {
            const string C_Script = """
                import os,subprocess,sys,time,signal
                signal.signal(signal.SIGTERM, signal.SIG_IGN)
                child=subprocess.Popen([sys.executable,'-IB','-c','import time; time.sleep(60)'])
                with open('children','x') as file:
                    print(os.getpid(),child.pid,file=file)
                time.sleep(60)
                """;
            await MediaTools.RunAsync(OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("BOT_PYTHON")! : "/usr/bin/python3",
                ["-IB", "-c", C_Script], 65, 1024, limit.Token);
            return 3;
        }
        var dir = Directory.CreateTempSubdirectory("bot-idle-");
        try
        {
            using var db = Database.CreateFixture(dir);
            using var host = Program.CreateHost(db, new Settings(1, new Dictionary<long, long>(), new Dictionary<long, long>()));
            await host.StartAsync(limit.Token);
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var finish = host.WaitForShutdownAsync(limit.Token);
            using var marker = new FileStream("ready-" + process.Id, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            while (!finish.IsCompleted)
            {
                process.Refresh();
                int sockets = OperatingSystem.IsLinux() ? Directory.GetFiles("/proc/self/fd")
                    .Count(_f => new FileInfo(_f).LinkTarget?.StartsWith("socket:", StringComparison.Ordinal) == true) : -1;
                Console.WriteLine($"cpu={process.TotalProcessorTime.TotalMilliseconds:F0} rss={process.WorkingSet64} managed={GC.GetTotalMemory(false)}{GetNativeUsage()} sockets={sockets} fd={process.HandleCount} threads={process.Threads.Count} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
                if (await Task.WhenAny(finish, timer.WaitForNextTickAsync().AsTask()) == finish) { break; }
            }
            await finish;
            Check(db.Read(_s => _s.GetValue("SELECT epoch FROM v2_engagement_runtime")) == null);
            File.WriteAllText("stopped-" + process.Id, "ok");
            return 0;
        }
        finally { dir.Delete(true); }
    }
}
