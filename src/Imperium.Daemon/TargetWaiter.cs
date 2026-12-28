using System.Diagnostics;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Local wait-for-target and post-action verification for batched steps.
/// Polls fresh UIA snapshots of one window (25 ms between snapshots) so a
/// single model call can express "wait until X exists/enabled, click it,
/// then verify Y" without an LLM round-trip per step. The action itself is
/// never retried here: repeating an irreversible action (e.g. a click) could
/// submit something twice.
/// </summary>
internal sealed class TargetWaiter
{
    private const int PollIntervalMs = 25;
    internal const int SnapshotMaxNodes = 400;
    private const int MaxWaitMs = 15000;
    private const int DefaultExpectTimeoutMs = 2000;

    private readonly UiaEngine _uia;

    public TargetWaiter(UiaEngine uia) => _uia = uia;

    public enum WaitOutcome { Found, NotFound, Ambiguous }

    public static int ClampWaitTargetMs(int? value) => Math.Clamp(value ?? 0, 0, MaxWaitMs);

    public static int ClampExpectTimeoutMs(int? value) => Math.Clamp(value ?? DefaultExpectTimeoutMs, 0, MaxWaitMs);

    /// <summary>An expect needs at least one node criterion (gone alone matches everything);
    /// a window-title criterion (title_contains) alone is also valid.</summary>
    public static bool HasCriteria(ExpectSpec? expect) =>
        expect != null
        && (!string.IsNullOrEmpty(expect.Name)
            || !string.IsNullOrEmpty(expect.Role)
            || !string.IsNullOrEmpty(expect.AutomationId)
            || !string.IsNullOrEmpty(expect.ValueContains)
            || !string.IsNullOrWhiteSpace(expect.WindowTitleContains));

    /// <summary>Actionable for click/type/set_value: enabled with a non-empty rectangle.</summary>
    public static bool IsActionable(UiNode node) =>
        node.Enabled && node.Bounds.Width > 0 && node.Bounds.Height > 0;

    /// <summary>
    /// Pure matching over a node list (unit-testable without UI):
    /// automation_id and role exact ignoring case, value_contains substring
    /// ignoring case, name exact ignoring case first with substring fallback.
    /// All supplied criteria must match the SAME node.
    /// </summary>
    public static List<UiNode> FindMatches(
        IReadOnlyList<UiNode> nodes,
        string? name,
        string? role,
        string? automationId,
        string? valueContains,
        bool exactNameOnly = false)
    {
        bool CriteriaMatch(UiNode n) =>
            (string.IsNullOrEmpty(automationId) || n.AutomationId.Equals(automationId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(role) || n.Role.Equals(role, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(valueContains) || n.Value.Contains(valueContains, StringComparison.OrdinalIgnoreCase));

        var result = new List<UiNode>();
        if (!string.IsNullOrEmpty(name))
        {
            foreach (var n in nodes)
            {
                if (CriteriaMatch(n) && n.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    result.Add(n);
            }
            if (result.Count > 0 || exactNameOnly)
                return result;
            foreach (var n in nodes)
            {
                if (CriteriaMatch(n) && n.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                    result.Add(n);
            }
            return result;
        }

        foreach (var n in nodes)
        {
            if (CriteriaMatch(n))
                result.Add(n);
        }
        return result;
    }

    /// <summary>Pure expect evaluation over one snapshot's nodes.</summary>
    public static bool ExpectSatisfied(IReadOnlyList<UiNode> nodes, ExpectSpec expect)
    {
        var matches = FindMatches(nodes, expect.Name, expect.Role, expect.AutomationId, expect.ValueContains);
        return expect.Gone == true ? matches.Count == 0 : matches.Count > 0;
    }

    /// <summary>
    /// Polls fresh snapshots until exactly one actionable node matches the
    /// criteria, the timeout elapses, or more than one exact target matches
    /// (ambiguous: the caller must not act). Returns the cache entry bound to
    /// the matched node so the caller acts on that same element without a
    /// second, looser lookup. Throws OperationCanceledException promptly when
    /// the token is cancelled (kill-switch).
    /// </summary>
    public (WaitOutcome Outcome, UiaEngine.CachedEntry? Entry) WaitForTarget(
        long hwnd,
        string? name,
        string? role,
        string? automationId,
        int timeoutMs,
        CancellationToken ct)
    {
        int clamped = Math.Clamp(timeoutMs, 0, MaxWaitMs);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (cache, _, _) = _uia.Snapshot(hwnd, maxNodes: SnapshotMaxNodes, maxDepth: 24, timeoutMs: 2000, forceRefresh: true);
            var actionable = new List<UiNode>();
            foreach (var n in cache.Nodes)
            {
                if (IsActionable(n))
                    actionable.Add(n);
            }
            // Exact names only: while "Save" has not appeared yet, a substring
            // match would click "Save As" instead.
            var matches = FindMatches(actionable, name, role, automationId, valueContains: null, exactNameOnly: true);
            if (matches.Count == 1)
            {
                if (cache.ById.TryGetValue(matches[0].Id, out var entry))
                    return (WaitOutcome.Found, entry);
            }
            else if (matches.Count > 1)
            {
                return (WaitOutcome.Ambiguous, null);
            }
            if (sw.ElapsedMilliseconds >= clamped)
                return (WaitOutcome.NotFound, null);
            Thread.Sleep(PollIntervalMs);
        }
    }

    /// <summary>Absence cannot be proven from an empty (failed) or truncated snapshot.
    /// Presence can: a node that was seen is there.</summary>
    public static bool IsConclusive(IReadOnlyList<UiNode> nodes, ExpectSpec expect) =>
        TargetWaiterRules.IsConclusive(nodes.Count > 0 && nodes.Count < SnapshotMaxNodes, expect);

    /// <summary>QC-E (Round 3): authoritative absence proof. The snapshot must
    /// report <see cref="UiaEngine.WindowCache.Complete"/> — traversal finished
    /// below the node cap, depth cap, child cap and timeout. A short node list
    /// from a timed-out/truncated scan is NOT proof of absence.</summary>
    public static bool IsConclusive(bool scanComplete, ExpectSpec expect) =>
        TargetWaiterRules.IsConclusive(scanComplete, expect);

    /// <summary>One check before acting, so callers can tell "became true" from "was already true".</summary>
    public bool IsAlreadyMet(long hwnd, ExpectSpec expect)
    {
        if (FastWaitPolicy.HasTitleCriteria(expect))
        {
            bool titleOk = FastWaitPolicy.TitleSatisfied(WindowManager.GetWindowTitle(hwnd), expect);
            if (!titleOk) return false;
            if (!FastWaitPolicy.HasNodeCriteria(expect)) return true;
        }
        var (cache, _, _) = _uia.Snapshot(hwnd, maxNodes: SnapshotMaxNodes, maxDepth: 24, timeoutMs: 2000, forceRefresh: true);
        return IsConclusive(cache.Complete, expect) && ExpectSatisfied(cache.Nodes, expect);
    }

    /// <summary>Wide variant of <see cref="IsAlreadyMet"/> for the standalone
    /// expect step: presence of ANY node (not just the first 400) counts, and
    /// a gone-condition is conclusive only on a non-truncated wide snapshot.
    /// Kept separate so the action-expect paths keep their exact legacy
    /// 400-node semantics.</summary>
    public static bool IsConclusivePrefixCheck(UiaEngine uia, long hwnd, ExpectSpec expect)
    {
        var (cache, _, _) = uia.Snapshot(hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
        return IsConclusive(cache.Complete, expect);
    }

    /// <summary>Wide polling variant for wait_for/expect steps: polls fresh
    /// WIDE snapshots (3000 nodes) so late-tree nodes (Gmail compose at
    /// ~250+, the Message-sent toast) are actually visible. Legacy
    /// WaitForExpect keeps its 400-node cap for action expects; batch
    /// wait_for needs the wide one or compose/toast conditions time out
    /// even though the nodes exist. Presence is conclusive on any snapshot
    /// empty or not; gone needs a non-empty, non-truncated snapshot.</summary>
    public bool WaitForExpectWide(long hwnd, ExpectSpec expect, int timeoutMs, CancellationToken ct)
    {
        int clamped = Math.Clamp(timeoutMs, 0, MaxWaitMs);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Title predicate is checked from the OS window title first:
            // title-only waits never scan UIA at all.
            if (FastWaitPolicy.HasTitleCriteria(expect)
                && !FastWaitPolicy.TitleSatisfied(WindowManager.GetWindowTitle(hwnd), expect))
            {
                if (sw.ElapsedMilliseconds >= clamped) return false;
                Thread.Sleep(PollIntervalMs);
                continue;
            }
            if (FastWaitPolicy.HasTitleCriteria(expect) && !FastWaitPolicy.HasNodeCriteria(expect))
                return true;
            var (cache, _, _) = _uia.Snapshot(hwnd, maxNodes: 3000, maxDepth: 24, timeoutMs: 2500, forceRefresh: true);
            if (expect.Gone == true && !NativeMethods.IsWindow(new nint(hwnd)))
                return true;
            if (IsConclusive(cache.Complete, expect) && ExpectSatisfied(cache.Nodes, expect))
                return true;
            if (sw.ElapsedMilliseconds >= clamped)
                return false;
            Thread.Sleep(PollIntervalMs);
        }
    }

    /// <summary>
    /// Polls fresh snapshots until the expect condition holds or its timeout
    /// (default 2000 ms, clamped 0..15000) elapses. Throws
    /// OperationCanceledException promptly when the token is cancelled.
    /// </summary>
    public bool WaitForExpect(long hwnd, ExpectSpec expect, CancellationToken ct)
    {
        if (FastWaitPolicy.HasTitleCriteria(expect) && !FastWaitPolicy.HasNodeCriteria(expect))
            return WaitForExpectWide(hwnd, expect, ClampExpectTimeoutMs(expect.TimeoutMs), ct);
        int timeoutMs = ClampExpectTimeoutMs(expect.TimeoutMs);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (FastWaitPolicy.HasTitleCriteria(expect)
                && !FastWaitPolicy.TitleSatisfied(WindowManager.GetWindowTitle(hwnd), expect))
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(PollIntervalMs);
                continue;
            }
            var (cache, _, _) = _uia.Snapshot(hwnd, maxNodes: SnapshotMaxNodes, maxDepth: 24, timeoutMs: 2000, forceRefresh: true);
            if (expect.Gone == true && !NativeMethods.IsWindow(new nint(hwnd)))
                return true;
            if (IsConclusive(cache.Complete, expect) && ExpectSatisfied(cache.Nodes, expect))
                return true;
            if (sw.ElapsedMilliseconds >= timeoutMs)
                return false;
            Thread.Sleep(PollIntervalMs);
        }
    }
}
