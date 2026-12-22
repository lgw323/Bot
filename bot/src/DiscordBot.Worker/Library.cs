namespace DiscordBot.Worker;

internal sealed record Song(string Url, string Title);
internal sealed record Invitation(string Session, long Owner, string Created, long? Channel, long? Message);

internal sealed class Library(Database _database)
{
    internal List<Invitation> GetInvitations(long _guild) => _database.Read(_db =>
        _db.GetRows("SELECT session_id,created_by,created_at,channel_id,message_id FROM watch_sessions WHERE guild_id=$0 ORDER BY created_at,session_id",
            _r => new Invitation(_r.GetString(0), _r.GetInt64(1), _r.GetString(2),
                _r.IsDBNull(3) ? null : _r.GetInt64(3), _r.IsDBNull(4) ? null : _r.GetInt64(4)), Community.GetId(_guild)));

    internal List<(Song Song, long Count)> GetPlayCounts(long _guild, int _offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(_offset);
        return _database.Read(_db => _db.GetRows("SELECT url,title,play_count FROM music_play_counts WHERE guild_id=$0 ORDER BY play_count DESC,url LIMIT 100 OFFSET $1",
            _r => (new Song(_r.GetString(0), _r.GetString(1)), _r.GetInt64(2)), Community.GetId(_guild), _offset));
    }

    internal List<Song> GetPlaylist(long _guild, string _session)
    {
        ArgumentException.ThrowIfNullOrEmpty(_session);
        return _database.Read(_db => _db.GetRows("SELECT p.video_url,p.video_title FROM watch_playlists p JOIN watch_sessions s USING(session_id) WHERE s.guild_id=$0 AND s.session_id=$1 ORDER BY p.order_index,p.video_url",
            _r => new Song(_r.GetString(0), _r.GetString(1)), Community.GetId(_guild), _session));
    }

    internal List<Song> GetFavorites(long _user, int _offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(_offset);
        return _database.Read(_db => _db.GetRows(MusicShelf.C_Select + " LIMIT 100 OFFSET $2",
            _r => new Song(_r.GetString(0), _r.GetString(1)), Community.GetId(_user), MusicShelf.C_Base, _offset));
    }

    internal double? GetVolume(long _guild) => _database.Read(_db =>
        (double?)_db.GetValue("SELECT volume FROM music_settings WHERE guild_id=$0", Community.GetId(_guild)));

    internal Task SetVolumeAsync(long _guild, double _volume, CancellationToken _token)
    {
        if (!double.IsFinite(_volume) || _volume < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(_volume));
        }
        return _database.WriteAsync(_db => _db.Execute("INSERT INTO music_settings VALUES($0,$1) ON CONFLICT(guild_id) DO UPDATE SET volume=excluded.volume",
            Community.GetId(_guild), _volume), _token);
    }

    internal Task<bool> RecordStartAsync(long _guild, string _session, Song _song, CancellationToken _token)
    {
        ArgumentException.ThrowIfNullOrEmpty(_session);
        ArgumentException.ThrowIfNullOrEmpty(_song.Url);
        ArgumentException.ThrowIfNullOrEmpty(_song.Title);
        return _database.WriteAsync(_db =>
        {
            if (_db.Execute("INSERT OR IGNORE INTO v2_music_starts VALUES($0,$1)", Community.GetId(_guild), _session) == 0)
            {
                return false;
            }
            _db.Execute("INSERT INTO music_play_counts VALUES($0,$1,$2,1) ON CONFLICT(guild_id,url) DO UPDATE SET play_count=play_count+1,title=excluded.title",
                _guild, _song.Url, _song.Title);
            if (_db.GetValue("SELECT typeof(play_count) FROM music_play_counts WHERE guild_id=$0 AND url=$1", _guild, _song.Url) is not "integer")
            {
                throw new OverflowException();
            }
            return true;
        }, _token);
    }
}
