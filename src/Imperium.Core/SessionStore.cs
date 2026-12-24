using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace Imperium.Core;

public static class SessionStore
{
    public static void EnsureDataDir()
    {
        Directory.CreateDirectory(ImperiumDefaults.DataDir);
    }

    public static string GenerateToken()
    {
        Span<byte> buf = stackalloc byte[24];
        RandomNumberGenerator.Fill(buf);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    public static void SaveSession(SessionInfo session)
    {
        EnsureDataDir();
        var tmp = ImperiumDefaults.SessionFile + ".tmp";
        var json = JsonSerializer.Serialize(session, ImperiumDefaults.JsonOptions);
        File.WriteAllText(tmp, json);
        // Owner-only ACL on the .tmp BEFORE the move, so session.json never
        // appears with inherited (potentially wider) permissions. The read
        // path (LoadSession, used by the same user's CLI/MCP) is unaffected.
        SessionFileAcl.RestrictToCurrentUser(tmp);
        File.Move(tmp, ImperiumDefaults.SessionFile, overwrite: true);
    }

    public static SessionInfo? LoadSession()
    {
        try
        {
            if (!File.Exists(ImperiumDefaults.SessionFile)) return null;
            var json = File.ReadAllText(ImperiumDefaults.SessionFile);
            return JsonSerializer.Deserialize<SessionInfo>(json, ImperiumDefaults.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void DeleteSessionIfOwned(int pid)
    {
        try
        {
            var s = LoadSession();
            if (s != null && s.Pid == pid && File.Exists(ImperiumDefaults.SessionFile))
                File.Delete(ImperiumDefaults.SessionFile);
        }
        catch { }
    }

    public static PolicyConfig LoadPolicy()
    {
        try
        {
            if (!File.Exists(ImperiumDefaults.PolicyFile))
                return new PolicyConfig();
            var json = File.ReadAllText(ImperiumDefaults.PolicyFile);
            return JsonSerializer.Deserialize<PolicyConfig>(json, ImperiumDefaults.JsonOptions) ?? new PolicyConfig();
        }
        catch
        {
            return new PolicyConfig();
        }
    }

    public static void SavePolicy(PolicyConfig policy)
    {
        EnsureDataDir();
        var tmp = ImperiumDefaults.PolicyFile + ".tmp";
        var json = JsonSerializer.Serialize(policy, ImperiumDefaults.JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, ImperiumDefaults.PolicyFile, overwrite: true);
    }
}
