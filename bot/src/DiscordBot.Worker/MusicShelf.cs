namespace DiscordBot.Worker;

internal sealed class MusicShelf(Database _database)
{
    internal const string C_Order = "CREATE TABLE IF NOT EXISTS candidate_order(seq INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, url TEXT NOT NULL, UNIQUE(user_id,url), FOREIGN KEY(user_id,url) REFERENCES favorites(user_id,url) ON DELETE CASCADE)";
    // Reserve explicit keys above 2^60. A legacy key carries no time or order evidence.
    // v2_order.py exports the keys explicitly and verifies them after Python restoration.
    internal const long C_Base = 1L << 60;
    internal const string C_Select = "SELECT url,title FROM favorites WHERE user_id=$0 ORDER BY CASE WHEN rowid>$1 THEN rowid END DESC,url";
    internal Task EnableAsync(CancellationToken _ct) => _database.WriteAsync(_db =>
    {
        if (_db.GetValue("SELECT 1 FROM sqlite_schema WHERE name='candidate_order'") == null) { return 0; }
        if (_db.GetValue("PRAGMA application_id") is not 770007L ||
            _db.GetValue("SELECT 1 FROM favorites WHERE rowid>$0 LIMIT 1", C_Base) != null ||
            _db.GetValue("SELECT 1 FROM candidate_order WHERE seq<=0 OR seq>$0 LIMIT 1", long.MaxValue - C_Base) != null ||
            _db.GetValue("PRAGMA foreign_key_check") != null)
        {
            throw new InvalidDataException("trial order");
        }
        return _db.Execute("UPDATE favorites SET rowid=$0+o.seq FROM candidate_order AS o " +
            "WHERE favorites.user_id=o.user_id AND favorites.url=o.url; DROP TABLE candidate_order", C_Base);
    }, _ct);

    // No rollback mutation is necessary. Validate the strict schema before handing it back to Python.
    internal Task RollbackAsync(CancellationToken _ct) => _database.ProbeAsync(_ct);
    private static List<Song> Read(Session _db, long _user) => _db.GetRows(C_Select,
        _row => new Song(_row.GetString(0), _row.GetString(1)), Community.GetId(_user), C_Base);
    internal Song[] List(long _user) => _database.Read(_db => Read(_db, _user).ToArray());
    internal Task<bool> SaveAsync(long _user, Track _song, CancellationToken _ct) => _database.WriteAsync(_db =>
    {
        if (!_song.Valid) { throw new ArgumentException(); }
        long next = checked((long)_db.GetValue("SELECT coalesce(max(rowid),$0) FROM favorites WHERE rowid>$0", C_Base)! + 1);
        return _db.Execute("INSERT INTO favorites(rowid,user_id,url,title) VALUES($0,$1,$2,$3) ON CONFLICT(user_id,url) DO NOTHING",
            next, Community.GetId(_user), _song.Url, _song.Title) == 1;
    }, _ct);
    internal Task<bool> DeleteAsync(long _user, Song[] _expected, int[] _selection, CancellationToken _ct) => _database.WriteAsync(_db =>
    {
        if (_selection.Length is < 1 or > 50 || _selection.Distinct().Count() != _selection.Length ||
            _selection.Any(_i => _i < 0 || _i >= _expected.Length) || !Read(_db, _user).SequenceEqual(_expected)) { return false; }
        foreach (int index in _selection)
        {
            if (_db.Execute("DELETE FROM favorites WHERE user_id=$0 AND url=$1", _user, _expected[index].Url) != 1) { throw new InvalidDataException(); }
        }
        return true;
    }, _ct);
}
