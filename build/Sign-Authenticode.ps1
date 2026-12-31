<#
.SYNOPSIS
Signs Windows release binaries (.exe, .dll, .msix) with Authenticode SHA-256 + RFC 3161 timestamping.

.DESCRIPTION
Supports two Authenticode signing backends:

1. Microsoft Artifact Signing (Trusted Signing) — selected automatically when all three environment
   variables are set (or explicitly via -Mode ArtifactSigning):
     - OBFY_ARTIFACT_SIGNING_ENDPOINT   (e.g. https://weu.codesigning.azure.net or https://eus.codesigning.azure.net)
     - OBFY_ARTIFACT_SIGNING_ACCOUNT    (Artifact Signing account name)
     - OBFY_ARTIFACT_SIGNING_PROFILE    (Certificate profile name)
   Optional:
     - OBFY_ARTIFACT_SIGNING_DLIB_PATH      (path to Azure.CodeSigning.Dlib.dll; auto-discovered if omitted)
     - OBFY_ARTIFACT_SIGNING_TIMESTAMP_URL  (defaults to http://timestamp.acs.microsoft.com)

2. PFX certificate — selected when OBFY_SIGN_CERT_BASE64 is set (or explicitly via -Mode Pfx):
     - OBFY_SIGN_CERT_BASE64            (base64-encoded PFX)
     - OBFY_SIGN_CERT_PASSWORD          (optional PFX password)
     - OBFY_SIGN_TIMESTAMP_URL          (defaults to http://timestamp.digicert.com)

When neither backend is configured:
  - With -AllowUnsigned (and without -RequireSigning): logs a warning and exits 0 without modifying files.
  - Without -AllowUnsigned (or with -RequireSigning): exits non-zero (fail closed).

When a backend is partially configured (for example, OBFY_ARTIFACT_SIGNING_ENDPOINT is set without
OBFY_ARTIFACT_SIGNING_ACCOUNT and OBFY_ARTIFACT_SIGNING_PROFILE), the script always fails closed so
misconfigured CI secrets cannot silently emit unsigned release binaries.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path,

    [ValidateSet('Auto', 'ArtifactSigning', 'Pfx')]
    [string]$Mode = 'Auto',

    [string]$TimestampUrl = $(if ($env:OBFY_SIGN_TIMESTAMP_URL) { $env:OBFY_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }),

    [string]$ArtifactSigningTimestampUrl = $(if ($env:OBFY_ARTIFACT_SIGNING_TIMESTAMP_URL) { $env:OBFY_ARTIFACT_SIGNING_TIMESTAMP_URL } else { 'http://timestamp.acs.microsoft.com' }),

    [string]$Description = 'Obfy .NET Obfuscator',

    [string]$DescriptionUrl = 'https://github.com/mortenbrudvik/Obfy',

    [switch]$AllowUnsigned,

    [switch]$RequireSigning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$asEndpoint = $env:OBFY_ARTIFACT_SIGNING_ENDPOINT
$asAccount  = $env:OBFY_ARTIFACT_SIGNING_ACCOUNT
$asProfile  = $env:OBFY_ARTIFACT_SIGNING_PROFILE
$asDlibEnv  = $env:OBFY_ARTIFACT_SIGNING_DLIB_PATH

$asConfiguredParts = @(
    (-not [string]::IsNullOrWhiteSpace($asEndpoint)),
    (-not [string]::IsNullOrWhiteSpace($asAccount)),
    (-not [string]::IsNullOrWhiteSpace($asProfile))
)
$asAnySet = $asConfiguredParts -contains $true
$asAllSet = -not ($asConfiguredParts -contains $false)

$certBase64   = $env:OBFY_SIGN_CERT_BASE64
$certPassword = $env:OBFY_SIGN_CERT_PASSWORD
$pfxSet       = -not [string]::IsNullOrWhiteSpace($certBase64)

if ($asAnySet -and -not $asAllSet) {
    Write-Error 'Partial Microsoft Artifact Signing configuration detected. Set all three of OBFY_ARTIFACT_SIGNING_ENDPOINT, OBFY_ARTIFACT_SIGNING_ACCOUNT, and OBFY_ARTIFACT_SIGNING_PROFILE (or clear all of them).'
    exit 1
}

$selectedBackend = $null
switch ($Mode) {
    'ArtifactSigning' {
        if ($asAllSet) {
            $selectedBackend = 'ArtifactSigning'
        }
    }
    'Pfx' {
        if ($pfxSet) {
            $selectedBackend = 'Pfx'
        }
    }
    default {
        if ($asAllSet) {
            $selectedBackend = 'ArtifactSigning'
        } elseif ($pfxSet) {
            $selectedBackend = 'Pfx'
        }
    }
}

if (-not $selectedBackend) {
    if ($AllowUnsigned -and -not $RequireSigning) {
        Write-Warning 'Neither Microsoft Artifact Signing (OBFY_ARTIFACT_SIGNING_*) nor OBFY_SIGN_CERT_BASE64 is configured; skipping Authenticode signing (-AllowUnsigned).'
        exit 0
    }

    if ($Mode -eq 'ArtifactSigning') {
        Write-Error 'OBFY_ARTIFACT_SIGNING_ENDPOINT, OBFY_ARTIFACT_SIGNING_ACCOUNT, and OBFY_ARTIFACT_SIGNING_PROFILE are required for Microsoft Artifact Signing.'
    } elseif ($Mode -eq 'Pfx') {
        Write-Error 'OBFY_SIGN_CERT_BASE64 is required for PFX Authenticode signing.'
    } else {
        Write-Error 'Authenticode signing credentials are required: configure either Microsoft Artifact Signing (OBFY_ARTIFACT_SIGNING_ENDPOINT, OBFY_ARTIFACT_SIGNING_ACCOUNT, OBFY_ARTIFACT_SIGNING_PROFILE) or OBFY_SIGN_CERT_BASE64.'
    }
    exit 1
}

if (-not $IsWindows -and $env:OS -ne 'Windows_NT') {
    Write-Error 'Authenticode signing via signtool.exe requires Windows.'
    exit 1
}

function Find-SignTool {
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kitsRoot) {
        $found = Get-ChildItem -Path $kitsRoot -Filter 'signtool.exe' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }

    throw 'signtool.exe was not found on PATH or under Windows Kits\10\bin.'
}

function Find-ArtifactSigningDlib {
    if (-not [string]::IsNullOrWhiteSpace($asDlibEnv)) {
        if (-not (Test-Path $asDlibEnv)) {
            throw "OBFY_ARTIFACT_SIGNING_DLIB_PATH points to a non-existent file: $asDlibEnv"
        }
        return (Resolve-Path $asDlibEnv).Path
    }

    $searchRoots = @(
        (Join-Path $env:LOCALAPPDATA 'Microsoft\MicrosoftArtifactSigningClient'),
        (Join-Path $env:LOCALAPPDATA 'Microsoft\MicrosoftTrustedSigningClientTools'),
        (Join-Path $env:USERPROFILE '.nuget\packages\microsoft.trusted.signing.client')
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) }

    foreach ($root in $searchRoots) {
        $found = Get-ChildItem -Path $root -Filter 'Azure.CodeSigning.Dlib.dll' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\Azure\.CodeSigning\.Dlib\.dll$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }

    throw 'Azure.CodeSigning.Dlib.dll was not found. Install the Microsoft Artifact Signing client tools (Microsoft.Trusted.Signing.Client) or set OBFY_ARTIFACT_SIGNING_DLIB_PATH.'
}

$resolvedFiles = @()
foreach ($pattern in $Path) {
    $matches = Get-Item -Path $pattern -ErrorAction SilentlyContinue
    if ($matches) {
        $resolvedFiles += $matches | Where-Object { -not $_.PSIsContainer } | ForEach-Object { $_.FullName }
    }
}

$resolvedFiles = @($resolvedFiles | Select-Object -Unique)
if ($resolvedFiles.Count -eq 0) {
    Write-Error "No files matched signing paths: $($Path -join ', ')"
    exit 1
}

$signTool = Find-SignTool

if ($selectedBackend -eq 'ArtifactSigning') {
    $dlibPath = Find-ArtifactSigningDlib
    $tempMetadata = Join-Path ([System.IO.Path]::GetTempPath()) ("obfy-artifact-signing-" + [Guid]::NewGuid().ToString('N') + ".json")

    try {
        $metadataJson = @{
            Endpoint               = $asEndpoint.Trim()
            CodeSigningAccountName = $asAccount.Trim()
            CertificateProfileName = $asProfile.Trim()
        } | ConvertTo-Json -Compress
        [System.IO.File]::WriteAllText($tempMetadata, $metadataJson, [System.Text.UTF8Encoding]::new($false))

        foreach ($file in $resolvedFiles) {
            Write-Host "Signing $(Split-Path -Leaf $file) via Microsoft Artifact Signing..."
            $signArgs = @(
                'sign',
                '/v',
                '/debug',
                '/fd', 'SHA256',
                '/tr', $ArtifactSigningTimestampUrl,
                '/td', 'SHA256',
                '/dlib', $dlibPath,
                '/dmdf', $tempMetadata,
                '/d', $Description,
                '/du', $DescriptionUrl,
                $file
            )

            & $signTool @signArgs
            if ($LASTEXITCODE -ne 0) {
                throw "signtool Artifact Signing failed with exit code $LASTEXITCODE for $file"
            }

            & $signTool verify /pa /q $file
            if ($LASTEXITCODE -ne 0) {
                throw "signtool verify failed with exit code $LASTEXITCODE for $file"
            }
        }

        Write-Host "Signed and verified $($resolvedFiles.Count) file(s) via Microsoft Artifact Signing."
    }
    finally {
        if (Test-Path $tempMetadata) {
            Remove-Item -Path $tempMetadata -Force -ErrorAction SilentlyContinue
        }
    }
    exit 0
}

$tempPfx = Join-Path ([System.IO.Path]::GetTempPath()) ("obfy-sign-" + [Guid]::NewGuid().ToString('N') + ".pfx")

try {
    $pfxBytes = [Convert]::FromBase64String($certBase64.Trim())
    [System.IO.File]::WriteAllBytes($tempPfx, $pfxBytes)

    foreach ($file in $resolvedFiles) {
        Write-Host "Signing $(Split-Path -Leaf $file) via PFX..."
        $signArgs = @(
            'sign',
            '/f', $tempPfx,
            '/fd', 'SHA256',
            '/tr', $TimestampUrl,
            '/td', 'SHA256',
            '/d', $Description,
            '/du', $DescriptionUrl
        )
        if (-not [string]::IsNullOrEmpty($certPassword)) {
            $signArgs += @('/p', $certPassword)
        }
        $signArgs += $file

        & $signTool @signArgs
        if ($LASTEXITCODE -ne 0) {
            throw "signtool sign failed with exit code $LASTEXITCODE for $file"
        }

        & $signTool verify /pa /q $file
        if ($LASTEXITCODE -ne 0) {
            throw "signtool verify failed with exit code $LASTEXITCODE for $file"
        }
    }

    Write-Host "Signed and verified $($resolvedFiles.Count) file(s) via PFX."
}
finally {
    if (Test-Path $tempPfx) {
        Remove-Item -Path $tempPfx -Force -ErrorAction SilentlyContinue
    }
}
