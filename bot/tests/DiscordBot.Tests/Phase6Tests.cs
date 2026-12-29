using Discord;
using Discord.Net.WebSockets;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class Phase6Tests
{
    private sealed class Socket : IWebSocketClient
    {
        public event Func<string, Task>? TextMessage;
        public event Func<byte[], int, int, Task>? BinaryMessage;
        public event Func<Exception, Task>? Closed;
        internal string? Host { get; private set; }
        internal Task FeedAsync(string _text) => TextMessage!(_text);
        internal Task BinaryAsync() => BinaryMessage!([1], 0, 1);
        public Task ConnectAsync(string _host)
        {
            Host = _host;
            return Task.CompletedTask;
        }
        internal int Writes { get; private set; }
        public Task SendAsync(byte[] _data, int _index, int _count, bool _isText) { Writes++; return Task.CompletedTask; }
        internal Task WelcomeAsync() => BinaryMessage!([0, 0, 1, 30, 0, 1], 1, 5);
        public Task DisconnectAsync(int _closeCode = 1000) => Closed!(new IOException());
        public void Dispose() { }
        public void SetHeader(string _key, string _value) { }
        public void SetCancelToken(CancellationToken _token) { }
    }

    private static string Frame(string _kind, int _s, object _data) =>
        JsonSerializer.Serialize(new { op = 0, t = _kind, s = _s, d = _data });

    private static string State(int _s, string? _channel, bool _muted = false, bool _bot = false) =>
        Frame("VOICE_STATE_UPDATE", _s, new
        {
            guild_id = "7",
            user_id = "1",
            channel_id = _channel,
            self_deaf = _muted,
            member = new { user = new { bot = _bot } }
        });

    [Fact]
    public async Task GatewayRecoveryKeepsFirstSignalAndCountsOnlyMainSocketAttemptsAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        var log = f.Log;
        var gateway = new Gateway(voice, log);
        using var socket = new GatewaySocket(new Socket(), gateway);
        var store = new IncidentStore(f.Root, 11, 22, f.Clock);
        log.Changed += store.Record;
        const string C_Host = "wss://gateway.invalid/?encoding=json";
        await socket.ConnectAsync(C_Host);
        await gateway.ReceiveAsync(Frame("READY", 1, new { session_id = "a" }));
        await gateway.SeedAsync([]);
        gateway.Disconnect(new Discord.WebSocket.GatewayReconnectException("Server requested a reconnect"));
        var first = Assert.Single(store.Snapshot()).Item;
        Assert.Equal("gateway_reconnect_requested", first.Code);
        Assert.Equal(0, first.Attempt);
        Assert.Contains("Discord 서버의 재접속 요청", Admin.Error(first, "").Embed.Description);
        await socket.ConnectAsync("wss://voice.invalid/?v=8");
        await socket.ConnectAsync(C_Host);
        gateway.Disconnect(new IOException("private"));
        await socket.ConnectAsync(C_Host);
        f.Clock.Advance(2);
        await gateway.ReceiveAsync(Frame("RESUMED", 2, new { }));
        var recovered = Assert.Single(new IncidentStore(f.Root, 11, 22, f.Clock).Snapshot()).Item;
        Assert.Equal(first.CorrelationId, recovered.CorrelationId);
        Assert.Equal(first.Code, recovered.Code);
        string body = Admin.Error(recovered, "").Embed.Description;
        Assert.Contains("기존 세션 재개", body);
        Assert.Contains("재접속 시도 2회", body);
        Assert.Contains("복구 소요 2.000초", body);
        Assert.DoesNotContain("1/1", body);
        gateway.Disconnect(new Discord.WebSocket.GatewayReconnectException("Server missed last heartbeat"));
        await socket.ConnectAsync(C_Host);
        await gateway.ReceiveAsync(Frame("READY", 1, new { session_id = "b" }));
        Assert.False(gateway.Live);
        await gateway.SeedAsync([]);
        var next = Assert.Single(store.Snapshot(), _r => _r.Item.CorrelationId != first.CorrelationId).Item;
        body = Admin.Error(next, "").Embed.Description;
        Assert.Contains("하트비트 응답 누락", body);
        Assert.Contains("새 세션 연결", body);
        Assert.Contains("재접속 시도 1회", body);
        await voice.StopAsync(default);
    }

    [Fact]
    public void GatewaySignalsUseTypedEvidenceAndNeverRenderRawReasons()
    {
        using var f = new Fixture();
        static WebSocketException Wrap(Exception _inner) => new(WebSocketError.ConnectionClosedPrematurely, "private", _inner);
        var closed = Wrap(new Discord.Net.WebSocketClosedException(4009, "private"));
        var reset = Wrap(Wrap(new IOException("private", new SocketException((int)SocketError.ConnectionReset))));
        var unknown = new Discord.WebSocket.GatewayReconnectException("private Server requested a reconnect");
        foreach (var (error, code, reason) in new (Exception, string, string)[]
        {
            (closed, "gateway_close_4009", "세션 시간 초과"),
            (reset, "gateway_socket_ConnectionReset", "연결 초기화"),
            (Wrap(new IOException()), "gateway_ws_ConnectionClosedPrematurely", "종료 절차 없이"),
            (unknown, "gateway_reconnect", "재접속 사유 미확인")
        })
        {
            var item = f.Log.Report(error, Operation.Gateway, Guid.NewGuid(), Recovery.First);
            Assert.Equal(code, item.Code);
            string body = Admin.Error(item, "").Embed.Description;
            Assert.Contains(reason, body);
            Assert.Contains(error.GetType().Name, body);
            Assert.DoesNotContain("private", body);
            Assert.DoesNotContain("private", JsonSerializer.Serialize(item));
            Assert.DoesNotContain("private", Admin.Error(item with { Code = "gateway_socket_private" }, "").Embed.Description);
        }
        Assert.Equal("internal", f.Log.Report(closed, Operation.Audio, Guid.NewGuid()).Code);
    }

    [Fact]
    public async Task ProviderAndReplayAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        var gateway = new Gateway(voice, f.Log);
        var raw = new Socket();
        using var socket = new GatewaySocket(raw, gateway);
        int received = 0;
        socket.TextMessage += _ => { received++; return Task.CompletedTask; };
        await socket.ConnectAsync("wss://gateway.invalid/?v=10&encoding=json&compress=zlib-stream");
        Assert.Equal("wss://gateway.invalid/?v=10&encoding=json", raw.Host);
        await raw.FeedAsync(Frame("READY", 40, new { session_id = "one" }));
        await raw.FeedAsync(State(41, "11"));
        await gateway.SeedAsync([]);
        var stream = gateway.Stream;
        Assert.Equal(64, stream!.Length);
        f.Clock.Advance(63);
        await raw.FeedAsync(State(42, "12"));
        await raw.FeedAsync(State(42, null));
        await raw.FeedAsync(State(41, null));
        Assert.Equal(42L, f.Db.Read(_db => _db.GetValue("SELECT sequence FROM v2_engagement_voice")));
        gateway.Disconnect();
        f.Clock.Advance(90);
        await raw.FeedAsync(State(43, "12", true));
        await raw.FeedAsync(Frame("RESUMED", 44, new { }));
        Assert.Equal(stream, gateway.Stream);
        f.Clock.Advance(100);
        await raw.FeedAsync(State(45, "12"));
        f.Clock.Advance(61);
        await raw.FeedAsync(State(46, null));
        Assert.Equal(124, f.Service.GetProfile(7, 1).Seconds);
        Assert.Equal(9, received);
        await raw.FeedAsync(Frame("READY", 1, new { session_id = "two" }));
        Assert.NotEqual(stream, gateway.Stream);
        await gateway.SeedAsync([]);
        await raw.FeedAsync(State(2, "9", _bot: true));
        await raw.FeedAsync(State(5, "9"));
        Assert.False(gateway.Live);
        await raw.FeedAsync(Frame("RESUMED", 6, new { }));
        Assert.False(gateway.Live);
        await raw.FeedAsync("broken");
        Assert.Equal(14, received);
        await raw.FeedAsync(Frame("READY", 1, new { session_id = "three" }));
        await gateway.SeedAsync([]);
        Assert.True(gateway.Live);
        await voice.StopAsync(default);
    }

    [Fact]
    public async Task DrainAndDisconnectRecoveryAsync()
    {
        var tasks = new InteractionTasks();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(tasks.Submit(() => wait.Task));
        var drained = tasks.DrainAsync();
        Assert.False(drained.IsCompleted);
        Assert.False(tasks.Submit(() => Task.CompletedTask));
        wait.SetResult();
        await drained;
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        var log = f.Log;
        List<Incident> events = [];
        log.Changed += events.Add;
        var gateway = new Gateway(voice, log);
        await gateway.ReceiveAsync(Frame("READY", 1, new { session_id = "a" }));
        await gateway.SeedAsync([]);
        gateway.Disconnect(new IOException());
        gateway.Disconnect(new IOException());
        await gateway.ReceiveAsync(Frame("RESUMED", 2, new { }));
        Assert.Equal(2, events.Count);
        Assert.Equal(events[0].CorrelationId, events[1].CorrelationId);
        Assert.Equal(Recovery.Recovered, events[1].State);
        await voice.StopAsync(default);
    }

    [Fact]
    public async Task SameGatewayTraceAsPythonAsync()
    {
        using var f = new Fixture();
        using var python = new Fixture();
        (int Tick, string Frame)[] trace = [
            (0, Frame("READY", 80, new { session_id = "same" })), (0, "seed"), (0, State(81, "2")),
            (42, State(82, "2", true)), (45, State(81, null)), (60, "disconnect"),
            (120, State(83, "3")), (130, Frame("RESUMED", 84, new { })),
            (210, State(85, null)), (210, State(85, null))
        ];
        string name = Path.Combine(python.Root.FullName, "gateway.json");
        await File.WriteAllTextAsync(name, JsonSerializer.Serialize(trace.Select(_p => new object[] { _p.Tick, _p.Frame })));
        InteropTests.Run(python.FileName, "gateway");
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        var gateway = new Gateway(voice, f.Log);
        await voice.StartAsync(default);
        var start = f.Clock.Now;
        foreach (var frame in trace)
        {
            f.Clock.Now = start.AddSeconds(frame.Tick);
            switch (frame.Frame)
            {
                case "seed": await gateway.SeedAsync([]); break;
                case "disconnect": gateway.Disconnect(); break;
                default: await gateway.ReceiveAsync(frame.Frame); break;
            }
        }
        List<bool> results = [];
        List<long[]> sent = [];
        foreach (var pair in new[] { (5, 2), (5, 2), (6, 99), (6, 2) })
        {
            results.Add(await f.Service.HandleMessageAsync(7, 1, pair.Item2, pair.Item1, "가각", start, false, default));
        }
        await f.Service.SetBirthdayAsync(42, 7, 1, (2, 29), default);
        for (int i = 0; i < 2; i++)
        {
            results.Add(await f.Service.NotifyAsync(7, (_guild, _channel, _users, _) =>
            {
                sent.Add([_guild, _channel, .. _users]);
                return Task.CompletedTask;
            }, default));
        }
        await voice.StopAsync(default);
        var expected = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(python.Root.FullName, "out.json")));
        var actual = JsonSerializer.SerializeToElement(new { results, sent, stream = gateway.Stream });
        Assert.True(JsonElement.DeepEquals(expected, actual));
        Assert.Equal(122, f.Service.GetProfile(7, 1).Seconds);
        Assert.Equal(python.Service.GetProfile(7, 1), f.Service.GetProfile(7, 1));
        foreach (var query in new[] { "SELECT group_concat(event_id||expires) FROM (SELECT * FROM v2_engagement_events ORDER BY event_id)",
            "SELECT day||status FROM v2_engagement_birthday", "SELECT count(*) FROM v2_engagement_voice", "SELECT level FROM users" })
        {
            Assert.Equal(python.Db.Read(_db => _db.GetValue(query)), f.Db.Read(_db => _db.GetValue(query)));
        }
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "state.json")));
        Assert.False(File.Exists(Path.Combine(python.Root.FullName, "state.json")));
    }

    [Fact]
    public async Task RepeatedWelcomeStopsBeforeSecondSendAndCannotReopenAsync()
    {
        var meter = new VoiceTrial();
        var raw = new Socket();
        using var socket = new GatewaySocket(raw, _ => Task.CompletedTask, meter);
        await socket.ConnectAsync("wss://voice.invalid/?v=8");
        var request = "{\"op\":31}"u8.ToArray();
        socket.BinaryMessage += (_, _, _) => socket.SendAsync(request, 0, request.Length, true);
        await raw.WelcomeAsync();
        await raw.FeedAsync("{\"op\":22}");
        await Assert.ThrowsAsync<InvalidDataException>(raw.WelcomeAsync);
        Assert.Equal(1, raw.Writes);
        Assert.True(meter.Blocked);
        Assert.Equal("30_30_2_1_0_0", meter.DaveFacts);
        await Assert.ThrowsAsync<IOException>(() => socket.ConnectAsync("wss://voice.invalid/?v=8"));
        var independent = new VoiceTrial();
        independent.Opening();
        independent.CheckDave(31, 29);
        Assert.False(independent.Blocked);
        for (int i = 0; i < 4; i++) { independent.CheckDave(26, 24); }
        Assert.Throws<InvalidDataException>(() => independent.CheckDave(26, 24));
    }

    [Fact]
    public async Task VoiceSocketIsOpaqueAsync()
    {
        using var f = new Fixture();
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        var gateway = new Gateway(voice, f.Log);
        var raw = new Socket();
        using var socket = new GatewaySocket(raw, gateway);
        int packets = 0;
        socket.BinaryMessage += (_, _, _) => { packets++; return Task.CompletedTask; };
        await socket.ConnectAsync("wss://voice.invalid/?v=8");
        await raw.FeedAsync(Frame("READY", 1, new { session_id = "not-gateway" }));
        await raw.BinaryAsync();
        Assert.Null(gateway.Stream);
        Assert.Equal(1, packets);
    }

    [Fact]
    public async Task ConcurrentRankingAndReplayAsync()
    {
        using var f = new Fixture();
        var results = await Task.WhenAll(Enumerable.Range(0, 240).Select(_i =>
            Task.Run(() => f.MessageAsync(_i % 120 + 1, _i % 12 + 1))));
        Assert.Equal(120, results.Count(_ok => _ok));
        Assert.Equal(Enumerable.Range(1, 10).Select(_i => (long)_i), f.Service.GetRanking(7).Select(_m => _m.User));
        Assert.All(f.Service.GetRanking(7), _m => Assert.Equal(60, _m.Xp));
        Assert.True(await f.MessageAsync(121, 1, 99));
        Assert.False(await f.MessageAsync(121, 1, 1));
        Assert.Equal(60, f.Service.GetProfile(7, 1).Xp);
    }

    [Fact]
    public async Task SimultaneousBirthdayClaimAsync()
    {
        using var f = new Fixture();
        await f.Service.SetBirthdayAsync(42, 7, 1, (2, 29), default);
        int sends = 0;
        Task<bool> NotifyAsync() => f.Service.NotifyAsync(7, (_, _, _, _) =>
        {
            Interlocked.Increment(ref sends);
            return Task.CompletedTask;
        }, default);
        f.Clock.Advance(-1);
        Assert.False(await NotifyAsync());
        f.Clock.Advance(1);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(NotifyAsync)));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(21599, true, false)]
    [InlineData(21600, false, false)]
    [InlineData(89999, false, false)]
    [InlineData(90000, false, true)]
    public void PolicyEvidence(int _age, bool _deploy, bool _alarm)
    {
        const long C_Now = 1800000000;
        var json = JsonSerializer.Serialize(new
        {
            attempted = C_Now - 50,
            data = C_Now - _age,
            verified = C_Now - 99,
            due = C_Now + 250,
            daily = false,
            status = "waiting",
            phase = "publish"
        });
        var state = Backup.Read(json, C_Now, C_Now, C_Now + 500, true);
        Assert.Contains("게시 실패", state.Result);
        Assert.Contains("예약", state.Retry);
        Assert.Equal(_deploy, state.Deployment == "시간 조건 충족");
        Assert.Equal(_alarm, state.Goal.Contains("초과"));
        Assert.NotEqual("미확인", state.Next);
        Assert.Equal(Backup.Unknown, Backup.Read(json, C_Now - 61, C_Now, C_Now + 500, true));
        Assert.Equal(Backup.Unknown, Backup.Read("bad", C_Now, C_Now, null, false));
        Assert.Equal("미확인", Backup.Read("{}", C_Now, C_Now, null, false).Goal);
    }

    [Fact]
    public void PanelClaimSurvivesRestart()
    {
        using var f = new Fixture();
        var store = new PanelStore(f.Root, 12);
        var pending = store.Claim();
        var restarted = new PanelStore(f.Root, 12);
        Assert.Equal(pending, restarted.Read());
        Assert.Throws<InvalidOperationException>(() => restarted.Claim());
        Assert.Throws<InvalidOperationException>(() => restarted.Published(new string('b', 24), 11));
        Assert.Throws<InvalidDataException>(() => new PanelStore(f.Root, 13).Read());
        var card = Admin.Panel("bot", Backup.Unknown, null, null, true, _nonce: pending.Nonce);
        Assert.Equal(pending.Nonce, PanelStore.Generation(card.Embed.Footer?.Text));
        Assert.Null(PanelStore.Generation(card.Embed.Footer?.Text + "x"));
        restarted.Published(pending.Nonce, 13);
        Assert.Equal(13UL, store.Read()?.Message);
        Assert.Throws<InvalidOperationException>(() => store.Published(pending.Nonce, 14));
        InteropTests.Run(f.FileName, "panel");
    }

    [Fact]
    public void PanelScopeAndOwnership()
    {
        var card = Admin.Panel("manual", Backup.Unknown, true, false, true);
        Assert.Contains("차단", card.Embed.Fields[0].Value);
        Assert.Equal("미확인", card.Embed.Fields[1].Value);
        var menu = card.Components!.Components.OfType<ActionRowComponent>().SelectMany(_x => _x.Components).OfType<SelectMenuComponent>().Single();
        Assert.Equal(new[] { "Discord Bot", "백업", "업데이트", "수동 요청" }, menu.Options.Select(_x => _x.Label));
        string[] ids = ["ops:v2:service", "ops:v2:update", "ops:v2:restart", "ops:v2:backup", "ops:v2:refresh"];
        Assert.True(Panel.IsPanel(1, 1, card.Embed.Title, ids));
        Assert.False(Panel.IsPanel(2, 1, card.Embed.Title, ids));
        Assert.False(Panel.IsPanel(1, 1, card.Embed.Title, ids.Skip(1)));
        Assert.False(Panel.IsPreviousPanel(1, 1, "🛠️ 서비스 상태 제어판", card.Components.Components));
        var oldMenu = new SelectMenuBuilder().WithCustomId("ops:v2:service");
        foreach (var key in new[] { "bot", "watch", "salary", "status", "study", "cloudflared", "backup", "update", "manual" })
        { oldMenu.AddOption(key, key); }
        MessageComponent Build(bool _locked) => new ComponentBuilder().WithSelectMenu(oldMenu)
            .WithButton("refresh", "ops:v2:refresh", row: 1).WithButton("restart", "ops:v2:restart", row: 1, disabled: _locked)
            .WithButton("update", "ops:v2:update", row: 1, disabled: true).WithButton("backup", "ops:v2:backup", row: 1, disabled: true).Build();
        const string C_Title = "🛠️ 서비스 상태 제어판";
        Assert.True(Panel.IsPreviousPanel(1, 1, C_Title, Build(true).Components));
        Assert.False(Panel.IsPreviousPanel(2, 1, C_Title, Build(true).Components));
        Assert.False(Panel.IsPreviousPanel(1, 1, "다른 패널", Build(true).Components));
        Assert.False(Panel.IsPreviousPanel(1, 1, C_Title, Build(false).Components));
    }

    [Fact]
    public void RecheckAndExpire()
    {
        var clock = new Clock();
        var receipts = new Receipts(clock);
        var then = clock.Now;
        bool Authorize(ulong _master = 1, ulong _target = 2, ulong _bot = 3, ulong _message = 4) =>
            Panel.Authorized(1, _master, 2, _target, 3, _bot, 4, _message, clock.Now, then.AddSeconds(60));
        Assert.True(Authorize());
        Assert.False(Authorize(2));
        Assert.False(Authorize(_target: 3));
        Assert.False(Authorize(_bot: 1));
        Assert.False(Authorize(_message: 5));
        Assert.True(receipts.Claim(1, then));
        Assert.False(receipts.Claim(1, then));
        clock.Advance(60);
        Assert.False(Authorize());
        Assert.False(receipts.Claim(2, then));
    }

    [Fact]
    public void ConfirmationIsPrivateAndSingleUse()
    {
        var clock = new Clock();
        var simulation = new Simulation(clock);
        var first = simulation.Begin("ops:v2:update", 31)!;
        Assert.Null(simulation.Begin("ops:v2:restart", 31));
        Assert.Equal(Admin.C_Denied, simulation.Finish(first.CustomId, 31, "확인", false, false));
        Assert.Equal(Admin.C_Expired, simulation.Finish(first.CustomId, 32, "확인", true, false));
        Assert.Contains("차단", simulation.Finish(first.CustomId, 31, "확인", true, true));
        Assert.Equal(Admin.C_Expired, simulation.Finish(first.CustomId, 31, "확인", true, false));
        var stale = simulation.Begin("ops:v2:restart", 31)!;
        clock.Advance(60);
        Assert.Equal(Admin.C_Expired, simulation.Finish(stale.CustomId, 31, "확인", true, false));
        var fresh = simulation.Begin("ops:v2:restart", 31)!;
        Assert.Contains("실제 실행 없음", simulation.Finish(fresh.CustomId, 31, "확인", true, false));
    }

    [Fact]
    public void SeparateControlEvidence()
    {
        var blocked = Evidence.Parse("""{"observed":123,"watch_python_protected":true,"manual_pending":false}""", 124);
        Assert.True(blocked.Blocked);
        Assert.False(blocked.Pending);
        Assert.Equal(Backup.Unknown, blocked.Backup);
        Assert.Null(Evidence.Parse("""{"observed":123,"watch_python_protected":false}""", 184).Blocked);
    }

    [Fact]
    public void StagesKeepFailureAndIdentity()
    {
        using var f = new Fixture();
        var log = f.Log;
        List<Incident> events = [];
        log.Changed += events.Add;
        var first = log.Report(new TimeoutException(), Operation.Watch, Guid.NewGuid(), Recovery.First, 1, 3, Guid.NewGuid());
        log.Transition(first, Recovery.Scheduled, 1);
        log.Transition(first, Recovery.Retrying, 2);
        var last = log.Transition(first, Recovery.Recovered, 2);
        Assert.Equal(4, events.Count);
        Assert.All(events, _x => Assert.Equal(first.CorrelationId, _x.CorrelationId));
        Assert.Equal(first.Causes, last.Causes);
        Assert.Equal(first.WorkId, last.WorkId);
        Assert.Contains("복구", Admin.Error(last).Embed.Title);
    }

    [Fact]
    public void SafeCardsAndHttp()
    {
        using var f = new Fixture();
        var log = f.Log;
        var id = Guid.NewGuid();
        var item = log.Report(new HttpRequestException("token", null, HttpStatusCode.Forbidden), Operation.Watch, id);
        Assert.Equal("http_403", item.Code);
        Assert.Equal("transport", log.Report(new HttpRequestException("403"), Operation.Watch, id).Code);
        Assert.Equal("tool_exit", log.Report(new ToolFailure(), Operation.Audio, id).Code);
        Assert.Equal("tool_text_403_unconfirmed", log.Report(new ToolFailure(true), Operation.Audio, id).Code);
        Assert.DoesNotContain("token", Admin.Detail(item));
        Assert.Single(Admin.DetailView(item).Components);
        Assert.Equal(7, Enum.GetValues<Recovery>().Select(Admin.Stage).Distinct().Count());
    }

    [Fact]
    public async Task AudioPermissionsAndCancelAsync()
    {
        Assert.True(Audio.CanJoin(true, true, true));
        Assert.False(Audio.CanJoin(false, true, true));
        Assert.False(Audio.CanJoin(true, false, true));
        Assert.False(Audio.CanJoin(true, true, false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Audio.ToneAsync(Stream.Null, new CancellationToken(true)));
    }

    private sealed class Control(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage _request, CancellationToken _token) =>
            _respond(_request, _token);
    }

    [Fact]
    public async Task UnknownCreateIsCompensatedAsync()
    {
        List<string> calls = [];
        var handler = new Control(async (_req, _token) =>
        {
            calls.Add(_req.RequestUri!.Segments.Last());
            Assert.True(_req.Headers.Contains("X-Watch-Signature"));
            using var doc = JsonDocument.Parse(await _req.Content!.ReadAsStringAsync(_token));
            Assert.Equal("event", doc.RootElement.GetProperty("data").GetProperty("operation").GetString());
            if (calls.Count == 1)
            {
                throw new TaskCanceledException();
            }
            var correlation = doc.RootElement.GetProperty("correlation").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { correlation, data = new { } }))
            };
        });
        using var watch = new Watch(new("http://127.0.0.1:39752"), new string('k', 32), TimeProvider.System, handler);
        await Assert.ThrowsAsync<TimeoutException>(() => watch.InviteAsync(new(1, 2, "event", 3),
            (_, _, _) => throw new InvalidOperationException(), (_, _) => Task.CompletedTask, default));
        Assert.Equal(new[] { "create", "abort" }, calls);
    }

    [Theory]
    [InlineData("https://outside.invalid")]
    [InlineData("http://localhost:39752")]
    [InlineData("http://127.0.0.1:39752/other")]
    public void RejectControlOrigins(string _url) => Assert.Throws<ArgumentException>(() =>
        new Watch(new(_url), new string('k', 32), TimeProvider.System));
}
