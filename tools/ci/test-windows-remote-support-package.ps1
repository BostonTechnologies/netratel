param(
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][string]$Version
)

$ErrorActionPreference = 'Stop'
# Use the installer's layout and protected ownership without enrolling a Client on the runner.
$root = Join-Path $env:ProgramFiles ("NetRatel-PackageCheck-" + [Guid]::NewGuid().ToString('N'))
$versions = Join-Path $root 'versions'
$versionDirectory = Join-Path $versions $Version
$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')

function Assert-Probe([string]$Expected, [int]$ExitCode) {
    $result = & $image --check-remote-support-v3-package
    if ($LASTEXITCODE -ne $ExitCode -or $result -cne $Expected) {
        throw "Package probe expected '$Expected', received '$result' (exit $LASTEXITCODE)."
    }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $acl = Get-Acl -LiteralPath $root
    $acl.SetOwner($admins)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($admins, $system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $root -AclObject $acl
    New-Item -ItemType Directory -Path $versions | Out-Null
    Expand-Archive -LiteralPath $ArchivePath -DestinationPath $versions
    Rename-Item -LiteralPath (Join-Path $versions 'netratel-client-win-x64') -NewName $Version
    $image = Join-Path $versionDirectory 'NetRatel.Client.exe'
    $manifest = Join-Path $versionDirectory 'netratel-client-manifest.json'
    foreach ($path in @($versions, $versionDirectory, $image, $manifest)) {
        $acl = Get-Acl -LiteralPath $path
        $acl.SetOwner($admins)
        if ($path -eq $image) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'ReadAndExecute', 'Allow'))
        }
        Set-Acl -LiteralPath $path -AclObject $acl
    }

    Assert-Probe ready 0
    & $image --check-remote-support-v3-logon
    if ($LASTEXITCODE -ne 0) { throw 'The packaged Client could not read the Windows runner user logon SID.' }
    & $image --remote-support-v3-helper invalid-pipe
    if ($LASTEXITCODE -ne 43) { throw 'The packaged helper did not reject an invalid pipe.' }

    $manifestContents = Get-Content -LiteralPath $manifest -Raw
    $candidate = $manifestContents | ConvertFrom-Json
    $candidate.executableSha256 = '0' * 64
    $candidate | ConvertTo-Json -Compress | Set-Content -LiteralPath $manifest
    Assert-Probe integrity_failed 2
    Set-Content -LiteralPath $manifest -Value $manifestContents

    $protected = Get-Acl -LiteralPath $versionDirectory
    $writable = Get-Acl -LiteralPath $versionDirectory
    $writable.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'Write', 'Allow'))
    Set-Acl -LiteralPath $versionDirectory -AclObject $writable
    Assert-Probe unsafe_installation 2
    Set-Acl -LiteralPath $versionDirectory -AclObject $protected
    Assert-Probe ready 0
    Write-Host 'Windows package PASS: native user logon identity, helper entry point, executable integrity and protected installation.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
