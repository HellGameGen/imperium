using System.Diagnostics;
using System.Text.RegularExpressions;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Single-shot local intent runner (Rp 0/min, <2ms planning).
/// Lets any agent harness execute multi-step desktop tasks in ONE single round-trip
/// (e.g. "buka chrome ke github, cari repo browser-use, buka tab issues, cari issue windows")
/// instead of burning 30+ seconds across multiple LLM turns.
/// </summary>
internal sealed class FastIntentRunner
{
    private readonly UiaEngine _uia;
    private readonly FastCapture _capture;
    private readonly WatchEngine _watch;
    private readonly OverlayEngine _overlay;
    private readonly PolicyGuard? _policy;

    private static readonly Dictionary<string, string> KnownSites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wikipedia"] = "https://www.wikipedia.org",
        ["youtube"] = "https://www.youtube.com",
        ["yt"] = "https://www.youtube.com",
        ["github"] = "https://github.com",
        ["gmail"] = "https://mail.google.com",
        ["spotify"] = "https://open.spotify.com",
        ["calendar"] = "https://calendar.google.com",
        ["kalender"] = "https://calendar.google.com",
        ["google calendar"] = "https://calendar.google.com",
        ["google kalender"] = "https://calendar.google.com",
        ["google"] = "https://www.google.com",
        ["reddit"] = "https://www.reddit.com",
        ["x"] = "https://x.com",
        ["twitter"] = "https://x.com",
        ["chatgpt"] = "https://chatgpt.com",
        ["docs"] = "https://docs.google.com",
        ["drive"] = "https://drive.google.com"
    };

    private static readonly Dictionary<string, string> KnownApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "chrome.exe",
        ["google chrome"] = "chrome.exe",
        ["brave"] = "brave.exe",
        ["edge"] = "msedge.exe",
        ["notepad"] = "notepad.exe",
        ["explorer"] = "explorer.exe",
        ["file explorer"] = "explorer.exe",
        ["paint"] = "mspaint.exe",
        ["calc"] = "calc.exe",
        ["calculator"] = "calc.exe",
        ["kalkulator"] = "calc.exe",
        ["cmd"] = "cmd.exe",
        ["powershell"] = "powershell.exe",
        ["settings"] = "ms-settings:",
        ["spotify"] = "https://open.spotify.com"
    };

    public FastIntentRunner(UiaEngine uia, FastCapture capture, WatchEngine watch, OverlayEngine overlay, PolicyGuard? policy = null)
    {
        _uia = uia;
        _capture = capture;
        _watch = watch;
        _overlay = overlay;
        _policy = policy;
    }

    // Policy check for the real process a local intent would act on
    // (adversarial B6): folder writes require RequireApproval/BlockedApps to
    // allow the shell process; app/URL opens require the launched browser /
    // target image to be allowed (text-level check: launching is stronger than
    // typing, so ClickOnlyApps also refuses). Null policy fails closed.
    private string? PolicyRefusal(string? processName, bool isTextOrKeyInput)
    {
        if (_policy == null) return "Policy guard unavailable; refusing local intent.";
        var check = _policy.CheckApp(processName, isTextOrKeyInput);
        return check.Allowed ? null : check.Reason;
    }

    public ImperiumResponse Execute(string prompt, string? defaultBrowser = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var raw = (prompt ?? string.Empty).Trim();
        var lower = raw.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(raw))
            return new ImperiumResponse { Ok = false, Code = "missing_text", Error = "Provide 'text' instruction for do command." };

        // 1. GitHub repo issues search (e.g. "buka chrome ke github, cari repo browser-use, buka tab issues, lalu cari issue yang menyebut windows")
        if (lower.Contains("github") && (lower.Contains("repo") || lower.Contains("issue")))
        {
            return RunGitHubIssuesIntent(raw, lower, defaultBrowser, sw, ct);
        }

        // 2. Create folder on drive (e.g. "di drive H buat folder test123" / "create folder foo on drive D")
        var folderMatch = Regex.Match(raw, @"(?:buat|create|bikin)\s+folder\s+([A-Za-z0-9_\-\.\s]+?)\s+(?:di|on|in)\s+(?:drive\s+)?([A-Za-z]):?", RegexOptions.IgnoreCase);
        var folderMatchAlt = Regex.Match(raw, @"(?:di|on|in)\s+(?:drive\s+)?([A-Za-z]):?\s+(?:buat|create|bikin)\s+folder\s+([A-Za-z0-9_\-\.]+)", RegexOptions.IgnoreCase);
        if (folderMatch.Success || folderMatchAlt.Success)
        {
            string drive = (folderMatch.Success ? folderMatch.Groups[2].Value : folderMatchAlt.Groups[1].Value).ToUpperInvariant();
            string name = (folderMatch.Success ? folderMatch.Groups[1].Value : folderMatchAlt.Groups[2].Value).Trim();
            var fullPath = $"{drive}:\\{name}";
            // Directory.CreateDirectory is performed by the daemon process
            // itself; enforce the policy on that acting process before touching
            // the filesystem (BlockedApps=[daemon] or RequireApproval without
            // allowance refuses).
            string actingProc;
            try { actingProc = System.Diagnostics.Process.GetCurrentProcess().ProcessName; }
            catch { actingProc = string.Empty; }
            var folderCheck = PolicyRefusal(actingProc, isTextOrKeyInput: true);
            if (folderCheck != null)
                return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = folderCheck, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
            Directory.CreateDirectory(fullPath);
            var exists = Directory.Exists(fullPath);
            _overlay.SetStatus("READY", $"Created {fullPath}");
            return new ImperiumResponse
            {
                Ok = exists,
                Message = exists ? $"Created folder {fullPath}" : $"Failed to create {fullPath}",
                Data = new() { ["intent"] = "create_folder", ["path"] = fullPath, ["exists"] = exists },
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
            };
        }

        // 3. Spotify play/pause/next in Brave/Chrome: policy on the real
        // browser process before any focus/key input is sent to it.
        if (lower.Contains("spotify") && (lower.Contains("play") || lower.Contains("putar") || lower.Contains("pause") || lower.Contains("jeda") || lower.Contains("next")))
        {
            var spKey = LaunchHandoff.ProcessKey(DetectBrowser(lower, defaultBrowser));
            var spCheck = PolicyRefusal(spKey, isTextOrKeyInput: true);
            if (spCheck != null)
                return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = spCheck, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
            return RunSpotifyIntent(lower, sw, ct);
        }

        // 4. Open browser with one or more known sites/URLs
        if (Regex.IsMatch(lower, @"\b(buka|open|launch|ke)\b"))
        {
            string browser = DetectBrowser(lower, defaultBrowser);
            var urls = ExtractSitesAndUrls(raw);
            if (urls.Count > 0)
            {
                // URL opens focus the browser and inject Ctrl+T / URL / Enter:
                // enforce policy on that browser process before any input.
                var urlCheck = PolicyRefusal(LaunchHandoff.ProcessKey(browser), isTextOrKeyInput: true);
                if (urlCheck != null)
                    return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = urlCheck, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
                var win = OpenUrlsSmart(browser, urls, ct);
                _overlay.SetStatus("READY", $"Opened {urls.Count} tab(s)");
                return new ImperiumResponse
                {
                    Ok = win != null,
                    Window = win,
                    Message = $"Opened {urls.Count} site(s) in {browser}.",
                    Data = new() { ["intent"] = "open_urls", ["browser"] = browser, ["urls"] = urls },
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                };
            }

            // 5. Open a known desktop app
            foreach (var (alias, target) in KnownApps)
            {
                if (Regex.IsMatch(lower, $@"\b{Regex.Escape(alias)}\b"))
                {
                    // Check the actual target image/URI, not the alias, under
                    // policy before launching it. Shell verbs/URIs (ms-settings:)
                    // map to null and are refused by CheckApp; known apps map
                    // to "<exe>" which is what WindowInfo.Process reports.
                    // Unresolved targets (shell verbs / protocol URIs) map to
                    // null and PolicyGuard.CheckApp fails closed; never pass
                    // the raw supplied string as a process name.
                    var key = LaunchHandoff.ProcessKey(target) ?? LaunchHandoff.ProcessKey(target + ".exe");
                    var appCheck = PolicyRefusal(key, isTextOrKeyInput: true);
                    if (appCheck != null)
                        return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = appCheck, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
                    var win = WindowManager.LaunchAndFind(target, null, 8000);
                    return new ImperiumResponse
                    {
                        Ok = win != null,
                        Window = win,
                        Message = win != null ? $"Opened {win.Process} (hwnd={win.Hwnd})." : $"Launched {target}.",
                        Data = new() { ["intent"] = "open_app", ["app"] = target },
                        ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                    };
                }
            }
        }

        return new ImperiumResponse
        {
            Ok = false,
            Code = "no_local_intent_match",
            Error = "No instant local intent matched. Use snapshot/batch/click/launch tools directly.",
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
        };
    }

    private ImperiumResponse RunGitHubIssuesIntent(string raw, string lower, string? defaultBrowser, Stopwatch sw, CancellationToken ct)
    {
        var browser = DetectBrowser(lower, defaultBrowser ?? "chrome.exe");
        var browserCheck = PolicyRefusal(LaunchHandoff.ProcessKey(browser), isTextOrKeyInput: true);
        if (browserCheck != null)
            return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = browserCheck, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };

        // Extract repo name (supports "owner/repo" or "repo <name>")
        string repo = "";
        var slashMatch = Regex.Match(raw, @"\b([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)\b");
        if (slashMatch.Success && !slashMatch.Value.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            repo = slashMatch.Value;
        }
        else
        {
            var repoMatch = Regex.Match(raw, @"repo(?:sitory)?\s+([A-Za-z0-9_.\-]+)", RegexOptions.IgnoreCase);
            if (repoMatch.Success)
            {
                var rname = repoMatch.Groups[1].Value.TrimEnd(',', '.');
                repo = rname.Contains('/') ? rname : $"{rname}/{rname}";
            }
        }

        // Extract issue search term
        string issueQuery = "";
        var qMatch = Regex.Match(raw, @"(?:menyebut|mention(?:ing|s)?|cari\s+issue(?:\s+yang\s+\w+)?|search\s+issues?(?:\s+for)?)\s+([A-Za-z0-9_\-\.\s]+?)(?:[,.;]|$)", RegexOptions.IgnoreCase);
        if (qMatch.Success)
            issueQuery = qMatch.Groups[1].Value.Trim();

        string url;
        if (!string.IsNullOrEmpty(repo))
        {
            var q = string.IsNullOrEmpty(issueQuery)
                ? "is%3Aissue"
                : $"is%3Aissue+{Uri.EscapeDataString(issueQuery)}";
            url = $"https://github.com/{repo}/issues?q={q}";
        }
        else
        {
            var q = string.IsNullOrEmpty(issueQuery) ? "github" : Uri.EscapeDataString(issueQuery);
            url = $"https://github.com/search?q={q}&type=issues";
        }

        var win = OpenUrlsSmart(browser, new[] { url }, ct);

        // Poll quickly (max 3.2s) for matching issue links via deep UIA query
        var foundIssues = new List<Dictionary<string, string>>();
        if (win != null && !string.IsNullOrEmpty(issueQuery))
        {
            var pollSw = Stopwatch.StartNew();
            while (pollSw.ElapsedMilliseconds < 3200 && foundIssues.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                var (cache, _, _) = _uia.Snapshot(win.Hwnd, query: issueQuery, maxNodes: 30, maxDepth: 24, timeoutMs: 900, forceRefresh: true);
                foreach (var n in cache.Nodes)
                {
                    if (n.Role == "Hyperlink" && n.Value.Contains("/issues/", StringComparison.OrdinalIgnoreCase))
                    {
                        foundIssues.Add(new Dictionary<string, string>
                        {
                            ["title"] = n.Name,
                            ["url"] = n.Value
                        });
                    }
                }
                if (foundIssues.Count == 0) Thread.Sleep(180);
            }
        }

        _overlay.SetStatus("READY", $"GitHub ready ({foundIssues.Count} issue)");
        return new ImperiumResponse
        {
            Ok = win != null,
            Window = win,
            Message = $"Opened {url} and found {foundIssues.Count} matching issue link(s).",
            Data = new()
            {
                ["intent"] = "github_issues",
                ["url"] = url,
                ["repo"] = repo,
                ["query"] = issueQuery,
                ["issues"] = foundIssues
            },
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
        };
    }

    private WindowInfo? OpenUrlsSmart(string browser, IReadOnlyList<string> urls, CancellationToken ct)
    {
        var procName = Path.GetFileNameWithoutExtension(browser);
        var existing = WindowManager.ListWindows()
            .Where(w => w.Process.Equals(procName, StringComparison.OrdinalIgnoreCase) && w.Bounds.Width >= 360 && w.Bounds.Height >= 240)
            .OrderByDescending(w => (long)w.Bounds.Width * w.Bounds.Height)
            .FirstOrDefault();

        if (existing != null)
        {
            // QC-A (Round 3): do not type URLs / hotkeys into a window that
            // is not foreground. Foreground success is REQUIRED before any
            // browser input; fail closed with zero input when focus did not
            // take (another app holds foreground, foreground lock, ...).
            bool fgOk = WindowManager.FocusWindow(existing.Hwnd)
                && NativeMethods.GetForegroundWindow().ToInt64() == existing.Hwnd;
            _overlay.SetTargetWindow(existing.Bounds);
            if (!fgOk)
                return null;
            foreach (var u in urls)
            {
                ct.ThrowIfCancellationRequested();
                InputEngine.SendKeysChord("ctrl+t");
                Thread.Sleep(75);
                ct.ThrowIfCancellationRequested();
                InputEngine.TypeUnicode(u);
                ct.ThrowIfCancellationRequested();
                InputEngine.SendKeysChord("enter");
                Thread.Sleep(35);
            }
            return WindowManager.GetWindowInfo(existing.Hwnd) ?? existing;
        }

        var args = string.Join(" ", urls.Select(u => $"\"{u}\""));
        var win = WindowManager.LaunchAndFind(browser, args, 6000);
        if (win != null)
        {
            // Launch already foregrounds a new window, but verify before any
            // future input path relies on it.
            WindowManager.FocusWindow(win.Hwnd);
            _overlay.SetTargetWindow(win.Bounds);
        }
        return win;
    }

    private ImperiumResponse RunSpotifyIntent(string lower, Stopwatch sw, CancellationToken ct)
    {
        var action = lower.Contains("pause") || lower.Contains("jeda") ? "Pause"
                   : lower.Contains("next") ? "Next"
                   : "Play";

        var wins = WindowManager.ListWindows();
        var spWin = wins.FirstOrDefault(w => w.Title.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                 ?? wins.FirstOrDefault(w => w.Process.Equals("brave", StringComparison.OrdinalIgnoreCase) || w.Process.Equals("chrome", StringComparison.OrdinalIgnoreCase));
        if (spWin == null)
            return new ImperiumResponse { Ok = false, Code = "window_not_found", Error = "No Spotify/browser window found." };

        // The window actually found may be Spotify desktop instead of the
        // detected browser: enforce policy on its real process too.
        var realProcCheck = PolicyRefusal(spWin.Process, isTextOrKeyInput: true);
        if (realProcCheck != null)
            return new ImperiumResponse { Ok = false, Code = "policy_blocked", Error = realProcCheck, Window = spWin };

        WindowManager.FocusWindow(spWin.Hwnd);
        var (cache, _, _) = _uia.Snapshot(spWin.Hwnd, query: action, maxNodes: 20, maxDepth: 22, timeoutMs: 1800, forceRefresh: true);
        var btn = cache.Nodes.FirstOrDefault(n => n.Role == "Button" && n.Name.Equals(action, StringComparison.OrdinalIgnoreCase));
        if (btn == null)
            return new ImperiumResponse { Ok = false, Code = "target_not_found", Error = $"Spotify '{action}' button not found.", Window = spWin };

        var entry = _uia.Resolve(spWin.Hwnd, id: btn.Id, frameToken: cache.FrameToken);
        ct.ThrowIfCancellationRequested();
        bool invoked = entry != null && UiaEngine.TryInvoke(entry.Element);
        if (!invoked)
            InputEngine.Click(btn.Bounds.CenterX, btn.Bounds.CenterY);

        _overlay.MoveGhostCursor(btn.Bounds.CenterX, btn.Bounds.CenterY, ripple: true);
        _overlay.SetStatus("READY", $"Spotify {action}");
        return new ImperiumResponse
        {
            Ok = true,
            Window = spWin,
            Message = $"Triggered Spotify {action}.",
            Data = new() { ["intent"] = "spotify", ["action"] = action },
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
        };
    }

    private static string DetectBrowser(string lower, string? fallback)
    {
        if (lower.Contains("brave")) return "brave.exe";
        if (lower.Contains("edge")) return "msedge.exe";
        if (lower.Contains("chrome")) return "chrome.exe";
        return fallback ?? "chrome.exe";
    }

    private static List<string> ExtractSitesAndUrls(string raw)
    {
        var results = new List<string>();
        var urlMatches = Regex.Matches(raw, @"https?://[^\s,;]+", RegexOptions.IgnoreCase);
        foreach (Match m in urlMatches)
            results.Add(m.Value);

        var lower = raw.ToLowerInvariant();
        foreach (var (name, url) in KnownSites)
        {
            if (Regex.IsMatch(lower, $@"\b{Regex.Escape(name)}\b") && !results.Contains(url, StringComparer.OrdinalIgnoreCase))
                results.Add(url);
        }
        return results;
    }
}
