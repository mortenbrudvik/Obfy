param(
    [ValidateSet('win-x64', 'win-arm64', 'all')]
    [string]$Rid = 'win-x64'
)

$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$repo = Resolve-Path (Join-Path $here "..\..")

# Pin 8.0.6: later host packs need MSVC 14.42+ (__std_find_end_2) and would churn CI dist.
# 8.0.6 is the runtime/host-pack version (there is no SDK 8.0.6).
$packVersion = "8.0.6"

$packSpecs = @{
    "win-x64" = @{
        Package    = "Microsoft.NETCore.App.Host.win-x64"
        TargetArch = "x64"
        VcVars     = "VC\Auxiliary\Build\vcvars64.bat"
        OutFile    = "Obfy.NativeHost.exe"
        Hashes     = @{
            "libnethost.lib"      = "812C7B0CA2B9B5783565A2632AE63F7ACFAA3ECD6ACF0307C2BB82A836EF47FE"
            "nethost.h"           = "D5254A53C8C95CF1878D39D88A5274F94B31717543AA5FB6A8EF005BC1007DEE"
            "hostfxr.h"           = "D510F774012576AB31B6964223F41491C5326998CA8AEBBD90F0422C239140C9"
            "coreclr_delegates.h" = "344E5467128AFFF9074B4FE65285E810FD65C9C9823366C53EA0A1793060F2A8"
        }
    }
    "win-arm64" = @{
        Package    = "Microsoft.NETCore.App.Host.win-arm64"
        TargetArch = "arm64"
        VcVars     = "VC\Auxiliary\Build\vcvarsamd64_arm64.bat"
        OutFile    = "Obfy.NativeHost.win-arm64.exe"
        Hashes     = @{
            "libnethost.lib"      = "87FA8B878DF212727A737F7B578E828A0045DE2376687531300BFE859BB1895A"
            "nethost.h"           = "D5254A53C8C95CF1878D39D88A5274F94B31717543AA5FB6A8EF005BC1007DEE"
            "hostfxr.h"           = "D510F774012576AB31B6964223F41491C5326998CA8AEBBD90F0422C239140C9"
            "coreclr_delegates.h" = "344E5467128AFFF9074B4FE65285E810FD65C9C9823366C53EA0A1793060F2A8"
        }
    }
}

function Restore-NetHostPack([string]$TargetRid, [string]$PackageName, [string]$Version) {
    $restoreDir = Join-Path ([System.IO.Path]::GetTempPath()) "obfy-hostpack-$TargetRid-$Version"
    $extract = Join-Path $restoreDir $Version
    $native = Join-Path $extract "runtimes\$TargetRid\native\libnethost.lib"
    if (-not (Test-Path $native)) {
        New-Item -ItemType Directory -Force -Path $restoreDir | Out-Null
        $nupkg = Join-Path $restoreDir "$PackageName.$Version.nupkg"
        $url = "https://www.nuget.org/api/v2/package/$PackageName/$Version"
        Write-Host "$PackageName $Version not installed; downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $nupkg -UseBasicParsing
        if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($nupkg, $extract)
    }
    if (-not (Test-Path $native)) {
        throw "Restored $PackageName $Version is missing libnethost.lib at $native"
    }
    return Get-Item $extract
}

function Resolve-NetHostPack([string]$TargetRid, [hashtable]$Spec) {
    $packageName = $Spec.Package
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    $dotnetRoot = if ($dotnetCmd) { Split-Path $dotnetCmd.Source } else { $null }
    $packCandidates = @(
        (Join-Path ${env:ProgramW6432} "dotnet\packs\$packageName"),
        (Join-Path ${env:ProgramFiles} "dotnet\packs\$packageName")
    )
    if ($dotnetRoot) {
        $packCandidates = @((Join-Path $dotnetRoot "packs\$packageName")) + $packCandidates
    }

    $pack = $null
    foreach ($root in $packCandidates) {
        if (-not $root -or -not (Test-Path $root)) { continue }
        $candidate = Join-Path $root $packVersion
        if (Test-Path $candidate) {
            $pack = Get-Item $candidate
            break
        }
    }
    if (-not $pack) {
        $pack = Restore-NetHostPack $TargetRid $packageName $packVersion
    }

    $native = Join-Path $pack.FullName "runtimes\$TargetRid\native"
    foreach ($entry in ($Spec.Hashes.GetEnumerator() | Sort-Object Key)) {
        $packFile = Join-Path $native $entry.Key
        if (-not (Test-Path -LiteralPath $packFile -PathType Leaf)) {
            throw "$packageName $packVersion is missing $($entry.Key) at $packFile"
        }
        $actualHash = (Get-FileHash -LiteralPath $packFile -Algorithm SHA256).Hash
        if (-not [string]::Equals($actualHash, $entry.Value, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "SHA-256 mismatch for $($entry.Key) at $packFile (expected $($entry.Value), got $actualHash)"
        }
    }

    return @{
        Pack   = $pack
        Native = $native
    }
}

function Invoke-WithMsvc([string]$TargetArch, [string]$VcVarsRelative, [string]$CommandLine) {
    $full = "cd /d `"$here`" && $CommandLine"
    # Prefer an already-configured matching MSVC prompt (CI: ilammy/msvc-dev-cmd).
    # Do not pick up a mismatched cl.exe from PATH; the stub must match the target arch.
    if ($env:VSCMD_ARG_TGT_ARCH -eq $TargetArch -and (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        cmd.exe /c $full
    }
    else {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
        if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found: $vswhere" }
        $requires = @("Microsoft.VisualStudio.Component.VC.Tools.x86.x64")
        if ($TargetArch -eq 'arm64') {
            $requires += "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
        }
        $vs = & $vswhere -latest -requires @requires -property installationPath
        if (-not $vs) { throw "MSVC tools not found for $TargetArch (vswhere)" }
        $vcvars = Join-Path $vs $VcVarsRelative
        if (-not (Test-Path $vcvars)) { throw "$VcVarsRelative not found: $vcvars" }

        $scrubVars = @(
            "VSCMD_VER",
            "VSCMD_ARG_TGT_ARCH",
            "VSCMD_ARG_HOST_ARCH",
            "CommandPromptType",
            "DevEnvDir",
            "LIB",
            "LIBPATH",
            "INCLUDE",
            "VSINSTALLDIR",
            "VCINSTALLDIR",
            "VCToolsInstallDir",
            "WindowsSdkDir",
            "WindowsSDKVersion",
            "UniversalCRTSdkDir",
            "UCRTVersion"
        )
        $cmdScript = Join-Path ([System.IO.Path]::GetTempPath()) ("obfy-msvc-" + [Guid]::NewGuid().ToString("N") + ".cmd")
        try {
            $lines = [System.Collections.Generic.List[string]]::new()
            $lines.Add("@echo off")
            foreach ($varName in $scrubVars) {
                $lines.Add("set `"$varName=`"")
            }
            $lines.Add("if defined __VSCMD_PREINIT_PATH set `"PATH=%__VSCMD_PREINIT_PATH%`"")
            $lines.Add("call `"$vcvars`" || exit /b %errorlevel%")
            $lines.Add("cd /d `"$here`" || exit /b %errorlevel%")
            $lines.Add($CommandLine)
            $asciiNoBom = New-Object System.Text.UTF8Encoding $false
            [System.IO.File]::WriteAllLines($cmdScript, $lines, $asciiNoBom)
            cmd.exe /d /c "`"$cmdScript`""
        }
        finally {
            if (Test-Path -LiteralPath $cmdScript) {
                Remove-Item -LiteralPath $cmdScript -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

# -o pins the output so Platform=x64 from vcvars/msvc-dev-cmd cannot hide the DLL.
$bootstrapDir = Join-Path $repo "Src\Obfy.PackedBootstrap\bin\Release\net8.0"
dotnet build (Join-Path $repo "Src\Obfy.PackedBootstrap\Obfy.PackedBootstrap.csproj") -c Release --nologo -o $bootstrapDir
if ($LASTEXITCODE -ne 0) { throw "PackedBootstrap build failed with exit $LASTEXITCODE" }

$bootstrap = Join-Path $bootstrapDir "Obfy.PackedBootstrap.dll"
if (-not (Test-Path $bootstrap)) { throw "PackedBootstrap.dll missing: $bootstrap" }

$dist = Join-Path $here "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$genScript = Join-Path $here "Generate-BootstrapHeader.ps1"
$bootstrapBin = Join-Path $here "host.bootstrap.bin"
$generatedHeader = Join-Path $here "host.generated.h"
$rc = Join-Path $here "host.generated.rc"
$res = Join-Path $here "host.res"
$implib = Join-Path $here "host.lib"
$obj = Join-Path $here "host.obj"
$coreObj = Join-Path $here "host_core.obj"
$exp = Join-Path $here "host.exp"

$targetRids = if ($Rid -eq 'all') { @('win-x64', 'win-arm64') } else { @($Rid) }

foreach ($targetRid in $targetRids) {
    $spec = $packSpecs[$targetRid]
    $resolved = Resolve-NetHostPack $targetRid $spec
    $pack = $resolved.Pack
    $native = $resolved.Native
    $nethostLib = Join-Path $native "libnethost.lib"
    $exe = Join-Path $dist $spec.OutFile

    try {
        & $genScript `
            -BootstrapDll $bootstrap `
            -Mode rc `
            -HeaderOut $generatedHeader `
            -BootstrapBinOut $bootstrapBin `
            -RcOut $rc

        Invoke-WithMsvc $spec.TargetArch $spec.VcVars "rc.exe /nologo /c 65001 /fo `"$res`" `"$rc`""
        if ($LASTEXITCODE -ne 0) { throw "rc.exe failed for $targetRid with exit $LASTEXITCODE" }

        $compile = @(
            "cl.exe /nologo /O2 /Brepro /W3 /WX /MT /DUNICODE /D_UNICODE /I `"$native`"",
            "host.c host_core.c /Fe:`"$exe`"",
            "/link /Brepro /INCREMENTAL:NO /SUBSYSTEM:CONSOLE /IMPLIB:`"$implib`"",
            "`"$res`" bcrypt.lib advapi32.lib user32.lib `"$nethostLib`""
        ) -join " "

        Write-Host "Linking libnethost.lib for $targetRid from pack $($pack.Name)"
        Invoke-WithMsvc $spec.TargetArch $spec.VcVars $compile
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to statically link libnethost.lib from $($spec.Package) $($pack.Name) (exit $LASTEXITCODE)"
        }
        if (-not (Test-Path $exe)) { throw "Native host exe missing: $exe" }

        Write-Host "Built $exe (pack $($pack.Name), static libnethost)"
    }
    finally {
        foreach ($artifact in @($bootstrapBin, $generatedHeader, $rc, $res, $implib, $obj, $coreObj, $exp)) {
            if (Test-Path -LiteralPath $artifact) {
                Remove-Item -LiteralPath $artifact -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

$stampScript = Join-Path $repo "build\Get-NativeHostSourceStamp.ps1"
$stamp = & $stampScript -RepoRoot "$repo"
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace("$stamp")) {
    throw "Native host source stamp failed"
}
$stampPath = Join-Path $dist "sources.sha256"
$utf8NoBom = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText($stampPath, ("$stamp".Trim() + "`n"), $utf8NoBom)
Write-Host "Stamped $stampPath"
