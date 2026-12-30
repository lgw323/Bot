using SkiaSharp;

namespace DiscordBot.Worker;

// ViewBox 0 0 100 100. Each independent SVG path is shared by both badge sizes.
internal sealed class CardArt : IDisposable
{
    internal static ReadOnlySpan<int> Levels => [1, 2, 5, 10, 20, 35, 55, 80, 110];
    internal static int Grade(int _level)
    {
        int i = 1;
        while (i < Levels.Length && _level >= Levels[i]) { i++; }
        return i;
    }

    internal static readonly SKColor S_Orange = new(255, 151, 62);
    internal static readonly SKColor S_Paper = new(246, 246, 241);
    internal static readonly SKColor S_Label = new(188, 194, 195);
    internal static readonly SKColor S_Base = new(24, 27, 29);
    internal static readonly SKColor S_Steel = new(134, 149, 158);
    internal static readonly SKColor S_Gold = new(255, 209, 125);

    private static SKTypeface Font(string _file) =>
        SKTypeface.FromFile(Path.Combine(AppContext.BaseDirectory, "CardFonts", _file)) ?? throw new InvalidDataException("font");

    internal SKTypeface Text { get; }
    internal SKTypeface Light { get; }
    internal SKTypeface Bold { get; }
    internal SKTypeface Digits { get; } = Font("BarlowCondensed-Bold.ttf");
    internal SKBitmap Grid { get; } = new(1200, 720);

    internal CardArt()
    {
        using var font = Font("NotoSansKR.ttf");
        var axis = font.VariationDesignParameters.Single().Tag;
        SKTypeface Weight(int _weight) => font.Clone([new SKFontVariationPositionCoordinate { Axis = axis, Value = _weight }])
            ?? throw new InvalidDataException("weight");
        Text = Weight(460);
        Light = Weight(380);
        Bold = Weight(790);
        using var canvas = new SKCanvas(Grid);
        using var gradient = SKShader.CreateLinearGradient(new(1000, 0), new(900, 620),
            [new SKColor(38, 41, 43), S_Base], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = gradient, IsAntialias = true };
        canvas.DrawPaint(paint);
        paint.Shader = null;
        paint.Style = SKPaintStyle.Stroke;
        // Nested contours around an asymmetric saddle, fading away at the edges.
        for (int i = 0; i < 76; i++)
        {
            using var path = new SKPathBuilder();
            double scale = 26 + i * 14;
            for (int j = 0; j <= 400; j++)
            {
                double a = j * Math.PI / 200;
                double r = scale * (1 + .16 * Math.Sin(3 * a + i * .048) + .08 * Math.Sin(6 * a - .5) + .037 * Math.Cos(10 * a));
                float y = (float)(90 + r * Math.Sin(a) * .73);
                float x = (float)(965 + r * Math.Cos(a) - .7 * (y - 90));
                if (j == 0) { path.MoveTo(x, y); }
                else { path.LineTo(x, y); }
            }
            paint.Color = (i % 6 == 0 ? S_Orange : S_Label).WithAlpha((byte)(33 * Math.Exp(-i / 25d)));
            paint.StrokeWidth = i % 6 == 0 ? 1.9f : 1.25f;
            using var contour = path.Detach();
            canvas.DrawPath(contour, paint);
        }
        Grid.SetImmutable();
    }

    internal static void Badge(SKCanvas _c, int _grade, float _x, float _y, float _size)
    {
        using var state = new SKAutoCanvasRestore(_c);
        _c.Translate(_x - _size / 2, _y - _size / 2);
        _c.Scale(_size / 100);
        using var paint = new SKPaint { IsAntialias = true };
        void Shape(string _svg, SKColor _color)
        {
            using var path = SKPath.ParseSvgPathData(_svg);
            paint.Color = _color;
            _c.DrawPath(path, paint);
        }
        if (_grade <= 2)
        {
            if (_grade == 1)
            {
                Shape("M9 40H91L74 61H26Z", S_Orange);
                return;
            }
            Shape("M10 30H90L76 48H24Z", S_Orange);
            Shape("M26 55H74L61 72H39Z", S_Paper);
            return;
        }
        if (_grade >= 7)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 6;
            paint.Color = _grade == 9 ? S_Gold : S_Steel;
            for (int i = 0; i < 6; i++) { _c.DrawArc(new(4, 4, 96, 96), 5 + i * 60, 50, false, paint); }
            paint.Style = SKPaintStyle.Fill;
            _c.Translate(10, 10);
            _c.Scale(.8f);
        }
        if (_grade is 6 or 7 or 8)
        {
            Shape("M1 20L29 30L35 44L9 35Z M99 20L71 30L65 44L91 35Z M12 43L34 52L39 63L19 55Z M88 43L66 52L61 63L81 55Z", S_Paper);
        }
        if (_grade is 8 or 9)
        {
            if (_grade == 9)
            {
                Shape("M50 -8L65 26L99 13L79 47L105 65L65 67L50 105L35 67L-5 65L21 47L1 13L35 26Z", S_Gold);
                Shape("M50 9L74 50L50 88L26 50Z", S_Base);
            }
            Shape("M50 15L60 40L83 50L60 60L50 85L40 60L17 50L40 40Z", S_Orange);
            Shape("M50 33L61 50L50 67L39 50Z", S_Paper);
            return;
        }
        if (_grade >= 4)
        {
            Shape("M50 7L69 29L50 51L31 29Z", S_Orange);
            Shape("M50 20L57 29L50 38L43 29Z", S_Base);
        }
        if (_grade is 3 or 5)
        {
            if (_grade == 3) { _c.Translate(0, -12); }
            Shape("M8 30L50 59L92 30L86 51L50 77L14 51Z", S_Paper);
        }
        Shape(_grade == 4 ? "M5 29L50 61L95 29L83 62L50 86L17 62Z" :
            "M21 60L50 81L79 60L71 80L50 95L29 80Z", _grade == 4 ? S_Paper : S_Orange);
    }

    public void Dispose()
    {
        Grid.Dispose();
        Text.Dispose();
        Light.Dispose();
        Bold.Dispose();
        Digits.Dispose();
    }
}
