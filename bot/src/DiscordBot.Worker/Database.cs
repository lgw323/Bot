using Microsoft.Data.Sqlite;

namespace DiscordBot.Worker;

internal sealed class Session(SqliteConnection _connection, SqliteTransaction? _transaction = null)
{
    private SqliteCommand GetCommand(string _sql, object?[] _values)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = _sql;
        for (int i = 0; i < _values.Length; i++)
        {
            command.Parameters.AddWithValue("$" + i, _values[i] ?? DBNull.Value);
        }
        return command;
    }

    internal int Execute(string _sql, params object?[] _values)
    {
        using var command = GetCommand(_sql, _values);
        return command.ExecuteNonQuery();
    }

    internal object? GetValue(string _sql, params object?[] _values)
    {
        using var command = GetCommand(_sql, _values);
        return command.ExecuteScalar();
    }

    internal List<T> GetRows<T>(string _sql, Func<SqliteDataReader, T> _map, params object?[] _values)
    {
        using var command = GetCommand(_sql, _values);
        using var reader = command.ExecuteReader();
        List<T> rows = [];
        while (reader.Read())
        {
            rows.Add(_map(reader));
        }
        return rows;
    }
}

internal sealed class Database : IDisposable
{
    private readonly string M_Path;
    private readonly bool M_Writable;
    private readonly SemaphoreSlim M_Writer = new(1, 1);
    private static readonly Lazy<string> S_Schema = new(() =>
    {
        using var file = typeof(Database).Assembly.GetManifestResourceStream("DiscordBot.Worker.Schema5.txt")
            ?? throw new InvalidDataException();
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    });

    private Database(string _path, bool _writable, bool _music = false, bool _production = false)
    {
        M_Path = _path;
        M_Writable = _writable;
        Read(_db =>
        {
            if (_production && (_db.GetValue("PRAGMA application_id") is not 0L ||
                _db.GetValue("PRAGMA journal_mode") is not ("wal" or "delete")))
            {
                throw new InvalidDataException("database mode");
            }
            if (_music && _db.GetValue("PRAGMA application_id") is not 770007L) { throw new InvalidDataException(); }
            return Validate(_db, _music && _db.GetValue("SELECT 1 FROM sqlite_schema WHERE name='candidate_order'") != null);
        });
    }

    // Resume only the marked, per-user synthetic music fixture. Older trials may have an order table.
    internal static async Task<Database> OpenMusicTrialAsync(DirectoryInfo _root, CancellationToken _ct)
    {
        if (_root.Name != "music7" || _root.LinkTarget != null) { throw new InvalidDataException(); }
        string path = Path.Combine(_root.FullName, "fixture.db");
        if (!File.Exists(path))
        {
            var blank = CreateFixture(_root);
            try
            {
                await blank.WriteAsync(_db => _db.Execute("PRAGMA application_id=770007;"), _ct);
                return blank;
            }
            catch { blank.Dispose(); throw; }
        }
        if (new FileInfo(path).LinkTarget != null) { throw new InvalidDataException(); }
        var db = new Database(path, true, true);
        try
        {
            await new MusicShelf(db).EnableAsync(_ct);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal static Database OpenReadOnly(string _path) => new(Path.GetFullPath(_path), false);

    // The host must authenticate the configured directory before calling this. Never bootstrap or migrate here.
    internal static Database OpenExisting(string _path)
    {
        if (!Path.IsPathFullyQualified(_path) || !File.Exists(_path) || new FileInfo(_path).LinkTarget != null)
        {
            throw new InvalidDataException("database path");
        }
        return new(Path.GetFullPath(_path), true, _production: true);
    }

    internal static Database CreateFixture(DirectoryInfo _directory, Action<string>? _seed = null)
    {
        string path = Path.Combine(_directory.FullName, "fixture.db");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { }
        if (_seed != null)
        {
            _seed(path);
        }
        else
        {
            using var connection = Open(path, true);
            new Session(connection).Execute("PRAGMA journal_mode=WAL;" + S_Schema.Value);
        }
        return new(path, true);
    }

    private static SqliteConnection Open(string _path, bool _write)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = _write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            new Session(connection).Execute("PRAGMA trusted_schema=OFF; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-2000;" +
                (_write ? "" : "PRAGMA query_only=ON"));
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool Validate(Session _db, bool _music)
    {
        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        var expected = new Session(reference);
        expected.Execute(S_Schema.Value);
        if (_music)
        {
            if (_db.GetValue("PRAGMA application_id") is not 770007L) { throw new InvalidDataException(); }
            expected.Execute(MusicShelf.C_Order);
        }
        const string C_Ddl = "SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*' ORDER BY name";
        const string C_Ledger = "SELECT version,identity,checksum,state FROM v2_migrations ORDER BY version";
        static string GetSql(SqliteDataReader _r)
        {
            string sql = _r.GetString(0).ReplaceLineEndings("\n");
            if (!sql.StartsWith("CREATE TABLE ", StringComparison.Ordinal)) { return sql; }

            // SQLite quotes renamed tables. V1 has no string literals or quoted defaults.
            sql = sql.Replace("CREATE TABLE \"favorites\"", "CREATE TABLE favorites", StringComparison.Ordinal)
                .Replace("CREATE TABLE \"users\"", "CREATE TABLE users", StringComparison.Ordinal);
            if (sql.IndexOfAny(['\'', '"', '`', '[', ']']) >= 0) { return sql; }
            if (sql.Contains("--", StringComparison.Ordinal))
            {
                sql = string.Join('\n', sql.Split('\n').Select(_line => _line.Split("--", 2)[0]));
            }
            string[] tokens = sql.Replace("(", " ( ").Replace(")", " ) ").Replace(",", " , ")
                .Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 3 && tokens[2] is "users" or "favorites" or "music_settings" or
                "music_play_counts" or "watch_sessions" or "watch_playlists"
                ? string.Join(' ', tokens) : sql;
        }
        static (long, string, string, string) GetEntry(SqliteDataReader _r) =>
            (_r.GetInt64(0), _r.GetString(1), _r.GetString(2), _r.GetString(3));
        if (_db.GetValue("PRAGMA integrity_check") is not "ok" || _db.GetValue("PRAGMA user_version") is not 0L ||
            !_db.GetRows(C_Ddl, GetSql).SequenceEqual(expected.GetRows(C_Ddl, GetSql)) ||
            !_db.GetRows(C_Ledger, GetEntry).SequenceEqual(expected.GetRows(C_Ledger, GetEntry)) ||
            _db.GetValue("SELECT 1 FROM v2_migrations WHERE datetime(applied_at) IS NULL OR (applied_at NOT LIKE '%Z' AND substr(applied_at,-6,1) NOT IN ('+','-')) LIMIT 1") != null)
        {
            throw new InvalidDataException("schema5");
        }
        ValidateRows(_db);
        return true;
    }

    private static void ValidateRows(Session _db)
    {
        // 열 순서와 제약을 먼저 확인한 뒤 SQLite 동적 형식도 별도로 확인한다.
        string[] invalid =
        [
            "users WHERE typeof(xp)!='integer' OR xp<0 OR typeof(level)!='integer' OR level<1 OR typeof(total_vc_seconds) NOT IN ('integer','real') OR total_vc_seconds NOT BETWEEN 0 AND 9223372036854775807 OR (birth_month IS NULL)<>(birth_day IS NULL) OR (birth_month IS NOT NULL AND (typeof(birth_month)!='integer' OR typeof(birth_day)!='integer'))",
            "music_settings WHERE typeof(volume)!='real' OR volume NOT BETWEEN 0 AND 1.7976931348623157e308",
            "music_play_counts WHERE typeof(play_count)!='integer' OR play_count<0 OR typeof(url)!='text' OR url='' OR typeof(title)!='text'",
            "favorites WHERE typeof(url)!='text' OR url='' OR typeof(title)!='text'",
            "watch_sessions WHERE typeof(session_id)!='text' OR session_id='' OR typeof(created_by)!='integer' OR created_by<=0 OR typeof(created_at)!='text' OR created_at=''",
            "watch_playlists WHERE NOT EXISTS (SELECT 1 FROM watch_sessions s WHERE s.session_id=watch_playlists.session_id) OR typeof(session_id)!='text' OR session_id='' OR typeof(video_url)!='text' OR video_url='' OR typeof(video_title)!='text' OR typeof(added_by)!='text' OR typeof(order_index)!='integer' OR order_index<0",
            "v2_engagement_events WHERE typeof(event_id)!='text' OR event_id='' OR typeof(expires)!='real' OR expires NOT BETWEEN 0 AND 1.7976931348623157e308",
            "v2_engagement_runtime WHERE typeof(epoch)!='text' OR epoch=''",
            "v2_engagement_voice WHERE typeof(epoch)!='text' OR epoch='' OR typeof(stream)!='text' OR stream='' OR typeof(sequence)!='integer' OR sequence<0 OR typeof(tick)!='real' OR tick NOT BETWEEN 0 AND 1.7976931348623157e308 OR typeof(duration)!='real' OR duration NOT BETWEEN 0 AND 9223372036854775807",
            "v2_engagement_birthday WHERE length(day)<>10 OR date(day) IS NOT day",
            "v2_watch_owner WHERE typeof(epoch)!='text' OR epoch='' OR typeof(lease)!='real' OR lease NOT BETWEEN 0 AND 1.7976931348623157e308",
            "v2_watch_intents WHERE typeof(session_id)!='text' OR session_id='' OR typeof(created_by)!='integer' OR created_by<1 OR typeof(created)!='real' OR typeof(expires)!='real' OR created<0 OR expires NOT BETWEEN created AND 1.7976931348623157e308",
            "v2_music_starts WHERE typeof(session_id)!='text' OR session_id=''"
        ];
        foreach (string query in invalid)
        {
            string table = query.Split(' ')[0];
            string predicate = query;
            foreach (string column in _db.GetRows("SELECT name FROM pragma_table_info($0)", _r => _r.GetString(0), table))
            {
                if (column is "guild_id" or "user_id" or "channel_id" or "message_id" or "admin_message" or "admin_channel")
                {
                    string optional = column is "guild_id" or "user_id" ? "" : $"{column} IS NOT NULL AND ";
                    string invalidId = table == "users" && column == "guild_id" ? "<0" : "<=0";
                    predicate += $" OR {optional}(typeof({column})!='integer' OR {column}{invalidId})";
                }
            }
            if (_db.GetValue("SELECT 1 FROM " + predicate + " LIMIT 1") != null)
            {
                throw new InvalidDataException("row");
            }
        }
    }

    // Heartbeats use the read lane. Full integrity and schema checks belong to startup and recovery.
    internal async Task<bool> RuntimeProbeAsync(CancellationToken _token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(_token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var ok = await Task.Run(() => Read(_db =>
            _db.GetValue("SELECT 1 FROM v2_migrations WHERE version=5 AND state='applied'") is 1L), budget.Token).ConfigureAwait(false);
        budget.Token.ThrowIfCancellationRequested();
        if (!ok) { throw new InvalidDataException("schema5"); }
        return true;
    }

    internal Task<bool> ProbeAsync(CancellationToken _token) =>
        WriteAsync(_db => Validate(_db, false), _token);

    private readonly Lock M_Stats = new();
    private readonly Queue<bool> M_Results = new();
    private int M_Readers;
    private int M_Writers;
    private double M_Elapsed;

    internal string Metrics()
    {
        lock (M_Stats)
        {
            return $"database_read_admitted {Volatile.Read(ref M_Readers)}\ndatabase_write_admitted {Volatile.Read(ref M_Writers)}\n" +
                $"database_recent_failures {M_Results.Count(_r => !_r)}\n" +
                $"database_last_execution_seconds {M_Elapsed.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}\n";
        }
    }

    private T Observe<T>(Func<T> _execute)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool ok = false;
        try
        {
            var value = _execute();
            ok = true;
            return value;
        }
        finally
        {
            lock (M_Stats)
            {
                M_Elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(now).TotalSeconds;
                M_Results.Enqueue(ok);
                if (M_Results.Count > 40) { M_Results.Dequeue(); }
            }
        }
    }

    internal T Read<T>(Func<Session, T> _query)
    {
        Interlocked.Increment(ref M_Readers);
        try { return Observe(() => Query(_query)); }
        finally { Interlocked.Decrement(ref M_Readers); }
    }

    private T Query<T>(Func<Session, T> _query)
    {
        using var connection = Open(M_Path, false);
        using var transaction = connection.BeginTransaction(deferred: true);
        return _query(new Session(connection, transaction));
    }

    internal async Task<T> WriteAsync<T>(Func<Session, T> _operation, CancellationToken _token)
    {
        if (!M_Writable)
        {
            throw new InvalidOperationException("read-only");
        }
        Interlocked.Increment(ref M_Writers);
        try { await M_Writer.WaitAsync(_token).ConfigureAwait(false); }
        catch { Interlocked.Decrement(ref M_Writers); throw; }
        try
        {
            return await Task.Run(() => Observe(() =>
            {
                using var connection = Open(M_Path, true);
                using var transaction = connection.BeginTransaction(deferred: false);
                _token.ThrowIfCancellationRequested();
                var result = _operation(new Session(connection, transaction));
                _token.ThrowIfCancellationRequested();
                transaction.Commit();
                return result;
            }), _token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref M_Writers);
            M_Writer.Release();
        }
    }

    public void Dispose() => M_Writer.Dispose();
}
