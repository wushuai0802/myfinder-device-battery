[CmdletBinding()]
param(
    [string]$InstallDirectory,[string]$DataDirectory,[string]$StartupDirectory,[string]$ProgramsDirectory,
    [switch]$PreserveStartup,[switch]$StopRunning,[switch]$LaunchAfterInstall,
    # Replace only these interaction boundaries in isolated installer tests.
    [scriptblock]$CanPrompt={
        [Environment]::UserInteractive -and $Host.Name -eq 'ConsoleHost' -and
            -not [Console]::IsInputRedirected -and -not ([Environment]::GetCommandLineArgs() -match '^-NonI')
    },
    [scriptblock]$ConfirmStopRunning={param($Message) Read-Host $Message},
    [scriptblock]$PromptInstallDirectory={param($Message) Read-Host $Message},
    [scriptblock]$RequestExit={
        param($Executable)
        Start-Process -FilePath $Executable -ArgumentList '--exit' -WorkingDirectory (Split-Path -Parent $Executable) -WindowStyle Hidden
    },
    [scriptblock]$StartInstalled={
        param($Executable)
        Start-Process -FilePath $Executable -ArgumentList '--show-updated' -WorkingDirectory (Split-Path -Parent $Executable) -WindowStyle Normal
    },
    [scriptblock]$ReadProcessImagePath={param($Process) $Process.MainModule.FileName},
    [ValidateRange(1,20000)][int]$StopTimeoutMilliseconds=20000
)
$ErrorActionPreference='Stop'
if($StopRunning){[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)}
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
function Expand-DeviceBatteryInstallInput([string]$Raw) {
    if([string]::IsNullOrWhiteSpace($Raw)) { return $null }
    $trimmed=$Raw.Trim()
    if($trimmed.Length -ge 2 -and (($trimmed.StartsWith('"') -and $trimmed.EndsWith('"')) -or ($trimmed.StartsWith("'") -and $trimmed.EndsWith("'")))){
        $trimmed=$trimmed.Substring(1,$trimmed.Length-2).Trim()
    }
    if([string]::IsNullOrWhiteSpace($trimmed)) { return $null }
    if($trimmed -match '^([A-Za-z])(?::[\\/]?)?$') {
        return ($matches[1].ToUpperInvariant()+':\MyFinderDeviceBattery')
    }
    return $trimmed
}
$source=Split-Path -Parent $PSScriptRoot
$data=if($DataDirectory){$DataDirectory}else{Get-DeviceBatteryDataDirectory}
if(-not $StartupDirectory){$StartupDirectory=[Environment]::GetFolderPath('Startup')}
if(-not $ProgramsDirectory){$ProgramsDirectory=[Environment]::GetFolderPath('Programs')}
$previous=$null
$migratingFromPrevious=$null
if(-not [string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $expandedParam=Expand-DeviceBatteryInstallInput $InstallDirectory
    if(-not [string]::IsNullOrWhiteSpace($expandedParam)){ $InstallDirectory=$expandedParam }
}
if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $previous=Read-DeviceBatteryReceipt $data
    $settingsPath=Join-Path $data 'audio-settings.json'
    if(Test-Path -LiteralPath $settingsPath -PathType Leaf) {
        try {
            $cfgJson=Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if($cfgJson -and ($cfgJson.PSObject.Properties.Name -contains 'UpdateInstallDirectory')) {
                $cand=Expand-DeviceBatteryInstallInput ([string]$cfgJson.UpdateInstallDirectory)
                if(-not [string]::IsNullOrWhiteSpace($cand) -and $cand -match '^[A-Za-z]:[\\/]') {
                    $candFull=[IO.Path]::GetFullPath($cand).TrimEnd([char]92)
                    $currentRef=if($previous){[string]$previous.InstallDirectory}else{''}
                    $null=Assert-DeviceBatteryInstallDirectory $candFull $source $data $currentRef
                    $InstallDirectory=$candFull
                    if($previous -and -not [string]::IsNullOrWhiteSpace([string]$previous.InstallDirectory)) {
                        $prevFull=[IO.Path]::GetFullPath([string]$previous.InstallDirectory).TrimEnd([char]92)
                        if($candFull -ine $prevFull) {
                            $migratingFromPrevious=$previous
                            Write-Output ('检测到控制中心预设的安装迁移目录：{0}（原目录：{1}）' -f $candFull,$prevFull)
                        }
                    } else {
                        Write-Output ('检测到控制中心预设的安装目录：{0}' -f $candFull)
                    }
                }
            }
        } catch {
            Write-Verbose ('Pending UpdateInstallDirectory check skipped: ' + $_.Exception.Message)
        }
    }
    if([string]::IsNullOrWhiteSpace($InstallDirectory)) {
        $usePrevious=$false
        if($previous) {
            $prevRoot=try{[IO.Path]::GetPathRoot([string]$previous.InstallDirectory)}catch{''}
            $prevFixed=$false
            if(-not [string]::IsNullOrWhiteSpace($prevRoot) -and $prevRoot -match '^[A-Za-z]:\\$' -and (Test-Path -LiteralPath $prevRoot)) {
                $prevFixed=try{(New-Object IO.DriveInfo($prevRoot)).DriveType -eq [IO.DriveType]::Fixed}catch{$false}
            }
            if(-not $StopRunning -or $prevFixed) {
                $InstallDirectory=$previous.InstallDirectory
                $usePrevious=$true
            }
        }
        if(-not $usePrevious) {
            $defaultDirectory=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\MyFinderDeviceBattery'
            $InstallDirectory=$defaultDirectory
            if($StopRunning -and (& $CanPrompt)) {
                $chosen=$null
                try { $chosen=& $PromptInstallDirectory ("安装目录 [直接回车使用默认路径: {0}]（可输入盘符如 D: 或自定义空目录，如 D:\MyFinderDeviceBattery）" -f $defaultDirectory) }
                catch { $chosen=$null }
                $expandedChosen=Expand-DeviceBatteryInstallInput $chosen
                if(-not [string]::IsNullOrWhiteSpace($expandedChosen)) {
                    $InstallDirectory=$expandedChosen
                    Write-Output ('将安装到目标目录：{0}' -f $InstallDirectory)
                }
            }
        }
    }
}
if($StopRunning -and -not $PreserveStartup) {
    $existingReceipt=if($previous){$previous}else{try{Read-DeviceBatteryReceipt $data}catch{$null}}
    if($existingReceipt) {
        foreach($candidate in (Get-DeviceBatteryShortcutNames)) {
            $approval=try{Get-DeviceBatteryStartupApproval $candidate}catch{$null}
            if($null -ne $approval -and $approval.Length -ge 1 -and $approval[0] -in @(3,7)) {
                $PreserveStartup=$true
                Write-Output '检测到你在 Windows 启动项中曾禁用自启，本次覆盖升级将保留该设置，仅更新程序文件。'
                break
            }
        }
    }
}
if($StopRunning) {
    # Use the same canonical root and executable ownership rules as the transaction.
    $stopDirectory=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd([char]92)
    $runningTarget=Get-DeviceBatteryOwnedProcesses $stopDirectory
    $oldStopDirectory=if($migratingFromPrevious){[IO.Path]::GetFullPath([string]$migratingFromPrevious.InstallDirectory).TrimEnd([char]92)}else{''}
    $runningOldTarget=if(-not [string]::IsNullOrWhiteSpace($oldStopDirectory) -and $oldStopDirectory -ine $stopDirectory){Get-DeviceBatteryOwnedProcesses $oldStopDirectory}else{@()}
    $portableExeToStop=$null
    $portablePidToStop=0
    $portableUnverified=$false
    $instanceStatePath=Join-Path $data 'running-instance.json'
    if(Test-Path -LiteralPath $instanceStatePath -PathType Leaf) {
        try {
            $stateItem=Get-Item -LiteralPath $instanceStatePath -Force
            if(($stateItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $stateItem.Length -gt 65536){throw 'Invalid running instance state file.'}
            $instanceState=Get-Content -LiteralPath $instanceStatePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if($instanceState -and $instanceState.schema -eq 1 -and [int]$instanceState.pid -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$instanceState.executablePath)) {
                $candidateExe=[IO.Path]::GetFullPath([string]$instanceState.executablePath)
                $underStopRoot=$candidateExe.StartsWith($stopDirectory+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)
                $underOldRoot=(-not [string]::IsNullOrWhiteSpace($oldStopDirectory)) -and $candidateExe.StartsWith($oldStopDirectory+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)
                if(-not $underStopRoot -and -not $underOldRoot -and [IO.Path]::GetFileName($candidateExe) -ieq 'AtkMouseBattery.exe' -and (Test-Path -LiteralPath $candidateExe -PathType Leaf)) {
                    $exeItem=Get-Item -LiteralPath $candidateExe -Force
                    if(($exeItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
                        $proc=Get-Process -Id ([int]$instanceState.pid) -ErrorAction SilentlyContinue
                        if($proc) {
                            try {
                                $actualPath=$null
                                $pathDenied=$false
                                try { $actualPath=[string](& $ReadProcessImagePath $proc) } catch { $pathDenied=$true }
                                if(-not $pathDenied -and -not [string]::IsNullOrWhiteSpace($actualPath)) {
                                    if([IO.Path]::GetFullPath($actualPath) -ieq $candidateExe -and $proc.ProcessName -ieq 'AtkMouseBattery') {
                                        $portableExeToStop=$candidateExe
                                        $portablePidToStop=[int]$instanceState.pid
                                    }
                                } elseif($proc.ProcessName -ieq 'AtkMouseBattery') {
                                    # The image path is denied, typically because the instance runs elevated. The name and
                                    # a start time no later than the state file tie this PID to our instance. A PID reused
                                    # by a later process fails the start-time check. Keep it, but report it as unverified.
                                    $startedAt=$null
                                    try { $startedAt=$proc.StartTime.ToUniversalTime() } catch { $startedAt=$null }
                                    if($startedAt -and $startedAt -le $stateItem.LastWriteTimeUtc) {
                                        $portableExeToStop=$candidateExe
                                        $portablePidToStop=[int]$instanceState.pid
                                        $portableUnverified=$true
                                    }
                                }
                            } finally { $proc.Dispose() }
                        }
                    }
                }
            }
        } catch {
            $portableExeToStop=$null
            $portablePidToStop=0
            $portableUnverified=$false
        }
    }
    if(@($runningTarget).Count -gt 0 -or @($runningOldTarget).Count -gt 0 -or $portablePidToStop -gt 0) {
        if(@($runningTarget).Count -gt 0){$null=Assert-DeviceBatteryInstallDirectory $stopDirectory $source $data}
        $cancelled="已取消。请先在托盘图标上右键选择‘退出’，再重新运行安装。"
        if(-not (& $CanPrompt)){throw $cancelled}
        try {$answer=& $ConfirmStopRunning '检测到 MyFinder 设备电量正在运行，安装需要先关闭它。是否自动关闭并继续安装？[Y/N]'}
        catch {throw $cancelled}
        if($answer -cnotmatch '^[Yy]$'){throw $cancelled}
        $clock=[Diagnostics.Stopwatch]::StartNew()
        if(@($runningTarget).Count -gt 0) {
            $executable=Resolve-DeviceBatteryPayloadPath $stopDirectory 'outputs/AtkMouseBattery.exe'
            $null=& $RequestExit $executable
        }
        if(@($runningOldTarget).Count -gt 0) {
            $oldExecutable=Resolve-DeviceBatteryPayloadPath $oldStopDirectory 'outputs/AtkMouseBattery.exe'
            $null=& $RequestExit $oldExecutable
        }
        if($portablePidToStop -gt 0 -and -not [string]::IsNullOrWhiteSpace($portableExeToStop)) {
            $null=& $RequestExit $portableExeToStop
        }
        while(@(Get-DeviceBatteryOwnedProcesses $stopDirectory).Count -gt 0 -or (@($runningOldTarget).Count -gt 0 -and @(Get-DeviceBatteryOwnedProcesses $oldStopDirectory).Count -gt 0) -or ($portablePidToStop -gt 0 -and (Get-Process -Id $portablePidToStop -ErrorAction SilentlyContinue))) {
            $remaining=$StopTimeoutMilliseconds-$clock.ElapsedMilliseconds
            if($remaining -le 0){
                if($portableUnverified -and (Get-Process -Id $portablePidToStop -ErrorAction SilentlyContinue)){throw "检测到旧版 MyFinder 仍在运行，但无法确认它的来源（它可能以管理员身份运行，安装程序无权关闭）。请先在托盘图标上右键选择‘退出’；若它是管理员模式运行，请以管理员身份重新运行安装。"}
                throw "程序没有在 20 秒内退出。请在任务栏托盘图标上右键选择‘退出’，然后重新运行安装。"
            }
            Start-Sleep -Milliseconds ([int][Math]::Min(250,$remaining))
        }
    }
}
$installResult = Install-DeviceBattery -SourceRoot $source -InstallDirectory $InstallDirectory -DataDirectory $data `
    -StartupDirectory $StartupDirectory -ProgramsDirectory $ProgramsDirectory -PreserveStartup:$PreserveStartup
if($migratingFromPrevious) {
    $null = Remove-DeviceBatteryMigratedInstallation $migratingFromPrevious.InstallDirectory $migratingFromPrevious $InstallDirectory
}
if($LaunchAfterInstall) {
    $null = & $StartInstalled $installResult.InstalledExecutable
}
$installResult
