namespace Imperium.Core;

/// <summary>
/// Pure retention policy for recent UIA snapshot frames (frame tokens).
/// Snapshots are heavy: a cached frame holds UiNode data plus cached UIA COM
/// elements for every node, and the old "up to 24 frames for 45 s" policy kept
/// tens of MiB alive across repeated snapshot → click cycles. This policy keeps
/// the newest frame always, plus older frames (oldest-first input) within both
/// a frame-count and a total-node budget, for at most the 45 s token TTL.
/// </summary>
public static class FrameCachePolicy
{
    public const int MaxRetainedFrames = 4;
    public const int MaxRetainedNodes = 1200;
    public static readonly TimeSpan TokenTtl = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Returns how many entries from the START (oldest) of
    /// <paramref name="oldestFirst"/> must be evicted. Entries are
    /// (CreatedUtc, NodeCount). The newest entry is always retained; older
    /// entries are retained while unexpired and while frame-count and
    /// node-count budgets allow. Expired entries are always evicted.
    /// </summary>
    public static int CountEvictions(IReadOnlyList<(DateTime CreatedUtc, int NodeCount)> oldestFirst, DateTime nowUtc)
    {
        int n = oldestFirst.Count;
        if (n == 0) return 0;
        int kept = 0;
        int nodes = 0;
        int firstKept = n; // index of oldest kept entry
        for (int i = n - 1; i >= 0; i--)
        {
            var e = oldestFirst[i];
            bool newest = i == n - 1;
            bool expired = nowUtc - e.CreatedUtc > TokenTtl;
            if (!newest)
            {
                if (expired) break; // older entries are at least as old
                if (kept >= MaxRetainedFrames) break;
                if (nodes + Math.Max(0, e.NodeCount) > MaxRetainedNodes) break;
            }
            kept++;
            nodes += Math.Max(0, e.NodeCount);
            firstKept = i;
        }
        return firstKept;
    }
}
