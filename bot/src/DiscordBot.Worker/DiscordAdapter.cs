using Discord;
using Microsoft.Extensions.Hosting;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// One gateway serves the approved guilds. The trial uses one guild and synthetic member identities.
internal sealed partial class DiscordAdapter(DiscordSocketClient _client, Community _community, Commands _commands,
    Settings _settings, Diagnostics _diagnostics, Voice _voice, TimeProvider _clock, Gateway _gateway,
    TestServer _site, Panel _panel, Database _database, IHostApplicationLifetime _lifetime, CommunityCards _cards) : BackgroundService
{
    private readonly Receipts M_Receipts = new(_clock);
    private CancellationToken M_Shutdown;
    private readonly Registration M_Registration = new();
    private DateTimeOffset M_NextCheck;
    private long M_Connection = -1;

    private async Task RegisterAsync()
    {
        if (!_site.LiveSite || _site.CommandsReady || M_Connection == _gateway.Connection && _clock.GetUtcNow() < M_NextCheck) { return; }
        M_Connection = _gateway.Connection;
        try
        {
            await M_Registration.VerifyAsync(_site, _client, M_Shutdown);
            if (M_Connection != _gateway.Connection) { _site.CommandsReady = false; }
        }
        catch (Exception error) when (!M_Shutdown.IsCancellationRequested)
        {
            M_NextCheck = _clock.GetUtcNow().AddMinutes(error is InvalidDataException or UnauthorizedAccessException ? 30 : 2);
            _diagnostics.Report(error, Operation.Command, Guid.NewGuid(), Recovery.Uncertain);
        }
    }

    private bool AcceptAdmin(SocketMessageComponent _click) =>
        Accept(_click, _site.AdminChannel) || Accept(_click, _site.PanelChannel);
    private readonly InteractionTasks M_Tasks = new(_error => _diagnostics.Report(_error, Operation.Command, Guid.NewGuid()));

    private Task DispatchAsync(Func<Task> _work)
    {
        if (!M_Shutdown.IsCancellationRequested && !M_Tasks.Submit(_work))
        {
            _diagnostics.Report(new InvalidOperationException("capacity"), Operation.Command, Guid.NewGuid(), Recovery.Uncertain);
        }
        return Task.CompletedTask;
    }

    private bool Accept(SocketInteraction _event, ulong _channel) =>
        _site.Run?.Options.Recover != true && _gateway.Live && _site.Allows(_event.GuildId, _event.ChannelId, _channel) &&
        _site.Alias(_event.User.Id) != 0 && _site.Safe(_client);

    private bool AcceptCommand(SocketSlashCommand _command)
    {
        if (!_site.LiveSite) { return Accept(_command, _site.General); }
        if (!_gateway.Live || !_site.CommandsReady || !_site.Online(_client) || _command.User.IsBot ||
            (_command.Data.Name != "설정" && !_site.InGuild(_command.GuildId)) || _command.Channel is not SocketGuildChannel channel ||
            channel.Guild.Id != _command.GuildId || channel.Id == _site.Codex) { return false; }
        return true;
    }

    private Task QueueCommandAsync(SocketSlashCommand _command) =>
        AcceptCommand(_command) ? DispatchAsync(() => HandleCommandAsync(_command)) : Task.CompletedTask;
    private Task QueueClickAsync(SocketMessageComponent _click) =>
        _click.Data.CustomId.StartsWith("settings:", StringComparison.Ordinal) ? DispatchAsync(() => ConfigureAsync(_click)) :
        AcceptAdmin(_click) ? DispatchAsync(() => HandleClickAsync(_click)) : Task.CompletedTask;
    private Task QueueModalAsync(SocketModal _modal) =>
        Accept(_modal, _site.PanelChannel) ? DispatchAsync(() => HandleModalAsync(_modal)) : Task.CompletedTask;

    private async Task HandleClickAsync(SocketMessageComponent _click)
    {
        if (!AcceptAdmin(_click) || !M_Receipts.Claim(_click.Id, _click.CreatedAt))
        {
            return;
        }
        try
        {
            if (!_panel.ClaimRequest(_click.Id)) { return; }
            await _panel.ClickAsync(_click, M_Shutdown);
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Admin, Guid.NewGuid());
        }
    }

    private async Task HandleModalAsync(SocketModal _modal)
    {
        if (Accept(_modal, _site.PanelChannel) && M_Receipts.Claim(_modal.Id, _modal.CreatedAt))
        {
            try
            {
                if (!_panel.ClaimRequest(_modal.Id)) { return; }
                await _panel.ModalAsync(_modal, M_Shutdown);
            }
            catch (Exception error)
            {
                _diagnostics.Report(error, Operation.Admin, Guid.NewGuid());
            }
        }
    }

    private async Task ProbeVoiceAsync()
    {
        try
        {
            await _gateway.AudioProbe.RunAsync(_client, _site, _gateway, M_Shutdown);
        }
        catch (OperationCanceledException) when (M_Shutdown.IsCancellationRequested)
        {
            Console.WriteLine("음성 시험 취소");
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Audio, Guid.NewGuid());
            Console.WriteLine("음성 시험 중단 · 청취 미판정");
        }
    }

    private Task HandleDisconnectedAsync(Exception _error)
    {
        _gateway.Disconnect(_error);
        return Task.CompletedTask;
    }

    private async Task HandleReadyAsync()
    {
        try
        {
            if (_site.LiveSite)
            {
                if (!_site.Online(_client)) { throw new UnauthorizedAccessException(); }
                var known = _client.Guilds.Where(_g => _g.Id == _site.AdminGuild || _site.InGuild(_g.Id)).ToArray();
                if (known.Length != 0)
                {
                    // Never await a member chunk on the gateway dispatch thread.
                    await DispatchAsync(() => _client.DownloadUsersAsync(known).WaitAsync(TimeSpan.FromSeconds(25), M_Shutdown));
                }
            }
            else
            {
                if (_client.CurrentUser.Id != _site.App || !_site.GuildsAllowed(_client.Guilds.Select(_g => _g.Id)) || _client.GetGuild(_site.Guild) == null)
                {
                    throw new UnauthorizedAccessException();
                }
                var options = new RequestOptions { CancelToken = M_Shutdown, Timeout = 5000, RetryMode = RetryMode.AlwaysFail };
                if (_site.Run != null)
                {
                    await _site.Run.CheckAsync(_client, options);
                }
                else
                {
                    var production = await _client.Rest.GetGuildUserAsync(_site.Guild, _site.Production, options);
                    if (production?.IsBot != true || (await _client.Rest.GetGlobalApplicationCommands(options: options)).Count != 0)
                    {
                        throw new UnauthorizedAccessException();
                    }
                    _site.ProductionRoles = production.RoleIds;
                }
                if (!_site.Safe(_client))
                {
                    _gateway.Disconnect();
                    Console.WriteLine("시험 서버·앱·채널 권한 검사 실패. 연결을 종료합니다.");
                    Environment.ExitCode = 1;
                    _lifetime.StopApplication();
                    return;
                }
            }
            var members = _client.Guilds.Where(_guild => _settings.AwardsXp((long)_guild.Id)).SelectMany(_guild => _guild.VoiceChannels).Where(_c => _site.IsVoice(_c.Id))
                .SelectMany(_channel => _channel.ConnectedUsers.Where(_user => !_user.IsBot && _site.Alias(_user.Id) > 0)
                    .Select(_user => new Presence(checked((long)_channel.Guild.Id), _site.Alias(_user.Id),
                        checked((long)_channel.Id), _user.IsMuted || _user.IsDeafened || _user.IsSelfMuted || _user.IsSelfDeafened)))
                .ToArray();
            await _gateway.SeedAsync(members);
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Voice, Guid.NewGuid());
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
        }
    }

    private async Task HandleMessageAsync(SocketMessage _message)
    {
        try
        {
            if (_site.Run?.Options.Recover != true && _gateway.Live && _message.Channel is SocketGuildChannel channel &&
                (_site.LiveSite ? _site.InGuild(channel.Guild.Id) : _site.Allows(channel.Guild.Id, channel.Id, _site.General) ||
                _site.Allows(channel.Guild.Id, channel.Id, _site.Music)) && _site.Online(_client) && !_message.Author.IsBot && _site.Alias(_message.Author.Id) > 0)
            {
                await _community.HandleMessageAsync(checked((long)channel.Guild.Id), _site.Alias(_message.Author.Id),
                    checked((long)channel.Id), checked((long)_message.Id), _message.Content, _message.Timestamp,
                    _message.Author.IsBot, M_Shutdown);
                if ((_site.LiveSite && channel.Id != _site.Codex || channel.Id == _site.General) && Registration.IsHelp(_message.Content, _site.App))
                {
                    await DispatchAsync(async () =>
                    {
                        if (!_gateway.Live || !_site.Online(_client) || _site.LiveSite && !_site.InGuild(channel.Guild.Id)) { return; }
                        try
                        {
                            var help = await _message.Channel.SendMessageAsync(embed: Registration.Help(_site.Enabled, _site.Combined, _site.Run?.Options.Media == true), allowedMentions: AllowedMentions.None,
                                options: new RequestOptions { CancelToken = M_Shutdown, Timeout = 2000, RetryMode = RetryMode.AlwaysFail });
                            _site.Run?.Own(help);
                            _site.Run?.Mark("help");
                        }
                        catch (Exception error) { _diagnostics.Report(error, Operation.Command, Guid.NewGuid()); }
                    });
                }
            }
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Message, Guid.NewGuid());
        }
    }

    private async Task HandleCommandAsync(SocketSlashCommand _command)
    {
        string name = _command.Data.Name;
        if (_site.Enabled && name.StartsWith("시험-", StringComparison.Ordinal)) { name = name[3..]; }
        else if (!_site.LiveSite) { return; }
        if (!AcceptCommand(_command)) { return; }
        if (name == "설정" && AcceptCommand(_command))
        {
            await ConfigureAsync(_command);
            return;
        }
        if (_site.LiveSite && _command.GuildId is ulong id && _settings.Servers?.Get((long)id) is { Approved: true } row)
        {
            if (name.StartsWith("생일", StringComparison.Ordinal) && !row.Birthdays || name == "시청" && !_site.AllowsWatch(id, _command.ChannelId))
            {
                await _command.RespondAsync("이 채널에서 사용할 수 없는 기능입니다. 서버 관리자에게 /설정 확인을 요청하세요.", ephemeral: true);
                return;
            }
        }
        if (_site.LiveSite && name == "재생")
        {
            long target = _settings.Servers!.Get((long)_command.GuildId!.Value).Player;
            if (_command.ChannelId != (ulong)target || !_site.Players.ContainsKey(_command.GuildId.Value))
            {
                try
                {
                    var message = target == 0 || _client.GetGuild(_command.GuildId.Value)?.GetTextChannel((ulong)target) is not { } text ||
                        !DiscordBinding.Allows(text.Guild.CurrentUser.GetPermissions(text), false) || _command.User is not SocketGuildUser caller || !caller.GetPermissions(text).ViewChannel
                        ? "음악 채널이나 권한을 확인해 주세요. 서버 관리자는 /설정에서 변경할 수 있습니다."
                        : _command.ChannelId != (ulong)target ? $"노래 명령어는 <#{target}> 채널에서만 사용할 수 있습니다." : "음악 재생을 준비하고 있습니다.";
                    await _command.RespondAsync(message, ephemeral: true, allowedMentions: AllowedMentions.None,
                        options: new RequestOptions { CancelToken = M_Shutdown, Timeout = 2000, RetryMode = RetryMode.AlwaysFail });
                }
                catch (Exception error) { _diagnostics.Report(error, Operation.Command, Guid.NewGuid()); }
            }
            return;
        }
        if (!AcceptCommand(_command) ||
            !M_Receipts.Claim(_command.Id, _command.CreatedAt) || name is not ("시청" or "내정보" or "랭킹" or "생일등록" or "생일삭제" or "생일목록"))
        {
            return;
        }
        try
        {
            if (name == "시청")
            {
                if (!_panel.ClaimRequest(_command.Id)) { return; }
                await _panel.InviteAsync(_command, M_Shutdown);
                return;
            }
            object? Find(string _key) => _command.Data.Options.SingleOrDefault(_x => _x.Name == _key)?.Value;
            var user = Find("user") as SocketGuildUser;
            var guild = _client.GetGuild(_command.GuildId!.Value);
            Person? Identify(SocketGuildUser? _user) => _user == null ? null :
                _site.Enabled ? TestServer.Lookup(_site.Alias(_user.Id)) : DiscordCommunity.Member(_user);
            var caller = Identify(_command.User as SocketGuildUser) ?? throw new UnauthorizedAccessException();
            var request = new Request(name, (long)guild.Id, _site.Enabled ? "개발 시험" : guild.Name,
                caller, _site.Enabled ? TestServer.Lookup : _id => Identify(guild.GetUser((ulong)_id)),
                user?.Guild.Id == guild.Id ? Identify(user) : null, Find("ephemeral") is true,
                Find("month") is long month and >= 1 and <= 12 ? (int)month : 0,
                Find("day") is long day and >= 1 and <= 31 ? (int)day : 0,
                guild.CurrentUser.GetPermissions((SocketGuildChannel)_command.Channel).AttachFiles,
                () => _site.LiveSite && AcceptCommand(_command) && guild.GetUser(_command.User.Id) is { IsBot: false } manager &&
                    (guild.OwnerId == manager.Id || manager.GuildPermissions.Administrator));
            var options = new RequestOptions { CancelToken = M_Shutdown, Timeout = 2000, RetryMode = RetryMode.AlwaysFail };
            long before = _gateway.AudioProbe.Packets;
            _site.Run?.Mark("start." + name);
            await _commands.HandleAsync(request, async _reply =>
            {
                if (!AcceptCommand(_command))
                {
                    throw new UnauthorizedAccessException();
                }
                await DiscordCommunity.RespondAsync(_command, _reply, options, _site.Run);
                if (_reply.File != null && before > 0 && _gateway.AudioProbe.Packets > before) { _site.Run?.Mark("overlap." + name); }
                if (!_reply.Defer) { _site.Run?.Mark((_reply.File != null ? "image." : "reply.") + name); }
            }, M_Shutdown);
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Command, Guid.NewGuid());
        }
    }

    private async Task SendAsync(long _guild, long _channel, List<long> _users, CancellationToken _token)
    {
        if ((_site.LiveSite ? _settings.BirthdayChannel(_guild) != _channel : !_site.Allows((ulong)_guild, (ulong)_channel, _site.General)) || !_site.Online(_client) ||
            _client.GetChannel((ulong)_channel) is not SocketTextChannel channel || channel.Guild.Id != (ulong)_guild)
        {
            throw new InvalidOperationException("channel");
        }
        bool MentionEveryone()
        {
            if (!_site.LiveSite || _settings.Servers?.Get(_guild) is not { Approved: true, Birthdays: true, BirthdayEveryone: true }) { return false; }
            if (channel.Guild.CurrentUser.GetPermissions(channel).MentionEveryone) { return true; }
            _diagnostics.Report(new BirthdayMentionDenied(), Operation.Birthday, Guid.NewGuid());
            return false;
        }
        await DiscordCommunity.CelebrateAsync(channel, _users,
            _site.Enabled ? TestServer.Lookup : _id => DiscordCommunity.Member(channel.Guild.GetUser((ulong)_id)),
            channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles ? _cards : null, _site.Enabled, () => _gateway.Live && _site.Online(_client) && _settings.BirthdayChannel(_guild) == _channel, _token, _everyone: MentionEveryone);
    }

    protected override async Task ExecuteAsync(CancellationToken _stoppingToken)
    {
        M_Shutdown = _stoppingToken;
        _gateway.Shutdown = _stoppingToken;
        _gateway.Permit = () => _site.Online(_client);
        _gateway.IsBot = (_guild, _user) => _client.GetGuild((ulong)_guild)?.GetUser((ulong)_user)?.IsBot;
        try { await _voice.StartAsync(_stoppingToken); }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Startup, Guid.NewGuid());
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
            return;
        }
        _site.Tasks = M_Tasks;
        _client.JoinedGuild += JoinedAsync;
        _client.LeftGuild += LeftAsync;
        _client.Ready += HandleReadyAsync;
        _client.Disconnected += HandleDisconnectedAsync;
        _client.MessageReceived += HandleMessageAsync;
        _client.SlashCommandExecuted += QueueCommandAsync;
        _client.ButtonExecuted += QueueClickAsync;
        _client.ModalSubmitted += QueueModalAsync;
        _client.SelectMenuExecuted += QueueClickAsync;
        if (!_site.LiveSite) { _diagnostics.Changed += _panel.Enqueue; }
        try
        {
            if (_site.Enabled || _site.LiveSite)
            {
                await _client.LoginAsync(TokenType.Bot, _site.Secret);
                if ((await _client.GetApplicationInfoAsync()).Id != _site.App)
                {
                    throw new UnauthorizedAccessException();
                }
                var options = new RequestOptions { CancelToken = _stoppingToken, Timeout = 5000, RetryMode = RetryMode.AlwaysFail };
                if (!_site.LiveSite)
                {
                    var guilds = await _client.Rest.GetGuildSummariesAsync(1, 3, options).FlattenAsync();
                    if (!_site.GuildsAllowed(guilds.Select(_g => _g.Id))) { throw new UnauthorizedAccessException(); }
                }
                await _client.StartAsync();
            }
            var nextProbe = DateTimeOffset.MinValue;
            while (!_stoppingToken.IsCancellationRequested)
            {
                if (!_site.LiveSite && _clock.GetUtcNow() >= nextProbe)
                {
                    await _panel.DatabaseHealth.CheckAsync(_database.ProbeAsync, _stoppingToken);
                    if (_panel.DatabaseHealth.Status == "정상") { _site.LastProbe = _clock.GetUtcNow().ToUnixTimeSeconds(); }
                    nextProbe = _clock.GetUtcNow().AddSeconds(30);
                }
                if (_gateway.Live && !_site.Online(_client))
                {
                    Console.WriteLine("채널 또는 권한 변경 감지. 중단합니다.");
                    Environment.ExitCode = 1;
                    _lifetime.StopApplication();
                    return;
                }
                if (_gateway.Live && _client.ConnectionState == ConnectionState.Connected)
                {
                    if (_site.Run?.Options.Recover == true) { _lifetime.StopApplication(); return; }
                    if (_site.LiveSite) { await RegisterAsync(); }
                    if (_site.Enabled || _site.LiveSite && _site.Safe(_client))
                    {
                        try
                        {
                            if (!_site.Started)
                            {
                                if (_site.Run is { } run)
                                {
                                    await run.SnapshotAsync(_client, _stoppingToken);
                                }
                                await _panel.StartAsync(_stoppingToken);
                                _site.Started = true;
                                if (_site.Enabled) { Console.WriteLine("시험 패널 초기화 완료"); }
                                if (_site.Rounds > 0)
                                {
                                    await DispatchAsync(ProbeVoiceAsync);
                                }
                            }
                            await _panel.TickAsync(_stoppingToken);
                        }
                        catch (Exception error) when (!_stoppingToken.IsCancellationRequested)
                        {
                            _diagnostics.Report(error, Operation.Admin, Guid.NewGuid());
                            if (!_site.Started && _site.Enabled)
                            {
                                Environment.ExitCode = 1;
                                _lifetime.StopApplication();
                                return;
                            }
                        }
                    }
                    foreach (long guild in _site.Run == null ? _settings.Servers?.Active.Where(_r => _r.Announcement > 0 &&
                        _client.GetGuild((ulong)_r.Guild)?.GetTextChannel((ulong)_r.Announcement) is { } text &&
                        text.Guild.CurrentUser is { } me && DiscordBinding.Allows(me.GetPermissions(text), false)).Select(_r => _r.Guild) ?? _settings.Birthdays.Keys : Array.Empty<long>())
                    {
                        try
                        {
                            await _community.NotifyAsync(guild, SendAsync, _stoppingToken);
                        }
                        catch (Exception error) when (!_stoppingToken.IsCancellationRequested)
                        {
                            _diagnostics.Report(error, Operation.Birthday, Guid.NewGuid(), Recovery.Uncertain);
                        }
                    }
                }
                var local = _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9));
                var delay = local.Hour == 8 && local.Minute == 59 ? TimeSpan.FromHours(9) - local.TimeOfDay : TimeSpan.FromMinutes(1);
                await Task.Delay((_site.Enabled || _site.LiveSite) && delay.TotalSeconds > 5 ? TimeSpan.FromSeconds(5) : delay, _clock, _stoppingToken);
            }
        }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
        {
            // 아래에서 구독 해제와 관측 구간 정산을 끝낸다.
        }
        catch (Exception error)
        {
            _diagnostics.Report(error, Operation.Shutdown, Guid.NewGuid());
            Environment.ExitCode = 1;
            _lifetime.StopApplication();
        }
        finally
        {
            _client.JoinedGuild -= JoinedAsync;
            _client.LeftGuild -= LeftAsync;
            _client.Ready -= HandleReadyAsync;
            _client.Disconnected -= HandleDisconnectedAsync;
            _client.MessageReceived -= HandleMessageAsync;
            _client.SlashCommandExecuted -= QueueCommandAsync;
            _client.ButtonExecuted -= QueueClickAsync;
            _client.ModalSubmitted -= QueueModalAsync;
            _client.SelectMenuExecuted -= QueueClickAsync;
            try
            {
                await M_Tasks.DrainAsync().WaitAsync(TimeSpan.FromSeconds(7));
            }
            catch (Exception error)
            {
                _diagnostics.Report(error, Operation.Shutdown, Guid.NewGuid());
            }
            if (!_site.LiveSite) { _diagnostics.Changed -= _panel.Enqueue; }
            if (_site.Run is { } run) { await run.FinishAsync(_client); }
            _site.Started = false;
            if (_site.Enabled || _site.LiveSite)
            {
                try
                {
                    await _client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    await _client.LogoutAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception error)
                {
                    _diagnostics.Report(error, Operation.Shutdown, Guid.NewGuid());
                }
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _voice.StopAsync(deadline.Token); }
            catch (Exception error)
            {
                _diagnostics.Report(error, Operation.Shutdown, Guid.NewGuid());
                Environment.ExitCode = 1;
                throw;
            }
        }
    }
}

// SDK receive awaits event delegates. Keep slow HTTP work away from voice timestamps.
internal sealed class InteractionTasks(Action<Exception>? _report = null)
{
    private readonly Lock M_Gate = new();
    private readonly List<Task> M_Pending = [];
    private bool M_Closed;

    internal const int C_Capacity = 16;
    internal int Active { get { lock (M_Gate) { return M_Pending.Count(_t => !_t.IsCompleted); } } }

    internal bool Submit(Func<Task> _work)
    {
        lock (M_Gate)
        {
            if (M_Closed)
            {
                return false;
            }
            M_Pending.RemoveAll(_task => _task.IsCompletedSuccessfully || _task.IsCanceled);
            if (M_Pending.Count >= C_Capacity)
            {
                return false;
            }
            M_Pending.Add(Task.Run(async () =>
            {
                try { await _work(); }
                catch (Exception error) when (_report != null && error is not OperationCanceledException) { _report(error); }
            }));
            return true;
        }
    }

    internal Task DrainAsync()
    {
        lock (M_Gate)
        {
            M_Closed = true;
            return Task.WhenAll(M_Pending);
        }
    }
}
