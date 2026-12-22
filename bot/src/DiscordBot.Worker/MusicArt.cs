using SkiaSharp;

namespace DiscordBot.Worker;

// A single local sleeve for missing artwork. No third-party image host or additional emoji.
internal static class MusicArt
{
    internal const string C_Name = "jukebox.png";
    internal const string C_Url = "attachment://" + C_Name;
    internal static readonly byte[] S_Image = Render();

    private static byte[] Render()
    {
        using var bitmap = new SKBitmap(960, 540);
        using var canvas = new SKCanvas(bitmap);
        using var ink = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round };
        canvas.Clear(new SKColor(33, 35, 40));
        ink.Color = new SKColor(246, 124, 43);
        canvas.DrawCircle(480, 270, 253, ink);
        ink.Color = new SKColor(17, 18, 21);
        canvas.DrawCircle(480, 270, 247, ink);
        ink.Style = SKPaintStyle.Stroke;
        ink.StrokeWidth = 2;
        for (int r = 100; r <= 240; r += 5)
        {
            ink.Color = new SKColor(53, 54, 60);
            canvas.DrawCircle(480, 270, r, ink);
            ink.Color = new SKColor(96, 95, 99);
            var ring = new SKRect(480 - r, 270 - r, 480 + r, 270 + r);
            canvas.DrawArc(ring, 202, 32, false, ink);
            canvas.DrawArc(ring, 22, 32, false, ink);
        }
        ink.Style = SKPaintStyle.Fill;
        ink.Color = new SKColor(246, 124, 43);
        canvas.DrawCircle(480, 270, 88, ink);
        ink.StrokeWidth = 9;
        for (int i = 0; i < 17; i++)
        {
            float height = 6 + 53 * MathF.Pow(MathF.Sin(i * .78f), 2) * MathF.Sin(i * MathF.PI / 16);
            canvas.DrawLine(24 + i * 12, 270 - height, 24 + i * 12, 270 + height, ink);
            canvas.DrawLine(936 - i * 12, 270 - height, 936 - i * 12, 270 + height, ink);
        }
        ink.Color = new SKColor(24, 25, 28);
        using var play = new SKPathBuilder();
        play.MoveTo(458, 230);
        play.LineTo(522, 270);
        play.LineTo(458, 310);
        play.Close();
        using var triangle = play.Detach();
        canvas.DrawPath(triangle, ink);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
