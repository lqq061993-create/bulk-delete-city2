param(
    [switch]$Offline,
    [string]$GameInstallDir = 'D:\steam\steamapps\common\Cities Skylines II'
)

$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'MarqueeDelete.Tests.csproj'
$testDll = Join-Path $PSScriptRoot 'bin\Release\net8.0\MarqueeDelete.Tests.dll'

& dotnet build $proj -c Release --disable-build-servers --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Test build failed" }

& dotnet $testDll
if ($LASTEXITCODE -ne 0) { throw "Unit tests failed" }

$regProj = Join-Path $PSScriptRoot 'DeletionRegression.csproj'
$regDll = Join-Path $PSScriptRoot 'bin\Release\net8.0\DeletionRegression.dll'

& dotnet build $regProj -c Release --disable-build-servers --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "DeletionRegression build failed" }

& dotnet $regDll
if ($LASTEXITCODE -ne 0) { throw "DeletionRegression failed" }

$hostExe = (Get-Process -Id $PID).Path
$versionScript = Join-Path $PSScriptRoot 'verify_version_sync.ps1'
& $hostExe -NoProfile -File $versionScript
if ($LASTEXITCODE -ne 0) { throw "verify_version_sync failed" }
if ($Offline) { exit 0 }

$managedDir = Join-Path $GameInstallDir 'Cities2_Data\Managed'
foreach ($name in 'Game.dll', 'Unity.Mathematics.dll', 'Colossal.Mathematics.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $managedDir $name) -PathType Leaf)) {
        throw "Required game assembly missing: $name under $managedDir. Use -Offline for the independent checks."
    }
}

$harnessProj = Join-Path $PSScriptRoot 'UndoHarness.csproj'
$harnessDll = Join-Path $PSScriptRoot 'bin\Release\net8.0\UndoHarness.dll'
& dotnet build $harnessProj -c Release --disable-build-servers --nologo -v q "-p:GameManagedDir=$managedDir"
if ($LASTEXITCODE -ne 0) { throw "UndoHarness build failed" }
& dotnet $harnessDll
if ($LASTEXITCODE -ne 0) { throw "UndoHarness failed" }

# Type-name check: a wrong name makes its compatibility group Unavailable and the mod
# inert, so it belongs in the required set. It exits non-zero when it cannot run
# (no Game.dll, nothing extracted) as well as when a name is missing, so a skip
# can never pass as success.
$typenameScript = Join-Path $PSScriptRoot 'verify_compat_typenames.ps1'
& $hostExe -NoProfile -ExecutionPolicy Bypass -File $typenameScript -GameInstallDir $GameInstallDir
if ($LASTEXITCODE -ne 0) { throw "verify_compat_typenames failed" }

# Evidence consistency: verification.json must describe this exact artifact, and the recorded MVID
# must equal the build Compatibility.cs declares as supported. Checking only "matches this machine"
# would let a run on a different game version produce self-consistent evidence for a build that was
# never verified against the declared target. It exits non-zero when it cannot run or when anything
# disagrees, so a missing check can never pass as success.
$evidenceScript = Join-Path $PSScriptRoot 'check_verification.ps1'
& $hostExe -NoProfile -ExecutionPolicy Bypass -File $evidenceScript -GameInstallDir $GameInstallDir
if ($LASTEXITCODE -ne 0) { throw "check_verification failed" }
