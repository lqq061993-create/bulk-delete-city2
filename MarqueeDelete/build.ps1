param(
    [string]$GameInstallDir = 'D:\steam\steamapps\common\Cities Skylines II',
    [string]$CscPath = ''
)

$ErrorActionPreference = 'Stop'

$managed = $GameInstallDir
if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
    $managed = Join-Path $GameInstallDir 'Cities2_Data\Managed'
}
if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
    throw "Cities Skylines II Game.dll not found at '$GameInstallDir'. Pass -GameInstallDir with the game installation or Managed folder."
}

$assemblies = @(
    'mscorlib', 'netstandard', 'System', 'System.Core', 'Game', 'Unity.Entities', 'Unity.Collections',
    'Unity.Mathematics', 'Unity.Burst', 'UnityEngine.CoreModule', 'UnityEngine.AudioModule',
    'UnityEngine.InputLegacyModule', 'Unity.InputSystem', 'Colossal.Core', 'Colossal.Localization',
    'Colossal.Logging', 'Colossal.Mathematics', 'Colossal.Collections', 'Colossal.IO.AssetDatabase',
    'Colossal.UI', 'Colossal.UI.Binding'
)
$refs = foreach ($name in $assemblies) {
    $referencePath = Join-Path $managed ($name + '.dll')
    if (-not (Test-Path -LiteralPath $referencePath -PathType Leaf)) {
        throw "Required game assembly not found: $referencePath"
    }
    '/reference:' + $referencePath
}

if (-not $CscPath -and ($PSVersionTable.PSEdition -eq 'Desktop' -or $IsWindows)) {
    $legacyCompiler = 'C:\Users\aaa20\Documents\Codex\2026-10-31\ne\work\roslyn\tasks\net472\csc.exe'
    $workspaceCompiler = Join-Path $PSScriptRoot '..\PowerLine50000\tools\compiler\tasks\net472\csc.exe'
    $CscPath = @($legacyCompiler, $workspaceCompiler) |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $CscPath) {
    $sdkVersion = & dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'A .NET SDK or an explicit -CscPath is required.' }
    $sdkPattern = '^' + [regex]::Escape($sdkVersion) + ' \[(.+)\]$'
    $sdk = & dotnet --list-sdks | Select-String -Pattern $sdkPattern | Select-Object -First 1
    if ($null -eq $sdk) { throw "Cannot locate .NET SDK $sdkVersion. Pass -CscPath to select a compiler." }
    $CscPath = Join-Path (Join-Path $sdk.Matches[0].Groups[1].Value $sdkVersion) 'Roslyn\bincore\csc.dll'
}
if (-not (Test-Path -LiteralPath $CscPath -PathType Leaf)) { throw "Roslyn compiler not found: $CscPath" }
$CscPath = (Get-Item -LiteralPath $CscPath).FullName

$compiler = $CscPath
$compilerArgs = @()
if ([System.IO.Path]::GetExtension($CscPath) -ieq '.dll') {
    $compiler = 'dotnet'
    $compilerArgs += $CscPath
}

$out = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force $out | Out-Null
$dll = Join-Path $out 'MarqueeDelete.dll'
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
if (Test-Path -LiteralPath $dll) { Remove-Item -LiteralPath $dll -Force }
& $compiler @compilerArgs /nologo /noconfig /target:library /optimize+ /debug:portable /nostdlib+ "/out:$dll" @refs @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
Write-Output ('Sources: ' + ($sources -join ', '))
Get-FileHash $dll -Algorithm SHA256
