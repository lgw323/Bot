using System.Security.Cryptography;
using Discord;
using Discord.Rest;

namespace DiscordBot.Worker;

internal interface ICodexPanelChannel
{
    Task ValidateAsync(CancellationToken _token);
    Task<CodexPanelId?> LocateAsync(CodexPanelId? _expected, CancellationToken _token);
    Task<ulong> PutAsync(ulong? _id, Card _card, CancellationToken _token);
    Task PinAsync(ulong _id, CancellationToken _token);
}

internal sealed class CodexPublisher(CodexMonitor _monitor, ICodexPanelChannel _channel, TimeProvider _clock, Diagnostics? _log = null) : IDisposable
{
    private CardArt? M_Art;
    public void Dispose() => M_Art?.Dispose();

    private readonly TrendCache M_Trend = new(15);
    private string? M_Priority;
    private DateTimeOffset M_Last;
    private long M_Connection = -1;
    private CodexState? M_Current;

    internal async Task RefreshAsync(long _connection, CancellationToken _token)
    {
        var now = _clock.GetUtcNow();
        bool error = _monitor.StorageError;
        var state = error ? M_Current ?? throw new InvalidDataException() : _monitor.Snapshot();
        string priority = error ? "storage" : CodexPanel.Priority(state, now);
        M_Current = state;
        if (M_Connection == _connection && priority == M_Priority && now < M_Last.AddSeconds(125)) { return; }
        await _channel.ValidateAsync(_token);
        var expected = state.Panel;
        var found = await _channel.LocateAsync(expected, _token);
        if (found != null && expected != null && (found.Nonce != expected.Nonce ||
            expected.Message != null && expected.Message != found.Message)) { throw new InvalidDataException(); }
        if (found == null)
        {
            if (error || expected is { Message: null }) { throw new InvalidDataException("panel delivery uncertain"); }
            var claim = new CodexPanelId(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), null);
            _monitor.SavePanel(expected, claim);
            expected = claim;
        }
        var nonce = found?.Nonce ?? expected!.Nonce;
        var card = CodexPanel.Build(state, nonce, now, _storage: error);
        var graph = await M_Trend.ReadAsync(now, () =>
        {
            using var canvas = new CardCanvas(M_Art ??= new CardArt(), [], _token);
            var a = state.Activity;
            DateTimeOffset? latest = new[] { a.Feed.Attempt, a.Forecast.Attempt }.Max();
            return canvas.ActivityImage(_monitor.Samples.Read(a, now), now, latest);
        }, _log, _token);
        card = card with { Trend = graph };
        ulong id;
        try { id = await _channel.PutAsync(found?.Message, card, _token); }
        catch (Exception failure) when (found == null && (failure is UnauthorizedAccessException or Discord.Net.RateLimitedException ||
            failure is Discord.Net.HttpException http && (int)http.HttpCode is 400 or 403 or 413 or 429))
        {
            // Only a definitive rejection can release this generation. Timeouts still require history reconciliation.
            _monitor.SavePanel(expected, state.Panel);
            throw;
        }
        var published = new CodexPanelId(nonce, id);
        if (found == null && await _channel.LocateAsync(published, _token) != published)
        {
            throw new InvalidDataException("panel readback");
        }
        if (found != null && published != found) { throw new InvalidDataException(); }
        if (expected != published) { _monitor.SavePanel(expected, published); }
        state.Panel = published;
        M_Priority = priority;
        M_Last = now;
        M_Connection = _connection;
        await _channel.PinAsync(id, _token);
    }
}

internal sealed partial class CodexDiscord : ICodexPanelChannel
{
    private IUserMessage? M_Panel;

    internal static CodexPanelId? Identify(IMessage _message, ulong _bot, ulong _channel)
    {
        if (_message.Author.Id != _bot || _message.Channel.Id != _channel) { return null; }
        var buttons = PanelLayout.Rows(_message).OfType<ActionRowComponent>().SelectMany(_r => _r.Components).OfType<ButtonComponent>().ToArray();
        var ids = buttons.Select(_b => _b.CustomId).Where(_id => _id?.StartsWith(CodexPanel.C_Prefix, StringComparison.Ordinal) == true).ToArray();
        var marker = PanelLayout.Footer(_message, CodexPanel.C_Title);
        if (ids.Length == 0 && marker == null && !_message.Embeds.Any(_e => _e.Title == CodexPanel.C_Title)) { return null; }
        if ((marker == null && ChannelMessage.Body(_message)?.Title != CodexPanel.C_Title) ||
            !buttons.Any(_b => _b.Url == CodexMessage.C_Usage) ||
            !buttons.Any(_b => _b.Url == CodexSource.C_Site)) { throw new InvalidDataException(); }
        // Only the previous panel generation used a history button. Do not accept conflicting identifiers.
        string? footer = PanelStore.Generation(marker);
        string nonce = ids.Length switch
        {
            0 when footer != null && buttons.All(_b => _b.Style == ButtonStyle.Link) => footer,
            1 when footer == null => ids[0][CodexPanel.C_Prefix.Length..],
            _ => throw new InvalidDataException()
        };
        var panel = new CodexPanelId(nonce, _message.Id);
        return panel.Valid ? panel : throw new InvalidDataException();
    }

    public async Task<CodexPanelId?> LocateAsync(CodexPanelId? _expected, CancellationToken _token)
    {
        var channel = Channel();
        if (await _client.Rest.GetChannelAsync(channel.Id, Options(_token)) is not RestTextChannel rest ||
            rest.GuildId != _route.Guild || rest.Id != channel.Id) { throw new UnauthorizedAccessException(); }
        CodexPanelId? Match(IMessage _m) => Identify(_m, _client.CurrentUser.Id, _route.Channel);
        M_Panel = null;
        if (_expected?.Message is { } id && await rest.GetMessageAsync(id, Options(_token)) is { } known)
        {
            if (Match(known) != _expected || known is not IUserMessage message) { throw new InvalidDataException(); }
            M_Panel = message;
            return _expected;
        }
        // 저장된 메시지가 없을 때만 전체 기록을 대조한다. 중간에 조회가 실패하면 발행하지 않는다.
        ulong? before = null;
        CodexPanelId? result = null;
        while (true)
        {
            var page = (await (before is { } cursor ? rest.GetMessagesAsync(cursor, Direction.Before, 100, Options(_token)) :
                rest.GetMessagesAsync(100, Options(_token))).FlattenAsync()).ToArray();
            foreach (var row in page)
            {
                if (row.Id == _expected?.Message) { throw new InvalidDataException(); }
                if (Match(row) is not { } match) { continue; }
                if (result != null || row is not IUserMessage message) { throw new InvalidDataException(); }
                result = match;
                M_Panel = message;
            }
            if (page.Length < 100) { return result; }
            ulong next = page.Min(_m => _m.Id);
            if (next >= before) { throw new InvalidDataException(); }
            before = next;
        }
    }

    public async Task<ulong> PutAsync(ulong? _id, Card _card, CancellationToken _token)
    {
        var channel = Channel();
        if (_id != null && M_Panel?.Id != _id) { throw new InvalidDataException(); }
        M_Panel = await ChannelMessage.WriteAsync(channel, _id == null ? null : M_Panel, _card,
            channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token));
        return M_Panel.Id;
    }

    public async Task PinAsync(ulong _id, CancellationToken _token)
    {
        var channel = Channel();
        if (M_Panel is { IsPinned: false } message && message.Id == _id && channel.Guild.CurrentUser.GetPermissions(channel).PinMessages)
        {
            await message.PinAsync(Options(_token));
        }
    }
}
