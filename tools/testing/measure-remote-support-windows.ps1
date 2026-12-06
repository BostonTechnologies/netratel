#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputPath,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9._-]{1,64}$')][string] $CaseId,
    [Parameter(Mandatory)][ValidateSet('baseline', 'active', 'interrupted', 'reclaimed')][string] $Stage,
    [ValidateRange(1, 600)][int] $Samples = 1,
    [ValidateRange(1, 30)][int] $IntervalSeconds = 1,
    [string] $ArchivePath,
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string] $ExpectedArchiveSha256
)

$ErrorActionPreference = 'Stop'
if ([bool]$ArchivePath -ne [bool]$ExpectedArchiveSha256) { throw 'Supply the local archive and its published SHA-256 together.' }
$archiveSha256 = if ($ArchivePath) { (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant() }
if ($ArchivePath -and $archiveSha256 -ne $ExpectedArchiveSha256) { throw 'The installed artifact archive failed checksum verification.' }
$archiveBinarySha256 = if ($ArchivePath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $ArchivePath).Path)
    try {
        $entries = @($archive.Entries | Where-Object Name -eq 'NetRatel.Client.exe')
        if ($entries.Count -ne 1) { throw 'The verified archive must contain one Client executable.' }
        $binary = $entries[0].Open()
        try { (Get-FileHash -InputStream $binary -Algorithm SHA256).Hash.ToLowerInvariant() }
        finally { $binary.Dispose() }
    } finally { $archive.Dispose() }
}
$os = Get-CimInstance -ClassName Win32_OperatingSystem
$patch = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name UBR).UBR
$installations = @{}

function Read-ProcessCounters([int] $ProcessId) {
    $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $process) { return }
    try {
        [ordered]@{
            pid = $process.Id; startedUtc = $process.StartTime.ToUniversalTime().ToString('o')
            handles = $process.HandleCount; privateBytes = $process.PrivateMemorySize64
            workingSetBytes = $process.WorkingSet64; cpuSeconds = $process.TotalProcessorTime.TotalSeconds
        }
    }
    catch [InvalidOperationException], [ComponentModel.Win32Exception] { Write-Verbose 'Process counters became unavailable during sampling.' }
    finally { $process.Dispose() }
}

$rows = for ($sample = 0; $sample -lt $Samples; $sample++) {
    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name = 'NetRatel.Client'"
    $client = if ($service -and $service.ProcessId -gt 0) { Read-ProcessCounters $service.ProcessId }
    $installed = if ($client) {
        $identity = "$($client.pid)/$($client.startedUtc)"
        if (!$installations.ContainsKey($identity)) {
            $process = Get-Process -Id $client.pid -ErrorAction SilentlyContinue
            if ($process) {
                try {
                    $module = $process.MainModule
                    $hash = (Get-FileHash -LiteralPath $module.FileName -Algorithm SHA256).Hash.ToLowerInvariant()
                    $installations[$identity] = [ordered]@{
                        version = $module.FileVersionInfo.ProductVersion; binarySha256 = $hash
                        archiveMatch = if ($archiveBinarySha256) { $hash -eq $archiveBinarySha256 } else { $null }
                    }
                }
                catch [InvalidOperationException], [ComponentModel.Win32Exception] { Write-Verbose 'The installed process changed during sampling.' }
                finally { $process.Dispose() }
            }
        }
        $installations[$identity]
    }
    $helpers = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'NetRatel.Client.exe'" |
        Where-Object { $_.CommandLine -match '(?:^|\s)--remote-support-v3-helper(?:\s|$)' } |
        ForEach-Object { Read-ProcessCounters $_.ProcessId })
    $pipeCount = $null
    try { $pipeCount = @(Get-ChildItem -LiteralPath '\\.\pipe\' -ErrorAction Stop |
        Where-Object { $_.Name -match '^NetRatelSupportV3-[0-9a-f]{32}(?:-input)?$' }).Count }
    catch [System.Management.Automation.ItemNotFoundException] { Write-Verbose 'The named-pipe namespace is unavailable.' }
    catch [System.NotSupportedException] { Write-Verbose 'This provider cannot enumerate named pipes.' }
    [ordered]@{
        utc = [DateTimeOffset]::UtcNow.ToString('o'); stage = $Stage
        client = $client; installed = $installed; serviceState = $service.State
        helperCount = $helpers.Count; helpers = $helpers; supportPipeCount = $pipeCount
    }
    if ($sample + 1 -lt $Samples) { Start-Sleep -Seconds $IntervalSeconds }
}

$report = [ordered]@{
    schema = 1; caseId = $CaseId; archiveSha256 = $archiveSha256
    windows = [ordered]@{ edition = $os.Caption; version = $os.Version; build = "$($os.BuildNumber).$patch" }
    samples = @($rows)
}
$stream = [IO.File]::Open($OutputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$writer = [IO.StreamWriter]::new($stream)
try { $writer.WriteLine(($report | ConvertTo-Json -Depth 6)) }
finally { $writer.Dispose() }
