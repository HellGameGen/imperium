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
        /// <summary>True only when the traversal exhausted the reachable tree
        /// without hitting the node cap, depth cap, per-parent child cap, or
        /// the walker timeout (QC-E: absence may not be concluded from a
        /// partial/truncated scan).</summary>
        public bool Complete { get; init; }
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
    private readonly object _tokenLock = new();
    // Hwnds whose single subtree call once exceeded timeoutMs. A subtree call
    // cannot be interrupted, so demote those windows to the walker thereafter.
    private readonly ConcurrentDictionary<long, byte> _subtreeDemoted = new();
    private readonly CacheRequest _cacheRequest;
    private readonly CacheRequest _subtreeCacheRequest;

    /// <summary>Reason the most recent subtree attempt fell back to the walker, if any (diagnostics/tests).</summary>
    internal string? LastSubtreeFallbackReason { get; private set; }

    internal bool IsSubtreeDemoted(long hwndLong) => _subtreeDemoted.ContainsKey(hwndLong);

    /// <summary>Nodes of a recently bound frame token (the same bounded
    /// store Resolve uses). Null when the token is unknown/stale/other-window.
    /// Used by the post-action diff as the "before" side without any
    /// cross-call state: the acting request already carries its frame.</summary>
    public List<UiNode>? FrameNodes(string? frameToken, long hwndLong)
    {
        if (string.IsNullOrEmpty(frameToken)) return null;
        if (!_tokenCaches.TryGetValue(frameToken, out var frame)) return null;
        if (frame.Hwnd != hwndLong) return null;
        if (DateTime.UtcNow - frame.CreatedUtc > TimeSpan.FromSeconds(45)) return null;
        return frame.Nodes;
    }

    /// <summary>Drops a scoped frame token once its single dispatch is done.
    /// Fast-sequence steps never reuse a token across steps; releasing it here
    /// keeps at most the in-flight step's frame pinned (bounded memory) while
    /// Resolve(id, token) stays valid for the whole dispatch. Stale queue
    /// entries are ignored by the next TrimTokenCacheLocked.</summary>
    public void ReleaseToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        try { _tokenCaches.TryRemove(token, out _); } catch { }
    }

    /// <summary>Test seam: live frame tokens currently addressable via
    /// Resolve(id, frameToken). Bounded by FrameCachePolicy + ReleaseToken.</summary>
    internal int RetainedTokenCount => _tokenCaches.Count;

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

    /// <summary>Fresh CacheRequest snapshot SCOPED to an optional ancestor
    /// subtree (Round 4 design correction): the one cross-process
    /// GetUpdatedCache is issued on the scope element (not the whole window)
    /// and the local walk only descends inside it. When the scope selector is
    /// absent/ambiguous the walk falls back to the full window (still fresh,
    /// never stale; target matching must still be unique). The frame token is
    /// registered in the bounded token cache so Resolve(id, token) works.</summary>
    public (WindowCache Cache, bool Scoped) SnapshotScoped(
        long hwndLong,
        string? scopeRole,
        string? scopeName,
        string? scopeAutomationId,
        int maxNodes = 3000,
        int maxDepth = 24,
        int timeoutMs = 2500,
        bool retainToken = true)
    {
        var winBounds = WindowManager.GetWindowBounds(new nint(hwndLong));
        AutomationElement? root = AutomationElement.FromHandle(new nint(hwndLong));
        AutomationElement? scopeRoot = root;
        bool scoped = false;
        bool hasScope = !string.IsNullOrWhiteSpace(scopeRole) || !string.IsNullOrWhiteSpace(scopeName) || !string.IsNullOrWhiteSpace(scopeAutomationId);
        if (root != null && hasScope)
        {
            try
            {
                var walker = TreeWalker.ControlViewWalker;
                var stack = new Stack<(AutomationElement El, int Depth)>(64);
                stack.Push((root, 0));
                int visited = 0;
                var found = new List<AutomationElement>(2);
                while (stack.Count > 0 && visited < 600 && found.Count < 2)
                {
                    var (el, depth) = stack.Pop();
                    visited++;
                    string role = "", name = "", aid = "";
                    try
                    {
                        var cur = el.Current;
                        role = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? string.Empty;
                        name = (cur.Name ?? string.Empty).Trim();
                        aid = (cur.AutomationId ?? string.Empty).Trim();
                    }
                    catch { continue; }
                    bool match = (string.IsNullOrWhiteSpace(scopeRole) || string.Equals(role, scopeRole.Trim(), StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrWhiteSpace(scopeAutomationId) || string.Equals(aid, scopeAutomationId.Trim(), StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrWhiteSpace(scopeName) || FastSelectorPolicy.Normalize(name).Contains(scopeName.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match)
                    {
                        found.Add(el);
                        if (found.Count >= 2) break;
                    }
                    if (depth < 14)
                    {
                        try
                        {
                            var children = new List<AutomationElement>(16);
                            var ch = walker.GetFirstChild(el);
                            while (ch != null && children.Count < 120)
                            {
                                children.Add(ch);
                                ch = walker.GetNextSibling(ch);
                            }
                            for (int i = children.Count - 1; i >= 0; i--)
                                stack.Push((children[i], depth + 1));
                        }
                        catch { }
                    }
                }
                if (found.Count == 1)
                {
                    scopeRoot = found[0];
                    scoped = true;
                }
            }
            catch { scoped = false; scopeRoot = root; }
        }

        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        bool complete = false;
        if (scopeRoot != null)
        {
            try
            {
                (nodes, byId, complete) = BuildViaSubtree(scopeRoot, hwndLong, string.Empty, maxNodes, maxDepth, timeoutMs);
            }
            catch
            {
                nodes = new List<UiNode>();
                byId = new Dictionary<int, CachedEntry>();
                complete = false;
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
            WindowBounds = winBounds,
            Complete = complete
        };
        // Scoped frames are token-addressable only; they do not overwrite the
        // window-level name cache `_caches`. Pure predicate checks (waits)
        // pass retainToken:false so they never evict or pin frame snapshots:
        // each wait poll can retain hundreds of nodes, and keeping only the
        // newest poll's frame would let a wait evict the frame of the element
        // it is about to dispatch on (or pin the last wait's tree for 45 s).
        if (retainToken)
        {
            lock (_tokenLock)
            {
                _tokenCaches[token] = cache;
                _tokenOrder.Enqueue(token);
                TrimTokenCacheLocked(DateTime.UtcNow);
            }
        }
        return (cache, scoped);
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
        bool complete = false;

        var root = AutomationElement.FromHandle(new nint(hwndLong));
        if (root != null)
        {
            bool preferWalker = mode == SnapshotMode.Walker
                || (mode == SnapshotMode.Auto && _subtreeDemoted.ContainsKey(hwndLong));

            if (preferWalker)
            {
                (nodes, byId, complete) = BuildViaWalker(root, q, maxNodes, maxDepth, timeoutMs, sw);
            }
            else
            {
                try
                {
                    (nodes, byId, complete) = BuildViaSubtree(root, hwndLong, q, maxNodes, maxDepth, timeoutMs);
                    usedSubtree = true;
                }
                catch (Exception ex)
                {
                    // The one-shot subtree fetch failed: fall back to the old walker for this call.
                    LastSubtreeFallbackReason = $"{ex.GetType().Name}: {ex.Message}";
                    fellBack = true;
                    (nodes, byId, complete) = BuildViaWalker(root, q, maxNodes, maxDepth, timeoutMs, sw);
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
            WindowBounds = winBounds,
            Complete = complete
        };
        if (string.IsNullOrEmpty(q))
            _caches[hwndLong] = cache;

        // Track recent frame tokens (including query snapshots) so Resolve by
        // id+frame_token never mismatches. Retention is strictly bounded by
        // FrameCachePolicy (newest frame always kept; at most 4 frames /
        // 1200 nodes, 45 s TTL): each cached frame pins cached UIA COM
        // elements, and the old 24-frame cap let repeated snapshot→click
        // workloads pin 10-20 MiB of private memory.
        lock (_tokenLock)
        {
            _tokenCaches[token] = cache;
            _tokenOrder.Enqueue(token);
            TrimTokenCacheLocked(DateTime.UtcNow);
        }

        return (cache, usedSubtree, fellBack);
    }

    private void TrimTokenCacheLocked(DateTime nowUtc)
    {
        var entries = new List<(DateTime CreatedUtc, int NodeCount)>(_tokenOrder.Count);
        var tokens = new List<string>(_tokenOrder.Count);
        foreach (var t in _tokenOrder)
        {
            if (!_tokenCaches.TryGetValue(t, out var c)) continue;
            tokens.Add(t);
            entries.Add((c.CreatedUtc, c.Nodes.Count));
        }
        if (tokens.Count == 0) { _tokenOrder.Clear(); return; }
        int evict = FrameCachePolicy.CountEvictions(entries, nowUtc);
        for (int i = 0; i < evict; i++) _tokenCaches.TryRemove(tokens[i], out _);
        // Drop stale queue entries (age-evicted tokens) and rebuild order.
        _tokenOrder.Clear();
        for (int i = evict; i < tokens.Count; i++) _tokenOrder.Enqueue(tokens[i]);
    }

    // ONE cross-process call for the whole subtree, then a purely local traversal
    // of CachedChildren. Depth-first pre-order, children in natural order.
    private (List<UiNode> Nodes, Dictionary<int, CachedEntry> ById, bool Complete) BuildViaSubtree(
        AutomationElement root, long hwndLong, string q, int maxNodes, int maxDepth, int timeoutMs)
    {
        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        bool complete = true;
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
                                if (children.Count >= 80) { complete = false; break; }
                                children.Add(child);
                            }
                        }
                        catch (InvalidOperationException) { }
                        catch (ElementNotAvailableException) { complete = false; }
                        catch (Exception) { complete = false; }

                        if (children != null)
                        {
                            for (int i = children.Count - 1; i >= 0; i--)
                                stack.Push((children[i], depth + 1));
                        }
                    }
                    else if (depth >= maxDepth)
                    {
                        // Depth cap: descendants may exist beyond it, so absence
                        // cannot be proven from this scan (fail-closed).
                        complete = false;
                    }
                }
                catch (ElementNotAvailableException) { }
                catch (Exception) { complete = false; }
            }
            if (stack.Count > 0) complete = false; // node cap stopped the traversal
        }

        return (nodes, byId, complete);
    }

    // Original per-element walker: one cross-process call per element via
    // TreeWalker.GetFirstChild/GetNextSibling. Kept as the fallback path.
    private (List<UiNode> Nodes, Dictionary<int, CachedEntry> ById, bool Complete) BuildViaWalker(
        AutomationElement root, string q, int maxNodes, int maxDepth, int timeoutMs, Stopwatch sw)
    {
        var nodes = new List<UiNode>(Math.Min(maxNodes, 128));
        var byId = new Dictionary<int, CachedEntry>(Math.Min(maxNodes, 128));
        bool complete = true;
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
                        if (child != null) complete = false; // child cap or timeout
                        for (int i = children.Count - 1; i >= 0; i--)
                            stack.Push((children[i], depth + 1));
                    }
                    else if (depth >= maxDepth)
                    {
                        complete = false; // descendants may exist beyond the depth cap
                    }
                }
                catch (ElementNotAvailableException) { complete = false; }
                catch (Exception) { complete = false; }
            }
            if (stack.Count > 0 || sw.ElapsedMilliseconds >= timeoutMs) complete = false;
        }

        return (nodes, byId, complete);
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
        // Never reconstruct a numeric id from a new tree or fall back to a
        // different selector if its frame/id is stale or belongs to another window.
        if (id.HasValue)
        {
            if (string.IsNullOrEmpty(frameToken) || !_tokenCaches.TryGetValue(frameToken, out var frame)
                || frame.Hwnd != hwndLong || DateTime.UtcNow - frame.CreatedUtc > TimeSpan.FromSeconds(45)
                || !frame.ById.TryGetValue(id.Value, out var bound)) return null;
            try
            {
                var live = bound.Element.GetUpdatedCache(_cacheRequest);
                var node = TryBuildNode(live, bound.Node.Depth, string.Empty, id.Value);
                if (node == null || !node.Enabled || node.Bounds.Width <= 0 || node.Bounds.Height <= 0
                    || node.Name != bound.Node.Name || node.Role != bound.Node.Role
                    || node.AutomationId != bound.Node.AutomationId) return null;
                return new CachedEntry { Node = node, Element = live };
            }
            catch (Exception) { return null; }
        }

        if (!_caches.TryGetValue(hwndLong, out var cache))
        {
            (cache, _, _) = Snapshot(hwndLong, maxNodes: 300, maxDepth: 22, timeoutMs: 1800, forceRefresh: true);
        }

        if (cache == null)
            return null;

        if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(role) || !string.IsNullOrEmpty(automationId))
        {
            // Name-based selectors are independent of frame numbering.
            if ((DateTime.UtcNow - cache.CreatedUtc).TotalMilliseconds > 300)
                (cache, _, _) = Snapshot(hwndLong, maxNodes: 300, maxDepth: 22, timeoutMs: 1800, forceRefresh: true);

            var match = FindInCache(cache, name, role, automationId);
            if (match != null) return match;

            // Filter before applying the node cap: Gmail's compose controls
            // often follow hundreds of unrelated inbox nodes.
            (cache, _, _) = Snapshot(hwndLong, query: !string.IsNullOrEmpty(name) ? name : automationId ?? role,
                maxNodes: 400, maxDepth: 24, timeoutMs: 2400, forceRefresh: true);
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

    /// <summary>Release discovery caches between commands, but preserve a
    /// bounded set of recent frames for callers acting on published IDs
    /// (FrameCachePolicy: newest frame always kept; older frames within 4
    /// frames / 1200 nodes and 45 s TTL).</summary>
    public void ReleaseIdleCaches()
    {
        _caches.Clear();
        lock (_tokenLock)
        {
            TrimTokenCacheLocked(DateTime.UtcNow);
        }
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
    /// <summary>UIA runtime id of a live element as a stable string, or null
    /// when the provider does not expose one.</summary>
    internal static string? RuntimeIdOf(AutomationElement el)
    {
        try
        {
            var arr = el.GetRuntimeId();
            if (arr == null || arr.Length == 0) return null;
            return string.Join(",", arr);
        }
        catch { return null; }
    }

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

    /// <summary>True when an element's UIA class name is a dialog class
    /// (Win32 "#32770", WinForms/WPF dialog hosts, Chrome/Electron compose
    /// dialogs surface as Window/Dialog panes). Pure string test.</summary>
    internal static bool IsDialogClassName(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        var c = className.Trim();
        return c.Equals("#32770", StringComparison.OrdinalIgnoreCase)
            || c.Contains("Dialog", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Daemon-filled container context for ONE resolved element
    /// (dialog-safe close gate): walks the ancestor chain and reports
    ///   IsInDialog        — an ancestor (strictly above the element, or
    ///                       the element itself when it IS a dialog pane)
    ///                       is a UIA Window/Dialog whose role is Dialog or
    ///                       whose class name is a dialog class, OR a
    ///                       pane/group named like a dialog container;
    ///   IsTopLevelWindow  — the NEAREST window ancestor is the request's
    ///                       top-level window (the element is a direct
    ///                       descendant of the main window with NO dialog
    ///                       pane between it and the top), true; a dialog
    ///                       ancestor was found BELOW the top, false;
    ///                       null when no window ancestor could be read.
    ///   ContainerRole/Name— nearest dialog-or-window ancestor's role+name.
    /// Fail-closed: any read failure leaves the booleans null (unknown),
    /// and the classifier then Confirms. Bounded walk (64 ancestors,
    /// try/catch per step) so a deep/broken tree cannot hang dispatch.
    /// <paramref name="topHwnd"/> is the request's target window handle
    /// (null when unknown — then IsTopLevelWindow stays null unless a
    /// dialog ancestor proves the element is below the top).</summary>
    internal static (bool? IsInDialog, bool? IsTopLevelWindow, string? Role, string? Name)
        ContainerContext(AutomationElement el, long? topHwnd)
    {
        try
        {
            bool? isInDialog = null;
            bool? isTop = null;
            string? cRole = null, cName = null;
            AutomationElement? cur = el;
            for (int depth = 0; depth < 64 && cur != null; depth++)
            {
                string? role = null, name = null, cls = null;
                nint native = nint.Zero;
                try { role = RoleOf(cur); } catch { }
                try { name = NameOf(cur); } catch { }
                try { cls = cur.GetCurrentPropertyValue(AutomationElement.ClassNameProperty) as string; } catch { }
                try
                {
                    var h = cur.GetCurrentPropertyValue(AutomationElement.NativeWindowHandleProperty);
                    if (h is int hv) native = new nint(hv);
                }
                catch { }

                bool isDialog = string.Equals(role, "Dialog", StringComparison.OrdinalIgnoreCase)
                    || IsDialogClassName(cls);
                bool isWindow = string.Equals(role, "Window", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(role, "Dialog", StringComparison.OrdinalIgnoreCase)
                    || IsDialogClassName(cls);

                if (isDialog && isInDialog == null)
                {
                    isInDialog = true;
                    cRole = role;
                    cName = name;
                    // A dialog ancestor that is NOT the request's top
                    // window proves the element is below the main window.
                    if (topHwnd.HasValue && topHwnd.Value != 0 && native != nint.Zero
                        && native.ToInt64() != topHwnd.Value)
                        isTop = false;
                    else if (topHwnd == null || topHwnd.Value == 0)
                        isTop = false; // dialog pane exists below an unknown top: still a dialog context
                }
                if (isWindow && isTop == null)
                {
                    // Nearest window ancestor reached without passing a
                    // dialog: the element belongs to that window. It is
                    // the top-level window iff it is the request's target
                    // (or no dialog was found at all above the element).
                    if (isInDialog == true)
                    {
                        isTop = false;
                    }
                    else if (topHwnd.HasValue && topHwnd.Value != 0 && native != nint.Zero)
                    {
                        isTop = native.ToInt64() == topHwnd.Value;
                    }
                    else if (isInDialog == null)
                    {
                        // No dialog ancestor and no known top: unknown.
                        isTop = null;
                    }
                    if (isTop != null)
                    {
                        cRole ??= role;
                        cName ??= name;
                        break;
                    }
                    // Keep walking: a higher dialog pane may still exist
                    // (window inside window), bounded by the loop cap.
                    if (isInDialog == null && topHwnd == null)
                    {
                        // Cannot decide top-ness without a top handle and
                        // no dialog found yet: keep looking for a dialog;
                        // if none exists the result stays dialog=false/top=null
                        // (fail-closed Confirm) which is the safe outcome.
                    }
                }
                try { cur = TreeWalker.RawViewWalker.GetParent(cur); }
                catch { break; }
            }
            if (isInDialog == null) isInDialog = false;
            // If we never proved top-ness, leave it null: the classifier
            // requires IsTopLevelWindow==false PLUS IsInDialog==true, so a
            // dialog element with unknown top still fails closed UNLESS a
            // dialog ancestor was found (isInDialog) — in that case the
            // dialog branch above already set isTop=false when the dialog
            // native handle differs from the top or the top is unknown.
            return (isInDialog, isTop, cRole, cName);
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
