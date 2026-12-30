using SkiaSharp;
using static DiscordBot.Worker.CardArt;
using static System.FormattableString;

namespace DiscordBot.Worker;

internal sealed partial class CardCanvas
{
    private void Night()
    {
        M_Image = new SKBitmap(1200, 720);
        M_Canvas = new SKCanvas(M_Image);
        var random = new Random(91);
        using var city = new SKBitmap(600, 360);
        using var canvas = new SKCanvas(city);
        using var sky = SKShader.CreateLinearGradient(new(0, 0), new(0, 345),
            [new(13, 19, 25), new(77, 99, 119), new(25, 31, 39)], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = sky };
        canvas.DrawPaint(paint);
        paint.Shader = null;
        SKColor[] lights = [new(255, 136, 68), new(251, 201, 145), new(178, 215, 243), new(210, 221, 237)];
        for (int layer = 0; layer < 2; layer++)
        {
            for (int x = -18; x < 600;)
            {
                int w = random.Next(24, 62), top = random.Next(15, 148) + layer * 105;
                paint.Color = new SKColor(14, 21, 28, (byte)(80 + layer * 65));
                canvas.DrawRect(x, top, w, 360 - top, paint);
                for (int y = top + 7; y < 335; y += 11)
                {
                    for (int j = x + 6; j < x + w - 2; j += 9)
                    {
                        if (random.Next(4) != 0) { continue; }
                        paint.Color = lights[random.Next(4)].WithAlpha((byte)random.Next(40, 175));
                        canvas.DrawRect(j, y, 4, 5, paint);
                    }
                }
                x += w + random.Next(2, 10);
            }
        }
        for (int i = 0; i < 270; i++)
        {
            paint.Color = lights[random.Next(4)].WithAlpha((byte)random.Next(90, 255));
            canvas.DrawCircle(random.Next(600), random.Next(165, 324), random.Next(1, 5), paint);
        }
        using var blur = SKImageFilter.CreateBlur(3.7f, 3.7f, SKShaderTileMode.Clamp);
        paint.ImageFilter = blur;
        paint.Color = SKColors.White;
        M_Canvas.DrawBitmap(city, new SKRect(0, 0, 1200, 720), new SKSamplingOptions(SKFilterMode.Linear), paint);
        for (int i = 0; i < 370; i++)
        {
            M_Paint.Color = S_Paper.WithAlpha((byte)random.Next(25, 155));
            M_Canvas.DrawCircle(random.Next(1200), random.Next(680), random.Next(4, 16) / 10f, M_Paint);
        }
    }

    private void ProfileBox(float _x, float _y, float _w, float _h)
    {
        Box(_x, _y, _w, _h, new(9, 13, 18, 161));
        M_Paint.Style = SKPaintStyle.Stroke;
        M_Paint.StrokeWidth = 1.5f;
        Box(_x, _y, _w, _h, S_Paper.WithAlpha(69));
        M_Paint.Style = SKPaintStyle.Fill;
        foreach (float x in new[] { _x, _x + _w })
        {
            foreach (float y in new[] { _y, _y + _h }) { Box(x - 1.6f, y - 1.6f, 3.2f, 3.2f, S_Paper.WithAlpha(190)); }
        }
    }

    private void Icon(string _path, float _x, float _y, float _width, SKColor _color)
    {
        using var path = SKPath.ParseSvgPathData(_path);
        M_Paint.Style = _width > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill;
        M_Paint.StrokeWidth = _width;
        M_Paint.Color = _color;
        using var state = new SKAutoCanvasRestore(M_Canvas);
        M_Canvas.Translate(_x, _y);
        M_Canvas.DrawPath(path, M_Paint);
        M_Paint.Style = SKPaintStyle.Fill;
    }

    private void Medal(int _y, bool _chat)
    {
        Arc(643, _y, 90, 0, 360, 1, S_Paper.WithAlpha(126));
        Arc(643, _y, 85, 0, 360, 2, S_Paper.WithAlpha(70));
        for (int i = 0; i < 4; i++) { Arc(643, _y, 87, i * 90 - 8, 16, 2, S_Paper); }
        Icon("M-19 -51L0 -61L19 -51M-19 51L0 61L19 51", 643, _y, 3, S_Paper);
        Icon("M-25 -49L-45 -37L-57 -9L-54 18L-33 41L-17 46L-37 26L-44 2L-39 -23Z " +
            "M25 -49L45 -37L57 -9L54 18L33 41L17 46L37 26L44 2L39 -23Z", 643, _y, 0, S_Paper);
        if (_chat)
        {
            Icon("M-32 -23H32V14H0L-18 30V14H-32Z", 643, _y, 4.5f, S_Paper);
            for (int x = 626; x <= 654; x += 14) { Box(x, _y - 7, 6, 6, S_Paper); }
        }
        else
        {
            Icon("M-28 0V-5A28 28 0 0 1 28 -5V9Q28 28 1 27", 643, _y, 4.5f, S_Paper);
            Icon("M-31 -6h14v23h-14ZM17 -6h14v23h-14ZM-6 23h14v8h-14Z", 643, _y, 0, S_Paper);
        }
    }

    private void Dial(float _progress)
    {
        var accent = new SKColor(255, 151, 45);
        Arc(268, 299, 158, 0, 360, 1, S_Paper.WithAlpha(91));
        Arc(268, 299, 145, 0, 360, 1, S_Paper.WithAlpha(80));
        Arc(268, 299, 149, 0, 360, 6, S_Paper.WithAlpha(38));
        float angle = 360 * _progress;
        if (angle > 0)
        {
            using var glow = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 9);
            M_Paint.MaskFilter = glow;
            Arc(268, 299, 149, -90, angle, 16, accent.WithAlpha(122));
            M_Paint.MaskFilter = null;
            Arc(268, 299, 149, -90, angle, 6, accent);
            Arc(268, 299, 143, -90, angle, 2, accent);
        }
        for (int i = 0; i < 120; i++)
        {
            using var tick = new SKAutoCanvasRestore(M_Canvas);
            M_Canvas.RotateDegrees(i * 3, 268, 299);
            bool major = i % 15 == 0;
            Stroke(268, 140, 268, major ? 131 : 137, major ? 2 : 1, S_Paper.WithAlpha(major ? (byte)220 : (byte)110));
        }
        M_Paint.Color = S_Paper;
        M_Canvas.DrawCircle(268, 150, 5, M_Paint);
        M_Canvas.RotateDegrees(angle, 268, 299);
        M_Canvas.DrawCircle(268, 150, 4.5f, M_Paint);
        M_Paint.Color = S_Gold;
        M_Canvas.DrawCircle(268, 150, 3.5f, M_Paint);
        M_Canvas.ResetMatrix();
    }

    private float Figures(string _value, float _x, float _y, float _size, float _width,
        SKTextAlign _align = SKTextAlign.Left, bool _accent = false)
    {
        using var font = new SKFont(_art.Light, _size) { ScaleX = .74f, Subpixel = true };
        float scale = _width / font.MeasureText(_value);
        if (scale < 1)
        {
            font.Size *= Math.Max(.45f, scale);
            font.ScaleX *= Math.Min(1, _width / font.MeasureText(_value));
        }
        M_Paint.Color = _accent ? S_Orange : new(249, 250, 251);
        M_Canvas.DrawText(_value, _x, _y, _align, font, M_Paint);
        return _x + font.MeasureText(_value);
    }

    internal string Profile(string _server, Standing _row)
    {
        Night();
        var m = _row.Data;
        var p = Progress.From(m);
        bool known = _row.Rank.HasValue;
        var muted = new SKColor(212, 219, 223);
        var line = S_Paper.WithAlpha(72);
        int grade = Grade(m.Level);
        Avatar(_row.Person, 73, 56, 35);
        Arc(73, 56, 35, 0, 360, 1, muted);
        using var nameFont = new SKFont(_art.Light, 52) { ScaleX = .74f };
        var name = Clean(_row.Name, nameFont);
        float nameWidth = Math.Min(408, nameFont.MeasureText(name));
        if (nameFont.MeasureText(name) <= 408)
        {
            M_Paint.Color = S_Paper;
            M_Canvas.DrawText(name, 128, 73, SKTextAlign.Left, nameFont, M_Paint);
        }
        else { Label(name, 128, 72, 46, 408, S_Paper, _art.Light); }
        float split = 151 + nameWidth;
        Box(split, 39, 1, 35, line);
        Label(_server, split + 24, 69, 31, 895 - split, muted);
        if (known) { Badge(M_Canvas, grade, 1001, 56, 49); }
        Label("내 정보", 1039, 70, 34, 122, S_Paper);
        ProfileBox(36, 111, 465, 575);
        ProfileBox(511, 111, 653, 282);
        ProfileBox(511, 404, 653, 282);
        Box(962, 106, 202, 5, S_Orange);
        Dial(p.Ratio);
        Label("레벨", 268, 224, 27, 164, muted, null, SKTextAlign.Center);
        Figures(known ? m.Level.ToString() : "—", 268, 334, 123, 226, SKTextAlign.Center);
        Box(171, 352, 195, 1.5f, line);
        Figures(known ? Invariant($"{p.Earned:N0} / {p.Needed:N0} XP") : "기록 없음", 268, 392, 30, 255, SKTextAlign.Center);
        string[] labels = ["서버 순위", "누적 경험치", "다음 레벨까지"];
        string[] values = ["#" + _row.Place, Invariant($"{m.Total:N0} XP"), Invariant($"{p.Needed - p.Earned:N0} XP")];
        Icon("M-11 -10H11V0Q11 9 0 9Q-11 9 -11 0ZM-11 -6H-18Q-18 4 -10 4M11 -6H18Q18 4 10 4M0 9V16M-9 16H9", 85, 512, 2.5f, S_Paper);
        Icon("M0 -10L17 0L0 10L-17 0ZM-17 7L0 17L17 7", 85, 576, 2.5f, S_Paper);
        Icon("M-14 1L0 -9L14 1M-14 12L0 2L14 12", 85, 643, 3.5f, S_Orange);
        for (int i = 0; i < 3; i++)
        {
            int y = 480 + 65 * i;
            Box(57, y, 423, 1.3f, line);
            Label(labels[i], 119, y + 44, 25, 166, muted);
            Figures(known ? values[i] : "—", 462, y + 46, 35, 174, SKTextAlign.Right, i == 2);
        }
        string count = Invariant($"{CommunityCards.EstimatedCharacters(m.Xp):N0}");
        string hours = Invariant($"{(long)(m.Seconds / 3600):N0}");
        int minutes = (int)(m.Seconds % 3600 / 60);
        for (int i = 0; i < 2; i++)
        {
            int y = 252 + 293 * i;
            Medal(y, i == 0);
            Label(i == 0 ? "채팅 활동" : "음성 활동", 784, y - 77, 31, 318, S_Paper);
            Box(784, y + 48, 350, 1.5f, line);
            Label(i == 0 ? "채팅 XP" : "음성 XP", 784, y + 101, 26, 120, muted);
            Figures(known ? Invariant($"{(i == 0 ? m.Xp : m.Voice):N0}") : "—", 1133, y + 105, 42, 223, SKTextAlign.Right);
            if (!known) { Label("기록 없음", 784, y + 16, 40, 340, muted); }
        }
        if (!known) { return $"{_server} · {_row.Name} · 아직 활동 기록이 없습니다."; }
        Label("약", 783, 265, 32, 36, muted);
        float end = Figures(count, 825, 268, 78, 268);
        Label("자", end + 10, 265, 32, 35, muted);
        end = Figures(hours, 781, 561, 78, 145);
        Label("시간", end + 12, 558, 32, 64, muted);
        end = Figures(minutes.ToString("00"), end + 89, 561, 78, 71);
        Label("분", end + 12, 558, 32, 36, muted);
        return $"{_server} · {_row.Name} · 레벨 {m.Level}, 계급 {grade}, 서버 순위 {_row.Place}. " +
            $"진행 {p.Earned}/{p.Needed} XP ({p.Percent}), 남은 {p.Needed - p.Earned} XP. 누적 {m.Total}, " +
            $"채팅 {m.Xp} XP (약 {count}자, 공백 등 XP 미지급 문자 제외), 음성 {m.Voice} XP. 음성 체류 {hours}시간 {minutes}분.";
    }
}
