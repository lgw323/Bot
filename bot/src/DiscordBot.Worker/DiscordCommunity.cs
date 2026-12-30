using Discord;

namespace DiscordBot.Worker;

internal static class DiscordCommunity
{
    internal static Person? Member(IGuildUser? _member) => _member == null ? null :
        new(checked((long)_member.Id), _member.DisplayName,
            _member.GetGuildAvatarUrl(ImageFormat.Png, 256) ?? _member.GetAvatarUrl(ImageFormat.Png, 256) ?? _member.GetDefaultAvatarUrl());

    internal static async Task RespondAsync(IDiscordInteraction _interaction, Reply _reply, RequestOptions _options, TrialRun? _run = null)
    {
        if (_reply.Defer)
        {
            await _interaction.DeferAsync(_reply.Private, _options);
        }
        else if (_reply.File != null)
        {
            using var file = _reply.File.Open();
            try
            {
                var sent = await _interaction.FollowupWithFileAsync(file, ephemeral: _reply.Private, options: _options, allowedMentions: AllowedMentions.None);
                if (!_reply.Private) { _run?.Own(sent); }
            }
            catch (Discord.Net.HttpException error) when (_reply.Card != null && (int)error.HttpCode is 400 or 403 or 413)
            {
                await RespondAsync(_interaction, _reply with { File = null }, _options, _run);
            }
        }
        else if (_interaction.HasResponded)
        {
            var sent = await _interaction.FollowupAsync(_reply.Text, embed: _reply.Card, ephemeral: _reply.Private, options: _options, allowedMentions: AllowedMentions.None);
            if (!_reply.Private) { _run?.Own(sent); }
        }
        else
        {
            await _interaction.RespondAsync(_reply.Text, embed: _reply.Card, ephemeral: _reply.Private, options: _options, allowedMentions: AllowedMentions.None);
            if (!_reply.Private && _run != null) { _run.Own(await _interaction.GetOriginalResponseAsync(_options)); }
        }
    }

    internal static async Task CelebrateAsync(IMessageChannel _channel, List<long> _users, Func<long, Person?> _resolve,
        CommunityCards? _cards, bool _trial, Func<bool> _permitted, CancellationToken _token, TrialRun? _run = null,
        Func<bool>? _everyone = null)
    {
        bool first = true;
        foreach (var (card, users) in Commands.Announcements(_users))
        {
            var people = users.Select(_id => _resolve(_id) ?? new(_id, null)).ToArray();
            var message = _trial ? card.ToEmbedBuilder().WithDescription("시험 생일 알림 · " + string.Join(", ", people.Select(_p => _p.Name))).Build() : card;
            var image = _cards == null ? null : await _cards.BirthdayAsync(people, _token);
            _token.ThrowIfCancellationRequested();
            if (!_permitted()) { throw new UnauthorizedAccessException(); }
            bool mention = first && !_trial && _run == null && _everyone?.Invoke() == true;
            first = false;
            string? content = mention ? "@everyone" : null;
            var allowed = mention ? new AllowedMentions(AllowedMentionTypes.Everyone) : AllowedMentions.None;
            var options = new RequestOptions { CancelToken = _token, RetryMode = RetryMode.AlwaysFail };
            if (image == null)
            {
                var sent = await _channel.SendMessageAsync(text: content, embed: message, allowedMentions: allowed, options: options);
                _run?.Own(sent);
            }
            else
            {
                using var file = image.Open();
                var sent = await _channel.SendFileAsync(file, text: content, embed: message.ToEmbedBuilder().WithImageUrl("attachment://" + image.Name).Build(),
                    allowedMentions: allowed, options: options);
                _run?.Own(sent);
            }
        }
    }
}
