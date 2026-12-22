using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

sealed partial class Relay
{
    static double Clock => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
    sealed class Rate(int _limit)
    {
        long M_Window;
        int M_Count;
        public void Take()
        {
            long second = (long)Clock;
            if (M_Window != second) { M_Window = second; M_Count = 0; }
            Require(++M_Count <= _limit, 429);
        }
    }
    sealed class Peer(WebSocket _socket, bool _extended) : IDisposable
    {
        readonly Channel<byte[]> M_Channel = Channel.CreateBounded<byte[]>(16);
        readonly CancellationTokenSource M_Stopped = new();
        int M_Close;
        public CancellationToken Stopped => M_Stopped.Token;
        public void Dispose() => M_Stopped.Dispose();
        public bool Extended { get; } = _extended;
        public string? Name { get; set; }
        public Rate Limit { get; } = new(10);
        public void Offer(byte[] _message)
        {
            if (!M_Channel.Writer.TryWrite(_message))
            {
                End(4008);
            }
        }
        public void End(int _code)
        {
            if (Interlocked.CompareExchange(ref M_Close, _code, 0) != 0)
            {
                return;
            }

            M_Channel.Writer.TryComplete();
        }
        public async Task SendAsync()
        {
            try
            {
                await foreach (var bytes in M_Channel.Reader.ReadAllAsync())
                {
                    using var timeout = new CancellationTokenSource(1000);
                    await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token);
                }
                using var closing = new CancellationTokenSource(1000);
                await _socket.CloseOutputAsync((WebSocketCloseStatus)M_Close, "", closing.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException or InvalidOperationException) { _socket.Abort(); }
            finally { M_Stopped.CancelAfter(2000); }
        }
    }
    sealed class Room(string _id, double _created, long _guild)
    {
        public long Guild { get; } = _guild;
        public string Id { get; } = _id;
        public double Expires { get; } = _created + 21600;
        public bool Published { get; set; }
        public double EmptyAt { get; set; } = _created + 35;
        public bool Expired => Now >= Expires || Now >= EmptyAt;
        public HashSet<Peer> Peers { get; } = new();
        public Rate Limit { get; } = new(80);
        public string? Video { get; private set; }
        public string State { get; private set; } = "paused";
        double M_Position, M_Started;
        long M_Revision;
        public double Position => Math.Min(604800, M_Position + (State == "playing" ? Clock - M_Started : 0));
        public void Broadcast(Func<long, object> _message, Peer? _except = null, Peer? _only = null)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(_message(++M_Revision));
            foreach (var peer in Peers)
            {
                if (peer != _except && (_only == null || _only == peer))
                {
                    peer.Offer(payload);
                }
            }
        }
        public void Presence(Peer? _only = null) => Broadcast(_revision => new { revision = _revision, type = "user_list", users = Peers.Where(_p => _p.Name != null).Select(_p => _p.Name).ToArray() }, null, _only);
        void Current(Peer _peer)
        {
            if (Video != null)
            {
                Broadcast(_revision => new { revision = _revision, type = "sync_response", state = State, time = Position, videoId = Video }, null, _peer);
            }
        }
        public void Accept(Peer _peer, JsonObject _m)
        {
            _peer.Limit.Take(); Limit.Take();
            var type = Text(_m, "type");
            var fields = type switch
            {
                "join" => "username",
                "chat" => "username text",
                "seek" => "time",
                "sync_request" => "",
                "sync_response" => "state playing time videoId",
                "state_change" => "state playing time",
                "playlist_change" => "message",
                _ => throw new BadHttpRequestException("message", 400)
            };
            if (_peer.Extended && type is ("state_change" or "seek" or "sync_response") && _m.Remove("forVideo", out var guard) && guard?.GetValue<string>() != Video) { Current(_peer); return; }
            Require(_m.All(_pair => _pair.Key == "type" || fields.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(_pair.Key)));
            if (type == "join")
            {
                if (_peer.Name != null)
                {
                    return;
                }

                _peer.Name = Display(_m, "username", 50, "임시유저");
                Broadcast(_revision => new { revision = _revision, type = "user_joined", username = _peer.Name, message = $"👉 {_peer.Name}님이 시청방에 입장하셨습니다." }, _peer);
                Presence(); Current(_peer); return;
            }
            if (type == "sync_request") { Presence(_peer); Current(_peer); return; }
            if (type == "chat")
            {
                var message = Display(_m, "text", 500, ""); Require(message.Length > 0);
                var name = _m.ContainsKey("username") ? Display(_m, "username", 50, "임시유저") : "임시유저";
                Broadcast(_revision => new { revision = _revision, type, username = _peer.Name ?? name, text = message }, _peer);
                if (_peer.Extended)
                {
                    Broadcast(_revision => new { revision = _revision, type = "chat_ack", text = message }, null, _peer);
                }

                return;
            }
            if (type == "playlist_change") { Broadcast(_revision => new { revision = _revision, type, message = Display(_m, "message", 200, "") }, _peer); return; }
            var time = _m["time"]!.GetValue<double>(); Require(double.IsFinite(time) && time >= 0 && time <= 604800);
            var state = State;
            if (type != "seek")
            {
                Require(_m.ContainsKey("state") || _m.ContainsKey("playing"));
                if (_m.ContainsKey("state")) { state = Text(_m, "state"); Require(state is "playing" or "paused"); }
                if (_m.ContainsKey("playing"))
                {
                    state = _m["playing"]!.GetValue<bool>() ? "playing" : "paused";
                }
            }
            if (_m.ContainsKey("videoId"))
            {
                var id = Text(_m, "videoId"); Require(Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z")); Video = id;
            }
            M_Position = time; M_Started = Clock; State = state;
            Broadcast(_revision =>
            {
                _m["revision"] = _revision;
                return _m;
            }, _peer);
            if (_peer.Extended && Video != null)
            {
                Broadcast(_revision => new { revision = _revision, type = "media_ack", videoId = Video, state = State, time }, null, _peer);
            }
        }
    }
    public async Task ConnectAsync(HttpContext _http, string _token, string _origin)
    {
        Require(_http.WebSockets.IsWebSocketRequest);
        using var socket = await _http.WebSockets.AcceptWebSocketAsync();
        using Peer peer = new(socket, _http.Request.Query["relay"] == "2");
        Room? room = null;
        var writer = peer.SendAsync();
        var code = 1000;
        try
        {
            Require(_http.Request.Headers.Origin == _origin, 404);
            lock (M_Gate)
            {
                var candidate = Resolve(_token);
                Require(candidate.Peers.Count < 8, 429);
                candidate.Peers.Add(peer); candidate.EmptyAt = double.PositiveInfinity;
                room = candidate;
            }
            byte[] input = new byte[4097];
            while (!peer.Stopped.IsCancellationRequested)
            {
                int length = 0;
                ValueWebSocketReceiveResult message;
                do
                {
                    message = await socket.ReceiveAsync(input.AsMemory(length), peer.Stopped);
                    if (message.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    length += message.Count;
                    Require(message.MessageType == WebSocketMessageType.Text && length <= 4096);
                } while (!message.EndOfMessage);
                lock (M_Gate)
                {
                    Require(Ready && !room.Expired && M_Rooms.ContainsKey(room.Id), 404);
                    room.Accept(peer, Parse(input.AsSpan(0, length)));
                }
            }
        }
        catch (BadHttpRequestException e) { code = e.StatusCode switch { 429 => 4008, 404 => 4003, _ => 4002 }; }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { code = 1000; }
        catch (Exception e) when (InvalidPayload(e)) { code = 4002; }
        finally
        {
            lock (M_Gate)
            {
                peer.End(code);
                if (room != null && room.Peers.Remove(peer))
                {
                    if (room.Peers.Count == 0)
                    {
                        room.EmptyAt = Math.Max(Now, room.Expires - 21600 + 30) + 5;
                    }

                    if (peer.Name != null)
                    {
                        room.Broadcast(_revision => new { revision = _revision, type = "user_left", username = peer.Name, message = $"👈 {peer.Name}님이 시청방에서 퇴장하셨습니다." });
                        room.Presence();
                    }
                }
            }
            await writer;
        }
    }

}
