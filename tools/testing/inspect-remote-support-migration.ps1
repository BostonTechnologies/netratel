#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputPath,
    [Parameter(Mandatory)][ValidateSet('legacy', 'fresh', 'upgraded', 'restart', 'mixed', 'rollback', 'uninstalled')]
    [string] $Phase
)

$ErrorActionPreference = 'Stop'
$servicePath = 'HKLM:\SYSTEM\CurrentControlSet\Services\NetRatel.Client'
$runPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$serviceKey = Get-Item -LiteralPath $servicePath -ErrorAction SilentlyContinue
$runKey = Get-Item -LiteralPath $runPath -ErrorAction SilentlyContinue
$task = @(Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq 'NetRatel.RemoteDesktop.UserHelper')
$root = Join-Path $env:ProgramFiles 'NetRatel\Client\versions\'
$launchers = Join-Path $env:ProgramData 'NetRatel\remote-desktop'
$legacyProcesses = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'NetRatel.Client.exe'" |
    Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and
        $_.CommandLine -match '(?i)(?:^|\s)--(?:remote-desktop-user-helper|remote-desktop-helper|remote-support-console-helper)(?:\s|$)' })

$ownedRules = 0
$legacyRuleNames = @('NetRatel Client Remote Support (WebRTC UDP)', 'NetRatel Client Remote Support (WebRTC TCP)')
foreach ($rule in (Get-NetFirewallRule -PolicyStore PersistentStore -Direction Inbound -Action Allow |
    Where-Object { $_.DisplayName -in $legacyRuleNames })) {
    $program = ($rule | Get-NetFirewallApplicationFilter).Program
    if (!$program) { continue }
    $expanded = [Environment]::ExpandEnvironmentVariables($program)
    if (![IO.Path]::IsPathRooted($expanded)) { continue }
    $path = [IO.Path]::GetFullPath($expanded)
    if ($path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($path) -ieq 'NetRatel.Client.exe') { $ownedRules++ }
}

$overrides = if ($serviceKey) { $serviceKey.GetValue('Environment') }
$service = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'NetRatel.Client'"
$client = if ($service -and $service.ProcessId -gt 0) { Get-Process -Id $service.ProcessId -ErrorAction SilentlyContinue }
try {
    $module = if ($client) { $client.MainModule }
    $started = if ($client) { $client.StartTime.ToUniversalTime().ToString('o') }
    $cpu = if ($client) { $client.TotalProcessorTime.TotalSeconds }
    $report = [ordered]@{
        schema = 1; utc = [DateTimeOffset]::UtcNow.ToString('o'); phase = $Phase
        serviceState = $service.State; servicePid = $service.ProcessId; startedUtc = $started
        version = $module.FileVersionInfo.ProductVersion
        cpuSeconds = $cpu; workingSetBytes = $client.WorkingSet64
        legacyTaskCount = $task.Count; legacyHelperCount = $legacyProcesses.Count; ownedFirewallRuleCount = $ownedRules
        legacyRunValue = $null -ne $runKey -and $null -ne $runKey.GetValue('NetRatel.RemoteDesktop.UserHelper')
        legacyServiceOverride = @($overrides | Where-Object { $_ -match '^NETRATEL_REMOTE_DESKTOP_POC_ENABLED=' }).Count -gt 0
        legacyCommandLauncher = Test-Path -LiteralPath (Join-Path $launchers 'netratel-remote-desktop-user-helper.cmd')
        legacyHiddenLauncher = Test-Path -LiteralPath (Join-Path $launchers 'netratel-remote-desktop-user-helper.vbs')
    }
    $stream = [IO.File]::Open($OutputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    $writer = [IO.StreamWriter]::new($stream)
    try { $writer.WriteLine(($report | ConvertTo-Json)) }
    finally { $writer.Dispose() }
} finally {
    if ($client) { $client.Dispose() }
    if ($serviceKey) { $serviceKey.Dispose() }
    if ($runKey) { $runKey.Dispose() }
}
