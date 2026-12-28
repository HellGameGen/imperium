using System.Text;

namespace Imperium.Core;

/// <summary>
/// Cheap observation helpers shared by both executors: the compact
/// interactive+visible line view, the role/name/automation-id find filter,
/// and the post-action UI diff. Pure functions over UiNode lists (no
/// platform APIs) so the Linux fixture suite can exercise exactly what the
/// Windows daemon returns. Identity for diffing is
/// (role, automation-id-or-name): ids are per-frame ordinals, so they only
/// label the output, never key the comparison.
/// </summary>
public static class CompactView
{
    /// <summary>Roles an agent can act on. Shared by Windows + Linux;
    /// presentational chrome drops out of the compact view. Note the
    /// deliberate ABSENCES: Pane/Group/Text/Image/List/Tree/ToolBar are
    /// containers or decoration with no action of their own, so a compact
    /// Gmail view is the buttons/edits/links, not 200 wrapper nodes. The
    /// window root (depth 0) is always kept regardless of role so the agent
    /// knows which frame the lines belong to. A focusable node with a
    /// settable value also qualifies even if its role is not listed.
    /// Disabled nodes drop too: Send before typing is !enabled and cannot
    /// be acted on anyway; it appears the moment it enables.</summary>
    private static readonly HashSet<string> InteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Hyperlink", "Edit", "ComboBox", "ListItem", "MenuItem",
        "CheckBox", "RadioButton", "TabItem", "TreeItem", "DataItem",
        "Slider", "Spinner", "SplitButton", "Document", "Custom"
    };

    public static List<UiNode> InteractiveVisible(IReadOnlyList<UiNode> nodes)
    {
        var kept = new List<UiNode>();
        foreach (var n in nodes)
        {
            if (n.Depth == 0) { kept.Add(n); continue; }
            if (n.Offscreen || !n.Enabled) continue;
            if (n.Bounds.Width <= 0 || n.Bounds.Height <= 0) continue;
            if (!InteractiveRoles.Contains(n.Role) && !(n.Focusable && !string.IsNullOrEmpty(n.Value))) continue;
            kept.Add(n);
        }
        return kept;
    }

    /// <summary>One line per node: "id role name state". Name/value
    /// newlines flatten; long Gmail rows truncate at 80 chars (value at 40)
    /// so a screenful stays screenful-sized. State suffix: !enabled,
    /// [offscreen], *focusable, plus =value when present.</summary>
    public static string FormatLines(IReadOnlyList<UiNode> nodes)
    {
        if (nodes.Count == 0) return string.Empty;
        var sb = new StringBuilder(nodes.Count * 48);
        foreach (var n in nodes)
        {
            sb.Append(n.Id).Append(' ').Append(n.Role).Append(' ');
            var name = Flatten(n.Name);
            if (name.Length > 80) name = name[..80] + "...";
            sb.Append(name);
            var state = StateSuffix(n);
            if (state.Length > 0) sb.Append(' ').Append(state);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>Compact view for a snapshot: interactive+visible nodes as
    /// text lines. This is what find and snapshot --compact return INSTEAD
    /// of the full tree (resp.Tree stays null in compact mode).</summary>
    public static string CompactText(IReadOnlyList<UiNode> nodes) =>
        FormatLines(InteractiveVisible(nodes));

    /// <summary>find filter: keep nodes matching EVERY supplied criterion.
    /// Role/automation-id are exact (case-insensitive); name is a
    /// case-insensitive substring, narrowed to exact name matches when any
    /// exist (so "Send" wins over "Send later"). No node cap is applied
    /// here: the caller snapshots wide (find uses 3000) and filters down.
    /// </summary>
    public static List<UiNode> Find(IReadOnlyList<UiNode> nodes, string? role, string? name, string? automationId, string? valueContains = null)
    {
        // Normalize invisible formatting/directional marks (Gmail decorates
        // labels like "Send \u202A(Ctrl-Enter)\u202C" with them) in BOTH the
        // query and node names, so an exact 'Send (Ctrl-Enter)' query matches
        // the real node and exact-narrowing can reject 'More send options'.
        static string Norm(string? s) => string.IsNullOrEmpty(s)
            ? string.Empty
            : new string(s!.Where(c => !char.IsControl(c)
                && c != '\u200B' && c != '\u200E' && c != '\u200F'
                && c != '\u202A' && c != '\u202B' && c != '\u202C' && c != '\u202D' && c != '\u202E'
                && c != '\uFEFF').ToArray()).Trim();
        var wantName = Norm(name);
        var result = new List<UiNode>();
        foreach (var n in nodes)
        {
            if (!string.IsNullOrEmpty(role) && !string.Equals(n.Role, role, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(automationId) && !string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(wantName) && !Norm(n.Name).Contains(wantName, StringComparison.OrdinalIgnoreCase)) continue;
            if (valueContains != null)
            {
                // Empty means 'untouched': Gmail's empty body Edit carries
                // a lone newline, so compare after trimming whitespace.
                if (valueContains.Length == 0) { if (!string.IsNullOrWhiteSpace(n.Value)) continue; }
                else if (!n.Value.Contains(valueContains, StringComparison.OrdinalIgnoreCase)) continue;
            }
            result.Add(n);
        }
        if (!string.IsNullOrEmpty(name))
        {
            var exact = result.Where(n => string.Equals(Norm(n.Name), wantName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count > 0) result = exact;
        }
        return result;
    }

    /// <summary>Post-action UI diff: changed/appeared/gone between two
    /// snapshots of the SAME window. Keyed by (role, automation-id-or-name);
    /// ids label the line but never key the match (they are per-frame
    /// ordinals). Changed = name/value/enabled/focusable/offscreen differ.
    /// Capped at 120 lines plus a "... and N more" footer.
    /// </summary>
    public static string DiffLines(IReadOnlyList<UiNode> before, IReadOnlyList<UiNode> after)
    {
        const int Cap = 120;
        // QC-E (Round 3): duplicate keys must diff ACCURATELY. Two nodes can
        // share (role, automation-id-or-name) (e.g. repeated "Delete" buttons
        // or same-named labels in different rows). Collapsing them in one
        // dictionary hid removals/changes of duplicates. Pair occurrences in
        // document order: the i-th after-node with key K pairs with the i-th
        // before-node with key K; extras on either side are appeared/gone.
        var beforeByKey = new Dictionary<string, List<UiNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in before)
        {
            var k = Key(n);
            if (!beforeByKey.TryGetValue(k, out var list)) { list = new List<UiNode>(); beforeByKey[k] = list; }
            list.Add(n);
        }
        var consumed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        foreach (var a in after)
        {
            var k = Key(a);
            consumed.TryGetValue(k, out int idx);
            consumed[k] = idx + 1;
            if (!beforeByKey.TryGetValue(k, out var beforeList) || idx >= beforeList.Count)
            {
                lines.Add($"+{a.Id} {a.Role} {Short(a.Name)}");
            }
            else
            {
                var b = beforeList[idx];
                if (Changed(b, a))
                    lines.Add($"~{a.Id} {a.Role} {Short(a.Name)}{StateSuffix(a)}");
            }
        }
        foreach (var (k, beforeList) in beforeByKey)
        {
            consumed.TryGetValue(k, out int used);
            for (int i = used; i < beforeList.Count; i++)
            {
                var b = beforeList[i];
                lines.Add($"-{b.Id} {b.Role} {Short(b.Name)}");
            }
        }
        if (lines.Count == 0) return "(no UI changes)";
        if (lines.Count > Cap)
            return string.Join("\n", lines.Take(Cap)) + $"\n... and {lines.Count - Cap} more";
        return string.Join("\n", lines);
    }

    private static string Key(UiNode n) =>
        $"{n.Role}\u001f" + (string.IsNullOrEmpty(n.AutomationId) ? n.Name : n.AutomationId);

    private static bool Changed(UiNode a, UiNode b) =>
        !string.Equals(a.Name, b.Name, StringComparison.Ordinal) ||
        !string.Equals(a.Value, b.Value, StringComparison.Ordinal) ||
        a.Enabled != b.Enabled || a.Focusable != b.Focusable || a.Offscreen != b.Offscreen;

    private static string StateSuffix(UiNode n)
    {
        var parts = new List<string>(3);
        if (!n.Enabled) parts.Add("!enabled");
        if (n.Offscreen) parts.Add("[offscreen]");
        if (n.Focusable) parts.Add("*");
        var s = string.Join(" ", parts);
        if (!string.IsNullOrEmpty(n.Value))
        {
            var v = Flatten(n.Value);
            if (v.Length > 40) v = v[..40] + "...";
            s = (s.Length > 0 ? s + " " : string.Empty) + "=" + v;
        }
        return s;
    }

    private static string Flatten(string? s) =>
        (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();

    private static string Short(string? s)
    {
        var v = Flatten(s);
        return v.Length > 60 ? v[..60] + "..." : v;
    }
}
