namespace Imperium.Core;

/// <summary>
/// Pure evidence rules for the in-daemon attach_file composite (QC-E Round 3).
/// The old composite accepted ANY window whose title contained "wants to
/// open" that happened to exist while it polled — including a picker that was
/// already open before the Attach click, or an unrelated process's dialog —
/// and then accepted ANY "Attachment: &lt;leaf&gt;" node as proof, without
/// binding it to the compose window and to a chip that appeared AFTER Open.
/// </summary>
public static class AttachEvidence
{
    /// <summary>
    /// The picker selected after the Attach click must be NEW (its hwnd was
    /// not in <paramref name="beforeHwnds"/>), must have appeared after the
    /// click (<paramref name="openedAfterClickMs"/> &gt;= 0), and — when the
    /// attached window's process name is known — must belong to the same
    /// process (the file picker is opened by the compose window's browser /
    /// app process, or by a shell host for some browsers). An unrelated
    /// process or unknown hwnd fails closed.
    /// </summary>
    public static bool IsFreshOwnerBoundPicker(
        long pickerHwnd,
        IReadOnlySet<long> beforeHwnds,
        long openedAfterClickMs,
        string? pickerProcess,
        string? ownerProcess,
        bool allowShellHost)
    {
        if (pickerHwnd == 0) return false;
        if (beforeHwnds.Contains(pickerHwnd)) return false; // already open before the click
        if (openedAfterClickMs < 0) return false;            // appeared before the click
        if (!string.IsNullOrWhiteSpace(ownerProcess))
        {
            if (string.IsNullOrWhiteSpace(pickerProcess)) return false; // unbound owner: fail closed
            bool sameProc = string.Equals(ownerProcess, pickerProcess, StringComparison.OrdinalIgnoreCase);
            if (!sameProc && !(allowShellHost && IsShellHost(pickerProcess))) return false;
        }
        return true;
    }

    /// <summary>Windows shell/common file-dialog hosts: a browser may delegate
    /// the Open dialog to these processes.</summary>
    public static bool IsShellHost(string? process)
    {
        if (string.IsNullOrWhiteSpace(process)) return false;
        return process.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            || process.Equals("OpenWith", StringComparison.OrdinalIgnoreCase)
            || process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ChipsMatchLeaf(UiNode n, string leaf)
    {
        if (n == null || !n.Enabled || n.Offscreen) return false;
        var name = (n.Name ?? string.Empty).Trim();
        const string prefix = "Attachment: ";
        if (!name.StartsWith(prefix + leaf, StringComparison.OrdinalIgnoreCase)) return false;
        // Exact leaf token boundary: end of string, whitespace, comma,
        // closing paren, or " (" suffix. "Attachment: a.jpg" must not be
        // satisfied by "Attachment: ba.jpg".
        if (name.Length == prefix.Length + leaf.Length) return true;
        char next = name[prefix.Length + leaf.Length];
        return char.IsWhiteSpace(next) || next is ',' or ')' or '(';
    }

    /// <summary>Number of visible+enabled attachment chips for the exact leaf
    /// in a compose snapshot (used for before/after freshness comparison).</summary>
    public static int CountSameDraftAttachmentChips(IReadOnlyList<UiNode> nodes, string? leaf)
    {
        if (string.IsNullOrWhiteSpace(leaf) || nodes == null) return 0;
        int count = 0;
        foreach (var n in nodes)
            if (ChipsMatchLeaf(n, leaf)) count++;
        return count;
    }

    /// <summary>
    /// Fresh same-draft attachment evidence: the attachment chip must be a
    /// visible, enabled node in the SAME compose window (hwnd) the attach
    /// acted on, in a frame captured AFTER the picker's Open click, with an
    /// exact leaf boundary match, and the chip count must have INCREASED
    /// compared with the pre-attach compose snapshot (<paramref name="previousMatchCount"/>).
    /// The old composite accepted any matching node, including a same-leaf
    /// chip that existed before the attach or in another window/draft.
    /// </summary>
    public static bool HasFreshSameDraftAttachmentChip(
        IReadOnlyList<UiNode> nodes,
        long frameHwnd,
        long composeHwnd,
        string? leaf,
        long frameCapturedAtMs,
        long openClickedAtMs,
        int previousMatchCount = 0)
    {
        if (string.IsNullOrWhiteSpace(leaf)) return false;
        if (composeHwnd == 0 || frameHwnd != composeHwnd) return false;
        if (frameCapturedAtMs < openClickedAtMs) return false;
        int count = CountSameDraftAttachmentChips(nodes, leaf);
        return count > Math.Max(0, previousMatchCount);
    }
}
