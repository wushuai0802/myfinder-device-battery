param(
    [string]$OutputDirectory,
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$pluginRoot = $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $pluginRoot 'dist' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework 4.x csc.exe is unavailable.' }

$sources = @(Get-ChildItem -LiteralPath (Join-Path $pluginRoot 'src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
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

$exePath = Join-Path $OutputDirectory 'MyFinderSkinWidget.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /debug:pdbonly ("/win32manifest:" + $manifest) $refs $studio ("/out:" + $exePath) $sources
if ($LASTEXITCODE -ne 0) { throw 'MyFinderSkinWidget.exe build failed.' }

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
        & $testExe $testOut $destSkins
        if ($LASTEXITCODE -ne 0) { throw 'SkinWidgetTests failed.' }
    } finally {
        $env:MYFINDER_DATA_DIR = $previousDataDir
        $env:MYFINDER_SKIN_DATA_DIR = $previousSkinDataDir
        if (Test-Path -LiteralPath $testOut) { Remove-Item -LiteralPath $testOut -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
