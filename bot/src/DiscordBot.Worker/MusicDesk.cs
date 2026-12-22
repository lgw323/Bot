using Discord;
using Discord.Rest;
using Discord.WebSocket;
using System.Collections.Concurrent;
using System.Globalization;

namespace DiscordBot.Worker;

internal sealed class MusicAccess(ulong _listener, ulong _admin, bool _trial, ulong _second = 0)
{
    internal static MusicAccess Trial(ulong _listener, ulong _tester = 0) => new(_listener, 0, true, _tester);
    internal static MusicAccess Community(ulong _designated) => new(0, _designated, false);
    internal bool IsTrial => _trial;
    internal bool Interactive => !_trial || _listener != 0;
    internal string Name => _trial ? "시험-재생" : "재생";
    internal long Member(ulong _id) => _id is 0 or > long.MaxValue ? 0 :
        _trial ? (_id == _listener ? 1 : _listener != 0 && _id == _second ? 2 : 0) : (long)_id;
    internal bool Admin(ulong _id, bool _guildAdmin) => Member(_id) > 0 && (_trial ? _guildAdmin : _id == _admin);
    internal bool Controls(ulong _id, bool _guildAdmin, long? _voice, long? _active) =>
        Member(_id) > 0 && (Admin(_id, _guildAdmin) || _active.HasValue && _voice == _active);

    internal SlashCommandProperties Command()
    {
        var description = _trial ? "시험 음악 채널의 합성 음원 검색과 신청" :
            "유튜브 링크나 검색어로 노래를 재생하고, 봇을 음성 채널로 자동 초대합니다.";
        var command = new SlashCommandBuilder().WithName(Name).WithDescription(description)
            .AddOption("검색어", ApplicationCommandOptionType.String, _trial ? "제목 또는 시험 링크" : "…", isRequired: true).Build();
        if (_trial) { command.DefaultMemberPermissions = (GuildPermission)0; }
        return command;
    }
}

internal sealed record MusicTicket(ulong Owner, ulong Panel, long Revision, string Action, MusicPage? Page, DateTimeOffset Until)
{
    internal bool Valid(ulong _owner, ulong _panel, long _revision, DateTimeOffset _now) =>
        Owner == _owner && Panel == _panel && _now < Until && (Action is "search" or "shelf" || Revision == _revision);
}

internal sealed partial class MusicDesk(DiscordSocketClient _client, SocketGuild _guild, TestServer _site, MusicPlayer _player,
    MusicOutput _output, MusicShelf _shelf, Library _library, Diagnostics _log, MusicAccess _access, Func<bool> _safe, CancellationToken _ct, DirectoryInfo _root)
{
    private readonly ulong M_MusicId = (ulong)_player.State.Text;
    private string Receipt => Path.Combine(_root.FullName, _site.LiveSite && M_MusicId != _site.Music ?
        $"discord-music-{M_MusicId}.json" : "discord-music.json");
    private sealed record Posted(ulong Command, ulong Message, bool Pending, string? Key = null);
    private void Remember(string? _key = null)
    {
        File.WriteAllText(Receipt + ".part", System.Text.Json.JsonSerializer.Serialize(new Posted(M_Command?.Id ?? _site.MusicCommand, M_Message?.Id ?? 0, _key != null, _key)));
        File.Move(Receipt + ".part", Receipt, true);
    }
    private readonly Receipts M_Seen = new(TimeProvider.System);
    private readonly ConcurrentDictionary<string, MusicTicket> M_Tickets = new();
    private readonly ConcurrentQueue<Incident> M_Errors = new();
    private readonly ConcurrentDictionary<Guid, (IUserMessage Message, Incident Error)> M_Cards = [];
    private readonly SemaphoreSlim M_Edit = new(1, 1);
    private IUserMessage? M_Message;
    private RestGuildCommand? M_Command;
    private string M_Key = "";
    private long M_Revision = -1;
    private List<(Song Song, long Count)> M_Top = [];
    private DateTimeOffset M_Last;
    private int M_Elapsed = -1;
    private bool M_Attached;
    internal static bool ProgressDue(Playing _state, int _last, TimeSpan _age) =>
        _state.Status == "재생 중" && !_state.Paused && _state.Elapsed != _last &&
        _age >= TimeSpan.FromSeconds(_state.Current?.Duration is > 0 and <= 60 ? 5 : 8);
    private string? M_Posting;
    private MusicIcons? M_Icons;
    private readonly MusicCover M_Cover = new();
    private readonly InteractionTasks M_Tasks = new();
    private SocketTextChannel Music => _guild.GetTextChannel(M_MusicId);
    private SocketTextChannel Log => _guild.GetTextChannel(_site.AdminChannel);
    internal int Edits { get; private set; }
    internal void Report(Incident _error) { if (_error.Event == Operation.Audio && M_Errors.Count < 64) { M_Errors.Enqueue(_error); } }
    private static RequestOptions Options(CancellationToken _cancel) => new() { CancelToken = _cancel, Timeout = 15000, RetryMode = RetryMode.RetryRatelimit };
    private static string Id() => Guid.NewGuid().ToString("N");
    private void Check(SocketTextChannel _channel)
    {
        if (!_safe() || _channel.Guild.Id != _guild.Id || (_channel.Id != M_MusicId && _channel.Id != _site.AdminChannel) ||
            _guild.CurrentUser.GetPermissions(_channel) is not { ViewChannel: true, SendMessages: true, EmbedLinks: true, ReadMessageHistory: true })
        { throw new UnauthorizedAccessException(); }
    }
    internal int IconCount => MusicIcons.S_Names.Count(_n => M_Icons?.Get(_n) != null);
    private bool Owned(IUserMessage _message, ulong _channel) => _message.Author.Id == _site.App && _message.Channel.Id == _channel;
    internal async Task StartAsync()
    {
        Check(Music);
        if (!_site.LiveSite) { Check(Log); }
        try { M_Icons = new(await _client.Rest.GetApplicationEmotesAsync(Options(_ct))); }
        catch (Exception error) when (!_ct.IsCancellationRequested && error is Discord.Net.HttpException or HttpRequestException or OperationCanceledException)
        { Console.WriteLine("음악 아이콘을 불러오지 못해 문자 버튼을 사용합니다."); }
        var last = File.Exists(Receipt) ? System.Text.Json.JsonSerializer.Deserialize<Posted>(File.ReadAllText(Receipt)) : null;
        if (_site.LiveSite || _site.Combined)
        {
            if (_site.Combined)
            {
                var trial = (await _client.Rest.GetGuildApplicationCommands(_guild.Id, options: Options(_ct))).Single(_c => _c.Name == _access.Name);
                if (Registration.Remote.Read(trial) != Registration.Expected(_site.App, _guild.Id, trial.Id, _access.Command()))
                { throw new InvalidDataException(); }
                _site.MusicCommand = trial.Id;
            }
            if (_site.MusicCommand == 0) { throw new InvalidDataException(); }
        }
        else
        {
            var existing = await _client.Rest.GetGuildApplicationCommands(_guild.Id, options: Options(_ct));
            if ((await _client.Rest.GetGlobalApplicationCommands(options: Options(_ct))).Count != 0 || last?.Pending == true ||
                existing.Any(_cmd => _cmd.Id != last?.Command || _cmd.ApplicationId != _site.App || _cmd.GuildId != _guild.Id || _cmd.Name != _access.Name))
            { throw new InvalidOperationException(); }
            var command = _access.Command();
            M_Command = existing.SingleOrDefault() ?? await _client.Rest.CreateGuildCommand(command, _guild.Id, Options(_ct));
            var expected = Registration.Expected(_site.App, _guild.Id, M_Command.Id, command);
            if (Registration.Remote.Read(M_Command) != expected) { throw new InvalidDataException(); }
            var found = await _client.Rest.GetGuildApplicationCommands(_guild.Id, options: Options(_ct));
            if (found.Count != 1 || Registration.Remote.Read(found.Single()) != expected) { throw new InvalidDataException(); }
            Console.WriteLine("시험-재생 길드 명령 확인");
        }
        if (_site.Run != null && last?.Pending == true) { throw new InvalidDataException("uncertain trial panel"); }
        if (last?.Message > 0) { await RestoreAsync(last.Message, true); }
        if (_site.Run == null && M_Message == null && (_site.LiveSite || _site.Combined))
        {
            await ReconcileAsync(last?.Pending == true, last?.Key);
        }
        Remember();
        await RefreshAsync();
        await RestoreAsync(M_Message!.Id);
        Console.WriteLine("음악 패널 발행·소유권·재조회 확인");
        if (_access.Interactive)
        {
            _client.MessageDeleted += DeletedAsync;
            _client.MessagesBulkDeleted += DeletedBulkAsync;
            _client.InteractionCreated += ReceiveAsync;
            _client.MessageReceived += MessageAsync;
        }
        if (!_site.LiveSite && !_site.Combined) { _log.Changed += Report; }
    }
    private Task DeletedAsync(Cacheable<IMessage, ulong> _message, Cacheable<IMessageChannel, ulong> _channel) =>
        DeletedBulkAsync([_message], _channel);

    private Task DeletedBulkAsync(IReadOnlyCollection<Cacheable<IMessage, ulong>> _messages, Cacheable<IMessageChannel, ulong> _channel)
    {
        if (_channel.Id != M_MusicId || !_messages.Any(_message => _message.Id == M_Message?.Id)) { return Task.CompletedTask; }
        return DispatchAsync(async () =>
        {
            await M_Edit.WaitAsync(_ct);
            try
            {
                if (!_messages.Any(_m => _m.Id == M_Message?.Id)) { return; }
                M_Message = null;
                M_Revision = -1;
                M_Key = "";
                Remember();
            }
            finally { M_Edit.Release(); }
            await RefreshAsync(true);
        });
    }

    // A Python dashboard or a different bot's post is never an edit target.
    internal static ulong? ChoosePanel(IEnumerable<(ulong Id, IReadOnlyCollection<IMessageComponent> Components)> _owned,
        bool _pending, string? _key)
    {
        ulong? selected = null;
        foreach (var (id, components) in _owned)
        {
            var buttons = components.OfType<ContainerComponent>().SelectMany(_c => _c.Components)
                .OfType<ActionRowComponent>().SelectMany(_row => _row.Components).OfType<ButtonComponent>()
                .Select(_b => _b.CustomId).OfType<string>().Where(_id => _id.StartsWith("m7:", StringComparison.Ordinal)).ToArray();
            if (buttons.Length == 0) { continue; }
            if (selected != null || buttons[0].Split(':') is not [_, var key, _] || !Guid.TryParseExact(key, "N", out _) ||
                _key != null && _key != key || buttons.Any(_id => !_id.StartsWith($"m7:{key}:", StringComparison.Ordinal)) ||
                !new[] { "search", "shelf", "auto", "loop", "volume" }.All(_action => buttons.Contains($"m7:{key}:{_action}")))
            { throw new InvalidDataException("ambiguous music panel"); }
            selected = id;
        }
        if (_pending && selected == null) { throw new InvalidDataException("pending music panel"); }
        return selected;
    }

    private async Task ReconcileAsync(bool _pending, string? _key)
    {
        Check(Music);
        var recent = (await Music.GetMessagesAsync(100, options: Options(_ct)).FlattenAsync()).ToArray();
        var candidates = recent.OfType<IUserMessage>().Where(_m => Owned(_m, M_MusicId) && _m.Source == MessageSource.Bot)
            .Select(_m => (_m.Id, _m.Components));
        if (ChoosePanel(candidates, _pending, _key) is { } id)
        {
            await RestoreAsync(id, _expectedKey: _key);
            Remember();
            M_Posting = null;
        }
        else if (recent.Length == 100) { throw new InvalidDataException("incomplete music history"); }
    }

    internal async Task RestoreAsync(ulong _id, bool _allowMissing = false, string? _expectedKey = null)
    {
        Check(Music);
        IMessage? result;
        try { result = await Music.GetMessageAsync(_id, Options(_ct)); }
        catch (Discord.Net.HttpException error) when (_allowMissing && (int?)error.DiscordCode == 10008) { return; }
        if (_allowMissing && result == null) { return; }
        if (result is not IUserMessage message || !Owned(message, M_MusicId) || message.Source != MessageSource.Bot ||
            ChoosePanel([(message.Id, message.Components)], false, _expectedKey) != _id)
        { throw new InvalidDataException(); }
        M_Message = message;
        M_Attached = message.Attachments.Any(_a => _a.Filename == MusicArt.C_Name);
    }

    internal async Task RefreshAsync(bool _force = false)
    {
        await M_Edit.WaitAsync(_ct);
        try
        {
            var state = _player.State;
            var now = DateTimeOffset.UtcNow;
            if (!_force && M_Message != null && ((M_Revision == state.Revision && !ProgressDue(state, M_Elapsed, now - M_Last)) ||
                now - M_Last < TimeSpan.FromMilliseconds(1200))) { return; }
            Check(Music);
            string key = M_Revision == state.Revision ? M_Key : Id();
            var songs = _library.GetPlayCounts(state.Guild).Take(3).ToList();
            bool connecting = state.Voice.HasValue && (long?)_guild.CurrentUser.VoiceChannel?.Id != state.Voice;
            var cover = _access.IsTrial ? null : await M_Cover.ResolveAsync(state.Current, _ct);
            var latest = _player.State;
            if (latest.Revision != state.Revision) { return; }
            state = latest;
            var view = MusicUi.Panel(state, songs, _access.IsTrial, connecting);
            if (_access.IsTrial) { cover = view.Cover; }
            if (cover == MusicArt.C_Url && !_guild.CurrentUser.GetPermissions(Music).AttachFiles) { cover = null; }
            bool attach = cover == MusicArt.C_Url;
            using var image = attach && (!M_Attached || M_Message == null) ? new MemoryStream(MusicArt.S_Image, false) : null;
            Check(Music);
            var card = (view with { Cover = cover }).Build("m7:" + key + ":", _site.Run?.TextOnly == true ? null : M_Icons);
            if (M_Posting != null)
            {
                if (!_site.LiveSite && !_site.Combined) { throw new InvalidOperationException(); }
                if (_site.Run != null) { throw new InvalidDataException("uncertain send"); }
                await ReconcileAsync(true, M_Posting);
                Check(Music);
            }
            if (M_Message == null)
            {
                Remember(key);
                M_Posting = key;
                try
                {
                    const MessageFlags C_Flags = MessageFlags.ComponentsV2 | MessageFlags.SuppressNotification;
                    M_Message = image == null
                        ? await Music.SendMessageAsync(components: card, allowedMentions: AllowedMentions.None, options: Options(_ct), flags: C_Flags)
                        : await Music.SendFileAsync(image, MusicArt.C_Name, components: card, allowedMentions: AllowedMentions.None,
                            options: Options(_ct), flags: C_Flags);
                    _site.Run?.Own(M_Message);
                }
                catch (Discord.Net.HttpException error) when ((int)error.HttpCode is >= 400 and < 500)
                {
                    Remember();
                    M_Posting = null;
                    throw;
                }
                Remember();
                M_Posting = null;
            }
            else
            {
                if (!Owned(M_Message, M_MusicId) || _site.Run?.Owns(M_Message) == false) { throw new InvalidDataException(); }
                try
                {
                    await M_Message.ModifyAsync(_m =>
                    {
                        _m.Components = card;
                        _m.AllowedMentions = AllowedMentions.None;
                        if (image != null) { _m.Attachments = new[] { new FileAttachment(image, MusicArt.C_Name) }; }
                        else if (!attach && M_Attached) { _m.Attachments = Array.Empty<FileAttachment>(); }
                    }, Options(_ct));
                }
                catch (Discord.Net.HttpException error) when ((int?)error.DiscordCode == 10008)
                {
                    M_Message = null; M_Key = ""; M_Revision = -1; Remember(); return;
                }
                Edits++;
            }
            M_Attached = attach;
            M_Elapsed = state.Elapsed;
            M_Last = DateTimeOffset.UtcNow; M_Revision = state.Revision; M_Key = key; M_Top = songs;
        }
        finally { M_Edit.Release(); }
    }

    internal async Task DiagnosticsAsync()
    {
        while (M_Errors.TryDequeue(out var error))
        {
            Check(Log);
            var card = Admin.Error(error);
            IUserMessage message;
            if (M_Cards.TryGetValue(error.CorrelationId, out var old))
            {
                message = old.Message;
                if (!Owned(message, _site.AdminChannel)) { throw new InvalidDataException(); }
                await message.ModifyAsync(_m => { _m.Embed = card.Embed; _m.Components = card.Components; _m.AllowedMentions = AllowedMentions.None; }, Options(_ct));
            }
            else
            {
                message = await Log.SendMessageAsync(embed: card.Embed, components: card.Components, allowedMentions: AllowedMentions.None,
                    flags: MessageFlags.SuppressNotification, options: Options(_ct));
            }
            M_Cards[error.CorrelationId] = (message, error);
            Console.WriteLine($"진단 {error.Code} · {Admin.Stage(error.State)} · {error.Attempt}/{error.Limit}");
        }
    }

    internal async Task CloseAsync()
    {
        _log.Changed -= Report;
        _client.MessageDeleted -= DeletedAsync;
        _client.MessagesBulkDeleted -= DeletedBulkAsync;
        _client.InteractionCreated -= ReceiveAsync;
        _client.MessageReceived -= MessageAsync;
        if (_site.LiveSite || _site.Combined)
        {
            await M_Tasks.DrainAsync().WaitAsync(TimeSpan.FromSeconds(6));
            return;
        }
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        int errors = 0;
        try { await M_Tasks.DrainAsync().WaitAsync(end.Token); } catch (Exception) { errors++; }
        foreach (var message in M_Cards.Values.Select(_pair => _pair.Message).Append(M_Message))
        {
            if (message == null || message.IsPinned) { continue; }
            if (!Owned(message, M_MusicId) && !Owned(message, _site.AdminChannel)) { errors++; continue; }
            try { await message.DeleteAsync(Options(end.Token)); } catch (Exception) { errors++; }
        }
        if (M_Command?.ApplicationId == _site.App && M_Command.GuildId == _guild.Id)
        {
            try
            {
                await M_Command.DeleteAsync(Options(end.Token));
                if ((await _client.Rest.GetGuildApplicationCommands(_guild.Id, options: Options(end.Token))).Count != 0) { errors++; }
            }
            catch (Exception) { errors++; }
        }
        Console.WriteLine($"음악 패널 편집 {Edits}회 · 사건 카드 {M_Cards.Count}개 · 정리 오류 {errors}건");
        if (errors != 0) { throw new InvalidDataException(); }
        if (M_Command != null && M_Posting == null && M_Message != null && !M_Message.IsPinned) { File.Delete(Receipt); }
    }
}
