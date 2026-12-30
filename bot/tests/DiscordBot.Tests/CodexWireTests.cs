using System.Text.Json;
using Discord;
using Discord.WebSocket;

namespace DiscordBot.Tests;

public sealed partial class TrialTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexWireAsync(bool _attach)
    {
        var site = TestServer.Parse(Config());
        var wire = new Wire(site) { Samples = true, Codex = true, ImagePermission = _attach };
        using var client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayHost = "wss://local.invalid",
            WebSocketProvider = () => wire,
            RestClientProvider = _ => new ChannelRest(wire),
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
            using var f = new Fixture();
            var binding = new DiscordBinding(f.Config with { Master = (long)site.Master }, (long)site.AdminChannel, (long)site.ProductionLog);
            var route = new CodexRoute(binding, site.Guild, site.Codex, f.Root);
            var channel = new CodexDiscord(client, route);
            await channel.ValidateAsync(default);
            var item = new CodexCase { Current = new("sample", CodexKind.Boost, f.Clock.Now, "2x", null), Keys = ["sample"] };
            var job = new CodexDelivery(CodexAction.Notify, "0123456789abcdef");
            var msg = CodexMessage.Build(item, job, site.Master, f.Clock.Now);
            ulong id = await channel.PublishAsync(msg, null, default);
            Assert.Equal(site.Master.ToString(), Assert.Single(wire.Mentions!["users"]!.AsArray())!.ToString());
            Assert.True(wire.Mentions["parse"]?.AsArray().Count is null or 0);
            Assert.True(wire.Mentions["roles"]?.AsArray().Count is null or 0);
            Assert.Equal(id, await channel.FindAsync(job.Receipt, default));
            var edit = CodexMessage.Build(item, job with { Action = CodexAction.Edit }, site.Master, f.Clock.Now);
            await channel.PublishAsync(edit, id, default);
            Assert.NotNull(wire.Mentions);
            Assert.True(wire.Mentions["parse"]?.AsArray().Count is null or 0);
            Assert.True(wire.Mentions["users"]?.AsArray().Count is null or 0);
            Assert.Equal(1, wire.Creates);
            Assert.Equal(1, wire.Edits);
            var destination = client.GetGuild(site.Guild).GetTextChannel(site.Codex);
            var current = (IUserMessage)await destination.GetMessageAsync(id);
            Assert.NotNull(PanelLayout.Box(current));
            Assert.Empty(current.Embeds);
            Assert.Equal(_attach, current.Attachments.Count == 1);
            Assert.False(CodexMessage.Matches(current, site.App + 1, site.Codex, job.Receipt));
            Assert.False(CodexMessage.Matches(current, site.App, site.AdminChannel, job.Receipt));
            Assert.Null(CodexDiscord.Identify(current, site.App, site.Codex));
            Assert.Null(await channel.FindAsync("wrong", default));
            var wrong = CodexMessage.Build(item, job with { Receipt = "aaaaaaaaaaaaaaaa", Action = CodexAction.Edit }, site.Master, f.Clock.Now);
            await Assert.ThrowsAsync<InvalidDataException>(() => channel.PublishAsync(wrong, id, default));
            await channel.PublishAsync(edit, id, default);
            Assert.Equal(1, wire.Edits);
            var prior = await destination.SendMessageAsync("legacy", embed: wrong.Card.Embed, components: wrong.Card.Components);
            Assert.Equal(prior.Id, await channel.FindAsync("aaaaaaaaaaaaaaaa", default));
            Assert.Equal(prior.Id, await channel.PublishAsync(wrong, prior.Id, default));
            Assert.Equal(prior.Id, await channel.FindAsync("aaaaaaaaaaaaaaaa", default));
            Assert.NotNull(PanelLayout.Box(await destination.GetMessageAsync(prior.Id)));
            var completed = new CodexCase { Current = new("done", CodexKind.Confirmed, f.Clock.Now, "", null), Keys = ["done"] };
            var result = CodexMessage.Build(completed, job with { Receipt = "3333333333333333" }, site.Master, f.Clock.Now);
            var legacyDone = await destination.SendMessageAsync("legacy", embed: result.Card.Embed.ToEmbedBuilder()
                .WithTitle("Codex 사용량 리셋 완료 발표").Build(), components: result.Card.Components);
            Assert.True((await channel.LookupAsync(legacyDone.Id, default))!.Completed);
            var done = await channel.PublishAsync(result, null, default);
            Assert.True((await channel.LookupAsync(done, default))!.Completed);
            Assert.False((await channel.LookupAsync(id, default))!.Completed);
            var archive = await channel.ReadAsync(default);
            Assert.Contains(archive, _r => _r.Id == prior.Id && _r.Receipt == "aaaaaaaaaaaaaaaa");
            Assert.False(await channel.RemoveAsync(new(prior.Id, job.Receipt), default));
            Assert.True(await channel.RemoveAsync(new(prior.Id, "aaaaaaaaaaaaaaaa"), default));
            await Assert.ThrowsAsync<FileNotFoundException>(() => channel.PublishAsync(wrong, prior.Id, default));
            wire.LosePost = true;
            await Assert.ThrowsAsync<IOException>(() => channel.PublishAsync(wrong, null, default));
            var restarted = new CodexDiscord(client, route);
            var recovered = await restarted.FindAsync("aaaaaaaaaaaaaaaa", default);
            Assert.NotNull(recovered);
            Assert.Equal(_attach, await restarted.VerifyAsync(recovered.Value, wrong, default));
            Assert.False(await restarted.VerifyAsync(recovered.Value, edit, default));
            var panel = CodexPanel.Build(new() { Version = 1, Destination = "test" }, new string('a', 24), f.Clock.Now);
            Assert.Null(await channel.LocateAsync(null, default));
            var panelId = await channel.PutAsync(null, panel with { Panel = false }, default);
            var saved = new CodexPanelId(new string('a', 24), panelId);
            Assert.True(wire.Mentions!["users"]?.AsArray().Count is null or 0);
            Assert.Equal(saved, await channel.LocateAsync(null, default));
            Assert.Equal(saved, await channel.LocateAsync(saved, default));
            var message = (IUserMessage)await client.GetGuild(site.Guild).GetTextChannel(site.Codex).GetMessageAsync(panelId);
            var legacy = new ComponentBuilder()
                .WithButton("내 사용량 확인", style: ButtonStyle.Link, url: CodexMessage.C_Usage)
                .WithButton("Codex Reset", style: ButtonStyle.Link, url: CodexSource.C_Site)
                .WithButton("상세 기록", CodexPanel.C_Prefix + saved.Nonce, ButtonStyle.Secondary).Build();
            await message.ModifyAsync(_p => _p.Components = legacy);
            await Assert.ThrowsAsync<InvalidDataException>(() => channel.LocateAsync(saved, default));
            await message.ModifyAsync(_p => _p.Embed = new EmbedBuilder().WithTitle(CodexPanel.C_Title).Build());
            Assert.Equal(saved, await channel.LocateAsync(saved, default));
            await message.ModifyAsync(_p => _p.Embed = panel.Embed.ToEmbedBuilder().WithFooter("KST · Data: codex-reset.com").Build());
            Assert.Equal(saved, await channel.LocateAsync(saved, default));
            Assert.Equal(panelId, await channel.PutAsync(panelId, panel, default));
            Assert.Equal(saved, await channel.LocateAsync(saved, default));
            Assert.True(wire.Mentions!["parse"]?.AsArray().Count is null or 0);
            Assert.True(wire.Mentions["users"]?.AsArray().Count is null or 0);
            await Assert.ThrowsAsync<InvalidDataException>(() => channel.LocateAsync(saved with { Message = id }, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => channel.LocateAsync(saved with { Nonce = new string('b', 24) }, default));
            await client.GetGuild(site.Guild).GetTextChannel(site.Codex).DeleteMessageAsync(panelId);
            Assert.Null(await channel.LocateAsync(saved, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new CodexDiscord(client, route with { Channel = site.VoiceChannel }).ValidateAsync(default));
            var exposed = JsonSerializer.SerializeToNode(wire.Channel(site.Codex, true))!;
            exposed["permission_overwrites"]!.AsArray().Add(new { id = site.Tester, type = 1, allow = "1024", deny = "0" });
            await wire.FeedAsync(new { op = 0, s = 2, t = "CHANNEL_UPDATE", d = exposed });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.ValidateAsync(default));
        }
        finally { await client.StopAsync(); await client.LogoutAsync(); }
    }
}
