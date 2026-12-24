using System.Text.Json;
using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// Imperium Linux executor CLI (AT-SPI2 semantic-first). Minimal on purpose:
///
///   imperium-linux snapshot [--app &lt;name&gt;] [--max-nodes N]
///   imperium-linux click --name "&lt;element name&gt;" [--role &lt;lua role&gt;]
///   imperium-linux set-value --name "&lt;element name&gt;" --text "&lt;text&gt;"
///   imperium-linux status
///
/// Every command is an <see cref="ImperiumRequest"/> run through
/// <see cref="LinuxDispatcher"/>, i.e. through the same RiskClassifier +
/// PendingConfirmation gate as Windows. Output is JSON (snake_case, same
/// <see cref="ImperiumDefaults.JsonOptions"/> as the protocol) on stdout;
/// exit code 0 = ok, 1 = refused/error (see "code" in the JSON).
///
/// On a headless machine with no AT-SPI bus, commands that need the desktop
/// answer honestly (code atspi_unavailable / no_desktop_session) instead of
/// hanging — build/gate logic is proven by tests/Imperium.Linux.Tests.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var dispatcher = new LinuxDispatcher();
        var req = ParseArgs(args, out string? usageError);
        if (usageError != null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new ImperiumResponse
            {
                Ok = false,
                Code = "missing_args",
                Error = usageError,
                Message = "Usage: imperium-linux snapshot|click|set-value|status [options]. Lihat --help."
            }, ImperiumDefaults.JsonOptions));
            return 1;
        }

        ImperiumResponse resp;
        try
        {
            resp = dispatcher.Dispatch(req);
        }
        catch (AtSpiClient.AtSpiException ex)
        {
            resp = new ImperiumResponse { Ok = false, Code = ex.Code, Error = ex.Message };
        }
        catch (Exception ex)
        {
            resp = new ImperiumResponse { Ok = false, Code = "error", Error = ex.Message };
        }

        Console.WriteLine(JsonSerializer.Serialize(resp, ImperiumDefaults.JsonOptions));
        return resp.Ok ? 0 : 1;
    }

    private static ImperiumRequest ParseArgs(string[] args, out string? usageError)
    {
        usageError = null;
        string command = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty;
        var req = new ImperiumRequest();

        string? name = null, role = null, text = null, app = null;
        int? maxNodes = null;
        string? localError = null;

        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            string? Next()
            {
                if (i + 1 >= args.Length) { localError ??= $"Argumen '{a}' butuh nilai."; return null; }
                return args[++i];
            }

            switch (a)
            {
                case "--name": name = Next(); break;
                case "--role": role = Next(); break;
                case "--text": text = Next(); break;
                case "--app": app = Next(); break;
                case "--max-nodes":
                    var v = Next();
                    if (v != null && int.TryParse(v, out var n)) maxNodes = n;
                    else localError ??= "--max-nodes harus angka.";
                    break;
                case "--help" or "-h" or "help":
                    usageError = "imperium-linux snapshot [--app NAME] [--max-nodes N] | " +
                                 "click --name NAME [--role ROLE] | set-value --name NAME --text TEXT | status";
                    return req;
                default:
                    localError ??= $"Argumen tidak dikenal: '{a}'.";
                    break;
            }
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
                break;
        }
        return req;
    }
}
