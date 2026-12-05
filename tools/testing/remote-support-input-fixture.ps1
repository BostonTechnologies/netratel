# Run in the approved lab user's interactive Windows desktop.
# The fixture exposes counts and button/key state only. It does not save event data.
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
$refresh = {
    $label.Text = "Click the shaded area, then press a single test key. No text is saved." +
        [Environment]::NewLine + "Key down/up $($counts.KeyDown)/$($counts.KeyUp)  Held $($held.Key)" +
        [Environment]::NewLine + "Mouse down/up $($counts.ButtonDown)/$($counts.ButtonUp)  Held $($held.Button)" +
        [Environment]::NewLine + "Wheel $($counts.Wheel)  Motion $($counts.Motion)"
}

$form.Add_KeyDown({ $counts.KeyDown++; $held.Key = $true; & $refresh })
$form.Add_KeyUp({ $counts.KeyUp++; $held.Key = $false; & $refresh })
$form.Add_KeyPress({ param($sender, $eventArgs) $eventArgs.Handled = $true })
$target.Add_MouseDown({ $target.Focus() | Out-Null; $counts.ButtonDown++; $held.Button = $true; & $refresh })
$target.Add_MouseUp({ $counts.ButtonUp++; $held.Button = $false; & $refresh })
$target.Add_MouseMove({ $counts.Motion++; & $refresh })
$target.Add_MouseWheel({ $counts.Wheel++; & $refresh })
$form.Add_Shown({ [void]$target.Focus() })
& $refresh
try { [void]$form.ShowDialog() }
finally { $form.Dispose() }
