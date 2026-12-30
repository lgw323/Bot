using Discord;

namespace DiscordBot.Tests;

public sealed class MultiGuildTests
{
    [Fact]
    public async Task FiveGuildPolicyRestoresWithoutSharingStateAsync()
    {
        using var f = new Fixture();
        var config = f.Config with { ManagementGuild = 8 };
        var settings = config.Servers = new GuildSettings(f.Root, config);
        var service = new Community(f.Db, config, f.Clock);
        GuildOptions Update(long _guild, long _who, string _action, long _channel = 0) =>
            settings.Update(_guild, settings.Get(_guild).Revision, _action, _channel, () => (_who == 42, _who == _guild * 100));
        Assert.Throws<UnauthorizedAccessException>(() => Update(8, 42, "approve"));
        Assert.Throws<UnauthorizedAccessException>(() => Update(11, 1100, "approve"));
        Assert.Throws<UnauthorizedAccessException>(() => Update(9, 900, "chat"));
        Assert.Equal(88, settings.Get(7).Announcement);
        Assert.True(settings.Get(7).BirthdayEveryone);
        Assert.False(settings.Get(9).BirthdayEveryone);
        foreach (long guild in new long[] { 9, 10 })
        {
            Assert.Equal(0, Update(guild, 42, "approve").Player);
            foreach (var toggle in new[] { "voice", "chat", "play", "birth", "watch" })
            { Update(guild, guild * 100, toggle); }
            Update(guild, guild * 100, "music", guild * 10);
            Update(guild, guild * 100, "main", guild * 10 + 1);
        }
        Assert.Throws<UnauthorizedAccessException>(() => Update(10, 900, "voice"));
        Assert.Throws<UnauthorizedAccessException>(() => Update(9, 900, "revoke"));
        Assert.Throws<UnauthorizedAccessException>(() => settings.Update(9, 0, "chat", 0, () => (true, true)));
        Assert.Throws<ArgumentException>(() => Update(9, 900, "main", 90));
        using var voice = new Voice(f.Db, config, f.Clock);
        await voice.StartAsync(default);
        long[] all = [7, 8, 9, 10, 11];
        await voice.ReadyAsync("s", all.Select(_g => new Presence(_g, 42, _g * 100, false)).ToArray(), default);
        var library = new Library(f.Db);
        foreach (long guild in all)
        {
            f.Clock.Advance(60);
            bool allowed = guild is 7 or 9 or 10;
            Assert.Equal(allowed, await service.HandleMessageAsync(guild, 42, 12, 41, new string('a', (int)guild), f.Clock.Now, false, default));
            Assert.Equal(allowed, await voice.HandleAsync("s", guild, new(guild, 42, null, false), default));
            if (!allowed)
            {
                Assert.Throws<UnauthorizedAccessException>(() => { _ = service.SetBirthdayAsync(42, guild, 42, (2, 28), default); });
                Assert.Empty(service.GetRanking(guild));
                continue;
            }
            Assert.True(await service.SetBirthdayAsync(42, guild, 42, (2, (int)guild), default));
            await library.SetVolumeAsync(guild, guild / 10.0, default);
            Assert.True(await library.RecordStartAsync(guild, "same", new Song("test", guild.ToString()), default));
            Assert.Equal(guild, service.GetProfile(guild, 42).Xp);
            Assert.Equal(60 * (guild - 6), service.GetProfile(guild, 42).Seconds);
            Assert.Equal((int)guild, Assert.Single(service.GetBirthdays(guild)).Day);
            Assert.Equal(42, Assert.Single(service.GetRanking(guild)).User);
        }
        await voice.StopAsync(default);
        Assert.True(Update(9, 900, "everyone").BirthdayEveryone);
        Assert.False(Update(7, 42, "everyone").BirthdayEveryone);
        Update(9, 42, "revoke");
        Assert.False(await service.HandleMessageAsync(9, 42, 12, 42, "no", f.Clock.Now, false, default));
        var restored = new GuildSettings(f.Root, config);
        Assert.False(restored.Get(9).Approved);
        Assert.True(restored.Get(10).Approved);
        Assert.True(restored.Get(9).BirthdayEveryone);
        Assert.False(restored.Get(7).BirthdayEveryone);
        Assert.False(restored.Get(10).BirthdayEveryone);
        Assert.Equal(91, Update(9, 42, "approve").Announcement);
        Assert.Equal(9, service.GetProfile(9, 42).Xp);
        foreach (var row in settings.Active)
        {
            Assert.Equal(row.Guild / 10.0, library.GetVolume(row.Guild));
            Assert.Equal(row.Guild.ToString(), Assert.Single(library.GetPlayCounts(row.Guild)).Song.Title);
        }
        Update(10, 1000, "voice");
        Assert.False(config.AwardsXp(10));
        Assert.True(config.AwardsChat(10));
        Assert.True(config.AwardsXp(9));
        Update(9, 900, "chat");
        Assert.False(config.AwardsChat(9));
        Assert.True(config.AwardsXp(9));
    }

    [Fact]
    public async Task FirstAdoptionRejectsReservedFavoriteKeysAsync()
    {
        using var f = new Fixture();
        var config = f.Config with { ManagementGuild = 8 };
        var settings = new GuildSettings(f.Root, config);
        await f.Db.WriteAsync(_db => _db.Execute("INSERT INTO favorites(rowid,user_id,url,title) VALUES ($0,42,'legacy','title')",
            MusicShelf.C_Base + 1), default);
        Assert.Throws<InvalidDataException>(() => settings.Initialize(f.Db));
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "guilds.json")));
        await f.Db.WriteAsync(_db => _db.Execute("UPDATE favorites SET rowid=1"), default);
        settings.Initialize(f.Db);
        Assert.True(await new MusicShelf(f.Db).SaveAsync(42, MusicSource.S_Tones[0], default));
        new GuildSettings(f.Root, config).Initialize(f.Db);
        Assert.Equal("title", new MusicShelf(f.Db).List(42)[1].Title);
    }

    [Fact]
    public async Task VoiceSettlesOnRevokeAndIgnoresDisabledIntervalAsync()
    {
        using var f = new Fixture();
        var config = f.Config with { ManagementGuild = 8 };
        var settings = config.Servers = new GuildSettings(f.Root, config);
        using var voice = new Voice(f.Db, config, f.Clock);
        var community = new Community(f.Db, config, f.Clock);
        await voice.StartAsync(default);
        Presence[] Members() => [new(7, 42, 40, false)];
        await voice.ReadyAsync("v", Members(), default);
        f.Clock.Advance(70);
        await voice.ResetGuildAsync(7, Members, default, () => settings.Update(7, 0, "revoke", 0, () => (true, false)));
        f.Clock.Advance(300);
        Assert.False(await voice.HandleAsync("v", 1, new(7, 42, 41, false), default));
        await voice.ResetGuildAsync(7, Members, default, () => settings.Update(7, 1, "approve", 0, () => (true, false)));
        f.Clock.Advance(80);
        await voice.ResetGuildAsync(7, () => [], default);
        await voice.StopAsync(default);
        Assert.Equal(150, community.GetProfile(7, 42).Seconds);
    }

    [Fact]
    public async Task SharedDownloadsPinIndependentlyAndRecoverAfterFailureAsync()
    {
        using var f = new Fixture();
        using var cache = new MediaCache(f.Root);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int calls = 0;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]> CreateAsync(CancellationToken _token)
        {
            Interlocked.Increment(ref calls);
            await start.Task.WaitAsync(_token);
            return [7];
        }
        Task ReadAsync() => cache.UseAsync("same", CreateAsync, async (_path, _ct) =>
            Assert.Equal(new byte[] { 7 }, await File.ReadAllBytesAsync(_path, _ct)), limit.Token);
        var both = Task.WhenAll(ReadAsync(), ReadAsync());
        start.SetResult();
        await both;
        Assert.Equal(1, calls);
        await Assert.ThrowsAsync<IOException>(() => cache.UseAsync("same", CreateAsync, (_, _) => throw new IOException(), limit.Token));
        await ReadAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public void SettingsComponentsAreScopedAndBounded()
    {
        foreach (bool owner in new[] { false, true })
        {
            var row = new GuildOptions(long.MaxValue, long.MaxValue, true, 1, 2, 3);
            var view = DiscordAdapter.SettingsView(row, long.MaxValue, owner, _ => false, 1999999999);
            var rows = view.Controls.Components.OfType<ActionRowComponent>().ToArray();
            Assert.Equal(5, rows.Length);
            var menu = rows.SelectMany(_r => _r.Components).OfType<SelectMenuComponent>().ToArray();
            Assert.Equal(3, menu.Count(_m => _m.Type == ComponentType.ChannelSelect));
            Assert.All(menu, _m => Assert.InRange(_m.CustomId.Length, 1, 100));
            Assert.Equal(owner, rows.SelectMany(_r => _r.Components).OfType<ButtonComponent>().Any(_b => _b.Label == "승인 해제"));
            Assert.Contains("권한 부족", view.Card.Fields[0].Value);
            Assert.Contains(menu.SelectMany(_m => _m.Options ?? []), _o => _o.Value == "everyone" && _o.Label == "생일 전체 멘션 켜기");
        }
    }

    [Fact]
    public void RemoteListsKeepPagesAndIdsWithinDiscordLimits()
    {
        var choices = Enumerable.Range(1, 53).Select(_i => ((ulong)_i, new string('가', 100), _i.ToString()));
        foreach (string action in new[] { "list", "pick.birthday" })
        {
            foreach (int page in new[] { 0, 1, 2 })
            {
                var view = DiscordAdapter.SettingsList("설정", $"settings:{long.MaxValue}:{long.MaxValue}:{long.MaxValue}:1999999999:",
                    action, choices, page);
                var controls = view.Controls.Components.OfType<ActionRowComponent>().SelectMany(_row => _row.Components).ToArray();
                Assert.All(controls.OfType<ButtonComponent>(), _button => Assert.InRange(_button.CustomId.Length, 1, 100));
                var menu = Assert.Single(controls.OfType<SelectMenuComponent>());
                Assert.InRange(menu.CustomId.Length, 1, 100);
                Assert.Equal(page == 2 ? 3 : 25, menu.Options.Count);
                Assert.Equal((page * 25 + 1).ToString(), menu.Options.First().Value);
            }
        }
    }

    [Fact]
    public async Task OnlineCopyOnlyRetriesBriefContentionAsync()
    {
        int calls = 0;
        Assert.Equal(3, await Lab.CopySnapshotAsync(() =>
        {
            if (++calls < 4) { throw new Microsoft.Data.Sqlite.SqliteException("busy", calls == 3 ? 261 : calls + 4); }
        }));
        calls = 0;
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => Lab.CopySnapshotAsync(() =>
        {
            calls++;
            throw new Microsoft.Data.Sqlite.SqliteException("busy", 5);
        }));
        Assert.Equal(5, calls);
        calls = 0;
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => Lab.CopySnapshotAsync(() =>
        {
            calls++;
            throw new Microsoft.Data.Sqlite.SqliteException("corrupt", 11);
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task QueuedGuildPrecedesRepeatAndCancellationReturnsCapacityAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var slots = new VoiceCapacity();
        await slots.EnterAsync(limit.Token);
        await slots.EnterAsync(limit.Token);
        Assert.True(slots.Full);
        using var revoked = new CancellationTokenSource();
        var withdrawn = slots.EnterAsync(revoked.Token);
        Assert.True(slots.HasWaiters);
        revoked.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn);
        Assert.False(slots.HasWaiters);
        var third = slots.EnterAsync(limit.Token);
        Assert.True(slots.HasWaiters);
        slots.Release();
        var repeat = slots.EnterAsync(limit.Token);
        await third;
        Assert.False(repeat.IsCompleted);
        slots.Release();
        await repeat;
        Assert.False(slots.HasWaiters);
        slots.Release();
        slots.Release();
        Assert.False(slots.Full);
    }

    [Fact]
    public async Task TwoPlayersOperateIndependentlyAsync()
    {
        using var f = new Fixture();
        var lib = new Library(f.Db);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[] frames = new int[2];
        MusicPlayer Start(int _index)
        {
            var song = MusicSource.S_Tones[_index];
            var state = new Playing(7 + _index, 10 + _index, 20 + _index, song, [song], "same", 0, 0,
                .5, Repeat.NONE, false, false, "대기");
            return new MusicPlayer(state, lib, f.Log, (_, _, _, _) => throw new TimeoutException(),
                async (_, _send, _ct) =>
                {
                    while (true)
                    {
                        await _send(new byte[3840], _ct);
                        await Task.Delay(5, _ct);
                    }
                }, (_, _) => { Interlocked.Increment(ref frames[_index]); return Task.CompletedTask; });
        }
        await using var a = Start(0);
        await using var b = Start(1);
        while (frames.Min() < 4) { await Task.Delay(10, limit.Token); }
        Assert.True(a.Control(a.State.Revision, () => true, "loop"));
        Assert.True(a.Control(a.State.Revision, () => true, "volume", .2));
        Assert.True(a.Control(a.State.Revision, () => true, "clear"));
        Assert.Single(b.State.Queue);
        Assert.Equal(.5, b.State.Volume);
        Assert.Equal(Repeat.NONE, b.State.Loop);
        Assert.False(b.Control(b.State.Revision, () => false, "leave"));
        a.Stop();
        await a.Completion.WaitAsync(limit.Token);
        int start = frames[1];
        while (frames[1] <= start + 3) { await Task.Delay(10, limit.Token); }
        Assert.Equal(MusicSource.S_Tones[1].Title, Assert.Single(lib.GetPlayCounts(8)).Song.Title);
    }
}
