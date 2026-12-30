using Discord;
using System.Text.Json;
using System.Diagnostics;
using Xunit.Abstractions;

namespace DiscordBot.Tests;

public sealed class PanelReviewTests(ITestOutputHelper _output)
{
    [Fact]
    public void RenderSyntheticViews()
    {
        var at = new Clock().Now;
        var now = at.ToUnixTimeSeconds();
        var backup = Backup.Read(JsonSerializer.Serialize(new
        {
            status = "success",
            phase = "rotation",
            daily = true,
            attempted = now - 18000,
            data = now - 18000,
            verified = now - 17520,
            success = now - 17510
        }), now, now, now + 68400, true);
        var points = Enumerable.Range(0, 61).Select(_i => new BotSnapshot("", "test",
            32 + (_i is 13 or 51 ? 20 : _i * 7 % 5), true, "기록 없음")
        {
            Observed = at.AddSeconds((_i - 60) * 30),
            MusicReady = true,
            Uptime = TimeSpan.FromHours(84),
            Cpu = 1.2,
            ProcessorTime = TimeSpan.FromSeconds(1000),
            IntervalCpu = _i is 12 or 24 or 46 ? 3.5 : 1.2 + _i * 3 % 5 * .2,
            Rss = 81 + _i / 8 - (_i > 20 ? 2 : 0) + (_i == 16 ? 2 : 0)
        }).ToArray();
        using var art = new CardArt();
        var path = Environment.GetEnvironmentVariable("BOT_PROFILE_REVIEW");
        void Show(string _name, Card _card)
        {
            var banner = Picture.Banner(_card.Banner!);
            var view = PanelLayout.Build(_card, banner.Name, _card.Trend?.Name);
            var box = Assert.IsType<ContainerComponent>(Assert.Single(view.Components));
            if (path == null) { return; }
            File.WriteAllBytes(Path.Combine(path, banner.Name), banner.Bytes);
            if (_card.Trend is { } image) { File.WriteAllBytes(Path.Combine(path, image.Name), image.Bytes); }
            var parts = box.Components.Select(_part => _part switch
            {
                MediaGalleryComponent g => new[] { "image", g.Items.Single().Media.Url.Split('/').Last() },
                SectionComponent section => ["section", section.Components.OfType<TextDisplayComponent>().Single().Content,
                    ((ButtonComponent)section.Accessory).Label],
                TextDisplayComponent text => ["text", text.Content],
                ActionRowComponent row when row.Components.SingleOrDefault(_c => _c is SelectMenuComponent) is SelectMenuComponent menu =>
                    ["menu", menu.Options.Single(_o => _o.IsDefault == true).Label],
                ActionRowComponent row => new[] { "buttons" }.Concat(row.Components.Cast<ButtonComponent>().Select(_b => _b.Label)).ToArray(),
                SeparatorComponent => ["hr"],
                _ => throw new InvalidDataException()
            });
            File.WriteAllText(Path.Combine(path, _name + ".json"), JsonSerializer.Serialize(parts));
        }
        foreach (string key in new[] { "bot", "backup" })
        {
            var card = Admin.Panel(key, backup, false, false, true, _database: "정상", _watch: "정상",
                _bot: points[^1], _observed: at, _now: at, _nonce: new string('a', 24));
            byte[] Draw()
            {
                using var canvas = new CardCanvas(art, [], default);
                return key == "bot" ? canvas.ConsoleImage(points, card.Body!) : canvas.BackupImage(card.Body!);
            }
            var png = Draw();
            if (key == "bot")
            {
                using var layerCanvas = new CardCanvas(art, [], default);
                using var layer = layerCanvas.TrendLayer(points);
                using var cached = new CardCanvas(art, [], default);
                Assert.Equal(png, cached.ConsoleImage(points, card.Body!, layer));
            }
            var start = Stopwatch.GetTimestamp();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 12; i++) { Assert.Equal(png.Length, Draw().Length); }
            _output.WriteLine($"{key} bytes={png.Length} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds / 12:F2} managed={(GC.GetAllocatedBytesForCurrentThread() - before) / 12}");
            Show(key, card with { Trend = Picture.Graph(png, key + "-body") });
        }
        foreach (bool done in new[] { false, true })
        {
            var entry = new CodexCase
            {
                Current = new("synthetic", done ? CodexKind.Confirmed : CodexKind.Watch, at.AddDays(-1), "",
                    "https://x.com/thsottiaux/status/123", done ? null : at.AddHours(7), Confirmed: done ? at : null),
                Announced = at.AddDays(-1),
                Keys = ["synthetic"]
            };
            var msg = CodexMessage.Build(entry, new(CodexAction.Edit, "0123456789abcdef"), 42, at, "https://discord.com/channels/1/2/3");
            Show(done ? "done" : "watch", msg.Card with { Embed = msg.Card.Embed.ToEmbedBuilder().WithTitle(CodexMessage.C_Title).Build() });
        }
    }
}
