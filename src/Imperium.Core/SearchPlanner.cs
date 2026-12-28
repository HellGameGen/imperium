using System.Text.RegularExpressions;

namespace Imperium.Core;

/// <summary>
/// Pure resolution rules for the in-daemon `search` composite: which UIA node
/// is the page's search input, which button opens a hidden search dialog, and
/// how a query is written into the chosen input. Kept in Core so the fail-
/// closed rules are testable on any OS; the daemon supplies live snapshot
/// nodes, re-resolves the chosen element and re-gates it before writing.
/// </summary>
public static class SearchPlanner
{
    private static readonly string[] InputRoles = { "Edit", "ComboBox", "SearchBox" };

    // Browser chrome is never a page search box / opener (tab-search buttons,
    // dataset/tab switchers). Omnibox labels are additionally rejected by
    // RiskClassifier.IsBrowserOmniboxLabel in IsBrowserChromeLabel below.
    private static readonly Regex BrowserChromeLabel = new(
        @"\btabs?\s+search\b|\bsearch\s+(?:open\s+)?tabs?\b|new tab|bookmark this tab|tab actions|tab context|" +
        @"search the web in the address bar",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Openers are buttons that OPEN a search UI; a button that submits/clears/
    // deletes or targets history/settings is not one. "Open quick search
    // dialog" / "Search" / "Search Wikipedia" match.
    private static readonly Regex NonOpenerSearchButton = new(
        @"(?:clear|delete|remove|reset|history|advanced|settings|filters?|sort|save|manage)\s+search" +
        @"|search\s+(?:history|settings|filters?|options)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsBrowserChromeLabel(string? name) =>
        !string.IsNullOrWhiteSpace(name) && (BrowserChromeLabel.IsMatch(name) || RiskClassifier.IsBrowserOmniboxLabel(name));

    public static bool IsInputRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) && InputRoles.Contains(role.Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool IsActionable(UiNode n) => n.Enabled && n.Bounds.Width > 0 && n.Bounds.Height > 0;

    /// <summary>
    /// Picks the single search input from a snapshot, or null. Rules:
    /// candidates must be actionable input-role nodes (Edit/ComboBox/SearchBox —
    /// the same roles the write re-gate accepts as inputs) whose OWN UIA
    /// name/automation-id proves search semantics (never an arbitrary
    /// "Message"/"Notes" Edit, never a password-labelled element, never browser
    /// omnibox/tab-search chrome). Explicit automation_id / name selectors
    /// narrow the pool; with no explicit selector, destructively-labelled nodes
    /// are excluded too. Ambiguity is reported via <paramref name="ambiguous"/>
    /// and never guessed.
    /// </summary>
    public static UiNode? FindInput(IReadOnlyList<UiNode> nodes, string? automationId, string? name, out bool ambiguous)
    {
        ambiguous = false;
        bool hasHint = !string.IsNullOrWhiteSpace(automationId) || !string.IsNullOrWhiteSpace(name);
        var pool = nodes.Where(n => IsInputRole(n.Role))
            .Where(IsActionable)
            .Where(n => RiskClassifier.IsSearchBoxLabel(n.Name, n.AutomationId)
                && !RiskClassifier.IsPasswordLabel(n.Name)
                && !RiskClassifier.IsPasswordLabel(n.AutomationId)
                && !IsBrowserChromeLabel(n.Name)
                && (hasHint || !RiskClassifier.IsDangerousLabel(n.Name)
                    && !RiskClassifier.IsDangerousLabel(n.AutomationId)))
            .ToList();

        List<UiNode> hits;
        if (!string.IsNullOrWhiteSpace(automationId))
        {
            hits = pool.Where(n => string.Equals(n.AutomationId, automationId.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            // CompactView.Find applies exact-name narrowing and bidi/control
            // normalization, but ONLY over the search-semantics pool: an
            // explicit "Message"/"Notes" selector can never resolve a
            // non-search Edit.
            hits = CompactView.Find(pool, null, name, null);
        }
        else
        {
            hits = pool;
        }

        if (hits.Count > 1)
        {
            // A ComboBox and its inner Edit often share the same label; if
            // exactly one candidate is an Edit/SearchBox (the real editor),
            // prefer it over the container when the rest are ComboBoxes only.
            var editor = hits.Where(n => n.Role.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                || n.Role.Equals("SearchBox", StringComparison.OrdinalIgnoreCase)).ToList();
            if (editor.Count == 1 && hits.All(n => n.Role.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                || n.Role.Equals("SearchBox", StringComparison.OrdinalIgnoreCase)
                || n.Role.Equals("ComboBox", StringComparison.OrdinalIgnoreCase)))
                hits = editor;
        }
        if (hits.Count > 1) ambiguous = true;
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>
    /// Picks the single search-opener button from a snapshot, or null. Only
    /// actionable buttons whose OWN label mentions search and is not browser
    /// chrome (tab search, omnibox, …) or a non-opener ("Clear search",
    /// "Search history"). An exact "Search" label wins; otherwise exactly one
    /// remaining candidate is required — several candidates are reported as
    /// <paramref name="ambiguous"/> rather than guessed.
    /// </summary>
    public static UiNode? FindOpener(IReadOnlyList<UiNode> nodes, out bool ambiguous)
    {
        ambiguous = false;
        var openers = nodes.Where(n => string.Equals(n.Role, "Button", StringComparison.OrdinalIgnoreCase))
            .Where(IsActionable)
            .Where(n => !string.IsNullOrWhiteSpace(n.Name)
                && n.Name.Contains("search", StringComparison.OrdinalIgnoreCase)
                && !IsBrowserChromeLabel(n.Name)
                && !IsBrowserChromeLabel(n.AutomationId)
                && !NonOpenerSearchButton.IsMatch(n.Name)
                && !RiskClassifier.IsPasswordLabel(n.Name)
                && !RiskClassifier.IsDangerousLabel(n.Name))
            .ToList();
        if (openers.Count > 1)
        {
            var exact = openers.Where(n => string.Equals(n.Name.Trim(), "Search", StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) openers = exact;
        }
        if (openers.Count > 1) ambiguous = true;
        return openers.Count == 1 ? openers[0] : null;
    }

    /// <summary>
    /// Query validation for the search composite: empty/whitespace-only text
    /// is missing_text; CR/LF would act as Enter mid-query.
    /// </summary>
    public static string? QueryTextError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "missing_text";
        if (text.Contains('\n') || text.Contains('\r')) return "invalid_search_text";
        return null;
    }

    /// <summary>True for Mode="fill" (write only, never press Enter). Default
    /// (unset or anything else) is submit mode.</summary>
    public static bool IsFillOnlyMode(string? mode) =>
        string.Equals((mode ?? string.Empty).Trim(), "fill", StringComparison.OrdinalIgnoreCase);
}
