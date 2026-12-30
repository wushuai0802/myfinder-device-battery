param(
    [string]$OutputDirectory,
    [switch]$SkipTests,
    [ValidateSet('auto', 'sdk', 'roslyn', 'legacy')][string]$BuildEngine = 'auto',
    [string]$AnalyzerPath,
    [switch]$RequireRoslyn
)
$ErrorActionPreference = 'Stop'
$pluginRoot = $PSScriptRoot
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $pluginRoot '..\..'))
. (Join-Path $repoRoot 'scripts\Roslyn.Common.ps1')
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $pluginRoot 'dist' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$toolchain = Resolve-DeviceBatteryRoslynToolchain -BuildEngine $BuildEngine -RequireRoslyn:$RequireRoslyn
$compiler = $toolchain.Compiler
$tempSkinRoot = Join-Path ([IO.Path]::GetTempPath()) ('myfinder-skin-build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempSkinRoot -Force | Out-Null
try {
$effectiveAnalyzer = $AnalyzerPath
if (-not $effectiveAnalyzer -and $toolchain.Engine -in @('sdk', 'roslyn')) {
    $effectiveAnalyzer = Build-DeviceBatteryHandleAnalyzer -ProjectRoot $repoRoot -Toolchain $toolchain -OutputDirectory (Join-Path $tempSkinRoot 'analyzer')
}

$sources = @(Get-ChildItem -LiteralPath (Join-Path $pluginRoot 'src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
# v2.3 shared zero-DLL UI foundation (ThemeTokens6, VectorIconRegistry, ThreeSlicePainter/ShellAssetCache,
# NoActivateMenuHost). Compiled read-only from the main app tree straight into both executables; no extra DLL ships.
$sharedDir = [System.IO.Path]::GetFullPath((Join-Path $pluginRoot '..\..\scripts\src\Shared'))
if (-not (Test-Path -LiteralPath $sharedDir)) { throw ('Missing shared UI sources: ' + $sharedDir) }
$sharedSources = @(Get-ChildItem -LiteralPath $sharedDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
foreach ($required in 'ThemeTokens6.cs', 'VectorIconRegistry.cs', 'ThreeSlicePainter.cs', 'NoActivateMenuHost.cs') {
    if (-not ($sharedSources | Where-Object { (Split-Path -Leaf $_) -eq $required })) { throw ('Missing shared UI source: ' + $required) }
}
$sources = @($sources + $sharedSources)
$manifest = Join-Path $pluginRoot 'src\app.manifest'
$refs = @(
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Runtime.Serialization.dll'
)

# Studio renders shown on the pedestal when no photo of the user's own device is available.
$studio = @(foreach ($kind in 'mouse', 'keyboard', 'headset', 'earbuds', 'gamepad') {
    $png = Join-Path $pluginRoot ('assets\defaults\default-' + $kind + '.png')
    if (-not (Test-Path -LiteralPath $png)) { throw ('Missing studio default image: ' + $png) }
    '/resource:' + $png + ',DefaultStudio.' + $kind
})

$release = Get-Content -LiteralPath (Join-Path $repoRoot 'release.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$iconPath = Join-Path $repoRoot 'assets\app-icon.ico'
$assemblyInfo = Join-Path $OutputDirectory 'AssemblyInfo.plugin.generated.cs'
$assemblyText = @'
using System.Reflection;
[assembly: AssemblyTitle("MyFinder Transparent Skin Widget")]
[assembly: AssemblyProduct("MyFinder Device Battery")]
[assembly: AssemblyDescription("Desktop skin and companion widget plugin for MyFinder Device Battery")]
[assembly: AssemblyVersion("{ASSEMBLY}")]
[assembly: AssemblyFileVersion("{ASSEMBLY}")]
[assembly: AssemblyInformationalVersion("{VERSION}")]
'@
[IO.File]::WriteAllText($assemblyInfo, $assemblyText.Replace('{ASSEMBLY}', $release.assemblyVersion).Replace('{VERSION}', $release.version), (New-Object Text.UTF8Encoding($false)))
$exePath = Join-Path $OutputDirectory 'MyFinderSkinWidget.exe'
if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) { throw ('Missing widget icon: ' + $iconPath) }
$iconArg = @('/win32icon:' + $iconPath)
$skinCscArgs = @('/target:winexe', '/platform:x64', '/optimize+', '/debug:pdbonly') + $iconArg + @(('/win32manifest:' + $manifest)) + $refs + $studio + @(('/out:' + $exePath)) + $sources + @($assemblyInfo)
Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain `
    -ProjectPath (Join-Path $repoRoot 'build\MyFinderSkinWidget.csproj') `
    -OutputDirectory $OutputDirectory `
    -IntermediateDirectory (Join-Path $tempSkinRoot 'obj\MyFinderSkinWidget') `
    -AnalyzerPath $effectiveAnalyzer `
    -AssemblyInfoPath $assemblyInfo `
    -TargetLabel 'MyFinderSkinWidget.exe' `
    -CscArgs $skinCscArgs
Remove-Item -LiteralPath $assemblyInfo -Force -ErrorAction SilentlyContinue
} finally {
    if (Test-Path -LiteralPath $tempSkinRoot) {
        Remove-Item -LiteralPath $tempSkinRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$destSkins = Join-Path $OutputDirectory 'skins'
if (Test-Path -LiteralPath $destSkins) { Remove-Item -LiteralPath $destSkins -Recurse -Force }
New-Item -ItemType Directory -Path $destSkins -Force | Out-Null
Copy-Item -Path (Join-Path $pluginRoot 'skins\*') -Destination $destSkins -Force

Write-Host ('BUILD OK: ' + $exePath + ' (' + (Get-Item -LiteralPath $exePath).Length + ' bytes)')

if (-not $SkipTests) {
    $testOut = Join-Path $env:TEMP ('myfinder-skin-tests-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
    New-Item -ItemType Directory -Path $testOut -Force | Out-Null
    $previousDataDir = $env:MYFINDER_DATA_DIR
    $previousSkinDataDir = $env:MYFINDER_SKIN_DATA_DIR
    try {
        # Tests log simulated faults and exit states; keep them out of the real user data folders.
        $env:MYFINDER_DATA_DIR = Join-Path $testOut 'data'
        $env:MYFINDER_SKIN_DATA_DIR = Join-Path $testOut 'skin-data'
        New-Item -ItemType Directory -Path $env:MYFINDER_DATA_DIR, $env:MYFINDER_SKIN_DATA_DIR -Force | Out-Null
        $testExe = Join-Path $testOut 'SkinWidgetTests.exe'
        & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:SkinWidgetTests $refs $studio ("/out:" + $testExe) $sources (Join-Path $pluginRoot 'tests\SkinWidgetTests.cs') (Join-Path $pluginRoot 'tests\CompanionWidgetTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'SkinWidgetTests compile failed.' }
        # Third argument: the repository's assets/ui-v2, so the shell tests exercise the shipped bitmaps.
        $uiV2Dir = [System.IO.Path]::GetFullPath((Join-Path $pluginRoot '..\..\assets\ui-v2'))
        & $testExe $testOut $destSkins $uiV2Dir
        if ($LASTEXITCODE -ne 0) { throw 'SkinWidgetTests failed.' }
    } finally {
        $env:MYFINDER_DATA_DIR = $previousDataDir
        $env:MYFINDER_SKIN_DATA_DIR = $previousSkinDataDir
        if (Test-Path -LiteralPath $testOut) { Remove-Item -LiteralPath $testOut -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
