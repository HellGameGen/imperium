namespace Imperium.Core;

/// <summary>
/// Pure decision logic for detecting a single-instance app hand-off.
/// Launching a second instance of a single-instance app (browser, media
/// player, …) normally hands its arguments to the already-running process and
/// exits: no new top-level window appears, the existing process opens a new
/// tab/window instead (its title changes) and/or brings an existing window to
/// the foreground. WindowManager.LaunchAndFind feeds this helper pre-launch
/// and current window snapshots so the decision is testable without a desktop.
/// </summary>
public static class LaunchHandoff
{
    /// <summary>
    /// Derives the process-image key from an app path or image name, matching
    /// <see cref="WindowInfo.Process"/> (file name without extension, as
    /// returned by QueryFullProcessImageName/Process.ProcessName). Returns
    /// null for shell verbs, URIs and arg-embedded strings: only a clean
    /// executable path/name can identify "the same app" by process name.
    /// </summary>
    public static string? ProcessKey(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return null;
        var trimmed = app.Trim().Trim('"');
        if (trimmed.Length == 0) return null;
        // Only a drive prefix may contain a colon (URIs and shell verbs like
        // "spotify:search:..." are rejected), and the file-name component must
        // be a bare image name (no embedded args, quotes or separators).
        int colon = trimmed.IndexOf(':');
        if (colon >= 0 && (colon != 1 || trimmed.Length < 3 || (trimmed[2] != '\\' && trimmed[2] != '/'))) return null;
        try
        {
            var fileName = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            if (fileName.IndexOfAny(new[] { ':', '\\', '/', ' ', '\t', '\r', '\n', '"' }) >= 0) return null;
            var fn = Path.GetFileNameWithoutExtension(fileName);
            return string.IsNullOrWhiteSpace(fn) ? null : fn;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Selects the EXISTING same-process window a launch handed off to, or
    /// null when the evidence does not prove a hand-off. Fail-closed rules:
    /// <list type="bullet">
    /// <item>the launcher process must have exited (<paramref name="launcherExited"/>)
    /// — a new instance that is still running is opening its own window, so an
    /// older window of the same app changing title/foreground must not be
    /// returned in its place;</item>
    /// <item>only the window that is FOREGROUND now qualifies — background
    /// title churn (a page title update, a media tick, a user editing a
    /// document) is never proof of a hand-off;</item>
    /// <item>brand-new hwnds are excluded: the caller's normal new-window path
    /// owns them;</item>
    /// <item>the window must have become foreground or changed title relative
    /// to the pre-launch snapshot, unless <paramref name="acceptUnchangedForeground"/>
    /// is set for the already-foreground, unchanged-title re-launch case after
    /// a short grace period.</item>
    /// </list>
    /// </summary>
    public static WindowInfo? Find(
        IReadOnlyList<WindowInfo> before,
        IReadOnlyList<WindowInfo> after,
        string? processKey,
        bool launcherExited,
        bool acceptUnchangedForeground = false)
    {
        if (string.IsNullOrWhiteSpace(processKey) || !launcherExited) return null;
        foreach (var w in after)
        {
            if (!w.IsForeground) continue;
            if (!string.Equals(w.Process, processKey, StringComparison.OrdinalIgnoreCase)) continue;
            var prev = before.FirstOrDefault(b => b.Hwnd == w.Hwnd);
            if (prev == null) continue; // new hwnd: handled by the new-window path
            if (!prev.IsForeground) return w; // launch foregrounded an existing window
            if (!string.Equals(prev.Title ?? string.Empty, w.Title ?? string.Empty, StringComparison.Ordinal))
                return w; // existing foreground window gained a tab/title change
            if (acceptUnchangedForeground) return w; // re-launch of the already-open window
        }
        return null;
    }
}
