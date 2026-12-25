<#
.SYNOPSIS
    Builds and runs the handle-leak and sleep/wake gates, then prints one metrics JSON document.

.DESCRIPTION
    Compiles tests/StressAndHandleGateTests.cs with /define:MYFINDER_TESTS and runs it against an
    isolated, temporary data directory. Exits 0 when every gate passes and 1 otherwise.
#>
[CmdletBinding()]
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'tmp\gates' }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$metricsPath = Join-Path $OutputDirectory 'stress-gate-metrics.json'
if (Test-Path -LiteralPath $metricsPath) { Remove-Item -LiteralPath $metricsPath -Force }

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework compiler is unavailable.' }
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'scripts') -Filter '*.cs' -File |
    Where-Object { $_.Name -notin @('Probe.cs', 'Tests.cs', 'AssemblyInfo.cs') } | Sort-Object Name | ForEach-Object { $_.FullName })
$sources += Join-Path $root 'tests\StressAndHandleGateTests.cs'
$resources = @('/resource:' + (Join-Path $root 'engine\device_pack_schema.json') + ',DevicePackSchema')
foreach ($res in @(@{ Name = 'SupportConfig'; File = 'support-config.json' }, @{ Name = 'SupportWeChatQr'; File = 'wechat-qr.png' })) {
    $resPath = Join-Path (Join-Path $root 'assets\donate') $res.File
    if (Test-Path -LiteralPath $resPath -PathType Leaf) { $resources += '/resource:' + $resPath + ',' + $res.Name }
}
$binary = Join-Path $OutputDirectory 'StressAndHandleGateTests.exe'
& $compiler /nologo /langversion:5 /nowarn:0649 /target:exe /platform:x64 /optimize+ /define:MYFINDER_TESTS /main:StressAndHandleGateTests `
    /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/out:$binary" $resources $sources
if ($LASTEXITCODE -ne 0) { throw 'Stress gate build failed.' }

$isolated = Join-Path $OutputDirectory ('data-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $isolated | Out-Null
$previousDataDir = $env:MYFINDER_DATA_DIR
$previousSkinDataDir = $env:MYFINDER_SKIN_DATA_DIR
Push-Location -LiteralPath $root
try {
    $env:MYFINDER_DATA_DIR = $isolated
    $env:MYFINDER_SKIN_DATA_DIR = $isolated
    & $binary $OutputDirectory | Out-Host
    $exitCode = $LASTEXITCODE
} finally {
    Pop-Location
    $env:MYFINDER_DATA_DIR = $previousDataDir
    $env:MYFINDER_SKIN_DATA_DIR = $previousSkinDataDir
    Remove-Item -LiteralPath $isolated -Recurse -Force -ErrorAction SilentlyContinue
}
if (-not (Test-Path -LiteralPath $metricsPath -PathType Leaf)) { throw ('Gates ended without metrics (exit code ' + $exitCode + ').') }
Get-Content -LiteralPath $metricsPath -Raw -Encoding UTF8
if ($exitCode -ne 0) { exit 1 }
exit 0
