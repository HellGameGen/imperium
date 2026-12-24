using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Imperium.Daemon;

/// <summary>
/// Zero-delay Win32 SendInput engine with virtual-screen absolute mapping, Unicode typing,
/// chords, timed key bursts, multi-point curve drag, and emergency release-all.
/// </summary>
internal static class InputEngine
{
    private static readonly int InputSize = Marshal.SizeOf<NativeMethods.INPUT>();

    public static (int X, int Y) GetCursorPos()
    {
        NativeMethods.GetCursorPos(out var pt);
        return (pt.X, pt.Y);
    }

    public static void Move(int x, int y, bool animate = false)
    {
        if (!animate)
        {
            NativeMethods.SetCursorPos(x, y);
            SendMouseMoveAbs(x, y);
            return;
        }
        var (sx, sy) = GetCursorPos();
        const int steps = 8;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double ease = 1 - Math.Pow(1 - t, 3);
            int cx = (int)Math.Round(sx + (x - sx) * ease);
            int cy = (int)Math.Round(sy + (y - sy) * ease);
            NativeMethods.SetCursorPos(cx, cy);
            Thread.Sleep(6);
        }
    }

    public static void Click(int x, int y, string button = "left", int clicks = 1, bool animate = false)
    {
        Move(x, y, animate);
        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
            _ => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP)
        };

        var inputs = new NativeMethods.INPUT[clicks * 2];
        for (int i = 0; i < clicks; i++)
        {
            inputs[i * 2] = MouseEvent(down);
            inputs[i * 2 + 1] = MouseEvent(up);
        }
        NativeMethods.SendInput((uint)inputs.Length, inputs, InputSize);
    }

    public static void Drag(IReadOnlyList<(int X, int Y)> points, int stepDelayMs = 6, CancellationToken ct = default)
    {
        if (points.Count < 2) return;
        NativeMethods.SetCursorPos(points[0].X, points[0].Y);
        SendMouseMoveAbs(points[0].X, points[0].Y);
        SendSingle(MouseEvent(NativeMethods.MOUSEEVENTF_LEFTDOWN));
        try
        {
            for (int i = 1; i < points.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p0 = points[i - 1];
                var p1 = points[i];
                double dist = MathExt.hypot(p1.X - p0.X, p1.Y - p0.Y);
                int sub = points.Count > 2 ? Math.Max(1, Math.Min(4, (int)(dist / 16))) : Math.Max(4, Math.Min(16, (int)(dist / 24)));
                for (int s = 1; s <= sub; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    int cx = (int)Math.Round(p0.X + (p1.X - p0.X) * s / (double)sub);
                    int cy = (int)Math.Round(p0.Y + (p1.Y - p0.Y) * s / (double)sub);
                    NativeMethods.SetCursorPos(cx, cy);
                    SendMouseMoveAbs(cx, cy);
                    if (stepDelayMs > 0) Thread.Sleep(stepDelayMs);
                }
            }
        }
        finally
        {
            SendSingle(MouseEvent(NativeMethods.MOUSEEVENTF_LEFTUP));
        }
    }

    public static void Scroll(int x, int y, int deltaY, int deltaX = 0)
    {
        NativeMethods.SetCursorPos(x, y);
        var list = new List<NativeMethods.INPUT>(2);
        if (deltaY != 0)
            list.Add(new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE, u = new NativeMethods.INPUTUNION { mi = new NativeMethods.MOUSEINPUT { dwFlags = NativeMethods.MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)(deltaY * 120)) } } });
        if (deltaX != 0)
            list.Add(new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE, u = new NativeMethods.INPUTUNION { mi = new NativeMethods.MOUSEINPUT { dwFlags = NativeMethods.MOUSEEVENTF_HWHEEL, mouseData = unchecked((uint)(deltaX * 120)) } } });
        if (list.Count > 0)
        {
            var arr = list.ToArray();
            NativeMethods.SendInput((uint)arr.Length, arr, InputSize);
        }
    }

    public static void TypeUnicode(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        // Chunk in batches of 128 chars to avoid SendInput buffer limits while remaining ultra-fast.
        // The cancellation token is checked BETWEEN chunks: a kill-switch
        // (Esc / stop / Ctrl+Alt+F12 -> PolicyGuard.TriggerStop cancels the
        // action token) must halt a long-running typing burst instead of
        // letting it run to completion. Already-sent chunks cannot be
        // unsent; the throw stops further input.
        const int chunkSize = 128;
        for (int start = 0; start < text.Length; start += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, text.Length - start);
            var inputs = new List<NativeMethods.INPUT>(len * 2);
            for (int i = 0; i < len; i++)
            {
                char ch = text[start + i];
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    inputs.Add(KeyVk(0x0D, false));
                    inputs.Add(KeyVk(0x0D, true));
                    continue;
                }
                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_KEYBOARD,
                    u = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = NativeMethods.KEYEVENTF_UNICODE } }
                });
                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_KEYBOARD,
                    u = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP } }
                });
            }
            if (inputs.Count > 0)
            {
                var arr = inputs.ToArray();
                NativeMethods.SendInput((uint)arr.Length, arr, InputSize);
            }
        }
    }

    public static void SendKeysChord(string spec, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;

        // Support timed bursts like "w:500,w+a:300,none:100" (digits after ':' only)
        if (System.Text.RegularExpressions.Regex.IsMatch(spec, @":\d+"))
        {
            var segments = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var seg in segments)
            {
                ct.ThrowIfCancellationRequested();
                var parts = seg.Split(':', 2);
                string chord = parts[0].Trim();
                int ms = parts.Length > 1 && int.TryParse(parts[1].Trim(), out var parsed) ? Math.Clamp(parsed, 10, 15000) : 100;
                if (chord.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    WaitInterruptible(ms, ct);
                    continue;
                }
                var vks = ParseChord(chord);
                foreach (var vk in vks) SendSingle(KeyVk(vk, false));
                try { WaitInterruptible(ms, ct); }
                finally
                {
                    for (int i = vks.Count - 1; i >= 0; i--)
                        SendSingle(KeyVk(vks[i], true));
                }
            }
            return;
        }

        // Support space/comma sequence of chords like "ctrl+a ctrl+c"
        var steps = spec.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var vks = ParseChord(step);
            if (vks.Count == 0) continue;
            var inputs = new List<NativeMethods.INPUT>(vks.Count * 2);
            foreach (var vk in vks) inputs.Add(KeyVk(vk, false));
            for (int i = vks.Count - 1; i >= 0; i--) inputs.Add(KeyVk(vks[i], true));
            var arr = inputs.ToArray();
            NativeMethods.SendInput((uint)arr.Length, arr, InputSize);
            if (steps.Length > 1) Thread.Sleep(15);
        }
    }

    public static bool PasteClipboard(string text, int settleAfterMs = 140, CancellationToken ct = default)
    {
        bool copied = false;
        for (int attempt = 0; attempt < 3 && !copied; attempt++)
        {
            var t = new Thread(() =>
            {
                try
                {
                    Clipboard.SetDataObject(text, true, 5, 25);
                    copied = true;
                }
                catch { }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(1500);
            if (!copied) Thread.Sleep(40);
        }
        if (!copied)
        {
            // Safe fallback: direct Unicode typing if clipboard stays locked by another app
            TypeUnicode(text, ct);
            return false;
        }
        Thread.Sleep(25);
        SendKeysChord("ctrl+v");
        // Allow target UI thread to consume WM_PASTE before any subsequent clipboard write
        if (settleAfterMs > 0) Thread.Sleep(Math.Min(settleAfterMs, 1000));
        return true;
    }

    public static void ReleaseAll()
    {
        var arr = new[]
        {
            MouseEvent(NativeMethods.MOUSEEVENTF_LEFTUP),
            MouseEvent(NativeMethods.MOUSEEVENTF_RIGHTUP),
            MouseEvent(NativeMethods.MOUSEEVENTF_MIDDLEUP),
            KeyVk(0x11, true), // Ctrl
            KeyVk(0xA2, true), // LCtrl
            KeyVk(0xA3, true), // RCtrl
            KeyVk(0x10, true), // Shift
            KeyVk(0xA0, true), // LShift
            KeyVk(0xA1, true), // RShift
            KeyVk(0x12, true), // Alt
            KeyVk(0xA4, true), // LAlt
            KeyVk(0xA5, true), // RAlt
            KeyVk(0x5B, true), // LWin
            KeyVk(0x5C, true), // RWin
        };
        NativeMethods.SendInput((uint)arr.Length, arr, InputSize);
    }

    private static List<ushort> ParseChord(string chord)
    {
        var result = new List<ushort>(4);
        foreach (var raw in chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var vk = MapKeyName(raw);
            if (vk != 0) result.Add(vk);
        }
        return result;
    }

    private static ushort MapKeyName(string name)
    {
        var k = name.ToLowerInvariant();
        return k switch
        {
            "ctrl" or "control" => 0x11,
            "alt" or "menu" => 0x12,
            "shift" => 0x10,
            "win" or "meta" or "super" or "cmd" => 0x5B,
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "backspace" or "bs" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "up" => 0x26,
            "down" => 0x28,
            "left" => 0x25,
            "right" => 0x27,
            "plus" => 0xBB,
            "minus" => 0xBD,
            _ when k.StartsWith('f') && int.TryParse(k[1..], out var fn) && fn is >= 1 and <= 24 => (ushort)(0x6F + fn),
            _ when k.Length == 1 => (ushort)(NativeMethods.VkKeyScanW(k[0]) & 0xFF),
            _ => 0
        };
    }

    private static void SendMouseMoveAbs(int x, int y)
    {
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN) - 1);
        int vh = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN) - 1);
        int ax = (int)Math.Round(((x - vx) * 65535.0) / vw);
        int ay = (int)Math.Round(((y - vy) * 65535.0) / vh);
        SendSingle(new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = ax,
                    dy = ay,
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK
                }
            }
        });
    }

    private static NativeMethods.INPUT MouseEvent(uint flags) => new()
    {
        type = NativeMethods.INPUT_MOUSE,
        u = new NativeMethods.INPUTUNION { mi = new NativeMethods.MOUSEINPUT { dwFlags = flags } }
    };

    private static NativeMethods.INPUT KeyVk(ushort vk, bool up)
    {
        uint flags = up ? NativeMethods.KEYEVENTF_KEYUP : 0;
        if (vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C)
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)NativeMethods.MapVirtualKeyW(vk, 0);
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.INPUTUNION { ki = new NativeMethods.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
        };
    }

    private static void SendSingle(NativeMethods.INPUT input) =>
        NativeMethods.SendInput(1, new[] { input }, InputSize);

    private static void WaitInterruptible(int ms, CancellationToken ct)
    {
        int remaining = ms;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int slice = Math.Min(remaining, 25);
            Thread.Sleep(slice);
            remaining -= slice;
        }
    }
}

internal static class MathExt
{
    public static double hypot(double a, double b) => Math.Sqrt(a * a + b * b);
}
