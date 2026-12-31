<#
.SYNOPSIS
    Measures honest steady-state RAM, CPU (seconds/minute), handle, and thread usage
    for MyFinder Device Battery (AtkMouseBattery.exe + child engine python.exe).

.DESCRIPTION
    Samples live OS process counters at fixed intervals without calling EmptyWorkingSet
    or altering process memory behavior. Supports attaching to an already-running instance
    (-AttachRunning) or launching a specific packaged binary (-ExePath), writing per-sample
    CSV and summary JSON, and optionally comparing against a baseline summary JSON.
#>
[CmdletBinding(DefaultParameterSetName='Attach')]
param(
    [Parameter(ParameterSetName='Attach')]
    [switch]$AttachRunning,

    [Parameter(ParameterSetName='Launch',Mandatory=$true)]
    [string]$ExePath,

    [string]$OutputDirectory,
    [string]$Label = 'steady-state',
    [ValidateRange(1,60)]
    [int]$IntervalSeconds = 2,
    [ValidateRange(6,3600)]
    [int]$DurationSeconds = 60,
    [ValidateRange(0,300)]
    [int]$WarmupSeconds = 10,
    [string]$ZipPath,
    [string]$CompareWith,
    [double]$MaxIdleCpuPercent = 0,
    [double]$MaxPrivateGrowthMB = 0,
    [double]$MaxHandleSlopePerHour = 0
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root 'tmp\bench'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$safeLabel = ($Label -replace '[^0-9A-Za-z._-]+', '-').Trim('-')
if ([string]::IsNullOrWhiteSpace($safeLabel)) { $safeLabel = 'steady-state' }

function Get-Percentile([double[]]$Values, [double]$Percentile) {
    if (-not $Values -or $Values.Count -eq 0) { return 0.0 }
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 1) { return [math]::Round([double]$sorted[0], 3) }
    $rank = ($Percentile / 100.0) * ($sorted.Count - 1)
    $low = [int][math]::Floor($rank)
    $high = [int][math]::Ceiling($rank)
    if ($low -eq $high) { return [math]::Round([double]$sorted[$low], 3) }
    $frac = $rank - $low
    return [math]::Round(([double]$sorted[$low] + $frac * ([double]$sorted[$high] - [double]$sorted[$low])), 3)
}

function Get-TreeProcessIds([int]$RootPid, $CimSession) {
    $all = @(Get-CimInstance -CimSession $CimSession -ClassName Win32_Process -Property ProcessId,ParentProcessId,Name,ExecutablePath)
    $known = New-Object 'System.Collections.Generic.HashSet[int]'
    $null = $known.Add($RootPid)
    for ($round = 0; $round -lt 4; $round++) {
        foreach ($row in $all) {
            $childId = [int]$row.ProcessId
            if ($childId -eq $PID) { continue }
            if ($known.Contains([int]$row.ParentProcessId)) {
                $null = $known.Add($childId)
            }
        }
    }
    return @($all | Where-Object { $known.Contains([int]$_.ProcessId) -and [int]$_.ProcessId -ne $PID })
}

function Read-ProcessSnapshot([int]$RootPid, $CimSession) {
    $rows = Get-TreeProcessIds $RootPid $CimSession
    $uiPrivate = [long]0; $uiWs = [long]0; $uiCpu = 0.0; $uiHandles = 0; $uiThreads = 0
    $pyPrivate = [long]0; $pyWs = [long]0; $pyCpu = 0.0; $pyHandles = 0; $pyThreads = 0; $pyCount = 0
    $otherPrivate = [long]0; $otherWs = [long]0; $otherCpu = 0.0; $otherHandles = 0; $otherThreads = 0; $otherCount = 0
    $aliveRoot = $false

    foreach ($row in $rows) {
        $procId = [int]$row.ProcessId
        $proc = $null
        try {
            $proc = Get-Process -Id $procId -ErrorAction Stop
            $priv = [long]$proc.PrivateMemorySize64
            $ws = [long]$proc.WorkingSet64
            $cpu = [double]$proc.TotalProcessorTime.TotalSeconds
            $handles = [int]$proc.HandleCount
            $threads = [int]$proc.Threads.Count
            if ($procId -eq $RootPid) {
                $aliveRoot = $true
                $uiPrivate += $priv; $uiWs += $ws; $uiCpu += $cpu; $uiHandles += $handles; $uiThreads += $threads
            } elseif ($row.Name -match '^pythonw?\.exe$') {
                $pyCount++
                $pyPrivate += $priv; $pyWs += $ws; $pyCpu += $cpu; $pyHandles += $handles; $pyThreads += $threads
            } else {
                $otherCount++
                $otherPrivate += $priv; $otherWs += $ws; $otherCpu += $cpu; $otherHandles += $handles; $otherThreads += $threads
            }
        } catch {
            continue
        } finally {
            if ($proc) { $proc.Dispose() }
        }
    }

    return [pscustomobject][ordered]@{
        AliveRoot      = $aliveRoot
        TimestampUtc   = [DateTime]::UtcNow.ToString('o')
        UiPrivateMB    = [math]::Round($uiPrivate / 1MB, 3)
        UiWorkingSetMB = [math]::Round($uiWs / 1MB, 3)
        UiCpuSec       = [math]::Round($uiCpu, 4)
        UiHandles      = $uiHandles
        UiThreads      = $uiThreads
        PyCount        = $pyCount
        PyPrivateMB    = [math]::Round($pyPrivate / 1MB, 3)
        PyWorkingSetMB = [math]::Round($pyWs / 1MB, 3)
        PyCpuSec       = [math]::Round($pyCpu, 4)
        PyHandles      = $pyHandles
        PyThreads      = $pyThreads
        TotalPrivateMB = [math]::Round(($uiPrivate + $pyPrivate + $otherPrivate) / 1MB, 3)
        TotalWorkingMB = [math]::Round(($uiWs + $pyWs + $otherWs) / 1MB, 3)
        TotalCpuSec    = [math]::Round(($uiCpu + $pyCpu + $otherCpu), 4)
        TotalHandles   = ($uiHandles + $pyHandles + $otherHandles)
        TotalThreads   = ($uiThreads + $pyThreads + $otherThreads)
    }
}

$launchedProcess = $null
$cimSession = $null
$targetPid = 0
$targetPath = ''

try {
    $cimSession = New-CimSession
    if ($PSCmdlet.ParameterSetName -eq 'Launch') {
        $resolvedExe = [IO.Path]::GetFullPath($ExePath)
        if (-not (Test-Path -LiteralPath $resolvedExe -PathType Leaf)) {
            throw ('Executable not found: ' + $resolvedExe)
        }
        $targetPath = $resolvedExe
        $launchedProcess = Start-Process -FilePath $resolvedExe -WorkingDirectory (Split-Path -Parent $resolvedExe) -PassThru
        $targetPid = $launchedProcess.Id
    } else {
        $existing = @(Get-Process -Name 'AtkMouseBattery' -ErrorAction SilentlyContinue | Sort-Object StartTime)
        if ($existing.Count -eq 0) {
            throw 'No running AtkMouseBattery process found. Start the app or pass -ExePath.'
        }
        $targetPid = $existing[0].Id
        try { $targetPath = $existing[0].Path } catch { $targetPath = '' }
        foreach ($p in $existing) { $p.Dispose() }
    }

    if ($WarmupSeconds -gt 0) {
        Start-Sleep -Seconds $WarmupSeconds
    }

    $samples = New-Object 'System.Collections.Generic.List[object]'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $startSnap = Read-ProcessSnapshot $targetPid $cimSession
    if (-not $startSnap.AliveRoot) {
        throw ('Target AtkMouseBattery process exited during warmup (PID ' + $targetPid + ').')
    }
    $samples.Add($startSnap)

    while ($sw.Elapsed.TotalSeconds -lt $DurationSeconds) {
        $remainingMs = [int][math]::Max(100, [math]::Min($IntervalSeconds * 1000, ($DurationSeconds - $sw.Elapsed.TotalSeconds) * 1000))
        Start-Sleep -Milliseconds $remainingMs
        $snap = Read-ProcessSnapshot $targetPid $cimSession
        if (-not $snap.AliveRoot) {
            throw ('Target AtkMouseBattery process exited during sampling (PID ' + $targetPid + ').')
        }
        $samples.Add($snap)
    }
    $sw.Stop()

    $endSnap = $samples[$samples.Count - 1]
    $elapsedSec = [math]::Max(0.1, $sw.Elapsed.TotalSeconds)
    $uiCpuPerMin = [math]::Round([math]::Max(0.0, ($endSnap.UiCpuSec - $startSnap.UiCpuSec)) * 60.0 / $elapsedSec, 3)
    $pyCpuPerMin = [math]::Round([math]::Max(0.0, ($endSnap.PyCpuSec - $startSnap.PyCpuSec)) * 60.0 / $elapsedSec, 3)
    $totalCpuPerMin = [math]::Round([math]::Max(0.0, ($endSnap.TotalCpuSec - $startSnap.TotalCpuSec)) * 60.0 / $elapsedSec, 3)

    $csvPath = Join-Path $OutputDirectory ($safeLabel + '-samples.csv')
    $samples | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding UTF8

    $zipBytes = $null
    if ($ZipPath -and (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
        $zipBytes = (Get-Item -LiteralPath $ZipPath).Length
    }

    $totalPrivArr = @($samples | ForEach-Object { [double]$_.TotalPrivateMB })
    $totalWsArr = @($samples | ForEach-Object { [double]$_.TotalWorkingMB })
    $uiPrivArr = @($samples | ForEach-Object { [double]$_.UiPrivateMB })
    $pyPrivArr = @($samples | ForEach-Object { [double]$_.PyPrivateMB })
    $handlesArr = @($samples | ForEach-Object { [double]$_.TotalHandles })
    $logicalCpuCount = [math]::Max(1, [Environment]::ProcessorCount)
    $idleCpuPercent = [math]::Round(($totalCpuPerMin / 60.0 / $logicalCpuCount) * 100.0, 4)
    $privateGrowthMB = [math]::Round(($endSnap.TotalPrivateMB - $startSnap.TotalPrivateMB), 3)
    $handleSlopePerHour = [math]::Round((($endSnap.TotalHandles - $startSnap.TotalHandles) * 3600.0 / $elapsedSec), 2)

    $gateResults = [ordered]@{}
    $gateFailed = $false
    if ($MaxIdleCpuPercent -gt 0) {
        $cpuOk = ($idleCpuPercent -le $MaxIdleCpuPercent)
        if (-not $cpuOk) { $gateFailed = $true }
        $gateResults['idleCpuPercent'] = [ordered]@{ actual = $idleCpuPercent; max = $MaxIdleCpuPercent; passed = $cpuOk }
    }
    if ($MaxPrivateGrowthMB -gt 0) {
        $memOk = ($privateGrowthMB -le $MaxPrivateGrowthMB)
        if (-not $memOk) { $gateFailed = $true }
        $gateResults['privateGrowthMB'] = [ordered]@{ actual = $privateGrowthMB; max = $MaxPrivateGrowthMB; passed = $memOk }
    }
    if ($MaxHandleSlopePerHour -gt 0) {
        $hdlOk = ($handleSlopePerHour -le $MaxHandleSlopePerHour)
        if (-not $hdlOk) { $gateFailed = $true }
        $gateResults['handleSlopePerHour'] = [ordered]@{ actual = $handleSlopePerHour; max = $MaxHandleSlopePerHour; passed = $hdlOk }
    }

    $summary = [ordered]@{
        schema             = 1
        label              = $safeLabel
        measuredAtUtc      = [DateTime]::UtcNow.ToString('o')
        pid                = $targetPid
        exePath            = $targetPath
        warmupSeconds      = $WarmupSeconds
        durationSeconds    = [math]::Round($elapsedSec, 2)
        intervalSeconds    = $IntervalSeconds
        sampleCount        = $samples.Count
        zipBytes           = $zipBytes
        zipMB              = if ($null -ne $zipBytes) { [math]::Round($zipBytes / 1MB, 3) } else { $null }
        uiPrivateMedianMB  = Get-Percentile $uiPrivArr 50
        pyPrivateMedianMB  = Get-Percentile $pyPrivArr 50
        totalPrivateMedianMB = Get-Percentile $totalPrivArr 50
        totalPrivateP95MB  = Get-Percentile $totalPrivArr 95
        totalPrivateMaxMB  = [math]::Round(($totalPrivArr | Measure-Object -Maximum).Maximum, 3)
        totalWorkingMedianMB = Get-Percentile $totalWsArr 50
        totalHandlesMedian = [int][math]::Round((Get-Percentile $handlesArr 50), 0)
        totalHandlesMax    = [int]($handlesArr | Measure-Object -Maximum).Maximum
        uiCpuSecPerMin     = $uiCpuPerMin
        pyCpuSecPerMin     = $pyCpuPerMin
        totalCpuSecPerMin  = $totalCpuPerMin
        idleCpuPercent     = $idleCpuPercent
        privateGrowthMB    = $privateGrowthMB
        handleSlopePerHour = $handleSlopePerHour
        gates              = if ($gateResults.Count -gt 0) { $gateResults } else { $null }
        csvPath            = $csvPath
    }

    $summaryPath = Join-Path $OutputDirectory ($safeLabel + '-summary.json')
    [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))

    if ($CompareWith -and (Test-Path -LiteralPath $CompareWith -PathType Leaf)) {
        $base = Get-Content -LiteralPath $CompareWith -Raw -Encoding UTF8 | ConvertFrom-Json
        Write-Host ''
        Write-Host '=== Steady-State Benchmark Comparison ==='
        Write-Host ('Baseline : ' + $base.label + ' (' + $CompareWith + ')')
        Write-Host ('Current  : ' + $summary.label + ' (' + $summaryPath + ')')
        Write-Host ('Private RAM Median : {0:N2} MB -> {1:N2} MB ({2:+0.00;-0.00;0.00} MB)' -f $base.totalPrivateMedianMB, $summary.totalPrivateMedianMB, ($summary.totalPrivateMedianMB - $base.totalPrivateMedianMB))
        Write-Host ('WorkingSet Median  : {0:N2} MB -> {1:N2} MB ({2:+0.00;-0.00;0.00} MB)' -f $base.totalWorkingMedianMB, $summary.totalWorkingMedianMB, ($summary.totalWorkingMedianMB - $base.totalWorkingMedianMB))
        Write-Host ('CPU sec/min        : {0:N3} s/m -> {1:N3} s/m ({2:+0.000;-0.000;0.000} s/m)' -f $base.totalCpuSecPerMin, $summary.totalCpuSecPerMin, ($summary.totalCpuSecPerMin - $base.totalCpuSecPerMin))
        Write-Host ('Handles Median     : {0} -> {1} ({2:+0;-0;0})' -f $base.totalHandlesMedian, $summary.totalHandlesMedian, ($summary.totalHandlesMedian - $base.totalHandlesMedian))
        if ($null -ne $base.zipMB -and $null -ne $summary.zipMB) {
            Write-Host ('Package ZIP Size   : {0:N2} MB -> {1:N2} MB ({2:+0.00;-0.00;0.00} MB)' -f $base.zipMB, $summary.zipMB, ($summary.zipMB - $base.zipMB))
        }
    }

    [pscustomobject]$summary
    if ($gateFailed) {
        Write-Error ('Steady-state benchmark gate failed: ' + ($gateResults | ConvertTo-Json -Compress))
        exit 1
    }
} finally {
    if ($launchedProcess) {
        try {
            $descendants = if ($cimSession) { Get-TreeProcessIds $launchedProcess.Id $cimSession } else { @() }
            foreach ($row in $descendants) {
                if ([int]$row.ProcessId -eq $launchedProcess.Id) { continue }
                $child = Get-Process -Id ([int]$row.ProcessId) -ErrorAction SilentlyContinue
                if ($child) {
                    try { $child.Kill(); $null = $child.WaitForExit(3000) } catch { } finally { $child.Dispose() }
                }
            }
            if (-not $launchedProcess.HasExited) {
                $launchedProcess.Kill()
                $null = $launchedProcess.WaitForExit(5000)
            }
        } catch { } finally {
            $launchedProcess.Dispose()
        }
    }
    if ($cimSession) {
        try { Remove-CimSession -CimSession $cimSession -ErrorAction SilentlyContinue } catch { }
    }
}
