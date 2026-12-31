using Discord;

namespace DiscordBot.Worker;

// Panels, alerts and reports share the same gallery, container and native controls.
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

    private const string C_Heading = "## ";
    private const string C_Footer = "-# ";
    private const string C_Diagnostic = "**기술 진단**\n";

    // Two blank lines in the legacy description become native separators.
    internal static int ReportBudget(string _title, string _footer) =>
        TextDisplayBuilder.MaxContentLength + 4 - C_Heading.Length - _title.Length - C_Footer.Length - _footer.Length;

    // Reconstruct only the known layout. IncidentCard imports validated identifiers, never old prose.
    internal static IEmbed? ReportBody(IMessage _message)
    {
        if (Box(_message) is not { } box)
        {
            return _message.Components.All(_c => _c is ActionRowComponent) ? ChannelMessage.Body(_message) : null;
        }
        var parts = box.Components.ToArray().AsSpan();
        if (parts is [MediaGalleryComponent { Items.Count: 1 }, ..]) { parts = parts[1..]; }
        if (parts is not [TextDisplayComponent title, TextDisplayComponent summary, SeparatorComponent,
            TextDisplayComponent facts, SeparatorComponent, TextDisplayComponent diagnostic,
            TextDisplayComponent footer, ActionRowComponent] ||
            !title.Content.StartsWith(C_Heading, StringComparison.Ordinal) ||
            !footer.Content.StartsWith(C_Footer, StringComparison.Ordinal) ||
            !diagnostic.Content.StartsWith(C_Diagnostic, StringComparison.Ordinal) ||
            title.Content.Length - C_Heading.Length is < 1 or > 256 ||
            footer.Content.Length - C_Footer.Length is < 1 or > 2048) { return null; }
        string body = $"{summary.Content}\n\n{facts.Content}\n\n{diagnostic.Content}";
        if (body.Length > 4096) { return null; }
        return new EmbedBuilder().WithTitle(title.Content[C_Heading.Length..]).WithDescription(body)
            .WithFooter(footer.Content[C_Footer.Length..]).Build();
    }

    internal static string? Selection(IEnumerable<IMessageComponent> _rows)
    {
        var selected = Controls(_rows).OfType<SelectMenuComponent>()
            .Where(_menu => _menu.CustomId == "ops:v2:service")
            .SelectMany(_menu => _menu.Options).Where(_o => _o.IsDefault == true).Select(_o => _o.Value).ToArray();
        return selected is [var key] && Admin.S_Menu.ContainsKey(key) ? key : null;
    }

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
        var panel = _card.Body;
        bool hybrid = panel != null && _trend != null && _trend == _card.Trend?.Name &&
            _trend.StartsWith(panel.Values.Length == 0 ? "backup-body-" : "bot-body-", StringComparison.Ordinal);
        if (_banner != null)
        {
            Image(_banner, _card.Report ? body.Title : body.Title + " · " + (panel?.Summary ?? body.Description)
                .Split('\n').First(_line => !_line.StartsWith("<@", StringComparison.Ordinal)).TrimStart('#', ' '));
        }
        string summary = hybrid ? panel!.Summary : body.Description;
        bool alert = _card.Banner?.StartsWith("alert-", StringComparison.Ordinal) == true;
        if (panel == null && !alert && body.Title == C_Title)
        {
            summary = summary.Replace("## ", "### " + (_card.Banner?.StartsWith("module", StringComparison.Ordinal) == true ? "📦 " : "🛠️ "), StringComparison.Ordinal);
        }
        var rows = (_card.Components?.Components ?? []).Cast<ActionRowComponent>().ToArray();
        if (_card.Report)
        {
            if (summary.Split("\n\n", 3) is not [var lead, var facts, var diagnostic] ||
                !diagnostic.StartsWith(C_Diagnostic, StringComparison.Ordinal) ||
                summary.Length > ReportBudget(body.Title, body.Footer!.Value.Text))
            { throw new InvalidDataException("report layout"); }
            Text(C_Heading + body.Title);
            Text(lead);
            box.AddComponent(new SeparatorBuilder());
            Text(facts);
            box.AddComponent(new SeparatorBuilder());
            Text(diagnostic);
        }
        else if (rows is [_, var actions] && actions.Components.ToArray() is [ButtonComponent { CustomId: "ops:v2:refresh" } refresh])
        {
            box.AddComponent(new SectionBuilder().AddComponent(new TextDisplayBuilder(summary))
                .WithAccessory(new ButtonBuilder(refresh).WithStyle(ButtonStyle.Secondary)));
            rows = [rows[0]];
        }
        else { Text(summary); }
        if (hybrid)
        {
            box.AddComponent(new SeparatorBuilder());
            Image(_trend!, panel!.Alt);
            Text(panel.Details);
        }
        else if (alert)
        {
            box.AddComponent(new SeparatorBuilder());
            foreach (var field in body.Fields)
            {
                string icon = field.Name switch { "출처" or "발표" => "📢", "완료 발표" => "✅", "외부 관측" => "🔎", _ => "🕒" };
                Text($"{icon} **{field.Name}**  {field.Value}");
            }
            box.AddComponent(new SeparatorBuilder());
        }
        else if (!_card.Report)
        {
            foreach (var field in body.Fields)
            {
                if (!field.Inline) { box.AddComponent(new SeparatorBuilder()); }
                Text(field.Inline ? $"**{field.Name}**  {field.Value}" : $"**{field.Name}**\n{field.Value}");
            }
            if (_trend != null && panel == null) { Image(_trend, body.Title == C_Title ? "최근 30분 · Gateway, CPU, RSS" : "최근 24시간 · 감시 활동"); }
        }
        string footer = C_Footer + (_card.Report ? "" : body.Title + " · ") + body.Footer!.Value.Text;
        if (!alert) { Text(footer); }
        foreach (var row in rows)
        {
            box.AddComponent(new ActionRowBuilder(row));
        }
        if (alert) { Text(footer); }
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
                "image:" + gallery.Items.First().Media.Url.Split('?')[0].Split('/')[^1] + ":" + gallery.Items.First().Description,
            SeparatorComponent => "line",
            ActionRowComponent => "controls",
            _ => "unknown"
        });
        var current = (ContainerComponent)_next.Components.Single();
        return _old.AccentColor == current.AccentColor && Content(_old).SequenceEqual(Content(current)) &&
            ChannelMessage.Controls(_old.Components).SequenceEqual(ChannelMessage.Controls(current.Components));
    }
}
