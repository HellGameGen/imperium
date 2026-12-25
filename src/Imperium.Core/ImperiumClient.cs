using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Imperium.Core;

public sealed class ImperiumClient : IDisposable
{
    private readonly HttpClient _http;
    private SessionInfo? _session;

    /// <summary>Wall-clock split of the most recent SendAsync call, for the
    /// CLI's opt-in --timing instrumentation line (feature 1). Null until
    /// the first successful round trip. WallMs is measured around the HTTP
    /// send+read; DaemonMs is the daemon-reported ElapsedMs of that same
    /// response (null when the response carried none / failed to parse).
    /// The gap WallMs-DaemonMs is loopback HTTP + JSON + process overhead.
    /// </summary>
    public sealed class CallTiming
    {
        public double WallMs { get; init; }
        public double? DaemonMs { get; init; }
    }

    public CallTiming? LastTiming { get; private set; }

    public ImperiumClient(SessionInfo? session = null, TimeSpan? timeout = null)
    {
        _session = session ?? SessionStore.LoadSession();
        _http = new HttpClient
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(60)
        };
    }

    public SessionInfo? CurrentSession => _session;

    public void RefreshSession()
    {
        _session = SessionStore.LoadSession();
    }

    public async Task<bool> IsAliveAsync(CancellationToken ct = default)
    {
        if (_session == null) RefreshSession();
        if (_session == null) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_session.BaseUrl}/health");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> EnsureDaemonAsync(string? daemonPath = null, int waitMs = 6000, CancellationToken ct = default)
    {
        if (await IsAliveAsync(ct).ConfigureAwait(false))
            return true;

        var exe = daemonPath ?? ResolveDaemonPath();
        if (exe == null || !File.Exists(exe))
            return false;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(psi);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            await Task.Delay(60, ct).ConfigureAwait(false);
            RefreshSession();
            if (await IsAliveAsync(ct).ConfigureAwait(false))
                return true;
        }
        return false;
    }

    public static string? ResolveDaemonPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Imperium.Daemon.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Imperium.Daemon", "bin", "Release", "net10.0-windows", "Imperium.Daemon.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Imperium.Daemon", "bin", "Debug", "net10.0-windows", "Imperium.Daemon.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "daemon", "Imperium.Daemon.exe")),
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    public async Task<ImperiumResponse> SendAsync(ImperiumRequest request, bool autoStart = true, CancellationToken ct = default)
    {
        var callSw = Stopwatch.StartNew();
        if (_session == null) RefreshSession();
        var json = JsonSerializer.Serialize(request, ImperiumDefaults.JsonOptions);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (_session != null)
            {
                try
                {
                    using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_session.BaseUrl}/api/command")
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    };
                    if (!string.IsNullOrEmpty(_session.Token))
                        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.Token);

                    using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
                    if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
                    {
                        RefreshSession();
                        continue;
                    }
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var parsed = JsonSerializer.Deserialize<ImperiumResponse>(body, ImperiumDefaults.JsonOptions)
                        ?? new ImperiumResponse { Ok = false, Code = "invalid_response", Error = body };
                    callSw.Stop();
                    LastTiming = new CallTiming
                    {
                        WallMs = Math.Round(callSw.Elapsed.TotalMilliseconds, 2),
                        DaemonMs = parsed.ElapsedMs > 0 ? Math.Round(parsed.ElapsedMs, 2) : null
                    };
                    return parsed;
                }
                catch (HttpRequestException) when (attempt == 0 && autoStart)
                {
                    // Fall through to daemon auto-start
                }
            }

            if (attempt == 0 && autoStart)
            {
                if (!await EnsureDaemonAsync(ct: ct).ConfigureAwait(false))
                {
                    return new ImperiumResponse
                    {
                        Ok = false,
                        Code = "daemon_unavailable",
                        Error = "Imperium daemon is not running and could not be started."
                    };
                }
                RefreshSession();
                continue;
            }
            break;
        }

        return new ImperiumResponse
        {
            Ok = false,
            Code = "daemon_unavailable",
            Error = "Imperium daemon is not running and could not be started."
        };
    }

    public void Dispose() => _http.Dispose();
}
