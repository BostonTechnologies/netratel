[CmdletBinding()]
param([ValidateSet('Enable', 'Disable', 'Check')][string]$Mode = 'Check')

$ErrorActionPreference = 'Stop'
$serviceName = 'NetRatel.Client'
$serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if (!$service -or $service.StartName -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
    throw 'Install the Windows x64 NetRatel Client as a LocalSystem service first.'
}
if ($service.PathName -notmatch '^\s*(?:"([^"]+)"|(\S+))\s+--service\s*$') {
    throw 'The service image does not match the installed Client layout.'
}
$image = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
if ([IO.Path]::GetFileName($image) -ine 'NetRatel.Client.exe') { throw 'Unexpected Client service executable.' }

if ($Mode -ne 'Disable') {
    & $image --version
    $packageReadiness = & $image --check-remote-support-v3-package
    Write-Output "Windows Client package readiness: $packageReadiness"
    if ($LASTEXITCODE -ne 0) { throw 'Installed package verification failed. Install the verified Windows Client release.' }
}

$name = 'RemoteSupport__V3__Enabled'
$environment = @((Get-ItemProperty -LiteralPath $serviceKey -Name Environment -ErrorAction SilentlyContinue).Environment |
    Where-Object { $_ -match '=' })
if ($Mode -ne 'Check') {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run Windows PowerShell as Administrator.'
    }
    $environment = @($environment | Where-Object {
        $_ -notmatch '^(NetRatelCLIENT__)?RemoteSupport(__|:)V3(__|:)(Enabled|PublisherCertificateSha256)=' -and
        $_ -notmatch '^NETRATEL_REMOTE_DESKTOP_POC_ENABLED='
    })
    $value = ($Mode -eq 'Enable').ToString().ToLowerInvariant()
    $environment += @("$name=$value", 'NETRATEL_REMOTE_DESKTOP_POC_ENABLED=false')
    New-ItemProperty -LiteralPath $serviceKey -Name Environment -PropertyType MultiString -Value $environment -Force | Out-Null
    Restart-Service -Name $serviceName
    (Get-Service -Name $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
}

Get-Service -Name $serviceName | Select-Object Name, Status
$environment | Where-Object { $_ -match '^(NetRatelCLIENT__)?RemoteSupport(__|:)V3(__|:)Enabled=' }
