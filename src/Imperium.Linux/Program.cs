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
/// exit code 0 = ok (or --help), 1 = refused/error (see "code" in the JSON).
///
/// On a headless machine with no AT-SPI bus, commands that need the desktop
/// answer honestly (code atspi_unavailable / no_desktop_session) instead of
/// hanging — build/gate logic is proven by tests/Imperium.Linux.Tests.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var req = LinuxCli.Parse(args, out string? usageError, out bool helpRequested);
        if (helpRequested)
        {
            Console.WriteLine(JsonSerializer.Serialize(new ImperiumResponse
            {
                Ok = true,
                Message = LinuxCli.Usage
            }, ImperiumDefaults.JsonOptions));
            return 0;
        }
        if (usageError != null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new ImperiumResponse
            {
                Ok = false,
                Code = "missing_args",
                Error = usageError,
                Message = "Usage: " + LinuxCli.Usage + ". Lihat --help."
            }, ImperiumDefaults.JsonOptions));
            return 1;
        }

        var dispatcher = new LinuxDispatcher();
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
}
