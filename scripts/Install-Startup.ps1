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
    [ValidateRange(1,20000)][int]$StopTimeoutMilliseconds=20000
)
$ErrorActionPreference='Stop'
if($StopRunning){[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)}
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
$source=Split-Path -Parent $PSScriptRoot
$data=if($DataDirectory){$DataDirectory}else{Get-DeviceBatteryDataDirectory}
if(-not $StartupDirectory){$StartupDirectory=[Environment]::GetFolderPath('Startup')}
if(-not $ProgramsDirectory){$ProgramsDirectory=[Environment]::GetFolderPath('Programs')}
$previous=$null
if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $previous=Read-DeviceBatteryReceipt $data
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
            try { $chosen=& $PromptInstallDirectory ("安装目录 [直接回车使用默认路径: {0}]（也可输入自定义空目录，如 D:\MyFinderDeviceBattery）" -f $defaultDirectory) }
            catch { $chosen=$null }
            if(-not [string]::IsNullOrWhiteSpace($chosen)) {
                $trimmed=$chosen.Trim()
                if($trimmed.Length -ge 2 -and (($trimmed.StartsWith('"') -and $trimmed.EndsWith('"')) -or ($trimmed.StartsWith("'") -and $trimmed.EndsWith("'")))){
                    $trimmed=$trimmed.Substring(1,$trimmed.Length-2).Trim()
                }
                if(-not [string]::IsNullOrWhiteSpace($trimmed)){ $InstallDirectory=$trimmed }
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
    $portableExeToStop=$null
    $portablePidToStop=0
    $instanceStatePath=Join-Path $data 'running-instance.json'
    if(Test-Path -LiteralPath $instanceStatePath -PathType Leaf) {
        try {
            $instanceState=Get-Content -LiteralPath $instanceStatePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if($instanceState -and $instanceState.schema -eq 1 -and [int]$instanceState.pid -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$instanceState.executablePath)) {
                $candidateExe=[IO.Path]::GetFullPath([string]$instanceState.executablePath)
                $underStopRoot=$candidateExe.StartsWith($stopDirectory+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)
                if(-not $underStopRoot -and [IO.Path]::GetFileName($candidateExe) -ieq 'AtkMouseBattery.exe' -and (Test-Path -LiteralPath $candidateExe -PathType Leaf)) {
                    $proc=Get-Process -Id ([int]$instanceState.pid) -ErrorAction SilentlyContinue
                    if($proc) {
                        $actualPath=$null
                        try { $actualPath=$proc.MainModule.FileName } catch { $actualPath=$candidateExe }
                        if([string]::IsNullOrWhiteSpace($actualPath) -or [IO.Path]::GetFullPath($actualPath) -ieq $candidateExe) {
                            $portableExeToStop=$candidateExe
                            $portablePidToStop=[int]$instanceState.pid
                        }
                    }
                }
            }
        } catch {
            $portableExeToStop=$null
            $portablePidToStop=0
        }
    }
    if(@($runningTarget).Count -gt 0 -or $portablePidToStop -gt 0) {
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
        if($portablePidToStop -gt 0 -and -not [string]::IsNullOrWhiteSpace($portableExeToStop)) {
            $null=& $RequestExit $portableExeToStop
        }
        while(@(Get-DeviceBatteryOwnedProcesses $stopDirectory).Count -gt 0 -or ($portablePidToStop -gt 0 -and (Get-Process -Id $portablePidToStop -ErrorAction SilentlyContinue))) {
            $remaining=$StopTimeoutMilliseconds-$clock.ElapsedMilliseconds
            if($remaining -le 0){throw "程序没有在 20 秒内退出。请在任务栏托盘图标上右键选择‘退出’，然后重新运行安装。"}
            Start-Sleep -Milliseconds ([int][Math]::Min(250,$remaining))
        }
    }
}
$installResult = Install-DeviceBattery -SourceRoot $source -InstallDirectory $InstallDirectory -DataDirectory $data `
    -StartupDirectory $StartupDirectory -ProgramsDirectory $ProgramsDirectory -PreserveStartup:$PreserveStartup
if($LaunchAfterInstall) {
    $null = & $StartInstalled $installResult.InstalledExecutable
}
$installResult
