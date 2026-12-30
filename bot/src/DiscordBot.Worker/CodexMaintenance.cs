using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discord;

namespace DiscordBot.Worker;

// A plan is bound to one destination, the latest source, the editable receipt and the exact removal set.
internal sealed record CodexTarget(ulong Id, string Receipt);
internal sealed record CodexRepost(string Plan, string Receipt, string Key, ulong? Message, CodexTarget[] Remaining);
internal sealed record CodexReview(string? Plan, int Targets, int Protected, int Unknown, int Removed, int Failed, bool Published);
internal sealed record CodexRow(ulong Id, string? Receipt, bool Pinned, string? Panel = null, bool Completed = false);

internal interface ICodexArchive : ICodexChannel
{
    Task<CodexRow[]> ReadAsync(CancellationToken _token);
    Task<CodexRow[]> ReadPageAsync(ulong? _before, CancellationToken _token);
    Task<CodexRow?> LookupAsync(ulong _id, CancellationToken _token);
    Task<bool> VerifyAsync(ulong _id, CodexMessage _expected, CancellationToken _token);
    Task<bool> RemoveAsync(CodexTarget _target, CancellationToken _token);
}

internal sealed partial class CodexDiscord : ICodexArchive
{
    public Task<CodexRow[]> ReadAsync(CancellationToken _token) => ReadPageAsync(null, _token);

    public async Task<CodexRow[]> ReadPageAsync(ulong? _before, CancellationToken _token)
    {
        var channel = await ArchiveAsync(_token);
        var page = _before is { } before
            ? channel.GetMessagesAsync(before, Direction.Before, 100, Options(_token))
            : channel.GetMessagesAsync(100, options: Options(_token));
        return (await page.FlattenAsync()).Select(Describe).ToArray();
    }

    public async Task<CodexRow?> LookupAsync(ulong _id, CancellationToken _token)
    {
        var message = await ReadBackAsync(_id, _token);
        return message == null ? null : message.Id == _id ? Describe(message) : throw new InvalidDataException();
    }

    private CodexRow Describe(IMessage _message)
    {
        var channel = Channel();
        var embed = ChannelMessage.Body(_message);
        string? footer = PanelLayout.Footer(_message, CodexMessage.C_Title) ?? embed?.Footer?.Text;
        string? receipt = footer?.StartsWith(CodexMessage.C_Footer, StringComparison.Ordinal) == true
            ? footer[CodexMessage.C_Footer.Length..] : null;
        bool owned = receipt != null && CodexMessage.Matches(_message, _client.CurrentUser.Id, channel.Id, receipt);
        string? headline = PanelLayout.Box(_message)?.Components.OfType<TextDisplayComponent>().FirstOrDefault()?.Content
            .Split('\n').FirstOrDefault(_line => _line.StartsWith("## ", StringComparison.Ordinal));
        bool completed = headline is "## ✅ 초기화 완료 발표" or "## ✅ 리셋 완료 발표" or "## ✅ 사용량 리셋 확인" ||
            embed?.Title is "Codex 초기화 완료 발표" or "Codex 사용량 리셋 완료 발표" or "Codex 사용량 리셋 확인";
        return new(_message.Id, owned ? receipt : null, _message.IsPinned,
            Identify(_message, _client.CurrentUser.Id, channel.Id)?.Nonce, owned && completed);
    }

    private async Task<Discord.Rest.RestTextChannel> ArchiveAsync(CancellationToken _token)
    {
        var channel = Channel();
        if (await _client.Rest.GetChannelAsync(channel.Id, Options(_token)) is not Discord.Rest.RestTextChannel rest ||
            rest.Id != channel.Id || rest.GuildId != _route.Guild) { throw new UnauthorizedAccessException(); }
        return rest;
    }

    private async Task<IMessage?> ReadBackAsync(ulong _id, CancellationToken _token) =>
        await (await ArchiveAsync(_token)).GetMessageAsync(_id, Options(_token));

    public async Task<bool> VerifyAsync(ulong _id, CodexMessage _expected, CancellationToken _token)
    {
        var channel = Channel();
        var row = await ReadBackAsync(_id, _token);
        var card = _expected.Card;
        var receipt = card.Embed.Footer!.Value.Text[CodexMessage.C_Footer.Length..];
        if (row == null || row.Id != _id || !CodexMessage.Matches(row, _client.CurrentUser.Id, channel.Id, receipt) ||
            row.MentionedUserIds.Count > 0 || !string.IsNullOrEmpty(row.Content) || PanelLayout.Box(row) is not { } box) { return false; }
        string banner = Picture.Banner(card.Banner!).Name;
        var expected = PanelLayout.Build(card with { Embed = card.Embed.ToEmbedBuilder().WithTitle(CodexMessage.C_Title).Build() }, banner, null);
        return PanelLayout.Same(box, expected);
    }

    public async Task<bool> RemoveAsync(CodexTarget _target, CancellationToken _token)
    {
        var channel = Channel();
        var row = await ReadBackAsync(_target.Id, _token);
        if (row == null) { return false; }
        if (row.Id != _target.Id || row.IsPinned ||
            !CodexMessage.Matches(row, _client.CurrentUser.Id, channel.Id, _target.Receipt)) { return false; }
        var options = Options(_token);
        options.RetryMode = RetryMode.RetryRatelimit;
        await Channel().DeleteMessageAsync(row.Id, options);
        return true;
    }
}

internal static class CodexMaintenance
{
    internal static bool Expired(CodexCase _case, DateTimeOffset _now) =>
        _case.NextHours == 0 && _case.Pending == null && (_case.Current.Kind == CodexKind.Closed ||
            _case.Current.Kind == CodexKind.Watch && _case.Current.Deadline <= _now);

    private static string Digest(string _text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_text)));

    internal static async Task<CodexReview> RunAsync(CodexState _state, CodexSnapshot _source, DateTimeOffset _now,
        ICodexArchive _channel, string _request, Action _save, CancellationToken _token)
    {
        if (_request == "auto-v2")
        {
            return await CodexRetention.SweepAsync(_state, _source, _now, _channel, _save, _token);
        }
        await _channel.ValidateAsync(_token);
        var rows = await _channel.ReadAsync(_token);
        var latest = _state.Cases.Where(_c => _c.Current.Reset).OrderByDescending(_c => _c.Current.Latest).Take(2).ToArray();
        var entry = latest.FirstOrDefault();
        var current = entry?.Current;
        var prior = _state.Repost;
        int unknown = 0;
        var targets = new List<CodexTarget>();
        var history = _state.Cases.SelectMany(_c => _c.History.Where(_h => _h.Message != null)
            .Select(_h => (Case: _c, Id: _h.Message!.Value, _h.Receipt))).Distinct().ToLookup(_h => _h.Id);
        foreach (var row in rows)
        {
            if (row.Pinned || row.Id == _state.Panel?.Message || row.Id == prior?.Message) { continue; }
            if (history[row.Id].ToArray() is not [var proof] || proof.Receipt != row.Receipt)
            {
                if (history.Contains(row.Id) || row.Receipt != null && row.Receipt != prior?.Receipt) { unknown++; }
                continue;
            }
            var item = proof.Case;
            if (item.NextHours != 0 || item.Pending != null || !item.Current.Reset) { continue; }
            bool replaced = item == entry && item.Current.Result;
            if (Expired(item, _now) || replaced) { targets.Add(new(row.Id, proof.Receipt)); }
        }
        int protectedCount = rows.Length - targets.Count - unknown;
        CodexReview Report(string? _plan = null, int _removed = 0, int _failed = 0) =>
            new(_plan, targets.Count, protectedCount, unknown, _removed, _failed, _state.Repost?.Message != null);
        if (_source.Incomplete || CodexPanel.Status(_state, _now) != "정상 감시 중" || _state.Activity.DeliveryBlocked ||
            _state.Panel?.Message is not { } panel || !rows.Any(_r => _r.Id == panel && _r.Panel == _state.Panel.Nonce)) { return Report(); }
        {
            if (entry == null || current == null || entry.Pending != null || entry.MissingSince != null ||
                latest.Length > 1 && latest[1].Current.Latest == current.Latest ||
                current.Kind == CodexKind.Watch && !(current.Deadline > _now) ||
                CodexSource.Link(current.Url) == null || !_source.Events.Contains(current) ||
                !rows.Any(_r => _r.Id == entry.Message && _r.Receipt == entry.History.LastOrDefault()?.Receipt && _r.Receipt != null) ||
                entry.History.Count >= 16 && prior == null || unknown != 0) { return Report(); }
            string plan = Digest(JsonSerializer.Serialize(new
            {
                _state.Destination,
                panel,
                current,
                entry.Message,
                entry.NextHours,
                Targets = targets.OrderBy(_t => _t.Id)
            }));
            if (prior != null && (prior.Key != entry.Keys[0] || prior.Message != null && prior.Message != entry.Message)) { return Report(); }
            if (prior is { Message: null } && prior.Plan != plan) { return Report(); }
            if (_request != "apply-v2 " + (prior?.Plan ?? plan)) { return Report(prior?.Plan ?? plan); }
            string receipt = Digest("repost-v2:" + plan)[..16];
            if (prior == null)
            {
                if (rows.Any(_r => _r.Receipt == receipt)) { return Report(); }
                _state.Repost = new(plan, receipt, entry.Keys[0], null, targets.ToArray());
                _save(); // No second POST after an ambiguous result, even across process restarts.
            }
            var claim = _state.Repost!;
            string jump = "https://discord.com/channels/" + _state.Destination[.._state.Destination.LastIndexOf('/')] + "/" + panel;
            var message = CodexMessage.Build(entry, new(CodexAction.Edit, claim.Receipt),
                0, _now, jump);
            ulong? id = prior == null ? await _channel.PublishAsync(message, null, _token) :
                claim.Message ?? await _channel.FindAsync(claim.Receipt, _token);
            if (id == null || !await _channel.VerifyAsync(id.Value, message, _token)) { return Report(claim.Plan); }
            if (claim.Message == null)
            {
                entry.Message = id;
                entry.History.Add(new(_now, CodexAction.Edit, claim.Receipt, id));
                _state.Repost = claim with { Message = id };
                _save();
            }
            targets = targets.Intersect(claim.Remaining).ToList();
        }
        int removed = 0, failed = 0;
        foreach (var target in targets)
        {
            try
            {
                if (!await _channel.RemoveAsync(target, _token) && await _channel.LookupAsync(target.Id, _token) != null)
                {
                    failed++;
                    continue;
                }
            }
            catch (Discord.Net.HttpException error) when ((int)error.HttpCode is 403 or 404)
            {
                failed++;
                continue;
            }
            removed++;
            if (_state.Repost is { } claim)
            {
                _state.Repost = claim with { Remaining = claim.Remaining.Where(_t => _t != target).ToArray() };
                _save();
            }
        }
        return Report(_state.Repost?.Plan, removed, failed);
    }
}
