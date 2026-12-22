namespace DiscordBot.Worker;

internal readonly record struct Presence(long Guild, long User, long? Channel, bool Muted, bool Bot = false);
internal sealed class Voice(Database _database, Settings _settings, TimeProvider _clock) : IDisposable
{
    private sealed record Row(long Guild, long User, string Stream, long Sequence, long? Channel, bool Muted, double Tick, double Duration);
    private readonly string M_Epoch = Guid.NewGuid().ToString("N");
    private readonly long M_Start = _clock.GetTimestamp();
    private readonly SemaphoreSlim M_Gate = new(1, 1);
    private readonly Lock M_Time = new();
    private string? M_Stream;
    private double? M_Disconnected, M_Stop;
    private double M_Gap;
    private bool M_Faulted;
    private bool M_Closing;

    private double Now => _clock.GetElapsedTime(M_Start).TotalSeconds;

    internal void SetDisconnected()
    {
        lock (M_Time)
        {
            M_Disconnected ??= Now;
        }
    }

    internal void SetResumed()
    {
        lock (M_Time)
        {
            if (M_Disconnected is double then)
            {
                M_Gap += Now - then;
                M_Disconnected = null;
            }
        }
    }

    private double GetTick()
    {
        lock (M_Time)
        {
            return (M_Disconnected ?? Now) - M_Gap;
        }
    }

    private static List<Row> GetRows(Session _db, Presence? _who = null) =>
        _db.GetRows("SELECT * FROM v2_engagement_voice" + (_who.HasValue ? " WHERE guild_id=$0 AND user_id=$1" : ""),
            _r => new Row(_r.GetInt64(0), _r.GetInt64(1), _r.GetString(3), _r.GetInt64(4),
                _r.IsDBNull(5) ? null : _r.GetInt64(5), _r.GetBoolean(6), _r.GetDouble(7), _r.GetDouble(8)),
            _who is { } who ? [who.Guild, who.User] : []);

    private void Settle(Session _db, long _guild, long _user, double _duration)
    {
        if (_settings.AwardsXp(_guild) && _duration >= 60)
        {
            Community.SetProgress(_db, _guild, _user, 0, checked((long)_duration));
        }
    }

    private bool IsOwner(Session _db) => _db.GetValue("SELECT epoch FROM v2_engagement_runtime WHERE id=1") as string == M_Epoch;

    internal Task StartAsync(CancellationToken _token) => _database.WriteAsync(_db =>
    {
        if (IsOwner(_db))
        {
            return false;
        }
        foreach (var row in GetRows(_db))
        {
            Settle(_db, row.Guild, row.User, row.Duration);
        }
        _db.Execute("DELETE FROM v2_engagement_voice");
        return _db.Execute("INSERT OR REPLACE INTO v2_engagement_runtime VALUES(1,$0)", M_Epoch) == 1;
    }, _token);

    private bool Apply(Session _db, Presence _who, string _stream, long _sequence, double _tick)
    {
        if (!_settings.AwardsXp(_who.Guild)) { return false; }
        long guild = Community.GetId(_who.Guild);
        long user = Community.GetId(_who.User);
        if (_who.Channel is <= 0 || _sequence < 0)
        {
            throw new InvalidDataException();
        }
        var row = GetRows(_db, _who).SingleOrDefault();
        if (row?.Stream == _stream && row.Sequence >= _sequence)
        {
            return false;
        }
        if (row == null && (long?)_db.GetValue("SELECT count(*) FROM v2_engagement_voice") >= _settings.VoiceCapacity)
        {
            throw new InvalidOperationException("capacity");
        }
        if (row?.Tick > _tick)
        {
            throw new InvalidOperationException("clock");
        }
        double duration = row?.Duration ?? 0;
        if (row?.Stream == _stream && row.Channel.HasValue && !row.Muted)
        {
            duration += _tick - row.Tick;
        }
        if (_who.Channel == null)
        {
            Settle(_db, guild, user, duration);
            duration = 0;
        }
        _db.Execute("INSERT OR REPLACE INTO v2_engagement_voice VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8)",
            guild, user, M_Epoch, _stream, _sequence, _who.Channel, _who.Muted, _tick, duration);
        return true;
    }

    internal Task<bool> HandleAsync(string _stream, long _sequence, Presence _who, CancellationToken _token) =>
        _who.Bot || !_settings.AwardsXp(_who.Guild) ? Task.FromResult(false) : ObserveAsync(_stream, false,
            (_db, _tick) => Apply(_db, _who, _stream, _sequence, _tick), _token);

    internal async Task ResetGuildAsync(long _guild, Func<Presence[]> _members, CancellationToken _token, Action? _change = null)
    {
        await M_Gate.WaitAsync(_token);
        try
        {
            var tick = GetTick();
            await _database.WriteAsync(_db =>
            {
                if (!IsOwner(_db)) { throw new InvalidOperationException("epoch"); }
                if (_settings.AwardsXp(_guild))
                {
                    foreach (var row in GetRows(_db).Where(_r => _r.Guild == _guild))
                    {
                        double extra = !M_Faulted && row.Stream == M_Stream && row.Channel.HasValue && !row.Muted
                            ? Math.Max(0, tick - row.Tick) : 0;
                        Settle(_db, row.Guild, row.User, row.Duration + extra);
                    }
                }
                _db.Execute("DELETE FROM v2_engagement_voice WHERE guild_id=$0", _guild);
                _change?.Invoke();
                if (M_Stream != null && _settings.AwardsXp(_guild))
                {
                    foreach (var who in _members().Where(_p => _p.Guild == _guild && !_p.Bot))
                    { Apply(_db, who, M_Stream, 0, tick); }
                }
                return true;
            }, _token);
        }
        finally { M_Gate.Release(); }
    }

    internal Task BeginAsync(string _stream, CancellationToken _token) =>
        ObserveAsync(_stream, true, (_db, _tick) => true, _token);

    internal Task ReadyAsync(string _stream, Presence[] _members, CancellationToken _token) =>
        ObserveAsync(_stream, true, (_db, _tick) =>
        {
            var active = _members.Where(_x => !_x.Bot && _settings.AwardsXp(_x.Guild)).DistinctBy(_x => (_x.Guild, _x.User)).ToArray();
            var keys = active.Select(_x => (_x.Guild, _x.User)).ToHashSet();
            foreach (var row in GetRows(_db))
            {
                if (row.Stream != _stream && !keys.Contains((row.Guild, row.User)))
                {
                    Settle(_db, row.Guild, row.User, row.Duration);
                    _db.Execute("DELETE FROM v2_engagement_voice WHERE guild_id=$0 AND user_id=$1", row.Guild, row.User);
                }
            }
            foreach (var who in active)
            {
                if (who.Channel == null)
                {
                    throw new InvalidDataException();
                }
                Apply(_db, who, _stream, 0, _tick);
            }
            return true;
        }, _token);

    private async Task<bool> ObserveAsync(string _stream, bool _ready, Func<Session, double, bool> _apply, CancellationToken _token)
    {
        ArgumentException.ThrowIfNullOrEmpty(_stream);
        double tick;
        Task admission;
        lock (M_Time)
        {
            if (M_Closing)
            {
                throw new InvalidOperationException("stopped");
            }
            tick = GetTick();
            admission = M_Gate.WaitAsync(CancellationToken.None);
        }
        await admission;
        try
        {
            if ((!_ready && (M_Faulted || M_Stream != _stream)) || (M_Faulted && M_Stream == _stream))
            {
                throw new InvalidOperationException("inactive");
            }
            if (_ready)
            {
                M_Stream = _stream;
                M_Faulted = false;
                SetResumed();
            }
            try
            {
                return await _database.WriteAsync(_db => IsOwner(_db) ? _apply(_db, tick) :
                    throw new InvalidOperationException("epoch"), _token);
            }
            catch
            {
                M_Faulted = true;
                throw;
            }
        }
        finally
        {
            M_Gate.Release();
        }
    }

    internal async Task StopAsync(CancellationToken _token)
    {
        lock (M_Time)
        {
            M_Closing = true;
            M_Stop ??= GetTick();
        }
        await M_Gate.WaitAsync(_token);
        try
        {
            await _database.WriteAsync(_db =>
            {
                if (!IsOwner(_db))
                {
                    return 0;
                }
                foreach (var row in GetRows(_db))
                {
                    double extra = !M_Faulted && row.Stream == M_Stream && row.Channel.HasValue && !row.Muted
                        ? Math.Max(0, M_Stop.Value - row.Tick) : 0;
                    Settle(_db, row.Guild, row.User, row.Duration + extra);
                }
                _db.Execute("DELETE FROM v2_engagement_voice");
                return _db.Execute("DELETE FROM v2_engagement_runtime");
            }, _token);
        }
        finally
        {
            M_Gate.Release();
        }
    }

    public void Dispose() => M_Gate.Dispose();
}
