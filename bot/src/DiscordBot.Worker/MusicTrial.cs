using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscordBot.Worker;

internal static class MusicTrial
{
    internal static async Task RunAsync(DiscordSocketClient _client, SocketGuild _guild, TestServer _site, VoiceTrial _meter,
        ulong _tester, string _python, Func<bool> _safe, CancellationToken _token)
    {
        var root = _tester == 0 ? Directory.CreateTempSubdirectory("bot7-music-") : _site.PanelRoot.CreateSubdirectory("music7");
        if (root.LinkTarget != null) { throw new InvalidDataException(); }
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_token);
            var ct = stop.Token;
            using var lease = new FileStream(Path.Combine(root.FullName, "trial.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var db = _tester == 0 ? Database.CreateFixture(root) : await Database.OpenMusicTrialAsync(root, ct);
            using var cache = new MediaCache(root);
            var source = new MusicSource(new(_python), cache, true);
            var shelf = new MusicShelf(db);
            await shelf.EnableAsync(ct);
            var library = new Library(db);
            var log = new Diagnostics(NullLogger<Diagnostics>.Instance, TimeProvider.System);
            var file = new MusicFile(root);
            var initial = new Playing((long)_site.Guild, (long)_site.Music, null, null, [], null, 0, 0, .6, Repeat.NONE, false, false, "대기");
            if (_tester != 0 && file.Restore(initial.Guild, initial.Text, _v => _site.IsVoice((ulong)_v), true) is { } saved)
            {
                if (saved.Queue.Append(saved.Current).Any(_s => _s != null && (_s.User != 1 || !MusicSource.S_Catalog.Any(_t => _t.Url == _s.Url)))) { throw new InvalidDataException(); }
                if ((saved.Current != null || saved.Queue.Length > 0) && _guild.GetUser(_tester)?.VoiceChannel?.Id != (ulong?)saved.Voice)
                { throw new MediaFailure("join_saved_channel_first"); }
                initial = saved with { Status = saved.Current == null ? "대기" : "복원", Voice = saved.Current == null && saved.Queue.Length == 0 ? null : saved.Voice };
                Console.WriteLine($"합성 체크포인트 복원 · {saved.Elapsed}초 · 대기 {saved.Queue.Length}곡");
            }
            await using var output = new MusicOutput(_guild, _meter, source, _safe);
            int fault = _tester == 0 ? 1 : 0;
            async Task PlayAsync(Playing _state, Func<byte[], CancellationToken, Task> _send, CancellationToken _ct)
            {
                if (Interlocked.Exchange(ref fault, 0) == 1) { await MusicSource.ForbiddenAsync(_ct); }
                await output.PlayAsync(_state, _send, _ct);
            }
            await using var player = new MusicPlayer(initial, library, log, source.FindAsync, PlayAsync, output.SendAsync, _started: () => output.Started, _deferStart: true);
            var desk = new MusicDesk(_client, _guild, _site, player, output, shelf, library, log, MusicAccess.Trial(_tester), _safe, ct, root);
            byte[]? welcome = null;
            try { welcome = await source.SpeechAsync(MusicSource.C_Welcome, ct); Console.WriteLine("합성 한국어 gTTS 준비 완료"); }
            catch (Exception error) when (!ct.IsCancellationRequested) { log.Report(error, Operation.Audio, Guid.NewGuid()); Console.WriteLine("안내 준비 실패 · 음악 시험은 계속합니다."); }
            void Welcome(string _session)
            {
                if (welcome != null && player.Announce(_session, welcome)) { Console.WriteLine("입장 안내 혼합 예약"); }
            }
            Task JoinedAsync(SocketUser _user, SocketVoiceState _before, SocketVoiceState _after)
            {
                if (_tester != 0 && _user.Id == _tester && _after.VoiceChannel?.Id != _before.VoiceChannel?.Id &&
                    _after.VoiceChannel is { } joined && _guild.GetUser(_tester)?.VoiceChannel?.Id == joined.Id &&
                    player.State is { Voice: long active, Session: string session } && (ulong)active == joined.Id && _safe()) { Welcome(session); }
                return Task.CompletedTask;
            }
            output.Joined += Welcome;
            _client.UserVoiceStateUpdated += JoinedAsync;
            Task? drive = null;
            try
            {
                await desk.StartAsync();
                player.Start();
                Console.WriteLine(_tester == 0 ? "자동 음악 시험 시작" : "개인 청취 시험 · 음악 채널 /시험-재생 · Q 종료");
                drive = _tester == 0 ? DriveAsync(player, output, _site, library, _meter, _safe, ct) : Task.WhenAny(Task.Delay(TimeSpan.FromMinutes(15), ct), Task.Run(Console.ReadLine));
                var next = DateTimeOffset.UtcNow;
                DateTimeOffset? empty = null;
                long lastRevision = -1;
                while (!drive.IsCompleted)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_safe()) { throw new UnauthorizedAccessException(); }
                    var observed = player.State;
                    if (_tester != 0 && observed.Voice is long active && _guild.GetUser(_tester)?.VoiceChannel?.Id != (ulong)active)
                    {
                        empty ??= DateTimeOffset.UtcNow;
                        if (DateTimeOffset.UtcNow - empty > TimeSpan.FromSeconds(2) && player.Control(observed.Revision,
                            () => _safe() && _guild.GetUser(_tester)?.VoiceChannel?.Id != (ulong)active, "leave"))
                        { await output.DisconnectAsync(); empty = null; }
                    }
                    else { empty = null; }
                    if (DateTimeOffset.UtcNow >= next || observed.Revision != lastRevision)
                    {
                        file.Save(observed); lastRevision = observed.Revision; next = DateTimeOffset.UtcNow.AddSeconds(10);
                    }
                    await desk.DiagnosticsAsync();
                    await desk.RefreshAsync();
                    if (await Task.WhenAny(drive, player.Completion, Task.Delay(350, ct)) == player.Completion)
                    {
                        await player.Completion;
                        ct.ThrowIfCancellationRequested();
                        throw new InvalidOperationException("player stopped");
                    }
                }
                await drive;
                ct.ThrowIfCancellationRequested();
                await desk.DiagnosticsAsync();
                await desk.RefreshAsync(true);
                file.Save(player.State);
                if (file.Restore(initial.Guild, initial.Text, _id => _site.IsVoice((ulong)_id), true) == null) { throw new InvalidDataException(); }
                Console.WriteLine($"상태 파일 재검증 · 로컬 RTP {_meter.Packets} · 전환 {_meter.Changes} · 재개 {_meter.Resumes}");
            }
            finally
            {
                stop.Cancel();
                player.Stop();
                output.Joined -= Welcome;
                _client.UserVoiceStateUpdated -= JoinedAsync;
                try
                {
                    await player.Completion;
                    if (drive != null && !drive.IsCompleted) { try { await drive; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { } }
                }
                finally { try { await desk.CloseAsync(); } finally { if (_tester != 0) { file.Save(player.State); } } }
            }
        }
        finally { if (_tester == 0) { root.Delete(true); } }
    }

    private static async Task DriveAsync(MusicPlayer _player, MusicOutput _output, TestServer _site, Library _library, VoiceTrial _meter,
        Func<bool> _safe, CancellationToken _ct)
    {
        void Act(string _op, double _volume = 0)
        {
            if (!_player.Control(_player.State.Revision, _safe, _op, _volume)) { throw new InvalidOperationException(); }
        }
        async Task WaitAsync(Func<Playing, bool> _goal)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            timeout.CancelAfter(50000);
            while (!_goal(_player.State))
            {
                if (_player.State.Status == "재생 실패") { throw new InvalidDataException(); }
                await Task.Delay(100, timeout.Token);
            }
        }
        var results = await _player.SearchAsync("합성", 1, _ct);
        if (results.Length != 3 || _player.State.Voice != null || _meter.Packets != 0) { throw new InvalidDataException(); }
        if (!await _player.RequestAsync(1, 1, () => (long)_site.VoiceChannel, _ => Task.FromResult(results[..2]), _ct)) { throw new InvalidDataException(); }
        await WaitAsync(_s => _s.Status == "재생 중" && _s.Elapsed >= 5 && _s.Attempt == 2);
        var first = _player.State;
        Act("pause");
        await Task.Delay(2200, _ct);
        if (_player.State.Elapsed > first.Elapsed + 1) { throw new InvalidDataException(); }
        Act("volume", .35);
        Act("loop");
        Act("pause");
        await Task.Delay(2200, _ct);
        Act("skip");
        await WaitAsync(_s => _s.Session != first.Session && _s.Status == "재생 중" && _s.Elapsed >= 3);
        var counts = _library.GetPlayCounts((long)_site.Guild);
        if (counts.Count != 2 || counts.Any(_x => _x.Count != 1)) { throw new InvalidDataException(); }
        Act("leave");
        await _output.DisconnectAsync();
        if (_player.State.Queue.Length != 0 || _meter.Packets == 0) { throw new InvalidDataException(); }
        Console.WriteLine("검색 3곡 · 403 이후 재시도 · 일시정지/음량/반복/계속/건너뛰기 · 2곡 각 1회 · 퇴장");
    }
}
