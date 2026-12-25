using System.Text;
using System.Text.Json;
using Imperium.Core;

namespace Imperium.Cli;

/// <summary>
/// Universal stdio JSON-RPC 2.0 MCP Server compatible with Antigravity, Claude Code,
/// Codex, Cursor, Gemini CLI, Windsurf, and any MCP client. Zero external dependencies.
/// </summary>
internal static class McpServer
{
    private static readonly JsonSerializerOptions McpJsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static async Task RunAsync()
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);

        using var client = new ImperiumClient();
        using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);

        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line == null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                JsonElement? id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : null;
                var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() : null;
                var @params = root.TryGetProperty("params", out var pEl) ? pEl : default;

                // Notifications carry no id
                if (id == null) continue;

                try
                {
                    object result = method switch
                    {
                        "initialize" => new
                        {
                            protocolVersion = "2024-11-05",
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = "imperium", version = ImperiumDefaults.Version }
                        },
                        "ping" => new { },
                        "tools/list" => new { tools = GetToolDefinitions() },
                        "tools/call" => await HandleToolCallAsync(client, @params).ConfigureAwait(false),
                        _ => throw new InvalidOperationException($"Unsupported method: {method}")
                    };

                    WriteMessage(new { jsonrpc = "2.0", id = id.Value, result });
                }
                catch (Exception ex)
                {
                    WriteMessage(new
                    {
                        jsonrpc = "2.0",
                        id = id.Value,
                        error = new { code = -32603, message = ex.Message }
                    });
                }
            }
        }
    }

    private static async Task<object> HandleToolCallAsync(ImperiumClient client, JsonElement @params)
    {
        var toolName = @params.GetProperty("name").GetString() ?? "";
        var args = @params.TryGetProperty("arguments", out var aEl) ? aEl : default;
        var req = MapToolToRequest(toolName, args);
        var resp = await client.SendAsync(req, autoStart: true).ConfigureAwait(false);

        var content = new List<object>();
        if (resp.Image?.Base64 != null && resp.Image.Format is "jpeg" or "png")
        {
            content.Add(new
            {
                type = "image",
                data = resp.Image.Base64,
                mimeType = resp.Image.Format == "png" ? "image/png" : "image/jpeg"
            });
            // Strip huge base64 from text JSON echo
            resp.Image.Base64 = $"[attached:{resp.Image.Bytes} bytes]";
        }

        var json = JsonSerializer.Serialize(resp, ImperiumDefaults.JsonOptions);
        content.Insert(0, new { type = "text", text = json });
        return new { content, isError = !resp.Ok };
    }

    private static ImperiumRequest MapToolToRequest(string name, JsonElement args)
    {
        ImperiumRequest req;
        if (args.ValueKind == JsonValueKind.Object)
        {
            req = JsonSerializer.Deserialize<ImperiumRequest>(args.GetRawText(), ImperiumDefaults.JsonOptions) ?? new ImperiumRequest();
        }
        else
        {
            req = new ImperiumRequest();
        }

        req.Command = name.StartsWith("imperium_", StringComparison.OrdinalIgnoreCase)
            ? name[9..].ToLowerInvariant()
            : name.ToLowerInvariant();
        // Feature 2/3 MCP surface: imperium_find is snapshot+compact under
        // the hood (same mapping as CLI find); snapshot's compact flag and
        // click's diff_after arrive as ordinary JSON fields and are
        // re-stamped here from the tool arguments (view-only flags, same
        // trust level as name/role/query on this localhost session).
        if (req.Command == "find")
        {
            req.Command = "snapshot";
            req.Compact = true;
            req.MaxNodes ??= 3000;
            req.MaxDepth ??= 24;
            req.ForceRefresh ??= true;
        }
        else if (req.Command == "snapshot")
        {
            req.Compact = GetBool(args, "compact");
        }
        if ((req.Command is "click" or "double_click" or "right_click" or "type"
                or "paste" or "set_value" or "key" or "keys")
            && args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("diff_after", out var da)
            && da.ValueKind == JsonValueKind.True)
        {
            req.DiffAfter = true;
        }
        return req;
    }

    private static bool? GetBool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object
        && args.TryGetProperty(name, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static object[] GetToolDefinitions() =>
    [
        Tool("imperium_do", "FASTEST single-shot intent runner (Rp 0/min, 0 extra LLM turns). Runs common Indonesian/English multi-step tasks in ONE call: GitHub repo issues search, open browser sites, create folder on drive, Spotify play/pause/next, open desktop apps.", new
        {
            text = Str("Natural instruction (e.g. 'Buka Chrome ke GitHub repo browser-use issues windows' or 'Buat folder test123 di drive H')"),
            app = Str("Optional default browser (chrome.exe, brave.exe, msedge.exe)")
        }, ["text"]),
        Tool("imperium_status", "Get Imperium daemon state, cursor coordinates, policy, and virtual screen bounds.", new { }),
        Tool("imperium_apps", "List all visible top-level desktop windows with hwnd, process name, title, bounds, and DPI.", new { }),
        Tool("imperium_launch", "Launch an application and return its observed window handle.", new
        {
            app = Str("Executable path or app name (e.g. notepad.exe)"),
            args = Str("Optional launch arguments"),
            timeout_ms = Int("Max wait time in ms (default 8000)")
        }, ["app"]),
        Tool("imperium_focus", "Bring a target window to the foreground.", new
        {
            hwnd = Int("Target window handle"),
            app = Str("Process name or title substring")
        }),
        Tool("imperium_close", "Close a target window.", new
        {
            hwnd = Int("Target window handle"),
            app = Str("Process name or title substring")
        }),
        Tool("imperium_snapshot", "Fast batched UIA accessibility tree + Set-of-Marks element IDs + optional screenshot (default max_depth=22, deep enough for Chrome/Brave/Electron).", new
        {
            hwnd = Int("Target window handle"),
            app = Str("Process name or title substring"),
            query = Str("Optional case-insensitive filter substring"),
            max_nodes = Int("Maximum UI nodes (default 250)"),
            max_depth = Int("Maximum UI tree depth (default 22; 24 with query)"),
            compact = Bool("Compact view (feature 2): return interactive+visible elements as text lines in the 'compact' field instead of the full tree. Combined with role/name/automation_id this is the cheap find path."),
            role = Str("With compact: exact role filter (e.g. Button)"),
            name = Str("With compact: name filter (substring, narrowed to exact when present)"),
            automation_id = Str("With compact: exact AutomationId filter"),
            include_image = Bool("Attach in-memory screenshot"),
            draw_som = Bool("Draw Set-of-Marks numeric badges on screenshot"),
            force_refresh = Bool("Bypass 300ms UIA cache")
        }),
        Tool("imperium_find", "Feature 2 find: wide snapshot (default 3000 nodes, past the 250 cap) filtered to interactive+visible elements, returned as compact text lines (id role name state) in the 'compact' field. Frame token still binds, so ids work with click/set_value. Cheaper than reading a full snapshot to locate one control.", new
        {
            hwnd = Int("Target window handle"),
            app = Str("Process name or title substring"),
            role = Str("Exact role filter, e.g. Button, Edit, ComboBox"),
            name = Str("Name filter (substring; narrowed to exact when present)"),
            automation_id = Str("Exact AutomationId filter"),
            query = Str("Optional case-insensitive snapshot query substring"),
            max_nodes = Int("Maximum UI nodes to scan (default 3000)"),
            max_depth = Int("Maximum UI tree depth (default 24)"),
            timeout_ms = Int("Snapshot timeout ms")
        }),
        Tool("imperium_screenshot", "Capture full screen, window, or region in-memory with dirty-rect diff metadata.", new
        {
            hwnd = Int("Optional window handle"),
            app = Str("Optional app filter"),
            max_width = Int("Resize width cap (default 1280)"),
            quality = Int("JPEG quality 20..100 (default 78)"),
            format = Str("jpeg or png"),
            draw_som = Bool("Overlay Set-of-Marks numeric badges"),
            include_image = Bool("Attach image content (default true)"),
            out_path = Str("Optional path to save image")
        }),
        Tool("imperium_diff", "Ultra-fast tile-based dirty-rect diff against the previous captured frame (~1-4ms).", new
        {
            hwnd = Int("Optional window handle"),
            app = Str("Optional app filter")
        }),
        Tool("imperium_ocr", "Zero-cost local offline Windows OCR on a window or screen region.", new
        {
            hwnd = Int("Optional window handle"),
            app = Str("Optional app filter")
        }),
        Tool("imperium_click", "Click a Set-of-Marks element id, named UI control, or pixel coordinates instantly. wait_target_ms polls locally (max 15000) until a name/role/automation_id target (EXACT name) exists, is enabled and has a rectangle, then clicks that exact element without another model call; more than one exact match returns code=ambiguous_target with no click. expect verifies locally after the click and returns code=expect_failed if unmet; data.expect_already_met=true means the condition already held before the click, so it proves nothing.", new
        {
            hwnd = Int("Window handle"),
            app = Str("App name/title"),
            id = Int("Set-of-Marks element ID from snapshot"),
            frame_token = Str("From the same Windows snapshot; required when id is supplied"),
            name = Str("Control name"),
            role = Str("Control role (e.g. Button)"),
            automation_id = Str("AutomationId"),
            x = Int("Screen X pixel"),
            y = Int("Screen Y pixel"),
            button = Str("left, right, or middle"),
            @double = Bool("Double click"),
            semantic = Bool("Use UIA InvokePattern instead of physical click"),
            settle_ms = Int("Wait ms after click (max 3000)"),
            diff_after = Bool("Feature 3: after the click, wait briefly for the UI to settle and return changed/appeared/gone lines in 'diff_text' (+ fresh frame_token), saving a separate snapshot round trip"),
            include_image = Bool("Return post-action screenshot"),
            return_diff = Bool("Return quick dirty-rect diff"),
            wait_target_ms = Int("For name/role/automation_id targets: poll locally up to this many ms (0..15000) until the element exists, is enabled and has a non-empty rectangle, then click that matched element. Absent = resolve once as before."),
            expect = new { type = "object", description = "Post-action verification polled locally on fresh UIA snapshots (all supplied criteria must match the same node; timeout_ms default 2000, clamp 0..15000). Failure returns ok=false code=expect_failed and the click is never retried.", properties = new { name = Str("Expected node name (exact first, else substring, case-insensitive)"), role = Str("Expected node role (exact, case-insensitive)"), automation_id = Str("Expected AutomationId (exact, case-insensitive)"), value_contains = Str("Substring the node's value must contain (case-insensitive)"), gone = Bool("true = no node may match the other criteria"), timeout_ms = Int("How long to poll for the condition (default 2000, max 15000)") } }
        }),
        Tool("imperium_type", "Type Unicode text directly via SendInput (optionally clicking a target element first). If a target (id/name/role/automation_id) is specified but not found, returns code=target_not_found and types nothing. wait_target_ms polls locally until the target is actionable; expect verifies locally afterwards (code=expect_failed if unmet).", new
        {
            hwnd = Int("Window handle"),
            app = Str("App name/title"),
            id = Int("Optional element ID to focus first"),
            frame_token = Str("From the same Windows snapshot; required when id is supplied"),
            name = Str("Control name to click before typing"),
            role = Str("Control role to click before typing"),
            automation_id = Str("AutomationId to click before typing"),
            text = Str("Text to type"),
            settle_ms = Int("Wait ms after typing"),
            include_image = Bool("Return post-action screenshot"),
            wait_target_ms = Int("For name/role/automation_id targets: poll locally up to this many ms (0..15000) until the element exists, is enabled and has a non-empty rectangle, then type into that matched element. Absent = resolve once as before."),
            expect = new { type = "object", description = "Post-action verification polled locally on fresh UIA snapshots (all supplied criteria must match the same node; timeout_ms default 2000, clamp 0..15000). Failure returns ok=false code=expect_failed and typing is never retried.", properties = new { name = Str("Expected node name (exact first, else substring, case-insensitive)"), role = Str("Expected node role (exact, case-insensitive)"), automation_id = Str("Expected AutomationId (exact, case-insensitive)"), value_contains = Str("Substring the node's value must contain (case-insensitive)"), gone = Bool("true = no node may match the other criteria"), timeout_ms = Int("How long to poll for the condition (default 2000, max 15000)") } }
        }, ["text"]),
        Tool("imperium_paste", "Paste text reliably via clipboard with 3x lock retry and Unicode fallback.", new
        {
            hwnd = Int("Window handle"),
            app = Str("App name/title"),
            text = Str("Text to paste"),
            settle_ms = Int("Wait ms after Ctrl+V (default 140)")
        }, ["text"]),
        Tool("imperium_set_value", "Set text on an editable UI element via UIA ValuePattern with fast fallback. wait_target_ms polls locally until a name/role/automation_id target is actionable (code=ambiguous_target if more than one exact match); expect verifies locally afterwards (code=expect_failed if unmet, value is never re-set).", new
        {
            hwnd = Int("Window handle"),
            app = Str("App name/title"),
            id = Int("Element ID from snapshot"),
            frame_token = Str("From the same Windows snapshot; required when id is supplied"),
            name = Str("Control name"),
            role = Str("Control role (e.g. Edit)"),
            automation_id = Str("AutomationId"),
            text = Str("Value to set"),
            wait_target_ms = Int("For name/role/automation_id targets: poll locally up to this many ms (0..15000) until the element exists, is enabled and has a non-empty rectangle, then set the value on that matched element. Absent = resolve once as before."),
            expect = new { type = "object", description = "Post-action verification polled locally on fresh UIA snapshots (all supplied criteria must match the same node; timeout_ms default 2000, clamp 0..15000). Failure returns ok=false code=expect_failed and the set is never retried.", properties = new { name = Str("Expected node name (exact first, else substring, case-insensitive)"), role = Str("Expected node role (exact, case-insensitive)"), automation_id = Str("Expected AutomationId (exact, case-insensitive)"), value_contains = Str("Substring the node's value must contain (case-insensitive)"), gone = Bool("true = no node may match the other criteria"), timeout_ms = Int("How long to poll for the condition (default 2000, max 15000)") } }
        }, ["text"]),
        Tool("imperium_key", "Send keyboard chords (e.g. 'ctrl+s', 'alt+tab') or timed game bursts ('w:500,none:100').", new
        {
            hwnd = Int("Optional window handle"),
            app = Str("Optional app filter"),
            keys = Str("Key chord or burst sequence")
        }, ["keys"]),
        Tool("imperium_drag", "Drag smoothly along a line or multi-point curve.", new
        {
            x = Int("Start X"),
            y = Int("Start Y"),
            to_x = Int("End X"),
            to_y = Int("End Y"),
            interval_ms = Int("Delay per sub-step in ms (default 4)")
        }),
        Tool("imperium_scroll", "Scroll vertically or horizontally at coordinates.", new
        {
            x = Int("Screen X"),
            y = Int("Screen Y"),
            delta = Int("Vertical wheel notches (negative=down)"),
            delta_x = Int("Horizontal wheel notches")
        }),
        Tool("imperium_batch", "Execute multiple steps in a single daemon call with zero LLM round-trip between steps. Any click/double_click/right_click/type/set_value step may set wait_target_ms (poll locally until its name/role/automation_id target is actionable, max 15000) and any click/type/set_value/key/paste/launch step may set expect {name, role, automation_id, value_contains, gone, timeout_ms} to verify locally after acting; an unmet expect fails that step with code=expect_failed so stop_on_error halts the batch there.", new
        {
            hwnd = Int("Default window handle for steps"),
            app = Str("Default app for steps"),
            stop_on_error = Bool("Stop on first failure (default true)"),
            steps = new { type = "array", description = "Array of Imperium command objects (max 64); per-step wait_target_ms/expect are honoured by the daemon locally" }
        }, ["steps"]),
        Tool("imperium_wait_change", "Wait locally at ~50Hz until screen/window pixels change.", new
        {
            hwnd = Int("Optional window handle"),
            min_change_ratio = Num("Minimum changed tile ratio (default 0.005)"),
            timeout_ms = Int("Timeout in ms (default 10000)")
        }),
        Tool("imperium_wait_stable", "Wait locally until screen stops changing for settle_ms.", new
        {
            hwnd = Int("Optional window handle"),
            settle_ms = Int("Quiet duration ms (default 300)"),
            timeout_ms = Int("Timeout in ms (default 10000)")
        }),
        Tool("imperium_wait_text", "Wait locally until UI text appears or disappears.", new
        {
            hwnd = Int("Window handle"),
            app = Str("App name/title"),
            until_text = Str("Text to wait for"),
            until_gone_text = Str("Text that must disappear"),
            timeout_ms = Int("Timeout in ms (default 15000)")
        }),
        Tool("imperium_burst", "Capture 2-12 rapid frames into one contact-sheet JPEG.", new
        {
            hwnd = Int("Optional window handle"),
            frames = Int("Number of frames (default 6)"),
            interval_ms = Int("Interval ms (default 120)"),
            include_image = Bool("Attach contact sheet")
        }),
        Tool("imperium_overlay", "Control Skydive-style click-through overlay (annotate, highlight, point, caption, som, clear, show, hide).", new
        {
            mode = Str("annotate | highlight | point | caption | som | clear | show | hide | exclude_capture | snapshot"),
            hwnd = Int("Optional target window"),
            id = Int("Optional target element ID"),
            x = Int("Optional X"),
            y = Int("Optional Y"),
            text = Str("Caption or annotation label"),
            color = Str("Hex color e.g. #38BDF8"),
            enabled = Bool("Toggle flag for som/exclude_capture"),
            timeout_ms = Int("TTL in ms"),
            items = new { type = "array", description = "OverlayItem objects for annotate mode" }
        }, ["mode"]),
        Tool("imperium_voice", "Rp 0/min offline local Windows voice TTS (say) or dictation (listen).", new
        {
            mode = Str("say or listen"),
            text = Str("Text to speak for say mode"),
            timeout_ms = Int("Listen timeout in ms")
        }),
        Tool("imperium_pick", "Tier-1 local element picker: the on-device LFM3-1.7B model (separate llama-server, disabled by default — enable with `imperium local on`) chooses which snapshot element matches the instruction, then the daemon clicks it through the SAME risk gate + physical-confirmation overlay as a normal click (a destructive label still needs physical approval). The model must answer {\"id\": N} or {\"id\": null} when nothing matches; a fresh-snapshot binding re-check runs before the click. If the model is down/timeout/invalid, finds no match (no_match), picks an id outside the snapshot (invalid_target), or the snapshot went stale (stale_snapshot), returns an honest error code and clicks NOTHING — never a guessed fallback.", new
        {
            text = Str("Instruction describing the element to click, e.g. 'Save button'"),
            hwnd = Int("Target window handle"),
            app = Str("Process name or title substring"),
            max_nodes = Int("Maximum UI nodes offered to the model (default 250)")
        }, ["text"]),
        Tool("imperium_pending_status", "Query a stored Confirm action by pending_id (status lookup only; cannot approve). Omit pending_id for the currently active pending.", new { pending_id = Str("Pending ID returned by a confirmation_required response") }),
        Tool("imperium_cancel_pending", "Cancel YOUR OWN stored pending by pending_id (abandons the action; executes NOTHING — approve stays physical-only). Requires the pending_id from your confirmation_required reply and, when the pending recorded an agent_id, the same agent_id; another agent's pending returns code=not_owner. Omit pending_id only to cancel the active pending you own.", new { pending_id = Str("Pending ID returned by a confirmation_required response"), agent_id = Str("Your agent_id (must match the one recorded at pending creation; required when the pending has an owner)") }),
        Tool("imperium_stop", "Emergency kill-switch: immediately cancel active actions and release held inputs. NOTE: there is deliberately NO imperium_resume tool — resume is a physical user action via the tray menu only; agent resume requests are Blocked.", new { reason = Str("Optional reason") })
    ];

    private static object Tool(string name, string description, object properties, string[]? required = null) => new
    {
        name,
        description,
        inputSchema = new
        {
            type = "object",
            properties,
            required = required ?? Array.Empty<string>()
        }
    };

    private static object Str(string d) => new { type = "string", description = d };
    private static object Int(string d) => new { type = "integer", description = d };
    private static object Num(string d) => new { type = "number", description = d };
    private static object Bool(string d) => new { type = "boolean", description = d };

    private static void WriteMessage(object msg)
    {
        var json = JsonSerializer.Serialize(msg, McpJsonOptions);
        Console.Out.WriteLine(json);
        Console.Out.Flush();
    }
}
