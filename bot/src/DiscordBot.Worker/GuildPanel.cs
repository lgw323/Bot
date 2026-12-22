using Discord;
using Discord.WebSocket;

namespace DiscordBot.Worker;

internal sealed partial class DiscordAdapter
{
    private static Presence[] Members(SocketGuild _guild) => _guild.VoiceChannels.SelectMany(_c => _c.ConnectedUsers
        .Where(_u => !_u.IsBot).Select(_u => new Presence((long)_guild.Id, (long)_u.Id, (long)_c.Id,
            _u.IsMuted || _u.IsDeafened || _u.IsSelfMuted || _u.IsSelfDeafened))).ToArray();

    private Task JoinedAsync(SocketGuild _guild) => !_site.LiveSite || !_site.InGuild(_guild.Id)
        ? Task.CompletedTask : DispatchAsync(async () =>
        {
            if (!_gateway.Live || !_site.InGuild(_guild.Id) || _client.GetGuild(_guild.Id) != _guild) { return; }
            await _voice.ResetGuildAsync((long)_guild.Id, () => Members(_guild), M_Shutdown);
            await _client.DownloadUsersAsync([_guild]).WaitAsync(TimeSpan.FromSeconds(25), M_Shutdown);
        });

    private Task LeftAsync(SocketGuild _guild) => !_site.LiveSite || !_site.InGuild(_guild.Id)
        ? Task.CompletedTask : DispatchAsync(() => _voice.ResetGuildAsync((long)_guild.Id, () => [], M_Shutdown));

    internal static (Embed Card, MessageComponent Controls) SettingsView(GuildOptions _row, ulong _user,
        bool _owner, Func<long, bool> _available, long _expires, SocketGuild? _remote = null)
    {
        string Id(string _action) => $"settings:{_row.Guild}:{_user}:{_row.Revision}:{_expires}:{_action}";
        string Channel(long _id) => _id == 0 ? "미지정" : !_available(_id) ? "삭제 또는 권한 부족 · 다시 선택" :
            _remote == null ? $"<#{_id}>" : "#" + Format.Sanitize(_remote.GetTextChannel((ulong)_id).Name);
        var card = new EmbedBuilder().WithTitle(_remote == null ? "서버 설정" : $"서버 설정 · {_remote.Name} ({_row.Guild})").WithColor(0xf58232);
        var controls = new ComponentBuilder();
        if (_row.Approved)
        {
            card.WithDescription("선택하면 바로 저장됩니다. 음악 전용 채널은 공지와 분리해 주세요.")
                .AddField("기본 공지", Channel(_row.Main))
                .AddField("음악 전용", Channel(_row.Music))
                .AddField("생일 축하", _row.Birthday == 0 ? $"기본 공지 사용 · {Channel(_row.Main)}" : Channel(_row.Birthday));
            var toggles = new SelectMenuBuilder().WithCustomId(Id("toggle")).WithPlaceholder("기능 하나를 선택해 켜거나 끄기");
            List<string> status = [];
            void Add(string _name, string _key, bool _on)
            {
                status.Add($"{_name} {(_on ? "켬" : "끔")}");
                toggles.AddOption($"{_name} {(_on ? "끄기" : "켜기")}", _key);
            }
            Add("음악", "play", _row.Playback);
            Add("채팅 XP", "chat", _row.ChatXp);
            Add("음성 XP", "voice", _row.VoiceXp);
            Add("생일", "birth", _row.Birthdays);
            Add("생일 전체 멘션", "everyone", _row.BirthdayEveryone == true);
            Add("Watch", "watch", _row.Watch);
            Add("입퇴장 안내", "speech", _row.Speech);
            card.AddField("기능", string.Join(" · ", status));
            void Select(string _key, string _label, int _index) => controls.WithSelectMenu(new SelectMenuBuilder()
                .WithType(ComponentType.ChannelSelect).WithChannelTypes(ChannelType.Text).WithCustomId(Id(_key))
                .WithPlaceholder(_label), _index);
            if (_remote == null)
            {
                Select("main", "기본 공지 채널 선택", 0);
                Select("music", "음악 전용 채널 선택", 1);
                Select("birthday", "생일 축하 채널 선택", 2);
            }
            else
            {
                controls.WithButton("기본 공지", Id("pick.main.0"), row: 0)
                    .WithButton("음악 전용", Id("pick.music.0"), row: 0)
                    .WithButton("생일 축하", Id("pick.birthday.0"), row: 0);
            }
            controls.WithSelectMenu(toggles, _remote == null ? 3 : 1);
            if (_row.Birthday != 0) { controls.WithButton("생일은 기본 공지로", Id("default"), ButtonStyle.Secondary, row: 4); }
            if (_owner) { controls.WithButton("승인 해제", Id("revoke"), ButtonStyle.Danger, row: 4); }
        }
        else
        {
            card.WithDescription("승인 대기 중입니다. 승인 해제 전의 데이터와 설정은 유지됩니다.");
            if (_owner) { controls.WithButton("이 서버 승인", Id("approve"), ButtonStyle.Primary); }
        }
        if (_remote != null) { controls.WithButton("서버 목록", Id("list.0"), ButtonStyle.Secondary, row: 4); }
        return (card.WithFooter("5분 동안 유효 · 변경할 때마다 갱신").Build(), controls.Build());
    }

    // ChannelSelect can only select from the interaction guild. The owner uses paged
    // string menus in the private operations channel for remote servers.
    internal static (Embed Card, MessageComponent Controls) SettingsList(string _title, string _prefix, string _action,
        IEnumerable<(ulong Id, string Name, string Description)> _choices, int _page)
    {
        var entries = _choices.OrderBy(_c => _c.Id).ToArray();
        int last = Math.Max(0, (entries.Length - 1) / 25);
        int page = Math.Clamp(_page, 0, last);
        var card = new EmbedBuilder().WithTitle(_title).WithColor(0xf58232).WithFooter($"목록 {page + 1} / {last + 1} · 5분 동안 유효");
        var controls = new ComponentBuilder();
        bool servers = _action == "list";
        if (entries.Length == 0) { card.WithDescription("선택할 수 있는 항목이 없습니다. 채널과 권한을 확인하세요."); }
        else
        {
            var menu = new SelectMenuBuilder().WithCustomId(_prefix + (servers ? "server" : _action[5..]))
                .WithPlaceholder(servers ? "관리할 서버 선택" : "텍스트 채널 선택");
            foreach (var item in entries.Skip(page * 25).Take(25))
            {
                menu.AddOption(CardCanvas.Shorten(item.Name, 90), item.Id.ToString(), CardCanvas.Shorten(item.Description, 90));
            }
            controls.WithSelectMenu(menu, 0);
        }
        if (page > 0) { controls.WithButton("이전", _prefix + _action + "." + (page - 1), row: 1); }
        if (page < last) { controls.WithButton("다음", _prefix + _action + "." + (page + 1), row: 1); }
        if (!servers) { controls.WithButton("설정으로", _prefix + "back", ButtonStyle.Secondary, row: 1); }
        return (card.Build(), controls.Build());
    }

    private async Task ConfigureAsync(SocketInteraction _event)
    {
        if (_settings.Servers is not { } servers || _event.GuildId is not ulong origin || _event.User.IsBot ||
            _client.GetGuild(origin) is not { } source || !_gateway.Live || !_site.CommandsReady || !_site.Online(_client) ||
            _event.ChannelId == _site.Codex || !_site.LiveSite && !Accept(_event, _site.General)) { return; }
        ulong user = _event.User.Id;
        bool remote = _site.LiveSite && origin == _site.AdminGuild;
        bool PrivateOwner() => user == _site.Master && _event.ChannelId == _site.PanelChannel &&
            _client.GetGuild(origin) == source && _site.Safe(_client) && _gateway.Live && _site.CommandsReady;
        var options = new RequestOptions { Timeout = 2000, CancelToken = M_Shutdown, RetryMode = RetryMode.AlwaysFail };
        Task DenyAsync(string _why) => _event.RespondAsync(_why, ephemeral: true, options: options);
        Task ShowAsync((Embed Card, MessageComponent Controls) _view) => _event is SocketMessageComponent button
            ? button.UpdateAsync(_p => { _p.Embed = _view.Card; _p.Components = _view.Controls; }, options)
            : _event.RespondAsync(_site.LiveSite ? null : "시험 · 설정 미리보기", embed: _view.Card,
                components: _view.Controls, ephemeral: true, options: options);
        if (remote && !PrivateOwner()) { await DenyAsync("소유자 전용 관리 채널에서만 사용할 수 있습니다."); return; }
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        ulong id = origin;
        string? version = null;
        string action = remote ? "list.0" : "back";
        var click = _event as SocketMessageComponent;
        if (click != null)
        {
            if (click.Message.Author.Id != _site.App || click.Message.Flags?.HasFlag(MessageFlags.Ephemeral) != true ||
                click.Data.CustomId.Split(':') is not ["settings", var server, var actor, var revision, var expiry, var operation] ||
                !ulong.TryParse(server, out id) || id is 0 or > long.MaxValue || !remote && id != origin || actor != user.ToString() ||
                revision != servers.Get((long)id).Revision.ToString() ||
                !long.TryParse(expiry, out long until) || until <= now || until > now + 300)
            {
                await DenyAsync("만료된 설정입니다. /설정을 다시 열어 주세요.");
                return;
            }
            version = revision;
            action = operation;
        }
        if (remote && action.Split('.') is ["list", var number] && int.TryParse(number, out int page))
        {
            await ShowAsync(SettingsList("서비스 서버 관리", $"settings:{origin}:{user}:0:{now + 300}:", "list",
                _client.Guilds.Where(_g => _g.Id != origin).Select(_g => (_g.Id, _g.Name,
                    (servers.Get((long)_g.Id).Approved ? "승인됨" : "승인 대기") + $" · {_g.Id}")), page));
            return;
        }
        if (remote && action == "server" && click != null)
        {
            if (!ulong.TryParse(click.Data.Values?.SingleOrDefault(), out id)) { return; }
            action = "back";
        }
        if (id is 0 or > long.MaxValue || _client.GetGuild(id) is not { } guild) { await DenyAsync("서버 연결을 확인하세요."); return; }
        long key = (long)id;
        bool Available(long _channel) => _channel > 0 && guild.GetTextChannel((ulong)_channel) is { } channel &&
            channel.GetType() == typeof(SocketTextChannel) && channel.Guild.Id == id &&
            (remote || guild.GetUser(user)?.GetPermissions(channel).ViewChannel == true) &&
            guild.CurrentUser is { } me && DiscordBinding.Allows(me.GetPermissions(channel), false);
        (bool Owner, bool Admin) Rights()
        {
            if (!_gateway.Live || !_site.CommandsReady || !_site.Online(_client) || _client.GetGuild(id) != guild) { return default; }
            if (remote) { return (PrivateOwner(), false); }
            if ((guild.GetUser(user) ?? (user == _site.Master ? _event.User as SocketGuildUser : null)) is not { IsBot: false } member ||
                member.Guild.Id != id || _event.ChannelId is not ulong originChannel ||
                guild.GetChannel(originChannel) is not { } channel || !member.GetPermissions(channel).ViewChannel)
            { return default; }
            return (user == _site.Master, _site.LiveSite && (guild.OwnerId == user || member.GuildPermissions.Administrator));
        }
        var rights = Rights();
        if (!servers.CanEdit(key, rights.Owner, rights.Admin))
        {
            await DenyAsync("봇 소유자의 승인과 이 서버의 관리 권한이 필요합니다.");
            return;
        }
        var row = servers.Get(key);
        if (click != null && action != "back")
        {
            if (version != row.Revision.ToString()) { await DenyAsync("설정이 바뀌었습니다. /설정을 다시 열어 주세요."); return; }
            if (remote && row.Approved && action.Split('.') is ["pick", var field, var index] &&
                field is "main" or "music" or "birthday" && int.TryParse(index, out int channelPage))
            {
                await ShowAsync(SettingsList($"{guild.Name} · 채널 지정", $"settings:{key}:{user}:{row.Revision}:{now + 300}:",
                    "pick." + field, guild.TextChannels.Where(_c => Available((long)_c.Id))
                        .Select(_c => (_c.Id, "#" + _c.Name, _c.Id.ToString())), channelPage));
                return;
            }
            if (!_site.LiveSite)
            {
                await DenyAsync("시험에서는 채널과 승인 상태를 변경하지 않습니다.");
                return;
            }
            long selected = 0;
            if (action is "music" or "main" or "birthday")
            {
                string? value = remote ? click.Data.Values?.SingleOrDefault() : click.Data.Channels?.SingleOrDefault()?.Id.ToString();
                if (!long.TryParse(value, out selected) || !Available(selected))
                {
                    await DenyAsync("이 서버에서 봇이 보고 쓸 수 있는 텍스트 채널을 선택하세요.");
                    return;
                }
            }
            else if (action == "default") { action = "birthday"; }
            else if (action == "toggle" && click.Data.Values?.SingleOrDefault() is string toggle &&
                toggle is "play" or "chat" or "voice" or "birth" or "everyone" or "watch" or "speech") { action = toggle; }
            else if (action is not ("approve" or "revoke")) { return; }
            var previous = row;
            try
            {
                GuildOptions Change() => servers.Update(key, previous.Revision, action, selected,
                    () => selected == 0 || Available(selected) ? Rights() : default);
                if (action == "voice" || action is "approve" or "revoke" && previous.VoiceXp)
                {
                    await _voice.ResetGuildAsync(key, () => Members(guild), M_Shutdown, () => row = Change());
                }
                else { row = Change(); }
            }
            catch (UnauthorizedAccessException) { await DenyAsync("권한이나 설정이 바뀌었습니다. /설정을 다시 열어 주세요."); return; }
            catch (ArgumentException) { await DenyAsync("음악 채널과 공지 채널은 서로 다르게 선택하세요."); return; }
            if (row.Approved && !previous.Approved)
            {
                await DispatchAsync(() => _client.DownloadUsersAsync([guild]).WaitAsync(TimeSpan.FromSeconds(25), M_Shutdown));
            }
        }
        rights = Rights();
        if (!servers.CanEdit(key, rights.Owner, rights.Admin)) { return; }
        await ShowAsync(SettingsView(row, user, rights.Owner, Available, now + 300, remote ? guild : null));
        _site.Run?.Mark("settings");
    }
}
