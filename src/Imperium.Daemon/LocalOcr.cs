using System.Diagnostics;
using System.Text.Json;
using Imperium.Core;

namespace Imperium.Daemon;

/// <summary>
/// Zero-cost local Windows OCR using built-in WinRT Windows.Media.Ocr (no cloud API fees).
/// Runs on-demand when an agent requests OCR on a frame.
/// </summary>
internal static class LocalOcr
{
    public static (string Text, List<RectText> Lines) RecognizeFile(string imagePath, int originX = 0, int originY = 0)
    {
        var escaped = imagePath.Replace("'", "''");
        var script = $$"""
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine,Windows.Media.Ocr,ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Await($op, $type) { $t = $asTaskGeneric.MakeGenericMethod($type).Invoke($null, @($op)); $t.Wait(); return $t.Result }
$file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync('{{escaped}}')) ([Windows.Storage.StorageFile])
$stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
$decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
$bmp = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
$res = Await ($engine.RecognizeAsync($bmp)) ([Windows.Media.Ocr.OcrResult])
$lines = foreach ($l in $res.Lines) {
  $minX = 99999; $minY = 99999; $maxX = 0; $maxY = 0
  foreach ($w in $l.Words) {
    $r = $w.BoundingRect
    if ($r.X -lt $minX) { $minX = $r.X }
    if ($r.Y -lt $minY) { $minY = $r.Y }
    if (($r.X + $r.Width) -gt $maxX) { $maxX = $r.X + $r.Width }
    if (($r.Y + $r.Height) -gt $maxY) { $maxY = $r.Y + $r.Height }
  }
  [PSCustomObject]@{ text = $l.Text; x = [int]$minX; y = [int]$minY; w = [int]($maxX - $minX); h = [int]($maxY - $minY) }
}
@{ text = $res.Text; lines = @($lines) } | ConvertTo-Json -Compress -Depth 4
""";

        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encoded}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (string.Empty, new List<RectText>());
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(15000);

        if (string.IsNullOrWhiteSpace(stdout)) return (string.Empty, new List<RectText>());
        using var doc = JsonDocument.Parse(stdout.Trim());
        var text = doc.RootElement.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
        var list = new List<RectText>();
        if (doc.RootElement.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                list.Add(new RectText
                {
                    Text = item.GetProperty("text").GetString() ?? "",
                    Bounds = new RectInfo
                    {
                        X = originX + item.GetProperty("x").GetInt32(),
                        Y = originY + item.GetProperty("y").GetInt32(),
                        Width = item.GetProperty("w").GetInt32(),
                        Height = item.GetProperty("h").GetInt32()
                    }
                });
            }
        }
        return (text, list);
    }
}
