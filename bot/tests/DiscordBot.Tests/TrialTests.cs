using Discord.Net.Udp;
using System.Text;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    private static string Config()
    {
        ulong id = 100000000000000000;
        string Next() => (++id).ToString();
        var app = Next();
        return JsonSerializer.Serialize(new
        {
            App = app,
            Production = Next(),
            Guild = Next(),
            Category = Next(),
            Master = Next(),
            Tester = Next(),
            General = Next(),
            Music = Next(),
            AdminChannel = Next(),
            VoiceChannel = Next(),
            MoveChannel = Next(),
            ProductionLog = Next(),
            Codex = Next(),
            Secret = Convert.ToBase64String(Encoding.ASCII.GetBytes(app)) + ".demo." + new string('a', 24)
        });
    }

    [Fact]
    public void CredentialAndChannelIsolation()
    {
        string json = Config();
        var site = TestServer.Parse(json);
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(json.Replace(site.Production.ToString(), site.App.ToString())));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(json.Replace(site.App.ToString(), "200000000000000001")));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(json.Replace(site.General.ToString(), site.ProductionLog.ToString())));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(json.Replace(site.VoiceChannel.ToString(), site.MoveChannel.ToString())));
        Assert.Throws<UnauthorizedAccessException>(() => TestServer.Parse(json.Replace(site.Music.ToString(), site.Codex.ToString())));
        Assert.Throws<JsonException>(() => TestServer.Parse("{\"App\":0," + json[1..]));
        Assert.Throws<JsonException>(() => TestServer.Parse("{\"Path\":\"x\"," + json[1..]));
        Assert.False(site.Allows(null, site.General, site.General));
        Assert.False(site.Allows(site.Guild + 1, site.General, site.General));
        Assert.False(site.Allows(site.Guild, site.Codex, site.Codex));
        Assert.False(site.Allows(site.Guild, site.ProductionLog, site.General));
        Assert.False(site.Allows(site.Guild, site.AdminChannel, site.General));
        Assert.False(site.Allows(site.Guild, site.General, site.AdminChannel));
        Assert.True(site.Allows(site.Guild, site.General, site.General));
        Assert.True(site.Allows(site.Guild, site.Music, site.Music));
        Assert.False(site.IsVoice(site.General));
        Assert.Equal(0, site.Alias(site.Production));
        Assert.Equal(2, site.Alias(site.Tester));
        Assert.All(Commands.GetCommands("시험-"), _cmd => Assert.StartsWith("시험-", _cmd.Name.Value));
    }

    [Fact]
    public async Task SeedAndMusicAsync()
    {
        using var f = new Fixture();
        var site = TestServer.Parse(Config());
        await site.SeedAsync(f.Db, default);
        var service = new Community(f.Db, site.Settings, f.Clock);
        long guild = (long)site.Guild;
        Assert.Equal([5L, 4, 3], service.GetRanking(guild).Select(_r => _r.User));
        Assert.Equal(29, service.GetBirthdays(guild).Single().Day);
        await service.HandleMessageAsync(guild, 1, (long)site.Music, 1, "가각", f.Clock.Now, false, default);
        Assert.Equal(0, service.GetProfile(guild, 1).Xp);
        Assert.True(await service.HandleMessageAsync(guild, 1, (long)site.General, 2, "가각", f.Clock.Now, false, default));
        Assert.False(await service.HandleMessageAsync(guild, 1, (long)site.General, 2, "가각", f.Clock.Now, false, default));
        Assert.Equal(5, service.GetProfile(guild, 1).Xp);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SetBirthdayAsync(2, guild, 1, (4, 5), default));
        Assert.Null(service.GetProfile(guild, 1).Month);
    }

    [Fact]
    public async Task VoiceBoundaryAndResumeAsync()
    {
        using var f = new Fixture();
        var site = TestServer.Parse(Config());
        using var voice = new Voice(f.Db, site.Settings, f.Clock);
        await voice.StartAsync(default);
        var gateway = new Gateway(voice, f.Log, site) { Permit = () => true };
        Task FeedAsync(int _s, ulong _guild, ulong _user, ulong? _channel) =>
            gateway.ReceiveAsync(JsonSerializer.Serialize(new
            {
                op = 0,
                t = "VOICE_STATE_UPDATE",
                s = _s,
                d = new { guild_id = _guild.ToString(), user_id = _user.ToString(), channel_id = _channel?.ToString(), member = new { user = new { bot = false } } }
            }));
        await gateway.ReceiveAsync("""{"op":0,"s":1,"t":"READY","d":{"session_id":"one"}}""");
        await gateway.SeedAsync([]);
        await FeedAsync(2, site.Guild + 1, site.Master, site.VoiceChannel);
        await FeedAsync(3, site.Guild, site.Master, site.Codex);
        await FeedAsync(4, site.Guild, 123, site.VoiceChannel);
        await FeedAsync(5, site.Guild, site.Tester, null);
        Assert.Equal(0L, f.Db.Read(_db => _db.GetValue("SELECT COUNT(*) FROM v2_engagement_voice")));
        await FeedAsync(6, site.Guild, site.Master, site.VoiceChannel);
        f.Clock.Advance(30);
        await FeedAsync(7, site.Guild, site.Master, site.MoveChannel);
        gateway.Disconnect();
        f.Clock.Advance(90);
        await gateway.ReceiveAsync("""{"op":0,"s":8,"t":"RESUMED","d":{}}""");
        f.Clock.Advance(31);
        await FeedAsync(9, site.Guild, site.Master, site.ProductionLog);
        await FeedAsync(9, site.Guild, site.Master, site.VoiceChannel);
        f.Clock.Advance(70);
        await FeedAsync(10, site.Guild, site.Master, null);
        Assert.True(gateway.Live);
        Assert.Equal(61, f.Service.GetProfile((long)site.Guild, 1).Seconds);
        Assert.Equal(0L, f.Db.Read(_db => _db.GetValue("SELECT COUNT(*) FROM v2_engagement_voice WHERE channel_id IS NOT NULL OR user_id<>1")));
        await voice.StopAsync(default);
    }

    [Fact]
    public void RotationSurvivesUncertainSend()
    {
        using var f = new Fixture();
        var store = new PanelStore(f.Root, 12);
        var first = store.Published(store.Claim().Nonce, 30);
        var next = store.Rotate(first);
        Assert.Throws<InvalidOperationException>(() => store.Rotate(first));
        Assert.Throws<InvalidOperationException>(() => store.Retire(next));
        Assert.Throws<InvalidOperationException>(() => store.Published(next.Nonce, 29));
        var restart = new PanelStore(f.Root, 12);
        Assert.Equal(next, restart.Read());
        Assert.NotEqual(first.Nonce, next.Nonce);
        var sent = restart.Published(next.Nonce, 31);
        Assert.Throws<InvalidOperationException>(() => store.Rotate(sent));
        Assert.Equal(first.Message, sent.Previous);
        var retired = store.Retire(sent);
        Assert.Equal(sent.PublishedAt, retired.PublishedAt);
        Assert.Null(restart.Read()?.Previous);
        Assert.Throws<InvalidOperationException>(() => restart.Retire(sent));
        Assert.Equal(31UL, restart.Rotate(retired).Previous);
    }

    [Fact]
    public void SnapshotHonorsNewerFailureAndExpiry()
    {
        using var f = new Fixture();
        long now = f.Clock.Now.ToUnixTimeSeconds();
        var sample = new StatusCollector.Sample(now, JsonSerializer.Serialize(new
        {
            status = "success",
            attempted = now - 40,
            verified = now - 20,
            data = now - 30
        }), JsonSerializer.Serialize(new[] { new { unit = "discordbot-backup.timer", next = (now + 100) * 1000000 } }),
            true, true, false, [new("discordbot-backup-retry.service", "timeout", now - 5),
            new("discordbot-backup-daily.service", "exec-condition", now), new("other", "success", now)]);
        var collector = new StatusCollector(f.Clock, () => sample);
        var evidence = collector.Read();
        Assert.Contains("실패", evidence.Backup.Result);
        Assert.Contains("KST", evidence.Backup.Next);
        Assert.Contains("KST", evidence.Backup.Point);
        Assert.True(evidence.Blocked);
        sample = sample with { Timers = "[]", Jobs = [] };
        Assert.Contains("성공", collector.Read().Backup.Result);
        Assert.Equal("미확인", collector.Read().Backup.Next);
        f.Clock.Advance(61);
        Assert.Null(collector.Read().Blocked);
        Assert.Contains("오래된 관측", collector.Read().Backup.Result);
    }

    private sealed class Datagram : IUdpSocket
    {
        public event Func<byte[], int, int, Task> ReceivedDatagram { add { } remove { } }
        public ushort Port => 0;
        public void Dispose() { }
        public void SetCancelToken(CancellationToken _token) { }
        public void SetDestination(string _host, int _port) { }
        public Task StartAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task SendAsync(byte[] _data, int _index, int _count) => _count == 20 ? Task.FromException(new IOException()) : Task.CompletedTask;
    }

    [Fact]
    public async Task VoiceEvidenceSeparatesNegotiationAndSendAsync()
    {
        var trial = new VoiceTrial();
        using var udp = new MeteredUdp(new Datagram(), trial);
        trial.Observe("""{"op":4,"d":{"dave_protocol_version":1}}""");
        trial.Observe("""{"op":22,"d":{}}""");
        Assert.Equal(1, trial.Version);
        Assert.Equal(1, trial.Changes);
        Assert.Equal(0, trial.Resumes);
        trial.Observe("""{"op":9,"d":{}}""");
        Assert.Equal(1, trial.Resumes);
        Assert.Equal(0, trial.Version);
        var bytes = new byte[30];
        bytes[1] = 0x80;
        bytes[2] = 120;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => udp.SendAsync(bytes, 1, 19));
        trial.Permit = () => true;
        await udp.SendAsync(bytes, 0, 19);
        await Assert.ThrowsAsync<IOException>(() => udp.SendAsync(bytes, 1, 20));
        Assert.Equal(0, trial.Packets);
        await udp.SendAsync(bytes, 1, 19);
        Assert.Equal(1, trial.Packets);
        trial.Observe("""{"op":4,"d":{}}""");
        Assert.Equal(0, trial.Version);
    }
}
