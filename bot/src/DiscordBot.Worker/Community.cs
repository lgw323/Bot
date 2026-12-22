using System.Text;
using Microsoft.Data.Sqlite;

namespace DiscordBot.Worker;

internal sealed record Settings(long Master, IReadOnlyDictionary<long, long> Music, IReadOnlyDictionary<long, long> Birthdays,
    int ReceiptDays = 7, int ReceiptCapacity = 100000, int VoiceCapacity = 10000)
{
    // Production binds the independently verified management guild and main_channels.
    // An unbound fixture keeps its synthetic, per-guild behavior.
    internal long? ManagementGuild { get; init; }
    internal GuildSettings? Servers { get; set; }
    internal bool AwardsChat(long _guild) => Servers is { } servers
        ? servers.Get(_guild) is { Approved: true, ChatXp: true } : AwardsXp(_guild);
    internal long MusicChannel(long _guild) => Servers?.Get(_guild).Music ?? Music.GetValueOrDefault(_guild);
    internal long BirthdayChannel(long _guild) => Servers is { } servers
        ? servers.Get(_guild) is { Approved: true } row ? row.Announcement : 0 : Birthdays.GetValueOrDefault(_guild);
    internal bool AwardsXp(long _guild) => Servers is { } servers
        ? servers.Get(_guild) is { Approved: true, VoiceXp: true } : ManagementGuild == null ||
        (_guild != ManagementGuild && Birthdays.ContainsKey(_guild));

    internal Settings Validate()
    {
        if (Master <= 0 || Music.Concat(Birthdays).Any(_pair => _pair.Key <= 0 || _pair.Value <= 0)
            || Birthdays.Count > 100 || ReceiptDays is < 1 or > 30 || ReceiptCapacity is < 1 or > 1000000
            || VoiceCapacity is < 1 or > 100000)
        {
            throw new ArgumentException("configuration");
        }
        return this;
    }
}

internal readonly record struct Member(long User, long Xp, double Seconds, int? Month = null, int? Day = null)
{
    internal long Voice => checked((long)Math.Floor(Seconds / 60) * 5);
    internal long Total => checked(Xp + Voice);
    internal int Level
    {
        get
        {
            int level = 1;
            while (Total >= GetRequired(level))
            {
                level++;
            }
            return level;
        }
    }

    internal static decimal GetRequired(int _level) =>
        (decimal)(Int128)(100 * Math.Pow(_level, 1.8) + 10 * Math.Pow(1.1, _level));

    internal static int GetTextXp(string _content)
    {
        int xp = 0;
        foreach (var rune in _content.EnumerateRunes())
        {
            int code = rune.Value;
            if (code is >= 0xac00 and <= 0xd7a3)
            {
                xp += (code - 0xac00) % 28 == 0 ? 2 : 3;
            }
            else if (!Rune.IsWhiteSpace(rune) && code is not (>= 28 and <= 31))
            {
                xp++;
            }
        }
        return xp;
    }

    internal static bool IsDate(int _month, int _day) =>
        _month is >= 1 and <= 12 && _day >= 1 && _day <= DateTime.DaysInMonth(2000, _month);

    internal bool IsDue(DateOnly _date) => Month == _date.Month && (Day == _date.Day ||
        (Month == 2 && Day == 29 && _date.Day == 28 && !DateTime.IsLeapYear(_date.Year)));
}

internal sealed class Community(Database _database, Settings _settings, TimeProvider _clock)
{
    private readonly Settings M_Settings = _settings.Validate();
    internal static long GetId(long _id) => _id > 0 ? _id : throw new ArgumentOutOfRangeException(nameof(_id));

    private static Member GetMember(SqliteDataReader _reader) =>
        new(_reader.GetInt64(0), _reader.GetInt64(2), _reader.GetDouble(4),
            _reader.IsDBNull(5) ? null : _reader.GetInt32(5), _reader.IsDBNull(6) ? null : _reader.GetInt32(6));

    internal Member GetProfile(long _guild, long _user) =>
        _database.Read(_db => _db.GetRows("SELECT * FROM users WHERE guild_id=$0 AND user_id=$1",
            GetMember, GetId(_guild), GetId(_user)).SingleOrDefault(new Member(_user, 0, 0)));

    internal DateOnly Today => DateOnly.FromDateTime(_clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9)).DateTime);

    // Apply the same stable tie-break as TOP 10 in a single read snapshot.
    internal List<Standing> Standings(long _guild, Person? _focus, bool _profile, Func<long, Person?> _resolve)
    {
        var rows = _database.Read(_db => _db.GetRows("""
            WITH board AS (
                SELECT *, row_number() OVER (ORDER BY xp+CAST(total_vc_seconds/60 AS INTEGER)*5 DESC,user_id) AS place
                FROM users WHERE guild_id=$0
            )
            SELECT * FROM board WHERE place <= $1 OR user_id=$2 ORDER BY place
            """, _r => (Data: GetMember(_r), Rank: _r.GetInt64(_r.FieldCount - 1)), GetId(_guild), _profile ? 0 : 10, _focus?.Id ?? 0));
        if (_profile && rows.Count == 0)
        {
            return [new(_focus!, new Member(_focus!.Id, 0, 0), null)];
        }
        return rows.Select(_r => new Standing(_r.Data.User == _focus?.Id ? _focus : _resolve(_r.Data.User) ?? new(_r.Data.User, null),
            _r.Data, _r.Rank, !_profile && _r.Data.User == _focus?.Id)).ToList();
    }

    internal List<Member> GetRanking(long _guild) =>
        _database.Read(_db => _db.GetRows("SELECT * FROM users WHERE guild_id=$0 ORDER BY xp+CAST(total_vc_seconds/60 AS INTEGER)*5 DESC,user_id LIMIT 10",
            GetMember, GetId(_guild)));

    internal List<Member> GetBirthdays(long _guild, int _offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(_offset);
        return _database.Read(_db => _db.GetRows("SELECT * FROM users WHERE guild_id=$0 AND birth_month IS NOT NULL ORDER BY birth_month,birth_day,user_id LIMIT 100 OFFSET $1",
            GetMember, GetId(_guild), _offset));
    }

    internal static void SetProgress(Session _db, long _guild, long _user, long _xp, long _seconds)
    {
        _db.Execute("INSERT INTO users(user_id,guild_id,xp,total_vc_seconds) VALUES($0,$1,$2,$3) ON CONFLICT(user_id,guild_id) DO UPDATE SET xp=xp+excluded.xp,total_vc_seconds=total_vc_seconds+excluded.total_vc_seconds",
            _user, _guild, _xp, _seconds);
        if (_db.GetValue("SELECT typeof(xp)='integer' AND total_vc_seconds<=9223372036854775807 FROM users WHERE user_id=$0 AND guild_id=$1", _user, _guild) is not 1L)
        {
            throw new OverflowException();
        }
        var member = _db.GetRows("SELECT * FROM users WHERE user_id=$0 AND guild_id=$1", GetMember, _user, _guild).Single();
        _db.Execute("UPDATE users SET level=max(level,$2) WHERE user_id=$0 AND guild_id=$1", _user, _guild, member.Level);
    }

    internal Task<bool> HandleMessageAsync(long? _guild, long _user, long _channel, long _event, string _text,
        DateTimeOffset _created, bool _bot, CancellationToken _token)
    {
        if (_bot || _guild is not long guild || !M_Settings.AwardsChat(guild))
        {
            return Task.FromResult(false);
        }
        GetId(guild);
        GetId(_user);
        GetId(_channel);
        string id = GetId(_event).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var now = _clock.GetUtcNow();
        var expiry = _created.AddDays(M_Settings.ReceiptDays);
        if (expiry <= now || _created > now.AddMinutes(5))
        {
            return Task.FromResult(false);
        }
        int xp = M_Settings.MusicChannel(guild) == _channel ? 0 : Member.GetTextXp(_text);
        return _database.WriteAsync(_db =>
        {
            _db.Execute("DELETE FROM v2_engagement_events WHERE expires<=$0", (now - DateTimeOffset.UnixEpoch).TotalSeconds);
            if (!M_Settings.AwardsChat(guild)) { return false; }
            if (_db.GetValue("SELECT 1 FROM v2_engagement_events WHERE guild_id=$0 AND event_id=$1", guild, id) != null)
            {
                return false;
            }
            if (_db.GetValue("SELECT count(*) FROM v2_engagement_events") is long count && count >= M_Settings.ReceiptCapacity)
            {
                throw new InvalidOperationException("capacity");
            }
            _db.Execute("INSERT INTO v2_engagement_events VALUES($0,$1,$2)", guild, id, (expiry - DateTimeOffset.UnixEpoch).TotalSeconds);
            if (xp > 0)
            {
                SetProgress(_db, guild, _user, xp, 0);
            }
            return true;
        }, _token);
    }

    internal bool IsMaster(long _requester) => _requester == M_Settings.Master;

    internal Task<bool> SetBirthdayAsync(long _requester, long _guild, long _user, (int Month, int Day)? _date, CancellationToken _token, Func<bool>? _admin = null)
    {
        GetId(_guild);
        GetId(_user);
        bool CanEdit() => (M_Settings.Servers == null || M_Settings.Servers.Get(_guild) is { Approved: true, Birthdays: true }) &&
            (IsMaster(_requester) || _admin?.Invoke() == true);
        if (!CanEdit())
        {
            throw new UnauthorizedAccessException();
        }
        if (_date is { } date && !Member.IsDate(date.Month, date.Day))
        {
            throw new ArgumentException("date");
        }
        return _database.WriteAsync(_db => !CanEdit() ? throw new UnauthorizedAccessException() : _date is { } birthday
            ? _db.Execute("INSERT INTO users(user_id,guild_id,birth_month,birth_day) VALUES($0,$1,$2,$3) ON CONFLICT(user_id,guild_id) DO UPDATE SET birth_month=excluded.birth_month,birth_day=excluded.birth_day",
                _user, _guild, birthday.Month, birthday.Day) > 0
            : _db.Execute("UPDATE users SET birth_month=NULL,birth_day=NULL WHERE user_id=$0 AND guild_id=$1", _user, _guild) > 0, _token);
    }

    internal async Task<bool> NotifyAsync(long _guild, Func<long, long, List<long>, CancellationToken, Task> _deliver, CancellationToken _token)
    {
        var now = _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9));
        long channel = M_Settings.BirthdayChannel(_guild);
        if (now.Hour < 9 || channel == 0)
        {
            return false;
        }
        var today = DateOnly.FromDateTime(now.DateTime);
        string day = today.ToString("O");
        List<long> users = [];
        for (int offset = 0; ; offset += 100)
        {
            _token.ThrowIfCancellationRequested();
            var page = GetBirthdays(_guild, offset);
            users.AddRange(page.Where(_m => _m.IsDue(today)).Select(_m => _m.User));
            if (users.Count > 10000 || offset >= 100000)
            {
                throw new InvalidOperationException("capacity");
            }
            if (page.Count < 100)
            {
                break;
            }
        }
        if (!await _database.WriteAsync(_db => _db.Execute("INSERT INTO v2_engagement_birthday VALUES($0,$1,'claimed') ON CONFLICT(guild_id) DO UPDATE SET day=excluded.day,status='claimed' WHERE day<excluded.day", _guild, day) > 0, _token))
        {
            return false;
        }
        Task<int> FinishAsync(string _status) => _database.WriteAsync(_db =>
            _db.Execute("UPDATE v2_engagement_birthday SET status=$2 WHERE guild_id=$0 AND day=$1", _guild, day, _status), _token);
        try
        {
            if (users.Count > 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await _deliver(_guild, channel, users, timeout.Token).WaitAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await FinishAsync("uncertain");
            throw;
        }
        await FinishAsync("sent");
        return users.Count != 0;
    }
}
