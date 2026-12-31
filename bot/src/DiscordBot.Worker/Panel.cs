using Discord;
using Discord.WebSocket;
using System.Collections.Concurrent;
using System.Text.Json;

namespace DiscordBot.Worker;

internal sealed class Panel(DiscordSocketClient _client, TestServer _site, TimeProvider _clock,
    Diagnostics _log, Gateway _gateway, StatusCollector _collector, DirectoryInfo? _stateRoot = null, Database? _database = null) : IDisposable
{
    private readonly OperationNotice? M_Outcome = OperationNotice.For(_site, _stateRoot ?? _site.PanelRoot, _clock);
    private readonly IncidentStore M_Incidents = new(_stateRoot ?? _site.PanelRoot, _site.App, _site.PanelChannel, _clock);
    private readonly SemaphoreSlim M_Probe = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> M_Closing = new();
    private readonly SemaphoreSlim M_Edit = new(1, 1);
    private IUserMessage? M_Panel;
    private string M_Selection = "bot";
    private readonly PanelStore M_Store = new(_stateRoot ?? _site.PanelRoot, _site.PanelChannel);
    private string? M_Nonce;
    private DateTimeOffset M_NextRefresh;
    internal bool ClaimRequest(ulong _id) => M_Store.ClaimRequest(_id, _clock.GetUtcNow());
    private readonly Simulation M_Simulation = new(_clock);
    private bool Simulating => _site.Enabled;
    private Watch? M_Watch;
    private readonly Health M_WatchHealth = new(_log, Operation.Watch);
    private readonly Lock M_DatabaseGate = new();
    private Health? M_DatabaseHealth;
    internal long BackupAge => _collector.Read().Backup.Age;
    internal Health DatabaseHealth
    {
        get
        {
            lock (M_DatabaseGate)
            {
                if (M_DatabaseHealth == null)
                {
                    M_DatabaseHealth = new(_log, Operation.Database);
                    if (_site.LiveSite) { M_DatabaseHealth.Restore(History().Select(_row => _row.Item)); }
                }
                return M_DatabaseHealth;
            }
        }
    }
    private Incident? M_Example;
    private readonly Registration M_Registration = new();

    internal static bool Authorized(ulong _actor, ulong _master, ulong _channel, ulong _target, ulong _author, ulong _bot,
        ulong _message, ulong _expected, DateTimeOffset _now, DateTimeOffset _until) =>
        _actor == _master && _channel == _target && _author == _bot && _expected != 0 && _message == _expected && _now < _until;

    private SocketTextChannel ChannelForAdmin(bool _watch = false)
    {
        var guild = _client.GetGuild(_site.AdminGuild) ?? throw new UnauthorizedAccessException();
        var channel = guild.GetTextChannel(_watch ? _site.AdminChannel : _site.PanelChannel) ?? throw new UnauthorizedAccessException();
        if (!_site.Safe(_client))
        {
            throw new UnauthorizedAccessException();
        }
        return channel;
    }

    private static RequestOptions Options(CancellationToken _token) => new()
    {
        CancelToken = _token,
        Timeout = 2000,
        RetryMode = RetryMode.AlwaysFail
    };

    internal void Enqueue(Incident _item)
    {
        if (_item.Event != Operation.Admin)
        {
            try { M_Incidents.Record(_item); }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                _log.Report(error, Operation.Admin, Guid.NewGuid());
            }
        }
    }

    private IncidentStore.Row[] History()
    {
        try { return M_Incidents.Snapshot(); }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _log.Report(error, Operation.Admin, Guid.NewGuid());
            return [];
        }
    }

    private void ConfirmClose(Guid _correlation)
    {
        var previous = History().FirstOrDefault(_row => _row.Item.CorrelationId == _correlation)?.Item;
        if (previous is { State: Recovery.Uncertain, Event: Operation.Watch })
        {
            _log.Transition(previous, Recovery.Recovered, previous.Attempt);
        }
    }

    private readonly PanelSamples M_Samples = new();
    private CardArt? M_Art;
    private SkiaSharp.SKImage? M_TrendLayer;
    private BotSnapshot[] M_Graph = [];
    private (string Key, Picture Image)? M_LastBody;
    private bool M_Degraded;
    private DateTimeOffset M_RecoveryUntil;
    private ulong M_LastNotice;
    private DateTimeOffset? M_MoveAt;
    private DateTimeOffset M_MoveBy;
    private DateTimeOffset M_NextBackup;

    private void Notice(ulong _id)
    {
        if (_id <= M_LastNotice || _id <= M_Panel?.Id) { return; }
        var now = _clock.GetUtcNow();
        if (M_MoveAt == null) { M_MoveBy = now.AddSeconds(15); }
        M_MoveAt = now.AddSeconds(5) < M_MoveBy ? now.AddSeconds(5) : M_MoveBy;
        M_LastNotice = _id;
    }

    private async Task<IUserMessage> DisplayAsync(IUserMessage? _existing, string _nonce, CancellationToken _token)
    {
        var evidence = _collector.Read();
        var now = _clock.GetUtcNow();
        bool live = _gateway.Live;
        var snapshot = BotSnapshot.Capture(live ? _client.Latency : -1, _site.CommandsReady, History().FirstOrDefault()?.Item,
            _site.LiveSite ? _site.Release : null) with
        { Observed = now };
        var points = M_Samples.Read(snapshot);
        // A burst of interactions shares the last observation and its image.
        snapshot = points[^1] with { Recent = snapshot.Recent, Registered = snapshot.Registered, MusicReady = _site.MusicReady };
        string database = DatabaseHealth.Status;
        if (database == "정상" && now.ToUnixTimeSeconds() - _site.LastProbe is < 0 or >= 15) { database = "관측 지연"; }
        bool restored = now < M_RecoveryUntil || M_Degraded;
        var card = Admin.Panel(M_Selection, evidence.Backup, evidence.Blocked, evidence.Pending, live, Simulating, _nonce,
            database, M_WatchHealth.Status, snapshot, evidence.Update, evidence.Manual, evidence.Inbox, M_Outcome?.Summary,
            now, restored, evidence.Release, evidence.Observed);
        if (card.Banner == "database" || database == "관측 지연" || M_WatchHealth.Status == "장애") { M_Degraded = true; }
        else if (M_Degraded && card.Banner is "online" or "restored")
        {
            M_RecoveryUntil = now.AddMinutes(5);
            M_Degraded = false;
        }
        var channel = ChannelForAdmin();
        if (card.Body is { } body && channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles)
        {
            bool bot = M_Selection == "bot";
            if (bot && (M_Graph.Length == 0 || now < M_Graph[^1].Observed || now >= M_Graph[^1].Observed.AddMinutes(5)))
            {
                M_TrendLayer?.Dispose();
                M_TrendLayer = null;
                M_Graph = points;
                M_LastBody = null;
            }
            if (bot && M_Graph[^1].Observed != snapshot.Observed)
            {
                body = body with { Details = body.Details + $" · 추세 {M_Graph[^1].Observed.ToOffset(TimeSpan.FromHours(9)):HH:mm:ss}" };
            }
            string key = M_Selection + body.Alt;
            if (M_LastBody?.Key != key)
            {
                var png = await PanelSamples.RenderAsync(() =>
                {
                    using var canvas = new CardCanvas(M_Art ??= new CardArt(), [], _token);
                    if (!bot) { return canvas.BackupImage(body); }
                    if (M_TrendLayer == null)
                    {
                        using var layer = new CardCanvas(M_Art, [], _token);
                        M_TrendLayer = layer.TrendLayer(M_Graph);
                    }
                    return canvas.ConsoleImage(M_Graph, body, M_TrendLayer);
                }, _log, _token);
                M_LastBody = png == null ? null : (key, Picture.Graph(png, M_Selection + "-body"));
            }
            card = card with { Trend = M_LastBody?.Image, Body = body };
        }
        channel = ChannelForAdmin();
        return await ChannelMessage.WriteAsync(channel, _existing, card, channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token));
    }

    internal static bool IsPanel(ulong _author, ulong _bot, string? _title, IEnumerable<string> _ids) =>
        _author == _bot && _title == "Discord Bot · 운영 상태" &&
        _ids.Order().ToArray() is ["ops:v2:refresh", "ops:v2:service"] or
            ["ops:v2:backup", "ops:v2:refresh", "ops:v2:restart", "ops:v2:service", "ops:v2:update"];

    // The installed Python predecessor has a nine-service menu. Never discover one by title alone.
    internal static bool IsPreviousPanel(ulong _author, ulong _bot, string? _title, IReadOnlyCollection<IMessageComponent> _rows)
    {
        if (_author != _bot || _title != "🛠️ 서비스 상태 제어판" || _rows.Count != 2 ||
            _rows.Any(_row => _row is not ActionRowComponent)) { return false; }
        var controls = _rows.Cast<ActionRowComponent>().SelectMany(_row => _row.Components).ToArray();
        if (controls.Length != 5 || controls[0] is not SelectMenuComponent { CustomId: "ops:v2:service" } menu ||
            menu.Options is not { Count: 9 }) { return false; }
        string[] keys = ["bot", "watch", "salary", "status", "study", "cloudflared", "backup", "update", "manual"];
        return menu.Options.Select(_option => _option.Value).SequenceEqual(keys) &&
            controls.Skip(1).All(_item => _item is ButtonComponent button && (button.IsDisabled || button.CustomId == "ops:v2:refresh")) &&
            controls.OfType<ButtonComponent>().Select(_button => _button.CustomId)
                .SequenceEqual(["ops:v2:refresh", "ops:v2:restart", "ops:v2:update", "ops:v2:backup"]);
    }

    private async Task RestoreAsync(SocketTextChannel _channel, CancellationToken _token)
    {
        var entry = M_Store.Read();
        IUserMessage[] messages = M_Panel != null && entry?.Message == M_Panel.Id ? [] :
            (await _channel.GetMessagesAsync(100, options: Options(_token)).FlattenAsync()).OfType<IUserMessage>().ToArray();
        static string? Nonce(IUserMessage _message) => PanelStore.Generation(PanelLayout.Footer(_message, PanelLayout.C_Title) ??
            PanelLayout.Footer(_message, "🛠️ 서비스 상태 제어판"));
        bool Owns(IUserMessage _message) => _message.Channel.Id == _site.PanelChannel && PanelLayout.Footer(_message, PanelLayout.C_Title) != null &&
            IsPanel(_message.Author.Id, _site.App, PanelLayout.C_Title, PanelLayout.Controls(PanelLayout.Rows(_message)).Select(_c => _c switch
                {
                    ButtonComponent button => button.CustomId,
                    SelectMenuComponent menu => menu.CustomId,
                    _ => ""
                }));
        bool NoticeAfter(IUserMessage _message, ulong _id)
        {
            if (_message.Id <= _id || _message.Author.Id != _site.App || _message.Channel.Id != _site.PanelChannel ||
                PanelLayout.ReportBody(_message) is not { } body || _site.Run?.Owns(_message) == false) { return false; }
            var footer = body.Footer?.Text ?? "";
            return (footer == Admin.C_IncidentFooter || footer.StartsWith("작업 기록 버전 ", StringComparison.Ordinal) ||
                System.Text.RegularExpressions.Regex.IsMatch(footer, @"\ACorrelation ID [a-f0-9]{32}\z")) &&
                PanelLayout.Controls(PanelLayout.Rows(_message))
                    .OfType<ButtonComponent>().Any(_b => _b.CustomId == "panel:latest" || _b.CustomId?.StartsWith("detail:", StringComparison.Ordinal) == true);
        }
        async Task<IUserMessage?> FetchAsync(ulong _id)
        {
            var found = await ChannelForAdmin().GetMessageAsync(_id, Options(_token));
            if (found == null) { return null; }
            if (found is not IUserMessage message || message.Id != _id || message.Channel.Id != _site.PanelChannel ||
                message.Author.Id != _site.App || _site.Run?.Owns(message) == false) { throw new InvalidDataException("panel ownership"); }
            return message;
        }
        var original = entry;
        if (entry?.Message is ulong stored)
        {
            var found = await FetchAsync(stored);
            if (found == null)
            {
                entry = M_Store.ReplaceDeleted(entry);
                M_Panel = null;
                M_Nonce = null;
            }
            else
            {
                if (Nonce(found) != entry.Nonce || !Owns(found) && !(found.Embeds.Count == 1 &&
                    IsPreviousPanel(found.Author.Id, _site.App, found.Embeds.Single().Title, found.Components)))
                { throw new InvalidDataException("panel ownership"); }
                if (M_Panel == null) { M_Selection = PanelLayout.Selection(PanelLayout.Rows(found)) ?? M_Selection; }
                M_Panel = found;
                M_Nonce = entry.Nonce;
                bool due = M_MoveAt <= _clock.GetUtcNow() && M_LastNotice > stored;
                if (due && messages.Length == 0)
                {
                    messages = (await _channel.GetMessagesAsync(100, options: Options(_token)).FlattenAsync()).OfType<IUserMessage>().ToArray();
                }
                bool displaced = messages.Any(_m => NoticeAfter(_m, stored));
                if (due && !displaced) { M_MoveAt = null; }
                if (entry.Previous == null && Owns(found) && displaced)
                {
                    entry = M_Store.Rotate(entry);
                }
            }
        }
        else
        {
            var match = messages.Where(_m => Owns(_m) && Nonce(_m) != null && _site.Run?.Owns(_m) != false &&
                (entry == null || Nonce(_m) == entry.Nonce)).SingleOrDefault();
            if (match != null)
            {
                var confirmed = await FetchAsync(match.Id);
                if (confirmed == null || !Owns(confirmed) || Nonce(confirmed) != Nonce(match)) { throw new InvalidDataException("panel reconciliation"); }
                entry = entry == null ? M_Store.Claim(Nonce(confirmed), confirmed.Id) : M_Store.Published(entry.Nonce, confirmed.Id);
                M_Selection = PanelLayout.Selection(PanelLayout.Rows(confirmed)) ?? M_Selection;
                M_Panel = confirmed;
                foreach (var newer in messages.Where(_m => NoticeAfter(_m, confirmed.Id))) { Notice(newer.Id); }
            }
            else if (entry != null)
            {
                M_MoveAt = null;
                // The POST may have succeeded. Keep the previous verified screen usable, never repeat this generation.
                if (entry.Previous is ulong old && await FetchAsync(old) is { } fallback && Owns(fallback) && Nonce(fallback) is { } generation)
                {
                    M_Selection = PanelLayout.Selection(PanelLayout.Rows(fallback)) ?? M_Selection;
                    M_Panel = await DisplayAsync(fallback, generation, _token);
                    M_Nonce = generation;
                }
                return;
            }
        }
        if (entry?.Message == null)
        {
            entry ??= M_Store.Claim();
            IUserMessage sent;
            try { sent = await DisplayAsync(null, entry.Nonce, _token); }
            catch (Exception error) when (error is Discord.Net.RateLimitedException or UnauthorizedAccessException ||
                error is Discord.Net.HttpException http && (int)http.HttpCode is 400 or 403 or 413 or 429)
            {
                M_Store.Rejected(entry, original);
                throw;
            }
            _site.Run?.Own(sent);
            var confirmed = await FetchAsync(sent.Id);
            if (confirmed == null || !Owns(confirmed) || Nonce(confirmed) != entry.Nonce) { throw new InvalidDataException("panel readback"); }
            entry = M_Store.Published(entry.Nonce, confirmed.Id);
            M_Panel = confirmed;
            M_Nonce = entry.Nonce;
        }
        else
        {
            M_Nonce = entry.Nonce;
            await DisplayAsync(M_Panel, entry.Nonce, _token);
        }
        if (entry.Message >= M_LastNotice) { M_MoveAt = null; }
        else if (M_MoveAt <= _clock.GetUtcNow()) { M_MoveAt = _clock.GetUtcNow().AddSeconds(30); }
        if (entry.Previous is ulong previous)
        {
            var older = await FetchAsync(previous);
            if (older != null)
            {
                if (!Owns(older) || Nonce(older) == null || Nonce(older) == entry.Nonce ||
                    original?.Message == previous && Nonce(older) != original.Nonce || M_Store.Read() != entry)
                { throw new InvalidDataException("previous panel"); }
                ChannelForAdmin();
                await older.DeleteAsync(Options(_token));
            }
            M_Store.Retire(entry);
        }
    }

    internal async Task StartAsync(CancellationToken _token)
    {
        if (_client.CurrentUser.Id != _site.App || !_site.GuildsAllowed(_client.Guilds.Select(_g => _g.Id)) || !_site.LiveSite && _client.GetGuild(_site.Guild) == null)
        {
            throw new UnauthorizedAccessException();
        }
        var channel = ChannelForAdmin();
        M_WatchHealth.Restore(History().Select(_row => _row.Item));
        if (_site.ControlKey != null && M_Watch == null)
        {
            M_Watch = new(_site.ControlUri, _site.ControlKey, _clock) { Cleaned = ConfirmClose };
        }
        await RestoreAsync(channel, _token);
        M_NextRefresh = _clock.GetUtcNow().AddSeconds(30);
        if (Simulating && _site.Example)
        {
            try
            {
                throw new TimeoutException();
            }
            catch (TimeoutException error)
            {
                M_Example = _log.Report(error, Operation.Audio, Guid.NewGuid(), Recovery.First, 1, 2, Guid.NewGuid(), Guid.NewGuid());
            }
        }
        if (Simulating && _site.Register)
        {
            RequestOptions RegistrationOptions() => new()
            {
                CancelToken = _token,
                Timeout = 15000,
                RetryMode = RetryMode.RetryRatelimit
            };
            await M_Registration.SyncAsync(_site.App, _site.Guild,
                async () => (await _client.Rest.GetGuildApplicationCommands(ChannelForAdmin().Guild.Id,
                    options: RegistrationOptions())).Select(Registration.Remote.Read).ToArray(),
                async _command =>
                {
                    var created = Registration.Remote.Read(await _client.Rest.CreateGuildCommand(_command,
                        ChannelForAdmin().Guild.Id, RegistrationOptions()));
                    _site.Run?.OwnCommand(created);
                    return created;
                }, _site.Combined);
            _site.CommandsReady = true;
        }

    }

    private async Task CleanRoomsAsync(CancellationToken _token)
    {
        if (M_Watch == null) { return; }
        await M_Probe.WaitAsync(_token);
        try
        {
            await M_WatchHealth.CheckAsync(async _ct =>
            {
                if (_database != null && _site.LiveBinding?.Settings.Servers is { } servers)
                {
                    bool Inactive(long _id) => _gateway.Live && _site.Online(_client) &&
                        (servers.Get(_id) is not { Approved: true, Watch: true } || _client.GetGuild((ulong)_id) == null);
                    try { await M_Watch.CloseInactiveAsync(_database, Inactive, _ct); }
                    catch (Exception error) when (!_ct.IsCancellationRequested)
                    { _log.Report(error, Operation.Watch, Guid.NewGuid(), Recovery.Uncertain); }
                }
                await M_Watch.CleanupAsync(DeleteAsync, _ct, M_WatchHealth.Status != "정상");
            }, _token);
        }
        finally { M_Probe.Release(); }
    }

    internal async Task TickAsync(CancellationToken _token)
    {
        var channel = ChannelForAdmin();
        await CleanRoomsAsync(_token);
        if (M_Outcome != null)
        {
            try
            {
                await M_Outcome.PollAsync(async (_card, _ct) =>
                {
                    var target = ChannelForAdmin();
                    var sent = await ChannelMessage.WriteAsync(target, null, OperationNotice.Message(_card),
                        target.Guild.CurrentUser.GetPermissions(target).AttachFiles, Options(_ct));
                    Notice(sent.Id);
                }, _token);
            }
            catch (Exception error) when (!_token.IsCancellationRequested)
            {
                _log.Report(error, Operation.Admin, Guid.NewGuid(), Recovery.Uncertain);
            }
        }
        var now = _clock.GetUtcNow();
        if (_site.LiveSite && now >= M_NextBackup)
        {
            M_NextBackup = now.AddSeconds(30);
            if (_collector.Read().Backup.Signal is { } signal && signal.Attempted > now.AddDays(-7).ToUnixTimeSeconds() &&
                signal.Change(History().FirstOrDefault(_row => _row.Item.Event == Operation.Admin &&
                    _row.Item.Code.StartsWith("backup_", StringComparison.Ordinal))?.Item) is { } change)
            { M_Incidents.Record(change); }
        }
        if ((now >= M_NextRefresh || M_MoveAt <= now) && await M_Edit.WaitAsync(0, _token))
        {
            try
            {
                M_NextRefresh = now.AddSeconds(30);
                await RestoreAsync(channel, _token);
            }
            catch
            {
                if (M_MoveAt <= now) { M_MoveAt = M_NextRefresh; }
                throw;
            }
            finally { M_Edit.Release(); }
        }
        await PublishErrorsAsync(_token);
    }

    private async Task PublishErrorsAsync(CancellationToken _token)
    {
        foreach (var row in History().Where(_row => _row.Pending && !(_row.Retry > _clock.GetUtcNow()))
            .OrderBy(_row => _row.Retry).ThenBy(_row => _row.Item.KoreanTime).Take(4))
        {
            await M_Incidents.DeliverAsync(row, async _entry =>
            {
                var channel = ChannelForAdmin();
                var item = _entry.Item;
                bool Matches(IUserMessage _message)
                {
                    if (_message.Author.Id != _site.App || _message.Channel.Id != channel.Id || _site.Run?.Owns(_message) == false ||
                        PanelLayout.ReportBody(_message) is not { } embed) { return false; }
                    var buttons = PanelLayout.Controls(PanelLayout.Rows(_message)).OfType<ButtonComponent>();
                    return _message.Embeds.Count == 1 && embed.Footer?.Text == $"Correlation ID {item.CorrelationId:N}" &&
                        buttons.Any(_b => _b.CustomId == $"detail:{item.CorrelationId:N}") ||
                        embed.Footer?.Text == Admin.C_IncidentFooter && buttons.Any(_b => _b.CustomId == "panel:latest") &&
                        Admin.MatchesIncident(embed, item);
                }
                IUserMessage? existing = null;
                if (_entry.Message is ulong id)
                {
                    existing = await ((IMessageChannel)channel).GetMessageAsync(id, CacheMode.AllowDownload, Options(_token)) as IUserMessage;
                    if (existing == null) { return null; }
                    if (existing.Id != id || !Matches(existing)) { throw new UnauthorizedAccessException(); }
                }
                if (_entry.Searching)
                {
                    var recent = await channel.GetMessagesAsync(100, options: Options(_token)).FlattenAsync();
                    existing = recent.OfType<IUserMessage>().SingleOrDefault(Matches);
                    if (existing == null) { return null; }
                }
                var card = Admin.Error(item, "panel:latest", _entry.Trail, existing == null ? null : PanelLayout.ReportBody(existing));
                if (_site.Run != null)
                {
                    card = card with { Embed = card.Embed.ToEmbedBuilder().WithTitle("[시험] " + card.Embed.Title).Build() };
                }
                channel = ChannelForAdmin();
                if (existing != null && _site.Run?.Owns(existing) == false) { throw new UnauthorizedAccessException(); }
                var sent = await ChannelMessage.WriteAsync(channel, existing, card,
                    channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token));
                if (existing == null) { _site.Run?.Own(sent); }
                else { _site.Run?.Mark("incident.edit"); }
                if (existing == null || _entry.Searching) { Notice(sent.Id); }
                return sent.Id;
            });
        }
        M_Example = M_Example?.State switch
        {
            Recovery.First => _log.Transition(M_Example, Recovery.Scheduled, 1),
            Recovery.Scheduled => _log.Transition(M_Example, Recovery.Retrying, 2),
            Recovery.Retrying => _log.Transition(M_Example, Recovery.Recovered, 2),
            _ => null
        };
    }

    private bool CanInvite(ulong _guild, ulong _channel) =>
        _site.AllowsWatch(_guild, _channel) && _client.GetChannel(_channel) is SocketTextChannel channel &&
        channel.GetType() == typeof(SocketTextChannel) && channel.Guild.Id == _guild &&
        DiscordBinding.Allows(channel.Guild.CurrentUser.GetPermissions(channel), false);

    private async Task DeleteAsync(MessageRef _item, CancellationToken _token)
    {
        bool admin = (ulong)_item.Channel == _site.AdminChannel;
        bool RetiredInvite(SocketTextChannel _channel) => _site.LiveSite && _channel.Id != _site.Codex &&
            _channel.Guild.Id != _site.AdminGuild && _site.LiveBinding!.Settings.Servers?.Get((long)_channel.Guild.Id).Revision > 0 &&
            DiscordBinding.Allows(_channel.Guild.CurrentUser.GetPermissions(_channel), false) &&
            _database?.Read(_db => _db.GetValue("SELECT 1 FROM v2_watch_intents WHERE guild_id=$0 " +
                "AND channel_id=$1 AND message_id=$2 AND closed=1 AND cleaned=0", (long)_channel.Guild.Id, _item.Channel, _item.Message)) is 1L;
        if (!_site.Safe(_client) || _client.GetChannel((ulong)_item.Channel) is not SocketTextChannel channel ||
            (admin ? channel.Guild.Id != _site.AdminGuild : !CanInvite(channel.Guild.Id, channel.Id) && !RetiredInvite(channel)))
        {
            throw new UnauthorizedAccessException();
        }
        var message = await ((IMessageChannel)channel).GetMessageAsync((ulong)_item.Message, CacheMode.AllowDownload, Options(_token));
        if (message != null)
        {
            if (!_site.Safe(_client) || message.Channel.Id != channel.Id || message.Author.Id != _site.App ||
                message.Embeds.SingleOrDefault()?.Title != (admin ? "함께 시청 · 관리자 제어" : "함께 시청 · 첫 입장은 35초 안에"))
            {
                throw new UnauthorizedAccessException();
            }
            if (message.IsPinned || _site.Run?.Owns(message) == false) { throw new UnauthorizedAccessException(); }
            try { await message.DeleteAsync(Options(_token)); _site.Run?.Mark("watch.delete"); }
            catch (Discord.Net.HttpException error) when ((int?)error.DiscordCode == 10008)
            {
                // Another cleanup already removed this specific message.
            }
        }
    }

    internal async Task InviteAsync(SocketSlashCommand _command, CancellationToken _token)
    {
        if (_site.Run is { Options.Watch: false })
        {
            await _command.RespondAsync("시청 외부 연결 미승인", ephemeral: true);
            return;
        }
        if (_command.GuildId is not ulong guild || _command.ChannelId is not ulong channel || !CanInvite(guild, channel) || !_site.Safe(_client))
        {
            return;
        }
        if (M_Watch == null)
        {
            await _command.RespondAsync("시청 기능이 아직 준비되지 않았습니다.", ephemeral: true, options: Options(_token));
            return;
        }
        try
        {
            await _command.DeferAsync(false, Options(_token));
            await M_Watch.InviteAsync(new((long)guild, (long)_command.User.Id, _command.Id.ToString(),
                _command.CreatedAt.ToUnixTimeSeconds()), async (_room, _admin, _cancel) =>
            {
                if (!_site.Safe(_client) || !CanInvite(guild, channel))
                {
                    throw new UnauthorizedAccessException();
                }
                var card = Admin.Invite(_room, _admin, _site.Origin, _command.User.Id, guild);
                IUserMessage message = _admin
                    ? await ChannelForAdmin(true).SendMessageAsync(embed: card.Embed, components: card.Components, allowedMentions: AllowedMentions.None, options: Options(_cancel))
                    : await _command.ModifyOriginalResponseAsync(_x =>
                    {
                        _x.Embed = card.Embed;
                        _x.Components = card.Components;
                        _x.AllowedMentions = AllowedMentions.None;
                    }, Options(_cancel));
                if (message.Author.Id != _site.App || message.Channel.Id != (_admin ? _site.AdminChannel : channel))
                {
                    throw new UnauthorizedAccessException();
                }
                _site.Run?.Own(message);
                _site.Run?.Mark(_admin ? "watch.admin" : "watch.invite");
                return new((long)message.Channel.Id, (long)message.Id);
            }, DeleteAsync, _token);
        }
        catch (Exception error)
        {
            _log.Report(error, Operation.Watch, Watch.IncidentId("invite", _command.Id.ToString()), Recovery.Uncertain);
            if (!_command.HasResponded || !_site.Safe(_client) || !CanInvite(guild, channel))
            {
                return;
            }
            await _command.ModifyOriginalResponseAsync(_x =>
            {
                _x.Content = "시청방을 개설하지 못했습니다. 잠시 후 다시 시도해 주세요.";
                _x.Embeds = Array.Empty<Embed>();
                _x.Components = new ComponentBuilder().Build();
            }, Options(_token));
        }
    }

    internal static bool IsControl(string _action, string? _title) =>
        _title == "함께 시청 · 관리자 제어" && System.Text.RegularExpressions.Regex.IsMatch(_action, @"\Awatch:close:[a-f0-9]{64}\z");

    internal async Task ClickAsync(SocketMessageComponent _click, CancellationToken _token)
    {
        string action = _click.Data.CustomId;
        bool watch = action.StartsWith("watch:close:", StringComparison.Ordinal);
        bool Valid(ulong _message, DateTimeOffset _until) => _click.GuildId == _site.AdminGuild &&
            Authorized(_click.User.Id, _site.Master, _click.Channel.Id, watch ? _site.AdminChannel : _site.PanelChannel, _click.Message.Author.Id,
                _site.App, _click.Message.Id, _message, _clock.GetUtcNow(), _until) && ChannelForAdmin(watch).Id == _click.Channel.Id;
        if (!Valid(_click.Message.Id, _click.CreatedAt.AddSeconds(3)))
        {
            await _click.RespondAsync(Admin.C_Denied, ephemeral: true, options: Options(_token));
            return;
        }
        if (action == "panel:latest")
        {
            var latest = M_Store.Read();
            if (M_Panel != null && latest != null && (latest.Message == M_Panel.Id && latest.Nonce == M_Nonce ||
                latest.Message == null && latest.Previous == M_Panel.Id))
            {
                await _click.RespondAsync(components: new ComponentBuilder().WithButton("최신 제어판 열기",
                    style: ButtonStyle.Link, url: M_Panel.GetJumpUrl()).Build(), ephemeral: true, options: Options(_token));
            }
            else { await _click.RespondAsync(Admin.C_Expired, ephemeral: true, options: Options(_token)); }
            return;
        }
        if (action.StartsWith("ops:v2:") && (M_Nonce == null ||
            PanelStore.Generation(PanelLayout.Footer(_click.Message, PanelLayout.C_Title)) != M_Nonce))
        {
            await _click.RespondAsync(Admin.C_Expired, ephemeral: true, options: Options(_token));
            return;
        }
        if (Simulating && action is "ops:v2:update" or "ops:v2:restart" &&
            Valid(M_Panel?.Id ?? 0, _click.CreatedAt.AddSeconds(3)) && M_Simulation.Begin(action, _click.Message.Id) is { } modal)
        {
            await _click.RespondWithModalAsync(modal, Options(_token));
            return;
        }
        if (action.StartsWith("detail:") && Guid.TryParseExact(action[7..], "N", out var id) &&
            M_Incidents.Detail(id, _click.Message.Id) is { } item && Valid(_click.Message.Id, item.KoreanTime.AddMinutes(10)))
        {
            await _click.RespondAsync(components: Admin.DetailView(item), ephemeral: true, flags: MessageFlags.ComponentsV2,
                allowedMentions: AllowedMentions.None, options: Options(_token));
            return;
        }
        // The signed interaction targets our own unexpired control message even after a restart.
        if (watch && M_Watch != null && IsControl(action, _click.Message.Embeds.SingleOrDefault()?.Title) &&
            Valid(_click.Message.Id, _click.Message.Timestamp.AddHours(6)))
        {
            await _click.DeferAsync(ephemeral: true, options: Options(_token));
            if (Valid(_click.Message.Id, _click.Message.Timestamp.AddHours(6)) && M_Closing.TryAdd(action[12..], 0))
            {
                var correlation = Watch.IncidentId("close", action[12..]);
                try
                {
                    await M_Watch.CallAsync("close", new { session_id = action[12..] }, _token);
                }
                catch (Exception error)
                {
                    _log.Report(error, Operation.Watch, correlation, Recovery.Uncertain);
                    await _click.FollowupAsync("시청방 종료 결과를 확인할 수 없습니다. 초대 상태를 확인해 주세요.", ephemeral: true, options: Options(_token));
                    return;
                }
                finally { M_Closing.TryRemove(action[12..], out _); }
                ConfirmClose(correlation);
                await CleanRoomsAsync(_token);
                await _click.FollowupAsync("시청방을 종료했습니다.", ephemeral: true, options: Options(_token));
            }
            return;
        }
        if (action is "ops:v2:refresh" or "ops:v2:service" && await M_Edit.WaitAsync(0, _token))
        {
            try
            {
                string? key = action == "ops:v2:service" ? _click.Data.Values.SingleOrDefault() : M_Selection;
                if (key != null && Admin.S_Menu.ContainsKey(key) && Valid(M_Panel?.Id ?? 0, _click.CreatedAt.AddSeconds(3)))
                {
                    await _click.DeferAsync(options: Options(_token));
                    if (M_Nonce == null || M_Panel == null || M_Store.Read() is not { } saved ||
                        !(saved.Message == M_Panel.Id && saved.Nonce == M_Nonce ||
                            saved.Message == null && saved.Previous == M_Panel.Id) ||
                        !Valid(M_Panel.Id, _click.CreatedAt.AddMinutes(1))) { return; }
                    M_Selection = key;
                    await DisplayAsync(M_Panel, M_Nonce, _token);
                    return;
                }
            }
            finally
            {
                M_Edit.Release();
            }
        }
        await _click.RespondAsync(Admin.C_Expired, ephemeral: true, options: Options(_token));
    }

    internal async Task ModalAsync(SocketModal _modal, CancellationToken _token)
    {
        bool allowed = Simulating && _modal.GuildId == _site.Guild && _modal.User.Id == _site.Master &&
            _modal.Channel.Id == _site.PanelChannel && M_Panel?.Author.Id == _site.App && ChannelForAdmin().Id == _site.PanelChannel;
        var result = M_Simulation.Finish(_modal.Data.CustomId, M_Panel?.Id ?? 0,
            _modal.Data.Components.SingleOrDefault(_x => _x.CustomId == "confirm")?.Value, allowed,
            _collector.Read().Blocked);
        await _modal.RespondAsync(result, ephemeral: true, options: Options(_token));
    }

    public void Dispose()
    {
        M_TrendLayer?.Dispose();
        M_Art?.Dispose();
        M_Edit.Dispose();
        M_Probe.Dispose();
        M_Watch?.Dispose();
    }
}
