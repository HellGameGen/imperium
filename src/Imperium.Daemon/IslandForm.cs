using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Dynamic Island: small top-center layered pill on the primary screen.
/// Both windows are WinForms + GDI (UpdateLayeredWindow per-pixel alpha),
/// WS_EX_TRANSPARENT + WS_EX_NOACTIVATE: ordinary clicks fall through to the
/// app underneath. Only physical Ctrl+click and panel buttons are consumed,
/// via the WH_MOUSE_LL hook (ConfirmHook) — window messages never arrive on
/// this click-through surface.
///
/// The island window is sized exactly to its content (pill or expanded
/// panel) and moved/resized per morph frame; it never covers the full
/// screen. The timer exists only while something animates (morph, acting
/// elapsed counter, Done flash, confirmation countdown) and is stopped when
/// idle — no 60 FPS polling, no aggressive polling anywhere.
///
/// Draw order each frame: island pill (+ optional expanded log panel with
/// Stop/Resume rects in screen coords) at top-center, confirmation panel
/// bottom-center when a pending waits (separate surface, spec §4).
/// </summary>
internal sealed class IslandForm : Form
{
    // Spec palette (flat dark).
    private static readonly Color Bg = Color.FromArgb(255, 0x0B, 0x0C, 0x0E);
    private static readonly Color Border = Color.FromArgb(255, 0x23, 0x26, 0x2B);
    private static readonly Color Accent = Color.FromArgb(255, 0xD9, 0xA4, 0x41);
    private static readonly Color SafeGreen = Color.FromArgb(255, 0x34, 0xA8, 0x76);
    private static readonly Color DangerRed = Color.FromArgb(255, 0xE0, 0x55, 0x55);
    private static readonly Color Fg = Color.FromArgb(255, 0xF1, 0xF5, 0xF9);
    private static readonly Color Dim = Color.FromArgb(255, 0x94, 0xA3, 0xB8);

    private const int TickMs = 16; // ~60 FPS, only while animating

    private readonly OverlayEngine _owner;
    private readonly System.Windows.Forms.Timer _timer;

    // Round 3 memory trim: the 60 FPS acting/morph/countdown path used to
    // allocate a fresh Bitmap + Graphics + Font/Pen/Brush/GraphicsPath set on
    // EVERY tick. The GC could not keep up with the native GDI+ churn, so
    // working set and private bytes grew steadily across cycles. Reuse one
    // canvas (resized only when geometry changes) and one cached GDI+ object
    // set; the paint path allocates no bitmaps/fonts/brushes/pens per frame.
    private Bitmap? _canvas;
    private Graphics? _canvasG;
    private int _canvasW, _canvasH;
    private Bitmap? _measureBmp;
    private Graphics? _measureG;
    private readonly Font _pillFont = new("Segoe UI", 9.5f, FontStyle.Bold);
    private readonly Font _titleFont = new("Segoe UI", 10.5f, FontStyle.Bold);
    private readonly Font _bodyFont = new("Segoe UI", 9f);
    private readonly SolidBrush _bgBrush = new(Bg);
    private readonly SolidBrush _fgBrush = new(Fg);
    private readonly SolidBrush _dimBrush = new(Dim);
    private readonly SolidBrush _safeBrush = new(SafeGreen);
    private readonly SolidBrush _accentBrush = new(Accent);
    private readonly SolidBrush _dangerBrush = new(DangerRed);
    private readonly Pen _borderPen = new(Border, 1f);

    // Current window geometry in screen coords (owned by the UI thread).
    private int _x, _y, _w, _h;
    private int _pillW = IslandGeometry.MinPillWidth;
    // Morph animation (UI-thread confined).
    private bool _morphing;
    private long _morphStartMs;
    private int _morphFromW, _morphFromH, _morphToW, _morphToH, _morphFromX, _morphToX;
    private bool _morphToExpanded;

    public IslandForm(OverlayEngine owner)
    {
        _owner = owner;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Text = "ImperiumIsland";
        _timer = new System.Windows.Forms.Timer { Interval = TickMs };
        _timer.Tick += (_, _) => _owner.TickAndRender();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Click-through for ordinary clicks; the hook still sees every
            // physical gesture and swallows the ones that belong to us.
            cp.ExStyle |= NativeMethods.WS_EX_LAYERED
                        | NativeMethods.WS_EX_TRANSPARENT
                        | NativeMethods.WS_EX_TOPMOST
                        | NativeMethods.WS_EX_TOOLWINDOW
                        | NativeMethods.WS_EX_NOACTIVATE;
            cp.Style = NativeMethods.WS_POPUP;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == 9001)
        {
            _owner.OnHotkeyKillSwitch();
            return;
        }
        base.WndProc(ref m);
    }

    // ------------------------------------------------------------ geometry

    private (int X, int Y, int W, int H) Primary()
    {
        var s = Screen.PrimaryScreen?.Bounds;
        if (s.HasValue) return (s.Value.X, s.Value.Y, s.Value.Width, s.Value.Height);
        return (SystemInformation.VirtualScreen.X, SystemInformation.VirtualScreen.Y,
            SystemInformation.VirtualScreen.Width, SystemInformation.VirtualScreen.Height);
    }

    /// <summary>Pill width needed for the given text (measured once per change
    /// by the caller on the UI thread, then cached in _pillW). Measurement
    /// bitmaps/fonts are cached per form (Round 3 memory trim).</summary>
    public int MeasurePillWidth(string text)
    {
        if (_measureBmp == null)
        {
            _measureBmp = new Bitmap(8, 8);
            _measureG = Graphics.FromImage(_measureBmp);
            _measureG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }
        var sz = _measureG!.MeasureString(text ?? string.Empty, _pillFont);
        return IslandGeometry.ClampPillWidth((int)Math.Ceiling(sz.Width) + 54);
    }

    public int PillWidth => _pillW;
    public bool Expanded { get; private set; }
    public (int X, int Y) Origin => (_x, _y);

    public void SetPillWidth(int w) => _pillW = IslandGeometry.ClampPillWidth(w);

    /// <summary>Target island rect for the current pill width + expand state.</summary>
    public (int X, int Y, int W, int H) TargetRect()
    {
        var (sx, sy, sw, _) = Primary();
        int w = Expanded
            ? IslandGeometry.ExpandedWidth(_pillW, sw)
            : _pillW;
        int h = Expanded ? IslandGeometry.PanelHeight : IslandGeometry.PillHeight;
        return (IslandGeometry.TopCenterX(sx, sw, w), sy + IslandGeometry.TopMargin, w, h);
    }

    /// <summary>Screen-space button rects for the hook (null unless expanded
    /// and the morph finished).</summary>
    public (RectInfo? Stop, RectInfo? Resume) CurrentButtons(bool stopEnabled, bool resumeEnabled)
    {
        if (!Expanded || _morphing) return (null, null);
        var panel = new RectInfo { X = _x, Y = _y, Width = _w, Height = _h };
        var (stop, resume) = IslandGeometry.PanelButtons(panel);
        return (stopEnabled ? stop : null, resumeEnabled ? resume : null);
    }

    /// <summary>Starts (or snaps) the island to its target rect. Snaps on
    /// first show and when not morphing; morphs on expand/collapse toggles.</summary>
    public void SyncGeometry(bool animate)
    {
        var (tx, ty, tw, th) = TargetRect();
        if (!IsHandleCreated) { _x = tx; _y = ty; _w = tw; _h = th; return; }
        if (_w == 0 || !animate)
        {
            _morphing = false;
            _x = tx; _y = ty; _w = tw; _h = th;
            ApplyBounds();
            return;
        }
        _morphing = true;
        _morphStartMs = Environment.TickCount64;
        _morphFromW = _w; _morphFromH = _h; _morphFromX = _x;
        _morphToW = tw; _morphToH = th; _morphToX = tx;
        _morphToExpanded = Expanded;
        ApplyBounds(); // no-op visually; keeps the window in sync this tick
    }

    /// <summary>Advance one morph step. Returns true while still animating.
    /// Called from the overlay tick on the UI thread.</summary>
    public bool StepMorph(long nowMs)
    {
        if (!_morphing) return false;
        double t = (nowMs - _morphStartMs) / (double)IslandGeometry.MorphMs;
        if (t >= 1.0)
        {
            _morphing = false;
            var (tx, ty, tw, th) = TargetRect();
            _x = tx; _y = ty; _w = tw; _h = th;
        }
        else
        {
            _x = IslandGeometry.Lerp(_morphFromX, _morphToX, t);
            _w = IslandGeometry.Lerp(_morphFromW, _morphToW, t);
            _h = IslandGeometry.Lerp(_morphFromH, _morphToH, t);
            // Y stays at the top margin throughout.
            var (_, ty, _, _) = TargetRect();
            _y = ty;
        }
        ApplyBounds();
        return _morphing;
    }

    public void SetExpanded(bool expanded)
    {
        if (Expanded == expanded) return;
        Expanded = expanded;
        SyncGeometry(animate: true);
    }

    private void ApplyBounds()
    {
        if (!IsHandleCreated || _w <= 0 || _h <= 0) return;
        Bounds = new Rectangle(_x, _y, _w, _h);
    }

    public void SetTimerRunning(bool running)
    {
        if (running && !_timer.Enabled) _timer.Start();
        else if (!running && _timer.Enabled) _timer.Stop();
    }

    // ------------------------------------------------------------ painting

    /// <summary>Paints one frame into a REUSED transparent canvas sized to the
    /// island window; the returned bitmap is owned by this form and stays
    /// valid until the next render/Dispose (do NOT dispose it in the caller).
    /// Confirm panel painted by ConfirmForm.Render.</summary>
    public Bitmap? RenderIslandBitmap(RectInfo islandScreen, IslandDisplayState state,
        IslandRingBuffer log, bool stopped, string gateLine, long nowMs)
    {
        int w = Math.Max(1, _w), h = Math.Max(1, _h);
        if (_canvas == null || _canvasW != w || _canvasH != h)
        {
            _canvasG?.Dispose();
            _canvas?.Dispose();
            _canvas = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            _canvasG = Graphics.FromImage(_canvas);
            _canvasW = w; _canvasH = h;
        }
        var bmp = _canvas;
        var g = _canvasG!;
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        bool expanded = Expanded && !_morphing;
        float radius = Math.Min(h, IslandGeometry.PillHeight) / 2f;

        FillRoundedRect(g, _bgBrush, 0, 0, w - 1, h - 1, radius);
        DrawRoundedRect(g, _borderPen, 0, 0, w - 1, h - 1, radius);

        Color dot = DotColor(state);
        var dotBrush = dot == SafeGreen ? _safeBrush : dot == DangerRed ? _dangerBrush : _accentBrush;
        if (!expanded)
        {
            // Pill: dot + text (idle: amber accent dot + "Imperium").
            g.FillEllipse(dotBrush, 12, (h - 10) / 2f, 10, 10);
            string text = state.PillText(nowMs);
            var sz = g.MeasureString(text, _pillFont);
            float tx = 12 + 10 + 8;
            float ty = (h - sz.Height) / 2f;
            if (tx + sz.Width > w - 8)
            {
                // Ellipsize long descriptions instead of overflowing the pill.
                text = Ellipsize(g, text, _pillFont, w - tx - 10);
                sz = g.MeasureString(text, _pillFont);
            }
            g.DrawString(text, _pillFont, _fgBrush, tx, ty);
            return bmp;
        }

        // Expanded panel: header (dot + state + gate line) + last actions.
        g.FillEllipse(dotBrush, 14, 13, 10, 10);
        g.DrawString(state.StateWord, _titleFont, _fgBrush, 30, 10);
        string sub = string.IsNullOrWhiteSpace(gateLine) ? "Ctrl+click to collapse" : gateLine;
        g.DrawString(sub, _bodyFont, _dimBrush, 30, 32);

        var entries = log.SnapshotNewestFirst();
        float ly = 58;
        int shown = 0;
        foreach (var e in entries)
        {
            if (shown >= 5) break;
            // Latest action first; dot shows its verdict.
            Color vc = VerdictColor(e.Verdict);
            var vb = vc == SafeGreen ? _safeBrush : vc == Accent ? _accentBrush : _dangerBrush;
            g.FillEllipse(vb, 16, ly + 3, 8, 8);
            string line = $"{e.Description} · {e.DurationMs:0} ms" + (e.Ok ? "" : $" ({e.Code ?? "failed"})");
            if (!e.Ok && e.Verdict == RiskLevel.Confirm) line = $"{e.Description} · awaiting approval";
            g.DrawString(line, _bodyFont, _fgBrush, 32, ly);
            ly += 20;
            shown++;
        }
        if (shown == 0)
            g.DrawString("No actions yet.", _bodyFont, _dimBrush, 32, ly);

        // Stop / Resume buttons (screen rects recomputed by CurrentButtons).
        var (stop, resume) = IslandGeometry.PanelButtons(
            new RectInfo { X = islandScreen.X, Y = islandScreen.Y, Width = islandScreen.Width, Height = islandScreen.Height });
        DrawPanelButton(g, stop, "Stop", enabled: !stopped, danger: true, local: (islandScreen.X, islandScreen.Y));
        DrawPanelButton(g, resume, "Resume", enabled: stopped, danger: false, local: (islandScreen.X, islandScreen.Y));
        return bmp;
    }

    private void DrawPanelButton(Graphics g, RectInfo screenRect, string label, bool enabled, bool danger, (int X, int Y) local)
    {
        float x = screenRect.X - local.X, y = screenRect.Y - local.Y;
        float w = screenRect.Width, h = screenRect.Height;
        Color fill = !enabled ? Color.FromArgb(255, 0x1E, 0x24, 0x2B)
            : danger ? DangerRed : SafeGreen;
        using var bg = new SolidBrush(fill);
        FillRoundedRect(g, bg, x, y, w, h, 8);
        DrawRoundedRect(g, _borderPen, x, y, w, h, 8);
        var textBrush = enabled ? Brushes.White : _dimBrush;
        var sz = g.MeasureString(label, _pillFont);
        g.DrawString(label, _pillFont, textBrush, x + (w - sz.Width) / 2f, y + (h - sz.Height) / 2f);
    }

    private static Color DotColor(IslandDisplayState state)
    {
        return state.DotVerdict switch
        {
            RiskLevel.Safe => SafeGreen,
            RiskLevel.Confirm => Accent,
            RiskLevel.Block => DangerRed,
            _ => Accent,
        };
    }

    private static Color VerdictColor(RiskLevel v) => v switch
    {
        RiskLevel.Safe => SafeGreen,
        RiskLevel.Confirm => Accent,
        _ => DangerRed,
    };

    private static string Ellipsize(Graphics g, string text, Font font, float maxWidth)
    {
        if (maxWidth <= 0) return string.Empty;
        if (g.MeasureString(text, font).Width <= maxWidth) return text;
        const string ellipsis = "…";
        string t = text;
        while (t.Length > 1 && g.MeasureString(t + ellipsis, font).Width > maxWidth)
            t = t[..^1];
        return t + ellipsis;
    }

    internal static void FillRoundedRect(Graphics g, Brush brush, float x, float y, float w, float h, float r)
    {
        using var path = BuildRoundPath(x, y, w, h, r);
        g.FillPath(brush, path);
    }

    internal static void DrawRoundedRect(Graphics g, Pen pen, float x, float y, float w, float h, float r)
    {
        using var path = BuildRoundPath(x, y, w, h, r);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath BuildRoundPath(float x, float y, float w, float h, float r)
    {
        float d = Math.Min(r * 2, Math.Min(w, h));
        var p = new GraphicsPath();
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>Presents a bitmap via UpdateLayeredWindow at the window origin.</summary>
    public void PresentLayeredBitmap(Bitmap bitmap)
    {
        if (IsDisposed || !IsHandleCreated) return;
        nint screenDc = NativeMethods.GetDC(nint.Zero);
        nint memDc = NativeMethods.CreateCompatibleDC(screenDc);
        nint hBitmap = nint.Zero;
        nint oldBitmap = nint.Zero;
        try
        {
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);
            var size = new NativeMethods.SIZE { cx = _w, cy = _h };
            var srcPt = new NativeMethods.POINT { X = 0, Y = 0 };
            var dstPt = new NativeMethods.POINT { X = _x, Y = _y };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };
            NativeMethods.UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, NativeMethods.ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != nint.Zero) NativeMethods.SelectObject(memDc, oldBitmap);
            if (hBitmap != nint.Zero) NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            NativeMethods.ReleaseDC(nint.Zero, screenDc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _canvasG?.Dispose();
            _canvas?.Dispose();
            _measureG?.Dispose();
            _measureBmp?.Dispose();
            _pillFont.Dispose();
            _titleFont.Dispose();
            _bodyFont.Dispose();
            _bgBrush.Dispose();
            _fgBrush.Dispose();
            _dimBrush.Dispose();
            _safeBrush.Dispose();
            _accentBrush.Dispose();
            _dangerBrush.Dispose();
            _borderPen.Dispose();
        }
        base.Dispose(disposing);
    }
}
