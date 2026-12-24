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

/// <summary>
/// Low-level mouse hook (WH_MOUSE_LL, daemon UI thread) — the ONLY approve
/// path. Physical Approve = non-injected LBUTTONDOWN inside the Approve rect
/// followed by non-injected LBUTTONUP inside the same rect (core store then
/// enforces the 1 s delay + 30 s expiry). Injected events (LLMHF_INJECTED:
/// agent SendInput) are ignored, so UIA Invoke / synthetic clicks can never
/// approve. Reject uses the same down+up inside the Reject rect. Keyboard
/// never approves. A press that starts a physical approve/reject gesture
/// inside a button rect is SWALLOWED (hook returns 1): the click never
/// falls through to the application underneath the click-through overlay.
/// All other events pass through via CallNextHookEx.
/// </summary>
internal sealed class ConfirmHook : IDisposable
{
    private readonly object _gate = new();
    private nint _hook = nint.Zero;
    private NativeMethods.LowLevelMouseProc? _proc;
    private Func<(RectInfo? Approve, RectInfo? Reject)>? _buttons;
    private Action<int, int>? _onApprove;
    private Action<int, int>? _onReject;
    private (RectInfo Rect, bool IsApprove)? _down;

    public bool Installed { get { lock (_gate) return _hook != nint.Zero; } }

    public bool Install(
        Func<(RectInfo? Approve, RectInfo? Reject)> buttons,
        Action<int, int> onApprove,
        Action<int, int> onReject)
    {
        lock (_gate)
        {
            if (_hook != nint.Zero) return true;
            _buttons = buttons;
            _onApprove = onApprove;
            _onReject = onReject;
            _proc = HookCallback;
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL, _proc,
                NativeMethods.GetModuleHandle(null), 0);
            if (_hook == nint.Zero)
            {
                _proc = null;
                _buttons = null;
                _onApprove = null;
                _onReject = null;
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
            _onApprove = null;
            _onReject = null;
            _down = null;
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
                bool swallow = HandleEvent(msg, data.pt.X, data.pt.Y, injected);
                // WH_MOUSE_LL: non-zero return swallows the event — a
                // physical Approve/Reject click never reaches the app
                // underneath the click-through overlay.
                if (swallow) return 1;
            }
        }
        catch { }
        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    // Returns true when the event was swallowed (a physical approve/reject
    // gesture: the click must NOT fall through to the app under the
    // click-through overlay). Injected (agent SendInput) events are never
    // swallowed and never approve.
    internal bool HandleEvent(uint msg, int x, int y, bool injected)
    {
        Action<int, int>? fire = null;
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
                _down = !injected && hit.HasValue ? hit : null;
                // Swallow the press that starts a physical approve/reject
                // gesture: returning 1 from a WH_MOUSE_LL hook keeps the
                // click from reaching the application underneath the
                // (click-through) overlay.
                swallow = !injected && hit.HasValue;
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                var down = _down;
                _down = null;
                if (!injected && down != null && hit != null && hit.Value.IsApprove == down.Value.IsApprove)
                {
                    fire = hit.Value.IsApprove ? _onApprove : _onReject;
                    swallow = true; // completing release is consumed too
                }
            }
            else if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                if (_down.HasValue && hit == null) _down = null;
            }
            else if (msg == NativeMethods.WM_RBUTTONDOWN || msg == NativeMethods.WM_RBUTTONUP)
            {
                _down = null;
            }
        }
        // Outside the gate: callbacks re-enter store/dispatcher.
        fire?.Invoke(x, y);
        return swallow;
    }
}
