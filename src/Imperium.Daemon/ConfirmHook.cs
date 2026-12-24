using System.Runtime.InteropServices;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>Pure hit-testing for the confirmation buttons (screen pixels,
/// [X, X+Width) x [Y, Y+Height)).</summary>
internal static class ConfirmHitTest
{
    public static bool Contains(RectInfo? rect, int x, int y) =>
        rect != null && x >= rect.X && x < rect.X + rect.Width
                     && y >= rect.Y && y < rect.Y + rect.Height;
}

/// <summary>Physical gestures resolved from the mouse hook.</summary>
internal enum HookGesture { None, Approve, Reject, IslandToggle, IslandStop, IslandResume }

/// <summary>
/// Low-level mouse hook (WH_MOUSE_LL, daemon UI thread) — the ONLY approve
/// path, and the island control path:
/// - Approve/Reject: non-injected LBUTTONDOWN inside the button rect followed
///   by non-injected LBUTTONUP inside the same rect (core store then enforces
///   the 1 s delay + 30 s expiry). Press and release are SWALLOWED so the
///   click never falls through to the application underneath.
/// - Island Ctrl+click: physical Ctrl+LButton down (Ctrl detected live via
///   GetAsyncKeyState) inside the island pill/panel toggles the expanded log
///   panel; down+up inside are swallowed like the confirmation buttons.
/// - Island Stop/Resume (expanded panel only): plain physical clicks on the
///   Stop/Resume rects, same swallow discipline. Deliberately NOT
///   confirmation: Stop/Resume live here, while Approve stays on the
///   separate confirmation panel (spec: approve pending panel terpisah).
/// Injected events (LLMHF_INJECTED: agent SendInput) are ignored for every
/// gesture — they can neither approve, toggle, stop, nor resume. All other
/// events pass through via CallNextHookEx.
/// </summary>
internal sealed class ConfirmHook : IDisposable
{
    private readonly object _gate = new();
    private nint _hook = nint.Zero;
    private NativeMethods.LowLevelMouseProc? _proc;
    private Func<(RectInfo? Approve, RectInfo? Reject)>? _buttons;
    private Func<IslandHitAreas?>? _islandAreas;
    private Action<int, int>? _onApprove;
    private Action<int, int>? _onReject;
    private Action? _onIslandToggle;
    private Action? _onIslandStop;
    private Action? _onIslandResume;
    private (RectInfo Rect, bool IsApprove)? _down;
    private IslandGesture _islandDown = IslandGesture.None;

    public bool Installed { get { lock (_gate) return _hook != nint.Zero; } }

    public bool Install(
        Func<(RectInfo? Approve, RectInfo? Reject)> buttons,
        Action<int, int> onApprove,
        Action<int, int> onReject,
        Func<IslandHitAreas?>? islandAreas = null,
        Action? onIslandToggle = null,
        Action? onIslandStop = null,
        Action? onIslandResume = null)
    {
        lock (_gate)
        {
            if (_hook != nint.Zero) return true;
            _buttons = buttons;
            _islandAreas = islandAreas;
            _onApprove = onApprove;
            _onReject = onReject;
            _onIslandToggle = onIslandToggle;
            _onIslandStop = onIslandStop;
            _onIslandResume = onIslandResume;
            _proc = HookCallback;
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _proc,
                NativeMethods.GetModuleHandle(null), 0);
            if (_hook == nint.Zero)
            {
                _proc = null;
                _buttons = null;
                _islandAreas = null;
                _onApprove = null;
                _onReject = null;
                _onIslandToggle = null;
                _onIslandStop = null;
                _onIslandResume = null;
                return false;
            }
            return true;
        }
    }

    public void Uninstall()
    {
        nint hook;
        lock (_gate)
        {
            hook = _hook;
            _hook = nint.Zero;
            _proc = null;
            _buttons = null;
            _islandAreas = null;
            _onApprove = null;
            _onReject = null;
            _onIslandToggle = null;
            _onIslandStop = null;
            _onIslandResume = null;
            _down = null;
            _islandDown = IslandGesture.None;
        }
        if (hook != nint.Zero)
        {
            try { NativeMethods.UnhookWindowsHookEx(hook); } catch { }
        }
    }

    public void Dispose() => Uninstall();

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != nint.Zero)
            {
                uint msg = unchecked((uint)wParam.ToInt64());
                var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                bool injected = (data.flags & NativeMethods.LLMHF_INJECTED) != 0;
                // Live Ctrl state (both keys): injected events are already
                // excluded by the decider, so an agent-faked Ctrl can never
                // toggle — SendInput events carry LLMHF_INJECTED.
                bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LCONTROL) & 0x8000) != 0
                         || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RCONTROL) & 0x8000) != 0;
                bool swallow = HandleEvent(msg, data.pt.X, data.pt.Y, injected, ctrl);
                // WH_MOUSE_LL: non-zero return swallows the event — a
                // physical Approve/Reject/island gesture never reaches the
                // application underneath the click-through window.
                if (swallow) return 1;
            }
        }
        catch { }
        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    // Returns true when the event was swallowed (a physical approve/reject
    // or island gesture: the click must NOT fall through to the app under
    // the click-through window). Injected (agent SendInput) events are never
    // swallowed and never fire a gesture.
    internal bool HandleEvent(uint msg, int x, int y, bool injected, bool ctrlDown = false)
    {
        Action<int, int>? fireApproveReject = null;
        Action? fireIsland = null;
        bool swallow = false;
        lock (_gate)
        {
            if (_buttons == null) return false;
            var (approveRect, rejectRect) = _buttons();
            (RectInfo Rect, bool IsApprove)? hit = null;
            if (approveRect != null && ConfirmHitTest.Contains(approveRect, x, y))
                hit = (approveRect, true);
            else if (rejectRect != null && ConfirmHitTest.Contains(rejectRect, x, y))
                hit = (rejectRect, false);

            if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                var areas = SafeIslandAreas();
                if (!injected && hit.HasValue)
                {
                    _down = hit;
                    _islandDown = IslandGesture.None;
                    swallow = true;
                }
                else if (!injected && areas != null)
                {
                    var (sw, _f, zone) = IslandHit.Decide(
                        isDown: true, isUp: false, isMove: false, isCancel: false,
                        x, y, injected, ctrlDown, areas, IslandGesture.None);
                    _islandDown = zone;
                    swallow = sw;
                }
                else
                {
                    _down = null;
                    _islandDown = IslandGesture.None;
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                var down = _down;
                _down = null;
                if (!injected && down != null)
                {
                    // Confirmation buttons keep their own rects (panel is
                    // separate from the island and never overlaps it).
                    if (hit != null && hit.Value.IsApprove == down.Value.IsApprove)
                    {
                        fireApproveReject = hit.Value.IsApprove ? _onApprove : _onReject;
                        swallow = true; // completing release is consumed too
                    }
                }
                var areas = SafeIslandAreas();
                if (!injected && _islandDown != IslandGesture.None && _down == null)
                {
                    if (areas != null)
                    {
                        var (sw, fire, _) = IslandHit.Decide(
                            isDown: false, isUp: true, isMove: false, isCancel: false,
                            x, y, injected, ctrlDown, areas, _islandDown);
                        _islandDown = IslandGesture.None;
                        if (fire != IslandGesture.None)
                        {
                            fireIsland = MapIsland(fire);
                            swallow = sw;
                        }
                        else if (sw) swallow = true;
                    }
                    else
                    {
                        _islandDown = IslandGesture.None;
                    }
                }
            }
            else if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                if (_down.HasValue && hit == null) _down = null;
                var areas = SafeIslandAreas();
                if (_islandDown != IslandGesture.None && areas != null)
                {
                    var (_, _, zone) = IslandHit.Decide(
                        isDown: false, isUp: false, isMove: true, isCancel: false,
                        x, y, injected, ctrlDown, areas, _islandDown);
                    _islandDown = zone;
                }
            }
            else if (msg == NativeMethods.WM_RBUTTONDOWN || msg == NativeMethods.WM_RBUTTONUP)
            {
                _down = null;
                _islandDown = IslandGesture.None;
            }
        }
        // Outside the gate: callbacks re-enter store/dispatcher.
        fireApproveReject?.Invoke(x, y);
        fireIsland?.Invoke();
        return swallow;
    }

    private IslandHitAreas? SafeIslandAreas()
    {
        try { return _islandAreas?.Invoke(); } catch { return null; }
    }

    private Action? MapIsland(IslandGesture g) => g switch
    {
        IslandGesture.Toggle => _onIslandToggle,
        IslandGesture.Stop => _onIslandStop,
        IslandGesture.Resume => _onIslandResume,
        _ => null,
    };
}
