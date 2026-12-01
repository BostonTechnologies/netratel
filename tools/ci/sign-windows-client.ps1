param(
    [Parameter(Mandatory)]
    [string] $Executable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$encoded = $env:NETRATEL_WINDOWS_AUTHENTICODE_PFX
$password = $env:NETRATEL_WINDOWS_AUTHENTICODE_PASSWORD
$timestamp = $env:NETRATEL_WINDOWS_AUTHENTICODE_TIMESTAMP_URL
if ([string]::IsNullOrWhiteSpace($encoded)) {
    if ($password -or $timestamp) {
        throw 'The Windows publisher configuration is incomplete.'
    }
    Write-Output 'Windows publisher signing is unavailable for this build. The V3 helper requires a trusted signature.'
    exit 0
}

$uri = $null
if ([string]::IsNullOrWhiteSpace($password) -or
    ![Uri]::TryCreate($timestamp, [UriKind]::Absolute, [ref] $uri) -or
    $uri.Scheme -ne 'https' -or $uri.UserInfo) {
    throw 'Configure a Windows publisher password and HTTPS timestamp service.'
}

$artifact = Get-Item -LiteralPath $Executable
$staging = Join-Path ([IO.Path]::GetTempPath()) ("netratel-signing-" + [Guid]::NewGuid().ToString('N'))
$certificates = @()
[void] (New-Item -ItemType Directory -Path $staging)
try {
    $pfxFile = Join-Path $staging 'publisher.pfx'
    $bytes = [Convert]::FromBase64String($encoded)
    try {
        [IO.File]::WriteAllBytes($pfxFile, $bytes)
    }
    finally {
        [Array]::Clear($bytes, 0, $bytes.Length)
    }

    $secure = ConvertTo-SecureString $password -AsPlainText -Force
    $certificates = @(Import-PfxCertificate -FilePath $pfxFile -CertStoreLocation Cert:\CurrentUser\My -Password $secure)
    $publishers = @($certificates | Where-Object { $_.HasPrivateKey })
    if ($publishers.Count -ne 1) {
        throw 'The Windows publisher bundle must contain one signing identity.'
    }
    $certificate = $publishers[0]
    $result = Set-AuthenticodeSignature -LiteralPath $artifact.FullName -Certificate $certificate -HashAlgorithm SHA256 -TimestampServer $uri.AbsoluteUri
    if ($result.Status -ne 'Valid' -or $null -eq $result.TimeStamperCertificate -or
        $result.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw 'Windows could not verify the Client executable signature and its timestamp.'
    }
    Write-Output 'Verified the Windows Client publisher signature before packaging.'
}
finally {
    try {
        foreach ($imported in $certificates) {
            $certificatePath = "Cert:\CurrentUser\My\$($imported.Thumbprint)"
            if (Test-Path -LiteralPath $certificatePath) {
                if ($imported.HasPrivateKey) {
                    Remove-Item -LiteralPath $certificatePath -DeleteKey
                }
                else {
                    Remove-Item -LiteralPath $certificatePath
                }
            }
        }
    }
    finally {
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
}
