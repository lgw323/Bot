using SkiaSharp;
using static DiscordBot.Worker.CardArt;

namespace DiscordBot.Worker;

internal sealed class PanelSamples
{
    private readonly Queue<BotSnapshot> M_Points = new();
    internal BotSnapshot[] Read(BotSnapshot _sample)
    {
        while (M_Points.TryPeek(out var oldest) && _sample.Observed - oldest.Observed > TimeSpan.FromMinutes(30))
        { M_Points.Dequeue(); }
        var last = M_Points.LastOrDefault();
        if (last != null && last.Observed > _sample.Observed) { M_Points.Clear(); last = null; }
        if (last == null || _sample.Observed - last.Observed >= TimeSpan.FromSeconds(25) ||
            (_sample.Latency > 0) != (last.Latency > 0) || _sample.Cpu.HasValue != last.Cpu.HasValue)
        {
            if (M_Points.Count == 73) { M_Points.Dequeue(); }
            if (_sample.ProcessorTime is { } total)
            {
                double? interval = null;
                if (last?.ProcessorTime is { } prior && total >= prior &&
                    (_sample.Observed - last.Observed).TotalSeconds is > 0 and <= 60)
                {
                    interval = 100 * (total - prior).TotalSeconds / (_sample.Observed - last.Observed).TotalSeconds;
                }
                _sample = _sample with { IntervalCpu = interval };
            }
            M_Points.Enqueue(_sample);
        }
        return M_Points.ToArray();
    }

    internal static async Task<byte[]?> RenderAsync(Func<byte[]> _draw, Diagnostics? _log, CancellationToken _token)
    {
        try { return await Task.Run(_draw, _token); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Report(error, Operation.Admin, Guid.NewGuid());
            return null;
        }
    }

    internal static string Condition(BotSnapshot[] _points, Func<BotSnapshot, double?> _metric, DateTimeOffset _now)
    {
        if (_points.Length == 0) { return "표본 부족"; }
        if (_now - _points[^1].Observed > TimeSpan.FromSeconds(60)) { return "오래된 표본"; }
        if (_metric(_points[^1]) == null) { return "수집 실패"; }
        if (_points.Length < 2 || _metric(_points[^2]) == null) { return "표본 부족"; }
        return _points[^1].Observed - _points[^2].Observed > TimeSpan.FromSeconds(60) ? "관측 공백" : "";
    }
}

// Called under the panel edit gate or by the single Codex publisher.
internal sealed class TrendCache(int _minutes)
{
    private DateTimeOffset M_Next;
    private Picture? M_Last;
    internal async Task<Picture?> ReadAsync(DateTimeOffset _now, Func<byte[]> _render, Diagnostics? _log, CancellationToken _token)
    {
        if (M_Last != null && _now < M_Next && _now >= M_Next.AddMinutes(-_minutes)) { return M_Last; }
        M_Next = _now.AddMinutes(_minutes);
        var png = await PanelSamples.RenderAsync(_render, _log, _token);
        M_Last = png == null ? null : Picture.Graph(png);
        if (png == null) { M_Next = _now; }
        return M_Last;
    }
}

internal sealed class MonitorSamples
{
    internal sealed class Hour
    {
        internal int Success { get; set; }
        internal int Failure { get; set; }
        internal int Posts { get; set; }
        internal int Targets { get; set; }
        internal bool Gap { get; set; }
    }

    private readonly Queue<(DateTimeOffset At, bool Success)> M_Polls = new();
    internal void Record(DateTimeOffset _at, bool _success)
    {
        lock (M_Polls)
        {
            while (M_Polls.TryPeek(out var old) && (old.At <= _at.AddDays(-1) || M_Polls.Count >= 1440))
            { M_Polls.Dequeue(); }
            M_Polls.Enqueue((_at, _success));
        }
    }

    internal Hour[] Read(CodexActivity _activity, DateTimeOffset _now)
    {
        var hours = Enumerable.Range(0, 24).Select(_ => new Hour()).ToArray();
        int Index(DateTimeOffset _time) => 23 - (int)(_now - _time).TotalHours;
        var start = _now.AddDays(-1);
        var last = start;
        void Missing(DateTimeOffset _until)
        {
            if (_until - last <= TimeSpan.FromMinutes(4)) { return; }
            for (int i = Math.Max(0, Index(last)); i <= Index(_until); i++) { hours[i].Gap = true; }
        }
        lock (M_Polls)
        {
            foreach (var poll in M_Polls)
            {
                if (poll.At <= start || poll.At > _now) { continue; }
                Missing(poll.At);
                last = poll.At;
                var hour = hours[Index(last)];
                if (poll.Success) { hour.Success++; }
                else { hour.Failure++; }
            }
        }
        Missing(_now);
        foreach (var post in _activity.Posts)
        {
            if (post.NewAt is { } at && at > start && at <= _now) { hours[Index(at)].Posts++; }
        }
        foreach (var change in _activity.Changes)
        {
            if (change.Target && change.At > start && change.At <= _now) { hours[Index(change.At)].Targets++; }
        }
        return hours;
    }
}

internal sealed partial class CardCanvas
{
    private void Chart(int _height)
    {
        M_Image = new SKBitmap(960, _height);
        M_Canvas = new SKCanvas(M_Image);
        M_Canvas.Clear(S_Base);
    }

    internal byte[] ActivityImage(MonitorSamples.Hour[] _hours, DateTimeOffset _now, DateTimeOffset? _latest)
    {
        Chart(428);
        var end = _now.ToOffset(TimeSpan.FromHours(9));
        var red = new SKColor(255, 119, 100);
        Label("감시 · 24시간", 32, 52, 41, 350, S_Orange, _art.Bold);
        Label($"{end.AddDays(-1):dd일 HH:mm} – {end:dd일 HH:mm} KST", 928, 52, 35, 570, S_Paper, _art.Bold, SKTextAlign.Right);
        Label($"성공 {_hours.Sum(_h => _h.Success)}", 32, 108, 37, 300, S_Orange, _art.Bold);
        Label($"실패 {_hours.Sum(_h => _h.Failure)}", 356, 108, 37, 250, red, _art.Bold);
        Label("회색 · 수집 공백", 928, 108, 35, 305, S_Label, _art.Bold, SKTextAlign.Right);
        Label("게시물", 32, 292, 35, 128, S_Label);
        Label("알림 대상", 32, 347, 35, 150, S_Label);
        int peak = Math.Max(1, _hours.Max(_h => _h.Success + _h.Failure));
        for (int i = 0; i < 24; i++)
        {
            var h = _hours[i];
            int x = 190 + i * 31;
            int ok = 104 * h.Success / peak;
            int fail = h.Failure == 0 ? 0 : Math.Max(7, 104 * h.Failure / peak);
            if (h.Gap) { Box(x, 128, 23, 112, S_Line); }
            if (ok > 0) { Box(x, 240 - ok, 23, ok, S_Orange); }
            if (fail > 0) { Box(x, 240 - ok - fail, 23, fail, red); }
            void Marker(int _n, int _y, SKColor _color)
            {
                if (_n == 0) { Box(x + 7, _y - 15, 9, 5, S_Line); }
                else { Label(_n > 9 ? "+" : _n.ToString(), x + 12, _y, 37, 30, _color, _art.Bold, SKTextAlign.Center); }
            }
            Marker(h.Posts, 292, S_Paper);
            Marker(h.Targets, 347, new(99, 225, 178));
        }
        Label(_hours.Any(_h => _h.Gap) ? "부분 집계" : "시간당 집계", 32, 404, 35, 240, S_Label);
        Label(_latest is { } t ? $"최근 조회 {t.ToOffset(TimeSpan.FromHours(9)):MM.dd HH:mm} KST" : "최초 조회 대기",
            928, 404, 35, 650, S_Paper, _art.Bold, SKTextAlign.Right);
        return Encode();
    }
}
