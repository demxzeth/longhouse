param(
    [string]$Configuration = "Release",
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path,
    [string]$DistDir = "",
    [string]$GameBinDir = "",
    [switch]$SkipBuild,
    [switch]$IncludeSymbols
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($DistDir)) {
    $DistDir = Join-Path $RepoRoot "dist"
}

$managedDir = Join-Path $RepoRoot "managed"
$nativeDll = Join-Path $RepoRoot "native\build\$Configuration\dwmapi.dll"
$runtimeOut = Join-Path $managedDir "src\Longhouse.Runtime\bin\$Configuration\net8.0"
$sampleModOut = Join-Path $managedDir "samples\Longhouse.SampleMod\bin\$Configuration\net8.0"

if (-not $SkipBuild) {
    Write-Host "[Longhouse] Building managed solution ($Configuration)..."
    dotnet build (Join-Path $managedDir "Longhouse.sln") -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Managed build failed with exit code $LASTEXITCODE."
    }
}

if (-not (Test-Path $nativeDll)) {
    throw "Native proxy DLL not found at '$nativeDll'. Build native/ first with CMake."
}

if (-not (Test-Path (Join-Path $runtimeOut "Longhouse.Runtime.dll"))) {
    throw "Managed runtime output not found at '$runtimeOut'."
}

if (-not (Test-Path (Join-Path $runtimeOut "Longhouse.Game.dll"))) {
    throw "Managed domain SDK (Longhouse.Game.dll) not found at '$runtimeOut'."
}

function Stage-ToTarget {
    param([string]$TargetRoot)

    $lhRoot = Join-Path $TargetRoot "Longhouse"
    $targetRuntime = Join-Path $lhRoot "Runtime"
    $legacyMods = Join-Path $lhRoot "Mods"
    $targetSampleMod = Join-Path $TargetRoot "Mods\Longhouse.SampleMod"

    New-Item -ItemType Directory -Force -Path $TargetRoot, $targetRuntime, $targetSampleMod | Out-Null

    # 1. Native dwmapi.dll proxy
    Copy-Item -Force $nativeDll (Join-Path $TargetRoot "dwmapi.dll")

    # Clean stale third-party / Co-Op / legacy Longhouse\Mods artifacts
    Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $targetRuntime "0Harmony.dll")
    Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $targetRuntime "MonoMod.*.dll")
    Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $targetRuntime "Longhouse.Coop.*")
    if (Test-Path $legacyMods) {
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $legacyMods
    }
    if (-not $IncludeSymbols) {
        Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $targetRuntime "*.pdb")
    }

    # 2. Managed runtime & Longhouse.* assemblies (zero third-party DLLs) + runtimeconfig/deps
    Get-ChildItem -Path $runtimeOut -File | Where-Object {
        $_.Name -like "Longhouse.*.dll" -or
        ($IncludeSymbols -and $_.Name -like "Longhouse.*.pdb") -or
        $_.Name -eq "Longhouse.Runtime.runtimeconfig.json" -or
        $_.Name -eq "Longhouse.Runtime.deps.json"
    } | ForEach-Object {
        Copy-Item -Force $_.FullName (Join-Path $targetRuntime $_.Name)
    }

    # 3. SampleMod
    Copy-Item -Force (Join-Path $sampleModOut "Longhouse.SampleMod.dll") (Join-Path $targetSampleMod "Longhouse.SampleMod.dll")
    Copy-Item -Force (Join-Path $sampleModOut "mod.json") (Join-Path $targetSampleMod "mod.json")

    Write-Host "[Longhouse] Staged successfully to: $TargetRoot"
}

Stage-ToTarget -TargetRoot $DistDir

if (-not [string]::IsNullOrWhiteSpace($GameBinDir)) {
    if (-not (Test-Path $GameBinDir)) {
        throw "GameBinDir does not exist: '$GameBinDir'"
    }
    Stage-ToTarget -TargetRoot $GameBinDir
}
