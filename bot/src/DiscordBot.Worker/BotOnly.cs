using Discord;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// Separate, explicit consent from metadata inspection. Only the explicit Links mode subscribes to text messages. No production DB or service access.
internal static class BotOnly
{
    internal static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows() || !Console.IsInputRedirected)
        {
            return 2;
        }
        string? scope = Console.ReadLine();
        if (scope is not ("APPROVED_VOICE_TONE" or "APPROVED_MUSIC_AUTO" or "APPROVED_MUSIC_LISTEN" or "APPROVED_MUSIC_LINKS" or "APPROVED_VOICE_RESUME" or "APPROVED_EMPTY_VOICE" or "APPROVED_SAMPLES" or "APPROVED_SAMPLES_AND_EMPTY_VOICE"))
        {
            return 2;
        }
        bool music = scope is "APPROVED_MUSIC_AUTO" or "APPROVED_MUSIC_LISTEN" or "APPROVED_MUSIC_LINKS";
        bool listen = scope is "APPROVED_MUSIC_LISTEN" or "APPROVED_MUSIC_LINKS";
        string python = music ? Console.ReadLine() ?? "" : "";
        ulong listener = 0;
        bool tone = scope == "APPROVED_VOICE_TONE";
        if ((listen || tone) && (!ulong.TryParse(Console.ReadLine(), out listener) || listener < 10000000000000000)) { return 2; }
        bool voice = scope != "APPROVED_SAMPLES";
        bool samples = scope is "APPROVED_SAMPLES" or "APPROVED_SAMPLES_AND_EMPTY_VOICE";
        bool resume = scope == "APPROVED_VOICE_RESUME";
        GatewaySocket? transport = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(listen ? 17 : 4));
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        try
        {
            var site = TestServer.ReadOnly(Console.ReadLine() ?? "");
            var config = Inspection.Config();
            var rest = config.RestClientProvider;
            config.RestClientProvider = _url => new ChannelRest(rest(_url));
            var audio = new VoiceTrial();
            var guard = new EmptyVoice(site, abort, listener);
            if (scope == "APPROVED_MUSIC_LINKS") { config.GatewayIntents |= GatewayIntents.GuildMessages | GatewayIntents.MessageContent; }
            if (voice)
            {
                Lab.Native(true);
                config.GatewayIntents |= GatewayIntents.GuildVoiceStates;
                config.EnableVoiceDaveEncryption = true;
                var udp = config.UdpSocketProvider;
                config.UdpSocketProvider = () => new MeteredUdp(udp(), audio);
                var ws = config.WebSocketProvider;
                config.WebSocketProvider = () => transport = new GatewaySocket(ws(), guard.InspectAsync, audio);
            }
            using var client = new DiscordSocketClient(config);
            Task StopAsync(Exception _error)
            {
                abort.Cancel();
                return Task.CompletedTask;
            }
            client.Disconnected += StopAsync;
            try
            {
                return await Inspection.CheckAsync(client, site, abort.Token, _exercise: async (_guild, _token) =>
                {
                    ulong[] ids = [site.General, site.Music, site.AdminChannel, site.VoiceChannel, site.MoveChannel];
                    ulong? category = _guild.GetTextChannel(site.General)?.CategoryId;
                    bool Safe() => !_token.IsCancellationRequested && category.HasValue && client.CurrentUser?.Id == site.App &&
                        client.Guilds.Count == 1 && client.GetGuild(site.Guild) == _guild && !_guild.CurrentUser.GuildPermissions.Administrator &&
                        ids.All(_id => _guild.GetChannel(_id) is SocketTextChannel c && c.CategoryId == category &&
                        c.GetType() == (site.IsVoice(_id) ? typeof(SocketVoiceChannel) : typeof(SocketTextChannel)));
                    if (!Safe())
                    {
                        throw new UnauthorizedAccessException();
                    }
                    if (samples)
                    {
                        await new GuildSamples(client, site, Safe).RunAsync(_token);
                        if ((await client.Rest.GetGuildApplicationCommands(site.Guild, options: new RequestOptions
                        {
                            Timeout = 15000,
                            RetryMode = RetryMode.RetryRatelimit,
                            CancelToken = _token
                        })).Count != 0)
                        {
                            throw new InvalidDataException();
                        }
                        Console.WriteLine("지정 서버 시험 명령 정리 후 0건 확인");
                    }
                    if (tone)
                    {
                        await audio.ListenAsync(_guild, site, listener, () => Safe() && guard.CanPlay(_guild), _token);
                    }
                    else if (music)
                    {
                        await MusicTrial.RunAsync(client, _guild, site, audio, listener, python, () => Safe() && guard.CanPlay(_guild), _token);
                    }
                    else if (resume)
                    {
                        await audio.ResumeAsync(_guild, site, () => Safe() && guard.CanPlay(_guild),
                            () => transport!.InterruptAsync(true), _token);
                    }
                    else if (voice)
                    {
                        await audio.ExerciseAsync(client, site, 2, () => Safe() && guard.CanPlay(_guild), _token);
                    }
                }) ? 0 : 1;
            }
            finally
            {
                client.Disconnected -= StopAsync;
            }
        }
        catch (Discord.Net.HttpException error)
        {
            Console.Error.WriteLine($"Discord HTTP {(int)error.HttpCode} · {error.DiscordCode} · 요청 중단");
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("참여자 감지, 연결 종료 또는 시간 제한으로 중단");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"단독 시험 중단 · {error.GetType().Name} · {new System.Diagnostics.StackTrace(error, true).GetFrames().FirstOrDefault(_f => _f.GetFileName()?.StartsWith("/bot/", StringComparison.Ordinal) == true)?.GetFileLineNumber()}");
        }
        return 1;
    }
}
