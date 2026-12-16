using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

sealed partial class Relay : IDisposable
{
    readonly SqliteConnection M_Db;
    readonly string M_Epoch = Guid.NewGuid().ToString("N");
    double M_Lease;
    readonly string? M_Backup = Environment.GetEnvironmentVariable("WATCH_BACKUP_MARKER");
    readonly Dictionary<string, (long Created, object Fields)> M_Reports = new();
    long M_Dropped;
    volatile bool M_Contention;

    // Signed status only. Never forward URLs, session identifiers, user text or exception payloads.
    void Report(string _event, string _result, string? _code = null)
    {
        var row = new { @event = _event, result = _result, error_code = _code, timestamp = DateTimeOffset.UtcNow };
        M_Reports.TryAdd(_event, (Environment.TickCount64, row));
    }
    object[] Drain()
    {
        var rows = new List<object>();
        foreach (var key in M_Reports.Keys.Take(8).ToArray())
        {
            var report = M_Reports[key];
            M_Reports.Remove(key);
            if (Environment.TickCount64 - report.Created <= 300000)
            {
                rows.Add(report.Fields);
            }
            else
            {
                M_Dropped++;
            }
        }
        return rows.ToArray();
    }
    static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    static string Digest(string _s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_s)));
    public Relay(string _path)
    {
        Require(Path.IsPathFullyQualified(_path) && File.Exists(_path), 503);
        SQLitePCL.Batteries_V2.Init();
        M_Db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
        M_Db.Open();
        using var command = M_Db.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;";
        command.ExecuteNonQuery();
    }
    SqliteCommand Query(string _sql, params object?[] _values)
    {
        var command = M_Db.CreateCommand(); command.CommandText = _sql;
        for (int i = 0; i < _values.Length; i++)
        {
            command.Parameters.AddWithValue("$" + i, _values[i] ?? DBNull.Value);
        }

        return command;
    }
    int Execute(string _sql, params object?[] _values)
    {
        using var command = Query(_sql, _values); return command.ExecuteNonQuery();
    }
    long Count(string _sql, params object?[] _values)
    {
        using var command = Query(_sql, _values); return Convert.ToInt64(command.ExecuteScalar());
    }
    JsonArray Rows(string _sql, params object?[] _values)
    {
        using var command = Query(_sql, _values);
        using var reader = command.ExecuteReader(); var rows = new JsonArray();
        while (reader.Read())
        {
            var row = new JsonObject();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : JsonValue.Create(reader.GetValue(i));
            }

            rows.Add(row);
        }
        return rows;
    }
    void Write(Action _action)
    {
        using var transaction = M_Db.BeginTransaction(deferred: false);
        Require(Count("SELECT count(*) FROM v2_watch_owner WHERE id=1 AND epoch=$0 AND lease>$1", M_Epoch, Now) == 1, 503);
        _action(); transaction.Commit();
    }
    public void Start()
    {
        using var transaction = M_Db.BeginTransaction(deferred: false);
        var now = Now;
        Require(Count("SELECT count(*) FROM v2_watch_owner WHERE lease>$0", now) == 0, 503);
        using var source = typeof(Relay).Assembly.GetManifestResourceStream("ledger.txt")!;
        using var reader = new StreamReader(source);
        var ledger = reader.ReadToEnd().Trim().Split('\n');
        var versions = Count("SELECT count(*) FROM v2_migrations");
        Require(versions >= 4 && versions <= ledger.Length, 503);
        for (int i = 0; i < versions; i++)
        {
            var fields = ledger[i].Trim().Split(' ');
            Require(Count("SELECT count(*) FROM v2_migrations WHERE version=$0 AND identity=$1 AND checksum=$2 AND state='applied'", i + 1, fields[0], fields[1]) == 1, 503);
        }
        // No implicit takeover of leftover rooms. A dead writer requires explicit recovery.
        if (Count("SELECT count(*) FROM watch_sessions") > 0 || Count("SELECT count(*) FROM watch_playlists") > 0 || Count("SELECT count(*) FROM v2_watch_intents WHERE closed=0") > 0)
        {
            Require(Environment.GetEnvironmentVariable("WATCH_RECOVER_STALE") == "1" && Count("SELECT count(*) FROM watch_sessions") <= 10000, 503);
            foreach (var row in Rows("SELECT * FROM watch_sessions WHERE session_id NOT IN (SELECT session_id FROM v2_watch_intents)"))
            {
                Execute("INSERT OR IGNORE INTO v2_watch_intents VALUES($0,$1,$2,$3,$3,1,$4,$5,NULL,NULL,0)",
                    Digest("legacy:" + row!["session_id"]), row["guild_id"]?.ToString(), row["created_by"]?.ToString(), now, row["channel_id"]?.ToString(), row["message_id"]?.ToString());
            }
            Execute("UPDATE v2_watch_intents SET closed=1; DELETE FROM watch_playlists; DELETE FROM watch_sessions;");
        }
        Require(Count("SELECT count(*) FROM v2_watch_intents") <= 10000, 503);
        Execute("INSERT OR REPLACE INTO v2_watch_owner VALUES(1,$0,$1)", M_Epoch, now + 10);
        transaction.Commit(); M_Lease = now + 10;
    }
    public bool IsReady => !M_Contention && Ready;
    bool Ready => M_Lease > Now;
    public void Tick()
    {
        lock (M_Gate)
        {
            var now = Now;
            try
            {
                Write(() =>
                {
                    Execute("UPDATE v2_watch_owner SET lease=$0 WHERE epoch=$1", now + 10, M_Epoch);
                    Execute("DELETE FROM v2_watch_intents WHERE closed=1 AND cleaned=1 AND expires<$0", now);
                });
            }
            catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 && Now < M_Lease)
            {
                M_Contention = true;
                Report("database.probe_contention", "failed");
                return;
            }
            if (M_Contention)
            {
                M_Contention = false;
                Report("database.probe_recovered", "success");
            }

            M_Lease = now + 10;
            foreach (var room in M_Rooms.Values.Where(_r => _r.Expired).ToArray())
            {
                Close(room.Id);
            }
        }
    }
    public void Dispose()
    {
        lock (M_Gate)
        {
            if (M_Db.State == System.Data.ConnectionState.Open && M_Lease != 0)
            {
                try
                {
                    if (Ready)
                    {
                        foreach (var id in M_Rooms.Keys.ToArray())
                        {
                            Close(id);
                        }
                    }

                    Execute("UPDATE v2_watch_owner SET lease=0 WHERE epoch=$0", M_Epoch);
                }
                finally { M_Db.Dispose(); }
            }
            else
            {
                M_Db.Dispose();
            }
        }
    }
}
