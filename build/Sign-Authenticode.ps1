<#
.SYNOPSIS
Signs Windows release binaries (.exe, .dll, .msix) with Authenticode SHA-256 + RFC 3161 timestamping.

.DESCRIPTION
Reads a base64-encoded PFX certificate from OBFY_SIGN_CERT_BASE64 (and password from OBFY_SIGN_CERT_PASSWORD),
signs every specified path with Windows SDK signtool.exe, verifies the signature, and removes the temporary
PFX file on exit.

When OBFY_SIGN_CERT_BASE64 is unset:
  - With -AllowUnsigned: logs a warning and exits 0 without modifying files.
  - Without -AllowUnsigned (or with -RequireSigning): exits non-zero (fail closed).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path,

    [string]$TimestampUrl = $(if ($env:OBFY_SIGN_TIMESTAMP_URL) { $env:OBFY_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }),

    [string]$Description = 'Obfy .NET Obfuscator',

    [string]$DescriptionUrl = 'https://github.com/mortenbrudvik/Obfy',

    [switch]$AllowUnsigned,

    [switch]$RequireSigning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$certBase64 = $env:OBFY_SIGN_CERT_BASE64
$certPassword = $env:OBFY_SIGN_CERT_PASSWORD

if ([string]::IsNullOrWhiteSpace($certBase64)) {
    if ($AllowUnsigned -and -not $RequireSigning) {
        Write-Warning 'OBFY_SIGN_CERT_BASE64 is not set; skipping Authenticode signing (-AllowUnsigned).'
        exit 0
    }

    Write-Error 'OBFY_SIGN_CERT_BASE64 is required for Authenticode signing.'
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
$tempPfx = Join-Path ([System.IO.Path]::GetTempPath()) ("obfy-sign-" + [Guid]::NewGuid().ToString('N') + ".pfx")

try {
    $pfxBytes = [Convert]::FromBase64String($certBase64.Trim())
    [System.IO.File]::WriteAllBytes($tempPfx, $pfxBytes)

    foreach ($file in $resolvedFiles) {
        Write-Host "Signing $(Split-Path -Leaf $file)..."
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

    Write-Host "Signed and verified $($resolvedFiles.Count) file(s)."
}
finally {
    if (Test-Path $tempPfx) {
        Remove-Item -Path $tempPfx -Force -ErrorAction SilentlyContinue
    }
}
