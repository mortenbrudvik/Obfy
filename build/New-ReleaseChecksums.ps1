<#
.SYNOPSIS
Generates a deterministic SHA256SUMS.txt file for all release artifacts in a directory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Directory,

    [string]$OutputFile = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -Path $Directory -PathType Container)) {
    Write-Error "Artifact directory does not exist: $Directory"
    exit 1
}

$fullDir = (Resolve-Path $Directory).Path
$targetOutput = if ([string]::IsNullOrWhiteSpace($OutputFile)) {
    Join-Path $fullDir 'SHA256SUMS.txt'
} else {
    $OutputFile
}

$outputLeaf = [System.IO.Path]::GetFileName($targetOutput)
$files = @(Get-ChildItem -Path $fullDir -File |
    Where-Object { $_.Name -ne $outputLeaf } |
    Sort-Object { $_.Name } -CaseSensitive)

if ($files.Count -eq 0) {
    Write-Error "No release artifacts found in $fullDir"
    exit 1
}

$lines = New-Object System.Collections.Generic.List[string]
foreach ($file in $files) {
    $hash = (Get-FileHash -Path $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $lines.Add("$hash  $($file.Name)")
}

$outParent = Split-Path -Parent $targetOutput
if ($outParent -and -not (Test-Path $outParent)) {
    New-Item -ItemType Directory -Path $outParent -Force | Out-Null
}

# Write UTF-8 without BOM and LF line endings for universal sha256sum -c compatibility.
$content = ($lines -join "`n") + "`n"
[System.IO.File]::WriteAllText($targetOutput, $content, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Wrote $($lines.Count) SHA-256 checksum(s) to $targetOutput"
