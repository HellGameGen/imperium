# Disposable Windows gate demo. "Send" only changes a counter in this window.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -WarningAction SilentlyContinue -ReferencedAssemblies System.Windows.Forms.dll -TypeDefinition @'
public sealed class ImperiumDemoWindow : System.Windows.Forms.Form
{
    protected override bool ShowWithoutActivation { get { return true; } }
}
'@

$form = New-Object ImperiumDemoWindow
try {
    $form.Text = 'Imperium Gate Demo (no email)'
    $form.ClientSize = [Drawing.Size]::new(380, 140)
    $form.StartPosition = 'CenterScreen'

    $counter = [Windows.Forms.Label]::new()
    $counter.Name = 'SendCounter'
    $counter.SetBounds(18, 18, 320, 24)
    $counter.Text = 'Send count: 0'
    $form.Controls.Add($counter)

    $send = [Windows.Forms.Button]::new()
    $send.SetBounds(18, 55, 100, 34)
    $send.Text = 'Send'
    $send.Tag = 0
    $send.Add_Click({
        param($sender, $eventArgs)
        $sender.Tag = [int]$sender.Tag + 1
        $counter.Text = "Send count: $($sender.Tag)"
    })
    $form.Controls.Add($send)

    $form.Add_Shown({
        param($sender, $eventArgs)
        [Console]::Out.WriteLine("Demo HWND: $($sender.Handle.ToInt64())")
        [Console]::Out.Flush()
    })
    [Windows.Forms.Application]::Run($form)
} finally {
    $form.Dispose()
}
