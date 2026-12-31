using Discord;
using Discord.Rest;
using Discord.WebSocket;

namespace DiscordBot.Worker;

// One temporary set of test commands and cards, never a bulk overwrite or a channel purge.
internal sealed class GuildSamples(DiscordSocketClient _client, TestServer _site, Func<bool> _safe)
{
    private readonly List<RestGuildCommand> M_Created = [];
    private readonly List<IUserMessage> M_Posted = [];

    private static RequestOptions Options(CancellationToken _token) => new()
    {
        CancelToken = _token,
        Timeout = 15000,
        RetryMode = RetryMode.RetryRatelimit
    };

    private SocketTextChannel Target()
    {
        if (!_safe() || _client.GetGuild(_site.Guild)?.GetChannel(_site.AdminChannel) is not SocketTextChannel channel ||
            channel.GetType() != typeof(SocketTextChannel) ||
            channel.Guild.CurrentUser.GetPermissions(channel) is not { ViewChannel: true, SendMessages: true, EmbedLinks: true, ReadMessageHistory: true })
        {
            throw new UnauthorizedAccessException();
        }
        return channel;
    }

    private async Task<IUserMessage> PostAsync(Card _card, CancellationToken _token)
    {
        var channel = Target();
        var message = _card.Report ? await ChannelMessage.WriteAsync(channel, null, _card,
            channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token), _flags: MessageFlags.SuppressNotification) :
            await channel.SendMessageAsync("개발 시험 · 합성 데이터 · 자동 정리 예정", embed: _card.Embed,
            components: _card.Components, allowedMentions: AllowedMentions.None, options: Options(_token),
            flags: MessageFlags.SuppressNotification);
        if (message.Author.Id != _site.App || message.Channel.Id != _site.AdminChannel)
        {
            throw new InvalidDataException();
        }
        M_Posted.Add(message);
        return message;
    }

    private async Task<IUserMessage> CheckCardAsync(IUserMessage _message, Card _card, CancellationToken _token)
    {
        var found = await Target().GetMessageAsync(_message.Id, Options(_token)) as IUserMessage;
        var body = found == null ? null : PanelLayout.ReportBody(found);
        if (found == null || found.Id != _message.Id || found.Channel.Id != _site.AdminChannel || found.Author.Id != _site.App ||
            body?.Title != _card.Embed.Title || body?.Footer?.Text != _card.Embed.Footer?.Text ||
            (_card.Report ? PanelLayout.Box(found) == null || body?.Description != _card.Embed.Description :
                found.Components.Count != _card.Components?.Components.Count))
        {
            throw new InvalidDataException();
        }
        return found;
    }

    private async Task UpdateAsync(IUserMessage _message, Card _card, CancellationToken _token)
    {
        if (Target().Id != _message.Channel.Id || _message.Author.Id != _site.App || !M_Posted.Any(_m => _m.Id == _message.Id))
        {
            throw new UnauthorizedAccessException();
        }
        if (_card.Report)
        {
            var channel = Target();
            await ChannelMessage.WriteAsync(channel, _message, _card, channel.Guild.CurrentUser.GetPermissions(channel).AttachFiles, Options(_token));
            await CheckCardAsync(_message, _card, _token);
            return;
        }
        await _message.ModifyAsync(_p =>
        {
            _p.Embed = _card.Embed;
            _p.Components = _card.Components;
            _p.AllowedMentions = AllowedMentions.None;
        }, Options(_token));
        await CheckCardAsync(_message, _card, _token);
    }

    private async Task RegisterAsync(CancellationToken _token)
    {
        if ((await _client.Rest.GetGlobalApplicationCommands(options: Options(_token))).Count != 0 ||
            (await _client.Rest.GetGuildApplicationCommands(_site.Guild, options: Options(_token))).Count != 0)
        {
            throw new InvalidOperationException("non-empty command set");
        }
        var registration = new Registration();
        await registration.SyncAsync(_site.App, _site.Guild,
            async () => (await _client.Rest.GetGuildApplicationCommands(Target().Guild.Id,
                options: Options(_token))).Select(Registration.Remote.Read).ToArray(),
            async _command =>
            {
                var created = await _client.Rest.CreateGuildCommand(_command, Target().Guild.Id, Options(_token));
                if (created.GuildId != _site.Guild || created.ApplicationId != _site.App || created.Name != _command.Name.Value)
                {
                    throw new InvalidDataException();
                }
                M_Created.Add(created);
                return Registration.Remote.Read(created);
            });
        Console.WriteLine("시험 명령 5개와 시청 1개 · 지정 서버 등록 및 재조회 확인");
    }

    private async Task CardsAsync(DirectoryInfo _root, CancellationToken _token)
    {
        var store = new PanelStore(_root, _site.AdminChannel);
        var entry = store.Claim();
        var status = StatusCollector.Synthetic(TimeProvider.System).Read();
        Card Build(string _key) => Admin.Panel(_key, status.Backup, true, true, true, true, entry.Nonce);
        var original = Build("bot");
        var first = await PostAsync(original, _token);
        store.Published(entry.Nonce, first.Id);
        var restored = new PanelStore(_root, _site.AdminChannel).Read()!;
        var old = await CheckCardAsync(first, original, _token);
        if (restored.Message != old.Id || PanelStore.Generation(old.Embeds.Single().Footer?.Text) != restored.Nonce)
        {
            throw new InvalidDataException();
        }
        await UpdateAsync(old, Build("backup"), _token);
        entry = store.Rotate(restored);
        var replacement = Build("manual");
        var next = await PostAsync(replacement, _token);
        var published = store.Published(entry.Nonce, next.Id);
        await CheckCardAsync(next, replacement, _token);
        await UpdateAsync(old, new(new EmbedBuilder().WithTitle("이전 시험 제어판").WithUrl(next.GetJumpUrl()).Build(),
            new ComponentBuilder().WithButton("최신 제어판", style: ButtonStyle.Link, url: next.GetJumpUrl()).Build()), _token);
        store.Retire(published);
        Console.WriteLine("제어판 · 발행, 저장 기록 재조회, 백업 화면 갱신, 회전과 이전 링크 확인");
        var sample = new Incident(Operation.Audio, "synthetic_timeout", Guid.NewGuid(), 1, 2, Recovery.First,
            DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)), null, [], Guid.NewGuid(), Guid.NewGuid());
        var failure = Admin.Error(sample, next.GetJumpUrl());
        var error = await PostAsync(failure, _token);
        await CheckCardAsync(error, failure, _token);
        foreach (var state in new[] { Recovery.Scheduled, Recovery.Retrying, Recovery.Recovered })
        {
            await Task.Delay(1100, _token);
            sample = sample with { State = state, Attempt = state == Recovery.Scheduled ? 1 : 2 };
            await UpdateAsync(error, Admin.Error(sample, next.GetJumpUrl()), _token);
        }
        Console.WriteLine("합성 오류 · 동일 카드 실패, 재시도 예정, 재시도 중, 복구 재조회 확인");
    }

    internal async Task RunAsync(CancellationToken _token)
    {
        var temp = Directory.CreateTempSubdirectory("bot-panel-trial-");
        try
        {
            await RegisterAsync(_token);
            await CardsAsync(temp, _token);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            int errors = 0;
            foreach (var message in M_Posted.AsEnumerable().Reverse())
            {
                try
                {
                    await message.DeleteAsync(Options(deadline.Token));
                }
                catch (Exception) { errors++; }
            }
            foreach (var cmd in M_Created)
            {
                try
                {
                    await cmd.DeleteAsync(Options(deadline.Token));
                }
                catch (Exception) { errors++; }
            }
            temp.Delete(true);
            Console.WriteLine($"이번 시험의 메시지 {M_Posted.Count}개 · 명령 {M_Created.Count}개 정리 요청 · 오류 {errors}건");
            if (errors != 0)
            {
                throw new InvalidDataException("cleanup");
            }
        }
    }
}
