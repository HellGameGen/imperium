namespace Imperium.Core;

/// <summary>
/// Pure absence-proof rule for TargetWaiter (QC-E Round 3): a "gone"
/// expectation may only be concluded from a COMPLETE scan (traversal finished
/// below node cap, depth cap, child cap and timeout). A short node list from
/// a timed-out or truncated scan is not proof that the element is absent.
/// Presence is always conclusive: a node that was seen is there.
/// </summary>
public static class TargetWaiterRules
{
    public static bool IsConclusive(bool scanComplete, ExpectSpec? expect) =>
        expect?.Gone != true || scanComplete;
}
