using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Imperium.Core;

/// <summary>
/// Owner-only ACL for the session token file (Windows).
///
/// The token in <c>session.json</c> authenticates every control request to
/// the daemon. This helper replaces the file's DACL with a single rule —
/// the current user (the file owner), full control — so other local users
/// cannot read it. The daemon applies it to the <c>.tmp</c> file before the
/// atomic move in <see cref="SessionStore.SaveSession"/>; the read path
/// (<see cref="SessionStore.LoadSession"/>, same-user CLI/MCP) is untouched
/// and keeps working.
///
/// Runtime guard: this is a no-op on non-Windows (the directory is
/// per-user there). The Windows ACL APIs are marked with
/// <see cref="SupportedOSPlatformAttribute"/> so this file compiles on
/// Linux under <c>EnableWindowsTargeting</c> without analyzer warnings and
/// never executes the Windows-only calls off Windows.
/// </summary>
public static class SessionFileAcl
{
    /// <summary>Restrict <paramref name="path"/> to the current user only.
    /// No-op off Windows; best-effort on Windows (a failure leaves the
    /// inherited ACL in place rather than breaking daemon startup).</summary>
    public static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            RestrictToCurrentUserWindows(path);
        }
        catch
        {
            // Best-effort: never let ACL hardening break session writes.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictToCurrentUserWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User;
        if (owner == null) return;

        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        // Replace (not extend) the DACL: pin the owner to the current user,
        // drop inherited ACEs, remove every non-owner rule, then grant only
        // the owner full control. The same-user CLI/MCP read path is
        // unaffected (it runs as this user).
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var existing = security.GetAccessRules(true, false, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in existing)
        {
            if (!rule.IdentityReference.Equals(owner))
                security.RemoveAccessRule(rule);
        }
        security.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }
}
