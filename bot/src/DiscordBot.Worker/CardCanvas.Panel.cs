using SkiaSharp;
using static DiscordBot.Worker.CardArt;

namespace DiscordBot.Worker;

internal sealed partial class CardCanvas
{
    private static readonly SKColor S_Mint = new(104, 226, 185);
    private static readonly SKColor S_Ink = new(245, 246, 250);
    private static readonly SKColor S_Subtle = new(182, 186, 197);
    private static readonly SKColor S_Amber = new(255, 152, 82);

    private void StartPanel(bool _bot)
    {
        int height = _bot ? 432 : 264;
        M_Image = new SKBitmap(904, height);
        M_Canvas = new SKCanvas(M_Image);
        M_Canvas.Clear(new SKColor(37, 38, 45));
        M_Paint.Color = new(27, 29, 35);
        M_Canvas.DrawRoundRect(0, _bot ? 166 : 80, 904, _bot ? 266 : 184, 16, 16, M_Paint);
    }

    private void DrawChecks(PanelBody _body, bool _bot)
    {
        using var font = new SKFont(_art.Text, 30);
        for (int i = 0; i < _body.Checks.Length; i++)
        {
            var check = _body.Checks[i];
            int x = _bot ? 20 + i % 2 * 440 : 20 + i * 232;
            int y = _bot ? 34 + i / 2 * 68 : 28;
            var (color, path) = check.State switch
            {
                "정상" or "완료" or "준비 완료" or "확인" => (S_Mint, "M-7 0L-2 5L7 -6"),
                "장애" or "실패" => (new SKColor(255, 119, 100), "M-5 -5L5 5M-5 5L5 -5"),
                "미확인" => (S_Subtle, "M-5 -4C-5 -11 6 -11 5 -4Q5 -1 0 1V3M0 6V8"),
                _ => (S_Amber, "M0 -8V2M0 5V8")
            };
            Arc(x, y, 15, 0, 360, 3.6f, color);
            Icon(path, x, y, 3.5f, color);
            string label = _bot ? check.Label + " " + check.State : check.Label;
            if (!font.ContainsGlyphs(label)) { throw new InvalidDataException("panel font"); }
            Label(label, x + 37, y + 11, _bot ? 32 : 30, _bot ? 372 : 151, S_Ink, _art.Light);
        }
    }

    internal byte[] BackupImage(PanelBody _body)
    {
        StartPanel(false);
        DrawChecks(_body, false);
        Label("데이터 경과 시간", 32, 135, 30, 260, S_Subtle);
        Label($"{_body.AgeText} · 기준 25시간", 871, 135, 31, 566, S_Ink, _art.Bold, SKTextAlign.Right, true);
        for (int i = 0; i < 25; i++)
        {
            int x = 32 + 34 * i;
            M_Paint.Color = new(64, 65, 73);
            M_Canvas.DrawRoundRect(x, 172, 26, 46, 4, 4, M_Paint);
            double fill = Math.Clamp(_body.Age / 3600d - i, 0, 1);
            if (fill <= 0) { continue; }
            M_Paint.Color = S_Amber;
            M_Canvas.DrawRoundRect(x, 172, (float)(26 * fill), 46, 4, 4, M_Paint);
        }
        return Encode();
    }

    internal byte[] ConsoleImage(BotSnapshot[] _points, PanelBody _body, SKImage? _layer = null)
    {
        StartPanel(true);
        if (_layer == null) { DrawTrend(_points); }
        else { M_Canvas.DrawImage(_layer, 0, 0, new SKSamplingOptions()); }
        DrawChecks(_body, true);
        for (int i = 0; i < _body.Values.Length; i++)
        {
            Label(_body.Values[i], 204, 274 + i * 62, 30, 157, S_Ink, _art.Bold, _preserve: true);
        }
        return Encode();
    }

    internal SKImage TrendLayer(BotSnapshot[] _points)
    {
        StartPanel(true);
        DrawTrend(_points);
        M_Image.SetImmutable();
        return SKImage.FromBitmap(M_Image);
    }

    private void DrawTrend(BotSnapshot[] _points)
    {
        bool partial = _points.Length < 2 || (_points[^1].Observed - _points[0].Observed).TotalMinutes < 29 ||
            _points.Zip(_points.Skip(1)).Any(_p => (_p.Second.Observed - _p.First.Observed).TotalSeconds > 60);
        Label(partial ? "최근 30분 추세 · 부분 집계" : "최근 30분 추세", 31, 217, 28, 640, S_Subtle, _art.Bold);
        void Metric(int _row, string _label, Func<BotSnapshot, double?> _metric, SKColor _color)
        {
            _token.ThrowIfCancellationRequested();
            int y = 263 + 62 * _row;
            Label(_label, 32, y + 11, 29, 166, S_Subtle);
            Stroke(370, y, 870, y, 2, new(59, 60, 68));
            var values = _points.Select(_metric).ToArray();
            if (values.Min() is not double min || values.Max() is not double max) { return; }
            float Y(double _n) => max == min ? y : y + 14 - (float)((_n - min) / (max - min) * 28);
            float X(int _i) => 870 - (float)(_points[^1].Observed - _points[_i].Observed).TotalSeconds * (500f / 1800);
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] is not double n) { continue; }
                if (i > 0 && values[i - 1] is double prev && (_points[i].Observed - _points[i - 1].Observed).TotalSeconds <= 60)
                {
                    if (_row == 2)
                    {
                        Stroke(X(i - 1), Y(prev), X(i), Y(prev), 4, _color);
                        Stroke(X(i), Y(prev), X(i), Y(n), 4, _color);
                    }
                    else { Stroke(X(i - 1), Y(prev), X(i), Y(n), 4, _color); }
                }
                M_Paint.Color = _color;
                M_Canvas.DrawCircle(X(i), Y(n), 2, M_Paint);
            }
        }
        Metric(0, "Gateway", _b => _b.Latency > 0 ? _b.Latency : null, S_Amber);
        Metric(1, "CPU", PanelBody.Cpu, S_Mint);
        Metric(2, "RSS", _b => _b.Rss, new(193, 177, 255));
    }
}
