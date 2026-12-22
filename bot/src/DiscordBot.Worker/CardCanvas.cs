using System.Globalization;
using System.Text;
using SkiaSharp;
using static DiscordBot.Worker.CardArt;
using static System.FormattableString;

namespace DiscordBot.Worker;

internal sealed partial class CardCanvas(CardArt _art, Dictionary<string, byte[]> _images, CancellationToken _token) : IDisposable
{
    private SKBitmap M_Image = null!;
    private SKCanvas M_Canvas = null!;
    private readonly SKPaint M_Paint = new() { IsAntialias = true };
    private static readonly SKColor S_Line = new(83, 89, 90);

    internal static string Shorten(string _text, int _length)
    {
        if (_text.Length <= _length) { return _text; }
        int end = StringInfo.ParseCombiningCharacters(_text).Last(_i => _i < _length);
        return _text[..end] + "…";
    }

    private static string Clean(string _text, SKFont _font)
    {
        var elements = StringInfo.GetTextElementEnumerator(Shorten(_text, 150).Normalize());
        var result = new StringBuilder();
        while (elements.MoveNext())
        {
            var item = elements.GetTextElement();
            if (char.IsControl(item[0]) || char.GetUnicodeCategory(item, 0) == UnicodeCategory.Format) { continue; }
            result.Append(_font.ContainsGlyphs(item) ? item : "◇");
        }
        return result.Length == 0 ? "—" : result.ToString();
    }

    private void Label(string _value, float _x, float _y, float _size, float _width, SKColor _color,
        SKTypeface? _face = null, SKTextAlign _align = SKTextAlign.Left, bool _preserve = false)
    {
        using var font = new SKFont(_face ?? _art.Text, _size) { Subpixel = true };
        string value = Clean(_value, font);
        float width = font.MeasureText(value);
        if (width > _width)
        {
            bool number = _preserve || _face == _art.Digits;
            font.Size *= Math.Max(number ? .32f : .74f, _width / width);
            if (number)
            {
                font.ScaleX *= Math.Min(1, (_width - 2) / font.MeasureText(value));
            }
            while (!number && font.MeasureText(value) > _width && value.Length > 1)
            {
                value = Shorten(value, value.Length - 1);
            }
        }
        M_Paint.Color = _color;
        M_Canvas.DrawText(value, _x, _y, _align, font, M_Paint);
    }

    private void Box(float _x, float _y, float _w, float _h, SKColor _color)
    {
        M_Paint.Color = _color;
        M_Canvas.DrawRect(_x, _y, _w, _h, M_Paint);
    }

    private void Stroke(float _x, float _y, float _toX, float _toY, float _width, SKColor _color)
    {
        M_Paint.Color = _color;
        M_Paint.StrokeWidth = _width;
        M_Canvas.DrawLine(_x, _y, _toX, _toY, M_Paint);
    }

    private void Arc(float _x, float _y, float _radius, float _start, float _angle, float _width, SKColor _color)
    {
        M_Paint.Color = _color;
        M_Paint.StrokeWidth = _width;
        M_Paint.Style = SKPaintStyle.Stroke;
        M_Canvas.DrawArc(new(_x - _radius, _y - _radius, _x + _radius, _y + _radius), _start, _angle, false, M_Paint);
        M_Paint.Style = SKPaintStyle.Fill;
    }

    private void Begin(int _height, string _server, string _tag)
    {
        M_Image = new SKBitmap(1200, _height);
        M_Canvas = new SKCanvas(M_Image);
        M_Canvas.Clear(SKColors.Transparent);
        using var frame = new SKRoundRect(new(0, 0, 1200, _height), 24);
        M_Canvas.ClipRoundRect(frame, antialias: true);
        Box(0, 0, 1200, _height, S_Base);
        M_Canvas.DrawBitmap(_art.Grid, 0, 0, new SKSamplingOptions());
        Box(0, 0, 8, _height, S_Orange);
        for (int i = 0; i < 3; i++)
        {
            float x = 60 + i * 17;
            Stroke(x, 70, x + 13, 40, 10, S_Orange);
        }
        Label(_server, 131, 69, 35, 648, S_Paper, _art.Bold);
        Label(string.Join(' ', _tag.ToCharArray()), 1144, 66, 27, 326, S_Paper, _art.Bold, SKTextAlign.Right);
        Box(54, 106, 1090, 1.5f, S_Line);
        Box(54, 105, 60, 4, S_Orange);
    }

    private void Avatar(Person _person, float _x, float _y, float _r)
    {
        _token.ThrowIfCancellationRequested();
        using var state = new SKAutoCanvasRestore(M_Canvas);
        using var builder = new SKPathBuilder();
        builder.AddCircle(_x, _y, _r);
        using var circle = builder.Detach();
        M_Canvas.ClipPath(circle, antialias: true);
        M_Canvas.DrawColor(new SKColor(52, 60, 65));
        if (_person.Avatar != null && _images.TryGetValue(_person.Avatar, out var bytes))
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is { EncodedFormat: SKEncodedImageFormat.Png, Info.Width: > 0 and <= 512, Info.Height: > 0 and <= 512 })
            {
                int w = codec.Info.Width, h = codec.Info.Height;
                using var bitmap = new SKBitmap(w, h);
                if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success)
                {
                    float r = Math.Min(w, h) / 2f;
                    using var image = SKImage.FromBitmap(bitmap);
                    M_Canvas.DrawImage(image, new SKRect(w / 2f - r, h / 2f - r, w / 2f + r, h / 2f + r),
                        new(_x - _r, _y - _r, _x + _r, _y + _r), new SKSamplingOptions(SKFilterMode.Linear));
                    return;
                }
            }
        }
        M_Canvas.Translate(_x, _y);
        M_Canvas.Scale(_r / 100);
        M_Paint.Color = S_Gold;
        M_Canvas.DrawCircle(27, -27, 27, M_Paint);
        using var hills = SKPath.ParseSvgPathData("M-110 42L-37 -34L23 19L53 -8L110 55V110H-110Z");
        M_Paint.Color = S_Steel;
        M_Canvas.DrawPath(hills, M_Paint);
        using var ridge = SKPath.ParseSvgPathData("M-110 75L-60 31L-25 47L15 16L28 23L110 -23V110H-110Z");
        M_Paint.Color = S_Base;
        M_Canvas.DrawPath(ridge, M_Paint);
    }

    internal string Profile(string _server, Standing _row)
    {
        Begin(720, _server, "PROFILE");
        var m = _row.Data;
        int level = m.Level, grade = Grade(level);
        var p = Progress.From(m);
        Avatar(_row.Person, 220, 331, 130);
        Arc(220, 331, 144, 0, 360, 3, S_Line);
        Arc(220, 331, 144, -90, 360 * p.Ratio, 6, S_Orange);
        for (int i = 0; i < 60; i++)
        {
            using var tick = new SKAutoCanvasRestore(M_Canvas);
            M_Canvas.RotateDegrees(6 * i, 220, 331);
            Stroke(220, 178, 220, i % 5 == 0 ? 158 : 167, i % 5 == 0 ? 5 : 2.5f, i < p.Ratio * 60 ? S_Orange : S_Steel);
        }
        Label(_row.Name, 442, 244, 75, 476, S_Paper, _art.Bold);
        Label("서버 순위", 1137, 190, 31, 192, S_Label, null, SKTextAlign.Right);
        Label("#" + _row.Place, 1137, 270, 85, 197, S_Orange, _art.Digits, SKTextAlign.Right);
        Badge(M_Canvas, grade, 477, 326, 78);
        Label($"LV. {level:00}", 532, 349, 58, 160, S_Orange, _art.Digits);
        Label(Invariant($"{p.Earned:N0} / {p.Needed:N0} XP"), 1137, 348, 39, 435, S_Paper, _art.Bold, SKTextAlign.Right, true);
        for (int i = 0; i < 20; i++)
        {
            float x = 443 + i * 34.8f;
            Box(x, 378, 32, 25, S_Line);
            Box(x, 378, 32 * Math.Clamp(20 * p.Ratio - i, 0, 1), 25, S_Orange);
        }
        Label(Invariant($"다음 레벨까지 {p.Needed - p.Earned:N0} XP"), 442, 464, 36, 510, S_Paper, _preserve: true);
        Label(p.Percent, 1137, 465, 42, 177, S_Orange, _art.Bold, SKTextAlign.Right);
        Box(54, 533, 1090, 1.5f, S_Line);
        string time = Invariant($"{(long)(m.Seconds / 3600):N0}시간 {(int)(m.Seconds % 3600 / 60)}분");
        string[] labels = ["누적 XP", "채팅 XP", "음성 XP", "음성 체류"];
        string[] values = [Invariant($"{m.Total:N0}"), Invariant($"{m.Xp:N0}"), Invariant($"{m.Voice:N0}"), time];
        for (int i = 0; i < 4; i++)
        {
            float x = 57 + 273 * i;
            if (i != 0) { Box(x - 30, 576, 1.5f, 99, S_Line); }
            Label(labels[i], x, 601, 32, 240, S_Label);
            Label(values[i], x, 671, i == 3 ? 43 : 64, i == 3 ? 275 : 230, S_Paper, i == 3 ? _art.Bold : _art.Digits, _preserve: true);
        }
        return $"{_server} · {_row.Name} · 레벨 {level}, 문장 {grade}, 서버 순위 {_row.Place}. " +
            $"진행 {p.Earned}/{p.Needed} XP ({p.Percent}), 남은 {p.Needed - p.Earned} XP. 누적 {m.Total}, 채팅 {m.Xp}, 음성 {m.Voice} XP. 음성 체류 {time}.";
    }

    internal string Ranking(string _server, Standing[] _rows)
    {
        Begin(362 + 150 * _rows.Length + (_rows.Length > 10 ? 66 : 0), _server, "LEADERBOARD");
        Label("경험치 랭킹", 54, 214, 60, 730, S_Paper, _art.Bold);
        Label("TOP 10", 1144, 214, 56, 250, S_Orange, _art.Digits, SKTextAlign.Right);
        Label("순위", 119, 304, 32, 105, S_Label, null, SKTextAlign.Center);
        Label("멤버", 309, 304, 32, 200, S_Label);
        Label("레벨", 820, 304, 32, 144, S_Label, null, SKTextAlign.Center);
        Label("누적 XP", 1118, 304, 32, 200, S_Label, null, SKTextAlign.Right);
        var alt = new StringBuilder($"{_server} · 경험치 랭킹 TOP 10. 막대는 1위 대비 누적 XP.");
        for (int i = 0; i < _rows.Length; i++)
        {
            var row = _rows[i];
            int level = row.Data.Level;
            float y = 330 + i * 150;
            if (i == 10)
            {
                Label("내 순위", 54, y + 43, 31, 480, S_Orange, _art.Bold);
                y += 66;
            }
            var metal = i switch { 0 => S_Orange, 1 => new SKColor(216, 225, 229), 2 => new SKColor(210, 151, 111), _ => S_Steel };
            Box(54, y, 1092, 140, i == 0 ? new(66, 49, 39) : i % 2 == 1 ? new(35, 39, 42) : new(41, 45, 48));
            if (i < 3)
            {
                Box(54, y, 7, 140, metal);
                for (int j = 0; j <= i; j++) { Box(97 + (2 - i) * 8 + j * 16, y + 112, 12, 4, metal); }
            }
            if (i == 0)
            {
                using var state = new SKAutoCanvasRestore(M_Canvas);
                M_Canvas.ClipRect(new(54, y, 1146, y + 140));
                for (int j = 0; j < 18; j++)
                {
                    Stroke(846 + j * 18, y + 140, 925 + j * 18, y, 5, S_Gold.WithAlpha(16));
                }
            }
            if (row.Mine)
            {
                Box(54, y, 1092, 2, S_Orange);
                Box(54, y + 138, 1092, 2, S_Orange);
                Box(606, y + 26, 63, 52, S_Orange);
                Label("나", 637, y + 64, 31, 55, S_Base, _art.Bold, SKTextAlign.Center);
            }
            Label(row.Place, 119, y + 93, 66, 106, metal, _art.Digits, SKTextAlign.Center);
            Avatar(row.Person, 235, y + 70, 49);
            Label(row.Name, 309, y + 83, 47, row.Mine ? 283 : 360, S_Paper, _art.Bold);
            float ratio = _rows[0].Data.Total == 0 ? 0 : (float)row.Data.Total / _rows[0].Data.Total;
            Box(309, y + 108, 356, 7, S_Line);
            Box(309, y + 108, 356 * ratio, 7, i == 0 ? metal : S_Label);
            Badge(M_Canvas, Grade(level), 747, y + 70, 68);
            Label($"LV. {level:00}", 893, y + 89, 48, 103, S_Paper, _art.Digits, SKTextAlign.Right);
            Label(Invariant($"{row.Data.Total:N0}"), 1118, y + 95, 68, 206, i == 0 ? metal : S_Paper, _art.Digits, SKTextAlign.Right);
            alt.Append($"\n{row.Place}위 {(row.Mine ? "나 · " : "")}{Shorten(row.Name, 36)} · 레벨 {level}, 문장 {Grade(level)}, {row.Data.Total} XP");
        }
        return alt.ToString();
    }

    internal byte[] Encode()
    {
        using var pixels = M_Image.PeekPixels();
        using var data = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 3));
        return data?.ToArray() ?? throw new InvalidDataException("png");
    }

    public void Dispose()
    {
        M_Paint.Dispose();
        M_Canvas?.Dispose();
        M_Image?.Dispose();
    }
}
