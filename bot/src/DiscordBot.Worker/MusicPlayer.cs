namespace DiscordBot.Worker;

internal delegate Task<Track[]> Lookup(string _query, long _user, int _max, CancellationToken _ct);
internal delegate Task Perform(Playing _state, Func<byte[], CancellationToken, Task> _frame, CancellationToken _ct);

// One pump per guild. A skip invalidates the session before cancellation, so a late callback cannot advance its successor.
internal sealed class MusicPlayer : IAsyncDisposable
{
    private readonly Lock M_Gate = new();
    private readonly CancellationTokenSource M_Stop = new();
    private CancellationTokenSource? M_Work;
    private readonly SemaphoreSlim M_Wake = new(0, 1);
    private readonly Library M_Library;
    private readonly Diagnostics M_Log;
    private readonly Lookup M_Find;
    private readonly Perform M_Play;
    private readonly Func<byte[], CancellationToken, Task> M_Write;
    private readonly Func<TimeSpan, CancellationToken, Task> M_Delay;
    private readonly Func<bool> M_Started;
    private readonly Task M_Loop;
    private Playing M_State;
    private MusicMix M_Mix = new();
    private readonly List<Track> M_Recent = [];
    private readonly List<Track> M_Preferred = [];
    private Track? M_Seed;
    private bool M_Suggested;
    private bool M_Halted;
    private bool M_UserCancelled;
    private readonly VoiceRecovery? M_Recovery;
    private int M_Lookups;
    private int M_Frames;
    private long M_Epoch;
    private readonly HashSet<ulong> M_Requests = [];
    internal bool Halted { get { lock (M_Gate) { return M_Halted; } } }
    internal Playing State { get { lock (M_Gate) { return M_State; } } }
    internal TrialRun? Run { get; set; }
    internal event Action? Changed;

    internal MusicPlayer(Playing _initial, Library _library, Diagnostics _log, Lookup _find, Perform _play,
        Func<byte[], CancellationToken, Task> _write, Func<TimeSpan, CancellationToken, Task>? _delay = null, Func<bool>? _started = null, bool _deferStart = false, VoiceRecovery? _recovery = null)
    {
        M_State = _initial; M_Library = _library; M_Log = _log; M_Find = _find; M_Play = _play; M_Write = _write; M_Delay = _delay ?? Task.Delay;
        M_Started = _started ?? (() => true);
        M_Recovery = _recovery;
        // A stored pause may be a terminal voice fault. Wait for explicit input before joining.
        if (_initial is { Paused: true, Status: "복원", Current: not null })
        {
            M_Halted = true;
            M_State = _initial with { Status = "일시정지" };
        }
        M_Frames = _initial.Elapsed * 50;
        M_Loop = Task.Run(LoopAsync);
        if (!_deferStart) { Start(); }
    }
    internal void Details(Playing _start, Track _song)
    {
        lock (M_Gate)
        {
            if (M_State.Session == _start.Session && M_State.Attempt == _start.Attempt &&
                M_State.Current is { } active && active.Url == _song.Url && active.User == _song.User &&
                _song.Valid && active != _song)
            {
                Set(M_State with { Current = _song });
            }
        }
    }

    internal void Start() { lock (M_Gate) { Wake(); } }
    internal void Waiting()
    {
        lock (M_Gate) { if (M_State.Session != null) { Set(M_State with { Status = "음성 연결 순서 대기 중" }); } }
    }
    internal void Stop() => M_Stop.Cancel();
    internal Task Completion => M_Loop;
    private void Wake() { if (M_Wake.CurrentCount == 0) { M_Wake.Release(); } }
    private void Set(Playing _state)
    {
        M_State = _state with { Revision = checked(M_State.Revision + 1) };
        Changed?.Invoke();
    }
    internal async Task<Track[]> SearchAsync(string _text, long _user, CancellationToken _ct)
    {
        string query = _text.Trim();
        if (query.Length is 0 or > 2048 || query.Contains("://") && Track.Link(query) == null) { throw new ArgumentException(); }
        var url = Track.Link(query);
        int limit = url == null ? 3 : Track.Playlist(url) ? 50 : 1;
        if (limit == 1) { url = Track.Single(url!); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(M_Stop.Token, _ct);
        deadline.CancelAfter(30000);
        var songs = await M_Find(url ?? "ytsearch3:" + query, _user, limit, deadline.Token);
        var id = limit == 1 ? Track.VideoId(url!) : "";
        return songs.Take(limit).Where(_t => _t.Valid && (id == "" || _t.Id == id)).ToArray();
    }
    internal async Task<bool> RequestAsync(ulong _id, long _user, Func<long?> _voice, Func<CancellationToken, Task<Track[]>> _resolve, CancellationToken _ct)
    {
        long epoch;
        lock (M_Gate)
        {
            if (M_Lookups >= 8 || _id == 0 || M_Stop.IsCancellationRequested || !M_Requests.Add(_id)) { return false; }
            if (M_Requests.Count > 4096) { M_Requests.Remove(M_Requests.Min()); }
            epoch = M_Epoch; M_Lookups++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(M_Stop.Token, _ct);
            linked.CancelAfter(30000);
            var songs = await _resolve(linked.Token).WaitAsync(linked.Token);
            lock (M_Gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (epoch != M_Epoch || songs.Length is 0 or > 50 || songs.Any(_t => !_t.Valid || _t.User != _user) ||
                    M_State.Queue.Length + songs.Length > 500) { return false; }
                long? channel = _voice();
                if (channel is not > 0 || M_State.Voice != null && M_State.Voice != channel) { return false; }
                M_Seed = null;
                if (M_State.Current == null)
                {
                    M_Work?.Cancel();
                    if (M_Suggested) { M_State = M_State with { Queue = [] }; M_Suggested = false; }
                }
                Set(M_State with { Voice = channel, Queue = [.. M_State.Queue, .. songs] });
                return true;
            }
        }
        finally { lock (M_Gate) { M_Lookups--; Wake(); } }
    }

    internal void LookupFailed(string _reason)
    {
        lock (M_Gate) { Set(M_State with { Failure = "신청 실패 · " + _reason }); }
    }

    internal bool Announce(string? _session, byte[] _speech)
    {
        lock (M_Gate) { return _session != null && _session == M_State.Session && M_Mix.Offer(_speech); }
    }

    internal bool Control(long _revision, Func<bool> _allowed, string _action, double _volume = 0, int[]? _indices = null, bool _automatic = false)
    {
        lock (M_Gate)
        {
            var s = M_State;
            if (M_Stop.IsCancellationRequested || s.Revision != _revision || !_allowed()) { return false; }
            switch (_action)
            {
                case "pause" when s.Current != null && (s.Status is "재생 중" or "일시정지" || M_Halted):
                    var resume = M_Halted ? "준비 중" : "재생 중";
                    M_Halted = false;
                    Set(s with { Paused = !s.Paused, Status = s.Paused ? resume : "일시정지" }); break;
                case "skip" when s.Current != null:
                    M_Halted = false;
                    M_UserCancelled = !_automatic;
                    Advance(true, false); M_Work?.Cancel(); break;
                case "loop": Set(s with { Loop = (Repeat)(((int)s.Loop + 1) % 3) }); break;
                case "auto": Set(s with { Auto = !s.Auto }); if (s.Auto) { M_Seed = null; if (s.Current == null) { M_Work?.Cancel(); } } break;
                case "volume" when _volume is >= 0 and <= 2: Set(s with { Volume = _volume }); break;
                case "shuffle":
                    var copy = s.Queue.ToArray(); Random.Shared.Shuffle(copy); Set(s with { Queue = copy }); break;
                case "clear": Set(s with { Queue = [] }); break;
                case "remove" or "first" when _indices is { Length: > 0 } && _indices.All(_i => _i >= 0 && _i < s.Queue.Length):
                    var rest = s.Queue.Where((_, _i) => !_indices.Contains(_i)).ToArray();
                    Set(s with { Queue = _action == "remove" ? rest : [.. _indices.Distinct().Order().Select(_i => s.Queue[_i]), .. rest] }); break;
                case "leave":
                    M_UserCancelled = !_automatic;
                    M_Halted = false;
                    M_Epoch++; M_Seed = null; M_Suggested = false; M_Frames = 0; M_Mix = new();
                    Set(s with { Voice = null, Failure = null, Current = null, Queue = [], Session = null, Attempt = 0, Elapsed = 0, Paused = false, Status = "대기" });
                    M_Work?.Cancel(); break;
                default: return false;
            }
            Wake(); return true;
        }
    }

    private void Advance(bool _skip, bool _failure, string? _reason = null)
    {
        var s = M_State;
        Track song = s.Current!;
        var waiting = s.Queue;
        if (!_failure)
        {
            if (!_skip && !M_Suggested) { M_Preferred.Add(song); if (M_Preferred.Count > 20) { M_Preferred.RemoveAt(0); } }
            if (!_skip && s.Loop == Repeat.SONG) { waiting = [song, .. waiting]; }
            else if (s.Loop == Repeat.QUEUE && (!_skip || s.Status is "재생 중" or "일시정지")) { waiting = [.. waiting, song]; }
            if (s.Auto && waiting.Length == 0) { M_Seed = _skip ? M_Preferred.LastOrDefault(_x => _x.User == song.User) ?? song : song; }
        }
        M_Frames = 0; M_Mix = new(); M_Suggested = false;
        Set(s with { Current = null, Failure = _reason, Queue = waiting, Session = null, Attempt = 0, Elapsed = 0, Paused = false, Status = _failure ? "재생 실패" : "대기" });
        Wake();
    }

    private async Task LoopAsync()
    {
        var stop = M_Stop.Token;
        try
        {
            while (true)
            {
                await M_Wake.WaitAsync(stop);
                using var job = CancellationTokenSource.CreateLinkedTokenSource(stop);
                Playing state;
                Track? seed;
                lock (M_Gate)
                {
                    if (M_Halted) { continue; }
                    M_UserCancelled = false;
                    M_Work = job;
                    state = M_State;
                    if (state.Current == null && state.Queue.Length > 0)
                    {
                        Set(state with { Current = state.Queue[0], Queue = state.Queue[1..], Session = Guid.NewGuid().ToString("N"), Status = "준비 중", Elapsed = 0 });
                        state = M_State;
                    }
                    seed = M_Lookups == 0 ? M_Seed : null;
                }
                try
                {
                    if (state.Current != null) { await CycleAsync(job.Token); }
                    else if (seed != null)
                    {
                        Track? chosen = await RecommendAsync(seed, job.Token);
                        lock (M_Gate)
                        {
                            if (!job.IsCancellationRequested && M_Lookups == 0 && M_State.Auto && M_Seed == seed)
                            {
                                M_Seed = null;
                                if (chosen != null) { M_Suggested = true; Set(M_State with { Queue = [chosen] }); Wake(); }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (job.IsCancellationRequested) { }
                catch (Exception error) { M_Log.Report(error, Operation.Audio, Guid.NewGuid()); lock (M_Gate) { M_Seed = null; } }
                finally { lock (M_Gate) { M_Work = null; } }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task<Track?> RecommendAsync(Track _seed, CancellationToken _ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_ct); deadline.CancelAfter(30000);
        foreach (string query in Suggest.Queries(_seed))
        {
            bool mix = query.StartsWith("https:", StringComparison.Ordinal);
            using var part = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            if (mix) { part.CancelAfter(15000); }
            try
            {
                var items = await M_Find(query, _seed.User, mix ? 20 : 10, part.Token);
                var selected = Suggest.Choose(_seed, items, M_Recent, M_Preferred.Where(_s => _s.User == _seed.User).ToArray());
                if (selected != null) { return selected; }
            }
            catch (Exception error) when (mix && !deadline.IsCancellationRequested) { M_Log.Report(error, Operation.Audio, Guid.NewGuid()); }
        }
        return null;
    }

    private async Task CycleAsync(CancellationToken _ct)
    {
        var cycle = Guid.NewGuid(); var correlation = Guid.NewGuid();
        Incident? incident = null;
        int before = M_Recovery?.Attempts ?? 0, connected = M_Recovery?.Successes ?? 0;
        AudioTrace? Trace(bool _sent, bool _user = false) => incident?.Audio is { } trace
            ? trace with
            {
                Attempts = (M_Recovery?.Attempts ?? 0) - before,
                Successes = (M_Recovery?.Successes ?? 0) - connected,
                Sent = _sent,
                User = _user
            } : null;
        bool counted = false;
        try
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var work = Guid.NewGuid();
                Playing start;
                lock (M_Gate)
                {
                    _ct.ThrowIfCancellationRequested();
                    Set(M_State with { Attempt = attempt, Status = M_State.Paused ? "일시정지" : "준비 중" });
                    start = M_State;
                    // The decoder seeks to whole seconds. Do not count the replayed fraction twice.
                    M_Frames = start.Elapsed * 50;
                }
                if (incident != null) { incident = M_Log.Transition(incident with { WorkId = work, Audio = Trace(false) }, Recovery.Retrying, attempt); }
                int sent = 0;
                int buffered = 0;
                long resumedAt = 0;
                bool active = true;
                async Task FrameAsync(byte[] _data, CancellationToken _cancel)
                {
                    while (true)
                    {
                        byte[]? announcement = null;
                        lock (M_Gate)
                        {
                            _ct.ThrowIfCancellationRequested(); _cancel.ThrowIfCancellationRequested();
                            if (!active || M_State.Session != start.Session || M_State.Attempt != attempt) { throw new OperationCanceledException(); }
                            if (!M_State.Paused) { M_Mix.Mix(_data, M_State.Volume); Run?.Gain(M_Mix.Gain); break; }
                            if (M_Mix.HasSpeech)
                            {
                                announcement = new byte[MusicMix.C_Frame];
                                M_Mix.Mix(announcement, M_State.Volume);
                            }
                        }
                        // While paused only speech reaches the output. Keep the decoded music frame and its timestamp.
                        if (announcement != null) { await M_Write(announcement, _cancel); }
                        else { await Task.Delay(20, _cancel); }
                    }
                    await M_Write(_data, _cancel);
                    if (sent == 0 && !M_Started()) { buffered++; return; }
                    lock (M_Gate)
                    {
                        if (!active || M_State.Session != start.Session) { return; }
                        M_Frames += buffered + 1;
                        buffered = 0;
                        if (M_Frames % 50 == 0) { M_State = M_State with { Elapsed = M_Frames / 50 }; }
                        if (sent++ == 0 && !M_State.Paused) { Run?.Mark(Run.Options.Media ? "external.rtp" : "tone.rtp"); Set(M_State with { Status = "재생 중" }); }
                    }
                    if (!counted)
                    {
                        await M_Library.RecordStartAsync(start.Guild, start.Session!, new(start.Current!.Url, start.Current.Title), CancellationToken.None);
                        counted = true;
                        lock (M_Gate) { M_Recent.Add(M_State.Session == start.Session ? M_State.Current! : start.Current); if (M_Recent.Count > 50) { M_Recent.RemoveAt(0); } }
                    }
                    if (incident != null && sent == 1)
                    {
                        resumedAt = Environment.TickCount64;
                        incident = M_Log.Transition(incident with { Code = incident.Code + "_resumed", Audio = Trace(true) }, Recovery.Retrying, attempt);
                    }
                    if (incident != null && sent >= 1500 && Environment.TickCount64 - resumedAt >= 30000)
                    {
                        M_Log.Transition(incident with { Code = incident.Code.Replace("_resumed", "_stable") }, Recovery.Recovered, attempt);
                        incident = null;
                    }
                }
                try
                {
                    await M_Play(start, FrameAsync, _ct);
                    _ct.ThrowIfCancellationRequested();
                    if (sent == 0) { throw new MediaFailure("no_pcm"); }
                    if (incident != null)
                    {
                        M_Log.Transition(incident with { Code = incident.Code.Replace("_resumed", "_ended") }, Recovery.Recovered, attempt);
                    }
                    lock (M_Gate) { if (M_State.Session == start.Session) { Advance(false, false); } }
                    return;
                }
                catch (Exception error)
                {
                    _ct.ThrowIfCancellationRequested();
                    lock (M_Gate) { active = false; M_Mix = new(); }
                    bool halt = error is VoiceFault fault && (fault.Halt || attempt == 3);
                    if (incident == null && attempt > 1) { correlation = Guid.NewGuid(); }
                    var first = incident?.Audio;
                    AudioTrace? trace = error is VoiceFault voice ? new(first?.First ?? voice.Code, first?.FirstClose ?? voice.Close,
                        first?.FirstWork ?? work, voice.Code, voice.Close, work, (M_Recovery?.Attempts ?? 0) - before,
                        (M_Recovery?.Successes ?? 0) - connected, halt, sent > 0) : null;
                    bool final = error is MediaFailure { Final: true };
                    incident = M_Log.Report(error, Operation.Audio, correlation, halt || final || attempt == 3 ? Recovery.Failed : Recovery.First,
                        attempt, final ? attempt : 3, work, cycle, trace);
                    if (halt)
                    {
                        lock (M_Gate)
                        {
                            _ct.ThrowIfCancellationRequested();
                            if (M_State.Session == start.Session)
                            {
                                M_Halted = true;
                                Set(M_State with { Paused = true, Status = ((VoiceFault)error).Notice });
                            }
                        }
                        return;
                    }
                    string reason = MediaFailure.Reason(incident.Code) ?? "곡을 재생하지 못했습니다.";
                    if (final || attempt == 3)
                    {
                        lock (M_Gate) { if (M_State.Session == start.Session) { Advance(false, true, "재생 실패 · " + reason); } }
                        return;
                    }
                    int seconds = attempt == 1 ? 3 : 8;
                    lock (M_Gate) { _ct.ThrowIfCancellationRequested(); Set(M_State with { Status = $"{seconds}초 후 재시도 · {reason}" }); }
                    M_Log.Transition(incident, Recovery.Scheduled, attempt, TimeSpan.FromSeconds(seconds));
                    await M_Delay(TimeSpan.FromSeconds(seconds), _ct);
                }
                finally { lock (M_Gate) { active = false; } }
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            if (incident != null)
            {
                bool user;
                lock (M_Gate) { user = M_UserCancelled; }
                M_Log.Transition(incident with
                {
                    Code = incident.Audio?.Last ?? incident.Code,
                    Audio = Trace(incident.Audio?.Sent == true, user)
                }, Recovery.Cancelled, incident.Attempt);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        M_Stop.Cancel();
        try { await M_Loop; }
        finally { M_Stop.Dispose(); M_Wake.Dispose(); }
    }
}
