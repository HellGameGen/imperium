using System.Diagnostics;
using System.Text;
using Imperium.Core;

namespace Imperium.Daemon;

internal static class WindowManager
{
    public static List<WindowInfo> ListWindows(bool includeUntitled = false)
    {
        var fg = NativeMethods.GetForegroundWindow();
        var list = new List<WindowInfo>(32);

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;

            int cloaked = 0;
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            var sbTitle = new StringBuilder(256);
            NativeMethods.GetWindowText(hwnd, sbTitle, sbTitle.Capacity);
            var title = sbTitle.ToString().Trim();
            if (!includeUntitled && string.IsNullOrEmpty(title)) return true;

            var bounds = GetWindowBounds(hwnd);
            if (bounds.Width < 20 || bounds.Height < 20) return true;

            var sbClass = new StringBuilder(128);
            NativeMethods.GetClassName(hwnd, sbClass, sbClass.Capacity);
            var cls = sbClass.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "ImperiumOverlay")
                return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            string procName = GetProcessName(pid);

            list.Add(new WindowInfo
            {
                Hwnd = hwnd.ToInt64(),
                Pid = (int)pid,
                Process = procName,
                Title = title,
                ClassName = cls,
                Bounds = bounds,
                ClientBounds = GetClientBounds(hwnd),
                IsForeground = hwnd == fg,
                IsMinimized = NativeMethods.IsIconic(hwnd),
                IsMaximized = NativeMethods.IsZoomed(hwnd),
                Dpi = (int)SafeGetDpi(hwnd)
            });
            return true;
        }, nint.Zero);

        // Foreground first, then non-minimized
        list.Sort((a, b) =>
        {
            if (a.IsForeground != b.IsForeground) return a.IsForeground ? -1 : 1;
            if (a.IsMinimized != b.IsMinimized) return a.IsMinimized ? 1 : -1;
            return string.Compare(a.Process, b.Process, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public static WindowInfo? GetWindowInfo(long hwndLong)
    {
        var hwnd = new nint(hwndLong);
        if (!NativeMethods.IsWindow(hwnd)) return null;

        var sbTitle = new StringBuilder(512);
        NativeMethods.GetWindowText(hwnd, sbTitle, sbTitle.Capacity);
        var sbClass = new StringBuilder(128);
        NativeMethods.GetClassName(hwnd, sbClass, sbClass.Capacity);
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);

        return new WindowInfo
        {
            Hwnd = hwndLong,
            Pid = (int)pid,
            Process = GetProcessName(pid),
            Title = sbTitle.ToString(),
            ClassName = sbClass.ToString(),
            Bounds = GetWindowBounds(hwnd),
            ClientBounds = GetClientBounds(hwnd),
            IsForeground = hwnd == NativeMethods.GetForegroundWindow(),
            IsMinimized = NativeMethods.IsIconic(hwnd),
            IsMaximized = NativeMethods.IsZoomed(hwnd),
            Dpi = (int)SafeGetDpi(hwnd)
        };
    }

    public static RectInfo GetWindowBounds(nint hwnd)
    {
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out NativeMethods.RECT rect, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            return new RectInfo { X = rect.Left, Y = rect.Top, Width = rect.Width, Height = rect.Height };
        }
        NativeMethods.GetWindowRect(hwnd, out rect);
        return new RectInfo { X = rect.Left, Y = rect.Top, Width = rect.Width, Height = rect.Height };
    }

    public static RectInfo GetClientBounds(nint hwnd)
    {
        NativeMethods.GetClientRect(hwnd, out var crect);
        var pt = new NativeMethods.POINT { X = 0, Y = 0 };
        NativeMethods.ClientToScreen(hwnd, ref pt);
        return new RectInfo { X = pt.X, Y = pt.Y, Width = crect.Width, Height = crect.Height };
    }

    public static bool FocusWindow(long hwndLong)
    {
        var hwnd = new nint(hwndLong);
        if (!NativeMethods.IsWindow(hwnd)) return false;

        if (NativeMethods.IsIconic(hwnd))
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

        if (NativeMethods.GetForegroundWindow() == hwnd)
            return true;

        var fg = NativeMethods.GetForegroundWindow();
        uint curTid = NativeMethods.GetCurrentThreadId();
        uint fgTid = fg != nint.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
                attached = NativeMethods.AttachThreadInput(curTid, fgTid, true);

            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);

            // If Windows foreground lock blocked SetForegroundWindow, gently unlock via dummy Alt tap
            if (NativeMethods.GetForegroundWindow() != hwnd)
            {
                NativeMethods.keybd_event(0x12, 0, 0, 0);
                NativeMethods.keybd_event(0x12, 0, NativeMethods.KEYEVENTF_KEYUP, 0);
                NativeMethods.SetForegroundWindow(hwnd);
            }
        }
        finally
        {
            if (attached) NativeMethods.AttachThreadInput(curTid, fgTid, false);
        }
        return NativeMethods.GetForegroundWindow() == hwnd;
    }

    public static bool SetWindowState(long hwndLong, string state)
    {
        var hwnd = new nint(hwndLong);
        if (!NativeMethods.IsWindow(hwnd)) return false;
        int cmd = state.ToLowerInvariant() switch
        {
            "minimize" or "min" => NativeMethods.SW_MINIMIZE,
            "maximize" or "max" => NativeMethods.SW_MAXIMIZE,
            _ => NativeMethods.SW_RESTORE
        };
        NativeMethods.ShowWindow(hwnd, cmd);
        return true;
    }

    public static bool ResizeClient(long hwndLong, int clientWidth, int clientHeight)
    {
        var hwnd = new nint(hwndLong);
        if (!NativeMethods.IsWindow(hwnd)) return false;
        if (NativeMethods.IsZoomed(hwnd) || NativeMethods.IsIconic(hwnd))
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

        NativeMethods.GetWindowRect(hwnd, out var wr);
        NativeMethods.GetClientRect(hwnd, out var cr);
        int extraW = wr.Width - cr.Width;
        int extraH = wr.Height - cr.Height;
        return NativeMethods.SetWindowPos(hwnd, nint.Zero, wr.Left, wr.Top,
            clientWidth + extraW, clientHeight + extraH,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    public static bool CloseWindow(long hwndLong)
    {
        var hwnd = new nint(hwndLong);
        if (!NativeMethods.IsWindow(hwnd)) return false;
        return NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, nint.Zero, nint.Zero);
    }

    public static WindowInfo? LaunchAndFind(string app, string? args, int timeoutMs = 8000)
    {
        var before = ListWindows(false).Select(w => w.Hwnd).ToHashSet();
        var psi = new ProcessStartInfo
        {
            FileName = app,
            Arguments = args ?? string.Empty,
            UseShellExecute = true
        };
        var proc = Process.Start(psi);
        int? targetPid = proc?.Id;

        var sw = Stopwatch.StartNew();
        WindowInfo? bestSmall = null;
        long firstSeenSmallMs = -1;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(50);
            var windows = ListWindows(false);
            var candidates = windows.Where(w =>
                !before.Contains(w.Hwnd) || (targetPid.HasValue && w.Pid == targetPid.Value && !before.Contains(w.Hwnd)))
                .ToList();

            // Prefer real application windows over tiny popups/bubbles like Chrome's "Terjemahkan halaman ini?"
            var mainCandidates = candidates.Where(w =>
            {
                if (w.Bounds.Width < 360 || w.Bounds.Height < 240) return false;
                var exStyle = NativeMethods.GetWindowLongPtr(new nint(w.Hwnd), unchecked((int)NativeMethods.GWL_EXSTYLE)).ToInt64();
                bool isTool = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
                return !isTool;
            }).OrderByDescending(w => (long)w.Bounds.Width * w.Bounds.Height).ToList();

            if (mainCandidates.Count > 0)
                return mainCandidates[0];

            // Fallback to a small window only if no main window appears within 600ms
            if (candidates.Count > 0)
            {
                bestSmall ??= candidates.OrderByDescending(w => (long)w.Bounds.Width * w.Bounds.Height).First();
                if (firstSeenSmallMs < 0) firstSeenSmallMs = sw.ElapsedMilliseconds;
                if (sw.ElapsedMilliseconds - firstSeenSmallMs >= 600)
                    return bestSmall;
            }
        }
        return bestSmall;
    }

    public static string GetProcessName(uint pid)
    {
        nint h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != nint.Zero)
        {
            try
            {
                var sb = new StringBuilder(512);
                uint len = (uint)sb.Capacity;
                if (NativeMethods.QueryFullProcessImageName(h, 0, sb, ref len))
                    return Path.GetFileNameWithoutExtension(sb.ToString());
            }
            finally { NativeMethods.CloseHandle(h); }
        }
        try { return Process.GetProcessById((int)pid).ProcessName; }
        catch { return "unknown"; }
    }

    private static uint SafeGetDpi(nint hwnd)
    {
        try { var d = NativeMethods.GetDpiForWindow(hwnd); return d > 0 ? d : 96; }
        catch { return 96; }
    }
}
