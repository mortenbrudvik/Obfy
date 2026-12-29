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

function Resolve-PeRvaToOffset([byte[]]$Bytes, [int]$SecTableOff, [int]$NumSections, [uint32]$Rva, [uint32]$Size) {
    $secSize = 40
    for ($i = 0; $i -lt $NumSections; $i++) {
        $s = $SecTableOff + ($i * $secSize)
        $vAddr = [BitConverter]::ToUInt32($Bytes, $s + 12)
        $rawSize = [BitConverter]::ToUInt32($Bytes, $s + 16)
        $rawPtr = [BitConverter]::ToUInt32($Bytes, $s + 20)
        if ($rawSize -eq 0) { continue }
        $rva64 = [uint64]$Rva
        $size64 = [uint64]$Size
        $vAddr64 = [uint64]$vAddr
        $rawSize64 = [uint64]$rawSize
        if ($rva64 -ge $vAddr64 -and ($rva64 - $vAddr64) -le $rawSize64 -and $size64 -le ($rawSize64 - ($rva64 - $vAddr64))) {
            $off64 = [uint64]$rawPtr + ($rva64 - $vAddr64)
            if ($off64 + $size64 -le [uint64]$Bytes.Length) {
                return [int64]$off64
            }
        }
    }
    return -1L
}

function Strip-NativeHostPeFingerprints([string]$ExePath) {
    $bytes = [System.IO.File]::ReadAllBytes($ExePath)
    if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "Native host PE scrubber: invalid DOS header in $ExePath"
    }

    $peOff = [BitConverter]::ToUInt32($bytes, 0x3C)
    if ($peOff -lt 0x40 -or ([uint64]$peOff + 24UL) -gt [uint64]$bytes.Length) {
        throw "Native host PE scrubber: invalid e_lfanew in $ExePath"
    }
    if ($bytes[$peOff] -ne 0x50 -or $bytes[$peOff + 1] -ne 0x45 -or $bytes[$peOff + 2] -ne 0 -or $bytes[$peOff + 3] -ne 0) {
        throw "Native host PE scrubber: missing PE signature in $ExePath"
    }

    $numSections = [int][BitConverter]::ToUInt16($bytes, [int]$peOff + 6)
    $optSize = [int][BitConverter]::ToUInt16($bytes, [int]$peOff + 20)
    $optOff = [int]$peOff + 24
    if ($optOff + $optSize -gt $bytes.Length -or $optSize -lt 112) {
        throw "Native host PE scrubber: invalid optional header in $ExePath"
    }
    $optMagic = [BitConverter]::ToUInt16($bytes, $optOff)
    if ($optMagic -ne 0x20B) {
        throw "Native host PE scrubber: expected PE32+ (0x20B), got 0x$($optMagic.ToString('X4')) in $ExePath"
    }

    $numRvaAndSizes = [BitConverter]::ToUInt32($bytes, $optOff + 108)
    $dataDirBase = $optOff + 112
    $secTableOff = $optOff + $optSize
    $peHeaderEnd = [int64]($secTableOff + ($numSections * 40))
    if ($peHeaderEnd -gt [int64]$bytes.Length) {
        throw "Native host PE scrubber: section table out of bounds in $ExePath"
    }

    # 1. Zero Export Directory (DataDirectory[0]) and its raw section bytes.
    if ($numRvaAndSizes -gt 0 -and ($dataDirBase + 8) -le $secTableOff) {
        $dd0 = $dataDirBase
        $expRva = [BitConverter]::ToUInt32($bytes, $dd0)
        $expSize = [BitConverter]::ToUInt32($bytes, $dd0 + 4)
        if ($expRva -ne 0 -and $expSize -ne 0) {
            $expOff = Resolve-PeRvaToOffset $bytes $secTableOff $numSections $expRva $expSize
            if ($expOff -lt $peHeaderEnd -or ($expOff + [int64]$expSize) -gt [int64]$bytes.Length) {
                throw "Native host PE scrubber: export directory out of bounds in $ExePath"
            }
            [Array]::Clear($bytes, [int]$expOff, [int]$expSize)
        }
        [Array]::Clear($bytes, $dd0, 8)
    }

    # 2. Zero Debug Directory (DataDirectory[6]) using two-pass peHeaderEnd-bounded clear.
    if ($numRvaAndSizes -gt 6 -and ($dataDirBase + 56) -le $secTableOff) {
        $dd6 = $dataDirBase + (6 * 8)
        $dbgRva = [BitConverter]::ToUInt32($bytes, $dd6)
        $dbgSize = [BitConverter]::ToUInt32($bytes, $dd6 + 4)
        if ($dbgRva -ne 0 -and $dbgSize -ne 0) {
            $dbgOff = Resolve-PeRvaToOffset $bytes $secTableOff $numSections $dbgRva $dbgSize
            if ($dbgOff -lt $peHeaderEnd -or ($dbgOff + [int64]$dbgSize) -gt [int64]$bytes.Length) {
                throw "Native host PE scrubber: debug directory out of bounds in $ExePath"
            }
            for ($pos = 0; ($pos + 28) -le [int]$dbgSize; $pos += 28) {
                $sizeOfData = [BitConverter]::ToUInt32($bytes, [int]$dbgOff + $pos + 16)
                $ptrToRawData = [BitConverter]::ToUInt32($bytes, [int]$dbgOff + $pos + 24)
                if ($sizeOfData -gt 0 -and $ptrToRawData -ne 0) {
                    $dataOff = [int64]$ptrToRawData
                    $dataLen = [int64]$sizeOfData
                    if ($dataOff -lt $peHeaderEnd -or ($dataOff + $dataLen) -gt [int64]$bytes.Length) {
                        throw "Native host PE scrubber: debug data entry out of bounds in $ExePath"
                    }
                    [Array]::Clear($bytes, [int]$dataOff, [int]$dataLen)
                }
            }
            [Array]::Clear($bytes, [int]$dbgOff, [int]$dbgSize)
        }
        [Array]::Clear($bytes, $dd6, 8)
    }

    # 3. Deterministically zero DOS stub and Rich header [0x40 .. peOff).
    if ($peOff -gt 0x40) {
        [Array]::Clear($bytes, 0x40, [int]$peOff - 0x40)
    }

    # 4. Zero COFF TimeDateStamp (peOff + 8, 4 bytes).
    [Array]::Clear($bytes, [int]$peOff + 8, 4)

    [System.IO.File]::WriteAllBytes($ExePath, $bytes)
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
$vmObj = Join-Path $here "vm_core.obj"
$exp = Join-Path $here "host.exp"

$targetRids = if ($Rid -eq 'all') { @('win-x64', 'win-arm64') } else { @($Rid) }

foreach ($targetRid in $targetRids) {
    $spec = $packSpecs[$targetRid]
    $resolved = Resolve-NetHostPack $targetRid $spec
    $pack = $resolved.Pack
    $native = $resolved.Native
    $nethostLib = Join-Path $native "libnethost.lib"
    $exe = Join-Path $dist $spec.OutFile
    $stagedExe = Join-Path $here $spec.OutFile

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
            "host.c host_core.c vm_core.c /Fe:`"$stagedExe`"",
            "/link /Brepro /DEBUG:NONE /INCREMENTAL:NO /SUBSYSTEM:CONSOLE /IMPLIB:`"$implib`"",
            "`"$res`" bcrypt.lib advapi32.lib user32.lib `"$nethostLib`""
        ) -join " "

        Write-Host "Linking libnethost.lib for $targetRid from pack $($pack.Name)"
        Invoke-WithMsvc $spec.TargetArch $spec.VcVars $compile
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to statically link libnethost.lib from $($spec.Package) $($pack.Name) (exit $LASTEXITCODE)"
        }
        if (-not (Test-Path $stagedExe)) { throw "Native host exe missing: $stagedExe" }

        Strip-NativeHostPeFingerprints $stagedExe
        Move-Item -LiteralPath $stagedExe -Destination $exe -Force

        Write-Host "Built $exe (pack $($pack.Name), static libnethost)"
    }
    finally {
        foreach ($artifact in @($stagedExe, $bootstrapBin, $generatedHeader, $rc, $res, $implib, $obj, $coreObj, $vmObj, $exp)) {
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
