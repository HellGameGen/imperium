using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Imperium.Core;

/// <summary>
/// Fast-sequence selector compiled ONCE per batch (window + role/name/
/// automation-id + optional ancestor/scope selector) but resolved FRESH right
/// before every dispatch. Nothing is pre-bound across steps: an element
/// resolved for step N is never reused for step N+1.
/// </summary>
public sealed class CompiledSelector
{
    public long? Hwnd { get; init; }
    public string? App { get; init; }
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? AutomationId { get; init; }
    public string? ScopeRole { get; init; }
    public string? ScopeName { get; init; }
    public string? ScopeAutomationId { get; init; }

    public bool HasTarget => Role != null || Name != null || AutomationId != null;
    public bool HasScope => ScopeRole != null || ScopeName != null || ScopeAutomationId != null;

    public static CompiledSelector Compile(ImperiumRequest req) => new()
    {
        Hwnd = req.Hwnd,
        App = Norm(req.App),
        Role = Norm(req.Role),
        Name = Norm(req.Name),
        AutomationId = Norm(req.AutomationId),
        ScopeRole = Norm(req.ScopeRole),
        ScopeName = Norm(req.ScopeName),
        ScopeAutomationId = Norm(req.ScopeAutomationId),
    };

    private static string? Norm(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record FastSelectorMatch(UiNode? Node, string? Code, string? Error);

/// <summary>
/// Pure unique-match resolution over a fresh snapshot's node list. Matching is
/// fail-closed: zero matches or more than one match refuse (no guessing, no
/// "first line" pick); a unique match must be enabled with a positive rect.
/// </summary>
public static class FastSelectorPolicy
{
    public static FastSelectorMatch FindUnique(IReadOnlyList<UiNode> nodes, CompiledSelector sel)
    {
        if (nodes == null) return new(null, "target_not_found", "No snapshot nodes to resolve the selector against.");
        if (!sel.HasTarget)
            return new(null, "invalid_selector", "Fast selector requires role, name, or automationId; nothing was acted on.");
        // Scope (ancestor selector): keep only nodes that are descendants of
        // the UNIQUE scope element (pre-order depth stack). Ambiguous/absent
        // scope refuses; nothing is guessed.
        IReadOnlyList<UiNode> pool = nodes;
        if (sel.HasScope)
        {
            var scopeSel = new CompiledSelector { Role = sel.ScopeRole, Name = sel.ScopeName, AutomationId = sel.ScopeAutomationId };
            var scopeMatch = FindScoped(nodes, scopeSel, requireTarget: true);
            if (scopeMatch.Node == null) return new(null, scopeMatch.Code, scopeMatch.Error);
            pool = Descendants(nodes, scopeMatch.Node);
        }
        return FindScoped(pool, sel, requireTarget: true);
    }

    private static FastSelectorMatch FindScoped(IReadOnlyList<UiNode> nodes, CompiledSelector sel, bool requireTarget)
    {
        // Name policy: exact (normalized, case-insensitive) wins; only when
        // no exact match exists, substring matches are considered. A unique
        // match of either kind is required.
        var exact = new List<UiNode>();
        var partial = new List<UiNode>();
        foreach (var n in nodes)
        {
            if (sel.Role != null && !string.Equals(n.Role, sel.Role, StringComparison.OrdinalIgnoreCase)) continue;
            if (sel.AutomationId != null
                && !string.Equals((n.AutomationId ?? string.Empty).Trim(), sel.AutomationId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (sel.Name != null)
            {
                var nm = Normalize(n.Name);
                if (string.Equals(nm, sel.Name, StringComparison.OrdinalIgnoreCase)) exact.Add(n);
                else if (nm.Contains(sel.Name, StringComparison.OrdinalIgnoreCase)) partial.Add(n);
                continue;
            }
            exact.Add(n);
        }
        var matches = exact.Count > 0 ? exact : partial;
        if (matches.Count == 0)
            return new(null, "target_not_found",
                $"No element matches selector role={sel.Role ?? "*"} name~={sel.Name ?? "*"} aid={sel.AutomationId ?? "*"} on the fresh scan.");
        if (matches.Count > 1)
            return new(null, "ambiguous_target",
                $"{matches.Count} elements match selector role={sel.Role ?? "*"} name~={sel.Name ?? "*"} aid={sel.AutomationId ?? "*"}; refusing to guess.");
        var m = matches[0];
        if (requireTarget && (!m.Enabled || m.Bounds.Width <= 0 || m.Bounds.Height <= 0))
            return new(null, "target_not_found",
                $"Matched element '{m.Name}' is not actionable (enabled={m.Enabled}).");
        return new(m, null, null);
    }

    /// <summary>Pre-order descendants of <paramref name="ancestor"/> in a
    /// depth-first UiNode list (nodes after the ancestor with depth greater
    /// than it, until the next node at the ancestor's depth or shallower).</summary>
    public static List<UiNode> Descendants(IReadOnlyList<UiNode> nodes, UiNode ancestor)
    {
        var result = new List<UiNode>();
        int idx = -1;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (ReferenceEquals(nodes[i], ancestor) || (nodes[i].Id == ancestor.Id && nodes[i].Depth == ancestor.Depth))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0) return result;
        for (int i = idx + 1; i < nodes.Count; i++)
        {
            if (nodes[i].Depth <= ancestor.Depth) break;
            result.Add(nodes[i]);
        }
        return result;
    }

    /// <summary>Strips control/invisible-format chars before name matching so
    /// bidi marks in UIA labels cannot split a selector token.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }
}

/// <summary>
/// Deterministic hash of an entire fast-sequence action list PLUS the bound
/// canvas/window identity at approval time (hwnd, process, exact window rect,
/// DPI). Any change to a selector, coordinate, key, text, expectation, step
/// order, window rect or DPI changes the hash, which voids the approval.
/// </summary>
public static class FastPlanHash
{
    public static string Compute(ImperiumRequest batch, WindowInfo? window)
    {
        var sb = new StringBuilder(256);
        sb.Append("imperium-fast-plan-v1|");
        if (window == null)
        {
            sb.Append("window=none");
        }
        else
        {
            sb.Append("window=").Append(window.Hwnd).Append('|').Append(window.Process ?? string.Empty)
              .Append('|').Append(window.Bounds.X).Append(',').Append(window.Bounds.Y).Append(',')
              .Append(window.Bounds.Width).Append(',').Append(window.Bounds.Height)
              .Append("|dpi=").Append(window.Dpi);
        }
        sb.Append("|steps=");
        if (batch.Steps != null)
            for (int i = 0; i < batch.Steps.Count; i++)
                AppendStep(sb, batch.Steps[i]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static void AppendStep(StringBuilder sb, ImperiumRequest s)
    {
        sb.Append('{');
        Field(sb, "cmd", (s.Command ?? string.Empty).Trim().ToLowerInvariant());
        Field(sb, "hwnd", s.Hwnd?.ToString() ?? string.Empty);
        Field(sb, "app", s.App);
        Field(sb, "args", s.Args);
        Field(sb, "role", s.Role);
        Field(sb, "name", s.Name);
        Field(sb, "aid", s.AutomationId);
        Field(sb, "srole", s.ScopeRole);
        Field(sb, "sname", s.ScopeName);
        Field(sb, "said", s.ScopeAutomationId);
        Field(sb, "id", s.Id?.ToString() ?? string.Empty);
        Field(sb, "textsha", string.IsNullOrEmpty(s.Text) ? string.Empty : Sha(s.Text));
        Field(sb, "textlen", s.Text?.Length.ToString() ?? string.Empty);
        Field(sb, "keys", s.Keys);
        Field(sb, "query", s.Query);
        Field(sb, "semantic", s.Semantic?.ToString() ?? string.Empty);
        Field(sb, "double", s.Double?.ToString() ?? string.Empty);
        Field(sb, "button", s.Button);
        Field(sb, "clicks", s.Clicks?.ToString() ?? string.Empty);
        Field(sb, "x", s.X?.ToString() ?? string.Empty);
        Field(sb, "y", s.Y?.ToString() ?? string.Empty);
        Field(sb, "tox", s.ToX?.ToString() ?? string.Empty);
        Field(sb, "toy", s.ToY?.ToString() ?? string.Empty);
        Field(sb, "delta", s.Delta?.ToString() ?? string.Empty);
        Field(sb, "deltax", s.DeltaX?.ToString() ?? string.Empty);
        Field(sb, "width", s.Width?.ToString() ?? string.Empty);
        Field(sb, "height", s.Height?.ToString() ?? string.Empty);
        Field(sb, "state", s.State);
        Field(sb, "mode", s.Mode);
        Field(sb, "interval", s.IntervalMs?.ToString() ?? string.Empty);
        Field(sb, "timeout", s.TimeoutMs?.ToString() ?? string.Empty);
        Field(sb, "settle", s.SettleMs?.ToString() ?? string.Empty);
        Field(sb, "maxnodes", s.MaxNodes?.ToString() ?? string.Empty);
        Field(sb, "maxdepth", s.MaxDepth?.ToString() ?? string.Empty);
        Field(sb, "valuecontains", s.ValueContains);
        Field(sb, "picklast", s.PickLast?.ToString() ?? string.Empty);
        Field(sb, "enabled", s.Enabled?.ToString() ?? string.Empty);
        Field(sb, "animate", s.Animate?.ToString() ?? string.Empty);
        Field(sb, "outpath", s.OutPath);
        Field(sb, "format", s.Format);
        Field(sb, "quality", s.Quality?.ToString() ?? string.Empty);
        Field(sb, "maxwidth", s.MaxWidth?.ToString() ?? string.Empty);
        Field(sb, "minchange", s.MinChangeRatio?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty);
        Field(sb, "untiltext", s.UntilText);
        Field(sb, "untilgone", s.UntilGoneText);
        Field(sb, "color", s.Color);
        Field(sb, "tolerance", s.ColorTolerance?.ToString() ?? string.Empty);
        if (s.Points != null)
        {
            sb.Append("pts=");
            foreach (var p in s.Points) sb.Append(string.Join(",", p)).Append(';');
            sb.Append('|');
        }
        if (s.Expect != null) AppendExpect(sb, "expect", s.Expect);
        if (s.WaitFor != null) AppendExpect(sb, "waitfor", s.WaitFor);
        if (s.Steps != null)
        {
            sb.Append("sub=[");
            foreach (var sub in s.Steps) AppendStep(sb, sub);
            sb.Append("]|");
        }
        sb.Append('}');
    }

    private static void AppendExpect(StringBuilder sb, string label, ExpectSpec e)
    {
        Field(sb, label + ".name", e.Name);
        Field(sb, label + ".role", e.Role);
        Field(sb, label + ".aid", e.AutomationId);
        Field(sb, label + ".value", e.ValueContains);
        Field(sb, label + ".gone", e.Gone?.ToString() ?? string.Empty);
        Field(sb, label + ".timeout", e.TimeoutMs?.ToString() ?? string.Empty);
        Field(sb, label + ".title", e.WindowTitleContains);
        Field(sb, label + ".srole", e.ScopeRole);
        Field(sb, label + ".sname", e.ScopeName);
        Field(sb, label + ".said", e.ScopeAutomationId);
    }

    private static void Field(StringBuilder sb, string name, string? value)
    {
        sb.Append(name).Append('=')
          .Append(string.IsNullOrEmpty(value) ? string.Empty : value.Trim().ToLowerInvariant())
          .Append(';');
    }

    private static string Sha(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}

/// <summary>
/// Canvas has no UIA signal: before every fast drag the window must still be
/// the SAME canvas (hwnd/process/exact window rect/DPI captured at approval or
/// batch start) and must be foreground + not minimized. Any mismatch refuses
/// the drag with zero input.
/// </summary>
public static class CanvasGuardPolicy
{
    public static (bool Ok, string? Code, string? Reason) CheckDragTarget(WindowInfo? current, WindowInfo? baseline)
    {
        if (baseline == null)
            return (false, "canvas_changed", "No canvas window/rect/DPI baseline was captured before the drag.");
        if (current == null)
            return (false, "window_not_found", "Canvas window disappeared; drag refused.");
        if (current.Hwnd != baseline.Hwnd
            || !string.Equals(current.Process ?? string.Empty, baseline.Process ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            return (false, "canvas_changed", "Canvas window identity changed since the batch was bound; drag refused.");
        if (current.Bounds.X != baseline.Bounds.X || current.Bounds.Y != baseline.Bounds.Y
            || current.Bounds.Width != baseline.Bounds.Width || current.Bounds.Height != baseline.Bounds.Height)
            return (false, "canvas_changed",
                $"Canvas window rect changed ({baseline.Bounds.X},{baseline.Bounds.Y},{baseline.Bounds.Width}x{baseline.Bounds.Height} -> " +
                $"{current.Bounds.X},{current.Bounds.Y},{current.Bounds.Width}x{current.Bounds.Height}); drag refused.");
        if (current.Dpi != baseline.Dpi)
            return (false, "canvas_changed", $"Canvas DPI changed ({baseline.Dpi} -> {current.Dpi}); drag refused.");
        if (!current.IsForeground || current.IsMinimized)
            return (false, "target_not_focused", "Canvas window is not foreground (or is minimized); drag refused with zero input.");
        return (true, null, null);
    }
}

/// <summary>
/// Pixel checkpoint proof for a canvas drag: compare BGRA frames captured
/// BEFORE/AFTER the drag inside the drag's screen-space bounding box and count
/// changed pixels. A drag that drew nothing (or landed on another surface) has
/// zero changed pixels and fails the checkpoint.
/// </summary>
public static class CanvasPixelProof
{
    public const int DefaultTolerance = 12;
    public const int MinChangedPixels = 4;

    public static int CountChangedPixels(
        byte[]? before, byte[]? after,
        int frameWidth, int frameHeight,
        int frameOriginX, int frameOriginY,
        RectInfo checkScreen,
        int tolerance = DefaultTolerance)
    {
        if (before == null || after == null) return 0;
        if (frameWidth <= 0 || frameHeight <= 0) return 0;
        long expected = (long)frameWidth * frameHeight * 4;
        if (before.Length < expected || after.Length < expected) return 0;
        int x0 = Math.Max(0, checkScreen.X - frameOriginX);
        int y0 = Math.Max(0, checkScreen.Y - frameOriginY);
        int x1 = Math.Min(frameWidth, checkScreen.X + checkScreen.Width - frameOriginX);
        int y1 = Math.Min(frameHeight, checkScreen.Y + checkScreen.Height - frameOriginY);
        int changed = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * frameWidth * 4;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                // BGRA bytes; compare B,G,R (alpha on screen is typically 255).
                if (Math.Abs(before[i] - after[i]) > tolerance
                    || Math.Abs(before[i + 1] - after[i + 1]) > tolerance
                    || Math.Abs(before[i + 2] - after[i + 2]) > tolerance)
                    changed++;
            }
        }
        return changed;
    }

    public static bool Satisfied(int changedPixels, int minPixels = MinChangedPixels) =>
        changedPixels >= Math.Max(1, minPixels);
}

/// <summary>Pure state-predicate rules for fast waits (title + delegate).</summary>
public static class FastWaitPolicy
{
    public static bool HasTitleCriteria(ExpectSpec? e) =>
        e != null && !string.IsNullOrWhiteSpace(e.WindowTitleContains);

    public static bool HasNodeCriteria(ExpectSpec? e) =>
        e != null && (!string.IsNullOrWhiteSpace(e.Name)
            || !string.IsNullOrWhiteSpace(e.Role)
            || !string.IsNullOrWhiteSpace(e.AutomationId)
            || !string.IsNullOrWhiteSpace(e.ValueContains));

    public static bool HasAnyCriteria(ExpectSpec? e) => HasTitleCriteria(e) || HasNodeCriteria(e);

    /// <summary>Window-title predicate: contains the requested substring;
    /// with Gone=true, the title must NOT contain it. Unknown/empty title is
    /// never proof of absence.</summary>
    public static bool TitleSatisfied(string? title, ExpectSpec? e)
    {
        if (!HasTitleCriteria(e)) return true;
        if (title == null) return false;
        bool contains = title.Contains(e!.WindowTitleContains!, StringComparison.OrdinalIgnoreCase);
        return e.Gone == true ? !contains : contains;
    }
}
