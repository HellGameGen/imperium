using System.Diagnostics;
using System.Windows.Automation;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Fast-sequence runner helpers (Round 4, design-corrected):
///  - Compiled selectors (window, role, name, AutomationId, ancestor) are
///    compiled ONCE per batch and resolved FRESH right before each dispatch;
///    nothing is pre-bound across steps.
///  - Waits are state predicates (window-title predicate from GetWindowText
///    and/or a fresh scoped CacheRequest scan) woken by a UIA event registered
///    BEFORE the triggering action, with a ~50 ms poll fallback and timeout;
///    the UIA event only wakes the check, it is never trusted as proof.
///  - Canvas drags verify foreground + window rect + DPI and changed pixels
///    at checkpoints (no UIA signal exists on a drawing surface).
///  - Per-step spans are recorded for resolve, dispatch (input), settle
///    (verification), gate and total; spawn and LLM spans come from the CLI.
/// </summary>
internal sealed class FastSequenceRunner
{
    public const int DefaultPollMs = 50;
    public const int MinPollMs = 10;
    public const int MaxPollMs = 500;

    private readonly UiaEngine _uia;
    private readonly FastCapture _capture;

    public FastSequenceRunner(UiaEngine uia, FastCapture capture)
    {
        _uia = uia;
        _capture = capture;
    }

    /// <summary>UIA event wake gate, subscribed BEFORE the triggering action.
    /// Events only Set() the wake signal; the waiter re-evaluates the state
    /// predicate itself (title read / fresh scan), so a lost or spurious event
    /// can never confirm anything. Dispose unsubscribes.</summary>
    internal sealed class UiaWake : IDisposable
    {
        private readonly ManualResetEventSlim _wake = new(false);
        private readonly List<(AutomationElement? Element, AutomationEventHandler Handler, AutomationEvent Event)> _subs = new();
        private int _eventCount;

        public int EventCount => Volatile.Read(ref _eventCount);

        private void Subscribe(AutomationElement? element, AutomationEvent ev)
        {
            if (element == null) return;
            AutomationEventHandler handler = (_, _) =>
            {
                Interlocked.Increment(ref _eventCount);
                try { _wake.Set(); } catch { }
            };
            try
            {
                Automation.AddAutomationEventHandler(ev, element, TreeScope.Subtree, handler);
                _subs.Add((element, handler, ev));
            }
            catch { /* event source unavailable: poll fallback still works */ }
        }

        public static UiaWake SubscribeWindow(long hwnd)
        {
            var w = new UiaWake();
            try
            {
                var el = AutomationElement.FromHandle(new nint(hwnd));
                if (el != null)
                {
                    w.Subscribe(el, AutomationElement.AutomationFocusChangedEvent);
                    w.Subscribe(el, AutomationElement.StructureChangedEvent);
                    w.Subscribe(el, InvokePattern.InvokedEvent);
                    w.Subscribe(el, SelectionItemPattern.ElementSelectedEvent);
                }
            }
            catch { }
            return w;
        }

        public void Reset()
        {
            try { _wake.Reset(); } catch { }
        }

        public void Wait(int ms)
        {
            if (ms <= 0) return;
            try { _wake.Wait(ms); } catch { Thread.Sleep(ms); }
        }

        public void Dispose()
        {
            foreach (var (el, handler, ev) in _subs)
            {
                try { Automation.RemoveAutomationEventHandler(ev, el!, handler); } catch { }
            }
            _subs.Clear();
            try { _wake.Dispose(); } catch { }
        }
    }

    /// <summary>Resolve a compiled selector fresh on one scoped CacheRequest
    /// snapshot. Returns the unique actionable node + the fresh frame token
    /// (used immediately for the dispatch), or a fail-closed refusal.</summary>
    public (FastSelectorMatch Match, string? FrameToken, bool Scoped, double ResolveMs) ResolveFresh(
        long hwnd, CompiledSelector selector, int maxNodes = 3000, int maxDepth = 24, int timeoutMs = 2500)
    {
        var sw = Stopwatch.StartNew();
        var (cache, scoped) = _uia.SnapshotScoped(hwnd, selector.ScopeRole, selector.ScopeName, selector.ScopeAutomationId,
            maxNodes, maxDepth, timeoutMs);
        var match = FastSelectorPolicy.FindUnique(cache.Nodes, selector);
        sw.Stop();
        return (match, cache.FrameToken, scoped, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
    }

    /// <summary>State-predicate wait: evaluates the predicate now, then waits
    /// for a UIA wake OR the poll interval, re-evaluates, until satisfied or
    /// the timeout elapses. Title predicate reads GetWindowText only (cheap);
    /// node predicate performs a fresh scoped scan. Returns the last fresh
    /// snapshot (possibly a satisfied one) and timing.</summary>
    public (bool Ok, UiaEngine.WindowCache? Cache, bool Scoped, int Polls, int Events, double ElapsedMs) WaitForPredicate(
        long hwnd, ExpectSpec cond, UiaWake? wake, int timeoutMs, int pollMs, int maxNodes = 3000)
    {
        var sw = Stopwatch.StartNew();
        int polls = 0;
        bool titleOnly = FastWaitPolicy.HasTitleCriteria(cond) && !FastWaitPolicy.HasNodeCriteria(cond);
        UiaEngine.WindowCache? last = null;
        bool lastScoped = false;
        while (true)
        {
            polls++;
            bool ok;
            bool titleOk = FastWaitPolicy.HasTitleCriteria(cond)
                ? FastWaitPolicy.TitleSatisfied(WindowManager.GetWindowTitle(hwnd), cond)
                : true;
            if (titleOnly)
            {
                ok = titleOk;
            }
            else
            {
                var (cache, scoped) = _uia.SnapshotScoped(hwnd, cond.ScopeRole, cond.ScopeName, cond.ScopeAutomationId, maxNodes, 24, 2500);
                last = cache;
                lastScoped = scoped;
                bool goneConclusive = cond.Gone != true || cache.Complete;
                ok = titleOk && goneConclusive && TargetWaiter.ExpectSatisfied(cache.Nodes, cond);
            }
            if (ok)
                return (true, last, lastScoped, polls, wake?.EventCount ?? 0, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
            if (sw.ElapsedMilliseconds >= timeoutMs)
                return (false, last, lastScoped, polls, wake?.EventCount ?? 0, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
            wake?.Reset();
            // Re-check after registering the wake signal reset to avoid a
            // lost-event race: evaluate once more before sleeping.
            int waitMs = Math.Max(MinPollMs, Math.Min(MaxPollMs, pollMs));
            if (wake != null) wake.Wait(waitMs); else Thread.Sleep(waitMs);
        }
    }
}
