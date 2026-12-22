using System.Text;
using System.Text.RegularExpressions;

namespace DiscordBot.Worker;

internal static class Suggest
{
    private static readonly Dictionary<string, string> S_Genres = new()
    {
        ["jazz"] = "jazz|재즈|ジャズ|爵士",
        ["ballad"] = "ballad|발라드|バラード",
        ["hip hop"] = "hip[ -]?hop|힙합|rap",
        ["R&B"] = "r&b|rnb|알앤비",
        ["rock"] = "rock|록|락",
        ["metal"] = "metal|메탈",
        ["EDM"] = "edm|electronic|일렉트로닉",
        ["lofi"] = "lo[ -]?fi|로파이",
        ["indie"] = "indie|인디",
        ["acoustic"] = "acoustic|어쿠스틱",
        ["classical"] = "classical|클래식",
        ["city pop"] = "city ?pop|시티팝",
        ["K-pop"] = "k[ -]?pop|케이팝",
        ["J-pop"] = "j[ -]?pop|제이팝"
    };
    private static readonly Dictionary<string, string> S_Moods = new()
    {
        ["calm"] = "calm|chill|relaxing|soft|잔잔한?|편안한?|차분한?|힐링|癒し|轻松",
        ["upbeat"] = "energetic|upbeat|신나는|신난다|경쾌한?|흥겨운",
        ["sad"] = "sad|melancholy|슬픈|이별|쓸쓸한|切ない|伤感",
        ["dreamy"] = "dreamy|몽환적?인?",
        ["happy"] = "happy|cheerful|밝은|기분 좋은",
        ["romantic"] = "romantic|달달한?|설레는"
    };
    private static HashSet<string> Tags(Track _track, Dictionary<string, string> _patterns) => _patterns
        .Where(_p => Regex.IsMatch(_track.Title, @"\b(?:" + _p.Value + @")\b", RegexOptions.IgnoreCase))
        .Select(_p => _p.Key).ToHashSet();
    private static string Artist(Track _t) => _t.Artist == "알 수 없는 아티스트" ? "" : Regex.Replace(_t.Artist, " - Topic$", "").Trim();
    private static string Normalize(string _name)
    {
        var raw = _name.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var name = Regex.Replace(raw, @"\([^)]*\)|\[[^\]]*\]|【[^】]*】", " ");
        name = Regex.Replace(name, @"\b(?:official(?: video)?|music video|lyric video|audio|live|cover|lyrics?|m/?v|remix|가사|공식|커버|라이브)\b", " ");
        return Regex.Replace(name, @"[\W_]+", " ").Trim() is { Length: > 0 } value ? value : raw.Trim();
    }
    private static string Key(Track _t)
    {
        var name = Normalize(_t.Title);
        string prefix = Normalize(Artist(_t)) + " ";
        var match = Regex.Match(_t.Title, @"^.+?\s+[-–—]\s+(.+)$");
        if (name.StartsWith(prefix, StringComparison.Ordinal)) { name = name[prefix.Length..]; }
        else if (match.Success && name.EndsWith(" " + Normalize(match.Groups[1].Value), StringComparison.Ordinal)) { name = Normalize(match.Groups[1].Value); }
        return name.Replace(" ", "");
    }
    internal static IEnumerable<string> Queries(Track _seed)
    {
        List<string> queries = [];
        if (_seed.Id != "") { queries.Add($"https://www.youtube.com/watch?v={_seed.Id}&list=RD{_seed.Id}"); }
        string style = string.Join(" ", Tags(_seed, S_Genres).Union(Tags(_seed, S_Moods)).Order(StringComparer.Ordinal));
        string artist = Artist(_seed), title = Normalize(_seed.Title);
        var feature = Regex.Match(_seed.Title, @"\b(?:feat|ft|with)\.?\s+([^()\[\]\-]+)", RegexOptions.IgnoreCase);
        foreach (string term in new[] { style, artist != "" ? artist : title, feature.Success ? feature.Groups[1].Value.Trim() : $"{artist} {title} similar songs".Trim() })
        { if (term != "") { queries.Add("ytsearch10:" + term); } }
        return queries.Distinct().Take(3);
    }
    internal static Track? Choose(Track _seed, Track[] _items, IEnumerable<Track> _recent, Track[] _preferred)
    {
        var history = _recent.TakeLast(50).ToList();
        if (!history.Contains(_seed)) { history.Add(_seed); }
        var keys = history.Select(Key).ToHashSet();
        var videos = history.Select(_s => _s.Id != "" ? _s.Id : _s.Url).ToHashSet();
        var genres = Tags(_seed, S_Genres); var moods = Tags(_seed, S_Moods);
        var artists = _preferred.Select(Artist).Where(_x => _x != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefs = _preferred.SelectMany(_s => Tags(_s, S_Genres).Union(Tags(_s, S_Moods))).ToHashSet();
        Track? best = null; int score = int.MinValue;
        foreach (var t in _items)
        {
            if (!t.Valid || t.Duration is <= 90 or >= 600 || Regex.IsMatch(t.Title, @"\b(?:reaction|interview|tutorial|vlog|리액션|인터뷰|브이로그|강좌)\b", RegexOptions.IgnoreCase) ||
                keys.Contains(Key(t)) || videos.Contains(t.Id != "" ? t.Id : t.Url)) { continue; }
            var g = Tags(t, S_Genres); var m = Tags(t, S_Moods);
            int value = (g.Overlaps(genres) ? 4 : 0) + (m.Overlaps(moods) ? 7 : 0);
            if (value == 0 && (g.Count * genres.Count + m.Count * moods.Count > 0)) { continue; }
            string artist = Artist(t);
            if (artists.Contains(artist)) { value += 2; }
            if (prefs.Overlaps(g) || prefs.Overlaps(m)) { value++; }
            bool Same(Track _other) => artist.Equals(Artist(_other), StringComparison.OrdinalIgnoreCase);
            if (artist != "" && Same(history[^1])) { value -= history.Count > 1 && Same(history[^2]) ? 5 : 3; }
            if (value > score) { score = value; best = t; }
        }
        return best;
    }
}
