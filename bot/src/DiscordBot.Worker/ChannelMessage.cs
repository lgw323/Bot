using Discord;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DiscordBot.Worker;

internal sealed record Picture(string Name, byte[] Bytes)
{
    private static readonly ConcurrentDictionary<string, Picture> S_Banners = new();

    internal static Picture Banner(string _key) => S_Banners.GetOrAdd(_key, _name =>
    {
        using var file = typeof(Picture).Assembly.GetManifestResourceStream($"ChannelArt.{_name}.png")
            ?? throw new InvalidDataException("panel asset");
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);
        return new($"panel-{_name}-v1.png", buffer.ToArray());
    });

    internal static Picture Graph(byte[] _png, string _type = "trend") =>
        new($"{_type}-{Convert.ToHexStringLower(SHA256.HashData(_png).AsSpan(0, 12))}.png", _png);
}

internal static class ChannelMessage
{
    internal static IEmbed? Body(IMessage _message) => _message.Embeds.ToArray() switch
    {
        [var single] => single,
        [{ Title: null, Description: null, Footer: null, Fields.Length: 0, Image: not null }, var body] => body,
        _ => null
    };

    internal static IEnumerable<string> Controls(IEnumerable<IMessageComponent> _rows) =>
        PanelLayout.Controls(_rows).Select(_c => _c switch
        {
            ButtonComponent b => $"{b.CustomId}|{b.Label}|{b.Style}|{b.IsDisabled}|{b.Url}|{b.Emote?.Name}",
            SelectMenuComponent m => $"{m.CustomId}|{m.Placeholder}|{m.IsDisabled}|" +
                string.Join("|", m.Options.Select(_o => $"{_o.Label}:{_o.Value}:{_o.IsDefault == true}:{_o.Emote?.Name}")),
            _ => "unknown"
        });

    private static bool Same(IUserMessage _message, Card _card, string? _banner, string? _trend)
    {
        var old = Body(_message);
        var current = _card.Embed;
        static bool Image(string? _url, string? _file) => _file == null ? _url == null :
            _url?.Split('?')[0].EndsWith("/" + _file, StringComparison.Ordinal) == true;
        return old != null && old.Title == current.Title && old.Description == current.Description &&
            old.Color == current.Color && old.Footer?.Text == current.Footer?.Text &&
            old.Fields.SequenceEqual(current.Fields) && Image(old.Image?.Url, _trend) &&
            (_banner == null ? _message.Embeds.Count == 1 : _message.Embeds.Count == 2 && Image(_message.Embeds.First().Image?.Url, _banner)) &&
            Controls(_message.Components).SequenceEqual(Controls(_card.Components!.Components));
    }

    private sealed record Existing(ulong Id, string Filename);

    // Discord can omit embedded files from attachments. Only recover our own channel's CDN paths.
    private static List<Existing> Files(IUserMessage? _message)
    {
        if (_message == null) { return []; }
        var files = _message.Attachments.Select(_a => new Existing(_a.Id, _a.Filename)).ToList();
        var links = PanelLayout.Box(_message) is { } box ? PanelLayout.Images(box) : _message.Embeds.Select(_e => _e.Image?.Url);
        foreach (var link in links)
        {
            if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.Host is not ("cdn.discordapp.com" or "media.discordapp.net") ||
                url.AbsolutePath.Split('/') is not ["", "attachments", var channel, var file, var name] ||
                !ulong.TryParse(channel, out ulong owner) || owner != _message.Channel.Id ||
                !ulong.TryParse(file, out ulong id) || id == 0 || !name.EndsWith(".png", StringComparison.Ordinal) ||
                !(name.StartsWith("panel-", StringComparison.Ordinal) || name.StartsWith("trend-", StringComparison.Ordinal) ||
                    name.StartsWith("bot-body-", StringComparison.Ordinal) || name.StartsWith("backup-body-", StringComparison.Ordinal)) ||
                files.Any(_f => _f.Id == id || _f.Filename == name)) { continue; }
            files.Add(new(id, name));
        }
        return files;
    }

    internal static async Task<IUserMessage> WriteAsync(IMessageChannel _channel, IUserMessage? _old, Card _card,
        bool _canAttach, RequestOptions _options, AllowedMentions? _mentions = null, MessageFlags _flags = MessageFlags.None)
    {
        // Keep in-flight incidents in their original format. Discord cannot clear the V2 flag.
        bool panel = _card.Panel || _card.Report && (_old == null || PanelLayout.Box(_old) != null);
        var previous = Files(_old);
        Picture? art = null;
        bool legacySingle = _card.Report && _old?.Embeds.Count == 1;
        if (!legacySingle && _card.Banner != null && (_canAttach || previous.Count > 0))
        {
            try { art = Picture.Banner(_card.Banner); }
            catch (Exception error) when (error is IOException or InvalidDataException or OutOfMemoryException)
            {
                // Packaging failures must not suppress the diagnostic or its controls.
                art = null;
            }
        }
        var graph = _card.Trend;
        async Task<IUserMessage> SendAsync(bool _upload)
        {
            var add = new List<Picture>();
            var keep = new List<Existing>();
            string? Include(Picture? _file)
            {
                if (_file == null) { return null; }
                var found = previous.FirstOrDefault(_a => _a.Filename == _file.Name);
                if (found != null) { keep.Add(found); }
                else if (_upload) { add.Add(_file); }
                else { return null; }
                return _file.Name;
            }
            string? banner = Include(art);
            string? trend = Include(graph);
            bool replace = add.Count > 0 || keep.Count != previous.Count;
            var components = panel ? PanelLayout.Build(_card, banner, trend) : _card.Components!;
            if (_old != null && !replace && (panel
                ? PanelLayout.Box(_old) is { } old && PanelLayout.Same(old, components)
                : Same(_old, _card, banner, trend))) { return _old; }
            var body = trend == null ? _card.Embed : _card.Embed.ToEmbedBuilder().WithImageUrl("attachment://" + trend).Build();
            Embed[] embeds = panel ? [] : banner == null ? [body] :
                [new EmbedBuilder().WithColor(body.Color ?? new Color(0xf58232)).WithImageUrl("attachment://" + banner).Build(), body];
            var files = add.Select(_p => new FileAttachment(new MemoryStream(_p.Bytes, false), _p.Name)).ToList();
            try
            {
                if (_old == null)
                {
                    return files.Count == 0
                        ? await _channel.SendMessageAsync(embeds: embeds, components: components, allowedMentions: _mentions ?? AllowedMentions.None, options: _options, flags: _flags)
                        : await _channel.SendFilesAsync(files, embeds: embeds, components: components, allowedMentions: _mentions ?? AllowedMentions.None, options: _options, flags: _flags);
                }
                bool retain = replace || panel && keep.Count > 0 || previous.Count != _old.Attachments.Count;
                if (retain)
                {
                    files.AddRange(keep.Select(_a => new FileAttachment(Stream.Null, ChannelRest.C_Keep + _a.Id + "_" + _a.Filename)));
                }
                await _old.ModifyAsync(_p =>
                {
                    _p.Embeds = embeds;
                    _p.Components = components;
                    if (panel)
                    {
                        if (!string.IsNullOrEmpty(_old.Content)) { _p.Content = null; }
                        _p.Flags = MessageFlags.ComponentsV2;
                    }
                    _p.AllowedMentions = AllowedMentions.None;
                    if (retain) { _p.Attachments = files; }
                }, _options);
                return _old;
            }
            finally { foreach (var file in files) { file.Dispose(); } }
        }
        try { return await SendAsync(_canAttach); }
        catch (Discord.Net.HttpException error) when (_canAttach && (int)error.HttpCode is 400 or 403 or 413 &&
            new[] { art, graph }.Any(_p => _p != null && !previous.Any(_a => _a.Filename == _p.Name)))
        {
            return await SendAsync(false);
        }
    }
}
