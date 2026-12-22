using System.Globalization;
using Discord;
using Discord.WebSocket;

namespace DiscordBot.Worker;

internal sealed partial class MusicDesk
{
    private long? UserVoice(ulong _id)
    {
        var id = _guild.GetUser(_id)?.VoiceChannel?.Id;
        if (!id.HasValue || !_site.IsVoice(id.Value) || !_safe() ||
            _guild.GetVoiceChannel(id.Value) is not { } voice || !DiscordBinding.Allows(_guild.CurrentUser.GetPermissions(voice), true)) { return null; }
        var me = _guild.CurrentUser;
        if (me.VoiceChannel != null && me.VoiceChannel.Id != id.Value) { return null; }
        return (long)id.Value;
    }


    private Task DispatchAsync(Func<Task> _run)
    {
        M_Tasks.Submit(async () =>
        {
            try { await _run(); }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
            catch (Exception error) { _log.Report(error, Operation.Audio, Guid.NewGuid()); }
        });
        return Task.CompletedTask;
    }
    private Task MessageAsync(SocketMessage _message)
    {
        if (_message.Channel.Id != M_MusicId) { return Task.CompletedTask; }
        ulong sender = _message.Author.Id;
        long user = _access.Member(sender);
        if (user == 0 || _message.Author.IsBot || _message is not SocketUserMessage msg ||
            msg.Channel is not SocketTextChannel text || text.Guild.Id != _guild.Id || !_safe() ||
            Track.Link(msg.Content, msg.Attachments.Count != 0, msg.IsPinned) is not string link || !M_Seen.Claim(msg.Id, msg.Timestamp)) { return Task.CompletedTask; }
        return DispatchAsync(async () =>
        {
            bool added;
            try
            {
                added = await _player.RequestAsync(msg.Id, user, () => UserVoice(sender), async _c =>
                {
                    var tracks = await _player.SearchAsync(link, user, _c);
                    if (tracks.Length == 0) { _player.LookupFailed("재생할 곡을 찾지 못했습니다."); }
                    return tracks;
                }, _ct);
            }
            catch (Exception error) when (!_ct.IsCancellationRequested && error is MediaFailure or ToolFailure or TimeoutException or OperationCanceledException)
            {
                _player.LookupFailed(LookupReason(error));
                return;
            }
            if (!added) { return; }
            if (_site.Run != null) { _site.Run.Mark("link"); return; }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            limit.CancelAfter(3000);
            await RefreshAsync(true).WaitAsync(limit.Token);
            Check(Music);
            if (!_guild.CurrentUser.GetPermissions(Music).ManageMessages) { return; }
            var found = await _client.Rest.GetChannelAsync(M_MusicId, Options(_ct)) as IMessageChannel;
            if (found == null || await found.GetMessageAsync(msg.Id, CacheMode.AllowDownload, Options(_ct)) is not IUserMessage current ||
                current.Channel.Id != M_MusicId || current.Author.Id != sender ||
                Track.Link(current.Content, current.Attachments.Count != 0, current.IsPinned) != link) { return; }
            Check(Music);
            await current.DeleteAsync(Options(_ct));
        });
    }

    private string LookupReason(Exception _error)
    {
        var issue = _log.Report(_error, Operation.Audio, Guid.NewGuid());
        return MediaFailure.Reason(issue.Code) ?? "곡 정보를 가져오지 못했습니다.";
    }

    private Task ReceiveAsync(SocketInteraction _event)
    {
        if (_site.Combined && _event.ChannelId != M_MusicId) { return Task.CompletedTask; }
        if (_event.GuildId != _guild.Id || _event.User.IsBot || _access.Member(_event.User.Id) == 0 || (_event.ChannelId != M_MusicId && _event.ChannelId != _site.AdminChannel) ||
            !_safe() || !M_Seen.Claim(_event.Id, _event.CreatedAt)) { return Task.CompletedTask; }
        return DispatchAsync(() => HandleAsync(_event));
    }

    private string CreateTicket(ulong _owner, string _action, long _revision, MusicPage? _page = null, DateTimeOffset? _until = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in M_Tickets.Where(_v => _v.Value.Until <= now)) { M_Tickets.TryRemove(item.Key, out _); }
        if (M_Tickets.Count >= 128) { throw new InvalidOperationException(); }
        string key = Id();
        M_Tickets[key] = new(_owner, M_Message!.Id, _revision, _action, _page, _until ?? now.AddSeconds(_action is "leave" or "delete" or "clear" ? 30 : 180));
        return "p7:" + key + ":";
    }

    private async Task HandleAsync(SocketInteraction _e)
    {
        var options = Options(_ct);
        ulong actor = _e.User.Id;
        long user = _access.Member(actor);
        if (user == 0 || !_safe() || _e.GuildId != _guild.Id || _guild.GetUser(actor) is not { IsBot: false }) { return; }
        long? Voice() => UserVoice(actor);
        bool CanControl() => _safe() && _guild.GetUser(actor) is { } member &&
            _access.Controls(actor, member.GuildPermissions.Administrator, Voice(), _player.State.Voice);
        string Issue(string _action, long _revision, MusicPage? _page = null, DateTimeOffset? _until = null) =>
            CreateTicket(actor, _action, _revision, _page, _until);
        async Task ReplyAsync(string _text)
        {
            if (_text is MusicUi.C_Denied or MusicUi.C_Stale) { await ShowAsync(MusicUi.Notice(_text), ""); return; }
            if (_e.HasResponded) { await _e.FollowupAsync(_text, ephemeral: true, allowedMentions: AllowedMentions.None, options: options); }
            else { await _e.RespondAsync(_text, ephemeral: true, allowedMentions: AllowedMentions.None, options: options); }
        }
        async Task ShowAsync(MusicView _view, string _prefix)
        {
            var card = _view.Build(_prefix, M_Icons);
            if (_e.HasResponded) { await _e.FollowupAsync(ephemeral: true, components: card, allowedMentions: AllowedMentions.None, flags: MessageFlags.ComponentsV2, options: options); }
            else { await _e.RespondAsync(ephemeral: true, components: card, allowedMentions: AllowedMentions.None, flags: MessageFlags.ComponentsV2, options: options); }
        }
        async Task AddAsync(Func<CancellationToken, Task<Track[]>> _resolve)
        {
            if (!_e.HasResponded) { await _e.DeferAsync(true, options); }
            bool ok;
            try { ok = await _player.RequestAsync(_e.Id, user, Voice, _resolve, _ct); }
            catch (Exception error) when (!_ct.IsCancellationRequested && error is MediaFailure or ToolFailure or TimeoutException or OperationCanceledException)
            {
                await ReplyAsync("신청 실패 · " + LookupReason(error));
                return;
            }
            await ReplyAsync(ok ? "대기열에 추가했습니다. 재생이 시작되면 패널에 표시됩니다." : "신청할 수 없습니다. 곡 정보와 음성 채널, 대기열을 확인하세요.");
        }
        async Task SearchAsync(string _query)
        {
            await _e.DeferAsync(true, options);
            if (Track.Link(_query) != null) { await AddAsync(_t => _player.SearchAsync(_query, user, _t)); return; }
            Track[] songs;
            try { songs = await _player.SearchAsync(_query, user, _ct); }
            catch (Exception error) when (!_ct.IsCancellationRequested && error is MediaFailure or ToolFailure or TimeoutException or OperationCanceledException)
            {
                await ReplyAsync("검색 실패 · " + LookupReason(error));
                return;
            }
            if (songs.Length > 0) { _site.Run?.Mark(_site.Run.Options.Media ? "external.search" : "tone.search"); }
            if (songs.Length == 0) { await ReplyAsync("노래 정보를 찾을 수 없습니다."); return; }
            var page = new MusicPage("search", songs, 0);
            await ShowAsync(page.Render(), Issue("search", 0, page));
        }

        if (!_safe() || DateTimeOffset.UtcNow >= _e.CreatedAt.AddSeconds(3)) { return; }
        if (_e.ChannelId == _site.AdminChannel)
        {
            if (_e is SocketMessageComponent detail && detail.Data.CustomId.StartsWith("detail:", StringComparison.Ordinal) &&
                Guid.TryParseExact(detail.Data.CustomId[7..], "N", out var correlation) && M_Cards.TryGetValue(correlation, out var card) &&
                card.Message.Id == detail.Message.Id && Owned(detail.Message, _site.AdminChannel) && _guild.GetUser(actor) is { } member && _access.Admin(actor, member.GuildPermissions.Administrator) &&
                DateTimeOffset.UtcNow < card.Error.KoreanTime.AddMinutes(10) && _safe())
            { await _e.RespondAsync(components: Admin.DetailView(card.Error), ephemeral: true, flags: MessageFlags.ComponentsV2, allowedMentions: AllowedMentions.None, options: options); }
            else { await ReplyAsync(MusicUi.C_Stale); }
            return;
        }
        if (_e is SocketSlashCommand slash && slash.Data.Id == (M_Command?.Id ?? _site.MusicCommand) && slash.Data.Name == _access.Name)
        { await SearchAsync(slash.Data.Options.Single().Value.ToString()!); return; }
        string[] parts = (_e switch { SocketMessageComponent b => b.Data.CustomId, SocketModal m => m.Data.CustomId, _ => "" }).Split(':');
        if (parts.Length != 3) { return; }
        var state = _player.State;
        string op = parts[2];
        double volume = 0;
        int[]? selection = null;
        if (parts[0] == "m7" && _e is SocketMessageComponent click && click.Message.Id == M_Message?.Id &&
            Owned(click.Message, M_MusicId) && parts[1] == M_Key && state.Revision == M_Revision)
        {
            switch (op)
            {
                case "search" or "volume":
                    if (op == "volume" && !CanControl()) { await ReplyAsync(MusicUi.C_Denied); return; }
                    await click.RespondWithModalAsync(MusicUi.Form(op, Issue(op, state.Revision) + op, state.Volume), options); return;
                case "pick" when int.TryParse(click.Data.Values.SingleOrDefault(), out int i) && i >= 0 && i < M_Top.Count:
                    var picked = M_Top[i].Song;
                    await AddAsync(_t => _player.SearchAsync(picked.Url, user, _t)); return;
                case "queue" or "shelf":
                    var items = op == "queue" ? state.Queue : MusicUi.Shelf(_shelf.List(user), user, state);
                    var page = new MusicPage(op, items, state.Revision);
                    _site.Run?.Mark("open." + op);
                    await ShowAsync(page.Render(), Issue(op, state.Revision, page)); return;
                case "favorite" when state.Current != null:
                    await _e.DeferAsync(true, options);
                    await ReplyAsync(await _shelf.SaveAsync(user, state.Current, _ct) ? "보관함에 저장했습니다." : "이미 저장한 곡입니다."); return;
                case "loop" or "auto" or "pause" or "skip": break;
                case "more":
                    await ShowAsync(MusicUi.More(state), Issue(op, state.Revision)); return;
                default: await ReplyAsync(MusicUi.C_Stale); return;
            }
        }
        else if (parts[0] == "p7" && M_Tickets.TryGetValue(parts[1], out var ticket) && ticket.Valid(actor, M_Message!.Id, state.Revision, DateTimeOffset.UtcNow) && M_Tickets.TryRemove(parts[1], out _))
        {
            if (ticket.Action == "more" && _e is SocketMessageComponent)
            {
                if (op == "queue" && state.Queue.Length == 0)
                { await ShowAsync(new MusicPage("queue", [], state.Revision).Render(), ""); return; }
                if (op != "leave") { await ReplyAsync(MusicUi.C_Stale); return; }
                if (!CanControl()) { await ReplyAsync(MusicUi.C_Denied); return; }
                await ShowAsync(MusicUi.Confirm(op, state, state.Queue.Length), Issue(op, state.Revision)); return;
            }
            if (_e is SocketModal modal && ticket.Action == op)
            {
                var value = modal.Data.Components.Single(_x => _x.CustomId == "answer").Value.Trim();
                if (op == "search") { await SearchAsync(value); return; }
                if (op != "volume" || !double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out volume) || volume is not (>= 0 and <= 200))
                { await ReplyAsync("음량은 0~200 사이의 숫자로 입력하세요."); return; }
                volume /= 100;
            }
            else if (_e is SocketMessageComponent button && ticket.Action is "clear" or "delete" or "leave")
            {
                if (op != "yes") { await ReplyAsync("취소했습니다."); return; }
                op = ticket.Action;
                if (op == "delete" && ticket.Page is { } shelf)
                {
                    var expected = shelf.Tracks.Select(_x => new Song(_x.Url, _x.Title)).ToArray();
                    await ReplyAsync(await _shelf.DeleteAsync(user, expected, shelf.Selected.ToArray(), _ct) ? "선택한 곡을 삭제했습니다." : MusicUi.C_Stale); return;
                }
            }
            else if (ticket.Page is { } page && _e is SocketMessageComponent component)
            {
                if (page.Change(op, component.Data.Values))
                {
                    if (page.Kind == "search" && page.Selected.Count == 1) { await AddAsync(_ => Task.FromResult(new[] { page.Tracks[page.Selected.Min] })); return; }
                    var fresh = page.Render().Build(Issue(ticket.Action, ticket.Revision, page, ticket.Until), M_Icons);
                    await component.UpdateAsync(_m => { _m.Components = fresh; _m.AllowedMentions = AllowedMentions.None; }, options); return;
                }
                selection = page.Selected.ToArray();
                if (op == "add" && page.Kind == "shelf")
                {
                    if (!_shelf.List(user).SequenceEqual(page.Tracks.Select(_t => new Song(_t.Url, _t.Title)))) { await ReplyAsync(MusicUi.C_Stale); return; }
                    await AddAsync(_ => Task.FromResult(selection.Select(_i => page.Tracks[_i]).ToArray())); return;
                }
                if (op == "clear" || op == "delete" && page.Deleting)
                {
                    if (op == "clear" && !CanControl()) { await ReplyAsync(MusicUi.C_Denied); return; }
                    await ShowAsync(MusicUi.Confirm(op, state, op == "clear" ? state.Queue.Length : selection.Length), Issue(op, state.Revision, page)); return;
                }
                if (page.Kind != "queue" || op is not ("remove" or "first" or "shuffle")) { await ReplyAsync(MusicUi.C_Stale); return; }
            }
            else { await ReplyAsync(MusicUi.C_Stale); return; }
        }
        else { await ReplyAsync(MusicUi.C_Stale); return; }
        if (!CanControl()) { await ReplyAsync(MusicUi.C_Denied); return; }
        if (!_player.Control(state.Revision, CanControl, op, volume, selection)) { await ReplyAsync(MusicUi.C_Stale); return; }
        _site.Run?.Mark("control." + op);
        await ReplyAsync(op == "volume" ? $"음량을 {volume * 100:0.##}%로 변경했습니다." : "반영했습니다.");
        if (op == "volume") { await _library.SetVolumeAsync(state.Guild, volume, _ct); }
        if (op == "leave") { await _output.DisconnectAsync(); }
    }
}
