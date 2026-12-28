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
        private int _disposed;

        public int EventCount => Volatile.Read(ref _eventCount);
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Start a new batch on this cached wake: clear a stale
        /// signal and restart the per-batch event counter. Called only while
        /// the dispatcher action lock is held (one batch at a time).</summary>
        public void ResetForBatch()
        {
            Interlocked.Exchange(ref _eventCount, 0);
            Reset();
        }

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
                    // NOTE: AutomationFocusChangedEvent is a GLOBAL event and
                    // registering/removing it on a Chromium window can block
                    // for seconds; without it tab/selection/invoke events plus
                    // the 50 ms poll fallback cover every wait predicate. One
                    // wake subscription is created per batch window and kept
                    // until the batch ends (see CommandDispatcher.FastSequence):
                    // UIA handler churn per step was a multi-second stall.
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
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var (el, handler, ev) in _subs)
            {
                try { Automation.RemoveAutomationEventHandler(ev, el!, handler); } catch { }
            }
            _subs.Clear();
            try { _wake.Dispose(); } catch { }
        }

        /// <summary>Test seam: number of live UIA event handler registrations
        /// for this wake gate (0 after Dispose).</summary>
        internal int SubscriptionCount => _subs.Count;
    }

    // Process-wide wake cache, bounded to WakeCacheLimit windows. Registering
    // and especially REMOVING UIA handlers on a Chromium window can block for
    // seconds (observed ~4 s on handler removal after a tab click), so a wake
    // is created once per window, kept across batches (handlers only Set() a
    // signal; predicates are always re-read) and evicted off-thread when the
    // cache is full. The batch path never waits for Add/RemoveAutomationEventHandler.
    private static readonly object WakeCacheLock = new();
    private static readonly List<(long Hwnd, UiaWake Wake)> WakeCache = new();
    public const int WakeCacheLimit = 8;

    public static (UiaWake Wake, bool Created, double SetupMs) GetCachedWake(long hwnd)
    {
        lock (WakeCacheLock)
        {
            for (int i = 0; i < WakeCache.Count; i++)
            {
                if (WakeCache[i].Hwnd == hwnd && !WakeCache[i].Wake.IsDisposed)
                    return (WakeCache[i].Wake, false, 0);
            }
            var sw = Stopwatch.StartNew();
            var w = UiaWake.SubscribeWindow(hwnd);
            sw.Stop();
            WakeCache.Add((hwnd, w));
            if (WakeCache.Count > WakeCacheLimit)
            {
                var victim = WakeCache[0];
                WakeCache.RemoveAt(0);
                _ = Task.Run(() => { try { victim.Wake.Dispose(); } catch { } });
            }
            return (w, true, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
        }
    }

    /// <summary>After a fast batch, if the process working set has climbed
    /// over the daemon's 100 MiB budget, compact the managed heap now that
    /// every per-step frame token/wait snapshot is released. UIA COM wrappers
    /// and cached tree nodes are finalizable; without a collection their
    /// memory stays resident across batches. No-op (a cheap WorkingSet read)
    /// while under budget, so the fast path does not pay for this.</summary>
    public static void TrimHeapIfOverBudget()
    {
        try
        {
            long ws = Environment.WorkingSet;
            if (ws <= 100L * 1024 * 1024) return;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch { }
    }

    /// <summary>Test seam: number of cached wake subscriptions.</summary>
    internal static int CachedWakeCount { get { lock (WakeCacheLock) return WakeCache.Count; } }

    /// <summary>Resolve a compiled selector fresh on one scoped CacheRequest
    /// snapshot. Returns the unique actionable node + the fresh frame token
    /// (used immediately for the dispatch), or a fail-closed refusal.</summary>
    public (FastSelectorMatch Match, string? FrameToken, bool Scoped, double ResolveMs) ResolveFresh(
        long hwnd, CompiledSelector selector, int maxNodes = 3000, int maxDepth = 24, int timeoutMs = 2500)
    {
        var sw = Stopwatch.StartNew();
        // retainToken:true - this is the ONE fresh snapshot whose token the
        // dispatch immediately uses (Resolve(id, token)); it must stay
        // addressable until then, and it is what the bounded frame cache keeps.
        var (cache, scoped) = _uia.SnapshotScoped(hwnd, selector.ScopeRole, selector.ScopeName, selector.ScopeAutomationId,
            maxNodes, maxDepth, timeoutMs, retainToken: true);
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
                var (cache, scoped) = _uia.SnapshotScoped(hwnd, cond.ScopeRole, cond.ScopeName, cond.ScopeAutomationId,
                    maxNodes, 24, 2500, retainToken: false);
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
