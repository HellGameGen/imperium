using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// High-speed UI Automation engine using batched CacheRequest + Set-of-Marks element cache.
/// Reduces cross-process COM round-trips by ~6-10x compared to uncached property reads.
/// Snapshot normally fetches the whole subtree with ONE GetUpdatedCache call
/// (TreeScope Element|Children|Descendants) and walks CachedChildren locally;
/// the old per-element TreeWalker walk remains as a fallback if that call throws.
/// </summary>
internal sealed class UiaEngine
{
    public sealed class CachedEntry
    {
        public required UiNode Node { get; init; }
        public required AutomationElement Element { get; init; }
    }

    public sealed class WindowCache
    {
        public long Hwnd { get; init; }
        public string FrameToken { get; init; } = string.Empty;
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
        public List<UiNode> Nodes { get; init; } = new();
        public Dictionary<int, CachedEntry> ById { get; init; } = new();
        public RectInfo WindowBounds { get; init; } = new();
    }

    internal enum SnapshotMode
    {
        Auto,
        Subtree,
        Walker
    }

    private readonly ConcurrentDictionary<long, WindowCache> _caches = new();
    private readonly ConcurrentDictionary<string, WindowCache> _tokenCaches = new();
    private readonly ConcurrentQueue<string> _tokenOrder = new();
    // Hwnds whose single subtree call once exceeded timeoutMs. A subtree call
    // cannot be interrupted, so demote those windows to the walker thereafter.
    private readonly ConcurrentDictionary<long, byte> _subtreeDemoted = new();
    private readonly CacheRequest _cacheRequest;
    private readonly CacheRequest _subtreeCacheRequest;

    /// <summary>Reason the most recent subtree attempt fell back to the walker, if any (diagnostics/tests).</summary>
    internal string? LastSubtreeFallbackReason { get; private set; }

    internal bool IsSubtreeDemoted(long hwndLong) => _subtreeDemoted.ContainsKey(hwndLong);

    public UiaEngine()
    {
        _cacheRequest = CreateCacheRequest(TreeScope.Element);
        _subtreeCacheRequest = CreateCacheRequest(
            TreeScope.Element | TreeScope.Children | TreeScope.Descendants);
    }

    private static CacheRequest CreateCacheRequest(TreeScope scope)
    {
        var request = new CacheRequest
        {
            AutomationElementMode = AutomationElementMode.Full,
            TreeScope = scope,
            TreeFilter = Automation.ControlViewCondition
        };
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.AutomationIdProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(AutomationElement.IsKeyboardFocusableProperty);
        request.Add(ValuePattern.ValueProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        return request;
    }

    public (WindowCache Cache, bool FromCache, double ElapsedMs) Snapshot(
        long hwndLong,
        string? query = null,
        int maxNodes = 250,
        int maxDepth = 22,
        int timeoutMs = 2500,
        bool forceRefresh = false)
    {
        var sw = Stopwatch.StartNew();
        var winBounds = WindowManager.GetWindowBounds(new nint(hwndLong));

        if (!forceRefresh && string.IsNullOrEmpty(query) && _caches.TryGetValue(hwndLong, out var existing))
        {
            var ageMs = (DateTime.UtcNow - existing.CreatedUtc).TotalMilliseconds;
            bool sameBounds = existing.WindowBounds.X == winBounds.X
                           && existing.WindowBounds.Y == winBounds.Y
                           && existing.WindowBounds.Width == winBounds.Width
                           && existing.WindowBounds.Height == winBounds.Height;
            if (ageMs < 300 && sameBounds)
            {
                sw.Stop();
                return (existing, true, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
            }
        }

        var (cache, _, _) = SnapshotCore(
            hwndLong, query, maxNodes, maxDepth, timeoutMs, sw, winBounds, SnapshotMode.Auto);
        sw.Stop();
        return (cache, false, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
    }

    // Test/benchmark entry point: same snapshot semantics as Snapshot, but forces a path
    // and bypasses the 300 ms cache shortcut. Public Snapshot keeps its original signature.
    internal (WindowCache Cache, double ElapsedMs, bool UsedSubtree, bool FellBackToWalker)
        SnapshotForTests(
            long hwndLong,
            string? query = null,
            int maxNodes = 250,
            int maxDepth = 22,
            int timeoutMs = 2500,
            SnapshotMode mode = SnapshotMode.Auto)
    {
        var sw = Stopwatch.StartNew();
        var winBounds = WindowManager.GetWindowBounds(new nint(hwndLong));
        var (cache, usedSubtree, fellBack) = SnapshotCore(
            hwndLong, query, maxNodes, maxDepth, timeoutMs, sw, winBounds, mode);
        sw.Stop();
        return (cache, Math.Round(sw.Elapsed.TotalMilliseconds, 2), usedSubtree, fellBack);
    }

    private (WindowCache Cache, bool UsedSubtree, bool FellBackToWalker) SnapshotCore(
        long hwndLong,
        string? query,
        int maxNodes,
        int maxDepth,
        int timeoutMs,
        Stopwatch sw,
        RectInfo winBounds,
        SnapshotMode mode)
    {
        string q = query?.Trim() ?? string.Empty;
        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        bool usedSubtree = false;
        bool fellBack = false;

        var root = AutomationElement.FromHandle(new nint(hwndLong));
        if (root != null)
        {
            bool preferWalker = mode == SnapshotMode.Walker
                || (mode == SnapshotMode.Auto && _subtreeDemoted.ContainsKey(hwndLong));

            if (preferWalker)
            {
                (nodes, byId) = BuildViaWalker(root, q, maxNodes, maxDepth, timeoutMs, sw);
            }
            else
            {
                try
                {
                    (nodes, byId) = BuildViaSubtree(root, hwndLong, q, maxNodes, maxDepth, timeoutMs);
                    usedSubtree = true;
                }
                catch (Exception ex)
                {
                    // The one-shot subtree fetch failed: fall back to the old walker for this call.
                    LastSubtreeFallbackReason = $"{ex.GetType().Name}: {ex.Message}";
                    fellBack = true;
                    (nodes, byId) = BuildViaWalker(root, q, maxNodes, maxDepth, timeoutMs, sw);
                }
            }
        }

        var token = $"f{Environment.TickCount64:x}-{Guid.NewGuid().ToString("N")[..6]}";
        var cache = new WindowCache
        {
            Hwnd = hwndLong,
            FrameToken = token,
            CreatedUtc = DateTime.UtcNow,
            Nodes = nodes,
            ById = byId,
            WindowBounds = winBounds
        };
        if (string.IsNullOrEmpty(q))
            _caches[hwndLong] = cache;

        // Track recent frame tokens (including query snapshots) so Resolve by id+frame_token never mismatches
        _tokenCaches[token] = cache;
        _tokenOrder.Enqueue(token);
        while (_tokenOrder.Count > 24 && _tokenOrder.TryDequeue(out var oldToken))
            _tokenCaches.TryRemove(oldToken, out _);

        return (cache, usedSubtree, fellBack);
    }

    // ONE cross-process call for the whole subtree, then a purely local traversal
    // of CachedChildren. Depth-first pre-order, children in natural order.
    private (List<UiNode> Nodes, Dictionary<int, CachedEntry> ById) BuildViaSubtree(
        AutomationElement root, long hwndLong, string q, int maxNodes, int maxDepth, int timeoutMs)
    {
        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        int nextId = 1;

        using (_subtreeCacheRequest.Activate())
        {
            var subtreeSw = Stopwatch.StartNew();
            var cachedRoot = root.GetUpdatedCache(_subtreeCacheRequest);
            subtreeSw.Stop();

            // This call cannot be interrupted by timeoutMs. If it overran, remember the
            // hwnd so later snapshots use the (interruptible) walker instead.
            if (subtreeSw.ElapsedMilliseconds > timeoutMs)
                _subtreeDemoted[hwndLong] = 0;

            var stack = new Stack<(AutomationElement El, int Depth)>(64);
            stack.Push((cachedRoot, 0));

            // No timeoutMs check here: the data is already fetched and CachedChildren
            // traversal is local, so there is nothing cross-process left to bound.
            while (stack.Count > 0 && nodes.Count < maxNodes)
            {
                var (el, depth) = stack.Pop();
                try
                {
                    var uiNode = TryBuildNode(el, depth, q, nextId);
                    if (uiNode != null)
                    {
                        nodes.Add(uiNode);
                        byId[nextId] = new CachedEntry { Node = uiNode, Element = el };
                        nextId++;
                    }

                    if (depth < maxDepth && nodes.Count < maxNodes)
                    {
                        // CachedChildren throws InvalidOperationException when children were
                        // not cached, and is empty for a leaf: both mean "no children here".
                        List<AutomationElement>? children = null;
                        try
                        {
                            children = new List<AutomationElement>(16);
                            foreach (AutomationElement child in el.CachedChildren)
                            {
                                if (children.Count >= 80) break;
                                children.Add(child);
                            }
                        }
                        catch (InvalidOperationException) { }
                        catch (ElementNotAvailableException) { }
                        catch (Exception) { }

                        if (children != null)
                        {
                            for (int i = children.Count - 1; i >= 0; i--)
                                stack.Push((children[i], depth + 1));
                        }
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (Exception) { }
            }
        }

        return (nodes, byId);
    }

    // Original per-element walker: one cross-process call per element via
    // TreeWalker.GetFirstChild/GetNextSibling. Kept as the fallback path.
    private (List<UiNode> Nodes, Dictionary<int, CachedEntry> ById) BuildViaWalker(
        AutomationElement root, string q, int maxNodes, int maxDepth, int timeoutMs, Stopwatch sw)
    {
        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        int nextId = 1;

        var walker = TreeWalker.ControlViewWalker;
        using (_cacheRequest.Activate())
        {
            var stack = new Stack<(AutomationElement El, int Depth)>(64);
            try
            {
                var cachedRoot = root.GetUpdatedCache(_cacheRequest);
                stack.Push((cachedRoot, 0));
            }
            catch
            {
                stack.Push((root, 0));
            }

            while (stack.Count > 0 && nodes.Count < maxNodes && sw.ElapsedMilliseconds < timeoutMs)
            {
                var (el, depth) = stack.Pop();
                try
                {
                    var uiNode = TryBuildNode(el, depth, q, nextId);
                    if (uiNode != null)
                    {
                        nodes.Add(uiNode);
                        byId[nextId] = new CachedEntry { Node = uiNode, Element = el };
                        nextId++;
                    }

                    if (depth < maxDepth && sw.ElapsedMilliseconds < timeoutMs)
                    {
                        var children = new List<AutomationElement>(16);
                        var child = walker.GetFirstChild(el, _cacheRequest);
                        while (child != null && children.Count < 80 && sw.ElapsedMilliseconds < timeoutMs)
                        {
                            children.Add(child);
                            child = walker.GetNextSibling(child, _cacheRequest);
                        }
                        for (int i = children.Count - 1; i >= 0; i--)
                            stack.Push((children[i], depth + 1));
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (Exception) { }
            }
        }

        return (nodes, byId);
    }

    // Shared per-element filtering/UiNode creation for both paths, so they cannot drift.
    // Returns the node (with the candidate id) only when the element is 'interesting'
    // and matches the query; callers assign/commit the id only on a non-null result.
    private static UiNode? TryBuildNode(AutomationElement el, int depth, string q, int id)
    {
        var c = el.Cached;
        var rect = c.BoundingRectangle;
        var role = c.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "Unknown";
        var name = (c.Name ?? string.Empty).Trim();
        var aid = (c.AutomationId ?? string.Empty).Trim();
        bool offscreen = c.IsOffscreen;
        string val = TryGetCachedValue(el);
        bool? isPassword = TryGetBool(el, AutomationElement.IsPasswordProperty, requestCached: true);

        bool validRect = !rect.IsEmpty && !double.IsInfinity(rect.Width) && rect.Width > 0 && rect.Height > 0;
        bool interesting = validRect && !offscreen && (
            depth == 0 ||
            !string.IsNullOrEmpty(name) ||
            !string.IsNullOrEmpty(aid) ||
            role is "Button" or "Edit" or "ComboBox" or "CheckBox" or "RadioButton" or "Hyperlink" or "MenuItem" or "TabItem" or "ListItem" or "Document" or "Slider");

        bool matchesQuery = string.IsNullOrEmpty(q)
            || name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || aid.Contains(q, StringComparison.OrdinalIgnoreCase)
            || role.Contains(q, StringComparison.OrdinalIgnoreCase)
            || val.Contains(q, StringComparison.OrdinalIgnoreCase);

        if (!interesting || !matchesQuery)
            return null;

        return new UiNode
        {
            Id = id,
            Role = role,
            Name = Truncate(name, 140),
            AutomationId = Truncate(aid, 80),
            Value = Truncate(val, 160),
            Bounds = new RectInfo
            {
                X = (int)Math.Round(rect.X),
                Y = (int)Math.Round(rect.Y),
                Width = (int)Math.Round(rect.Width),
                Height = (int)Math.Round(rect.Height)
            },
            Enabled = c.IsEnabled,
            Focusable = c.IsKeyboardFocusable,
            IsPassword = isPassword,
            Offscreen = offscreen,
            Depth = depth
        };
    }

    public CachedEntry? Resolve(long hwndLong, int? id = null, string? name = null, string? role = null, string? automationId = null, string? frameToken = null)
    {
        WindowCache? cache = null;
        bool fromTokenCache = false;
        if (!string.IsNullOrEmpty(frameToken) && _tokenCaches.TryGetValue(frameToken, out var byToken) && byToken.Hwnd == hwndLong)
        {
            cache = byToken;
            fromTokenCache = true;
        }

        if (cache == null && !_caches.TryGetValue(hwndLong, out cache))
        {
            (cache, _, _) = Snapshot(hwndLong, maxNodes: 300, maxDepth: 22, timeoutMs: 1800, forceRefresh: true);
        }

        if (cache == null)
            return null;

        // Numeric-id lookups are served from the cache exactly as-is, at any age:
        // refreshing here would renumber ids and could click the wrong control.
        if (id.HasValue && cache.ById.TryGetValue(id.Value, out var byId))
            return byId;

        if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(role) || !string.IsNullOrEmpty(automationId))
        {
            // Name/role/automationId lookups without a frameToken otherwise read
            // _caches of any age and can return stale coordinates. Refresh first
            // when that cache is older than 300 ms.
            if (string.IsNullOrEmpty(frameToken) && !fromTokenCache)
            {
                var ageMs = (DateTime.UtcNow - cache.CreatedUtc).TotalMilliseconds;
                if (ageMs > 300)
                {
                    (cache, _, _) = Snapshot(hwndLong, maxNodes: 300, maxDepth: 22, timeoutMs: 1800, forceRefresh: true);
                }
            }

            var match = FindInCache(cache, name, role, automationId);
            if (match != null) return match;

            // Refresh once and re-check (deep enough for Chrome/Electron web DOM)
            (cache, _, _) = Snapshot(hwndLong, maxNodes: 400, maxDepth: 24, timeoutMs: 2400, forceRefresh: true);
            return FindInCache(cache, name, role, automationId);
        }
        return null;
    }

    private static CachedEntry? FindInCache(WindowCache cache, string? name, string? role, string? automationId)
    {
        // Exact match first
        foreach (var kv in cache.ById.Values)
        {
            var n = kv.Node;
            if (!string.IsNullOrEmpty(automationId) && !n.AutomationId.Equals(automationId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(role) && !n.Role.Equals(role, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(name) && !n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            return kv;
        }
        // Substring fallback on name
        if (!string.IsNullOrEmpty(name))
        {
            foreach (var kv in cache.ById.Values)
            {
                var n = kv.Node;
                if (!string.IsNullOrEmpty(automationId) && !n.AutomationId.Equals(automationId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(role) && !n.Role.Equals(role, StringComparison.OrdinalIgnoreCase)) continue;
                if (n.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) return kv;
            }
        }
        return null;
    }

    public static bool TryInvoke(AutomationElement el)
    {
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var inv))
            {
                ((InvokePattern)inv).Invoke();
                return true;
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tog))
            {
                ((TogglePattern)tog).Toggle();
                return true;
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sel))
            {
                ((SelectionItemPattern)sel).Select();
                return true;
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var exp))
            {
                var ec = (ExpandCollapsePattern)exp;
                if (ec.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) ec.Expand();
                else ec.Collapse();
                return true;
            }
        }
        catch { }
        return false;
    }

    public static bool TrySetValue(AutomationElement el, string text)
    {
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
            {
                ((ValuePattern)vp).SetValue(text);
                return true;
            }
        }
        catch { }
        return false;
    }

    public void Invalidate(long hwndLong) => _caches.TryRemove(hwndLong, out _);

    /// <summary>Drops every retained window/token cache (idle release for the
    /// 100 MB budget: the daemon holds no UIA cache while idle and resolves
    /// fresh on the next command). In-flight snapshots are unaffected — they
    /// re-add their cache when they finish.</summary>
    public void ClearAll()
    {
        _caches.Clear();
        _tokenCaches.Clear();
        while (_tokenOrder.TryDequeue(out _)) { }
    }

    // Role (ControlType programmatic name minus the "ControlType." prefix)
    // read live: callers pass the focused element, which has no active cache
    // request, so el.Cached would be empty.
    internal static string? RoleOf(AutomationElement el)
    {
        try
        {
            var ct = el.GetCurrentPropertyValue(AutomationElement.ControlTypeProperty) as ControlType;
            return ct?.ProgrammaticName?.Replace("ControlType.", "");
        }
        catch { return null; }
    }

    // Live Name/AutomationId reads (focused elements have no cached request).
    internal static string? NameOf(AutomationElement el)
    {
        try { return el.GetCurrentPropertyValue(AutomationElement.NameProperty) as string; }
        catch { return null; }
    }

    internal static string? AutomationIdOf(AutomationElement el)
    {
        try { return el.GetCurrentPropertyValue(AutomationElement.AutomationIdProperty) as string; }
        catch { return null; }
    }

    // UIA IsPassword read live from the element (the bool behind
    // ValuePattern.Current.IsPassword, exposed here as the element property
    // AutomationElement.IsPasswordProperty). Null when the property cannot
    // be read: the risk gate treats that as unknown and fails closed on
    // input fields.
    internal static bool? ReadIsPassword(AutomationElement el) =>
        TryGetBool(el, AutomationElement.IsPasswordProperty, requestCached: false);

    // The element holding keyboard focus in the process (AutomationElement
    // .FocusedElement). Null when unavailable.
    internal static AutomationElement? FocusedElement()
    {
        try { return AutomationElement.FocusedElement; }
        catch { return null; }
    }

    private static bool? TryGetBool(AutomationElement el, AutomationProperty property, bool requestCached)
    {
        try
        {
            var obj = requestCached
                ? el.GetCachedPropertyValue(property, true)
                : el.GetCurrentPropertyValue(property);
            return obj is bool b ? b : null;
        }
        catch { return null; }
    }

    private static string TryGetCachedValue(AutomationElement el)
    {
        try
        {
            var obj = el.GetCachedPropertyValue(ValuePattern.ValueProperty, true);
            return obj is string s ? s : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
