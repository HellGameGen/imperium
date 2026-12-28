using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Dynamic Island overlay on a dedicated STA thread: two small WinForms/GDI
/// layered windows (UpdateLayeredWindow per-pixel alpha, both
/// WS_EX_TRANSPARENT + WS_EX_NOACTIVATE):
/// - IslandForm: top-center pill (idle: amber dot + "Imperium"; acting:
///   verdict dot + human description + elapsed/live ms). Ctrl+click
///   (physical, via the WH_MOUSE_LL hook — never window messages, this
///   window is click-through) expands the log panel: last actions from the
///   50-entry ring, gate state, and Stop/Resume buttons that only respond
///   to verified physical clicks. Ctrl+click again collapses.
/// - ConfirmForm: SEPARATE bottom-center confirmation panel (spec §4),
///   unchanged gate semantics — physical Approve only via the hook.
///
/// RAM budget (hard constraint): daemon+island share one process and must
/// stay ≤100 MB working set idle and executing. The island contributes
/// almost nothing: no fullscreen buffers, no 60 FPS timer when idle (the
/// timer runs only during morph/acting/flash/countdown), a 50-entry log
/// ring, and no retained UIA nodes (SetSomNodes drops them). Ghost cursor,
/// trail, ripples, annotations, glow and SoM badges are gone — replaced by
/// the pill. The legacy public surface (SetStatus, MoveGhostCursor, …)
/// stays so CommandDispatcher/FastIntentRunner compile unchanged,
/// degraded to state updates.
/// </summary>
internal sealed class OverlayEngine : IDisposable
{
    private readonly PolicyGuard _policy;
    private readonly object _stateLock = new();
    private readonly Thread _uiThread;
    private readonly ManualResetEventSlim _ready = new(false);
    private IslandForm? _form;
    private ConfirmForm? _confirmForm;

    private volatile bool _enabled = true;
    private volatile bool _dirty = true;
    private volatile bool _disposed;

    // Island state (IslandDisplayState is pure/testable; written under lock).
    private readonly IslandDisplayState _island = new();
    private readonly IslandRingBuffer _log = new();
    private bool _islandExpanded;
    private string _islandGateLine = string.Empty;

    // Confirmation panel state (driven by dispatcher; hook reads rects).
    private ConfirmPanel? _confirmPanel;
    private RectInfo? _confirmApproveRect;
    private RectInfo? _confirmRejectRect;
    private long _confirmTickMs;
    // Last confirmation-panel render state: the panel only changes visually
    // once per countdown second or when the Approve lockout flips, so
    // TickAndRender can skip redundant 60 FPS bitmap allocations while the
    // panel is shown (gate-on working-set trim).
    private ConfirmPanel? _confirmRenderedPanel;
    private long _confirmRenderedSec = long.MinValue;
    private bool _confirmRenderedApproveReady;

    private Action? _onRequestExit;
    private NotifyIcon? _trayIcon;
    private string _trayTooltip = "Imperium Daemon (Warm)";
    private volatile bool _trayRequested;

    private ConfirmHook? _confirmHook;
    private (Action<int, int> OnApprove, Action<int, int> OnReject)? _confirmCallbacks;
    private (Action OnToggle, Action OnStop, Action OnResume)? _islandCallbacks;

    public sealed record ConfirmPanel(string Title, string Detail, string Summary, string Reason,
        long ShownAtMs, long ExpiresAtMs, long ApproveAtMs);

    public OverlayEngine(PolicyGuard policy)
    {
        _policy = policy;
        var p = policy.Policy;
        _enabled = p.OverlayEnabled;

        _uiThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "Imperium.OverlayThread"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
    }

    /// <summary>Wires the physical approve/reject callbacks (dispatcher-owned).
    /// If the UI thread is already running, installs immediately via marshalled
    /// invoke; otherwise RunMessageLoop installs once callbacks exist.</summary>
    public void SetConfirmCallbacks(Action<int, int> onApprove, Action<int, int> onReject)
    {
        _confirmCallbacks = (onApprove, onReject);
        EnsureHookInstalled();
    }

    /// <summary>Wires island gestures (dispatcher-owned): Ctrl+click toggle
    /// (overlay-internal state), Stop (PolicyGuard.TriggerStop equivalent —
    /// the dispatcher passes its own stop handler), Resume (physical tray /
    /// island only; agent resume stays Blocked).</summary>
    public void SetIslandCallbacks(Action onToggle, Action onStop, Action onResume)
    {
        _islandCallbacks = (onToggle, onStop, onResume);
        EnsureHookInstalled();
    }

    private void EnsureHookInstalled()
    {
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
        var isl = _islandCallbacks;
        _confirmHook.Install(
            ConfirmationButtons, ap, rj,
            islandAreas: IslandAreas,
            onIslandToggle: isl?.OnToggle ?? ToggleIslandExpanded,
            onIslandStop: isl?.OnStop,
            onIslandResume: isl?.OnResume);
    }

    private void RunMessageLoop()
    {
        try
        {
            _form = new IslandForm(this);
            _confirmForm = new ConfirmForm(this);
            ApplyCaptureExclusion();
            // Register global kill-switch Ctrl+Alt+F12 on the island window.
            NativeMethods.RegisterHotKey(_form.Handle, 9001,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
                (uint)NativeMethods.VK_F12);
            _form.Show();
            if (_trayRequested) InitTrayIcon();
            // WH_MOUSE_LL hook (physical approve/reject + island gestures).
            // Callbacks are wired by CommandDispatcher via SetConfirmCallbacks.
            _confirmHook ??= new ConfirmHook();
            if (_confirmCallbacks != null)
            {
                var (ap, rj) = _confirmCallbacks.Value;
                var isl = _islandCallbacks;
                _confirmHook.Install(
                    ConfirmationButtons, ap, rj,
                    islandAreas: IslandAreas,
                    onIslandToggle: isl?.OnToggle ?? ToggleIslandExpanded,
                    onIslandStop: isl?.OnStop,
                    onIslandResume: isl?.OnResume);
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
        // Policy default excludes the overlay from capture; keep both windows out.
        if (_form == null || _form.IsDisposed) return;
        try
        {
            if (_form.InvokeRequired)
            {
                _form.BeginInvoke(ApplyCaptureExclusion);
                return;
            }
            if (_form.IsHandleCreated)
                NativeMethods.SetWindowDisplayAffinity(_form.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            if (_confirmForm != null && !_confirmForm.IsDisposed && _confirmForm.IsHandleCreated)
                NativeMethods.SetWindowDisplayAffinity(_confirmForm.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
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
                using var bg = new SolidBrush(Color.FromArgb(255, 0x0B, 0x0C, 0x0E));
                using var ring = new Pen(Color.FromArgb(255, 0xD9, 0xA4, 0x41), 2.5f);
                using var dot = new SolidBrush(Color.FromArgb(255, 0x34, 0xA8, 0x76));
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
            menu.Items.Add("Toggle Island Panel (Ctrl+click)", null, (_, _) => ToggleIslandExpanded());
            menu.Items.Add("Stop (Kill-Switch)", null, (_, _) => RequestStopFromIsland("Stopped from tray"));
            menu.Items.Add("Resume", null, (_, _) => RequestResumeFromIsland());
            bool autostartOn = false;
            try { autostartOn = AutostartPolicy.IsEnabled(AutostartRegistration.GetCommand()); } catch { }
            var autostartItem = new ToolStripMenuItem("Start with Windows (autostart)", null, (s, _) =>
            {
                try
                {
                    if (AutostartPolicy.IsEnabled(AutostartRegistration.GetCommand()))
                    {
                        AutostartRegistration.Disable();
                        ((ToolStripMenuItem)s!).Checked = false;
                    }
                    else
                    {
                        var exe = ImperiumClient.ResolveDaemonPath()
                            ?? Process.GetCurrentProcess().MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(exe))
                        {
                            AutostartRegistration.Enable(exe);
                            ((ToolStripMenuItem)s!).Checked = true;
                        }
                    }
                }
                catch { }
            })
            { Checked = autostartOn, CheckOnClick = false };
            menu.Items.Add(autostartItem);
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

    // ------------------------------------------------------------ legacy surface

    public void SetEnabled(bool enabled)
    {
        lock (_stateLock)
        {
            _enabled = enabled;
            _dirty = true;
        }
    }

    public void SetOptions(bool? enabled = null, bool? ghost = null, bool? glow = null, bool? som = null, bool? hud = null, bool? excludeFromCapture = null)
    {
        // Island-era: ghost/glow/som/hud toggles no longer have visuals; the
        // island pill itself follows enabled. A pending confirmation panel
        // stays visible regardless (finding §4 / F11), exactly as before.
        if (enabled.HasValue && !(enabled.Value == false && _confirmPanel != null))
        {
            lock (_stateLock)
            {
                _enabled = enabled.Value;
                _dirty = true;
            }
        }
    }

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
            _island.Flash(title, RiskLevel.Confirm, ok: false, code: "confirmation_required", durationMs: 0, nowMs: nowMs);
            _dirty = true;
        }
        WakeUi();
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
        WakeUi();
    }

    public bool HasConfirmation { get { lock (_stateLock) return _confirmPanel != null; } }

    /// <summary>Seconds until the confirmation panel expires (countdown
    /// shown on the panel; -1 when no panel). Pure read of panel state —
    /// the render pass formats it; exposed for tests/diagnostics.</summary>
    public int ConfirmRemainingSeconds(long nowMs)
    {
        lock (_stateLock)
        {
            if (_confirmPanel == null) return -1;
            return ConfirmCountdown.RemainingSeconds(_confirmPanel.ExpiresAtMs, nowMs);
        }
    }

    /// <summary>Live confirmation button rects for the WH_MOUSE_LL hook.</summary>
    public (RectInfo? Approve, RectInfo? Reject) ConfirmationButtons()
    {
        lock (_stateLock)
        {
            if (_confirmPanel == null) return (null, null);
            return (_confirmApproveRect, _confirmRejectRect);
        }
    }

    /// <summary>Screen-space island hit areas for the hook. Written on the UI
    /// thread each frame; read here under the state lock (fields are plain
    /// ints set by the paint pass before the frame presents).</summary>
    public IslandHitAreas? IslandAreas()
    {
        lock (_stateLock)
        {
            if (_form == null || _form.IsDisposed || !_islandExpanded) return null;
            var (ox, oy) = _form.Origin;
            var (tw, th) = (_form.Width, _form.Height);
            if (tw <= 0 || th <= 0) return null;
            var pill = new RectInfo { X = ox, Y = oy, Width = tw, Height = th };
            var (stop, resume) = _form.CurrentButtons(stopEnabled: !_policy.IsStopped, resumeEnabled: _policy.IsStopped);
            // Button rects are only live when the panel is fully expanded.
            var areas = new IslandHitAreas(
                Pill: pill,
                Panel: pill,
                StopButton: stop,
                ResumeButton: resume,
                StopEnabled: stop != null,
                ResumeEnabled: resume != null);
            return areas;
        }
    }

    /// <summary>Records one finished/stored/blocked action in the ring (≤50)
    /// and flashes the pill. Called by the dispatcher on every Done path.</summary>
    public void RecordAction(string description, RiskLevel verdict, bool ok, string? code, double durationMs)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            _log.Add(new IslandLogEntry(DateTimeOffset.UtcNow, description, verdict, ok, code, durationMs));
            if (ok)
                _island.Finish(ok, code, durationMs, now);
            else
                _island.Flash(code == "confirmation_required" ? "Menunggu persetujuan" : description,
                    verdict, ok: false, code, durationMs, now);
            _islandGateLine = $"Gate: {verdict.ToString().ToLowerInvariant()} · {description}{(code == null ? "" : $" ({code})")}";
            _dirty = true;
        }
        WakeUi();
    }

    /// <summary>Begins the live acting segment (dot + description + live ms).</summary>
    public void BeginAction(string description, RiskLevel verdict)
    {
        lock (_stateLock)
        {
            _island.Begin(description, verdict, Environment.TickCount64);
            _islandGateLine = $"Gate: {verdict.ToString().ToLowerInvariant()} · {description}";
            _dirty = true;
        }
        WakeUi();
    }

    public void SetStatus(string stateLabel, string caption, double? latencyMs = null)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            bool stopped = string.Equals(stateLabel, "STOPPED", StringComparison.OrdinalIgnoreCase)
                        || _policy.IsStopped;
            _island.SetStopped(stopped);
            // Legacy callers pass captions like "Clicked [3] OK" or
            // "Typing (27 chars)": use them verbatim as the pill text via a
            // Done flash when idle, or keep the acting description live.
            if (_island.Mode == IslandMode.Acting && !string.IsNullOrWhiteSpace(caption)
                && caption.StartsWith("ACTING", StringComparison.OrdinalIgnoreCase) == false
                && !stopped)
            {
                // Mid-action caption update: keep Acting, refresh description.
                _island.Begin(caption, _island.Verdict ?? RiskLevel.Safe, now);
            }
            else if (!string.IsNullOrWhiteSpace(caption) && _island.Mode != IslandMode.Acting)
            {
                // READY/STOPPED captions flash briefly, then shrink to idle.
                _island.Flash(caption, stopped ? RiskLevel.Block : RiskLevel.Safe,
                    ok: !stopped, code: stopped ? "stopped" : null,
                    durationMs: latencyMs ?? 0, nowMs: now);
            }
            if (latencyMs.HasValue && _island.Mode == IslandMode.Done)
            {
                // Keep the measured duration visible in the flash.
            }
            _dirty = true;
        }
        WakeUi();
    }

    /// <summary>Legacy: target-window glow retired with the fullscreen overlay.
    /// Kept as a no-op so every dispatcher call site stays valid.</summary>
    public void SetTargetWindow(RectInfo? bounds) { }

    /// <summary>Legacy: SoM badges retired. Nodes are deliberately NOT
    /// retained (cache UIA dibuang saat idle — the island holds no UIA
    /// cache; UiaEngine's own cache is invalidated by the dispatcher).</summary>
    public void SetSomNodes(List<UiNode> nodes) { }

    /// <summary>Legacy ghost cursor retired: the island shows the action in
    /// the pill instead of a fake cursor. No state retained (no trail).</summary>
    public void MoveGhostCursor(int x, int y, bool ripple = false, string? rippleColor = null) { }

    /// <summary>Legacy annotations retired: dropped, never stored.</summary>
    public void AddAnnotations(IEnumerable<OverlayItem> items) { }

    public void ClearAnnotations()
    {
        lock (_stateLock) { _dirty = true; }
        WakeUi();
    }

    /// <summary>Overlay PNG snapshot retired with the fullscreen overlay:
    /// there is no fullscreen frame to capture. Returns false honestly.</summary>
    public bool CaptureOverlaySnapshot(string outPath) => false;

    // ------------------------------------------------------------ island gestures

    public void ToggleIslandExpanded()
    {
        lock (_stateLock)
        {
            _islandExpanded = !_islandExpanded;
            _dirty = true;
        }
        WakeUi();
    }

    public bool IslandExpanded { get { lock (_stateLock) return _islandExpanded; } }

    /// <summary>Hook-fired Stop (physical only): kill-switch + island stopped.</summary>
    public void RequestStopFromIsland(string reason)
    {
        _policy.TriggerStop(reason);
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            _island.SetStopped(true);
            _island.Flash("Stopped", RiskLevel.Block, ok: false, code: "stopped", durationMs: 0, nowMs: now);
            _dirty = true;
        }
        WakeUi();
    }

    /// <summary>Hook/tray-fired Resume (physical only; agent resume is Blocked).</summary>
    public void RequestResumeFromIsland()
    {
        _policy.Resume();
        lock (_stateLock)
        {
            _island.SetStopped(false);
            _dirty = true;
        }
        WakeUi();
    }

    public void OnHotkeyKillSwitch()
    {
        RequestStopFromIsland("Stopped by Ctrl+Alt+F12");
    }

    /// <summary>Latest-first log snapshot for tests/diagnostics.</summary>
    public IReadOnlyList<IslandLogEntry> LogSnapshot() => _log.SnapshotNewestFirst();

    public bool IsStoppedIsland { get { lock (_stateLock) return _island.Stopped; } }

    // ------------------------------------------------------------ UI thread tick

    /// <summary>Wakes the UI thread AND renders one frame immediately.
    /// BUGFIX (panel never rendered in screenshots): WakeUi used to only
    /// set _dirty via BeginInvoke — when the island was idle the WinForms
    /// timer was STOPPED (TickAndRender stops it whenever nothing
    /// animates), so nothing ever called TickAndRender again and the
    /// confirmation frame was never painted. ShowConfirmation (and every
    /// other state change) now marshals a direct TickAndRender call on
    /// the UI thread, which also (re)starts the timer via
    /// SetTimerRunning because a confirm panel sets needsTimer. The
    /// countdown text needs periodic repaints, so the timer keeps
    /// running while a panel is up (16 ms tick; idle cost unchanged).</summary>
    private void WakeUi()
    {
        try
        {
            if (_form == null || _form.IsDisposed || !_form.IsHandleCreated || _disposed) return;
            if (_form.InvokeRequired)
                _form.BeginInvoke(() =>
                {
                    _dirty = true;
                    TickAndRender();
                });
            else
            {
                _dirty = true;
                TickAndRender();
            }
        }
        catch { }
    }

    /// <summary>Called by IslandForm's timer (UI thread) and once from WakeUi
    /// paths. Renders only when something changed or something animates;
    /// the timer is stopped whenever the island is fully idle so idle costs
    /// no periodic wakeups at all.</summary>
    internal void TickAndRender()
    {
        if (_disposed || _form == null || _form.IsDisposed) return;
        if (!_form.IsHandleCreated) return;

        long now = Environment.TickCount64;

        // Esc kill-switch only while acting (same rule as before).
        if (_policy.Policy.AllowKillSwitchEsc && _policy.IsActing)
        {
            if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE) & 0x8000) != 0)
            {
                RequestStopFromIsland("Stopped by user (Esc)");
                return;
            }
        }

        bool animating = _form.StepMorph(now);
        bool changed;
        ConfirmPanel? confirm;
        IslandDisplayState islandSnap;
        IslandRingBuffer logSnap;
        bool expanded;
        string gateLine;
        lock (_stateLock)
        {
            changed = _island.Tick(now); // Done -> Idle expiry counts as change
            _island.SetStopped(_policy.IsStopped);
            confirm = _confirmPanel;
            if (confirm != null)
            {
                _confirmTickMs = now;
                if (now >= confirm.ExpiresAtMs)
                {
                    _confirmPanel = null;
                    _confirmApproveRect = null;
                    _confirmRejectRect = null;
                    confirm = null;
                    _dirty = true; // ensure the expired panel is hidden on this tick
                }
            }
            expanded = _islandExpanded;
            gateLine = _islandGateLine;
            islandSnap = _island;
            logSnap = _log;
            if (changed) _dirty = true;
        }

        // Pill width follows the current text (measure on the UI thread).
        int wantedW = _form.MeasurePillWidth(islandSnap.PillText(now));
        if (wantedW != _form.PillWidth)
        {
            _form.SetPillWidth(wantedW);
            _form.SyncGeometry(animate: false);
            _dirty = true;
        }
        if (expanded != _form.Expanded)
        {
            _form.SetExpanded(expanded);
            _dirty = true;
        }

        bool needsTimer = animating
            || islandSnap.Mode == IslandMode.Acting
            || islandSnap.Mode == IslandMode.Done
            || confirm != null
            || _dirty;
        _form.SetTimerRunning(needsTimer);
        if (!_dirty && !animating && confirm == null
            && islandSnap.Mode == IslandMode.Idle)
        {
            return;
        }
        if (!_dirty && !animating && islandSnap.Mode == IslandMode.Done && confirm == null)
            return; // Done flash text is static (final ms)
        if (!_dirty && !animating && islandSnap.Mode == IslandMode.Acting && confirm == null)
        {
            // Acting needs the live elapsed counter each tick.
        }

        // Memory trim: while a confirmation panel is visible the 16 ms timer
        // stays running to notice the next countdown second / expiry, but the
        // panel bitmap only changes once per second (or when the Approve
        // lockout flips). Skip re-rendering the island and confirm layered
        // bitmaps on every tick when nothing visibly changed — previously
        // each 16 ms tick allocated a fresh ConfirmForm bitmap + GDI objects
        // and an island bitmap, inflating the gate-on working-set peak.
        bool confirmNeedsRender = false;
        long confirmSec = long.MinValue;
        bool confirmApproveReady = false;
        if (confirm != null)
        {
            confirmSec = ConfirmCountdown.RemainingSeconds(confirm.ExpiresAtMs, now);
            confirmApproveReady = now >= confirm.ApproveAtMs;
            confirmNeedsRender = _dirty
                || !ReferenceEquals(confirm, _confirmRenderedPanel)
                || confirmSec != _confirmRenderedSec
                || confirmApproveReady != _confirmRenderedApproveReady;
        }
        bool islandNeedsRender = _dirty || animating || islandSnap.Mode == IslandMode.Acting;
        bool confirmVisible = _confirmForm != null && !_confirmForm.IsDisposed && _confirmForm.Visible;
        if (!islandNeedsRender && !confirmNeedsRender && !(confirm == null && confirmVisible))
            return;

        _dirty = false;

        // Island frame.
        if (islandNeedsRender)
        {
            try
            {
                var screenRect = new RectInfo
                {
                    X = _form.Origin.X,
                    Y = _form.Origin.Y,
                    Width = _form.Width,
                    Height = _form.Height
                };
                var bmp = _form.RenderIslandBitmap(screenRect, islandSnap, logSnap,
                    _policy.IsStopped, gateLine, now);
                if (bmp != null) _form.PresentLayeredBitmap(bmp); // reused canvas: do NOT dispose
            }
            catch { }
        }

        // Confirmation frame (separate window), with fresh button rects.
        // Show BEFORE PresentLayeredBitmap: UpdateLayeredWindow on a
        // never-shown (invisible) layered window has no visible surface —
        // the panel stayed invisible in screenshots even when rendered.
        // Bounds are pinned to the panel rect (bottom-center) here, on the
        // UI thread, so Show() lands at the right place on every frame.
        if (confirm != null && _confirmForm != null && !_confirmForm.IsDisposed && confirmNeedsRender)
        {
            try
            {
                // ConfirmForm.Render returns its REUSED canvas (valid until
                // the next render/Dispose); do NOT dispose it here.
                var cbmp = _confirmForm.Render(confirm, now, out var approve, out var reject);
                if (!_confirmForm.Visible) _confirmForm.Show();
                _confirmForm.PresentLayeredBitmap(cbmp);
                _confirmRenderedPanel = confirm;
                _confirmRenderedSec = confirmSec;
                _confirmRenderedApproveReady = confirmApproveReady;
                lock (_stateLock)
                {
                    if (ReferenceEquals(_confirmPanel, confirm))
                    {
                        _confirmApproveRect = approve;
                        _confirmRejectRect = reject;
                    }
                }
            }
            catch { }
        }
        else if (confirm == null && _confirmForm != null && !_confirmForm.IsDisposed && _confirmForm.Visible)
        {
            try { _confirmForm.Hide(); } catch { }
            _confirmRenderedPanel = null;
            _confirmRenderedSec = long.MinValue;
        }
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
}
