using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// AT-SPI2 element facts as read over D-Bus, before mapping to
/// <see cref="UiNode"/>. Kept separate from the wire types so the mapping is
/// testable with fake data (see tests/Imperium.Linux.Tests) on any machine,
/// including a headless VM with no AT-SPI bus.
/// </summary>
internal sealed class AtSpiElementData
{
    public required string BusName { get; init; }
    public required string ObjectPath { get; init; }
    /// <summary>Name of the application root this element was snapshotted
    /// under (the depth-0 application element's Name), when known. The
    /// Linux policy gate judges the element's APPLICATION by this — the
    /// real process identity from the bus, never an agent-declared field
    /// and never the raw bus name (which is unique per connection, not a
    /// process name).</summary>
    public string? ApplicationName { get; init; }
    public string Name { get; init; } = string.Empty;
    /// <summary>AT-SPI role name as returned by the Accessible.GetRoleName method (out s), e.g. "push button", "password text".</summary>
    public string RoleName { get; init; } = string.Empty;
    /// <summary>AT-SPI role enum as returned by the Accessible.GetRole method (out u).</summary>
    public uint Role { get; init; }
    /// <summary>AT-SPI state names decoded from the Accessible.GetState method (au enum set) via AtSpiStateNames, e.g. "sensitive", "showing".</summary>
    public IReadOnlyList<string> States { get; init; } = Array.Empty<string>();
    /// <summary>Component.GetExtents (coord type 0 = screen) when available.</summary>
    public RectInfo? Bounds { get; init; }
    /// <summary>Action interface: action names, e.g. ["click", "press", "release"].</summary>
    public IReadOnlyList<string> ActionNames { get; init; } = Array.Empty<string>();
    /// <summary>True when the element exposes the Action interface (Accessible.GetInterfaces method).</summary>
    public bool HasActionInterface { get; init; }
    /// <summary>True when the element exposes the EditableText interface (Accessible.GetInterfaces method).</summary>
    public bool HasEditableTextInterface { get; init; }
    public int Depth { get; init; }
}

/// <summary>
/// Pure mapping from AT-SPI2 facts to the shared <see cref="UiNode"/> model,
/// plus the security facts (<see cref="ImperiumRequest.ResolvedIsPassword"/> /
/// <see cref="ResolvedIsInput"/>) the risk gate consumes. No D-Bus, no IO:
/// everything here runs on fake data in tests.
/// </summary>
internal static class AtSpiStateNames
{
    /// <summary>
    /// AT-SPI2 StateType enum (AtspiStateType) -> state name as used by
    /// <see cref="AtSpiElementData.States"/>. Values from the official
    /// atspi-state-types.h table (ATSPI_STATE_*: INVALID=0, ACTIVE=1,
    /// ARMED=2, BUSY=3, CHECKED=4, COLLAPSED=5, DEFUNCT=6, EDITABLE=7,
    /// ENABLED=8, EXPANDABLE=9, EXPANDED=10, FOCUSABLE=11, FOCUSED=12,
    /// HORIZONTAL=13, ICONIFIED=14, MODAL=15, MULTI_LINE=16, MULTISELECTABLE=17,
    /// OPAQUE=18, PRESSED=19, RESIZABLE=20, SELECTABLE=21, SELECTED=22,
    /// SENSITIVE=23, SHOWING=24, SINGLE_LINE=25, STALE=26, TRANSIENT=27,
    /// VERTICAL=28, VISIBLE=29, MANAGES_DESCENDANTS=30, INDETERMINATE=31,
    /// TRUNCATED=32, REQUIRED=33, ACTIVE_DESCENDANT=34, ...). Unknown values
    /// map to an empty name and are skipped by the mapper's state checks
    /// (they never match "sensitive"/"showing"/"focusable"/"defunct").
    /// </summary>
    public static string NameOf(uint state) => state switch
    {
        0 => "invalid",
        1 => "active",
        2 => "armed",
        3 => "busy",
        4 => "checked",
        5 => "collapsed",
        6 => "defunct",
        7 => "editable",
        8 => "enabled",
        9 => "expandable",
        10 => "expanded",
        11 => "focusable",
        12 => "focused",
        13 => "horizontal",
        14 => "iconified",
        15 => "modal",
        16 => "multi_line",
        17 => "multiselectable",
        19 => "pressed",
        20 => "resizable",
        21 => "selectable",
        22 => "selected",
        23 => "sensitive",
        24 => "showing",
        25 => "single_line",
        26 => "stale",
        27 => "transient",
        28 => "vertical",
        29 => "visible",
        _ => string.Empty
    };
}

internal static class AtSpiMapper
{
    /// <summary>
    /// AT-SPI2 Role enum value for password-text. Verified against the local
    /// libatspi (GEnumValue table: ATSPI_ROLE_PASSWORD_TEXT = 40; GetRoleName
    /// returns "password text").
    /// </summary>
    public const uint RolePasswordText = 40;

    /// <summary>
    /// Maps one AT-SPI element to a <see cref="UiNode"/>, or null when the
    /// element is not interesting (same spirit as UIA TryBuildNode: keep the
    /// root and the interactive/named elements). Ids are assigned by the
    /// caller; the reserved value is overwritten.
    /// </summary>
    public static UiNode? Map(AtSpiElementData el)
    {
        string role = ToUiRole(el);
        bool interesting = el.Depth == 0
            || !string.IsNullOrEmpty(el.Name)
            || IsInteractiveRole(el.RoleName)
            || el.HasActionInterface;
        if (!interesting) return null;

        return new UiNode
        {
            Id = el.Depth, // placeholder, caller reassigns sequential ids
            Role = role,
            Name = Truncate(el.Name.Trim(), 140),
            AutomationId = string.Empty, // AT-SPI has no AutomationId equivalent
            Value = string.Empty, // text values are never harvested into snapshots
            Bounds = el.Bounds ?? new RectInfo(),
            Enabled = IsEnabled(el),
            Focusable = HasState(el, "focusable"),
            IsPassword = IsPassword(el) ? true : null,
            Offscreen = HasState(el, "defunct") || (!HasState(el, "showing") && el.Bounds != null),
            Depth = el.Depth,
            Actions = ActionList(el)
        };
    }

    /// <summary>IsPassword fact for the risk gate: true only for the password-text role.</summary>
    public static bool IsPassword(AtSpiElementData el) =>
        el.Role == RolePasswordText
        || el.RoleName.Equals("password text", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Input fact for the risk gate. Mirrors the UIA gate's fail-closed logic:
    /// a password field is also an input; text-entry-ish roles and anything
    /// exposing EditableText count as inputs. (The gate additionally falls
    /// back to UIA role names; AT-SPI roles are mapped in <see cref="ToUiRole"/>.)
    /// </summary>
    public static bool IsInput(AtSpiElementData el)
    {
        if (IsPassword(el)) return true;
        if (el.HasEditableTextInterface) return true;
        return ToUiRole(el) switch
        {
            "Edit" or "ComboBox" or "Document" or "Slider" or "Spinner" or "SearchBox"
                or "DatePicker" or "TimePicker" or "Calendar" => true,
            _ => false
        };
    }

    /// <summary>Fills the daemon-only gate facts on a request from a resolved element.</summary>
    public static void FillResolvedFacts(ImperiumRequest req, AtSpiElementData el)
    {
        req.ResolvedName = el.Name;
        req.ResolvedRole = ToUiRole(el);
        req.ResolvedAutomationId = string.Empty;
        req.ResolvedIsPassword = IsPassword(el);
        req.ResolvedIsInput = IsInput(el);
    }

    /// <summary>
    /// Dialog context for a resolved AT-SPI element (dialog-safe close
    /// gate, Linux half): true only when the element's own AT-SPI role is
    /// "dialog" (role enum 16 / role name "dialog") AND it is not the
    /// application root (Depth &gt; 0) — i.e. a dialog pane BELOW the main
    /// application window. AT-SPI snapshots here carry no parent chain, so
    /// the dispatcher passes the full snapshot list and this helper scans
    /// for a dialog ancestor by tree structure: an element is in-dialog
    /// when a dialog-role element at a shallower depth encloses it in the
    /// breadth-first walk order is NOT reliably knowable — therefore the
    /// fail-closed rule is: only the dialog-role element ITSELF (Depth&gt;0)
    /// proves InDialog; its children stay unknown (null) and Confirm.
    /// Windows has the UIA ancestor walk; Linux must not guess.
    /// Returns (IsInDialog, IsTopLevelWindow, ContainerRole, ContainerName).
    /// </summary>
    public static (bool? IsInDialog, bool? IsTopLevelWindow, string? Role, string? Name)
        ContainerContextFor(AtSpiElementData el)
    {
        bool isDialogRole = el.Role == 16
            || (el.RoleName ?? string.Empty).Trim().Equals("dialog", StringComparison.OrdinalIgnoreCase);
        if (isDialogRole && el.Depth > 0)
            return (true, false, ToUiRole(el), el.Name);
        if (el.Depth == 0)
            return (false, true, ToUiRole(el), el.Name);
        // Unknown container: fail-closed (nulls -> Confirm at the gate).
        return (null, null, null, null);
    }

    /// <summary>
    /// Maps an AT-SPI role name (GetRoleName, e.g. "push button") to the UIA
    /// role name the shared gate and clients already understand. Plural and
    /// spelling variants are normalized; unknown roles pass through with
    /// spaces removed so the mapper never invents a wrong role.
    /// </summary>
    public static string ToUiRole(AtSpiElementData el)
    {
        string raw = (el.RoleName ?? string.Empty).Trim();
        if (raw.Length == 0 && el.Role != 0)
            raw = RoleNameFromEnum(el.Role);
        return MapRoleName(raw);
    }

    internal static string MapRoleName(string raw)
    {
        // GetRoleName returns space-separated ("push button"); the GEnum nick
        // uses hyphens ("push-button"). Normalize both spellings.
        string norm = raw.Trim().ToLowerInvariant().Replace('_', '-').Replace('-', ' ');
        norm = string.Join(" ", norm.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return norm switch
        {
            "password text" => "Edit",
            "text" or "entry" => "Edit",
            "spin button" => "Edit",
            "combo box" or "autocomplete" => "ComboBox",
            "push button" or "toggle button" or "check menu item" or "radio menu item"
                or "push button menu" => "Button",
            "check box" => "CheckBox",
            "radio button" => "RadioButton",
            "hyperlink" or "link" => "Hyperlink",
            "menu item" or "menu" or "tearoff menu item" => "MenuItem",
            "page tab" => "TabItem",
            "list item" or "tree item" => "ListItem",
            "slider" => "Slider",
            "spin box" or "spinner" or "dial" => "Spinner",
            "date editor" => "DatePicker",
            "time editor" => "TimePicker",
            "calendar" => "Calendar",
            "search box" or "search" => "SearchBox",
            "document frame" or "document text" or "document web" or "document email"
                or "document spreadsheet" or "document presentation" or "terminal" => "Document",
            "application" => "Window",
            "frame" or "dialog" or "window" or "redundant object" or "input method window" => "Window",
            _ => MapContainerRole(norm, raw)
        };
    }

    private static string MapContainerRole(string norm, string raw) => norm switch
    {
        "panel" or "filler" or "grouping" or "separator" or "label" or "static" or "image"
            or "icon" or "split pane" or "tool bar" or "scroll bar" or "list" or "list box"
            or "table" or "table cell" or "layered pane" or "option pane" or "status bar"
            or "tree" or "tree table" or "viewport" or "color chooser" or "directory pane"
            or "file chooser" or "font chooser" or "glass pane" or "internal frame"
            or "page tab list" or "popup menu" or "menu bar" or "root pane" or "canvas"
            or "scroll pane" or "drawing area" or "progress bar" or "level bar" or "rating"
            or "embedded" or "html container" or "focus traversable" or "unknown" or "invalid" => "Pane",
        _ => raw.Replace(" ", string.Empty).Replace("-", string.Empty)
    };

    // AT-SPI2 Role enum -> GetRoleName string. Values verified against the
    // local libatspi GEnumValue table (ATSPI_ROLE_* names/nicks). Only the
    // roles relevant to mapping are listed; anything else stays empty and the
    // caller keeps the raw GetRoleName when it has one.
    private static string RoleNameFromEnum(uint role) => role switch
    {
        0 => "invalid",
        5 => "calendar",
        7 => "check box",
        8 => "check menu item",
        11 => "combo box",
        12 => "date editor",
        16 => "dialog",
        19 => "file chooser",
        23 => "frame",
        29 => "label",
        31 => "list",
        32 => "list item",
        33 => "menu",
        35 => "menu item",
        37 => "page tab",
        39 => "panel",
        40 => "password text",
        43 => "push button",
        44 => "radio button",
        45 => "radio menu item",
        48 => "scroll bar",
        50 => "separator",
        51 => "slider",
        52 => "spin button",
        53 => "split pane",
        54 => "status bar",
        55 => "table",
        59 => "tearoff menu item",
        60 => "terminal",
        61 => "text",
        62 => "toggle button",
        63 => "tool bar",
        65 => "tree",
        66 => "tree table",
        68 => "viewport",
        69 => "window",
        75 => "application",
        79 => "entry",
        82 => "document frame",
        88 => "link",
        91 => "tree item",
        94 => "document text",
        98 => "list box",
        99 => "grouping",
        129 => "push button menu",
        _ => string.Empty
    };

    private static bool IsInteractiveRole(string roleName)
    {
        string n = (roleName ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Replace('-', ' ');
        n = string.Join(" ", n.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return n is "push button" or "toggle button" or "push button menu" or "check box" or "radio button"
            or "password text" or "text" or "entry" or "combo box" or "autocomplete" or "slider"
            or "spin button" or "spin box" or "hyperlink" or "link" or "menu item" or "tearoff menu item"
            or "check menu item" or "radio menu item" or "page tab" or "list item"
            or "tree item" or "date editor" or "time editor" or "calendar" or "search box" or "dial";
    }

    private static bool IsEnabled(AtSpiElementData el) =>
        HasState(el, "sensitive") && !HasState(el, "defunct");

    private static bool HasState(AtSpiElementData el, string state)
    {
        foreach (var s in el.States)
            if (string.Equals(s.Trim(), state, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static List<string>? ActionList(AtSpiElementData el)
    {
        if (el.ActionNames.Count == 0 && !el.HasActionInterface) return null;
        // ActionNames is positional (index = wire action index; unnamed
        // actions are empty placeholders) — hide those from the snapshot view.
        var list = new List<string>();
        foreach (var n in el.ActionNames)
            if (!string.IsNullOrEmpty(n)) list.Add(n);
        if (el.HasEditableTextInterface && !list.Contains("set_text"))
            list.Add("set_text");
        return list;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
