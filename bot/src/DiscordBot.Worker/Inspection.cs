using Discord;
using System.Text.Json;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// Intentionally independent of the hosted adapter, database, jobs and outbound actions.
internal static class Inspection
{
    internal static DiscordSocketConfig Config() => new()
    {
        GatewayIntents = GatewayIntents.Guilds,
        AlwaysDownloadUsers = false,
        AlwaysDownloadDefaultStickers = false,
        MessageCacheSize = 0,
        IncludeRawPayloadOnGatewayErrors = false
    };

    internal static async Task<int> RunAsync(bool _connect, bool _resume)
    {
        if (!OperatingSystem.IsWindows() || !Console.IsInputRedirected ||
            _connect && Console.ReadLine() != "APPROVED_METADATA_ONLY")
        {
            return 2;
        }
        try
        {
            var site = TestServer.ReadOnly(Console.ReadLine() ?? "");
            if (!_connect)
            {
                Console.WriteLine("시험 앱 번호와 토큰 형식 일치 · 실제 인증 전");
                return 0;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var config = Config();
            ResumeCheck? probe = _resume ? new(config) : null;
            using var client = new DiscordSocketClient(config);
            bool ok = await CheckAsync(client, site, timeout.Token, probe);
            Console.WriteLine("조회 세션 종료");
            return ok ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("조회 시간 초과 · 네트워크를 확인하세요.");
        }
        catch (Discord.Net.HttpException error)
        {
            Console.Error.WriteLine($"Discord HTTP {(int)error.HttpCode} · 시험 앱 인증과 초대 상태를 확인하세요.");
        }
        catch (Exception)
        {
            Console.Error.WriteLine("시험 앱 ID, 토큰, 단일 서버 가입 및 권한을 확인하세요.");
        }
        return 1;
    }

    internal static async Task<bool> CheckAsync(DiscordSocketClient _client, TestServer _site, CancellationToken _token, ResumeCheck? _probe = null,
        Func<SocketGuild, CancellationToken, Task>? _exercise = null)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task OnReadyAsync()
        {
            ready.TrySetResult();
            return Task.CompletedTask;
        }
        _client.Ready += OnReadyAsync;
        try
        {
            var options = new RequestOptions { Timeout = 5000, RetryMode = RetryMode.AlwaysFail, CancelToken = _token };
            await _client.LoginAsync(TokenType.Bot, _site.Secret).WaitAsync(_token);
            if ((await _client.GetApplicationInfoAsync(options)).Id != _site.App)
            {
                throw new UnauthorizedAccessException();
            }
            var guilds = await _client.Rest.GetGuildSummariesAsync(1, 2, options).FlattenAsync();
            if (guilds.Count() != 1 || guilds.Single().Id != _site.Guild)
            {
                Console.Error.WriteLine("허용 서버 한 곳에만 가입한 시험 앱이 필요합니다.");
                return false;
            }
            Console.WriteLine("시험 앱 인증 · 지정 서버 확인");
            await _client.StartAsync().WaitAsync(_token);
            await ready.Task.WaitAsync(_token);
            if (_client.CurrentUser?.Id != _site.App || _client.Guilds.Count != 1 ||
                _client.GetGuild(_site.Guild) is not { } guild || guild.CurrentUser is not { } me)
            {
                throw new UnauthorizedAccessException();
            }
            if (me.GuildPermissions.Administrator)
            {
                Console.Error.WriteLine("시험 봇에 관리자 권한이 있어 중단합니다.");
                return false;
            }
            Console.WriteLine(_exercise == null ? "Gateway READY · 서버 정보만 구독" : "Gateway READY · 봇 단독 시험");
            bool ok = true;
            var channels = new[] { ("일반", _site.General), ("음악", _site.Music), ("시험 로그", _site.AdminChannel),
                ("음성 A", _site.VoiceChannel), ("음성 B", _site.MoveChannel) };
            foreach (var (label, id) in channels)
            {
                bool voice = _site.IsVoice(id);
                if (guild.GetChannel(id) is not SocketTextChannel channel ||
                    channel.GetType() != (voice ? typeof(SocketVoiceChannel) : typeof(SocketTextChannel)))
                {
                    Console.WriteLine($"{label} · 채널이 없거나 종류가 다릅니다.");
                    ok = false;
                    continue;
                }
                var p = me.GetPermissions(channel);
                string Mark(bool _flag) => _flag ? "가능" : "불가";
                string details = voice ? $"연결 {Mark(p.Connect)} · 말하기 {Mark(p.Speak)}" :
                    $"보내기 {Mark(p.SendMessages)} · 임베드 {Mark(p.EmbedLinks)} · 기록 {Mark(p.ReadMessageHistory)}";
                Console.WriteLine($"{label} · 보기 {Mark(p.ViewChannel)} · {details}");
            }
            if (ok && _probe != null)
            {
                var targets = channels.Select(_x => (SocketTextChannel)guild.GetChannel(_x.Item2)).ToArray();
                bool grouped = targets[0].CategoryId.HasValue && targets.All(_c => _c.CategoryId == targets[0].CategoryId);
                int restricted = targets.Count(_c => _c.GetPermissionOverwrite(guild.EveryoneRole)?.ViewChannel == PermValue.Deny);
                Console.WriteLine($"공통 카테고리 {grouped} · everyone 명시 보기 거부 {restricted}/5");
                var globals = await _client.Rest.GetGlobalApplicationCommands(options: options);
                var local = await _client.Rest.GetGuildApplicationCommands(_site.Guild, options: options);
                Console.WriteLine($"시험 앱 명령 · 전역 {globals.Count} · 지정 서버 {local.Count}");
                await _probe.ReconnectAsync(_client, _token);
                ok = _client.Guilds.Count == 1 && _client.GetGuild(_site.Guild) != null && _client.CurrentUser?.Id == _site.App;
            }
            if (ok && _exercise != null)
            {
                await _exercise(guild, _token);
            }
            return ok;
        }
        finally
        {
            _client.Ready -= OnReadyAsync;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _client.StopAsync().WaitAsync(timeout.Token);
                // The SDK may finish StopAsync before publishing the final socket state.
                while (_client.ConnectionState == ConnectionState.Disconnecting)
                {
                    await Task.Delay(10, timeout.Token);
                }
            }
            finally
            {
                await _client.LogoutAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}

internal sealed class ResumeCheck
{
    private GatewaySocket? M_Transport;
    private readonly TaskCompletionSource<string> M_Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool M_Armed;
    private long M_Sequence = -1;
    private int M_Duplicates;
    private int M_Gaps;
    internal ResumeCheck(DiscordSocketConfig _config)
    {
        var provider = _config.WebSocketProvider;
        _config.WebSocketProvider = () => M_Transport = new GatewaySocket(provider(), ObserveAsync, null);
    }

    internal Task ObserveAsync(string _frame)
    {
        using var doc = JsonDocument.Parse(_frame);
        var root = doc.RootElement;
        if (root.GetProperty("op").GetInt32() == 0)
        {
            var kind = root.GetProperty("t").GetString();
            var seq = root.GetProperty("s").GetInt64();
            if (kind == "READY")
            {
                M_Sequence = seq;
            }
            else if (seq <= M_Sequence)
            {
                M_Duplicates++;
            }
            else
            {
                if (seq != M_Sequence + 1)
                {
                    M_Gaps++;
                }
                M_Sequence = seq;
            }
            if (M_Armed && kind is "READY" or "RESUMED")
            {
                M_Result.TrySetResult(kind);
            }
        }
        return Task.CompletedTask;
    }

    internal async Task ReconnectAsync(DiscordSocketClient _client, CancellationToken _token)
    {
        if (M_Transport == null || M_Sequence < 0 || M_Armed)
        {
            throw new InvalidOperationException();
        }
        await Task.Delay(1200, _token);
        long before = M_Sequence;
        M_Armed = true;
        Console.WriteLine($"시험 소켓 1회 단절 · 직전 원순번 {before}");
        await M_Transport.InterruptAsync().WaitAsync(_token);
        string result = await M_Result.Task.WaitAsync(_token);
        while (_client.ConnectionState != ConnectionState.Connected)
        {
            await Task.Delay(100, _token);
        }
        Console.WriteLine($"재연결 {result} · 원순번 {M_Sequence} · 중복 또는 역순 {M_Duplicates} · 간격 누락 {M_Gaps}");
    }
}
