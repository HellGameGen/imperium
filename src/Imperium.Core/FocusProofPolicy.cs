namespace Imperium.Core;

/// <summary>
/// Pure focus-identity policy used by the Windows executor before sending
/// input to a focused element. A control is only proven to be the bound target
/// by matching UIA runtime ids (the exact control, or for a ComboBox its
/// proven inner Edit descendant). Labels, role names and unknown identity
/// (no runtime id) never prove focus.
/// </summary>
public static class FocusProofPolicy
{
    public const string RuntimeIdPrefix = "rid=";

    public static string? ValidFocusSignature(string? runtimeId, string? name, string? automationId, string? role)
    {
        if (string.IsNullOrWhiteSpace(runtimeId)) return null;
        if (runtimeId == "none" || runtimeId == "n/a") return null;
        return $"{RuntimeIdPrefix}{runtimeId}|{name}|{automationId}|{role}";
    }

    /// <summary>True only for a signature produced by
    /// <see cref="ValidFocusSignature"/> from a real runtime id.</summary>
    public static bool IsValidFocusIdentity(string? signature) =>
        !string.IsNullOrWhiteSpace(signature)
        && signature.StartsWith(RuntimeIdPrefix, StringComparison.Ordinal)
        && signature.Length > RuntimeIdPrefix.Length;

    /// <summary>True only when runtime ids were comparable and either match
    /// exactly or a proven ComboBox inner-Edit ancestry was established.</summary>
    public static bool ProvesTarget(bool runtimeIdsComparable, bool exactRuntimeIdMatch, bool provenComboBoxAncestor) =>
        runtimeIdsComparable && (exactRuntimeIdMatch || provenComboBoxAncestor);

    /// <summary>
    /// Focus-settle tracker: observes (timestamp, signature) samples and
    /// reports settled only after the SAME non-null signature has held for at
    /// least <see cref="MinStableMs"/>. A null signature (unknown focus)
    /// resets the tracker and is never settled; a change restarts the clock.
    /// </summary>
    public sealed class SettleTracker
    {
        public const int MinStableMs = 90;
        private string? _last;
        private long _sinceMs;
        public bool Settled { get; private set; }

        public bool Observe(string? signature, long nowMs)
        {
            if (string.IsNullOrEmpty(signature))
            {
                _last = null;
                Settled = false;
                return false;
            }
            if (!string.Equals(signature, _last, StringComparison.Ordinal))
            {
                _last = signature;
                _sinceMs = nowMs;
                Settled = false;
                return false;
            }
            Settled = nowMs - _sinceMs >= MinStableMs;
            return Settled;
        }
    }
}
