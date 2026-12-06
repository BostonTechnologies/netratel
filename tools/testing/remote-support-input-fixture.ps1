# Run in the approved lab user's interactive Windows desktop.
# The fixture exposes counts and button/key state only. It does not save event data.
[CmdletBinding()]
param(
    [ValidatePattern('^[a-zA-Z0-9._-]{1,64}$')][string] $CaseId = 'manual',
    [string] $EvidencePath
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$form = New-Object Windows.Forms.Form
$form.Text = 'NetRatel remote input acceptance'
$form.ClientSize = New-Object Drawing.Size(540, 330)
$form.KeyPreview = $true

$target = New-Object Windows.Forms.RichTextBox
$target.Dock = 'Fill'
$target.BackColor = [Drawing.Color]::LightSteelBlue
$target.ReadOnly = $true
$target.ShortcutsEnabled = $false
$label = New-Object Windows.Forms.Label
$label.Dock = 'Top'
$label.Height = 85
$form.Controls.Add($target)
$form.Controls.Add($label)

$counts = @{ KeyDown = 0; KeyUp = 0; ButtonDown = 0; ButtonUp = 0; Wheel = 0; Motion = 0 }
$held = @{ Key = $false; Button = $false }
$evidence = @{ Writer = $null; LastTotal = -1; Samples = 0 }
$elapsed = [Diagnostics.Stopwatch]::StartNew()
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

function Write-CounterSample([string] $Phase) {
    if ($null -eq $evidence.Writer) { return }
    $total = $counts.KeyDown + $counts.KeyUp + $counts.ButtonDown + $counts.ButtonUp + $counts.Wheel + $counts.Motion
    if ($Phase -eq 'changed' -and ($total -eq $evidence.LastTotal -or $evidence.Samples -ge 2000)) { return }
    $evidence.LastTotal = $total
    $evidence.Samples++
    $row = [ordered]@{
        schema = 1; caseId = $CaseId; phase = $Phase; utc = [DateTimeOffset]::UtcNow.ToString('o')
        elapsedMs = $elapsed.ElapsedMilliseconds; elevated = $elevated; fixtureFocused = $form.ContainsFocus
        keyDown = $counts.KeyDown; keyUp = $counts.KeyUp; buttonDown = $counts.ButtonDown; buttonUp = $counts.ButtonUp
        wheel = $counts.Wheel; motion = $counts.Motion; keyHeld = $held.Key; buttonHeld = $held.Button
        sampleLimitReached = $evidence.Samples -gt 2000
    }
    $evidence.Writer.WriteLine(($row | ConvertTo-Json -Compress))
}

$refresh = {
    $label.Text = "Click the shaded area, then press a single test key. No text is saved." +
        [Environment]::NewLine + "Key down/up $($counts.KeyDown)/$($counts.KeyUp)  Held $($held.Key)" +
        [Environment]::NewLine + "Mouse down/up $($counts.ButtonDown)/$($counts.ButtonUp)  Held $($held.Button)" +
        [Environment]::NewLine + "Wheel $($counts.Wheel)  Motion $($counts.Motion)"
}
$signal = {
    $target.BackColor = if ($target.BackColor -eq [Drawing.Color]::LightSteelBlue) {
        [Drawing.Color]::PaleTurquoise
    } else { [Drawing.Color]::LightSteelBlue }
}

$form.Add_KeyDown({ $counts.KeyDown++; $held.Key = $true; & $signal; & $refresh })
$form.Add_KeyUp({ $counts.KeyUp++; $held.Key = $false; & $refresh })
$form.Add_KeyPress({ param($sender, $eventArgs) $eventArgs.Handled = $true })
$target.Add_MouseDown({ $target.Focus() | Out-Null; $counts.ButtonDown++; $held.Button = $true; & $signal; & $refresh })
$target.Add_MouseUp({ $counts.ButtonUp++; $held.Button = $false; & $refresh })
$target.Add_MouseMove({ $counts.Motion++; & $refresh })
$target.Add_MouseWheel({ $counts.Wheel++; & $refresh })
$form.Add_Shown({ [void]$target.Focus() })
& $refresh
$timer = [Windows.Forms.Timer]::new()
try {
    if ($EvidencePath) {
        $stream = [IO.File]::Open($EvidencePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        $evidence.Writer = [IO.StreamWriter]::new($stream)
        $evidence.Writer.AutoFlush = $true
        Write-CounterSample 'start'
        $timer.Interval = 250
        $timer.Add_Tick({ Write-CounterSample 'changed' })
        $timer.Start()
    }
    [void]$form.ShowDialog()
}
finally {
    $timer.Dispose()
    if ($evidence.Writer) {
        try { Write-CounterSample 'end' }
        finally { $evidence.Writer.Dispose() }
    }
    $form.Dispose()
}
