using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Imperium.Core;

/// <summary>
/// Configuration for the Tier-1 local model (LFM3-1.7B via a separate
/// llama-server process, OpenAI-compatible HTTP on 127.0.0.1). The daemon
/// itself NEVER loads a model and stays under its 100 MB budget; it is only
/// an HTTP client. Stored as local-model.json in the Imperium data dir.
/// Default: disabled, until the user runs `imperium local on`.
/// </summary>
public sealed class LocalModelConfig
{
    public const string DefaultModel = "lfm3-1.7b";
    public const string DefaultBaseUrl = "http://127.0.0.1:8080";
    public const int DefaultTimeoutMs = 5000;
    public const string DefaultMode = "nothink";
    public const string ConfigFileName = "local-model.json";

    public bool Enabled { get; set; } = false;
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string Model { get; set; } = DefaultModel;
    public int TimeoutMs { get; set; } = DefaultTimeoutMs;
    /// <summary>Generation mode. Only "nothink" is used: thinking costs
    /// 1.0-1.5 s on the measured PC vs ~58 ms nothink, with no accuracy gain
    /// needed for the strict JSON id answer.</summary>
    public string Mode { get; set; } = DefaultMode;

    /// <summary>Optional bearer key for a llama-server started with
    /// --api-key. Sent as Authorization: Bearer on every local-model
    /// request; never logged or printed. Null/empty = no auth header
    /// (server started without --api-key).</summary>
    public string? ApiKey { get; set; }

    public string NormalizedBaseUrl => NormalizeBaseUrl(BaseUrl);
    public string NormalizedMode => NormalizeMode(Mode);
    public string? NormalizedApiKey =>
        string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim();
    public int ClampedTimeoutMs => TimeoutMs <= 0 ? DefaultTimeoutMs : Math.Clamp(TimeoutMs, 100, 120_000);

    public static string NormalizeBaseUrl(string? url)
    {
        var u = (url ?? string.Empty).Trim().TrimEnd('/');
        return u.Length == 0 ? DefaultBaseUrl : u;
    }

    public static string NormalizeMode(string? mode)
    {
        var m = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return m.Length == 0 ? DefaultMode : m;
    }

    public static LocalModelConfig Defaults() => new();

    /// <summary>Loads local-model.json, or defaults when missing/unreadable.
    /// Fail-open-to-disabled: a corrupt config must never silently enable the
    /// local model.</summary>
    public static LocalModelConfig Load(string? path = null)
    {
        try
        {
            var file = path ?? Path.Combine(ImperiumDefaults.DataDir, ConfigFileName);
            if (!File.Exists(file)) return Defaults();
            var json = File.ReadAllText(file);
            var cfg = JsonSerializer.Deserialize<LocalModelConfig>(json, ImperiumDefaults.JsonOptions);
            return cfg ?? Defaults();
        }
        catch
        {
            return Defaults();
        }
    }

    public void Save(string? path = null)
    {
        var file = path ?? Path.Combine(ImperiumDefaults.DataDir, ConfigFileName);
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, ImperiumDefaults.JsonOptions);
        File.WriteAllText(file, json);
    }
}

/// <summary>One element offered to the local model: only the fields the
/// prompt needs (id, role, name). Bounds/value are never sent.</summary>
public sealed record PickCandidate(int Id, string Role, string Name);

/// <summary>Result of a local pick. On failure <see cref="Code"/> is an honest
/// machine code (local_model_unavailable / local_model_invalid /
/// invalid_target / missing_instruction) and no click is ever implied.</summary>
public sealed record PickResult(bool Ok, int? Id, string? Code, string? Error)
{
    public static PickResult Success(int id) => new(true, id, null, null);
    public static PickResult Failure(string code, string error) => new(false, null, code, error);
}

/// <summary>
/// Pure prompt building + strict answer parsing for Tier-1 element picking.
/// Intentionally dependency-free (no HTTP, no IO) so it is unit-testable
/// anywhere with fake data. Element labels are dirty data: every label is
/// sanitized (control/bidi/template tokens stripped, whitespace collapsed,
/// capped at 80 chars) before it can reach a prompt. The parser is strict:
/// it accepts ONLY {"id": &lt;int&gt;} or {"id": null} (bare, unfenced) and
/// rejects prose, fences, floats, strings, negatives, extra or duplicate
/// fields — anything else is local_model_invalid ({"id":null} is no_match).
/// Membership in the snapshot is validated separately
/// (<see cref="ValidateIdInSnapshot"/>); an out-of-snapshot id is rejected.
/// Before any click, <see cref="VerifyBinding"/> re-checks the picked id
/// against a FRESH snapshot (stale_snapshot on any change).
/// </summary>
public static class PickPrompt
{
    public const int MaxInstructionLength = 500;
    public const int MaxElementNameLength = 80;
    public const int MaxPromptElements = 120;

    public static PickCandidate ToCandidate(UiNode node) => new(
        node.Id,
        SanitizeLabel(node.Role),
        TrimName(node.Name));

    public static List<PickCandidate> ToCandidates(IEnumerable<UiNode> nodes) =>
        (nodes ?? Enumerable.Empty<UiNode>()).Select(ToCandidate).ToList();

    /// <summary>Compact numbered element list: "17: Button \"Save\"".
    /// Unnamed elements still appear (role-only) so the model can pick by
    /// position context only when a name exists elsewhere.</summary>
    public static string BuildElementList(IReadOnlyList<PickCandidate> candidates)
    {
        var sb = new StringBuilder();
        int n = Math.Min(candidates.Count, MaxPromptElements);
        for (int i = 0; i < n; i++)
        {
            var c = candidates[i];
            if (i > 0) sb.Append('\n');
            sb.Append(c.Id).Append(": ");
            // Labels are dirty data even if a caller built the candidate
            // by hand: sanitize at the prompt boundary, always.
            var role = SanitizeLabel(c.Role);
            var name = SanitizeLabel(c.Name);
            if (role.Length > 0) sb.Append(role).Append(' ');
            if (name.Length > 0) sb.Append('"').Append(name).Append('"');
        }
        return sb.ToString();
    }

    /// <summary>Full chat prompt for the pick. n=instruction asks which
    /// numbered element to click; the reply contract is exactly
    /// {"id":&lt;number&gt;} or {"id":null} when no element matches.</summary>
    public static string BuildPrompt(string instruction, IReadOnlyList<PickCandidate> candidates)
    {
        var instr = SanitizeInstruction(instruction);
        return
            "You pick ONE UI element to click.\n" +
            $"Instruction: {instr}\n" +
            "Elements (id: role \"name\"):\n" +
            BuildElementList(candidates) + "\n" +
            "Reply with ONLY this JSON object, nothing else: {\"id\": <number>} or {\"id\": null}\n" +
            "Use an element id from the list exactly as shown. Never invent an id.\n" +
            "If no element matches the instruction, reply {\"id\": null}. Do not guess.";
    }

    public static string SanitizeInstruction(string? instruction)
    {
        var s = (instruction ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= MaxInstructionLength ? s : s[..MaxInstructionLength];
    }

    /// <summary>Strict parse of the model's chat content. Accepts ONLY
    /// the bare JSON object {"id":&lt;non-negative int&gt;} or {"id":null}
    /// (whitespace-padded is fine). Everything else rejects: fences,
    /// prose, arrays, extra/duplicate fields, string/float/negative ids,
    /// trailing junk, missing id. {"id":null} ("no element matches") is
    /// a VALID parse that yields <see cref="PickResult"/> code
    /// no_match via <see cref="TryParsePick"/> — it is never a guess.</summary>
    public static bool TryParseId(string? content, out int id, out string? error)
    {
        id = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(content))
        {
            error = "empty model reply";
            return false;
        }
        var text = content.Trim();

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "reply is not a JSON object";
                return false;
            }
            // Exactly one property named "id": extra fields and duplicate
            // keys are ambiguous model output and must never be guessed.
            int fields = 0;
            JsonElement idEl = default;
            foreach (var prop in root.EnumerateObject())
            {
                fields++;
                if (prop.NameEquals("id")) idEl = prop.Value;
            }
            if (fields == 0)
            {
                error = "reply has no 'id' field";
                return false;
            }
            if (fields != 1)
            {
                error = "reply must have exactly one 'id' field";
                return false;
            }
            if (idEl.ValueKind == JsonValueKind.Null)
            {
                error = "model found no matching element";
                return false;
            }
            if (idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32(out var parsed))
            {
                error = "'id' is not an integer";
                return false;
            }
            if (parsed < 0)
            {
                error = "'id' is negative";
                return false;
            }
            id = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"reply is not valid JSON ({ex.Message})";
            return false;
        }
    }

    /// <summary>Full strict parse: a numeric id, or an explicit
    /// {"id":null} none-match. Failures map to local_model_invalid,
    /// none-match to no_match (honest: the target simply is not among
    /// the offered elements — never a guessed id).</summary>
    public static PickResult TryParsePick(string? content)
    {
        return TryParseId(content, out var id, out var error)
            ? PickResult.Success(id)
            : (error == "model found no matching element"
                ? PickResult.Failure("no_match", "Local model found no matching element ({\"id\": null}). Nothing clicked.")
                : PickResult.Failure("local_model_invalid", $"Local model reply rejected: {error}. Nothing clicked."));
    }

    /// <summary>Validates a parsed id against the snapshot it was picked
    /// from. An id outside the snapshot (hallucinated or stale) is rejected:
    /// no click may ever target an element the snapshot did not contain.</summary>
    public static PickResult ValidateIdInSnapshot(int id, IReadOnlyList<PickCandidate> candidates)
    {
        foreach (var c in candidates)
            if (c.Id == id) return PickResult.Success(id);
        return PickResult.Failure("invalid_target",
            $"Model picked id {id}, which is not in the snapshot ({candidates.Count} elements offered); nothing clicked.");
    }

    /// <summary>Snapshot binding: the identity a picked id had when the
    /// model chose it (window hwnd + sanitized role/name). Before any
    /// click, a FRESH snapshot of the same window must still show the
    /// element with this id carrying the same role/name; anything else
    /// is a stale snapshot and fails with stale_snapshot.</summary>
    public sealed record SnapshotBinding(long Hwnd, int Id, string Role, string Name);

    /// <summary>Builds the binding for a picked candidate in a window.</summary>
    public static SnapshotBinding Bind(long hwnd, PickCandidate candidate) =>
        new(hwnd, candidate.Id, candidate.Role, candidate.Name);

    /// <summary>Stale check (pure): finds the element with the bound id
    /// in a FRESH snapshot and requires the same window, role and name.
    /// Missing id, different role/name, or wrong window => stale_snapshot,
    /// nothing clicked. Sanitization is applied to the fresh values so a
    /// label that only differs by stripped control chars/template tokens
    /// does not spuriously fail, while any real change does.</summary>
    public static PickResult VerifyBinding(SnapshotBinding binding, long freshHwnd, IReadOnlyList<PickCandidate> freshCandidates)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (freshCandidates == null) throw new ArgumentNullException(nameof(freshCandidates));

        if (freshHwnd != binding.Hwnd)
            return PickResult.Failure("stale_snapshot",
                $"Picked element belongs to window {binding.Hwnd}, fresh snapshot is window {freshHwnd}; nothing clicked.");

        foreach (var c in freshCandidates)
        {
            if (c.Id != binding.Id) continue;
            var sameRole = string.Equals(SanitizeLabel(c.Role), binding.Role, StringComparison.Ordinal);
            var sameName = string.Equals(SanitizeLabel(c.Name), binding.Name, StringComparison.Ordinal);
            if (sameRole && sameName) return PickResult.Success(binding.Id);
            return PickResult.Failure("stale_snapshot",
                $"Element id {binding.Id} changed since the pick (was role \"{binding.Role}\" name \"{binding.Name}\", now role \"{SanitizeLabel(c.Role)}\" name \"{SanitizeLabel(c.Name)}\"); nothing clicked.");
        }
        return PickResult.Failure("stale_snapshot",
            $"Element id {binding.Id} is gone from the fresh snapshot; nothing clicked.");
    }

    /// <summary>Dirty-label sanitization. Element labels are attacker-
    /// influenced input (a malicious window can title a button with a
    /// prompt injection), so before ANY label reaches the prompt: strip
    /// control chars and bidi overrides (U+202A-202E, U+2066-2069 — they
    /// visually reorder text), strip chat-template tokens
    /// (&lt;|...|&gt;), collapse newline/CR/tab to spaces, collapse
    /// whitespace runs, trim, and cap at 80 chars. Applied identically
    /// to names and roles, and re-applied when verifying a snapshot
    /// binding, so sanitization differences never look like changes.</summary>
    public static string SanitizeLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return string.Empty;
        var sb = new StringBuilder(label.Length);
        bool lastWasSpace = true; // trims leading whitespace too
        for (int i = 0; i < label.Length; i++)
        {
            char ch = label[i];
            // Chat-template tokens <|...|>: drop the whole token.
            if (ch == '<' && i + 1 < label.Length && label[i + 1] == '|')
            {
                int end = label.IndexOf("|>", i + 2, StringComparison.Ordinal);
                if (end >= 0) { i = end + 1; continue; }
                // Unterminated token: drop the rest rather than leak it.
                break;
            }
            if (char.IsControl(ch)) { ch = ' '; }
            else if (ch is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                        or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                        or '\u200E' or '\u200F' or '\uFEFF')
            {
                continue; // bidi controls / BOM: drop silently
            }
            if (char.IsWhiteSpace(ch))
            {
                if (lastWasSpace) continue;
                sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        var s = sb.ToString().TrimEnd();
        return s.Length <= MaxElementNameLength ? s : s[..MaxElementNameLength];
    }

    private static string TrimName(string? name) => SanitizeLabel(name);
}

/// <summary>Transport seam for the local model: the real implementation is
/// HTTP; tests inject a fake, so all pick logic runs on Linux without a
/// server. Returns the raw assistant content, or throws.</summary>
public interface ILocalModelTransport
{
    Task<string?> ChatAsync(LocalModelConfig config, string prompt, CancellationToken ct = default);
    Task<bool> IsAvailableAsync(LocalModelConfig config, CancellationToken ct = default);
}

/// <summary>
/// OpenAI-compatible HTTP client for a separate llama-server process
/// (POST /v1/chat/completions, GET /health). This is the ONLY place HTTP
/// leaves the process for the local model; the daemon still loads no model
/// weights and stays within its RAM budget. Any transport failure, timeout,
/// non-2xx, or unparsable envelope is surfaced by
/// <see cref="PickAsync"/> as local_model_unavailable/local_model_invalid —
/// never as a guessed click.
/// </summary>
public sealed class LocalModelClient : ILocalModelTransport
{
    private readonly HttpClient _http;

    public LocalModelClient(HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
    }

    /// <summary>Sets Authorization: Bearer when an api_key is configured.
    /// The key itself is never logged or included in any error.</summary>
    public static void ApplyAuth(HttpRequestMessage req, LocalModelConfig config)
    {
        var key = config.NormalizedApiKey;
        if (key != null)
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>The locked output schema: exactly {"id": int|null}, no
    /// other fields. Sent as response_format json_schema so llama.cpp
    /// constrains generation itself; the strict client parser still
    /// rejects anything else (defense in depth, never trust the server).</summary>
    public static Dictionary<string, object?> BuildResponseFormat() => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new Dictionary<string, object?>
        {
            ["name"] = "pick_id",
            ["strict"] = true,
            ["schema"] = new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["properties"] = new Dictionary<string, object?>
                {
                    ["id"] = new Dictionary<string, object?>
                    {
                        ["type"] = new object[] { "integer", "null" },
                        ["minimum"] = 0
                    }
                },
                ["required"] = new object[] { "id" },
                ["additionalProperties"] = false
            }
        }
    };

    public async Task<bool> IsAvailableAsync(LocalModelConfig config, CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(config.ClampedTimeoutMs, 2000)));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{config.NormalizedBaseUrl}/health");
            ApplyAuth(req, config);
            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> ChatAsync(LocalModelConfig config, string prompt, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(config.ClampedTimeoutMs));
        var body = BuildChatBody(config, prompt);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{config.NormalizedBaseUrl}/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        ApplyAuth(req, config);
        using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"local model returned HTTP {(int)resp.StatusCode}");
        var text = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return ExtractContent(text);
    }

    /// <summary>Chat-completions request body. nothink mode: reasoning is
    /// disabled (some builds honor a system-level no-think instruction via
    /// the prompt itself; the strict JSON contract keeps answers short —
    /// measured ~58 ms nothink vs 1.0-1.5 s thinking on the reference PC).
    /// temperature 0 keeps the pick deterministic.</summary>
    public static string BuildChatBody(LocalModelConfig config, string prompt)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["messages"] = new[]
            {
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = prompt }
            },
            ["temperature"] = 0.0,
            ["max_tokens"] = 32,
            ["stream"] = false,
            ["response_format"] = BuildResponseFormat()
        };
        return JsonSerializer.Serialize(payload, ImperiumDefaults.JsonOptions);
    }

    /// <summary>Extracts choices[0].message.content from a chat-completions
    /// envelope. Strict: any other shape is an exception (caller maps it to
    /// local_model_invalid), never a best-effort guess.</summary>
    public static string? ExtractContent(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson))
            throw new InvalidOperationException("empty local model envelope");
        using var doc = JsonDocument.Parse(envelopeJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("local model envelope has no choices");
        var first = choices[0];
        if (!first.TryGetProperty("message", out var message)
            || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("local model choice has no message content");
        return content.GetString();
    }
}

/// <summary>
/// Tier-1 pick orchestration (pure except for the injected transport):
/// instruction + snapshot candidates -> prompt -> transport -> strict parse
/// -> snapshot membership validation. Every failure is a typed
/// <see cref="PickResult"/>; there is deliberately NO fallback path — a dead
/// model, timeout, invalid reply, or out-of-snapshot id fails honestly and
/// clicks nothing.
/// </summary>
public static class LocalPicker
{
    public static async Task<PickResult> PickAsync(
        LocalModelConfig config,
        string? instruction,
        IReadOnlyList<PickCandidate> candidates,
        ILocalModelTransport transport,
        CancellationToken ct = default)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        if (transport == null) throw new ArgumentNullException(nameof(transport));

        if (!config.Enabled)
            return PickResult.Failure("local_model_unavailable",
                "Tier-1 local model is disabled (imperium local on to enable). Nothing clicked.");

        if (string.IsNullOrWhiteSpace(instruction))
            return PickResult.Failure("missing_instruction", "Specify --instruction. Nothing clicked.");

        if (candidates == null || candidates.Count == 0)
            return PickResult.Failure("invalid_target", "Snapshot has no elements to pick from. Nothing clicked.");

        var prompt = PickPrompt.BuildPrompt(instruction, candidates);

        string? content;
        try
        {
            content = await transport.ChatAsync(config, prompt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return PickResult.Failure("local_model_unavailable",
                "Local model timed out or was cancelled. Nothing clicked (no guessed fallback).");
        }
        catch (Exception ex)
        {
            return PickResult.Failure("local_model_unavailable",
                $"Local model unavailable ({ex.Message}). Nothing clicked (no guessed fallback).");
        }

        var parsed = PickPrompt.TryParsePick(content);
        if (!parsed.Ok || !parsed.Id.HasValue)
            return parsed; // local_model_invalid or no_match — nothing clicked

        return PickPrompt.ValidateIdInSnapshot(parsed.Id.Value, candidates);
    }

    /// <summary>Health verdict for `imperium local status`: disabled /
    /// unavailable / available, with the measured-mode facts. Pure except
    /// for the transport probe.</summary>
    public static async Task<(bool Enabled, bool Available, string Detail)> ProbeAsync(
        LocalModelConfig config, ILocalModelTransport transport, CancellationToken ct = default)
    {
        if (!config.Enabled)
            return (false, false, "disabled (imperium local on to enable)");
        bool up = await transport.IsAvailableAsync(config, ct).ConfigureAwait(false);
        return (true, up, up
            ? $"available at {config.NormalizedBaseUrl} (model {config.Model}, mode {config.NormalizedMode})"
            : $"unavailable at {config.NormalizedBaseUrl} — is llama-server running?");
    }
}
