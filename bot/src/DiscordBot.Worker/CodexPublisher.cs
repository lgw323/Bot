using System.Security.Cryptography;
using Discord;
using Discord.Rest;
using Discord.WebSocket;

namespace DiscordBot.Worker;

internal interface ICodexPanelChannel
{
    Task ValidateAsync(CancellationToken _token);
    Task<CodexPanelId?> LocateAsync(CodexPanelId? _expected, CancellationToken _token);
    Task<ulong> PutAsync(ulong? _id, Card _card, CancellationToken _token);
    Task PinAsync(ulong _id, CancellationToken _token);
}

internal sealed class CodexPublisher(CodexMonitor _monitor, ICodexPanelChannel _channel, TimeProvider _clock)
{
    private string? M_Priority;
    private DateTimeOffset M_Last;
    private long M_Connection = -1;
    internal bool StorageError => _monitor.StorageError;
    internal CodexState? Current { get; private set; }

    internal async Task RefreshAsync(long _connection, CancellationToken _token)
    {
        var now = _clock.GetUtcNow();
        bool error = _monitor.StorageError;
        var state = error ? Current ?? throw new InvalidDataException() : _monitor.Snapshot();
        string priority = error ? "storage" : CodexPanel.Priority(state, now);
        Current = state;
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
        ulong id = await _channel.PutAsync(found?.Message, card, _token);
        var published = new CodexPanelId(nonce, id);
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
        var buttons = _message.Components.OfType<ActionRowComponent>().SelectMany(_r => _r.Components).OfType<ButtonComponent>().ToArray();
        var ids = buttons.Select(_b => _b.CustomId).Where(_id => _id?.StartsWith(CodexPanel.C_Prefix, StringComparison.Ordinal) == true).ToArray();
        if (ids.Length == 0 && !_message.Embeds.Any(_e => _e.Title == CodexPanel.C_Title)) { return null; }
        if (ids.Length != 1 || _message.Embeds.Count != 1 || _message.Embeds.Single().Title != CodexPanel.C_Title ||
            !buttons.Any(_b => _b.Url == CodexMessage.C_Usage) || !buttons.Any(_b => _b.Url == CodexSource.C_Site))
        {
            throw new InvalidDataException();
        }
        var panel = new CodexPanelId(ids[0][CodexPanel.C_Prefix.Length..], _message.Id);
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
        if (_id == null)
        {
            M_Panel = await channel.SendMessageAsync(embed: _card.Embed, components: _card.Components,
                allowedMentions: AllowedMentions.None, options: Options(_token));
        }
        else
        {
            if (M_Panel == null || M_Panel.Id != _id) { throw new InvalidDataException(); }
            await M_Panel.ModifyAsync(_p =>
            {
                _p.Embed = _card.Embed;
                _p.Components = _card.Components!;
                _p.AllowedMentions = AllowedMentions.None;
            }, Options(_token));
        }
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

    internal async Task DetailsAsync(SocketMessageComponent _click, CodexPublisher _publisher, CancellationToken _token)
    {
        bool Allowed(CodexState? _state) => _state?.Panel is { } panel && panel.Message == _click.Message.Id &&
            _route.Allows(_click.GuildId ?? 0, _click.ChannelId ?? 0, _click.User.Id, _click.User.IsBot, _click.Channel is SocketTextChannel) &&
            _click.Data.CustomId == CodexPanel.C_Prefix + panel.Nonce && Identify(_click.Message, _client.CurrentUser.Id, _route.Channel) == panel;
        if (!Allowed(_publisher.Current)) { return; }
        await _click.DeferAsync(ephemeral: true, options: Options(_token));
        await ValidateAsync(_token);
        var state = _publisher.Current;
        if (state?.Panel == null || !Allowed(state)) { return; }
        var card = CodexPanel.Build(state, state.Panel.Nonce, DateTimeOffset.UtcNow, true, _publisher.StorageError);
        await _click.FollowupAsync(embed: card.Embed, ephemeral: true, allowedMentions: AllowedMentions.None, options: Options(_token));
    }
}
