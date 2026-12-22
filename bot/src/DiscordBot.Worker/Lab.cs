using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Discord.Audio;
using Discord.Audio.Streams;
using Discord.LibDave;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscordBot.Worker;

internal static partial class Lab
{
    // Linux glibc, LP64. These allocator counters exclude managed heap reservations
    // and do not describe every native mapping in RSS.
    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct Allocator
    {
        [FieldOffset(40)] internal ulong M_Mapped;
        [FieldOffset(56)] internal ulong M_Used;
    }

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern Allocator GetAllocator();

    private static string GetNativeUsage()
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess) { return ""; }
        try
        {
            var stats = GetAllocator();
            return $" glibc_used={stats.M_Used} glibc_mapped={stats.M_Mapped}";
        }
        catch (EntryPointNotFoundException) { return " glibc=unavailable"; }
    }

    private sealed class Counter : AudioOutStream
    {
        internal int Packets { get; private set; }
        public override void WriteHeader(ushort _seq, uint _timestamp, bool _missed) => Check(!_missed);
        public override Task WriteAsync(byte[] _buffer, int _offset, int _count, CancellationToken _token)
        {
            Check(_count is > 0 and < 3840);
            Packets++;
            return Task.CompletedTask;
        }
    }

    private static void Check(bool _ok)
    {
        if (!_ok)
        {
            throw new InvalidDataException("lab");
        }
    }

    internal static void Native(bool _trial = false)
    {
        if (OperatingSystem.IsWindows())
        {
            NativeLibrary.SetDllImportResolver(typeof(Dave).Assembly, (_name, _, _) =>
                _name.Contains("dave", StringComparison.OrdinalIgnoreCase)
                    ? NativeLibrary.Load(_trial ? Path.Combine(AppContext.BaseDirectory, "libdave.dll") : Environment.GetEnvironmentVariable("BOT_DAVE")!) : IntPtr.Zero);
            NativeLibrary.SetDllImportResolver(typeof(OpusEncodeStream).Assembly, (_name, _, _) =>
                _name.Contains("opus", StringComparison.OrdinalIgnoreCase)
                    ? NativeLibrary.Load(_trial ? Path.Combine(AppContext.BaseDirectory, "opus.dll") : Environment.GetEnvironmentVariable("BOT_OPUS")!) : IntPtr.Zero);
        }
        Audio.SilenceNative();
        Check(Dave.MaxSupportedProtocolVersion >= 1);
    }

    internal static async Task CheckAudioAsync(CancellationToken _token)
    {
        using var capture = new Counter();
        using var encoder = new OpusEncodeStream(capture, 96000, AudioApplication.Music, 0);
        using var session = Dave.CreateSession("", "");
        session.Initialize(1, 7, 2);
        session.Recognize(3, true);
        session.Recognize(3, false);
        session.Recognize(3, true);
        using var package = session.GetMarshalledKeyPackage();
        Check(session.IsAlive && package.Length > 0);
        session.Reset();
        using var encryptor = Dave.CreateEncryptor();
        using var decryptor = Dave.CreateDecryptor();
        await Audio.ToneAsync(encoder, _token);
        Check(capture.Packets == 50);
    }

    private static async Task CompareAsync(string _key, Opening _request, Room _room, CancellationToken _token)
    {
        if (Environment.GetEnvironmentVariable("LAB_COMPARE") is not string script)
        {
            return;
        }
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("BOT_PYTHON")!)
        {
            ArgumentList = { "-IB", script },
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.Environment["LAB_KEY"] = _key;
        using var child = Process.Start(info)!;
        try
        {
            await child.StandardInput.WriteAsync(JsonSerializer.Serialize(new
            {
                data = new { guild = 7, user = 2, operation = _request.Operation, issued = _request.Issued },
                expected = new { session_id = _room.Session, capability = _room.Capability, published = false, expires = _room.Expires }
            }));
            child.StandardInput.Close();
            await child.WaitForExitAsync(_token);
            Check(child.ExitCode == 0);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(true);
            }
        }
    }

    internal static async Task RelayAsync(string _binary, CancellationToken _token, Func<string, Task>? _trial = null)
    {
        const string C_Origin = "http://127.0.0.1:39751";
        Check(!System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(_ip => _ip.Port is >= 39751 and <= 39753));
        string key = Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(_binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        if (_binary.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(_binary);
        }
        info.Environment.Clear();
        foreach (string name in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "HOME", "TMPDIR" })
        {
            info.Environment[name] = Environment.GetEnvironmentVariable(name);
        }
        info.Environment["WATCH_DB"] = Path.GetFullPath("fixture.db");
        info.Environment["WATCH_CONTROL_KEY"] = key;
        info.Environment["WATCH_CAPABILITY_KEY"] = Guid.NewGuid().ToString("N");
        info.Environment["WATCH_RELEASE"] = "bot-lab";
        info.Environment["WATCH_ORIGIN"] = C_Origin;
        info.Environment["WATCH_PUBLIC_PORT"] = "39751";
        info.Environment["WATCH_CONTROL_PORT"] = "39752";
        info.Environment["WATCH_HEALTH_PORT"] = "39753";
        using var child = Process.Start(info)!;
        Microsoft.Win32.SafeHandles.SafeFileHandle? relayJob = null;
        try
        {
            relayJob = MediaJob.Own(child);
            using var client = new Watch(new("http://127.0.0.1:39752"), key, TimeProvider.System);
            async Task WaitForRelayAsync(Watch _watch, Process _process)
            {
                for (int i = 0; ; i++)
                {
                    await Task.Delay(100, _token);
                    Check(!_process.HasExited && i < 100);
                    try
                    {
                        if ((await _watch.CallAsync("status", new { }, _token)).GetProperty("ready").GetBoolean())
                        {
                            break;
                        }
                    }
                    catch (HttpRequestException error) when (error.StatusCode == null)
                    {
                        // Wait only for this isolated child to bind.
                    }
                }
            }
            await WaitForRelayAsync(client, child);
            if (_trial != null)
            {
                await _trial(key);
                return;
            }
            var request = new Opening(7, 2, "42", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var room = await client.CreateAsync(request, _token);
            Check(room.Deadline - request.Issued is >= 35 and <= 37);
            await CompareAsync(key, request, room, _token);
            List<MessageRef> bound = [];
            Task DeleteAsync(MessageRef _ref, CancellationToken _cancel)
            {
                Check(bound.Remove(_ref));
                return Task.CompletedTask;
            }
            await client.InviteAsync(request, (_room, _admin, _) =>
            {
                Check(room == _room);
                bound.Add(_admin ? new(1, 3) : new(2, 4));
                return Task.FromResult(bound.Last());
            }, DeleteAsync, _token);
            Check((await client.CreateAsync(request, _token)).Published);
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", C_Origin);
            await socket.ConnectAsync(new("ws://127.0.0.1:39751/ws/" + room.Capability + "?relay=2"), _token);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "join", username = "guest" }),
                WebSocketMessageType.Text, true, _token);
            var bytes = new byte[8192];
            Check((await socket.ReceiveAsync(bytes, _token)).MessageType == WebSocketMessageType.Text);
            await client.CallAsync("close", new { session_id = room.Session }, _token);
            while ((await socket.ReceiveAsync(bytes, _token)).MessageType != WebSocketMessageType.Close)
            {
                _token.ThrowIfCancellationRequested();
            }
            await client.CleanupAsync(DeleteAsync, _token);
            Check(bound.Count == 0 && (await client.CallAsync("cleanup", new { }, _token)).GetProperty("items").GetArrayLength() == 0);
            Console.WriteLine("relay http/ws bind close cleanup ack ok");
            using var unauthorized = new Watch(new("http://127.0.0.1:39752"), Guid.NewGuid().ToString("N"), TimeProvider.System);
            try
            {
                await unauthorized.CallAsync("status", new { }, _token);
                throw new InvalidDataException();
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
            {
                Console.WriteLine("wrong signature rejected");
            }
            if (Environment.GetEnvironmentVariable("LAB_EXPIRY") == "1")
            {
                var empty = await client.CreateAsync(new(7, 2, "43", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), _token);
                await Task.Delay(TimeSpan.FromSeconds(33), _token);
                Check((await client.CallAsync("cleanup", new { }, _token)).GetProperty("items").GetArrayLength() == 0);
                await Task.Delay(TimeSpan.FromSeconds(4), _token);
                var expired = (await client.CallAsync("cleanup", new { }, _token)).GetProperty("items").EnumerateArray().Single();
                Check(expired.GetProperty("session_id").GetString() == empty.Session);
                await client.CleanupAsync(DeleteAsync, _token);
                Console.WriteLine("empty room present 33s expired 37s");
            }
            if (Environment.GetEnvironmentVariable("LAB_CRASH") == "1")
            {
                await client.InviteAsync(new(7, 2, "44", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), (_, _admin, _) =>
                {
                    bound.Add(_admin ? new(1, 5) : new(2, 6));
                    return Task.FromResult(bound.Last());
                }, DeleteAsync, _token);
                child.Kill(true);
                await child.WaitForExitAsync(_token);
                try
                {
                    await client.CleanupAsync(DeleteAsync, _token);
                    throw new InvalidDataException("expected interruption");
                }
                catch (HttpRequestException error) when (error.StatusCode == null) { Check(bound.Count == 2); }
                // The isolated relay owns a ten-second writer lease. Never shorten it.
                await Task.Delay(TimeSpan.FromSeconds(11), _token);
                info.Environment["WATCH_RECOVER_STALE"] = "1";
                using var restarted = Process.Start(info)!;
                Microsoft.Win32.SafeHandles.SafeFileHandle? recoveryJob = null;
                try
                {
                    recoveryJob = MediaJob.Own(restarted);
                    using var replacement = new Watch(new("http://127.0.0.1:39752"), key, TimeProvider.System);
                    await WaitForRelayAsync(replacement, restarted);
                    try
                    {
                        await replacement.CleanupAsync((_message, _ct) => _message.Channel == 2
                            ? throw new UnauthorizedAccessException() : DeleteAsync(_message, _ct), _token);
                        throw new InvalidDataException();
                    }
                    catch (AggregateException error) when (error.InnerException is UnauthorizedAccessException)
                    {
                        Check(bound.Count == 1);
                    }
                    await replacement.CleanupAsync((_message, _) =>
                    {
                        bound.Remove(_message);
                        return Task.CompletedTask;
                    }, _token);
                    Check(bound.Count == 0 && (await replacement.CallAsync("cleanup", new { }, _token)).GetProperty("items").GetArrayLength() == 0);
                    Console.WriteLine("relay kill, lease, stale recovery, denied delete, retry and ACK ok");
                }
                finally
                {
                    await StopRelayAsync(restarted, recoveryJob);
                }
            }
        }
        finally
        {
            await StopRelayAsync(child, relayJob);
        }
    }

    private static async Task StopRelayAsync(Process _child, Microsoft.Win32.SafeHandles.SafeFileHandle? _job)
    {
        // Job을 먼저 닫으면 비동기 종료와 DB 정리가 경합한다.
        using (_job)
        {
            if (!_child.HasExited) { _child.Kill(true); }
            await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static void Diagnose()
    {
        var log = new Diagnostics(NullLogger<Diagnostics>.Instance, TimeProvider.System);
        try
        {
            throw new InvalidDataException();
        }
        catch (Exception error)
        {
            var incident = log.Report(error, Operation.Startup, Guid.NewGuid());
            var origin = incident.Causes.Single().Origin;
            Check(origin is { Class: "Lab", File: "bot/Lab.cs", Method: "Diagnose", Line: > 0 } &&
                incident.Handler is { Method: "Diagnose", Line: > 0 });
            Console.WriteLine($"Lab.Diagnose {origin!.File} {origin.Line} handler {incident.Handler!.Line}");
        }
    }

    internal static async Task<int> RunAsync(string _relay, int _rounds)
    {
        string original = Environment.CurrentDirectory;
        var directory = Directory.CreateTempSubdirectory("bot-lab-");
        try
        {
            Environment.CurrentDirectory = directory.FullName;
            Native();
            Diagnose();
            if (OperatingSystem.IsLinux())
            {
                Credential.CheckPath(directory.FullName, true);
                const string C_LabFile = "synthetic-acl";
                File.WriteAllText(C_LabFile, "synthetic-permission-check");
                File.SetUnixFileMode(C_LabFile, UnixFileMode.UserRead);
                Check(Credential.Read(C_LabFile) == "synthetic-permission-check");
                File.SetUnixFileMode(C_LabFile, UnixFileMode.UserRead | UnixFileMode.GroupRead);
                try { Credential.Read(C_LabFile); throw new InvalidDataException(); }
                catch (UnauthorizedAccessException) { Console.WriteLine("credential descriptor and broad group refusal ok"); }
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var backup = Backup.Read(JsonSerializer.Serialize(new { status = "success", attempted = now, data = now - 21600, verified = now }),
                now, now, now + 60, true);
            Check(backup.Deployment == "시간 조건 미충족" && Admin.Panel("backup", backup, true, null, false).Embed.Fields.Length == 6);
            Console.WriteLine("admin backup ok");
            using var database = Database.CreateFixture(directory);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70 + 3 * _rounds));
            await VerifyIsolationAsync(directory, database, timeout.Token);
            await RelayAsync(_relay, timeout.Token);
            var settings = new Settings(1, new Dictionary<long, long>(), new Dictionary<long, long>());
            var community = new Community(database, settings, TimeProvider.System);
            using (var voice = new Voice(database, settings, TimeProvider.System))
            {
                await voice.StartAsync(timeout.Token);
                for (int i = 0; i < 50; i++)
                {
                    string stream = $"synthetic-{i}";
                    await voice.ReadyAsync(stream, [new(7, 3, 10, false)], timeout.Token);
                    voice.SetDisconnected();
                    Check(await voice.HandleAsync(stream, 10, new(7, 3, 11, false), timeout.Token));
                    voice.SetResumed();
                    Check(!await voice.HandleAsync(stream, 10, new(7, 3, null, false), timeout.Token));
                    Check(await voice.HandleAsync(stream, 11, new(7, 3, null, false), timeout.Token));
                }
                await voice.StopAsync(timeout.Token);
                Console.WriteLine("50 synthetic voice session cycles ok");
            }
            using var self = Process.GetCurrentProcess();
            var start = self.TotalProcessorTime;
            int sum = 0;
            for (int i = 0; i < 300000; i++)
            {
                sum += new Member(1, Member.GetTextXp("테스트 채팅 🎵! 가각"), i % 3600).Level;
            }
            Console.WriteLine($"policy sum {sum} cpu {(self.TotalProcessorTime - start).TotalMilliseconds}ms");
            var times = new double[_rounds];
            for (int i = 0; i < _rounds; i++)
            {
                await CheckAudioAsync(timeout.Token);
                long tick = Stopwatch.GetTimestamp();
                Check(await community.HandleMessageAsync(7, 2, 3, i + 1, "가각", DateTimeOffset.UtcNow, false, timeout.Token));
                Check(community.GetRanking(7).Single().Xp == (i + 1) * 5);
                times[i] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if (i == 0 || i % 30 == 29 || i == _rounds - 1)
                {
                    self.Refresh();
                    Console.WriteLine($"round {i + 1} rss {self.WorkingSet64} handles {self.HandleCount}{GetNativeUsage()} cpu_ms {(self.TotalProcessorTime - start).TotalMilliseconds} gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
                }
                await Task.Delay(500, timeout.Token);
            }
            // Separate delayed finalizer cleanup from the unforced samples above.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            self.Refresh();
            Console.WriteLine($"after finalizers rss {self.WorkingSet64} handles {self.HandleCount}{GetNativeUsage()}");
            Array.Sort(times);
            Console.WriteLine($"db_ms p50 {times[_rounds / 2]:F3} p99 {times[_rounds * 99 / 100]:F3} max {times.Last():F3}");
            return 0;
        }
        catch (Exception error)
        {
            Console.WriteLine($"lab failure {error.GetType().Name} {new StackTrace(error, true).GetFrames().LastOrDefault(_x => _x.GetFileName()?.EndsWith("Lab.cs") == true)?.GetFileLineNumber()}");
            return 1;
        }
        finally
        {
            Environment.CurrentDirectory = original;
            directory.Delete(true);
        }
    }
}
