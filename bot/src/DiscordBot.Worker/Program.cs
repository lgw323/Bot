using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DiscordBot.Worker;

internal static class Program
{
    internal static void ReserveAudioWorkers()
    {
        // On a one-core cgroup the default pool may serialize both 20 ms writers
        // behind the first synchronous JSON, SQLite or native initialization.
        ThreadPool.GetMinThreads(out int workers, out int io);
        if (workers < 4) { ThreadPool.SetMinThreads(4, io); }
    }

    internal static IHost CreateHost(Database _database, Settings _settings, TestServer? _test = null, CodexRoute? _codex = null, Action<DiscordSocketConfig>? _trialTransport = null)
    {
        var site = _test ?? new TestServer();
        if (site.LiveSite && (site.LiveBinding?.Settings != _settings || site.Combined || site.Enabled || _codex != null || _trialTransport != null))
        { throw new UnauthorizedAccessException(); }
        if (site.LiveSite || site.Combined)
        {
            ReserveAudioWorkers();
            _settings.Servers = new GuildSettings(site.PanelRoot, site.LiveSite ? _settings : _settings with { ManagementGuild = -1 });
        }
        if (site.LiveSite) { _settings.Servers!.Initialize(_database); }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddJsonConsole().SetMinimumLevel(site.Run == null ? LogLevel.Warning : LogLevel.None);
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
        builder.Services.AddSystemd();
        builder.Services.Configure<HostOptions>(_options =>
        {
            _options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
            _options.ShutdownTimeout = TimeSpan.FromSeconds(site.Run == null ? 30 : 90);
        });
        builder.Services.AddSingleton(_database);
        builder.Services.AddSingleton(_settings.Validate());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(site);
        builder.Services.AddSingleton(site.LiveSite
            ? StatusCollector.FromFile(TimeProvider.System, new FileInfo(Path.Combine(site.PanelRoot.FullName, "bot-status.json")),
                new FileInfo(Path.Combine(site.PanelRoot.FullName, "manual-request.json")))
            : StatusCollector.Synthetic(TimeProvider.System));
        builder.Services.AddSingleton<Panel>();
        builder.Services.AddSingleton<Gateway>();
        builder.Services.AddSingleton(_services =>
        {
            var gateway = _services.GetRequiredService<Gateway>();
            var config = new DiscordSocketConfig
            {
                EnableVoiceDaveEncryption = true,
                // The private Windows trial may run on a PC with an unsynchronised clock.
                UseInteractionSnowflakeDate = site.LiveSite || site.Run is not { Options.Personal: true, Options.Faults: true },
                IncludeRawPayloadOnGatewayErrors = false,
                GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages |
                GatewayIntents.MessageContent | GatewayIntents.GuildVoiceStates | (site.LiveSite ? GatewayIntents.GuildMembers : 0),
                AlwaysDownloadUsers = false
            };
            _trialTransport?.Invoke(config);
            var rest = config.RestClientProvider;
            config.RestClientProvider = _url => new ChannelRest(rest(_url));
            var udp = config.UdpSocketProvider;
            config.UdpSocketProvider = () => new MeteredUdp(udp(), gateway.Connecting);
            var provider = config.WebSocketProvider;
            config.WebSocketProvider = () => new GatewaySocket(provider(), gateway);
            return new DiscordSocketClient(config);
        });
        builder.Services.AddSingleton<Diagnostics>();
        builder.Services.AddSingleton<Community>();
        builder.Services.AddSingleton(_services => new CommunityCards(_services.GetRequiredService<TimeProvider>(),
            _logger: _services.GetRequiredService<ILogger<CommunityCards>>()));
        builder.Services.AddSingleton<Commands>();
        builder.Services.AddSingleton<Voice>();
        if (site.LiveSite)
        {
            builder.Services.AddHostedService<HealthServer>();
            builder.Services.AddHostedService<DatabaseHeartbeat>();
        }
        builder.Services.AddHostedService<DiscordAdapter>();
        if (site.LiveSite || site.Combined) { builder.Services.AddHostedService<MusicWorker>(); }
        if (site.LiveBinding is { } binding)
        {
            _codex = new CodexRoute(binding, site.AdminGuild, site.Codex, new DirectoryInfo(Path.Combine(site.PanelRoot.FullName, "codex")));
        }
        if (_codex != null && (_test == null || site.LiveSite) && _codex.Binding.Settings == _settings)
        {
            builder.Services.AddSingleton(_codex);
            builder.Services.AddHostedService<CodexWorker>();
        }
        var host = builder.Build();
        if (site.LiveSite)
        {
            host.Services.GetRequiredService<Diagnostics>().Changed += host.Services.GetRequiredService<Panel>().Enqueue;
        }
        return host;
    }

    public static async Task<int> Main(string[] _args)
    {
        if (_args is ["--idle-lab"] or ["--tree-lab"])
        {
            return await Lab.LifecycleAsync(_args[0] == "--tree-lab");
        }
        if (_args is ["--production"] or ["--check-production-db"])
        {
            try
            {
                if (_args[0] == "--check-production-db")
                {
                    using var check = Database.OpenExisting(ProductionSite.C_Database);
                    return 0;
                }
                var site = ProductionSite.Load();
                using var lease = new FileStream(Path.Combine(site.PanelRoot.FullName, "csharp.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                using var db = Database.OpenExisting(ProductionSite.C_Database);
                using var production = CreateHost(db, site.LiveBinding!.Settings, site);
                await production.RunAsync();
                return Environment.ExitCode;
            }
            catch (Exception error)
            {
                var frame = new System.Diagnostics.StackTrace(error, true).GetFrames()
                    .FirstOrDefault(_f => _f.GetMethod()?.DeclaringType?.Assembly == typeof(Program).Assembly);
                Console.Error.WriteLine($"운영 설정·권한 또는 실행 실패 {error.GetType().Name} {frame?.GetMethod()?.Name}:{frame?.GetFileLineNumber()}");
                return 1;
            }
        }
        if (_args is ["--command-preview"])
        {
            try
            {
                if (!Console.IsInputRedirected) { return 2; }
                var line = Console.ReadLine();
                if (line is not { Length: > 0 and <= 65536 }) { return 2; }
                var remote = System.Text.Json.JsonSerializer.Deserialize<Registration.Remote[]>(line) ?? throw new InvalidDataException();
                foreach (var change in Registration.Preview(remote.FirstOrDefault()?.App ?? 1, remote))
                { Console.WriteLine($"{change.Action} /{change.Name}"); }
                return 0;
            }
            catch (Exception) { return 2; }
        }
        if (_args is ["--music-probe", var python]) { return await MusicSource.ProbeAsync(python); }
        if (_args is ["--music-lab", var cycles] && int.TryParse(cycles, out int n) && n is >= 0 and <= 360)
        {
            return await Lab.MusicAsync(n);
        }
        if (_args is ["--lab", var relay, var rounds] && int.TryParse(rounds, out int count) && count is >= 1 and <= 600)
        {
            return await Lab.RunAsync(Path.GetFullPath(relay), count);
        }
        if (_args is ["--bot-only"])
        {
            return await BotOnly.RunAsync();
        }
        if (_args is ["--check-inspection"] or ["--inspect-discord"] or ["--inspect-resume"])
        {
            return await Inspection.RunAsync(_args[0] != "--check-inspection", _args[0] == "--inspect-resume");
        }
        bool guide = _args is ["--guide-offline"] or ["--guide-check"] or ["--guide-browser"];
        bool combined = guide || _args is ["--combined-discord-test"];
        bool liveTest = combined && !guide || _args is ["--private-discord-test"];
        bool offline = guide || _args is ["--check-trial"];
        if (!liveTest && !offline && _args is not ["--self-test"])
        {
            return 2;
        }
        string previous = Environment.CurrentDirectory;
        var directory = Directory.CreateTempSubdirectory("bot-test-");
        try
        {
            using var database = Database.CreateFixture(directory);
            if (liveTest || offline)
            {
                if (!OperatingSystem.IsWindows() || !Console.IsInputRedirected ||
                    liveTest && Console.ReadLine() != (combined ? "APPROVED_PRIVATE_PHASE10" : "APPROVED_SHARED_TRIAL"))
                {
                    return 2;
                }
                var site = TestServer.Parse(Console.ReadLine() ?? "");
                if (combined && (!site.Relay || !site.Register || site.Rounds != 0)) { return 2; }
                if (liveTest && !TrialRun.PinnedChannel(site.Codex)) { return 2; }
                if (combined && typeof(Program).Assembly.GetManifestResourceInfo("Trial.html") == null) { return 2; }
                site.Combined = combined;
                Environment.CurrentDirectory = directory.FullName;
                using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(combined ? TrialRun.C_Minutes : 20));
                if (combined)
                {
                    var options = guide ? new TrialOptions { Original = 100000000000000066, Codex = true, Faults = true, Watch = true }
                        : System.Text.Json.JsonSerializer.Deserialize<TrialOptions>(Console.ReadLine() ?? "")!;
                    var key = guide ? new byte[32] : Convert.FromBase64String(Console.ReadLine() ?? "");
                    string pythonPath = guide ? "" : Console.ReadLine() ?? "";
                    var reports = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DiscordBot-Trial65", "phase10"));
                    site.State = directory.CreateSubdirectory("panels");
                    _ = new TrialRun(site, options, guide, reports.FullName, key, pythonPath);
                }
                await site.SeedAsync(database, stop.Token);
                if (site.Rounds > 0 || offline || combined)
                {
                    Lab.Native(true);
                    var sodium = System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libsodium.dll"));
                    try
                    {
                        _ = System.Runtime.InteropServices.NativeLibrary.GetExport(sodium, "crypto_aead_xchacha20poly1305_ietf_encrypt");
                    }
                    finally
                    {
                        System.Runtime.InteropServices.NativeLibrary.Free(sodium);
                    }
                    await Lab.CheckAudioAsync(stop.Token);
                }
                async Task RunTrialAsync(string? _key)
                {
                    site.ControlKey = _key;
                    using var trial = CreateHost(database, site.Settings, site);
                    if (site.Run is { } run)
                    {
                        await run.RunAsync(trial, stop, _args[0]);
                        return;
                    }
                    if (offline)
                    {
                        _ = trial.Services.GetRequiredService<Panel>();
                        if (trial.Services.GetRequiredService<Community>().GetRanking((long)site.Guild).Count != 3)
                        {
                            throw new InvalidDataException();
                        }
                        Console.WriteLine("오프라인 설정 · 합성 DB · DAVE 초기화 · FFmpeg → Opus 50프레임 확인");
                        if (_key != null)
                        {
                            Console.WriteLine("격리 Watch 서명 상태 확인");
                        }
                        return;
                    }
                    site.PanelRoot.Create();
                    using var lease = new FileStream(Path.Combine(site.PanelRoot.FullName, "trial.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    await trial.RunAsync(stop.Token);
                }
                if (site.Relay)
                {
                    await Lab.RelayAsync(Path.Combine(AppContext.BaseDirectory, "watch", "WatchRelay.dll"), stop.Token, RunTrialAsync);
                }
                else
                {
                    await RunTrialAsync(null);
                }
                return Environment.ExitCode;
            }
            using var host = CreateHost(database, new Settings(1, new Dictionary<long, long>(), new Dictionary<long, long>()));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StartAsync(timeout.Token);
            var community = host.Services.GetRequiredService<Community>();
            bool ok = await community.HandleMessageAsync(7, 2, 3, 4, "가각", DateTimeOffset.UtcNow, false, timeout.Token);
            await host.StopAsync(timeout.Token);
            return ok && community.GetProfile(7, 2).Xp == 5 && Commands.GetCommands().Length == 5 ? 0 : 1;
        }
        catch (Exception error)
        {
            if (liveTest || offline)
            {
                Console.Error.WriteLine("시험 준비 또는 실행 실패 · 설정과 실행 파일을 확인하세요.");
                return 1;
            }
            using var logger = LoggerFactory.Create(_log => _log.AddJsonConsole());
            new Diagnostics(logger.CreateLogger<Diagnostics>(), TimeProvider.System).Report(error, Operation.Startup, Guid.NewGuid());
            return 1;
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            directory.Delete(true);
        }
    }
}
