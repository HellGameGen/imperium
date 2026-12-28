using Imperium.Core;

namespace Imperium.Daemon;

internal sealed class PolicyGuard
{
    private readonly object _lock = new();
    private PolicyConfig _policy;
    private volatile bool _stopped;
    private int _actingDepth;
    private CancellationTokenSource _actionCts = new();
    private string _statusMessage = "Ready";

    public PolicyGuard()
    {
        _policy = SessionStore.LoadPolicy();
    }

    public PolicyConfig Policy
    {
        get { lock (_lock) return _policy; }
    }

    public string State => _stopped ? "stopped" : (Volatile.Read(ref _actingDepth) > 0 ? "acting" : "ready");
    public string StatusMessage => _statusMessage;
    public bool IsStopped => _stopped;
    public bool IsActing => Volatile.Read(ref _actingDepth) > 0;

    public void UpdatePolicy(PolicyConfig updated)
    {
        lock (_lock)
        {
            _policy = updated;
            SessionStore.SavePolicy(_policy);
        }
    }

    /// <summary>Test seam: replace the in-memory policy WITHOUT writing
    /// %LOCALAPPDATA%/Imperium/policy.json. Loop/GateAttack tests use this so
    /// a test run never rewrites the user's live policy file (QC finding).</summary>
    internal void SetPolicyInMemory(PolicyConfig updated)
    {
        lock (_lock) _policy = updated;
    }

    public void ApproveApp(string appName)
    {
        lock (_lock)
        {
            if (!_policy.AllowedApps.Any(a => a.Equals(appName, StringComparison.OrdinalIgnoreCase)))
                _policy.AllowedApps.Add(appName);
            _policy.BlockedApps.RemoveAll(a => a.Equals(appName, StringComparison.OrdinalIgnoreCase));
            SessionStore.SavePolicy(_policy);
        }
    }

    public void RevokeApp(string appName)
    {
        lock (_lock)
        {
            _policy.AllowedApps.RemoveAll(a => a.Equals(appName, StringComparison.OrdinalIgnoreCase));
            SessionStore.SavePolicy(_policy);
        }
    }

    public (bool Allowed, string? Reason) CheckApp(string? processName, bool isTextOrKeyInput)
    {
        PolicyConfig p;
        lock (_lock) p = _policy;
        // ONE evaluator, shared with the Linux executor via Core (finding 7):
        // PolicyConfig.EvaluateAppPolicy is the single implementation.
        return p.EvaluateAppPolicy(processName, isTextOrKeyInput, _stopped);
    }

    /// <summary>
    /// Pure policy verdict for a target process name (testable on any OS —
    /// the daemon tests exercise this directly). Unknown/empty process
    /// fail-closes; BlockedApps always refuse; ClickOnlyApps refuse
    /// text/key input only; RequireApproval refuses unlisted apps.
    /// Matching is a case-insensitive substring, same as production.
    /// </summary>
    public static (bool Allowed, string? Reason) EvaluateAppPolicy(PolicyConfig p, string? processName, bool isTextOrKeyInput, bool stopped) =>
        // Delegates to the one Core evaluator (finding 7) so Windows and
        // Linux can never drift; kept for existing test call sites.
        p.EvaluateAppPolicy(processName, isTextOrKeyInput, stopped);

    public CancellationToken BeginAction(string label)
    {
        lock (_lock)
        {
            _actingDepth++;
            _statusMessage = label;
            // While stopped, never hand out a live token: only Resume()
            // (which replaces _actionCts) may make actions runnable again.
            if (_stopped)
                return _actionCts.Token;
            if (_actionCts.IsCancellationRequested)
                _actionCts = new CancellationTokenSource();
            return _actionCts.Token;
        }
    }

    public void EndAction(string? status = null)
    {
        lock (_lock)
        {
            if (_actingDepth > 0) _actingDepth--;
            if (!_stopped && status != null)
                _statusMessage = status;
        }
    }

    public void TriggerStop(string reason = "Stopped by user (Esc)")
    {
        lock (_lock)
        {
            _stopped = true;
            _actingDepth = 0;
            _statusMessage = reason;
            try { _actionCts.Cancel(); } catch { }
        }
        try { InputEngine.ReleaseAll(); } catch { }
    }

    public void Resume()
    {
        lock (_lock)
        {
            _stopped = false;
            _statusMessage = "Ready";
            _actionCts = new CancellationTokenSource();
        }
    }
}
