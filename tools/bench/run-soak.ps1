<#
.SYNOPSIS
    Runs the MyFinder R-05 soak and stress gates with standardized thresholds.

.DESCRIPTION
    Supports quick, release30m, nightly8h, and nightly24h modes.
    Executes tools/bench/run-gates.ps1 and optionally tools/bench/measure.ps1
    against either a running instance (-AttachRunning) or a launched executable (-ExePath).
#>
[CmdletBinding(DefaultParameterSetName='GatesOnly')]
param(
    [ValidateSet('quick', 'release30m', 'nightly8h', 'nightly24h')]
    [string]$Mode = 'quick',

    [Parameter(ParameterSetName='Launch', Mandatory=$true)]
    [string]$ExePath,

    [Parameter(ParameterSetName='Attach')]
    [switch]$AttachRunning,

    [string]$OutputDirectory,
    [double]$MaxIdleCpuPercent = 0.15,
    [double]$MaxPrivateGrowthMB = 15.0,
    [double]$MaxHandleSlopePerHour = 1.0
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root 'tmp\soak'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$durations = @{
    quick      = @{ Duration = 30;    Interval = 2;  Warmup = 5 }
    release30m = @{ Duration = 1800;  Interval = 15; Warmup = 15 }
    nightly8h  = @{ Duration = 28800; Interval = 60; Warmup = 30 }
    nightly24h = @{ Duration = 86400; Interval = 60; Warmup = 30 }
}
$cfg = $durations[$Mode]

Write-Host ('[soak] Running handle/DIB/sleep-wake gates (mode=' + $Mode + ')...')
& (Join-Path $PSScriptRoot 'run-gates.ps1') -OutputDirectory (Join-Path $OutputDirectory 'gates')
if ($LASTEXITCODE -ne 0) { throw 'Soak pre-flight gates failed.' }

if ($PSCmdlet.ParameterSetName -eq 'GatesOnly') {
    Write-Host '[soak] Gates-only run completed (pass -ExePath or -AttachRunning to sample steady-state process metrics).'
    exit 0
}

$measureArgs = @{
    OutputDirectory       = (Join-Path $OutputDirectory 'measure')
    Label                 = ('soak-' + $Mode)
    DurationSeconds       = $cfg.Duration
    IntervalSeconds       = $cfg.Interval
    WarmupSeconds         = $cfg.Warmup
    MaxIdleCpuPercent     = $MaxIdleCpuPercent
    MaxPrivateGrowthMB    = $MaxPrivateGrowthMB
    MaxHandleSlopePerHour = $MaxHandleSlopePerHour
}
if ($PSCmdlet.ParameterSetName -eq 'Launch') {
    $measureArgs['ExePath'] = $ExePath
} else {
    $measureArgs['AttachRunning'] = $true
}

Write-Host ('[soak] Running steady-state measurement for ' + $cfg.Duration + 's...')
& (Join-Path $PSScriptRoot 'measure.ps1') @measureArgs
if ($LASTEXITCODE -ne 0) { throw 'Steady-state soak threshold gate failed.' }
Write-Host '[soak] Completed successfully.'
