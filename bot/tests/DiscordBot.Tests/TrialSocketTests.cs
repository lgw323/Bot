using Discord;
using Discord.Net.Rest;
using Discord.Net.WebSockets;
using Discord.WebSocket;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Headers = System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, System.Collections.Generic.IEnumerable<string>>>;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    // All transports are in memory, including REST on login and the Gateway handshake.
    private sealed class Wire(TestServer _site) : IWebSocketClient, IRestClient
    {
        internal ulong? OtherGuild { get; init; }
        internal List<string> Reads { get; } = [];
        public event Func<string, Task>? TextMessage;
        public event Func<byte[], int, int, Task> BinaryMessage { add { } remove { } }
        public event Func<Exception, Task> Closed { add { } remove { } }
        internal TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task FeedAsync(object _frame) => TextMessage!(JsonSerializer.Serialize(_frame));
        public void SetCancelToken(CancellationToken _token) { }
        public void SetHeader(string _key, string _value) { }
        public Task ConnectAsync(string _host)
        {
            Open.TrySetResult();
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(int _closeCode = 1000) => Task.CompletedTask;
        internal int Leaves { get; private set; }
        public Task SendAsync(byte[] _data, int _index, int _count, bool _isText)
        {
            if (_isText)
            {
                using var frame = JsonDocument.Parse(_data.AsMemory(_index, _count));
                if (frame.RootElement.GetProperty("op").GetInt32() == 4 &&
                    frame.RootElement.GetProperty("d").GetProperty("channel_id").ValueKind == JsonValueKind.Null)
                { Leaves++; }
            }
            return Task.CompletedTask;
        }
        public void Dispose() { }

        internal bool Private { get; init; }
        internal bool ProductionPresent { get; init; }
        internal int HiddenCode { get; init; }
        internal bool Samples { get; init; }
        internal bool Codex { get; init; }
        internal JsonNode? Mentions { get; private set; }
        internal string? Content { get; private set; }
        private ulong Destination => _site.LiveSite ? _site.PanelChannel : Codex ? _site.Codex : _site.AdminChannel;
        internal bool RateLimited { get; private set; }
        internal bool WrongOwner { get; set; }
        internal bool ImagePermission { get; init; }
        internal bool RejectImage { get; set; }
        internal bool LosePost { get; set; }
        internal bool LoseReportEdit { get; set; }
        internal JsonObject? LastReport { get; private set; }
        private ulong M_AttachmentId = 900000000000000000;
        internal List<long> FileSizes { get; } = [];
        internal List<string> Files { get; } = [];
        internal bool EmbeddedOnly { get; set; }
        internal bool OmitTrend { get; set; }
        internal int Uploads { get; private set; }
        internal bool HasPanelImage => M_Rows.Values.Any(_r => _r["components"]?.ToJsonString().Contains("attachment://panel-", StringComparison.Ordinal) == true);
        internal int Creates { get; private set; }
        internal int Edits { get; private set; }
        internal int Deletes { get; private set; }
        private readonly Dictionary<string, JsonObject> M_Rows = [];
        internal bool Global { get; init; }
        private string GuildPath => Global ? $"applications/{_site.App}/commands" : $"applications/{_site.App}/guilds/{_site.Guild}/commands";
        private string PostPath => $"channels/{Destination}/messages";

        internal void SeedPythonPanel(DirectoryInfo _root)
        {
            const ulong C_Id = 1400000000000000999;
            var store = new PanelStore(_root, Destination);
            var entry = store.Claim();
            store.Published(entry.Nonce, C_Id);
            var menu = new
            {
                type = 3,
                custom_id = "ops:v2:service",
                options = new[] { "bot", "watch", "salary", "status", "study", "cloudflared", "backup", "update", "manual" }
                    .Select(_key => new { label = _key, value = _key })
            };
            var buttons = new[] { "refresh", "restart", "update", "backup" }.Select(_action =>
                new { type = 2, style = 2, label = _action, custom_id = "ops:v2:" + _action, disabled = _action != "refresh" });
            M_Rows[PostPath + "/" + C_Id] = JsonSerializer.SerializeToNode(new
            {
                id = C_Id.ToString(),
                channel_id = Destination.ToString(),
                author = User(_site.App),
                timestamp = DateTimeOffset.UtcNow,
                type = 0,
                content = "",
                attachments = Array.Empty<object>(),
                mentions = Array.Empty<object>(),
                mention_roles = Array.Empty<string>(),
                embeds = new[] { new { title = "🛠️ 서비스 상태 제어판", type = "rich", footer = new { text = "읽기 전용 · 패널: " + entry.Nonce } } },
                components = new object[] { new { type = 1, components = new[] { menu } }, new { type = 1, components = buttons } }
            })!.AsObject();
        }

        private static Task<RestResponse> ReplyAsync(object _data) =>
            Task.FromResult(new RestResponse(HttpStatusCode.OK, [], new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(_data))));

        public Task<RestResponse> SendAsync(string _method, string _endpoint, string _json, CancellationToken _cancelToken,
            bool _headerOnly, string _reason, Headers _requestHeaders)
        {
            Assert.True(Samples);
            var path = _endpoint.Split('?')[0];
            var data = JsonNode.Parse(_json)!.AsObject();
            bool report = _json.Contains("panel:latest", StringComparison.Ordinal) && data["components"]?[0]?["type"]?.ToString() == "17";
            if (report)
            {
                LastReport = data.DeepClone().AsObject();
                Assert.True((data["flags"]!.GetValue<int>() & 32768) != 0);
                Assert.Null(data["content"]);
                Assert.True(data["embeds"]?.AsArray().Count is null or 0);
                Assert.NotNull(data["allowed_mentions"]);
                foreach (string key in new[] { "parse", "users", "roles" })
                {
                    Assert.True(data["allowed_mentions"]![key]?.AsArray().Count is null or 0);
                }
                var parts = Assert.Single(data["components"]!.AsArray())!["components"]!.AsArray();
                Assert.Equal("1", parts.Last()!["type"]!.ToString());
                Assert.Equal("panel:latest", Assert.Single(parts.Last()!["components"]!.AsArray())!["custom_id"]!.ToString());
                Assert.InRange(parts.Count + 2, 1, 40);
                var text = parts.Where(_p => _p!["type"]!.ToString() == "10").Select(_p => _p!["content"]!.ToString()).ToArray();
                Assert.InRange(text.Sum(_s => _s.Length), 1, 4000);
                Assert.StartsWith("## ", text[0]);
                Assert.EndsWith("\n```", text[^2]);
                Assert.Equal(6, text[^2].Count(_c => _c == '`'));
                Assert.StartsWith("-# ", text[^1]);
            }
            if (data["attachments"] is JsonArray attachments)
            {
                for (int i = 0; i < attachments.Count; i++)
                {
                    var file = attachments[i]!;
                    if (file["filename"] == null || ulong.Parse(file["id"]!.ToString()) >= 1000)
                    {
                        var existing = M_Rows[path]["attachments"]!.AsArray().Single(_a =>
                            _a!["id"]!.ToString() == file["id"]!.ToString())!;
                        // V2 attachment:// references require both fields, even for a retained snowflake.
                        if (data["flags"]?.ToString() == "32768")
                        {
                            Assert.Equal(existing["filename"]!.ToString(), file["filename"]?.ToString());
                        }
                        attachments[i] = existing.DeepClone();
                    }
                    else
                    {
                        file["id"] = (++M_AttachmentId).ToString();
                        file["size"] = 1000;
                        file["url"] = "https://local.invalid/" + file["filename"];
                        file["proxy_url"] = file["url"]!.ToString();
                    }
                }
            }
            if (Codex) { Mentions = data["allowed_mentions"]?.DeepClone(); Content = data["content"]?.ToString(); }
            foreach (string key in data.Where(_p => _p.Value == null || _p.Key is "message_reference" or "allowed_mentions").Select(_p => _p.Key).ToArray())
            {
                data.Remove(key);
            }
            if (_method == "PATCH")
            {
                var row = M_Rows[path];
                bool music = Private && row["channel_id"]?.ToString() == _site.Music.ToString();
                Assert.Equal((music ? $"channels/{_site.Music}/messages" : PostPath) + "/" + row["id"], path);
                foreach (var field in data)
                {
                    row[field.Key] = field.Value?.DeepClone();
                }
                Edits++;
                if (report && LoseReportEdit) { LoseReportEdit = false; throw new IOException("lost edit"); }
                return ReplyAsync(row);
            }
            Assert.Equal("POST", _method);
            if (path == GuildPath && Creates == 5 && !RateLimited)
            {
                RateLimited = true;
                var error = new { message = "rate limit", retry_after = 0.1, global = false };
                return Task.FromResult(new RestResponse(HttpStatusCode.TooManyRequests,
                    new Dictionary<string, string> { ["Retry-After"] = "1" },
                    new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(error))));
            }
            ulong id = 1400000000000000000UL + (ulong)++Creates;
            if (path == GuildPath)
            {
                if (Global) { Assert.DoesNotContain("시험-", data["name"]!.ToString()); }
                else { Assert.StartsWith("시험-", data["name"]!.ToString()); }
                data["application_id"] = _site.App.ToString();
                if (!Global) { data["guild_id"] = _site.Guild.ToString(); }
                data["version"] = id.ToString();
                data["type"] = 1;
            }
            else
            {
                bool music = _site.Combined && path == $"channels/{_site.Music}/messages";
                if (!music) { Assert.Equal(PostPath, path); }
                data["channel_id"] = (music ? _site.Music : Destination).ToString();
                data["author"] = JsonSerializer.SerializeToNode(User(_site.App));
                data["timestamp"] = DateTimeOffset.UtcNow;
                data["type"] = 0;
                data["attachments"] ??= new JsonArray();
                data["mentions"] = new JsonArray();
                data["mention_roles"] = new JsonArray();
            }
            data["id"] = id.ToString();
            M_Rows.Add(path + "/" + id, data);
            if (LosePost) { LosePost = false; throw new IOException("lost response"); }
            return ReplyAsync(data);
        }
        public Task<RestResponse> SendAsync(string _method, string _endpoint, IReadOnlyDictionary<string, object> _multipartParams,
            CancellationToken _cancelToken, bool _headerOnly, string _reason, Headers _requestHeaders)
        {
            Assert.StartsWith(PostPath, _endpoint);
            if (_multipartParams.ContainsKey("files[0]"))
            {
                Uploads++;
                var payload = JsonNode.Parse((string)_multipartParams["payload_json"])!;
                foreach (var attachment in payload["attachments"]!.AsArray())
                {
                    if (attachment!["filename"] is { } name && _multipartParams.ContainsKey($"files[{attachment["id"]}]"))
                    {
                        Assert.DoesNotContain(ChannelRest.C_Keep, name.ToString());
                        var part = _multipartParams[$"files[{attachment["id"]}]"];
                        // MultipartFile is internal in the pinned Discord.Net.Rest package.
                        var stream = Assert.IsAssignableFrom<Stream>(part.GetType().GetProperty("Stream")!.GetValue(part));
                        FileSizes.Add(stream.Length);
                        Files.Add(name.ToString());
                    }
                }
                if (RejectImage)
                {
                    return Task.FromResult(new RestResponse(HttpStatusCode.Forbidden, [],
                        new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { code = 50013, message = "forbidden" }))));
                }
            }
            return SendAsync(_method, _endpoint, (string)_multipartParams["payload_json"], _cancelToken, _headerOnly, _reason, _requestHeaders);
        }

        public Task<RestResponse> SendAsync(string _method, string _endpoint, CancellationToken _cancelToken,
            bool _headerOnly, string _reason, Headers _requestHeaders)
        {
            string path = _endpoint.Split('?')[0];
            if (_method == "DELETE" && Samples)
            {
                Assert.True(M_Rows.Remove(path));
                Deletes++;
                return Task.FromResult(new RestResponse(HttpStatusCode.NoContent, [], Stream.Null));
            }
            Assert.Equal("GET", _method);
            if (HiddenCode != 0 && (path == $"channels/{_site.Codex}" || path == $"channels/{_site.ProductionLog}"))
            {
                var status = HiddenCode == 50001 ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound;
                return Task.FromResult(new RestResponse(status, [],
                    new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { code = HiddenCode, message = "blocked" }))));
            }
            if (Codex && path == $"channels/{_site.Codex}") { return ReplyAsync(Channel(_site.Codex, true)); }
            if (_site.Combined && path == $"channels/{_site.Music}/messages")
            { return ReplyAsync(M_Rows.Where(_p => _p.Key.StartsWith(path + "/", StringComparison.Ordinal)).Select(_p => _p.Value).ToArray()); }
            if (_site.Combined && path.StartsWith($"channels/{_site.Music}/messages/", StringComparison.Ordinal))
            { return ReplyAsync(M_Rows[path]); }
            if (_site.Combined && path.EndsWith("/emojis", StringComparison.Ordinal))
            { return ReplyAsync(new { items = Array.Empty<object>() }); }
            if (Samples && path == GuildPath)
            {
                return ReplyAsync(M_Rows.Where(_p => _p.Key.StartsWith(GuildPath + "/")).Select(_p => _p.Value).ToArray());
            }
            if (Samples && path == PostPath)
            {
                return ReplyAsync(M_Rows.Where(_p => _p.Key.StartsWith(PostPath + "/")).Select(_p => _p.Value).ToArray());
            }
            if (Samples && path.StartsWith(PostPath + "/"))
            {
                if (!M_Rows.ContainsKey(path))
                {
                    return Task.FromResult(new RestResponse(HttpStatusCode.NotFound, [],
                        new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { code = 10008, message = "Unknown Message" }))));
                }
                var result = M_Rows[path].DeepClone();
                if (EmbeddedOnly)
                {
                    var files = result["attachments"]!.AsArray();
                    var rows = result["components"]!.AsArray();
                    if (rows[0]!["type"]!.GetValue<int>() == 17) { rows = rows[0]!["components"]!.AsArray(); }
                    foreach (var media in rows.Where(_r => _r!["items"] != null))
                    {
                        var image = media!["items"]![0]!["media"]!;
                        var name = image["url"]!.ToString().Split('/').Last();
                        var id = files.Single(_f => _f!["filename"]!.ToString() == name)!["id"];
                        image["url"] = $"https://cdn.discordapp.com/attachments/{Destination}/{id}/{name}?ex=test";
                    }
                    files.Clear();
                    // Discord omits default=false from unselected options on readback.
                    foreach (var row in rows.Where(_r => _r!["components"] != null))
                    {
                        foreach (var control in row!["components"]!.AsArray())
                        {
                            if (control!["options"] is not { } options) { continue; }
                            foreach (var option in options.AsArray())
                            {
                                if (option!["default"]?.GetValue<bool>() == false) { option.AsObject().Remove("default"); }
                            }
                        }
                    }
                }
                if (OmitTrend)
                {
                    var files = result["attachments"]!.AsArray();
                    foreach (var item in files.Where(_a => !_a!["filename"]!.ToString().StartsWith("panel-", StringComparison.Ordinal)).ToList())
                    { files.Remove(item); }
                }
                if (WrongOwner)
                {
                    result["author"] = JsonSerializer.SerializeToNode(User(_site.App + 1));
                }
                return ReplyAsync(result);
            }
            if (Private && path == $"channels/{_site.General}/messages") { return ReplyAsync(Array.Empty<object>()); }
            if (Private && !ProductionPresent && path.EndsWith("/members/" + _site.Production, StringComparison.Ordinal))
            {
                return Task.FromResult(new RestResponse(HttpStatusCode.NotFound, [],
                    new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { code = 10007, message = "Unknown Member" }))));
            }
            Reads.Add(_endpoint);
            var app = new { id = _site.App, name = "trial", description = "", bot_public = false };
            object reply = _endpoint.Split('?')[0] switch
            {
                var p when p.EndsWith("oauth2/applications/@me") || p.EndsWith("applications/@me") => app,
                var p when p.EndsWith("users/@me/guilds") => new[] { new { id = OtherGuild ?? _site.Guild, name = "trial", permissions = "0" } },
                var p when _site.LiveSite && p.EndsWith("guilds/" + _site.AdminGuild) => TwoGuilds(this, _site)["guilds"]![1]!,
                var p when p.EndsWith("guilds/" + _site.Guild) => JsonSerializer.SerializeToElement(Ready()).GetProperty("guilds")[0],
                var p when p.EndsWith("/commands") => Array.Empty<object>(),
                var p when (Private || Codex) && p.EndsWith("/members/" + _site.Master) => new
                {
                    user = new { id = _site.Master, username = "owner", bot = false, discriminator = "0001" },
                    roles = Array.Empty<string>()
                },
                var p when p.EndsWith("/members/" + _site.Production) => new { user = User(_site.Production), roles = Array.Empty<string>() },
                _ => throw new InvalidOperationException("unexpected endpoint " + _endpoint)
            };
            return Task.FromResult(new RestResponse(HttpStatusCode.OK, [], new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(reply))));
        }
        internal static object User(ulong _id) => new { id = _id, username = "trial", bot = true, discriminator = "0001" };

        internal object Channel(ulong _id, bool _visible = false)
        {
            bool hidden = _id == _site.ProductionLog || _id == _site.Codex;
            bool category = _id == _site.Category;
            return new
            {
                id = _id,
                guild_id = _site.Guild,
                name = "trial",
                type = category ? 4 : _site.IsVoice(_id) ? 2 : 0,
                parent_id = hidden || category ? (ulong?)null : _site.Category,
                permission_overwrites = new[]
                {
                    new { id = _site.Guild, type = 0, allow = "0", deny = _site.Run?.Options.Personal == true && !hidden && _id != _site.AdminChannel ? "0" : "1024" },
                    new { id = _site.App, type = 1, allow = hidden && !_visible ? "0" : Private || _id == Destination && ImagePermission ? "3263488" : "3230720", deny = "0" },
                    new { id = _site.Master, type = 1, allow = "1024", deny = "0" }
                }
            };
        }
        internal object Ready() => new
        {
            user = User(_site.App),
            application = new { id = _site.App, flags = 0 },
            private_channels = Array.Empty<object>(),
            session_id = "synthetic",
            v = 10,
            resume_gateway_url = "wss://local.invalid",
            guilds = new[] { new
            {
                id = _site.Guild, name = "trial", preferred_locale = "ko", owner_id = _site.Master, member_count = _site.Run?.Options.Personal == true ? 3 : 2,
                roles = new[] { new { id = _site.Guild, name = "@everyone", permissions = "0" } },
                members = new[] { new { user = User(_site.App), roles = Array.Empty<string>() } },
                channels = new[] { _site.Category, _site.General, _site.Music, _site.AdminChannel, _site.VoiceChannel,
                    _site.MoveChannel, _site.Codex, _site.ProductionLog }.Where(_id => !Private || _site.Run?.Options.Personal == true && HiddenCode == 0 || _id != _site.Codex && _id != _site.ProductionLog).Select(_id => Channel(_id, Codex && _id == _site.Codex)),
                emojis = Array.Empty<object>(), features = Array.Empty<string>(), voice_states = Array.Empty<object>(),
                guild_scheduled_events = Array.Empty<object>(), presences = Array.Empty<object>(), threads = Array.Empty<object>(), stickers = Array.Empty<object>()
            }}
        };
    }

    private static string InspectionInput(bool _register = false)
    {
        var site = TestServer.Parse(Config());
        return JsonSerializer.Serialize(new
        {
            site.App,
            site.Guild,
            site.General,
            site.Music,
            site.AdminChannel,
            site.VoiceChannel,
            site.MoveChannel,
            site.Secret,
            Register = _register
        });
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("orphan")]
    [InlineData("held")]
    public async Task EmptyChannelAfterResumeAsync(string _mode)
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => wire,
            AlwaysDownloadDefaultStickers = false,
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates
        });
        await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int sequence = 1;
            Task StateAsync(ulong _id, ulong? _channel) => wire.FeedAsync(new
            {
                op = 0,
                s = ++sequence,
                t = "VOICE_STATE_UPDATE",
                d = new
                {
                    guild_id = site.Guild,
                    user_id = _id,
                    channel_id = _channel,
                    session_id = "synthetic",
                    member = new { user = new { id = _id, username = "trial", bot = _id == site.App, discriminator = "0001" }, roles = Array.Empty<string>() },
                    deaf = false,
                    mute = false,
                    self_deaf = false,
                    self_mute = false,
                    suppress = false
                }
            });
            await StateAsync(site.App, site.VoiceChannel);
            await StateAsync(site.Master, site.VoiceChannel);
            var guild = client.GetGuild(site.Guild);
            using var f = new Fixture();
            using var cache = new MediaCache(f.Root);
            bool safe = true;
            await using var output = new MusicOutput(guild, new(), new(new(""), cache, true), () => safe);
            var saved = MusicTests.S_Empty with { Voice = _mode == "orphan" ? null : (long)site.VoiceChannel, Status = "복원" };
            if (_mode == "held")
            { saved = saved with { Current = MusicTests.S_Song, Session = "held", Queue = [MusicTests.S_Song], Paused = true }; }
            await using var player = new MusicPlayer(saved, new(f.Db), f.Log, (_, _, _, _) => throw new InvalidOperationException(), output.PlayAsync, output.SendAsync);
            async Task TickAsync(int _seconds)
            {
                f.Clock.Advance(_seconds);
                await output.LeaveEmptyAsync(player, f.Clock);
            }
            await TickAsync(0);
            await TickAsync(5);
            await StateAsync(site.Master, null);
            await TickAsync(0);
            await TickAsync(1);
            await StateAsync(site.Master, site.VoiceChannel);
            await TickAsync(2);
            await StateAsync(site.Master, null);
            await TickAsync(0);
            await TickAsync(1);
            Assert.Equal(0, wire.Leaves);
            await TickAsync(1);
            Assert.Equal(1, wire.Leaves);
            if (_mode == "held")
            {
                Assert.True(player.Halted);
                Assert.Equal(saved with { Status = "일시정지" }, player.State);
            }
            else { Assert.Null(player.State.Voice); }
            await TickAsync(5);
            Assert.Equal(1, wire.Leaves);
            await TickAsync(1);
            Assert.Equal(2, wire.Leaves);
            await TickAsync(6);
            await TickAsync(59);
            Assert.Equal(3, wire.Leaves);
            await TickAsync(1);
            Assert.Equal(4, wire.Leaves);
            await StateAsync(site.App, null);
            await TickAsync(61);
            Assert.Equal(4, wire.Leaves);
            await StateAsync(site.App, site.VoiceChannel);
            await TickAsync(0);
            await StateAsync(site.App, site.MoveChannel);
            await TickAsync(3);
            safe = false;
            await TickAsync(3);
            Assert.Equal(4, wire.Leaves);
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }

    [Fact]
    public async Task BirthdayWireAsync()
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, Codex = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => wire,
            AlwaysDownloadDefaultStickers = false
        });
        await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var channel = (IMessageChannel)client.GetChannel(site.Codex);
            foreach (bool enabled in new[] { true, false })
            {
                await DiscordCommunity.CelebrateAsync(channel, [1, 2], _id => new(_id, "@here <@&3>"), null, false,
                    () => true, default, _everyone: () => enabled);
                Assert.Equal(enabled ? "@everyone" : "", wire.Content ?? "");
                Assert.NotNull(wire.Mentions);
                var parse = wire.Mentions["parse"]?.AsArray();
                if (enabled) { Assert.Equal("everyone", Assert.Single(parse!)!.ToString()); }
                else { Assert.True(parse?.Count is null or 0); }
                Assert.True(wire.Mentions["users"]?.AsArray().Count is null or 0);
                Assert.True(wire.Mentions["roles"]?.AsArray().Count is null or 0);
            }
            Assert.Equal(2, wire.Creates);
            Assert.Equal(0, wire.Edits);
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }

    [Fact]
    public async Task GlobalCommandWireIsInMemoryAsync()
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, Global = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => wire
        });
        await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(site.App, client.CurrentUser.Id);
            Assert.Equal(site.App, (await client.GetApplicationInfoAsync()).Id);
            var sync = new Registration();
            var options = new RequestOptions { Timeout = 5000, RetryMode = RetryMode.RetryRatelimit };
            Task SyncAsync() => sync.SyncAsync(site.App, null,
                async () => (await client.Rest.GetGlobalApplicationCommands(options: options)).Select(Registration.Remote.Read).ToArray(),
                async _cmd => Registration.Remote.Read(await client.Rest.CreateGlobalCommand(_cmd, options)));
            await SyncAsync();
            await SyncAsync();
            Assert.Equal(8, wire.Creates);
            Assert.True(wire.RateLimited);
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }

    [Fact]
    public void InspectionIsSeparate()
    {
        var input = InspectionInput();
        var site = TestServer.ReadOnly(input);
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(input));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.ReadOnly(Config()));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.ReadOnly(InspectionInput(true)));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.ReadOnly(input.Replace(site.MoveChannel.ToString(), site.General.ToString())));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.ReadOnly(input.Replace(site.App.ToString(), "200000000000000001")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InspectionUsesOnlyMetadataAsync(bool _other)
    {
        var site = TestServer.ReadOnly(InspectionInput());
        var wire = new Wire(site) { OtherGuild = _other ? site.Guild + 20 : null };
        var config = Inspection.Config();
        Assert.Equal(GatewayIntents.Guilds, config.GatewayIntents);
        config.RestClientProvider = _ => wire;
        config.WebSocketProvider = () => wire;
        config.GatewayHost = "wss://local.invalid";
        using var client = new DiscordSocketClient(config);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var check = Inspection.CheckAsync(client, site, deadline.Token);
        if (!_other)
        {
            await Task.WhenAny(wire.Open.Task, check).WaitAsync(deadline.Token);
            if (!check.IsCompleted)
            {
                await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
                await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            }
        }
        Assert.Equal(!_other, await check);
        Assert.Equal(!_other, wire.Open.Task.IsCompleted);
        Assert.Equal(2, wire.Reads.Count);
        Assert.EndsWith("applications/@me", wire.Reads[0]);
        Assert.Contains("users/@me/guilds", wire.Reads[1]);
        Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CardsAndCleanupAsync(bool _wrongOwner)
    {
        var site = TestServer.ReadOnly(InspectionInput());
        var wire = new Wire(site) { Samples = true, WrongOwner = _wrongOwner, ImagePermission = true };
        var config = Inspection.Config();
        config.RestClientProvider = _ => new ChannelRest(wire);
        config.WebSocketProvider = () => wire;
        config.GatewayHost = "wss://local.invalid";
        using var client = new DiscordSocketClient(config);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var samples = new GuildSamples(client, site, () => true);
        var check = Inspection.CheckAsync(client, site, deadline.Token, _exercise: (_, _t) => samples.RunAsync(_t));
        await wire.Open.Task.WaitAsync(deadline.Token);
        await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
        await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
        if (_wrongOwner)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => check);
        }
        else
        {
            Assert.True(await check);
        }
        Assert.True(wire.RateLimited);
        Assert.Equal(_wrongOwner ? 7 : 9, wire.Creates);
        Assert.Equal(_wrongOwner ? 0 : 5, wire.Edits);
        Assert.Equal(wire.Creates, wire.Deletes);
    }

    [Fact]
    public async Task EmptyVoiceStopsOnEntryAsync()
    {
        var site = TestServer.ReadOnly(InspectionInput());
        using var stop = new CancellationTokenSource();
        var guard = new EmptyVoice(site, stop);
        Task StateAsync(ulong _id, ulong _user) => guard.InspectAsync(JsonSerializer.Serialize(new
        {
            op = 0,
            t = "VOICE_STATE_UPDATE",
            d = new { guild_id = site.Guild.ToString(), channel_id = _id.ToString(), user_id = _user.ToString() }
        }));
        await guard.InspectAsync(JsonSerializer.Serialize(new
        {
            op = 0,
            t = "GUILD_CREATE",
            d = new { id = site.Guild.ToString(), voice_states = Array.Empty<object>() }
        }));
        Assert.True(guard.Observed);
        await StateAsync(site.VoiceChannel, site.App);
        await StateAsync(site.General, 12);
        Assert.False(stop.IsCancellationRequested);
        await StateAsync(site.MoveChannel, 12);
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task SdkChannelPermissionsAsync()
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, RejectImage = true, ImagePermission = true };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => new ChannelRest(wire),
            AlwaysDownloadDefaultStickers = false,
            ConnectionTimeout = 3000,
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages | GatewayIntents.MessageContent | GatewayIntents.GuildVoiceStates
        });
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
        client.Log += _log =>
        {
            if (_log.Exception != null)
            {
                ready.TrySetException(_log.Exception);
            }
            return Task.CompletedTask;
        };
        try
        {
            await client.LoginAsync(TokenType.Bot, site.Secret, validateToken: false);
            Assert.Equal(site.App, (await client.GetApplicationInfoAsync()).Id);
            Assert.Equal(site.Guild, (await client.Rest.GetGuildSummariesAsync(1, 2).FlattenAsync()).Single().Id);
            await client.StartAsync();
            await wire.Open.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await wire.FeedAsync(new { op = 10, d = new { heartbeat_interval = 40000 } });
            await wire.FeedAsync(new { op = 0, s = 1, t = "READY", d = wire.Ready() });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            site.ProductionRoles = (await client.Rest.GetGuildUserAsync(site.Guild, site.Production)).RoleIds;
            Assert.Empty(await client.Rest.GetGlobalApplicationCommands());
            Assert.True(site.Safe(client));
            using var f = new Fixture();
            using var voice = new Voice(f.Db, f.Config, f.Clock);
            var log = f.Log;
            var gateway = new Gateway(voice, log);
            var store = new PanelStore(f.Root, site.AdminChannel);
            Panel Create() => new(client, site, f.Clock, log, gateway, StatusCollector.Synthetic(f.Clock), f.Root);
            using (var first = Create()) { await first.StartAsync(default); }
            Assert.Equal(1, wire.Uploads);
            Assert.False(wire.HasPanelImage);
            wire.RejectImage = false;
            using var panel = Create();
            await panel.StartAsync(default);
            Assert.Equal(1, wire.Creates);
            Assert.Equal(1, wire.Edits);
            Assert.True(wire.HasPanelImage);
            await client.GetGuild(site.Guild).GetTextChannel(site.AdminChannel).DeleteMessageAsync(store.Read()!.Message!.Value);
            f.Clock.Advance(31);
            await panel.TickAsync(default);
            Assert.Equal(2, wire.Creates);
            log.Changed += panel.Enqueue;
            await voice.StartAsync(default);
            await gateway.ReceiveAsync("""{"op":0,"t":"READY","s":1,"d":{"session_id":"lab"}}""");
            await gateway.SeedAsync([]);
            gateway.Disconnect(new IOException());
            f.Clock.Advance(7200);
            await gateway.ReceiveAsync("""{"op":0,"t":"RESUMED","s":2,"d":{}}""");
            await panel.TickAsync(default);
            Assert.Equal(3, wire.Creates);
            Assert.Equal(3, wire.Edits);
            log.Changed -= panel.Enqueue;
            var prior = store.Read()!.Message;
            var one = log.Report(new IOException(), Operation.Database, Guid.NewGuid(), Recovery.First);
            panel.Enqueue(one);
            panel.Enqueue(one with { CorrelationId = Guid.NewGuid() });
            await panel.TickAsync(default);
            Assert.Equal(5, wire.Creates);
            f.Clock.Advance(6);
            wire.LosePost = true;
            await Assert.ThrowsAnyAsync<Exception>(() => panel.TickAsync(default));
            Assert.Equal(prior, store.Read()!.Previous);
            Assert.Null(store.Read()!.Message);
            Assert.Equal(1, wire.Deletes);
            using var restored = Create();
            await restored.StartAsync(default);
            Assert.Equal(6, wire.Creates);
            Assert.Equal(2, wire.Deletes);
            Assert.Null(store.Read()!.Previous);
            restored.Enqueue(log.Transition(one, Recovery.Recovered, 2));
            await restored.TickAsync(default);
            f.Clock.Advance(31);
            await restored.TickAsync(default);
            Assert.Equal(6, wire.Creates);
            Assert.Equal(2, wire.Deletes);
            wire.WrongOwner = true;
            f.Clock.Advance(31);
            await Assert.ThrowsAsync<InvalidDataException>(() => restored.TickAsync(default));
            Assert.Equal(2, wire.Deletes);
            wire.WrongOwner = false;
            await voice.StopAsync(default);
            await wire.FeedAsync(new { op = 0, s = 2, t = "CHANNEL_UPDATE", d = wire.Channel(site.Codex, true) });
            Assert.False(site.Safe(client));
        }
        finally
        {
            await client.StopAsync();
            await client.LogoutAsync();
        }
    }
}
