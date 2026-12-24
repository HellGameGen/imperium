using System.Diagnostics;

namespace Imperium.Daemon;

/// <summary>
/// Optional Rp 0/minute local voice engine using built-in Windows SAPI (offline TTS + STT).
/// No cloud API keys or per-minute billing.
/// </summary>
internal static class LocalVoice
{
    public static bool Speak(string text, bool wait = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            var voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (voiceType == null) return false;
            dynamic voice = Activator.CreateInstance(voiceType)!;
            voice.Speak(text, wait ? 0 : 1); // 1 = SVSFlagsAsync
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? ListenOnce(int timeoutMs = 8000)
    {
        try
        {
            int sec = Math.Clamp(timeoutMs / 1000, 2, 30);
            var script = $$"""
Add-Type -AssemblyName System.Speech
$rec = New-Object System.Speech.Recognition.SpeechRecognitionEngine
$rec.SetInputToDefaultAudioDevice()
$rec.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
$res = $rec.Recognize([TimeSpan]::FromSeconds({{sec}}))
if ($res) { $res.Text }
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
            if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit((sec + 3) * 1000);
            return string.IsNullOrEmpty(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }
}
