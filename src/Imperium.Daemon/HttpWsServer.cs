using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Localhost-only HTTP REST + WebSocket server for universal harness access (sub-3ms IPC).
/// </summary>
internal sealed class HttpWsServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _token;
    private readonly CommandDispatcher _dispatcher;
    private readonly FastCapture _capture;
    private readonly ConcurrentDictionary<Guid, (WebSocket Socket, SemaphoreSlim Lock)> _wsClients = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;

    public int Port { get; }

    public HttpWsServer(int port, string token, CommandDispatcher dispatcher, FastCapture capture)
    {
        Port = port;
        _token = token;
        _dispatcher = dispatcher;
        _capture = capture;
        _listener.Prefixes.Add($"http://{ImperiumDefaults.Host}:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _acceptTask = Task.Run(AcceptLoop);
    }

    public void BroadcastEvent(string eventName, object? payload = null)
    {
        if (_wsClients.IsEmpty) return;
        var json = JsonSerializer.Serialize(new { type = "event", name = eventName, ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), payload }, ImperiumDefaults.JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        foreach (var (id, entry) in _wsClients)
        {
            if (entry.Socket.State != WebSocketState.Open)
            {
                if (_wsClients.TryRemove(id, out var removed))
                    removed.Lock.Dispose();
                continue;
            }
            _ = SendWsSafeAsync(entry.Socket, entry.Lock, bytes, CancellationToken.None);
        }
    }

    private static async Task SendWsSafeAsync(WebSocket ws, SemaphoreSlim sendLock, byte[] bytes, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            try { sendLock.Release(); } catch { }
        }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleContextAsync(ctx));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        var path = req.Url?.AbsolutePath ?? "/";

        try
        {
            if (path == "/health" && req.HttpMethod == "GET")
            {
                // Minimal unauthenticated probe: liveness only, no ids/counts.
                if (!DaemonRequestGuard.IsAllowedHost(req.Headers["Host"], Port)
                    || DaemonRequestGuard.HasBrowserOrigin(req.Headers["Origin"]))
                {
                    await WriteJsonAsync(resp, 403, new { ok = false, code = "forbidden", error = "Request rejected." }).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(resp, 200, new { ok = true }).ConfigureAwait(false);
                return;
            }

            // Control endpoints: localhost Host + correct port, no browser
            // Origin, Authorization: Bearer only (no query-string tokens).
            switch (DaemonRequestGuard.EvaluateControl(
                req.Headers["Host"], req.Headers["Origin"], req.Headers["Authorization"], _token, Port))
            {
                case DaemonRequestVerdict.RejectHost:
                    await WriteJsonAsync(resp, 403, new { ok = false, code = "forbidden", error = "Invalid Host header." }).ConfigureAwait(false);
                    return;
                case DaemonRequestVerdict.RejectOrigin:
                    await WriteJsonAsync(resp, 403, new { ok = false, code = "forbidden", error = "Cross-origin requests are not allowed." }).ConfigureAwait(false);
                    return;
                case DaemonRequestVerdict.RejectUnauthorized:
                    await WriteJsonAsync(resp, 401, new { ok = false, code = "unauthorized", error = "Missing or invalid Bearer token." }).ConfigureAwait(false);
                    return;
            }

            if (path == "/ws" && req.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                await HandleWebSocketAsync(wsCtx.WebSocket).ConfigureAwait(false);
                return;
            }

            if (path == "/api/command" && req.HttpMethod == "POST")
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var cmd = JsonSerializer.Deserialize<ImperiumRequest>(body, ImperiumDefaults.JsonOptions);
                if (cmd == null)
                {
                    await WriteJsonAsync(resp, 400, new ImperiumResponse { Ok = false, Code = "bad_json", Error = "Invalid JSON request body." }).ConfigureAwait(false);
                    return;
                }
                var result = await _dispatcher.DispatchAsync(cmd).ConfigureAwait(false);
                await WriteJsonAsync(resp, result.Ok ? 200 : 400, result).ConfigureAwait(false);
                return;
            }

            if (path == "/api/frame" && req.HttpMethod == "GET")
            {
                int q = int.TryParse(req.QueryString["quality"], out var pq) ? pq : 76;
                int? mw = int.TryParse(req.QueryString["max_width"], out var pmw) ? pmw : 1280;
                long? hwnd = long.TryParse(req.QueryString["hwnd"], out var ph) ? ph : null;
                if (hwnd.HasValue && !NativeMethods.IsWindow(new nint(hwnd.Value)))
                {
                    await WriteJsonAsync(resp, 404, new { ok = false, code = "window_not_found", error = "Invalid window handle." }).ConfigureAwait(false);
                    return;
                }
                var region = hwnd.HasValue ? WindowManager.GetWindowBounds(new nint(hwnd.Value)) : FastCapture.GetVirtualScreenBounds();
                var frame = _capture.CaptureRegion(region, computeDiff: true);
                var (bytes, meta) = FastCapture.EncodeFrame(frame, "jpeg", q, mw, includeBase64: false);
                resp.StatusCode = 200;
                resp.ContentType = "image/jpeg";
                resp.Headers["X-Imperium-Frame-Id"] = meta.FrameId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                resp.Headers["X-Imperium-Changed"] = frame.Diff.Changed ? "true" : "false";
                resp.Headers["X-Imperium-Capture-Ms"] = frame.Diff.CaptureMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                resp.Close();
                return;
            }

            await WriteJsonAsync(resp, 404, new { ok = false, code = "not_found", error = $"Unknown route: {path}" }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(resp, 500, new { ok = false, code = "server_error", error = ex.Message }).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task HandleWebSocketAsync(WebSocket ws)
    {
        var id = Guid.NewGuid();
        var sendLock = new SemaphoreSlim(1, 1);
        _wsClients[id] = (ws, sendLock);
        var buf = new byte[65536];
        try
        {
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, _cts.Token).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                        return;
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                var cmd = JsonSerializer.Deserialize<ImperiumRequest>(text, ImperiumDefaults.JsonOptions);
                ImperiumResponse reply;
                if (cmd == null)
                    reply = new ImperiumResponse { Ok = false, Code = "bad_json", Error = "Invalid JSON message." };
                else
                    reply = await _dispatcher.DispatchAsync(cmd).ConfigureAwait(false);

                var outBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, ImperiumDefaults.JsonOptions));
                await SendWsSafeAsync(ws, sendLock, outBytes, _cts.Token).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            if (_wsClients.TryRemove(id, out var removed))
                removed.Lock.Dispose();
            try { ws.Dispose(); } catch { }
        }
    }

    private static async Task WriteJsonAsync<T>(HttpListenerResponse resp, int statusCode, T obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, ImperiumDefaults.JsonOptions));
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        foreach (var entry in _wsClients.Values)
        {
            try { entry.Socket.Dispose(); } catch { }
            try { entry.Lock.Dispose(); } catch { }
        }
        _wsClients.Clear();
    }
}
