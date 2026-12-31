using Discord;
using Discord.WebSocket;
using System.Text.Json;

namespace DiscordBot.Tests;

public sealed class IncidentReviewTests
{
    [Fact]
    public async Task IncidentStatesAndOwnedEditAsync()
    {
        using var f = new Fixture();
        var at = f.Clock.Now;
        if (Environment.GetEnvironmentVariable("BOT_PROFILE_REVIEW") != null)
        {
            at = f.Clock.Now = DateTimeOffset.UtcNow.AddSeconds(-30);
        }
        using var voice = new Voice(f.Db, f.Config, f.Clock);
        await voice.StartAsync(default);
        var log = f.Log;
        var gateway = new Gateway(voice, log);
        IncidentStore Open() => new(f.Root, 11, 22, f.Clock);
        var store = Open();
        log.Changed += store.Record;
        await gateway.ReceiveAsync("""{"op":0,"t":"READY","s":1,"d":{"session_id":"lab"}}""");
        await gateway.SeedAsync([]);
        gateway.Disconnect(new GatewayReconnectException("Server missed last heartbeat"));
        var first = Assert.Single(store.Snapshot());
        var outage = Admin.Error(first.Item, "panel", first.Trail);
        Assert.Contains("하트비트", outage.Embed.Description);
        Assert.Equal(0xEF6059u, outage.Embed.Color!.Value.RawValue);

        // 첫 전송을 기다리는 동안 복구되더라도 재시작 후 같은 메시지에 반영한다.
        await store.DeliverAsync(first, async _row =>
        {
            Assert.Null(_row.Message);
            gateway.ObserveOpening();
            f.Clock.Advance(7);
            await gateway.ReceiveAsync("""{"op":0,"t":"RESUMED","s":2,"d":{}}""");
            return 33UL;
        });
        var recovered = Assert.Single(store.Snapshot());
        Assert.True(recovered.Pending);
        Assert.Equal(first.Item.CorrelationId, recovered.Item.CorrelationId);
        var restored = Admin.Error(recovered.Item, "panel", recovered.Trail, outage.Embed);
        Assert.Equal(0x68E2B9u, restored.Embed.Color!.Value.RawValue);
        Assert.Contains("RESUMED", restored.Embed.Description);
        Assert.Contains("7.000초", restored.Embed.Description);
        var restarted = Open();
        await restarted.DeliverAsync(Assert.Single(restarted.Snapshot()), _row =>
        {
            Assert.Equal(33UL, _row.Message);
            Assert.True(Admin.MatchesIncident(outage.Embed, _row.Item));
            var edit = Admin.Error(_row.Item, "panel", _row.Trail, outage.Embed);
            Assert.True(Admin.MatchesIncident(edit.Embed, first.Item));
            Assert.Contains("RESUMED", edit.Embed.Description);
            return Task.FromResult(_row.Message);
        });
        Assert.False(Assert.Single(Open().Snapshot()).Pending);
        log.Changed -= store.Record;
        log.Changed += restarted.Record;
        f.Clock.Advance(3);
        gateway.Disconnect(new GatewayReconnectException("Server missed last heartbeat"));
        var recurrence = Assert.Single(restarted.Snapshot(), _r => _r.Item.CorrelationId != first.Item.CorrelationId);
        Assert.Null(recurrence.Message);
        Assert.False(Admin.MatchesIncident(restored.Embed, recurrence.Item));
        log.Changed -= restarted.Record;
        await voice.StopAsync(default);

        // Gateway는 중간 재시도를 발행하지 않는다. 실제 음악 재생기의 두 번째 시도를 사용한다.
        var playback = await ConsoleTests.PlaybackAsync("resume", at);
        var attempt = Assert.Single(playback.Trail, _i => _i.State == Recovery.Retrying);
        var retry = Admin.Error(attempt, "panel", playback.Trail);
        Assert.Equal(0x619CFFu, retry.Embed.Color!.Value.RawValue);
        Assert.Contains("실제 청취 미확인", retry.Embed.Description);
        var work = Guid.NewGuid();
        var fault = new VoiceFault(VoiceFault.Classify(4021, false, "voice_lost"),
            "gw_Disconnected_4021_1_3_0_17_21_30_30_1_1_2_0", "rtp_18_56_20_21_24_34_0_1")
        { Close = 4021, Decoder = "running" };
        Assert.True(fault.Halt);
        var blocked = log.Report(fault, Operation.Audio, Guid.NewGuid(), Recovery.Failed, 1, 3, work, Guid.NewGuid(),
            new(fault.Code, 4021, work, fault.Code, 4021, work, 0, 0, fault.Halt));
        var action = Admin.Error(blocked, "panel", []);
        Assert.Contains("4021", action.Embed.Description);
        Assert.Contains("차단", action.Embed.Description);
        Assert.True(action.Embed.Color!.Value.RawValue is 0xEF6059u or 0xFF9852u or 0xFF973Eu);

        var unknown = Admin.Error(first.Item with { State = Recovery.Uncertain }, "panel");
        Card[] cards = [outage, retry, action, restored, unknown];
        foreach (var card in cards)
        {
            Assert.True(card.Report);
            Assert.NotNull(card.Components);
            Assert.NotNull(card.Banner);
            Assert.NotEmpty(Picture.Banner(card.Banner).Bytes);
            Assert.Equal(Admin.C_IncidentFooter, card.Embed.Footer?.Text);
            Assert.Empty(card.Embed.Fields);
            Assert.Equal(6, card.Embed.Description.Count(_c => _c == '`'));
            Assert.EndsWith("\n```", card.Embed.Description);
            var box = Assert.IsType<ContainerComponent>(Assert.Single(PanelLayout.Build(card, Picture.Banner(card.Banner).Name, null).Components));
            Assert.Equal(card.Embed.Color, box.AccentColor);
            Assert.IsType<MediaGalleryComponent>(box.Components.First());
            Assert.Equal("## " + card.Embed.Title, box.Components.OfType<TextDisplayComponent>().First().Content);
        }
        if (Environment.GetEnvironmentVariable("BOT_PROFILE_REVIEW") is { Length: > 0 } path)
        {
            var views = cards.Select(_c => new
            {
                _c.Embed.Title,
                _c.Embed.Description,
                _c.Banner,
                Color = _c.Embed.Color!.Value.RawValue,
                Footer = _c.Embed.Footer!.Value.Text,
                Parts = PanelLayout.Build(_c, Picture.Banner(_c.Banner!).Name, null).Components.OfType<ContainerComponent>()
                    .Single().Components.Select(_part => _part is TextDisplayComponent text ? text.Content : _part.Type.ToString())
            });
            await File.WriteAllTextAsync(Path.Combine(path, "incidents.json"), JsonSerializer.Serialize(views));
        }
    }

    [Fact]
    public void KoreanReportBudgetIncludesTitleAndMarker()
    {
        using var f = new Fixture();
        var item = f.Log.Report(new IOException(), Operation.Watch, Guid.NewGuid(), Recovery.Uncertain);
        var card = Admin.Error(item, "panel");
        var content = card.Embed.Description;
        int length = PanelLayout.ReportBudget(card.Embed.Title, Admin.C_IncidentFooter);
        Card Padded(int _extra) => card with
        {
            Embed = card.Embed.ToEmbedBuilder().WithDescription(content.PadLeft(length + _extra, '한')).Build()
        };
        var exact = PanelLayout.Build(Padded(0), null, null);
        var box = Assert.IsType<ContainerComponent>(Assert.Single(exact.Components));
        Assert.Equal(4000, box.Components.OfType<TextDisplayComponent>().Sum(_t => _t.Content.Length));
        Assert.Throws<InvalidDataException>(() => PanelLayout.Build(Padded(1), null, null));
    }

    [Fact]
    public void UnsafeAndLongEvidenceCannotInjectAnotherDiagnosticBlock()
    {
        using var f = new Fixture();
        string unsafeText = new string('a', 1024) + "\n```\n@everyone\n[Identifiers]\n";
        var item = f.Log.Report(new IOException(unsafeText), Operation.Database, Guid.NewGuid());
        var warning = f.Log.Report(new BirthdayMentionDenied(), Operation.Birthday, Guid.NewGuid());
        var skipped = Admin.Error(warning, "panel");
        Assert.Equal(ReportStyle.S_Attention.Color, skipped.Embed.Color!.Value.RawValue);
        Assert.Contains("멘션", skipped.Embed.Title + skipped.Embed.Description);
        Assert.DoesNotContain("@everyone", skipped.Embed.Description);
        var failed = Admin.Error(item with
        {
            Handler = new(unsafeText, 1, unsafeText, unsafeText),
            Causes = [new(unsafeText, null), new("IOException", new("bot/Worker.cs", 1, unsafeText, "Worker"))]
        }, "panel", [warning]);
        Assert.Equal(0xEF6059u, failed.Embed.Color!.Value.RawValue);
        Assert.DoesNotContain("@everyone", failed.Embed.Description);
        Assert.DoesNotContain(warning.CorrelationId.ToString("N"), failed.Embed.Description);
        Assert.InRange(failed.Embed.Description.Length, 1, 4096);
        Assert.True(Admin.MatchesIncident(failed.Embed, item));
        Assert.False(Admin.MatchesIncident(failed.Embed, warning));
    }
}
