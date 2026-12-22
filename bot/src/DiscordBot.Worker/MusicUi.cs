using Discord;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal sealed record KeyButton(string Id, string Label, ButtonStyle Style = ButtonStyle.Secondary, bool Off = false, string? Icon = null, bool Compact = false)
{
    internal ButtonBuilder Build(string _prefix, MusicIcons? _icons)
    {
        var emote = Icon == null ? null : _icons?.Get(Icon);
        var button = new ButtonBuilder().WithCustomId(_prefix + Id).WithStyle(Style).WithDisabled(Off);
        if (emote != null) { button.WithEmote(emote); }
        if (!Compact || emote == null) { button.WithLabel(Label); }
        return button;
    }
}

internal sealed class MusicIcons
{
    internal static readonly string[] S_Names = ["play", "pause", "skip", "save", "loop", "one", "auto", "volume", "mute", "search", "queue", "shelf", "more", "leave"];
    private readonly Dictionary<string, Emote> M_Items = new(StringComparer.Ordinal);
    internal MusicIcons(IEnumerable<Emote> _application)
    {
        foreach (var item in _application)
        {
            if (item.Id != 0 && item.Name.StartsWith("mp_", StringComparison.Ordinal) && S_Names.Contains(item.Name[3..]))
            { M_Items.TryAdd(item.Name[3..], item); }
        }
    }
    internal Emote? Get(string _name) => M_Items.GetValueOrDefault(_name);
}

internal sealed record Pick(string Label, string Value, bool Selected = false, string? Description = null);
internal sealed record MusicView(string Heading, string Body, KeyButton[][] Rows, string? Placeholder = null, Pick[]? Choices = null,
    bool Multi = false, string? Cover = null, string? Status = null, string? UpNext = null, bool MenuFirst = false, uint Accent = 0xf58232)
{
    internal MessageComponent Build(string _prefix, MusicIcons? _icons = null)
    {
        var box = new ContainerBuilder().WithAccentColor(new Color(Accent));
        if (Cover != null) { box.AddComponent(new MediaGalleryBuilder().AddItem(Cover, Heading + " 표지", false)); }
        string title = (Status == null ? "" : "-# " + Status + "\n") + "## " + Heading;
        box.AddComponent(new TextDisplayBuilder(Body.Length == 0 ? title : title + "\n" + Body));
        void AddMenu()
        {
            if (Choices is not { Length: > 0 }) { return; }
            var select = new SelectMenuBuilder().WithCustomId(_prefix + "pick").WithPlaceholder(Placeholder)
                .WithMinValues(Multi ? 0 : 1).WithMaxValues(Multi ? Choices.Length : 1);
            foreach (var item in Choices)
            {
                var option = new SelectMenuOptionBuilder().WithLabel(item.Label).WithValue(item.Value).WithDefault(item.Selected);
                if (!string.IsNullOrEmpty(item.Description)) { option.WithDescription(item.Description); }
                select.AddOption(option);
            }
            box.AddComponent(new ActionRowBuilder().WithSelectMenu(select));
        }
        if (MenuFirst) { AddMenu(); }
        foreach (var row in Rows)
        {
            var group = new ActionRowBuilder();
            foreach (var button in row) { group.WithButton(button.Build(_prefix, _icons)); }
            box.AddComponent(group);
        }
        if (UpNext != null)
        {
            box.AddComponent(new SeparatorBuilder());
            box.AddComponent(new SectionBuilder().AddComponent(new TextDisplayBuilder(UpNext))
                .WithAccessory(new KeyButton("queue", "대기열", Icon: "queue", Compact: true).Build(_prefix, _icons)));
        }
        if (!MenuFirst) { AddMenu(); }
        return new ComponentBuilderV2().AddComponent(box).Build();
    }
}


internal sealed class MusicPage(string _kind, Track[] _tracks, long _revision)
{
    internal string Kind { get; } = _kind;
    internal Track[] Tracks { get; } = _tracks;
    internal long Revision { get; } = _revision;
    internal int Index { get; private set; }
    internal bool Deleting { get; private set; }
    internal SortedSet<int> Selected { get; private set; } = [];
    private int Pages => Math.Max(1, (Tracks.Length + 24) / 25);
    private IEnumerable<int> Range => Enumerable.Range(Index * 25, Math.Min(25, Tracks.Length - Index * 25));

    internal bool Change(string _action, IEnumerable<string>? _values = null)
    {
        var next = new SortedSet<int>(Selected);
        switch (_action)
        {
            case "previous" when Index > 0: Index--; return true;
            case "next" when Index + 1 < Pages: Index++; return true;
            case "page": next.UnionWith(Range); break;
            case "all": next.UnionWith(Enumerable.Range(0, Tracks.Length)); break;
            case "none": next.Clear(); break;
            case "mode": Deleting = !Deleting; break;
            case "pick" when _values != null:
                next.ExceptWith(Range);
                foreach (var value in _values)
                {
                    if (!int.TryParse(value, out int i) || !Range.Contains(i)) { return false; }
                    next.Add(i);
                }
                break;
            default: return false;
        }
        if (next.Count > 50) { return false; }
        Selected = next; return true;
    }

    internal MusicView Render()
    {
        bool empty = Selected.Count == 0;
        bool shelf = Kind == "shelf", search = Kind == "search";
        var title = search ? "검색 결과" : shelf ? "내 보관함" : "재생 대기열";
        if (Tracks.Length == 0)
        {
            return new(title, shelf ? "재생 중인 곡의 저장 버튼으로 첫 곡을 담아 보세요." : "노래 검색에서 곡을 골라 주세요.", []);
        }
        var info = $"{Tracks.Length}곡";
        if (Pages > 1) { info += $"  ·  {Index + 1}/{Pages} 페이지"; }
        if (shelf) { info += Deleting ? "  ·  삭제 모드" : "  ·  추가 모드"; }
        if (!search) { info += $"  ·  {Selected.Count}곡 선택"; }
        string preview = string.Join("\n", Range.Take(3).Select(_i => MusicUi.Line(Tracks[_i], _i + 1)));
        List<KeyButton[]> rows = [];
        if (Kind == "queue")
        {
            rows.Add([new("first", "맨 위로", Off: empty || Tracks.Length < 2), new("shuffle", "섞기", Off: Tracks.Length < 2)]);
            rows.Add([new("remove", "선택 곡 삭제", Off: empty), new("clear", "전체 삭제")]);
        }
        if (shelf)
        {
            rows.Add([new("page", "페이지 선택", Off: Range.All(Selected.Contains)), new("all", "전체 선택", Off: Tracks.Length > 50 || Selected.Count == Tracks.Length), new("none", "선택 해제", Off: empty)]);
            rows.Add([Deleting ? new("delete", "선택 곡 삭제", ButtonStyle.Danger, empty) : new("add", "대기열에 추가", ButtonStyle.Primary, empty),
                new("mode", Deleting ? "추가 모드" : "삭제 모드")]);
        }
        if (Pages > 1) { rows.Add([new("previous", "이전", Off: Index == 0), new("next", "다음", Off: Index == Pages - 1)]); }
        string hint = search ? "신청할 곡 선택" : shelf ? "보관함에서 선택" : "관리할 곡 선택";
        var choices = Range.Select(_i => new Pick($"{_i + 1}. {MusicUi.Label(Tracks[_i].Title, 80)}", _i.ToString(), Selected.Contains(_i), MusicUi.Byline(Tracks[_i]))).ToArray();
        string limit = !search && Tracks.Length > 50 ? "\n-# 한 번에 최대 50곡까지 선택할 수 있어요." : "";
        return new(title, $"-# {info}\n{preview}{limit}", rows.ToArray(), hint, choices, !search, MenuFirst: true);
    }
}

internal static class MusicUi
{
    internal const string C_Denied = "봇과 같은 음성 채널에서만 조작할 수 있습니다.";
    internal const string C_Stale = "상태가 변경되었거나 시간이 지났습니다. 최신 패널에서 다시 시도하세요.";
    internal static string Label(string _value, int _max)
    {
        string text = Regex.Replace(_value, @"[\p{Cc}\p{Cf}*_~<>@#|\[\]`\\]", " ").Trim();
        if (text == "") { return "제목 없음"; }
        return text.Length <= _max ? text : text[..(_max - (char.IsHighSurrogate(text[_max - 2]) ? 2 : 1))].TrimEnd() + "…";
    }
    internal static Track[] Shelf(Song[] _songs, long _user, Playing _state)
    {
        var known = _state.Queue.Prepend(_state.Current).OfType<Track>().GroupBy(_t => Track.Single(_t.Url)).ToDictionary(_g => _g.Key, _g => _g.First());
        return _songs.Select(_s => known.TryGetValue(Track.Single(_s.Url), out var item) ? item with { Url = _s.Url, Title = _s.Title, User = _user } : new Track(_s.Url, _s.Title, 0, _user)).ToArray();
    }

    private static string Time(int _seconds) => _seconds >= 3600
        ? $"{_seconds / 3600}:{_seconds / 60 % 60:00}:{_seconds % 60:00}" : $"{_seconds / 60}:{_seconds % 60:00}";

    internal static string Byline(Track _song, bool _time = true)
    {
        string artist = string.IsNullOrWhiteSpace(_song.Artist) ? "" : Label(_song.Artist, 42);
        string time = _time && _song.Duration > 0 ? Time(_song.Duration) : "";
        return artist.Length == 0 ? time : time.Length == 0 ? artist : $"{artist} · {time}";
    }

    internal static string Line(Track _song, int _position, bool _time = true)
    {
        var detail = Byline(_song, _time);
        return $"`{_position}`  **{Label(_song.Title, 52)}**" + (detail.Length > 0 ? " · " + detail : "");
    }

    internal static string Progress(int _elapsed, int _total)
    {
        int elapsed = Math.Max(0, _elapsed);
        if (_total <= 0)
        {
            int dot = 6 - Math.Abs(elapsed / 8 % 12 - 6);
            return $"`{Time(elapsed)}  {new string('·', dot)}●{new string('·', 6 - dot)}` 경과 · 길이 미상";
        }
        elapsed = Math.Min(elapsed, _total);
        int width = _total >= 3600 ? 12 : 18;
        int steps = (int)((long)elapsed * width * 2 / _total);
        int filled = steps / 2;
        string marker = steps % 2 == 0 ? "●" : "╸●";
        return $"`{Time(elapsed)}  {new string('━', filled)}{marker}{new string('─', width - filled - steps % 2)}  {Time(_total)}`";
    }

    internal static string? Cover(string? _url, string? _id = null)
    {
        if (_url is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(_url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo != "" || uri.Host is not ("i.ytimg.com" or "img.youtube.com") ||
            !Regex.IsMatch(uri.AbsolutePath, @"^/vi(?:_webp)?/[A-Za-z0-9_-]{11}/[A-Za-z0-9_-]+\.(?:jpg|webp|png)$"))
        { return null; }
        return _id == null || uri.Segments[2] == _id + "/" ? uri.GetLeftPart(UriPartial.Path) : null;
    }

    internal static MusicView Panel(Playing _s, IReadOnlyList<(Song Song, long Count)> _top, bool _trial = true, bool _connecting = false)
    {
        var t = _s.Current;
        string mode = _s.Loop switch { Repeat.SONG => "한 곡 반복", Repeat.QUEUE => "전체 반복", _ => "반복 없음" };
        string vol = _s.Volume == 0 ? "음소거" : $"음량 {Math.Min(2, _s.Volume) * 100:0.##}%";
        var loop = new KeyButton("loop", "반복", _s.Loop == Repeat.NONE ? ButtonStyle.Secondary : ButtonStyle.Success,
            Icon: _s.Loop == Repeat.SONG ? "one" : "loop", Compact: true);
        var auto = new KeyButton("auto", "추천", _s.Auto ? ButtonStyle.Success : ButtonStyle.Secondary, Icon: "auto");
        var volume = new KeyButton("volume", "음량", Icon: _s.Volume == 0 ? "mute" : "volume", Compact: true);
        var more = new KeyButton("more", "더보기", Icon: "more", Compact: true);
        var search = new KeyButton("search", "검색", t == null ? ButtonStyle.Primary : ButtonStyle.Secondary, Icon: "search", Compact: t != null);
        var shelf = new KeyButton("shelf", "보관함", Icon: "shelf");
        string? next = _s.Queue.Length == 0 ? null : $"**다음 재생**  ·  {_s.Queue.Length}곡\n" +
            string.Join("\n", _s.Queue.Take(2).Select((_song, _i) => Line(_song, _i + 1, false)));
        var picks = _top.Take(3).Select((_x, _i) => new Pick(Label(_x.Song.Title, 88), _i.ToString(), Description: $"{_i + 1}위 · {_x.Count}회 재생")).ToArray();
        string title, body;
        string status = _connecting && _s.Status == "준비 중" ? "음성 연결 중" : _s.Status;
        List<KeyButton[]> rows = [];
        if (t != null)
        {
            title = Label(t.Title, 90);
            string artist = t.MissingArtist ? "아티스트 미상" : Label(t.Artist, 56);
            if (!_trial && Track.Link(t.Url) != null && Regex.IsMatch(t.Id, "^[a-zA-Z0-9_-]{11}$")) { artist += $"  ·  [원곡](<https://youtu.be/{t.Id}>)"; }
            string requester = _trial ? "시험 멤버" : $"<@{t.User}>";
            body = $"{artist}\n{Progress(_s.Elapsed, t.Duration)}\n-# {mode}  ·  {vol}  ·  신청 {requester}";
            if (_s.Loop == Repeat.QUEUE) { body += "\n-# 건너뛴 곡도 다시 재생됩니다."; }
            rows.Add([loop, new("favorite", "♡", Icon: "save", Compact: true),
                new("pause", _s.Paused ? "재생" : "⏸︎", ButtonStyle.Primary, !_s.Paused && _s.Status != "재생 중", _s.Paused ? "play" : "pause", true),
                new("skip", "다음", Icon: "skip", Compact: true), volume]);
            rows.Add([search, shelf, auto, more]);
        }
        else
        {
            bool failed = status == "재생 실패";
            title = failed ? "곡을 재생하지 못했어요" : "음악 주크박스";
            if (!failed) { status = _s.Voice.HasValue ? "재생 대기 · 음성 연결됨" : "재생 대기"; }
            body = (failed ? "다른 곡을 선택해 주세요." : "검색하거나 보관함에서 곡을 골라 주세요.") + $"\n-# {mode}  ·  {vol}";
            rows.Add(next == null ? [search, shelf, new("queue", "대기열", Icon: "queue")] : [search, shelf]);
            rows.Add(_s.Voice.HasValue ? [loop, auto, volume, more] : [loop, auto, volume]);
        }
        if (_s.Failure is { } reason) { body += "\n-# " + (t != null ? "직전 " : "") + reason; }
        if (_s.Auto) { status += " · 자동 추천 켜짐"; }
        return new(title, body, rows.ToArray(), "서버 인기곡에서 추가", picks, Cover: t == null ? null : Cover(t.Thumbnail, t.Id) ?? MusicArt.C_Url, Status: status, UpNext: next);
    }

    internal static MusicView More(Playing _s) => new("더보기", _s.Queue.Length == 0 ? "대기 중인 곡이 없습니다." : $"대기 중인 곡 {_s.Queue.Length}곡",
        [_s.Queue.Length == 0 && _s.Current != null ? [new("queue", "대기열", Icon: "queue"), new("leave", "음성 퇴장", Icon: "leave")] : [new("leave", "음성 퇴장", Icon: "leave")]]);

    internal static MusicView Notice(string _text) => new(_text == C_Stale ? "유효하지 않은 조작" : "조작 권한", _text, []);
    internal static MusicView Confirm(string _action, Playing _s, int _count)
    {
        string title = _action switch { "leave" => "음성 퇴장", "clear" => "대기열 전체 삭제", _ => "보관함 선택 삭제" };
        string warning = _action == "leave" ? $"{_s.Status} · 현재 곡 {(_s.Current == null ? "없음" : Label(_s.Current.Title, 64))}\n대기곡 {_s.Queue.Length}곡을 지우고 퇴장합니다." : $"{_count}곡을 삭제합니다.";
        return new(title, warning + "\n-# 30초 안에 확인해 주세요.", [[new("no", "취소"), new("yes", _action == "leave" ? "퇴장" : "삭제", ButtonStyle.Danger)]]);
    }
    internal static Modal Form(string _kind, string _id, double _volume = 0) =>
        _kind == "volume" ? new ModalBuilder().WithTitle("음량 설정").WithCustomId(_id)
            .AddTextInput("음량 (%)", "answer", TextInputStyle.Short, maxLength: 16, value: (_volume * 100).ToString("0.####", CultureInfo.InvariantCulture),
                description: "0~200 사이의 숫자 · 0은 음소거").Build() :
            new ModalBuilder().WithTitle("노래 검색").WithCustomId(_id).AddTextInput("곡명, 아티스트 또는 YouTube 링크", "answer", TextInputStyle.Short,
                placeholder: "곡 제목을 입력하세요", maxLength: 2048).Build();
}

// RefreshAsync serializes access. Cache bounded, expiring verdicts, never remote image bytes.
internal sealed class MusicCover
{
    private static readonly HttpClient S_Web = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Dictionary<string, (bool Visible, DateTimeOffset Until)> M_Checks = [];
    internal async Task<string?> ResolveAsync(Track? _song, CancellationToken _ct, HttpClient? _client = null)
    {
        if (_song == null) { return null; }
        var id = _song.Id;
        if (id.Length != 11) { return MusicArt.C_Url; }
        var image = MusicUi.Cover(_song.Thumbnail, id);
        string root = $"https://i.ytimg.com/vi/{id}/";
        // Prefer the provider's original/high-resolution selection over generic stills.
        string?[] candidates = [image != null && !image.EndsWith("/hqdefault.jpg", StringComparison.Ordinal) ? image : null,
            root + "maxresdefault.jpg", root + "hqdefault.jpg"];
        foreach (var url in candidates.Distinct())
        {
            if (await CheckAsync(url, _ct, _client) is { } verified) { return verified; }
        }
        return MusicArt.C_Url;
    }

    internal async Task<string?> CheckAsync(string? _url, CancellationToken _ct, HttpClient? _client = null)
    {
        string? url = MusicUi.Cover(_url);
        if (url == null) { return null; }
        if (M_Checks.TryGetValue(url, out var hit) && hit.Until > DateTimeOffset.UtcNow) { return hit.Visible ? url : null; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeout.CancelAfter(1800);
        bool ok;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var result = await (_client ?? S_Web).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            ok = result.StatusCode == System.Net.HttpStatusCode.OK && result.Content.Headers.ContentType?.MediaType is "image/jpeg" or "image/webp" or "image/png";
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested) { ok = false; }
        catch (HttpRequestException) { ok = false; }
        _ct.ThrowIfCancellationRequested();
        if (M_Checks.Count >= 96) { M_Checks.Remove(M_Checks.MinBy(_x => _x.Value.Until).Key); }
        M_Checks[url] = (ok, DateTimeOffset.UtcNow.AddSeconds(ok ? 21600 : 60));
        return ok ? url : null;
    }
}
