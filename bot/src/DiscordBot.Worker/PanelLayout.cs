using Discord;

namespace DiscordBot.Worker;

// A durable panel has a single container. Notifications and their editable diagnostics remain embeds.
internal static class PanelLayout
{
    internal const string C_Title = "Discord Bot · 운영 상태";

    internal static ContainerComponent? Box(IMessage _message) =>
        _message.Embeds.Count == 0 && _message.Components.ToArray() is [ContainerComponent box] ? box : null;

    internal static IReadOnlyCollection<IMessageComponent> Rows(IMessage _message) =>
        Box(_message)?.Components ?? _message.Components;

    internal static IEnumerable<IMessageComponent> Controls(IEnumerable<IMessageComponent> _parts) =>
        _parts.SelectMany(_part => _part switch
        {
            ActionRowComponent row => row.Components,
            SectionComponent section => new[] { section.Accessory },
            _ => Array.Empty<IMessageComponent>()
        });

    internal static string? Footer(IMessage _message, string _title)
    {
        if (Box(_message) is not { } box)
        {
            var embed = ChannelMessage.Body(_message);
            return embed?.Title == _title ? embed.Footer?.Text : null;
        }
        var text = box.Components.OfType<TextDisplayComponent>().LastOrDefault()?.Content;
        string prefix = "-# " + _title + " · ";
        return text?.StartsWith(prefix, StringComparison.Ordinal) == true ? text[prefix.Length..] : null;
    }

    internal static MessageComponent Build(Card _card, string? _banner, string? _trend)
    {
        var body = _card.Embed;
        var box = new ContainerBuilder().WithAccentColor(body.Color);
        void Text(string _value) => box.AddComponent(new TextDisplayBuilder(_value));
        void Image(string _name, string _alt) =>
            box.AddComponent(new MediaGalleryBuilder().AddItem("attachment://" + _name, _alt));
        if (_banner != null) { Image(_banner, body.Title); }
        var rows = _card.Components!.Components.Cast<ActionRowComponent>().ToArray();
        if (rows is [_, var actions] && actions.Components.ToArray() is [ButtonComponent { CustomId: "ops:v2:refresh" } refresh])
        {
            box.AddComponent(new SectionBuilder().AddComponent(new TextDisplayBuilder(body.Description))
                .WithAccessory(new ButtonBuilder(refresh).WithStyle(ButtonStyle.Secondary)));
            rows = [rows[0]];
        }
        else { Text(body.Description); }
        foreach (var field in body.Fields)
        {
            if (!field.Inline) { box.AddComponent(new SeparatorBuilder()); }
            Text(field.Inline ? $"**{field.Name}**  {field.Value}" : $"**{field.Name}**\n{field.Value}");
        }
        if (_trend != null) { Image(_trend, body.Title == C_Title ? "최근 30분 · Gateway, CPU, RSS" : "최근 24시간 · 감시 활동"); }
        Text($"-# {body.Title} · {body.Footer!.Value.Text}");
        foreach (var row in rows)
        {
            box.AddComponent(new ActionRowBuilder(row));
        }
        return new ComponentBuilderV2().AddComponent(box).Build();
    }

    internal static IEnumerable<string> Images(ContainerComponent _box) => _box.Components
        .OfType<MediaGalleryComponent>().SelectMany(_g => _g.Items).Select(_i => _i.Media.Url);

    // Server-assigned component IDs and signed CDN query parameters change independently of the view.
    internal static bool Same(ContainerComponent _old, MessageComponent _next)
    {
        static IEnumerable<string> Content(ContainerComponent _box) => _box.Components.Select(_c => _c switch
        {
            SectionComponent section => "summary:" + string.Join("\n", section.Components.OfType<TextDisplayComponent>().Select(_t => _t.Content)),
            TextDisplayComponent text => "text:" + text.Content,
            MediaGalleryComponent gallery when gallery.Items.Count == 1 =>
                "image:" + gallery.Items.First().Media.Url.Split('?')[0].Split('/')[^1],
            SeparatorComponent => "line",
            ActionRowComponent => "controls",
            _ => "unknown"
        });
        var current = (ContainerComponent)_next.Components.Single();
        return _old.AccentColor == current.AccentColor && Content(_old).SequenceEqual(Content(current)) &&
            ChannelMessage.Controls(_old.Components).SequenceEqual(ChannelMessage.Controls(current.Components));
    }
}
