using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

sealed partial class Relay
{
    readonly Dictionary<string, double> M_Nonces = new();
    readonly Dictionary<string, Room> M_Rooms = new();
    readonly object M_Gate = new();
    bool M_Draining = Environment.GetEnvironmentVariable("WATCH_DRAIN") switch
    {
        "1" => true,
        null or "0" => false,
        _ => throw new InvalidOperationException("WATCH_DRAIN")
    };
    readonly string M_Key = Setting("WATCH_CONTROL_KEY");
    readonly string M_Invite = Setting("WATCH_CAPABILITY_KEY");
    public static string Setting(string _name) => Environment.GetEnvironmentVariable(_name) is { Length: > 0 } value ? value : throw new InvalidOperationException(_name);
    public static void Require(bool _condition, int _status = 400)
    {
        if (!_condition)
        {
            throw new BadHttpRequestException("Watch", _status);
        }
    }
    static string Text(JsonObject _data, string _name) => _data[_name]!.GetValue<string>();
    static long Id(JsonObject _data, string _name)
    {
        var id = _data[_name]!.GetValue<long>(); Require(id > 0); return id;
    }
    static void Shape(JsonObject _data, params string[] _fields) => Require(_data.Count == _fields.Length && _fields.All(_data.ContainsKey));
    static void RemoveRows(Relay _owner, string _id)
    {
        _owner.Execute("UPDATE v2_watch_intents SET closed=1 WHERE session_id=$0", _id);
        _owner.Execute("DELETE FROM watch_playlists WHERE session_id=$0", _id);
        _owner.Execute("DELETE FROM watch_sessions WHERE session_id=$0", _id);
    }
    void Close(string _id)
    {
        Write(() => RemoveRows(this, _id));
        if (M_Rooms.Remove(_id, out var room))
        {
            room.Broadcast(_revision => new { revision = _revision, type = "session_closed" });
            foreach (var peer in room.Peers)
            {
                peer.End(4001);
            }
        }
    }
    Room Resolve(string _token)
    {
        Require(Ready, 503);
        Require(Regex.IsMatch(_token, @"\A[A-Za-z0-9_-]{43}\z"), 404);
        return Find(Digest(_token));
    }
    Room Find(string _id)
    {
        if (!M_Rooms.TryGetValue(_id, out var room) || room.Expired)
        {
            throw new BadHttpRequestException("Watch", 404);
        }

        return room;
    }
    static byte[] Sign(string _key, string _message) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(_key), Encoding.UTF8.GetBytes(_message));
    public object Control(HttpRequest _request, string _op, byte[] _body)
    {
        var stamp = _request.Headers["X-Watch-Time"].ToString();
        var nonce = _request.Headers["X-Watch-Nonce"].ToString();
        var signature = _request.Headers["X-Watch-Signature"].ToString();
        Require(M_Key.Length >= 32 && M_Invite.Length >= 32, 503);
        Require(Regex.IsMatch(stamp, @"\A[0-9]{1,12}\z") && Math.Abs(Now - long.Parse(stamp)) <= 30 &&
            Regex.IsMatch(nonce, @"\A[a-f0-9]{32}\z") && Regex.IsMatch(signature, @"\A[a-f0-9]{64}\z"), 403);
        var prefix = Encoding.UTF8.GetBytes($"POST\n{_request.Path}\n{stamp}\n{nonce}\n");
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(M_Key), prefix.Concat(_body).ToArray());
        Require(CryptographicOperations.FixedTimeEquals(mac, Convert.FromHexString(signature)), 403);
        lock (M_Gate)
        {
            foreach (var key in M_Nonces.Where(_x => _x.Value <= Now).Select(_x => _x.Key).ToArray())
            {
                M_Nonces.Remove(key);
            }

            Require(!M_Nonces.ContainsKey(nonce), 403);
            Require(M_Nonces.Count < 256, 429); M_Nonces[nonce] = Now + 61;
            var envelope = Parse(_body); Shape(envelope, "correlation", "data");
            var correlation = Text(envelope, "correlation"); Require(Regex.IsMatch(correlation, @"\A[a-f0-9]{32}\z"));
            var data = envelope["data"]!.AsObject();
            return new { correlation, data = Operate(_op, data) };
        }
    }
    object Operate(string _op, JsonObject _data)
    {
        if (_op == "status") { Shape(_data); return new { ready = IsReady, diagnostics = Drain() }; }
        Require(Ready, 503);
        if (_op == "drain_status")
        {
            Shape(_data);
            return new { draining = M_Draining };
        }
        if (_op == "drain")
        {
            Shape(_data, "enabled");
            var enabled = _data["enabled"]!.GetValue<bool>();
            var cleanup = Count("SELECT count(*) FROM v2_watch_intents WHERE closed=1 AND cleaned=0");
            M_Draining = enabled;
            return new { draining = enabled, rooms = M_Rooms.Count, cleanup };
        }
        if (_op == "cleanup")
        {
            Shape(_data); return new { items = Rows("SELECT session_id,channel_id AS channel,message_id AS message,admin_channel,admin_message FROM v2_watch_intents WHERE closed=1 AND cleaned=0 ORDER BY created,session_id LIMIT 100") };
        }
        if (_op is "create" or "abort")
        {
            Shape(_data, "guild", "user", "issued", "operation");
            var guild = Id(_data, "guild"); var user = Id(_data, "user");
            var issued = Id(_data, "issued"); var op = Text(_data, "operation");
            Require(Regex.IsMatch(op, @"\A[A-Za-z0-9_-]{1,80}\z") && Math.Abs(Now - issued) <= 60);
            var token = Convert.ToBase64String(Sign(M_Invite, $"watch-capability:{guild}:{user}:{op}:{issued}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var id = Digest(token); var now = Now;
            if (_op == "abort")
            {
                Write(() =>
                {
                    Execute("INSERT OR IGNORE INTO v2_watch_intents VALUES($0,$1,$2,$3,$3,1,NULL,NULL,NULL,NULL,0)", id, guild, user, now);
                    RemoveRows(this, id);
                });
                if (M_Rooms.Remove(id, out var removed))
                {
                    foreach (var peer in removed.Peers)
                    {
                        peer.End(4001);
                    }
                }

                return new { };
            }
            if (!M_Rooms.TryGetValue(id, out var room))
            {
                // Serialized with drain under M_Gate. Existing invitations can finish and close.
                Require(!M_Draining, 503);
                Require(M_Rooms.Count < 8 && Count("SELECT count(*) FROM v2_watch_intents") < 10000, 429);
                // Leave capacity for other services when one guild opens many invitations.
                Require(M_Rooms.Values.Count(_r => _r.Guild == guild) < 4, 429);
                room = new Room(id, now, guild);
                Write(() =>
                {
                    Require(Count("SELECT count(*) FROM v2_watch_intents WHERE session_id=$0", id) == 0, 404);
                    Execute("INSERT INTO v2_watch_intents VALUES($0,$1,$2,$3,$4,0,NULL,NULL,NULL,NULL,0)", id, guild, user, now, room.Expires);
                    Execute("INSERT INTO watch_sessions(session_id,guild_id,created_by) VALUES($0,$1,$2)", id, guild, user);
                });
                M_Rooms.Add(id, room);
            }
            Require(!room.Expired, 404);
            return new { session_id = id, capability = token, expires = room.Expires, published = room.Published };
        }
        var sid = Text(_data, "session_id"); Require(Regex.IsMatch(sid, @"\A[a-f0-9]{64}\z"));
        if (_op == "bind")
        {
            Shape(_data, "session_id", "channel", "message", "admin");
            var room = Find(sid); var admin = _data["admin"]!.GetValue<bool>(); var channel = Id(_data, "channel"); var message = Id(_data, "message");
            var col = admin ? "admin_channel" : "channel_id"; var msg = admin ? "admin_message" : "message_id";
            Write(() =>
            {
                Require(Execute($"UPDATE v2_watch_intents SET {col}=$1,{msg}=$2 WHERE session_id=$0 AND closed=0 AND ({col} IS NULL OR ({col}=$1 AND {msg}=$2))", sid, channel, message) == 1, 503);
                if (!admin)
                {
                    Execute("UPDATE watch_sessions SET channel_id=$1,message_id=$2 WHERE session_id=$0", sid, channel, message);
                }
            });
            if (!admin)
            {
                room.Published = true;
            }
        }
        else
        {
            Shape(_data, "session_id");
            if (_op == "ack")
            {
                Write(() => Execute("UPDATE v2_watch_intents SET cleaned=1 WHERE session_id=$0 AND closed=1", sid));
            }
            else if (_op == "close")
            {
                Close(sid);
            }
            else
            {
                Require(false, 404);
            }
        }
        return new { };
    }
}
