"""Rank related music using only public track metadata and this guild's recent plays."""
import re
from urllib.parse import parse_qs, urlsplit

from discordbot.music.domain.model import Track, normalize_title


_GENRES = {
    "jazz": "jazz|재즈|ジャズ|爵士", "ballad": "ballad|발라드|バラード", "hip hop": "hip[ -]?hop|힙합|rap",
    "R&B": "r&b|rnb|알앤비", "rock": "rock|록|락", "metal": "metal|메탈",
    "EDM": "edm|electronic|일렉트로닉", "lofi": "lo[ -]?fi|로파이",
    "indie": "indie|인디", "acoustic": "acoustic|어쿠스틱", "classical": "classical|클래식",
    "city pop": "city ?pop|시티팝", "K-pop": "k[ -]?pop|케이팝", "J-pop": "j[ -]?pop|제이팝",
}
_MOODS = {
    "calm": "calm|chill|relaxing|soft|잔잔한?|편안한?|차분한?|힐링|癒し|轻松",
    "upbeat": "energetic|upbeat|신나는|신난다|경쾌한?|흥겨운",
    "sad": "sad|melancholy|슬픈|이별|쓸쓸한|切ない|伤感", "dreamy": "dreamy|몽환적?인?",
    "happy": "happy|cheerful|밝은|기분 좋은", "romantic": "romantic|달달한?|설레는",
}
_NON_MUSIC = re.compile(r"\b(?:reaction|interview|tutorial|vlog|리액션|인터뷰|브이로그|강좌)\b", re.IGNORECASE)


def _tags(title: str, vocabulary: dict[str, str]) -> set[str]:
    return {tag for tag, pattern in vocabulary.items()
            if re.search(rf"\b(?:{pattern})\b", title, re.IGNORECASE)}


def _video_id(url: str) -> str | None:
    parts = urlsplit(url)
    if parts.hostname == "youtu.be":
        key = parts.path.lstrip("/")
    elif parts.hostname in {"youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com"}:
        key = (parts.path.split("/")[2] if parts.path.startswith(("/shorts/", "/live/", "/embed/"))
               else parse_qs(parts.query).get("v", [""])[0])
    else:
        return None
    return key if re.fullmatch(r"[A-Za-z0-9_-]{11}", key) else None


def _artist(track: Track) -> str:
    name = track.uploader.removesuffix(" - Topic").strip()
    return "" if name == "알 수 없는 아티스트" else name


def _song_key(track: Track) -> str:
    # Shared artist words are not evidence that two different songs are duplicates.
    title = normalize_title(track.title)
    artist = normalize_title(_artist(track))
    if artist and title.startswith(artist + " "):
        title = title[len(artist) + 1:]
    elif match := re.match(r"^.+?\s+[-–—]\s+(.+)$", track.title):
        suffix = normalize_title(match[1])
        if title.endswith(" " + suffix):
            title = suffix
    return title.replace(" ", "")


def queries(seed: Track) -> tuple[str, ...]:
    video = _video_id(seed.url)
    result = [f"https://www.youtube.com/watch?v={video}&list=RD{video}"] if video else []
    artist = _artist(seed)
    title = normalize_title(seed.title)
    style = " ".join(sorted(_tags(seed.title, _GENRES) | _tags(seed.title, _MOODS)))
    featured = re.search(r"\b(?:feat|ft|with)\.?\s+([^()\[\]\-]+)", seed.title, re.IGNORECASE)
    related = featured[1].strip() if featured else f"{artist} {title} similar songs".strip()
    for term in (style, artist or title, related):
        if term:
            result.append("ytsearch10:" + term)
    return tuple(dict.fromkeys(result))[:3]


def choose(seed: Track, candidates: tuple[Track, ...], recent: tuple[Track, ...],
           preferences: tuple[Track, ...]) -> Track | None:
    # After a skip the seed may be an older request outside the recent window.
    recent = (*recent, seed) if seed not in recent else recent
    videos = {_video_id(t.url) or t.url for t in recent}
    songs = {_song_key(t) for t in recent}
    genres, moods = _tags(seed.title, _GENRES), _tags(seed.title, _MOODS)
    artists = {name.casefold() for t in preferences if (name := _artist(t))}
    preferred = {tag for t in preferences for tag in _tags(t.title, _GENRES) | _tags(t.title, _MOODS)}

    best, best_score = None, -1
    for track in candidates:
        if not 90 < track.duration < 600 or _NON_MUSIC.search(track.title):
            continue
        if (_video_id(track.url) or track.url) in videos or _song_key(track) in songs:
            continue
        genre, mood = _tags(track.title, _GENRES), _tags(track.title, _MOODS)
        genre_match, mood_match = bool(genres & genre), bool(moods & mood)
        if not (genre_match or mood_match) and ((genres and genre) or (moods and mood)):
            continue
        artist = _artist(track).casefold()
        # Musical continuity outweighs channel preference, including on compilations.
        points = 4 * genre_match + 7 * mood_match
        points += 2 * (artist in artists) + bool((genre | mood) & preferred)
        if artist and recent and _artist(recent[-1]).casefold() == artist:
            points -= 3
            if len(recent) >= 2 and _artist(recent[-2]).casefold() == artist:
                points -= 2
        # Provider order breaks ties, retaining the seed mix's own relevance ranking.
        if best is None or points > best_score:
            best, best_score = track, points
    return best
