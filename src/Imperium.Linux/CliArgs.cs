using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// CLI argument parsing for imperium-linux, split from Program so the fixture
/// suite can assert parse behavior directly. Rules:
///   * unknown options, missing option values and non-positive --max-nodes
///     are usage errors (never silently dropped);
///   * an option that expects a value never consumes the FOLLOWING option
///     (a token starting with "--" or the short flag "-h"): `click --name
///     --role` is a missing value for --name, not name="--role". Use the
///     inline form `--text=--foo` when a literal value must start with '-';
///   * an option the chosen command does not consume (e.g. --app on click,
///     --text on snapshot) is a usage error, never silently ignored;
///   * registered-but-unimplemented commands pass through to the dispatcher
///     so the shared gate classifies/blocks them fail-closed.
/// </summary>
internal static class LinuxCli
{
    public const string Usage =
        "imperium-linux snapshot [--app NAME] [--max-nodes N] | " +
        "click --name NAME [--role ROLE] | set-value --name NAME --text TEXT | status";

    public static ImperiumRequest Parse(string[] args, out string? usageError, out bool helpRequested)
    {
        usageError = null;
        helpRequested = false;
        string command = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty;
        var req = new ImperiumRequest();
        if (command is "--help" or "-h" or "help")
        {
            // Top-level help (`imperium-linux --help`) is a clean help request,
            // not an unknown command sent through the gate.
            helpRequested = true;
            return req;
        }

        string? name = null, role = null, text = null, app = null;
        int? maxNodes = null;
        string? localError = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 1; i < args.Length; i++)
        {
            string raw = args[i];
            string a = raw;
            string? inlineValue = null;
            if (raw.StartsWith("--", StringComparison.Ordinal))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0)
                {
                    a = raw[..eq];
                    inlineValue = raw[(eq + 1)..];
                }
            }

            // Resolves the value for option `a`: an inline `--opt=value` value
            // is used literally; otherwise the next token is consumed ONLY if
            // it is not itself an option. Missing values are usage errors and
            // never swallow the following option (or a later valid option).
            string? Value()
            {
                if (inlineValue != null)
                {
                    if (inlineValue.Length == 0) { localError ??= $"Argumen '{a}' butuh nilai."; return null; }
                    return inlineValue;
                }
                if (i + 1 >= args.Length) { localError ??= $"Argumen '{a}' butuh nilai."; return null; }
                string next = args[i + 1];
                if (next.StartsWith("--", StringComparison.Ordinal) || next == "-h")
                {
                    localError ??= $"Argumen '{a}' butuh nilai (opsi '{next}' tidak dipakai sebagai nilai; pakai {a}=VALUE untuk nilai yang diawali '-').";
                    return null;
                }
                i++;
                return next;
            }

            switch (a)
            {
                case "--name": seen.Add(a); name = Value(); break;
                case "--role": seen.Add(a); role = Value(); break;
                case "--text": seen.Add(a); text = Value(); break;
                case "--app": seen.Add(a); app = Value(); break;
                case "--max-nodes":
                    seen.Add(a);
                    var v = Value();
                    if (v != null)
                    {
                        if (int.TryParse(v, out var n) && n >= 1) maxNodes = n;
                        else localError ??= "--max-nodes harus angka positif.";
                    }
                    break;
                case "--help" or "-h" or "help":
                    helpRequested = true;
                    return req;
                default:
                    localError ??= $"Argumen tidak dikenal: '{raw}'.";
                    break;
            }
        }

        // Which options each command actually consumes. Pass-through commands
        // (anything else) accept the full set so the dispatcher can gate them.
        string[]? allowed = command switch
        {
            "snapshot" or "observe" => new[] { "--app", "--max-nodes" },
            "click" => new[] { "--name", "--role" },
            "set-value" => new[] { "--name", "--text" },
            "status" or "health" or "ping" => Array.Empty<string>(),
            "" => Array.Empty<string>(),
            _ => null
        };
        if (allowed != null)
        {
            foreach (var opt in seen)
                if (!allowed.Contains(opt))
                    localError ??= $"Argumen '{opt}' tidak dipakai oleh perintah '{(command.Length == 0 ? "(kosong)" : command)}'.";
        }

        if (localError != null)
        {
            usageError = localError;
            return req;
        }

        switch (command)
        {
            case "snapshot" or "observe":
                req.Command = "snapshot";
                req.App = app;
                req.MaxNodes = maxNodes ?? 250;
                break;
            case "click":
                req.Command = "click";
                req.Name = name;
                req.Role = role;
                req.Semantic = true; // AT-SPI Action is semantic-only on Linux
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(role))
                    usageError ??= "click butuh --name (atau --role).";
                break;
            case "set-value":
                req.Command = "set_value";
                req.Name = name;
                req.Text = text;
                if (string.IsNullOrWhiteSpace(name)) usageError ??= "set-value butuh --name.";
                if (text == null) usageError ??= "set-value butuh --text.";
                break;
            case "status" or "health" or "ping":
                req.Command = "status";
                break;
            case "":
                usageError ??= "Perintah kosong. Pakai: snapshot | click | set-value | status.";
                break;
            default:
                // Pass through to the dispatcher: RiskClassifier blocks
                // unknown commands (fail-closed) and the executor answers
                // unsupported_on_linux for registered-but-unimplemented ones.
                req.Command = command;
                req.Name = name;
                req.Role = role;
                req.Text = text;
                req.App = app;
                req.MaxNodes = maxNodes;
                break;
        }
        return req;
    }
}
