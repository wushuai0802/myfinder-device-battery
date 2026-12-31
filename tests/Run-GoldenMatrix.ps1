<#
.SYNOPSIS
    Builds and executes the 6 themes x P1-P7 x 6 DPI Golden UI Matrix regression check.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [switch]$UpdateBaseline
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root 'tmp\golden-matrix'
}
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework compiler is unavailable.' }

. (Join-Path $root 'scripts\Manifest.Common.ps1')
$sources = @(Get-DeviceBatteryCSharpSources $root | ForEach-Object { $_.FullName })
$sources += Join-Path $PSScriptRoot 'GoldenMatrixTests.cs'

$resources = @('/resource:' + (Join-Path $root 'engine\device_pack_schema.json') + ',DevicePackSchema')
foreach ($res in @(@{ Name = 'SupportConfig'; File = 'support-config.json' }, @{ Name = 'SupportWeChatQr'; File = 'wechat-qr.png' })) {
    $resPath = Join-Path (Join-Path $root 'assets\donate') $res.File
    if (Test-Path -LiteralPath $resPath -PathType Leaf) { $resources += '/resource:' + $resPath + ',' + $res.Name }
}
$binary = Join-Path $OutputDirectory 'GoldenMatrixTests.exe'

& $compiler /nologo /langversion:5 /nowarn:0649 /target:exe /platform:x64 /optimize+ /define:MYFINDER_TESTS /main:GoldenMatrixTests `
    /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/out:$binary" $resources $sources
if ($LASTEXITCODE -ne 0) { throw 'GoldenMatrixTests build failed.' }

$isolated = Join-Path $OutputDirectory ('data-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $isolated | Out-Null
$prevData = $env:MYFINDER_DATA_DIR
$prevSkinData = $env:MYFINDER_SKIN_DATA_DIR
Push-Location -LiteralPath $root
try {
    $env:MYFINDER_DATA_DIR = $isolated
    $env:MYFINDER_SKIN_DATA_DIR = $isolated
    $runArgs = @($OutputDirectory)
    if ($UpdateBaseline) { $runArgs += '--update-baseline' }
    & $binary @runArgs
    $exitCode = $LASTEXITCODE
} finally {
    Pop-Location
    $env:MYFINDER_DATA_DIR = $prevData
    $env:MYFINDER_SKIN_DATA_DIR = $prevSkinData
    Remove-Item -LiteralPath $isolated -Recurse -Force -ErrorAction SilentlyContinue
}
if ($exitCode -ne 0) { throw ('GoldenMatrixTests failed with exit code ' + $exitCode) }
exit 0
