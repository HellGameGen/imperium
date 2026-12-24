using System.Diagnostics;
using System.Drawing;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// High-frequency local wait/watch engine (up to 60Hz) — eliminates LLM polling round-trips.
/// </summary>
internal sealed class WatchEngine
{
    private readonly FastCapture _capture;
    private readonly UiaEngine _uia;

    public WatchEngine(FastCapture capture, UiaEngine uia)
    {
        _capture = capture;
        _uia = uia;
    }

    public (bool Changed, bool TimedOut, DiffInfo LastDiff) WaitChange(
        RectInfo region,
        double minChangeRatio = 0.005,
        int timeoutMs = 10000,
        int intervalMs = 25,
        CancellationToken ct = default)
    {
        // Prime baseline frame
        var diff = _capture.QuickDiff(region);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(Math.Clamp(intervalMs, 10, 500));
            diff = _capture.QuickDiff(region);
            if (diff.Changed && diff.ChangeRatio >= minChangeRatio)
                return (true, false, diff);
        }
        return (false, true, diff);
    }

    public (bool Stable, bool TimedOut, DiffInfo LastDiff) WaitStable(
        RectInfo region,
        int stableMs = 350,
        int timeoutMs = 10000,
        int intervalMs = 30,
        double maxNoiseRatio = 0.002,
        CancellationToken ct = default)
    {
        var diff = _capture.QuickDiff(region);
        var sw = Stopwatch.StartNew();
        var quietSw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(Math.Clamp(intervalMs, 15, 500));
            diff = _capture.QuickDiff(region);
            if (diff.Changed && diff.ChangeRatio > maxNoiseRatio)
            {
                quietSw.Restart();
            }
            else if (quietSw.ElapsedMilliseconds >= stableMs)
            {
                return (true, false, diff);
            }
        }
        return (false, true, diff);
    }

    public (bool Matched, bool TimedOut, string ActualHex) WaitPixel(
        int x,
        int y,
        string hexColor,
        int tolerance = 18,
        int timeoutMs = 10000,
        int intervalMs = 25,
        CancellationToken ct = default)
    {
        var target = ParseHex(hexColor);
        var sw = Stopwatch.StartNew();
        Color last = Color.Black;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            last = _capture.SamplePixel(x, y);
            if (Math.Abs(last.R - target.R) <= tolerance
             && Math.Abs(last.G - target.G) <= tolerance
             && Math.Abs(last.B - target.B) <= tolerance)
            {
                return (true, false, $"#{last.R:X2}{last.G:X2}{last.B:X2}");
            }
            Thread.Sleep(Math.Clamp(intervalMs, 10, 500));
        }
        return (false, true, $"#{last.R:X2}{last.G:X2}{last.B:X2}");
    }

    public (bool Matched, bool TimedOut, UiaEngine.WindowCache Cache) WaitText(
        long hwnd,
        string? untilText,
        string? untilGoneText,
        int timeoutMs = 15000,
        int intervalMs = 120,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        UiaEngine.WindowCache cache = null!;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            (cache, _, _) = _uia.Snapshot(hwnd, maxNodes: 300, timeoutMs: 1200, forceRefresh: true);
            bool hasUntil = string.IsNullOrEmpty(untilText) || TreeContains(cache.Nodes, untilText);
            bool goneOk = string.IsNullOrEmpty(untilGoneText) || !TreeContains(cache.Nodes, untilGoneText);
            if (hasUntil && goneOk)
                return (true, false, cache);
            Thread.Sleep(Math.Clamp(intervalMs, 50, 1000));
        }
        cache ??= _uia.Snapshot(hwnd, maxNodes: 300, timeoutMs: 1200, forceRefresh: true).Cache;
        return (false, true, cache);
    }

    private static bool TreeContains(List<UiNode> nodes, string text)
    {
        foreach (var n in nodes)
        {
            if (n.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
             || n.Value.Contains(text, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static Color ParseHex(string hex)
    {
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 6 && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        return Color.White;
    }
}
