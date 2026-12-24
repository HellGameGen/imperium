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

    public (bool Allowed, string? Reason) CheckApp(string processName, bool isTextOrKeyInput)
    {
        PolicyConfig p;
        lock (_lock) p = _policy;

        if (_stopped)
            return (false, "Stopped by kill-switch (call resume to continue).");

        if (p.BlockedApps.Any(b => processName.Contains(b, StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is blocked by Imperium policy.");

        if (p.RequireApproval && !p.AllowedApps.Any(a => processName.Contains(a, StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is not approved yet. Call policy approve first.");

        if (isTextOrKeyInput && p.ClickOnlyApps.Any(c => processName.Contains(c, StringComparison.OrdinalIgnoreCase)))
            return (false, $"App '{processName}' is click-only under Imperium policy.");

        return (true, null);
    }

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
