using SkiaSharp;
using static DiscordBot.Worker.CardArt;

namespace DiscordBot.Worker;

internal sealed partial class CardCanvas
{
    private void Star(float _x, float _y, float _size, SKColor _color)
    {
        using var state = new SKAutoCanvasRestore(M_Canvas);
        M_Canvas.Translate(_x, _y);
        M_Canvas.Scale(_size);
        using var star = SKPath.ParseSvgPathData("M0 -1 Q.07 -.07 .76 0 Q.07 .07 0 1 Q-.07 .07 -.76 0 Q-.07 -.07 0 -1Z");
        M_Paint.Color = _color;
        M_Canvas.DrawPath(star, M_Paint);
    }

    private void Cake(float _x, float _y)
    {
        using var state = new SKAutoCanvasRestore(M_Canvas);
        M_Canvas.Translate(_x, _y);
        using var flame = SKPath.ParseSvgPathData("M0 0C-25 -4 0 -27 -3 -36C14 -20 17 -4 0 0Z");
        for (int i = -1; i <= 1; i++)
        {
            float h = i == 0 ? -72 : -48;
            Box(35 * i - 4, h, 8, -h, S_Gold);
            M_Paint.Color = S_Orange;
            using var candle = new SKAutoCanvasRestore(M_Canvas);
            M_Canvas.Translate(35 * i, h - 6);
            M_Canvas.DrawPath(flame, M_Paint);
        }
        using var icing = SKPath.ParseSvgPathData("M-85 42V14Q-85 0 -70 0H70Q85 0 85 14V42Q68 22 51 42T17 42T-17 42T-51 42T-85 42Z");
        M_Paint.Color = S_Gold;
        M_Canvas.DrawPath(icing, M_Paint);
        Box(-85, 56, 170, 15, S_Orange);
        Box(-85, 79, 170, 9, S_Gold);
        Box(-106, 96, 212, 5, S_Paper);
    }

    internal string Birthday(Person[] _users)
    {
        Begin(620, "오늘의 생일", "HAPPY BIRTHDAY");
        using var warm = SKShader.CreateRadialGradient(new(265, 353), 625,
            [new SKColor(249, 135, 50, 139), new SKColor(219, 94, 25, 0)], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = warm };
        M_Canvas.DrawPaint(paint);
        using (new SKAutoCanvasRestore(M_Canvas))
        {
            M_Canvas.ClipRect(new(0, 112, 1200, 620));
            for (int i = 0; i < 6; i++)
            {
                Arc(256, 365, 170 + 28 * i, 46, 259, i == 0 ? 3 : 1.5f, S_Gold.WithAlpha((byte)(174 - i * 26)));
            }
        }
        var stars = new Random(96);
        for (int i = 0; i < 183; i++)
        {
            int x = stars.Next(15, 1199), y = stars.Next(115, 618);
            if (x > 437 && y > 161 && y < 520 && x < 1125) { continue; }
            M_Paint.Color = S_Gold.WithAlpha((byte)stars.Next(60, 190));
            M_Canvas.DrawCircle(x, y, stars.NextSingle() * 2 + 1, M_Paint);
        }
        Star(116, 203, 27, S_Gold);
        Star(398, 466, 33, S_Gold);
        Star(349, 196, 15, S_Paper);
        Star(173, 541, 19, S_Orange);
        Star(1014, 165, 25, S_Gold);
        Star(1103, 194, 12, S_Paper);
        Star(854, 551, 12, S_Gold);
        string[] names = _users.Select(_p => string.IsNullOrWhiteSpace(_p.Name) ? "친구" : _p.Name).ToArray();
        string greeting;
        if (names.Length == 1)
        {
            Avatar(_users[0], 256, 365, 143);
            Arc(256, 365, 152, 0, 360, 2, S_Gold);
            using var corner = new SKAutoCanvasRestore(M_Canvas);
            M_Canvas.Translate(1092, 533);
            M_Canvas.Scale(.64f);
            Cake(0, 0);
            greeting = names[0] + "님,";
        }
        else
        {
            Cake(256, 372);
            for (int i = 0; i < Math.Min(6, names.Length); i++)
            {
                Avatar(_users[i], 491 + i * 89, 211, 39);
            }
            greeting = names.Length <= 3 ? string.Join(" · ", names) + "님," : $"오늘의 주인공 {names.Length}명 모두,";
        }
        Label(greeting, 462, 308, 52, 653, S_Gold, _art.Bold);
        Label("생일 축하해요!", 456, 415, 88, 701, S_Paper, _art.Bold);
        Label("오늘은 좋아하는 것들로 가득 채워요.", 463, 494, 32, 607, S_Gold);
        return string.Join(", ", names.Take(10)) + (names.Length > 10 ? $" 외 {names.Length - 10}명" : "") +
            "님, 생일 축하해요! 오늘은 좋아하는 것들로 가득 채워요.";
    }
}
