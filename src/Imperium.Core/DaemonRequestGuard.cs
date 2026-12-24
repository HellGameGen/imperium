using System.Security.Cryptography;
using System.Text;

namespace Imperium.Core;

public enum DaemonRequestVerdict
{
    Allow,
    RejectHost,
    RejectOrigin,
    RejectUnauthorized
}

/// <summary>
/// Pure validation of daemon control requests (no IO / Windows dependency,
/// unit-testable on Linux; see tests/Imperium.Risk.Tests).
///
/// Legitimate clients are the local CLI and the stdio MCP server (both use
/// <see cref="ImperiumClient"/>): they send no Origin header, connect to
/// 127.0.0.1:&lt;daemon port&gt;, and authenticate with an
/// "Authorization: Bearer &lt;token&gt;" header. Anything else is rejected:
/// a non-localhost / wrong-port Host (DNS-rebinding-style probing), any
/// Origin header (only browsers send one), or a missing/invalid Bearer
/// token. Query-string tokens are never accepted here — this guard has no
/// query input at all.
/// </summary>
public static class DaemonRequestGuard
{
    // Host must be exactly localhost or 127.0.0.1 (case-insensitive) with
    // exactly the expected port. Userinfo, paths, multiple hosts, or
    // non-numeric ports are rejected outright.
    public static bool IsAllowedHost(string? hostHeader, int expectedPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader) || expectedPort <= 0)
            return false;

        var h = hostHeader.Trim();
        if (h.Any(char.IsWhiteSpace)
            || h.Contains(',')
            || h.Contains('/')
            || h.Contains('\\')
            || h.Contains('@')
            || h.Contains('?')
            || h.Contains('#'))
            return false;

        int colon = h.LastIndexOf(':');
        if (colon <= 0 || colon == h.Length - 1)
            return false;

        var host = h[..colon];
        var portText = h[(colon + 1)..];
        // A ':' inside the host part means an (unbracketed) IPv6 literal or a
        // malformed header; neither is an allowed host.
        if (host.Contains(':'))
            return false;
        if (!portText.All(char.IsDigit)
            || !int.TryParse(portText, out var port)
            || port != expectedPort)
            return false;

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals(ImperiumDefaults.Host, StringComparison.OrdinalIgnoreCase);
    }

    // Browsers always send Origin on cross-origin requests and on WebSocket
    // handshakes; the local CLI/MCP clients never do. Any Origin on a control
    // request therefore means a web page is driving the daemon: reject.
    public static bool HasBrowserOrigin(string? origin) => !string.IsNullOrWhiteSpace(origin);

    // Only the Authorization: Bearer header authenticates. The scheme must be
    // a separate token ("Bearer" alone or "Bearer<token>" does not count).
    public static bool IsAuthorized(string? authorizationHeader, string? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) || string.IsNullOrEmpty(expectedToken))
            return false;

        var header = authorizationHeader.Trim();
        int sep = header.IndexOfAny(new[] { ' ', '\t' });
        if (sep <= 0)
            return false;

        var scheme = header[..sep];
        var presented = header[(sep + 1)..].Trim();
        if (!scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || presented.Length == 0)
            return false;

        var presentedBytes = Encoding.UTF8.GetBytes(presented);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
        return presentedBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes);
    }

    public static DaemonRequestVerdict EvaluateControl(
        string? hostHeader, string? origin, string? authorizationHeader,
        string? expectedToken, int expectedPort)
    {
        if (!IsAllowedHost(hostHeader, expectedPort))
            return DaemonRequestVerdict.RejectHost;
        if (HasBrowserOrigin(origin))
            return DaemonRequestVerdict.RejectOrigin;
        if (!IsAuthorized(authorizationHeader, expectedToken))
            return DaemonRequestVerdict.RejectUnauthorized;
        return DaemonRequestVerdict.Allow;
    }
}
