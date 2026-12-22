using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using System.Threading.Channels;

namespace DiscordBot.Worker;

internal sealed class MusicWorker(DiscordSocketClient _client, Gateway _gateway, TestServer _site,
    Database _database, Diagnostics _log) : BackgroundService
{
    private readonly Dictionary<ulong, VoiceRecovery> M_Recovery = [];

    protected override async Task ExecuteAsync(CancellationToken _stoppingToken)
    {
        if (_site.Run?.Options.Recover == true) { return; }
        var root = _site.Combined ? _site.PanelRoot.CreateSubdirectory("combined") : _site.PanelRoot;
        if (root.LinkTarget != null) { throw new InvalidDataException(); }
        using var cache = new MediaCache(_site.LiveSite ? new(ProductionSite.C_Cache) : root);
        _site.CacheBytes = () => cache.Size;
        Dictionary<ulong, Task> running = [];
        async Task ServeAsync(ulong _guild, ulong _music)
        {
            try
            {
                var dir = _guild == _site.Guild ? root : root.CreateSubdirectory($"guild-{_guild}");
                if (dir.LinkTarget != null) { throw new InvalidDataException(); }
                if (!M_Recovery.TryGetValue(_guild, out var recovery))
                { M_Recovery[_guild] = recovery = new(TimeProvider.System); }
                await RunAsync(_gateway.Connection, _guild, _music, dir, cache, recovery, _stoppingToken);
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                _log.Report(error, Operation.Audio, Guid.NewGuid(), Recovery.Uncertain);
                await Task.Delay(TimeSpan.FromSeconds(30), _stoppingToken);
            }
        }
        try
        {
            while (!_stoppingToken.IsCancellationRequested)
            {
                foreach (var id in running.Where(_p => _p.Value.IsCompleted).Select(_p => _p.Key).ToArray())
                { running.Remove(id); }
                if (_gateway.Live && _site.CommandsReady && _site.Online(_client))
                {
                    IEnumerable<GuildOptions> rows = _site.LiveBinding?.Settings.Servers?.Active ??
                        [new GuildOptions((long)_site.Guild, Approved: true, Music: (long)_site.Music, Playback: true)];
                    foreach (var row in rows)
                    {
                        ulong id = (ulong)row.Guild;
                        if (running.ContainsKey(id) || row.Player == 0 || !Available(id, (ulong)row.Player)) { continue; }
                        running[id] = ServeAsync(id, (ulong)row.Player);
                    }
                }
                await Task.Delay(500, _stoppingToken);
            }
        }
        finally { _site.CacheBytes = null; await Task.WhenAll(running.Values); }
    }

    private bool Available(ulong _guild, ulong _music) =>
        _client.GetGuild(_guild)?.GetTextChannel(_music) is { } channel && channel.GetType() == typeof(SocketTextChannel) &&
        channel.Guild.CurrentUser is { } me && DiscordBinding.Allows(me.GetPermissions(channel), false);

    internal static string Welcome(string _name)
    {
        var characters = _name.EnumerateRunes().Take(11).ToArray();
        return string.Concat(characters.Take(10)) + (characters.Length > 10 ? "..." : "") + "님이 입장하셨습니다.";
    }

    private async Task RunAsync(long _connection, ulong _id, ulong _music, DirectoryInfo _root, MediaCache _cache, VoiceRecovery _recovery, CancellationToken _token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_token);
        var ct = stop.Token;
        var guild = _client.GetGuild(_id);
        var servers = _site.LiveBinding?.Settings.Servers;
        bool Speech() => servers?.Get((long)_id).Speech != false;
        bool Safe() => !ct.IsCancellationRequested && _connection == _gateway.Connection && _gateway.Live &&
            _site.CommandsReady && _site.Online(_client) && _client.GetGuild(_id) == guild && Available(_id, _music) &&
            (servers == null || servers.Get((long)_id) is { Approved: true } current && current.Player == (long)_music);
        var run = _site.Run;
        var tools = new MediaTools(_site.LiveSite ? ProductionSite.C_Python : run?.Python ?? "");
        var source = new MusicSource(tools, _cache, _site.Combined && run?.Options.Media != true);
        var speechSource = run?.Options.Tts == true ? new MusicSource(tools, _cache, false) : source;
        var library = new Library(_database);
        var file = new MusicFile(_root);
        long server = (long)guild.Id;
        long text = (long)_music;
        bool Allowed(long _id) => _site.IsVoice((ulong)_id) && guild.GetVoiceChannel((ulong)_id) is { } voice &&
            DiscordBinding.Allows(guild.CurrentUser.GetPermissions(voice), true);
        var initial = file.Restore(server, text, Allowed, true, _site.LiveSite) ??
            new Playing(server, text, null, null, [], null, 0, 0, library.GetVolume(server) ?? .5, Repeat.NONE, false, false, "대기");
        if (_site.Combined && initial.Queue.Append(initial.Current).Any(_t => _t != null &&
            (_t.User is not (1 or 2) || _t.User == 2 && _site.Tester == 0 || run?.Options.Media != true && !MusicSource.S_Catalog.Any(_sample => _sample.Url == _t.Url)))) { throw new InvalidDataException(); }
        await using var output = new MusicOutput(guild, _site.LiveSite ? new VoiceTrial() : _gateway.AudioProbe, source, Safe, run, _site.LiveSite ? _gateway : null, _recovery);
        await using var player = new MusicPlayer(initial, library, _log, source.FindAsync, output.PlayAsync,
            output.SendAsync, _started: () => output.Started, _deferStart: true, _recovery: _recovery);
        player.Run = run;
        source.Details += player.Details;
        var access = _site.Combined ? MusicAccess.Trial(_site.Master, _site.Tester) : MusicAccess.Community(_site.Master);
        var desk = new MusicDesk(_client, guild, _site, player, output, new MusicShelf(_database), library, _log, access, Safe, ct, _root);
        var speech = Channel.CreateBounded<(string? Session, long? Voice, string Text)>(4);
        void Joined(string _session)
        {
            if (Speech()) { speech.Writer.TryWrite((_session, player.State.Voice, "노래봇이 입장했습니다.")); }
        }
        Task EnterAsync(SocketUser _user, SocketVoiceState _before, SocketVoiceState _after)
        {
            if (!Speech()) { return Task.CompletedTask; }
            if (_user is SocketGuildUser { IsBot: false } user && user.Guild.Id == guild.Id && _after.VoiceChannel is { } channel &&
                channel.Id != _before.VoiceChannel?.Id && player.State is { Voice: long active } current &&
                channel.Id == (ulong)active && _site.Alias(user.Id) > 0 && Safe())
            { speech.Writer.TryWrite((current.Session, active, Welcome(run == null ? user.DisplayName : "하늘이"))); }
            if (!_user.IsBot && _site.Alias(_user.Id) != 0 && _before.VoiceChannel?.Id != _after.VoiceChannel?.Id &&
                _user is SocketGuildUser participant && participant.Guild.Id == guild.Id &&
                player.State is { Voice: long playing } now && _before.VoiceChannel?.Id == (ulong)playing && Safe())
            {
                speech.Writer.TryWrite((now.Session, playing, run == null ? "멤버가 퇴장하셨습니다." : "하늘이님이 퇴장하셨습니다."));
                run?.Mark("voice.left");
            }
            return Task.CompletedTask;
        }
        async Task NarrateAsync()
        {
            await foreach (var item in speech.Reader.ReadAllAsync(ct))
            {
                bool Current() => Speech() && Safe() && player.State is { } current && current.Voice == item.Voice && current.Session == item.Session;
                if (!Current()) { continue; }
                try
                {
                    var bytes = _site.Combined && run?.Options.Tts != true ? await MediaTools.RunAsync("ffmpeg", MediaTools.Sine(930, 1), 10, 300000, ct)
                        : await speechSource.SpeechAsync(run == null || item.Text == "하늘이님이 퇴장하셨습니다." ? item.Text : Welcome("하늘이"), ct);
                    run?.Mark(run.Options.Tts ? "gtts.pcm" : "tone.pcm");
                    if (item.Session == null) { await output.SpeakIdleAsync(bytes, Current, ct); }
                    else if (Current()) { player.Announce(item.Session, bytes); }
                }
                catch (Exception error) when (!ct.IsCancellationRequested) { _log.Report(error, Operation.Audio, Guid.NewGuid()); }
            }
        }
        var narrator = NarrateAsync();
        try
        {
            await desk.StartAsync();
            _client.UserVoiceStateUpdated += EnterAsync;
            output.Joined += Joined;
            output.Waiting += player.Waiting;
            player.Start();
            if (run != null)
            {
                run.IconCount = desk.IconCount;
                run.Redraw = () => desk.RefreshAsync(true);
                run.Say = () => player.State is { Session: { } session, Voice: { } voice } &&
                    speech.Writer.TryWrite((session, voice, Welcome("하늘이")));
            }
            _site.Players[_id] = 0;
            _site.MusicReady = true;
            run?.Mark("icons.bound", desk.IconCount);
            run?.Mark("music.ready");
            long revision = -1;
            var next = DateTimeOffset.MinValue;
            DateTimeOffset? empty = null;
            while (Safe())
            {
                var state = player.State;
                bool Empty() => state.Voice is long id && guild.GetVoiceChannel((ulong)id) is { } channel &&
                    !channel.ConnectedUsers.Any(_u => !_u.IsBot);
                if (!player.Halted && Empty())
                {
                    empty ??= DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - empty >= TimeSpan.FromSeconds(2) &&
                        player.Control(state.Revision, () => Safe() && Empty(), "leave", _automatic: true))
                    { state = player.State; await output.DisconnectAsync(); }
                }
                else { empty = null; }
                if (state is { Current: null, Queue.Length: 0 })
                {
                    await output.ReleaseIdleAsync(() => player.State is { Current: null, Queue.Length: 0 });
                }
                if (state.Revision != revision || DateTimeOffset.UtcNow >= next)
                {
                    file.Save(state);
                    revision = state.Revision;
                    next = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                try { await desk.RefreshAsync(); }
                catch (Exception error) when (Safe())
                {
                    _log.Report(error, Operation.Audio, Guid.NewGuid());
                    await Task.Delay(5000, ct);
                }
                if (await Task.WhenAny(player.Completion, Task.Delay(350, ct)) == player.Completion)
                { await player.Completion; throw new InvalidOperationException(); }
            }
        }
        finally
        {
            if (run != null) { run.Say = null; run.Redraw = null; }
            _site.Players.TryRemove(_id, out _);
            _site.MusicReady = !_site.Players.IsEmpty;
            _client.UserVoiceStateUpdated -= EnterAsync;
            output.Joined -= Joined;
            output.Waiting -= player.Waiting;
            stop.Cancel();
            player.Stop();
            try
            {
                try { await narrator; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                await Task.WhenAll(desk.CloseAsync(), player.Completion);
            }
            finally { file.Save(player.State); }
        }
    }
}
