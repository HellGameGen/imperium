using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Skydive-class click-through topmost per-pixel alpha overlay using UpdateLayeredWindow.
/// Renders ghost AI cursor + glowing trail, active window border glow, click ripples,
/// agent annotations (rect/circle/arrow/line/label/spotlight), Set-of-Marks badges, and glass HUD pill.
/// </summary>
internal sealed class OverlayEngine : IDisposable
{
    private sealed class TrailPoint
    {
        public float X, Y;
        public long TickMs;
    }

    private sealed class Ripple
    {
        public float X, Y;
        public long StartMs;
        public Color Color;
    }

    private sealed class ActiveAnnotation
    {
        public required OverlayItem Item;
        public long ExpireMs;
    }

    private readonly PolicyGuard _policy;
    private readonly object _stateLock = new();
    private readonly Thread _uiThread;
    private readonly ManualResetEventSlim _ready = new(false);
    private OverlayForm? _form;

    private volatile bool _enabled = true;
    private volatile bool _showGhostCursor = true;
    private volatile bool _showGlow = true;
    private volatile bool _showSom = false;
    private volatile bool _showHud = true;
    private volatile bool _hudPinned = false;
    private volatile bool _excludeFromCapture = true;
    private volatile bool _disposed;

    // Confirmation panel (drawn into the same layered overlay frame; driven
    // exclusively by the WH_MOUSE_LL hook, never by window messages — this
    // window is WS_EX_TRANSPARENT and can never become an agent target).
    private ConfirmPanel? _confirmPanel;
    private RectInfo? _confirmApproveRect;
    private RectInfo? _confirmRejectRect;
    private long _confirmTickMs;
    private long _lastActivityMs;
    private bool _hudCurrentlyVisible;
    private bool _glowCurrentlyVisible;
    private Action? _onRequestExit;
    private NotifyIcon? _trayIcon;
    private string _trayTooltip = "Imperium Daemon (Warm)";
    private volatile bool _trayRequested;

    private float _cursorX = -100, _cursorY = -100;
    private float _targetX = -100, _targetY = -100;
    private long _cursorLastActiveMs;
    private readonly List<TrailPoint> _trail = new(64);
    private readonly List<Ripple> _ripples = new(16);
    private readonly List<ActiveAnnotation> _annotations = new(32);
    private RectInfo? _glowRect;
    private List<UiNode> _somNodes = new();
    private string _caption = "Imperium Ready";
    private double _lastLatencyMs;
    private string _stateLabel = "READY";
    private bool _dirty = true;
    private int _originX, _originY, _width, _height;

    public OverlayEngine(PolicyGuard policy)
    {
        _policy = policy;
        var p = policy.Policy;
        _enabled = p.OverlayEnabled;
        _showGhostCursor = p.OverlayGhostCursor;
        _showGlow = p.OverlayWindowGlow;
        _showSom = p.OverlayShowSom;
        _showHud = p.OverlayHudVisible;
        _excludeFromCapture = p.ExcludeOverlayFromCapture;

        var vs = FastCapture.GetVirtualScreenBounds();
        _originX = vs.X;
        _originY = vs.Y;
        _width = vs.Width;
        _height = vs.Height;

        _uiThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "Imperium.OverlayThread"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
    }

    private ConfirmHook? _confirmHook;
    private (Action<int, int> OnApprove, Action<int, int> OnReject)? _confirmCallbacks;

    /// <summary>Wires the physical approve/reject callbacks (dispatcher-owned).
    /// If the UI thread is already running, installs immediately via marshalled
    /// invoke; otherwise RunMessageLoop installs once callbacks exist.</summary>
    public void SetConfirmCallbacks(Action<int, int> onApprove, Action<int, int> onReject)
    {
        _confirmCallbacks = (onApprove, onReject);
        try
        {
            if (_form != null && !_form.IsDisposed && _form.IsHandleCreated && !_disposed)
            {
                if (_form.InvokeRequired)
                    _form.BeginInvoke(() => InstallConfirmHook())
;
                else
                    InstallConfirmHook();
            }
        }
        catch { }
    }

    private void InstallConfirmHook()
    {
        lock (_stateLock)
        {
            _confirmHook ??= new ConfirmHook();
            if (_confirmHook.Installed || _confirmCallbacks == null) return;
        }
        var (ap, rj) = _confirmCallbacks.Value;
        _confirmHook.Install(ConfirmationButtons, ap, rj);
    }

    private void RunMessageLoop()
    {
        try
        {
            _form = new OverlayForm(this, _originX, _originY, _width, _height);
            ApplyCaptureExclusion();
            // Register global kill-switch Ctrl+Alt+F12
            NativeMethods.RegisterHotKey(_form.Handle, 9001,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
                (uint)NativeMethods.VK_F12);
            _form.Show();
            if (_trayRequested) InitTrayIcon();
            // WH_MOUSE_LL approve hook (physical approval only; see ConfirmHook).
            // Callbacks are wired by CommandDispatcher via SetConfirmCallbacks.
            _confirmHook ??= new ConfirmHook();
            if (_confirmCallbacks != null)
            {
                var (ap, rj) = _confirmCallbacks.Value;
                _confirmHook.Install(ConfirmationButtons, ap, rj);
            }
            _ready.Set();
            Application.Run(_form);
        }
        catch
        {
            _ready.Set();
        }
    }

    public void ApplyCaptureExclusion()
    {
        if (_form == null || _form.IsDisposed) return;
        try
        {
            if (_form.InvokeRequired)
            {
                _form.BeginInvoke(ApplyCaptureExclusion);
                return;
            }
            NativeMethods.SetWindowDisplayAffinity(_form.Handle,
                _excludeFromCapture ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);
        }
        catch { }
    }

    public void ConfigureTray(int port, Action onRequestExit)
    {
        _trayTooltip = $"Imperium Daemon (Warm :{port})";
        _onRequestExit = onRequestExit;
        _trayRequested = true;
        if (_form == null || _form.IsDisposed || !_form.IsHandleCreated) return;
        try
        {
            if (_form.InvokeRequired)
            {
                _form.BeginInvoke(() => InitTrayIcon());
                return;
            }
            InitTrayIcon();
        }
        catch { }
    }

    private void InitTrayIcon()
    {
        if (_trayIcon != null || _disposed) return;
        try
        {
            using var iconBmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(iconBmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using var bg = new SolidBrush(Color.FromArgb(255, 11, 17, 32));
                using var ring = new Pen(Color.FromArgb(255, 56, 189, 248), 2.5f);
                using var dot = new SolidBrush(Color.FromArgb(255, 52, 211, 153));
                g.FillEllipse(bg, 2, 2, 28, 28);
                g.DrawEllipse(ring, 3, 3, 26, 26);
                g.FillEllipse(dot, 11, 11, 10, 10);
            }
            var hIcon = iconBmp.GetHicon();
            Icon ownedIcon;
            try
            {
                using var tmpIcon = Icon.FromHandle(hIcon);
                ownedIcon = (Icon)tmpIcon.Clone();
            }
            finally
            {
                NativeMethods.DestroyIcon(hIcon);
            }
            var menu = new ContextMenuStrip();
            menu.Items.Add(_trayTooltip).Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Pin / Unpin HUD", null, (_, _) => { _hudPinned = !_hudPinned; _lastActivityMs = Environment.TickCount64; _dirty = true; });
            menu.Items.Add("Clear Annotations", null, (_, _) => ClearAnnotations());
            menu.Items.Add("Stop (Kill-Switch)", null, (_, _) => { _policy.TriggerStop("Stopped from tray"); SetStatus("STOPPED", "Stopped from tray"); });
            menu.Items.Add("Resume", null, (_, _) => { _policy.Resume(); SetStatus("READY", "Resumed from tray"); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit Imperium", null, (_, _) => _onRequestExit?.Invoke());

            _trayIcon = new NotifyIcon
            {
                Icon = ownedIcon,
                Text = _trayTooltip.Length > 63 ? _trayTooltip[..63] : _trayTooltip,
                ContextMenuStrip = menu,
                Visible = true
            };
        }
        catch { }
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        _hudPinned = enabled;
        _lastActivityMs = Environment.TickCount64;
        _dirty = true;
    }

    public void SetOptions(bool? enabled = null, bool? ghost = null, bool? glow = null, bool? som = null, bool? hud = null, bool? excludeFromCapture = null)
    {
        if (enabled.HasValue && !(enabled.Value == false && HasConfirmation))
        {
            // Overlay hide must never hide a pending confirmation panel
            // (finding 11): while a confirmation is on screen the panel
            // stays visible regardless of enabled/hud toggles — only
            // HideConfirmation (approve/reject/expiry/stop) clears it.
            _enabled = enabled.Value;
        }
        if (ghost.HasValue) _showGhostCursor = ghost.Value;
        if (glow.HasValue) _showGlow = glow.Value;
        if (som.HasValue) _showSom = som.Value;
        if (hud.HasValue) { _showHud = hud.Value; _hudPinned = hud.Value; }
        if (excludeFromCapture.HasValue && excludeFromCapture.Value != _excludeFromCapture)
        {
            _excludeFromCapture = excludeFromCapture.Value;
            ApplyCaptureExclusion();
        }
        _lastActivityMs = Environment.TickCount64;
        _dirty = true;
    }

    public sealed record ConfirmPanel(string Title, string Detail, string Summary, string Reason,
        long ShownAtMs, long ExpiresAtMs, long ApproveAtMs);

    /// <summary>Shows the confirmation panel (30 s, approve enabled after 1 s).
    /// Rects are computed in screen coordinates by the render pass; until the
    /// first frame lands they are null and the hook cannot hit anything.</summary>
    public void ShowConfirmation(string title, string detail, string summary, string reason,
        long nowMs, long approveDelayMs, long ttlMs)
    {
        lock (_stateLock)
        {
            _confirmPanel = new ConfirmPanel(title, detail, summary, reason,
                nowMs, nowMs + ttlMs, nowMs + approveDelayMs);
            _confirmApproveRect = null;
            _confirmRejectRect = null;
            _confirmTickMs = nowMs;
            _lastActivityMs = nowMs;
            _dirty = true;
        }
    }

    public void HideConfirmation()
    {
        lock (_stateLock)
        {
            _confirmPanel = null;
            _confirmApproveRect = null;
            _confirmRejectRect = null;
            _dirty = true;
        }
    }

    public bool HasConfirmation { get { lock (_stateLock) return _confirmPanel != null; } }

    /// <summary>Live button rects for the WH_MOUSE_LL hook (screen coords).</summary>
    public (RectInfo? Approve, RectInfo? Reject) ConfirmationButtons()
    {
        lock (_stateLock)
        {
            if (_confirmPanel == null) return (null, null);
            return (_confirmApproveRect, _confirmRejectRect);
        }
    }

    public void SetStatus(string stateLabel, string caption, double? latencyMs = null)
    {
        lock (_stateLock)
        {
            _stateLabel = stateLabel;
            _caption = caption;
            if (latencyMs.HasValue) _lastLatencyMs = latencyMs.Value;
            _lastActivityMs = Environment.TickCount64;
            _dirty = true;
        }
    }

    public void SetTargetWindow(RectInfo? bounds)
    {
        lock (_stateLock)
        {
            _glowRect = bounds;
            _lastActivityMs = Environment.TickCount64;
            _dirty = true;
        }
    }

    public void SetSomNodes(List<UiNode> nodes)
    {
        lock (_stateLock)
        {
            _somNodes = nodes;
            _lastActivityMs = Environment.TickCount64;
            _dirty = true;
        }
    }

    public void MoveGhostCursor(int x, int y, bool ripple = false, string? rippleColor = null)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (_cursorX < 0 || _cursorY < 0)
            {
                _cursorX = x;
                _cursorY = y;
            }
            _targetX = x;
            _targetY = y;
            _cursorLastActiveMs = now;
            _lastActivityMs = now;
            _trail.Add(new TrailPoint { X = x, Y = y, TickMs = now });
            if (_trail.Count > 36) _trail.RemoveAt(0);
            if (ripple)
            {
                _ripples.Add(new Ripple
                {
                    X = x,
                    Y = y,
                    StartMs = now,
                    Color = string.IsNullOrEmpty(rippleColor) ? Color.FromArgb(255, 56, 189, 248) : WatchEngine.ParseHex(rippleColor)
                });
            }
            _dirty = true;
        }
    }

    public void AddAnnotations(IEnumerable<OverlayItem> items)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            foreach (var item in items)
            {
                int ttl = item.TtlMs <= 0 ? 60000 : item.TtlMs;
                _annotations.Add(new ActiveAnnotation { Item = item, ExpireMs = now + ttl });
            }
            _lastActivityMs = now;
            _dirty = true;
        }
    }

    public void ClearAnnotations()
    {
        lock (_stateLock)
        {
            _annotations.Clear();
            _somNodes.Clear();
            _ripples.Clear();
            _trail.Clear();
            _dirty = true;
        }
    }

    public bool CaptureOverlaySnapshot(string outPath)
    {
        try
        {
            using var bmp = RenderFrameToBitmap();
            if (bmp == null) return false;
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            bmp.Save(outPath, ImageFormat.Png);
            return true;
        }
        catch { return false; }
    }

    private void TickAndRender()
    {
        if (_disposed || _form == null || _form.IsDisposed) return;

        // Global Esc polling only while actively acting (never interferes when idle!)
        if (_policy.Policy.AllowKillSwitchEsc && _policy.IsActing)
        {
            if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE) & 0x8000) != 0)
            {
                _policy.TriggerStop("Stopped by user (Esc)");
                SetStatus("STOPPED", "Esc pressed — stopped immediately");
            }
        }

        long now = Environment.TickCount64;
        bool needRedraw = _dirty;

        lock (_stateLock)
        {
            // Smooth ghost cursor interpolation
            if (Math.Abs(_targetX - _cursorX) > 0.5f || Math.Abs(_targetY - _cursorY) > 0.5f)
            {
                _cursorX += (_targetX - _cursorX) * 0.42f;
                _cursorY += (_targetY - _cursorY) * 0.42f;
                needRedraw = true;
            }
            int trailBefore = _trail.Count;
            _trail.RemoveAll(t => now - t.TickMs > 550);
            if (_trail.Count != trailBefore || _trail.Count > 0) needRedraw = true;

            int ripBefore = _ripples.Count;
            _ripples.RemoveAll(r => now - r.StartMs > 520);
            if (_ripples.Count != ripBefore || _ripples.Count > 0) needRedraw = true;

            int annBefore = _annotations.Count;
            _annotations.RemoveAll(a => now > a.ExpireMs);
            if (_annotations.Count != annBefore) needRedraw = true;

            if (now - _cursorLastActiveMs < 2400 && _cursorLastActiveMs > 0) needRedraw = true;

            // Confirmation panel must redraw every tick (1 s approve arm,
            // 30 s expiry countdown) and stay visible regardless of HUD state.
            _confirmTickMs = now;
            if (_confirmPanel != null)
            {
                needRedraw = true;
                if (now >= _confirmPanel.ExpiresAtMs)
                {
                    _confirmPanel = null;
                    _confirmApproveRect = null;
                    _confirmRejectRect = null;
                }
            }

            bool shouldShowHud = _confirmPanel != null
                || (_showHud && (_hudPinned || _policy.IsActing || _policy.IsStopped || (now - _lastActivityMs < 4000)));
            if (shouldShowHud != _hudCurrentlyVisible)
            {
                _hudCurrentlyVisible = shouldShowHud;
                needRedraw = true;
            }
            bool shouldShowGlow = _showGlow && _glowRect != null && (_hudPinned || _policy.IsActing || _policy.IsStopped || (now - _lastActivityMs < 4000));
            if (shouldShowGlow != _glowCurrentlyVisible)
            {
                _glowCurrentlyVisible = shouldShowGlow;
                needRedraw = true;
            }
        }

        if (!needRedraw) return;
        _dirty = false;

        using var bmp = RenderFrameToBitmap();
        if (bmp != null)
            _form.PresentLayeredBitmap(bmp);
    }

    private Bitmap? RenderFrameToBitmap()
    {
        if (_width <= 0 || _height <= 0) return null;
        var bmp = new Bitmap(_width, _height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);

        if (!_enabled && _confirmPanel == null) return bmp;
        // A pending confirmation panel renders even when the overlay was
        // toggled off (finding 11): `overlay hide` / policy while a
        // confirmation is pending must not make the panel disappear —
        // only HideConfirmation (approve/reject/expiry/stop) clears it.

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        long now = Environment.TickCount64;

        RectInfo? glow;
        List<TrailPoint> trail;
        List<Ripple> ripples;
        List<ActiveAnnotation> anns;
        List<UiNode> som;
        float cx, cy;
        long lastCursor;
        string state, caption;
        double lat;
        ConfirmPanel? confirm;

        lock (_stateLock)
        {
            glow = _glowRect;
            trail = new List<TrailPoint>(_trail);
            ripples = new List<Ripple>(_ripples);
            anns = new List<ActiveAnnotation>(_annotations);
            som = new List<UiNode>(_somNodes);
            cx = _cursorX;
            cy = _cursorY;
            lastCursor = _cursorLastActiveMs;
            state = _stateLabel;
            caption = _caption;
            lat = _lastLatencyMs;
            confirm = _confirmPanel;
        }

        // 1. Active window Skydive soft border glow (auto-hides when idle so always-warm stays unobtrusive)
        if (_showGlow && _glowCurrentlyVisible && glow != null && glow.Width > 20 && glow.Height > 20)
        {
            int gx = glow.X - _originX;
            int gy = glow.Y - _originY;
            Color accent = state == "STOPPED" ? Color.FromArgb(255, 244, 63, 94) : Color.FromArgb(255, 56, 189, 248);
            for (int layer = 4; layer >= 1; layer--)
            {
                int alpha = layer switch { 4 => 22, 3 => 38, 2 => 68, _ => 170 };
                int pad = layer * 2;
                using var pen = new Pen(Color.FromArgb(alpha, accent.R, accent.G, accent.B), layer == 1 ? 2f : 3f);
                DrawRoundedRect(g, pen, gx - pad, gy - pad, glow.Width + pad * 2, glow.Height + pad * 2, 10 + pad);
            }
        }

        // 2. Live Set-of-Marks badges
        if (_showSom && som.Count > 0)
        {
            using var somFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            using var somPen = new Pen(Color.FromArgb(165, 56, 189, 248), 1.25f);
            using var bg = new SolidBrush(Color.FromArgb(220, 15, 23, 42));
            using var fg = new SolidBrush(Color.FromArgb(255, 248, 250, 252));
            foreach (var n in som)
            {
                if (n.Depth == 0 || n.Offscreen || n.Bounds.Width <= 6 || n.Bounds.Height <= 6) continue;
                int rx = n.Bounds.X - _originX;
                int ry = n.Bounds.Y - _originY;
                g.DrawRectangle(somPen, rx, ry, n.Bounds.Width, n.Bounds.Height);
                string t = n.Id.ToString();
                var sz = g.MeasureString(t, somFont);
                float bw = Math.Max(18, sz.Width + 6);
                float bh = Math.Max(15, sz.Height + 1);
                g.FillRectangle(bg, rx, ry, bw, bh);
                g.DrawString(t, somFont, fg, rx + 3, ry + 1);
            }
        }

        // 3. Agent visual annotations (rect, circle, arrow, line, label, spotlight)
        foreach (var a in anns)
        {
            var it = a.Item;
            var col = WatchEngine.ParseHex(it.Color);
            float life = Math.Clamp((a.ExpireMs - now) / 450f, 0f, 1f);
            int alpha = (int)(235 * life);
            var drawCol = Color.FromArgb(alpha, col.R, col.G, col.B);
            int rx = it.X - _originX;
            int ry = it.Y - _originY;
            int rx2 = it.X2 - _originX;
            int ry2 = it.Y2 - _originY;

            switch (it.Kind.ToLowerInvariant())
            {
                case "circle":
                {
                    using var pen = new Pen(drawCol, it.StrokeWidth);
                    using var fill = new SolidBrush(Color.FromArgb(alpha / 6, col.R, col.G, col.B));
                    g.FillEllipse(fill, rx, ry, Math.Max(8, it.Width), Math.Max(8, it.Height));
                    g.DrawEllipse(pen, rx, ry, Math.Max(8, it.Width), Math.Max(8, it.Height));
                    break;
                }
                case "arrow":
                {
                    using var pen = new Pen(drawCol, it.StrokeWidth + 0.5f) { EndCap = LineCap.ArrowAnchor, StartCap = LineCap.Round };
                    pen.CustomEndCap = new AdjustableArrowCap(5.5f, 6.5f);
                    g.DrawLine(pen, rx, ry, rx2, ry2);
                    break;
                }
                case "line":
                {
                    using var pen = new Pen(drawCol, it.StrokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(pen, rx, ry, rx2, ry2);
                    break;
                }
                case "spotlight":
                {
                    using var fill = new SolidBrush(Color.FromArgb(Math.Min(70, alpha / 3), col.R, col.G, col.B));
                    using var pen = new Pen(drawCol, it.StrokeWidth + 1f);
                    g.FillRectangle(fill, rx, ry, Math.Max(8, it.Width), Math.Max(8, it.Height));
                    DrawRoundedRect(g, pen, rx, ry, Math.Max(8, it.Width), Math.Max(8, it.Height), 8);
                    break;
                }
                default: // rect
                {
                    if (it.Width > 0 && it.Height > 0)
                    {
                        using var pen = new Pen(drawCol, it.StrokeWidth);
                        using var fill = new SolidBrush(Color.FromArgb(alpha / 10, col.R, col.G, col.B));
                        DrawRoundedRect(g, pen, rx, ry, it.Width, it.Height, 6);
                        g.FillRectangle(fill, rx, ry, it.Width, it.Height);
                    }
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(it.Text))
            {
                using var lblFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
                var sz = g.MeasureString(it.Text, lblFont);
                float lx = rx;
                float ly = Math.Max(4, ry - sz.Height - 11);
                using var pillBrush = new SolidBrush(Color.FromArgb(Math.Min(230, alpha), 15, 23, 42));
                using var borderPen = new Pen(drawCol, 1.3f);
                using var textBrush = new SolidBrush(Color.FromArgb(alpha, 248, 250, 252));
                FillRoundedRect(g, pillBrush, lx, ly, sz.Width + 14, sz.Height + 6, 6);
                DrawRoundedRect(g, borderPen, lx, ly, sz.Width + 14, sz.Height + 6, 6);
                g.DrawString(it.Text, lblFont, textBrush, lx + 7, ly + 3);
            }
        }

        // 4. Click ripples
        foreach (var r in ripples)
        {
            float t = Math.Clamp((now - r.StartMs) / 520f, 0f, 1f);
            float radius = 8 + t * 34;
            int alpha = (int)((1 - t) * 230);
            using var pen = new Pen(Color.FromArgb(alpha, r.Color.R, r.Color.G, r.Color.B), 2.5f * (1 - t * 0.4f));
            g.DrawEllipse(pen, r.X - _originX - radius, r.Y - _originY - radius, radius * 2, radius * 2);
        }

        // 5. Ghost AI cursor + trail
        if (_showGhostCursor && lastCursor > 0 && now - lastCursor < 2400)
        {
            for (int i = 1; i < trail.Count; i++)
            {
                float age = (now - trail[i].TickMs) / 550f;
                int a = (int)Math.Clamp((1 - age) * 145, 0, 145);
                if (a <= 2) continue;
                using var tp = new Pen(Color.FromArgb(a, 56, 189, 248), Math.Max(1.2f, 4f * (1 - age))) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(tp, trail[i - 1].X - _originX, trail[i - 1].Y - _originY, trail[i].X - _originX, trail[i].Y - _originY);
            }

            float fade = Math.Clamp((2400 - (now - lastCursor)) / 500f, 0f, 1f);
            int ca = (int)(245 * fade);
            float gx = cx - _originX;
            float gy = cy - _originY;
            PointF[] arrow =
            {
                new(gx, gy),
                new(gx, gy + 20),
                new(gx + 5.5f, gy + 15.5f),
                new(gx + 10.5f, gy + 24),
                new(gx + 13.5f, gy + 22.5f),
                new(gx + 8.5f, gy + 14),
                new(gx + 14.5f, gy + 13.5f)
            };
            using var cursorFill = new SolidBrush(Color.FromArgb(ca, 56, 189, 248));
            using var cursorEdge = new Pen(Color.FromArgb(ca, 15, 23, 42), 1.8f);
            g.FillPolygon(cursorFill, arrow);
            g.DrawPolygon(cursorEdge, arrow);
        }

        // 5b. Confirmation panel (physical approve only via WH_MOUSE_LL hook).
        // Drawn here (not a child window): the overlay stays WS_EX_TRANSPARENT,
        // never focusable, never an automatable agent target.
        if (confirm != null)
        {
            var primC = Screen.PrimaryScreen?.Bounds ?? new Rectangle(_originX, _originY, _width, _height);
            float pw = Math.Min(primC.Width - 40, 520f);
            float ph = 150f;
            float px = primC.X - _originX + (primC.Width - pw) / 2f;
            float py = primC.Y - _originY + primC.Height - ph - 54;
            long tick = _confirmTickMs;
            bool approveReady = tick >= confirm.ApproveAtMs;
            int remainSec = (int)Math.Max(0, (confirm.ExpiresAtMs - tick + 999) / 1000);

            using var bg = new SolidBrush(Color.FromArgb(232, 11, 17, 32));
            using var border = new Pen(Color.FromArgb(220, 244, 63, 94), 1.6f);
            using var titleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
            using var bodyFont = new Font("Segoe UI", 9.5f);
            using var fg = new SolidBrush(Color.FromArgb(245, 241, 245, 249));
            using var dim = new SolidBrush(Color.FromArgb(200, 148, 163, 184));
            FillRoundedRect(g, bg, px, py, pw, ph, 14);
            DrawRoundedRect(g, border, px, py, pw, ph, 14);
            g.DrawString(confirm.Title, titleFont, fg, px + 16, py + 10);
            g.DrawString($"{confirm.Summary} — {confirm.Detail}", bodyFont, fg, px + 16, py + 36);
            g.DrawString(confirm.Reason, bodyFont, dim, px + 16, py + 56);

            // Buttons bottom-right of the panel (screen coords for the hook).
            float bw = 118f, bh = 34f;
            float rejectX = px + pw - 16 - bw * 2 - 10;
            float approveX = px + pw - 16 - bw;
            float by = py + ph - 16 - bh;
            var approveRect = new RectInfo
            {
                X = _originX + (int)Math.Round(approveX),
                Y = _originY + (int)Math.Round(by),
                Width = (int)bw,
                Height = (int)bh
            };
            var rejectRect = new RectInfo
            {
                X = _originX + (int)Math.Round(rejectX),
                Y = _originY + (int)Math.Round(by),
                Width = (int)bw,
                Height = (int)bh
            };
            lock (_stateLock)
            {
                _confirmApproveRect = approveRect;
                _confirmRejectRect = rejectRect;
            }

            Color approveCol = approveReady ? Color.FromArgb(52, 211, 153) : Color.FromArgb(71, 85, 105);
            using (var ab = new SolidBrush(Color.FromArgb(240, approveCol.R, approveCol.G, approveCol.B)))
            using (var rf = new SolidBrush(Color.FromArgb(240, 30, 41, 59)))
            using (var rb = new Pen(Color.FromArgb(220, 244, 63, 94), 1.3f))
            {
                FillRoundedRect(g, ab, approveX, by, bw, bh, 8);
                FillRoundedRect(g, rf, rejectX, by, bw, bh, 8);
                DrawRoundedRect(g, rb, rejectX, by, bw, bh, 8);
            }
            using var btnFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            string approveLabel = approveReady ? "Approve" : $"Approve ({Math.Max(0, (confirm.ApproveAtMs - tick + 999) / 1000)}s)";
            g.DrawString(approveLabel, btnFont, fg, approveX + 12, by + 8);
            g.DrawString("Reject", btnFont, fg, rejectX + 12, by + 8);
            g.DrawString($"Berakhir dalam {remainSec} detik — tanpa klik = ditolak.", bodyFont, dim, px + 16, by + 6);
        }

        // 6. Floating glass HUD pill (bottom-center of primary monitor; auto-hides when idle)
        if (_showHud && _hudCurrentlyVisible)
        {
            var prim = Screen.PrimaryScreen?.Bounds ?? new Rectangle(_originX, _originY, _width, _height);
            string hudText = lat > 0
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"IMPERIUM  |  {state}  |  {caption}  ({lat:0.0} ms)  [Esc stop]")
                : $"IMPERIUM  |  {state}  |  {caption}  [Esc stop]";
            using var hudFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            var sz = g.MeasureString(hudText, hudFont);
            float pw = Math.Min(prim.Width - 40, sz.Width + 46);
            float ph = 32;
            float px = prim.X - _originX + (prim.Width - pw) / 2f;
            float py = prim.Y - _originY + prim.Height - ph - 54;

            Color dotColor = state switch
            {
                "ACTING" => Color.FromArgb(255, 56, 189, 248),
                "STOPPED" => Color.FromArgb(255, 244, 63, 94),
                _ => Color.FromArgb(255, 52, 211, 153)
            };

            using var bg = new SolidBrush(Color.FromArgb(215, 11, 17, 32));
            using var border = new Pen(Color.FromArgb(145, dotColor.R, dotColor.G, dotColor.B), 1.4f);
            using var dot = new SolidBrush(dotColor);
            using var fg = new SolidBrush(Color.FromArgb(245, 241, 245, 249));
            FillRoundedRect(g, bg, px, py, pw, ph, 16);
            DrawRoundedRect(g, border, px, py, pw, ph, 16);
            g.FillEllipse(dot, px + 13, py + 11, 10, 10);
            g.DrawString(hudText, hudFont, fg, px + 29, py + 7);
        }

        return bmp;
    }

    private static void DrawRoundedRect(Graphics g, Pen pen, float x, float y, float w, float h, float r)
    {
        using var path = BuildRoundPath(x, y, w, h, r);
        g.DrawPath(pen, path);
    }

    private static void FillRoundedRect(Graphics g, Brush brush, float x, float y, float w, float h, float r)
    {
        using var path = BuildRoundPath(x, y, w, h, r);
        g.FillPath(brush, path);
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

    public void Dispose()
    {
        _disposed = true;
        try { _confirmHook?.Dispose(); } catch { }
        try
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }
        catch { }
        if (_form != null && !_form.IsDisposed)
        {
            try
            {
                _form.BeginInvoke(() =>
                {
                    NativeMethods.UnregisterHotKey(_form.Handle, 9001);
                    _form.Close();
                });
            }
            catch { }
        }
    }

    private sealed class OverlayForm : Form
    {
        private readonly OverlayEngine _owner;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly int _ox, _oy, _w, _h;

        public OverlayForm(OverlayEngine owner, int ox, int oy, int w, int h)
        {
            _owner = owner;
            _ox = ox;
            _oy = oy;
            _w = w;
            _h = h;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(ox, oy, w, h);
            TopMost = true;
            Text = "ImperiumOverlay";

            _timer = new System.Windows.Forms.Timer { Interval = 16 }; // ~60 FPS
            _timer.Tick += (_, _) => _owner.TickAndRender();
            _timer.Start();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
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
                _owner._policy.TriggerStop("Stopped by Ctrl+Alt+F12");
                _owner.SetStatus("STOPPED", "Ctrl+Alt+F12 pressed — stopped");
                return;
            }
            base.WndProc(ref m);
        }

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
                var dstPt = new NativeMethods.POINT { X = _ox, Y = _oy };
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
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
