using System.Diagnostics;
using System.Drawing;
using Imperium.Core;
using Imperium.Daemon;
using Button = System.Windows.Forms.Button;
using Form = System.Windows.Forms.Form;
using Label = System.Windows.Forms.Label;
using Panel = System.Windows.Forms.Panel;
using TextBox = System.Windows.Forms.TextBox;

namespace Imperium.Uia.Tests;

// Plain console test exe (no NuGet): creates its own WinForms window on an STA
// thread with a message loop, runs every UIA client call on a separate MTA
// thread, compares the subtree and walker snapshot paths node-for-node, and
// prints median/max timings over 15 runs per path. Exit code != 0 on failure.
internal static class Program
{
    private static int _failures;
    private static int _checks;
    private static int _invokeCount;

    private static Form _form = null!;
    private static Button _moveButton = null!;
    private static readonly ManualResetEventSlim _uiReady = new(false);

    [MTAThread]
    private static int Main()
    {
        var uiThread = new Thread(RunUiThread)
        {
            Name = "WinFormsWindowThread",
            IsBackground = true
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        if (!_uiReady.Wait(TimeSpan.FromSeconds(15)))
        {
            Console.WriteLine("FAIL: WinForms window thread did not become ready");
            return 1;
        }

        long hwnd = _form.Handle.ToInt64();
        Console.WriteLine($"Test window hwnd={hwnd} title='{_form.Text}'");

        int exitCode;
        var testThread = new Thread(() =>
        {
            try
            {
                RunAllTests(hwnd);
            }
            catch (Exception ex)
            {
                _failures++;
                Console.WriteLine($"FAIL: unhandled exception in test thread: {ex}");
            }
        })
        {
            Name = "UiaClientThread",
            IsBackground = true
        };
        testThread.SetApartmentState(ApartmentState.MTA);
        testThread.Start();
        testThread.Join();
        exitCode = _failures == 0 ? 0 : 1;

        try
        {
            _form.Invoke(() => _form.Close());
        }
        catch { }
        uiThread.Join(TimeSpan.FromSeconds(10));

        Console.WriteLine(_failures == 0
            ? $"ALL TESTS PASSED ({_checks} checks)"
            : $"TESTS FAILED: {_failures} failure(s) across {_checks} checks");
        return exitCode;
    }

    private static void RunUiThread()
    {
        _form = BuildTestForm(out _moveButton);
        _form.Shown += (_, _) => _uiReady.Set();
        // Also signal readiness once the handle exists, in case Shown races.
        _form.HandleCreated += (_, _) => _uiReady.Set();
        System.Windows.Forms.Application.Run(_form);
    }

    private static Form BuildTestForm(out Button moveButton)
    {
        var form = new Form
        {
            Text = "ImperiumUiaTestWindow",
            StartPosition = System.Windows.Forms.FormStartPosition.Manual,
            Location = new Point(60, 60),
            Size = new Size(1020, 820)
        };

        var outer = new Panel
        {
            Name = "outerPanel",
            Location = new Point(10, 10),
            Size = new Size(990, 790)
        };
        form.Controls.Add(outer);

        var title = new Label
        {
            Name = "titleLabel",
            Text = "TitleLabel",
            Location = new Point(10, 10),
            Size = new Size(200, 25)
        };
        outer.Controls.Add(title);

        var inner = new Panel
        {
            Name = "innerPanel",
            Location = new Point(10, 50),
            Size = new Size(620, 230)
        };
        outer.Controls.Add(inner);

        var invokeButton = new Button
        {
            Name = "invokeButtonAid",
            Text = "InvokeButton",
            Location = new Point(10, 10),
            Size = new Size(170, 42)
        };
        invokeButton.Click += (_, _) => Interlocked.Increment(ref _invokeCount);
        inner.Controls.Add(invokeButton);

        moveButton = new Button
        {
            Name = "moveButtonAid",
            Text = "MoveButton",
            Location = new Point(200, 10),
            Size = new Size(170, 42)
        };
        inner.Controls.Add(moveButton);

        var disabledButton = new Button
        {
            Name = "disabledButtonAid",
            Text = "DisabledButton",
            Enabled = false,
            Location = new Point(390, 10),
            Size = new Size(170, 42)
        };
        inner.Controls.Add(disabledButton);

        var textBox = new TextBox
        {
            Name = "textBoxAid",
            Text = "HelloValue",
            Location = new Point(10, 70),
            Size = new Size(300, 28)
        };
        inner.Controls.Add(textBox);

        var innerLabel = new Label
        {
            Name = "innerLabel",
            Text = "InnerLabel",
            Location = new Point(10, 115),
            Size = new Size(200, 25)
        };
        inner.Controls.Add(innerLabel);

        // 100 children exercise the first-80-children-per-element cap.
        var many = new Panel
        {
            Name = "manyPanel",
            Location = new Point(10, 300),
            Size = new Size(960, 380)
        };
        outer.Controls.Add(many);
        for (int i = 0; i < 100; i++)
        {
            var child = new Label
            {
                Name = $"manyLabel{i:000}",
                Text = $"ManyChild{i:000}",
                Location = new Point(10 + (i % 10) * 95, 10 + (i / 10) * 36),
                Size = new Size(90, 26)
            };
            many.Controls.Add(child);
        }

        return form;
    }

    private static void RunAllTests(long hwnd)
    {
        // Let the UI peers settle before the first snapshot.
        Thread.Sleep(300);

        var walkerEngine = new UiaEngine();
        var subtreeEngine = new UiaEngine();

        // --- 1. Default snapshot parity (also exercises the 80-child cap) ---
        var (walkerCache, _, walkerUsedSubtree, _) =
            walkerEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
        var (subtreeCache, _, subtreeUsedSubtree, subtreeFellBack) =
            subtreeEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);

        Check(!walkerUsedSubtree, "forced walker path reports UsedSubtree == false");
        Check(subtreeUsedSubtree, "forced subtree path reports UsedSubtree == true");
        Check(!subtreeFellBack,
            $"subtree path did not fall back to walker (reason: {subtreeEngine.LastSubtreeFallbackReason ?? "none"})");
        Check(walkerCache.Nodes.Count > 10,
            $"walker found a non-trivial tree (count={walkerCache.Nodes.Count})");
        Check(subtreeCache.Nodes.Count == walkerCache.Nodes.Count,
            $"subtree node count matches walker (subtree={subtreeCache.Nodes.Count}, walker={walkerCache.Nodes.Count})");
        AssertNodeListsEqual(walkerCache.Nodes, subtreeCache.Nodes, "default snapshot");

        int manyWalker = walkerCache.Nodes.Count(n => n.Name.StartsWith("ManyChild", StringComparison.Ordinal));
        int manySubtree = subtreeCache.Nodes.Count(n => n.Name.StartsWith("ManyChild", StringComparison.Ordinal));
        Check(manyWalker == 80, $"walker emits exactly 80 ManyChild nodes (cap), got {manyWalker}");
        Check(manySubtree == 80, $"subtree emits exactly 80 ManyChild nodes (cap), got {manySubtree}");

        var disabled = subtreeCache.Nodes.FirstOrDefault(n => n.Name == "DisabledButton");
        Check(disabled != null && !disabled.Enabled,
            $"disabled button present and Enabled==false (found={disabled != null})");

        var edit = subtreeCache.Nodes.FirstOrDefault(n => n.Role == "Edit");
        Check(edit != null && edit.Value == "HelloValue",
            $"text box present with value 'HelloValue' (found={edit != null}, value='{edit?.Value}')");

        CheckIdsSequential(subtreeCache.Nodes, "subtree default snapshot");

        // --- 2. Same result with a query ---
        var (walkerQuery, _, _, _) = walkerEngine.SnapshotForTests(
            hwnd, query: "InvokeButton", maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
        var (subtreeQuery, _, _, _) = subtreeEngine.SnapshotForTests(
            hwnd, query: "InvokeButton", maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);
        Check(subtreeQuery.Nodes.Count >= 1, $"query snapshot found InvokeButton (count={subtreeQuery.Nodes.Count})");
        AssertNodeListsEqual(walkerQuery.Nodes, subtreeQuery.Nodes, "query='InvokeButton' snapshot");

        // --- 3. Same result with a small maxNodes ---
        var (walkerSmall, _, _, _) = walkerEngine.SnapshotForTests(
            hwnd, maxNodes: 5, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
        var (subtreeSmall, _, _, _) = subtreeEngine.SnapshotForTests(
            hwnd, maxNodes: 5, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);
        Check(subtreeSmall.Nodes.Count == 5, $"maxNodes=5 snapshot returns 5 nodes, got {subtreeSmall.Nodes.Count}");
        AssertNodeListsEqual(walkerSmall.Nodes, subtreeSmall.Nodes, "maxNodes=5 snapshot");

        // --- 4. Same result with a small maxDepth ---
        var (walkerShallow, _, _, _) = walkerEngine.SnapshotForTests(
            hwnd, maxNodes: 500, maxDepth: 1, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
        var (subtreeShallow, _, _, _) = subtreeEngine.SnapshotForTests(
            hwnd, maxNodes: 500, maxDepth: 1, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);
        Check(subtreeShallow.Nodes.All(n => n.Depth <= 1),
            $"maxDepth=1 snapshot has no node deeper than 1 (maxDepth seen={(subtreeShallow.Nodes.Count == 0 ? -1 : subtreeShallow.Nodes.Max(n => n.Depth))})");
        AssertNodeListsEqual(walkerShallow.Nodes, subtreeShallow.Nodes, "maxDepth=1 snapshot");

        // --- 5. Auto mode uses the subtree path and matches the walker ---
        var autoEngine = new UiaEngine();
        var (autoCache, _, autoUsedSubtree, autoFellBack) =
            autoEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Auto);
        Check(autoUsedSubtree && !autoFellBack, "Auto mode used subtree without fallback");
        AssertNodeListsEqual(walkerCache.Nodes, autoCache.Nodes, "auto (subtree) vs walker snapshot");

        // --- 6. Subtree overrun demotes the hwnd to the walker for later calls ---
        bool demotionProven = false;
        for (int attempt = 0; attempt < 10 && !demotionProven; attempt++)
        {
            var demoteEngine = new UiaEngine();
            demoteEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 0, mode: UiaEngine.SnapshotMode.Auto);
            if (demoteEngine.IsSubtreeDemoted(hwnd))
            {
                var (afterCache, _, afterUsedSubtree, _) = demoteEngine.SnapshotForTests(
                    hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Auto);
                Check(!afterUsedSubtree, "after subtree overrun, Auto mode demotes hwnd to the walker");
                AssertNodeListsEqual(walkerCache.Nodes, afterCache.Nodes, "demoted (walker) vs walker snapshot");
                demotionProven = true;
            }
        }
        Check(demotionProven, "a subtree call exceeding timeoutMs=0 demotes the hwnd (within 10 attempts)");

        // --- 7. TryInvoke works on an element from the subtree path ---
        var invokeNode = subtreeCache.Nodes.FirstOrDefault(n => n.Name == "InvokeButton");
        Check(invokeNode != null, "InvokeButton node found in subtree snapshot");
        if (invokeNode != null)
        {
            var entry = subtreeEngine.Resolve(hwnd, id: invokeNode.Id, frameToken: subtreeCache.FrameToken);
            Check(entry != null, "Resolve by id+frameToken returns the subtree InvokeButton entry");
            if (entry != null)
            {
                Interlocked.Exchange(ref _invokeCount, 0);
                bool invoked = UiaEngine.TryInvoke(entry.Element);
                Check(invoked, "TryInvoke returns true for the subtree InvokeButton element");
                bool fired = false;
                for (int i = 0; i < 40 && !fired; i++)
                {
                    Thread.Sleep(50);
                    fired = Volatile.Read(ref _invokeCount) >= 1;
                }
                Check(fired, $"button Click fired after TryInvoke (count={Volatile.Read(ref _invokeCount)})");
            }
        }

        // --- 8. Resolve by name does not return stale bounds after a move (>300 ms) ---
        var resolveEngine = new UiaEngine();
        var (beforeCache, _, _) = resolveEngine.Snapshot(
            hwnd, maxNodes: 500, timeoutMs: 5000, forceRefresh: true);
        var moveBefore = beforeCache.Nodes.FirstOrDefault(n => n.Name == "MoveButton");
        Check(moveBefore != null, "MoveButton found in pre-move snapshot");
        if (moveBefore != null)
        {
            int oldX = moveBefore.Bounds.X, oldY = moveBefore.Bounds.Y;
            int oldId = moveBefore.Id;

            _form.Invoke(() =>
            {
                _moveButton.Location = new Point(_moveButton.Location.X + 140, _moveButton.Location.Y + 90);
            });
            Thread.Sleep(450); // cache becomes older than 300 ms

            // Ground truth from a fresh walker snapshot on a separate engine.
            var truthEngine = new UiaEngine();
            var (truthCache, _, _, _) = truthEngine.SnapshotForTests(
                hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
            var moveTruth = truthCache.Nodes.FirstOrDefault(n => n.Name == "MoveButton");
            Check(moveTruth != null, "MoveButton found in fresh post-move walker snapshot");
            Check(moveTruth != null && (moveTruth.Bounds.X != oldX || moveTruth.Bounds.Y != oldY),
                $"control actually moved (old=({oldX},{oldY}), new=({moveTruth?.Bounds.X},{moveTruth?.Bounds.Y}))");

            // An unbound id must not be resolved on a different snapshot. A bound id
            // refreshes only the original element, so it gets live geometry without renumbering.
            Check(resolveEngine.Resolve(hwnd, id: oldId) == null, "Numeric id without its frame is refused");
            var byId = resolveEngine.Resolve(hwnd, id: oldId, frameToken: beforeCache.FrameToken);
            Check(byId != null && moveTruth != null && byId.Node.Id == oldId
                  && byId.Node.Bounds.X == moveTruth.Bounds.X && byId.Node.Bounds.Y == moveTruth.Bounds.Y,
                $"Bound id resolves the same element at its new position (got=({byId?.Node.Bounds.X},{byId?.Node.Bounds.Y}))");

            // Name lookup with no frameToken must refresh the >300 ms-old cache first.
            var byName = resolveEngine.Resolve(hwnd, name: "MoveButton");
            Check(byName != null, "Resolve by name returns an entry after the move");
            if (byName != null && moveTruth != null)
            {
                Check(byName.Node.Bounds.X == moveTruth.Bounds.X && byName.Node.Bounds.Y == moveTruth.Bounds.Y
                        && byName.Node.Bounds.Width == moveTruth.Bounds.Width && byName.Node.Bounds.Height == moveTruth.Bounds.Height,
                    $"Resolve by name returns NEW bounds (got=({byName.Node.Bounds.X},{byName.Node.Bounds.Y},{byName.Node.Bounds.Width}x{byName.Node.Bounds.Height}), expected=({moveTruth.Bounds.X},{moveTruth.Bounds.Y},{moveTruth.Bounds.Width}x{moveTruth.Bounds.Height}))");
                Check(byName.Node.Bounds.X != oldX || byName.Node.Bounds.Y != oldY,
                    "Resolve by name bounds differ from the stale pre-move bounds");
            }
        }

        // --- 9. WindowManager.LaunchAndFind single-instance hand-off ---
        RunLaunchAndFindTests();

        // --- 10. Benchmark: median/max of 15 runs per path ---
        RunBenchmark(hwnd);
    }

    private static void RunLaunchAndFindTests()
    {
        WindowInfo W(long hwnd, string proc, string title, bool fg, int w = 800, int h = 600) => new()
        {
            Hwnd = hwnd, Process = proc, Title = title, IsForeground = fg,
            Bounds = new RectInfo { Width = w, Height = h }
        };
        Process QuickExit()
        {
            var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
            { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit(5000);
            return p;
        }
        Process SlowExit() =>
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            { UseShellExecute = false, CreateNoWindow = true })!;

        var before = new List<WindowInfo>
        {
            W(10, "brave", "Old - Brave", false),
            W(20, "brave", "Other - Brave", false),
            W(30, "notepad", "notes - Notepad", true)
        };
        var afterHandoff = new List<WindowInfo>
        {
            W(10, "brave", "Example - Brave", true),
            W(20, "brave", "Other - Brave", false),
            W(30, "notepad", "notes - Notepad", false)
        };

        // 1) Hand-off: launcher exits, an existing same-process window became
        // foreground + changed title, no new hwnd ever appears -> that window
        // is returned instead of burning the full timeout.
        int calls = 0;
        var handoff = WindowManager.LaunchAndFind(@"C:\Program Files\Brave\brave.exe", "https://example.com", 1500,
            _ => QuickExit(),
            _ => ++calls == 1 ? before : afterHandoff,
            _ => Thread.Sleep(5));
        Check(handoff?.Hwnd == 10, $"LaunchAndFind: exited launcher + foreground changed-title existing window = hand-off (hwnd={handoff?.Hwnd})");

        // 2) A brand-new main window is returned by the normal path and wins
        // over an existing-window hand-off candidate.
        calls = 0;
        var newWin = WindowManager.LaunchAndFind("brave.exe", "https://example.com", 1500,
            _ => QuickExit(),
            _ => ++calls == 1 ? before : new List<WindowInfo>
            {
                W(10, "brave", "Example - Brave", true),
                W(40, "brave", "New window - Brave", false)
            },
            _ => Thread.Sleep(5));
        Check(newWin?.Hwnd == 40, $"LaunchAndFind: new hwnd wins over existing-window hand-off (hwnd={newWin?.Hwnd})");

        // 3) Background title churn is not a hand-off: launcher exits, only a
        // background same-process window's title changed, foreground stays on
        // another app -> no hand-off (times out null).
        calls = 0;
        var bg = WindowManager.LaunchAndFind("brave.exe", "https://example.com", 120,
            _ => QuickExit(),
            _ => ++calls == 1 ? before : new List<WindowInfo>
            {
                W(10, "brave", "Old - Brave", false),
                W(20, "brave", "Other title - Brave", false),
                W(30, "notepad", "notes - Notepad", true)
            },
            _ => Thread.Sleep(5));
        Check(bg == null, $"LaunchAndFind: background title change is not returned as hand-off (hwnd={bg?.Hwnd})");

        // 4) Launcher still running: an existing same-process window becoming
        // foreground with a new title is ignored (a real second instance is
        // opening its own window; its new hwnd is what the normal path waits for).
        using var slow = SlowExit();
        try
        {
            calls = 0;
            var stillRunning = WindowManager.LaunchAndFind("brave.exe", "https://example.com", 120,
                _ => slow,
                _ => ++calls == 1 ? before : afterHandoff,
                _ => Thread.Sleep(5));
            Check(stillRunning == null, $"LaunchAndFind: existing-window change ignored while launcher still runs (hwnd={stillRunning?.Hwnd})");
        }
        finally
        {
            try { if (!slow.HasExited) slow.Kill(true); } catch { }
        }
    }

    private static void RunBenchmark(long hwnd)
    {
        var walkerEngine = new UiaEngine();
        var subtreeEngine = new UiaEngine();
        const int runs = 15;

        // Warm up both paths (not timed).
        for (int i = 0; i < 3; i++)
        {
            walkerEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
            subtreeEngine.SnapshotForTests(hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);
        }

        var walkerTimes = new List<double>(runs);
        var subtreeTimes = new List<double>(runs);
        int walkerNodes = 0, subtreeNodes = 0;
        // Interleave the two paths round-by-round so machine-load drift over
        // time cannot systematically favour whichever path runs first.
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            var (walkerCache, _, _, _) = walkerEngine.SnapshotForTests(
                hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Walker);
            sw.Stop();
            walkerTimes.Add(sw.Elapsed.TotalMilliseconds);
            walkerNodes = walkerCache.Nodes.Count;

            sw.Restart();
            var (subtreeCache, _, _, _) = subtreeEngine.SnapshotForTests(
                hwnd, maxNodes: 500, timeoutMs: 5000, mode: UiaEngine.SnapshotMode.Subtree);
            sw.Stop();
            subtreeTimes.Add(sw.Elapsed.TotalMilliseconds);
            subtreeNodes = subtreeCache.Nodes.Count;
        }

        walkerTimes.Sort();
        subtreeTimes.Sort();
        double walkerMedian = Median(walkerTimes), subtreeMedian = Median(subtreeTimes);
        Console.WriteLine(
            $"BENCH walker:  nodes={walkerNodes} median={walkerMedian:F2} ms max={walkerTimes[^1]:F2} ms (runs={runs})");
        Console.WriteLine(
            $"BENCH subtree: nodes={subtreeNodes} median={subtreeMedian:F2} ms max={subtreeTimes[^1]:F2} ms (runs={runs})");
        if (subtreeMedian > 0)
            Console.WriteLine($"BENCH speedup (median): {walkerMedian / subtreeMedian:F2}x");

    }

    private static double Median(List<double> sorted) =>
        sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;

    private static void Check(bool condition, string label)
    {
        _checks++;
        if (condition)
        {
            Console.WriteLine($"PASS: {label}");
        }
        else
        {
            _failures++;
            Console.WriteLine($"FAIL: {label}");
        }
    }

    private static void CheckIdsSequential(List<UiNode> nodes, string context)
    {
        bool ok = true;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Id != i + 1) { ok = false; break; }
        }
        Check(ok, $"{context}: ids are 1..N in visit order (count={nodes.Count})");
    }

    private static void AssertNodeListsEqual(List<UiNode> expected, List<UiNode> actual, string context)
    {
        _checks++;
        if (expected.Count != actual.Count)
        {
            _failures++;
            Console.WriteLine($"FAIL: {context}: count mismatch expected={expected.Count} actual={actual.Count}");
            DumpFirstDifferences(expected, actual);
            return;
        }
        for (int i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            bool same = e.Id == a.Id && e.Role == a.Role && e.Name == a.Name
                && e.AutomationId == a.AutomationId && e.Value == a.Value
                && e.Bounds.X == a.Bounds.X && e.Bounds.Y == a.Bounds.Y
                && e.Bounds.Width == a.Bounds.Width && e.Bounds.Height == a.Bounds.Height
                && e.Enabled == a.Enabled && e.Focusable == a.Focusable && e.Offscreen == a.Offscreen
                && e.Depth == a.Depth;
            if (!same)
            {
                _failures++;
                Console.WriteLine($"FAIL: {context}: node[{i}] differs");
                Console.WriteLine($"  expected: {Describe(e)}");
                Console.WriteLine($"  actual:   {Describe(a)}");
                DumpFirstDifferences(expected, actual);
                return;
            }
        }
        Console.WriteLine($"PASS: {context}: node lists identical ({expected.Count} nodes)");
    }

    private static void DumpFirstDifferences(List<UiNode> expected, List<UiNode> actual)
    {
        int shown = 0;
        int n = Math.Min(expected.Count, actual.Count);
        for (int i = 0; i < n && shown < 5; i++)
        {
            var e = expected[i];
            var a = actual[i];
            if (e.Id != a.Id || e.Role != a.Role || e.Name != a.Name || e.AutomationId != a.AutomationId
                || e.Value != a.Value || e.Bounds.X != a.Bounds.X || e.Bounds.Y != a.Bounds.Y
                || e.Bounds.Width != a.Bounds.Width || e.Bounds.Height != a.Bounds.Height
                || e.Enabled != a.Enabled || e.Focusable != a.Focusable || e.Offscreen != a.Offscreen
                || e.Depth != a.Depth)
            {
                Console.WriteLine($"  diff[{i}] expected: {Describe(e)}");
                Console.WriteLine($"  diff[{i}] actual:   {Describe(a)}");
                shown++;
            }
        }
        if (expected.Count > n)
            Console.WriteLine($"  expected has extra node[{n}]: {Describe(expected[n])}");
        if (actual.Count > n)
            Console.WriteLine($"  actual has extra node[{n}]: {Describe(actual[n])}");
    }

    private static string Describe(UiNode n) =>
        $"Id={n.Id} Role={n.Role} Name='{n.Name}' Aid='{n.AutomationId}' Value='{n.Value}' " +
        $"Bounds=({n.Bounds.X},{n.Bounds.Y},{n.Bounds.Width}x{n.Bounds.Height}) Enabled={n.Enabled} " +
        $"Focusable={n.Focusable} Offscreen={n.Offscreen} Depth={n.Depth}";
}
