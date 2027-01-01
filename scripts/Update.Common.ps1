# Update policy delegates directory/receipt ownership to the existing installer.
. (Join-Path $PSScriptRoot 'Install.Common.ps1')

function Test-DeviceBatteryUpdateInstallation([string]$Executable,[string]$DataDirectory) {
    try {
        $exe=[IO.Path]::GetFullPath($Executable)
        if([IO.Path]::GetFileName($exe) -cne 'AtkMouseBattery.exe' -or -not (Test-Path -LiteralPath $exe -PathType Leaf)){return $false}
        $layout=Resolve-DeviceBatteryInstallLayout $exe
        if($null -eq $layout){return $false}
        $root=$layout.InstallRoot
        $receipt=Read-DeviceBatteryReceipt $DataDirectory
        if(-not $receipt -or [IO.Path]::GetFullPath($receipt.InstallDirectory).TrimEnd([char]92) -ine $root.TrimEnd([char]92)){return $false}
        if(-not (Test-Path -LiteralPath (Join-Path $root '.myfinder-device-battery-install.json') -PathType Leaf)){return $false}
        if($layout.Layout -ceq 'slots'){
            $ptr=Read-DeviceBatteryCurrentPointer $root
            if($null -eq $ptr){return $false}
        }
        $null=Assert-DeviceBatteryInstallDirectory $root $root $DataDirectory
        return $true
    }catch{return $false}
}

function ConvertFrom-DeviceBatterySemVer([string]$Version) {
    if([string]::IsNullOrWhiteSpace($Version)){return $null}
    if($Version.Trim() -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.(0|[1-9][0-9]*))?$'){return $null}
    $isBeta=$null -ne $Matches[4] -and $Matches[4].Length -gt 0
    return [pscustomobject]@{
        Major=[int]$Matches[1]
        Minor=[int]$Matches[2]
        Patch=[int]$Matches[3]
        IsBeta=$isBeta
        Beta=if($isBeta){[int]$Matches[4]}else{0}
    }
}

function Compare-DeviceBatterySemVer([string]$Left,[string]$Right) {
    $l=ConvertFrom-DeviceBatterySemVer $Left
    $r=ConvertFrom-DeviceBatterySemVer $Right
    if($null -eq $l -or $null -eq $r){return $null}
    foreach($field in @('Major','Minor','Patch')){
        if($l.$field -ne $r.$field){if($l.$field -lt $r.$field){return -1}else{return 1}}
    }
    if(-not $l.IsBeta -and $r.IsBeta){return 1}
    if($l.IsBeta -and -not $r.IsBeta){return -1}
    if($l.IsBeta -and $r.IsBeta -and $l.Beta -ne $r.Beta){if($l.Beta -lt $r.Beta){return -1}else{return 1}}
    return 0
}

function Get-DeviceBatteryDirectoryVersion([string]$Directory) {
    if([string]::IsNullOrWhiteSpace($Directory) -or -not (Test-Path -LiteralPath $Directory -PathType Container)){return $null}
    try {
        $dirItem=Get-Item -LiteralPath $Directory -Force
        if(($dirItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){return $null}
        $releasePath=$null
        $currentPath=Join-Path $Directory 'current.json'
        if(Test-Path -LiteralPath $currentPath -PathType Leaf){
            $currItem=Get-Item -LiteralPath $currentPath -Force
            if(($currItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $currItem.Length -le 65536){
                $ptr=[IO.File]::ReadAllText($currentPath,(New-Object Text.UTF8Encoding($false))) | ConvertFrom-Json
                if($ptr -and $ptr.activeSlot -and (Test-DeviceBatterySlotName ([string]$ptr.activeSlot))){
                    $releasePath=Join-Path (Join-Path $Directory ([string]$ptr.activeSlot)) 'release.json'
                }
            }
        }
        if($null -eq $releasePath){$releasePath=Join-Path $Directory 'release.json'}
        if(-not (Test-Path -LiteralPath $releasePath -PathType Leaf)){return $null}
        $relItem=Get-Item -LiteralPath $releasePath -Force
        if(($relItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $relItem.Length -gt 65536){return $null}
        $doc=[IO.File]::ReadAllText($releasePath,(New-Object Text.UTF8Encoding($false))) | ConvertFrom-Json
        $ver=if($doc -and $doc.version){([string]$doc.version).Trim()}else{''}
        if($null -ne (ConvertFrom-DeviceBatterySemVer $ver)){return $ver}
        return $null
    } catch { return $null }
}

function ConvertTo-DeviceBatteryUpdateArgument([string]$Value) {
    # All callers supply filesystem paths, decimal IDs, ISO timestamps or strict versions.
    if($Value.Contains('"') -or $Value.Contains([char]0) -or $Value.EndsWith('\')){throw 'Invalid update process argument.'}
    return '"'+$Value+'"'
}

function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000) {
    $parent=$null
    try {
        try{$parent=[Diagnostics.Process]::GetProcessById($ParentId)}catch [ArgumentException]{return $true}
        $expected=[DateTime]::Parse($ParentStartUtc,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
        if($parent.StartTime.ToUniversalTime().Ticks -ne $expected.Ticks -or $parent.MainModule.FileName -ine $Executable){throw 'The waiting process identity changed.'}
        # Never terminate the application or its readers. Normal --exit must finish settings writes.
        return $parent.WaitForExit($TimeoutMilliseconds)
    }catch {
        # The normal exit may race process identity inspection; a confirmed exited parent is safe.
        if($parent){try{if($parent.HasExited){return $true}}catch{}}
        throw
    }finally{if($parent){$parent.Dispose()}}
}

# Chooses the independent re-verification for a prepared work directory:
#  - online / checksum-signed ZIP: --verify-update-package (SHA256SUMS.txt + .sig), extracts to 'verified'
#  - local ZIP signed by package-manifest.json.sig: --verify-local-zip, extracts to 'verified'
#  - local UNPACKED folder (no ZIP was ever copied; the app staged it as 'package'):
#    --verify-unpacked-package on that folder in place (UpdateValidation.cs RunCliVerifyUnpacked).
function Get-DeviceBatteryPackageVerification([string]$WorkDirectory,[string]$Version) {
    $verified=Join-Path $WorkDirectory 'verified'
    $staged=Join-Path $WorkDirectory 'package'
    $zipPath=Join-Path $WorkDirectory ('myfinder-device-battery-v'+$Version+'-windows-x64.zip')
    $sumsPath=Join-Path $WorkDirectory 'SHA256SUMS.txt'
    $sumsSigPath=Join-Path $WorkDirectory 'SHA256SUMS.txt.sig'
    $manifestSigPath=Join-Path $WorkDirectory 'package-manifest.json.sig'
    $hasZip=Test-Path -LiteralPath $zipPath -PathType Leaf
    $hasSums=Test-Path -LiteralPath $sumsPath -PathType Leaf
    $hasManifestSig=Test-Path -LiteralPath $manifestSigPath -PathType Leaf
    if($hasManifestSig -and -not $hasSums -and -not $hasZip) {
        if(-not (Test-Path -LiteralPath $staged -PathType Container)){throw 'The unpacked update package is missing.'}
        return [pscustomobject]@{Kind='unpacked';Package=$staged;Arguments=@('--verify-unpacked-package',$staged,$Version,$manifestSigPath)}
    }
    if($hasManifestSig -and -not $hasSums) {
        return [pscustomobject]@{Kind='local-zip';Package=$verified;Arguments=@('--verify-local-zip',$zipPath,$Version,$verified,$manifestSigPath)}
    }
    return [pscustomobject]@{Kind='update-package';Package=$verified;Arguments=@('--verify-update-package',$zipPath,$sumsPath,$sumsSigPath,$Version,$verified)}
}

function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version) {
    $plan=Get-DeviceBatteryPackageVerification $WorkDirectory $Version
    $package=$plan.Package
    $arguments=$plan.Arguments
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=$Executable;$info.Arguments=(@($arguments|ForEach-Object {ConvertTo-DeviceBatteryUpdateArgument $_}) -join ' ')
    $info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $process=[Diagnostics.Process]::Start($info)
    try {
        if(-not $process.WaitForExit(120000)){throw 'The independent signature/package verification timed out.'}
        if($process.ExitCode -ne 0){throw 'The independent signature/package verification failed.'}
    }finally{$process.Dispose()}
    return $package
}

function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory,[switch]$UseSlots,[switch]$DeferSlotCommit) {
    # Only this verified package's normal entry point may mutate the installation.
    $argsMap=@{InstallDirectory=$InstallDirectory;DataDirectory=$DataDirectory;PreserveStartup=$true}
    if($UseSlots){$argsMap.UseSlots=$true}
    if($DeferSlotCommit){$argsMap.DeferSlotCommit=$true}
    & (Join-Path $Package 'scripts\Install-Startup.ps1') @argsMap
}

function Test-DeviceBatteryHealthSignal([string]$HealthPath,[string]$Executable,[string]$ExpectedVersion,[int]$ProcessId,[string]$ExpectedBootToken='',[Nullable[DateTime]]$ExpectedStartUtc=$null) {
    try {
        if(-not (Test-Path -LiteralPath $HealthPath -PathType Leaf)){return $false}
        $item=Get-Item -LiteralPath $HealthPath -Force
        if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $item.Length -le 0 -or $item.Length -gt 65536){return $false}
        $raw=[IO.File]::ReadAllText($HealthPath,(New-Object Text.UTF8Encoding($false)))
        $doc=$raw | ConvertFrom-Json
        if($null -eq $doc -or $doc.schema -ne 1){return $false}
        if($doc.uiLoopAlive -ne $true -or $doc.engineReady -ne $true){return $false}
        if([string]$doc.version -cne $ExpectedVersion){return $false}
        if([int]$doc.pid -ne $ProcessId){return $false}
        $expectedFull=[IO.Path]::GetFullPath($Executable).TrimEnd([char]92)
        $actualFull=[IO.Path]::GetFullPath([string]$doc.executablePath).TrimEnd([char]92)
        if($actualFull -ine $expectedFull){return $false}
        if(-not [string]::IsNullOrWhiteSpace($ExpectedBootToken) -and ([string]$doc.bootToken -cne $ExpectedBootToken)){return $false}
        if($null -ne $ExpectedStartUtc -and -not [string]::IsNullOrWhiteSpace([string]$doc.processStartTimeUtc)){
            [DateTime]$actualStart=[DateTime]::MinValue
            if(-not [DateTime]::TryParse([string]$doc.processStartTimeUtc,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal,[ref]$actualStart)){return $false}
            # Windows PowerShell 5.1 unboxes [Nullable[DateTime]] to [DateTime] (no .Value); PS 7 may keep Nullable.
            $expectedUtc = if ($ExpectedStartUtc -is [DateTime]) { $ExpectedStartUtc.ToUniversalTime() } else { $ExpectedStartUtc.Value.ToUniversalTime() }
            if([Math]::Abs(($actualStart - $expectedUtc).TotalSeconds) -gt 5.0){return $false}
        }
        return $true
    }catch{return $false}
}

function Register-DeviceBatteryBootFailure([string]$DataDirectory,[string]$Version,[string]$Reason) {
    $path=Join-Path $DataDirectory 'update-boot-failures.json'
    $count=1
    try {
        if(Test-Path -LiteralPath $path -PathType Leaf){
            $item=Get-Item -LiteralPath $path -Force
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $item.Length -le 16384){
                $prev=Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
                if($prev -and ([string]$prev.version -ceq $Version) -and ($prev.consecutiveFailures -is [ValueType])){
                    $count=[int]$prev.consecutiveFailures+1
                }
            }
        }
    }catch{}
    $record=[ordered]@{schema=1;version=$Version;consecutiveFailures=$count;lastReason=$Reason;updatedAtUtc=[DateTime]::UtcNow.ToString('o')}
    try{Write-DeviceBatteryTextAtomic $path ($record|ConvertTo-Json)}catch{try{Write-DeviceBatteryUpdateLogLine $DataDirectory 'boot-failure-write-error' $Version $_.Exception.Message}catch{}}
    return $count
}

function Clear-DeviceBatteryBootFailure([string]$DataDirectory) {
    $path=Join-Path $DataDirectory 'update-boot-failures.json'
    try {
        if(Test-Path -LiteralPath $path -PathType Leaf){
            $item=Get-Item -LiteralPath $path -Force
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0){
                Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
            }
        }
    }catch{}
}

function Backup-DeviceBatteryStableInstallation([string]$InstallDirectory,[string]$DataDirectory,[string]$SnapshotRoot) {
    $root=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd([char]92)
    $receipt=Read-DeviceBatteryReceipt $DataDirectory
    if($null -eq $receipt -or $receipt.Schema -notin @(1,2)){return $null}
    if([IO.Path]::GetFullPath([string]$receipt.InstallDirectory).TrimEnd([char]92) -ine $root){return $null}
    $snapshotVersion=[string]$receipt.Version
    $backupFiles=$null
    if($receipt.Schema -eq 2){
        $backupFiles=@($receipt.Files)
    } else {
        # Schema 1 receipts (e.g. Inno Setup 2.4.0/2.4.1 installs) omit Files.
        # Derive payload ownership strictly from the verified on-disk package-manifest.json; fail closed on any error.
        try {
            $manifest=Read-DeviceBatteryPackageManifest $root
            if(-not [string]::IsNullOrWhiteSpace($snapshotVersion) -and $manifest.version -cne $snapshotVersion){return $null}
            if([string]::IsNullOrWhiteSpace($snapshotVersion)){$snapshotVersion=[string]$manifest.version}
            $backupFiles=@($manifest.files)
            if($backupFiles.Count -eq 0){return $null}
        } catch {
            return $null
        }
    }
    $payloadRoot=Join-Path $SnapshotRoot 'payload'
    New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
    $copied=New-Object 'System.Collections.Generic.List[string]'
    foreach($entry in $backupFiles) {
        $rel=[string]$entry.path
        $src=Resolve-DeviceBatteryPayloadPath $root $rel
        if(-not (Test-Path -LiteralPath $src -PathType Leaf)){continue}
        $dst=Resolve-DeviceBatteryPayloadPath $payloadRoot $rel
        New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
        Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
        $copied.Add($rel)
    }
    foreach($meta in @('.myfinder-device-battery-install.json','package-manifest.json')) {
        $metaSrc=Join-Path $root $meta
        if(Test-Path -LiteralPath $metaSrc -PathType Leaf){
            $metaItem=Get-Item -LiteralPath $metaSrc -Force
            if(($metaItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0){
                Copy-Item -LiteralPath $metaSrc -Destination (Join-Path $SnapshotRoot $meta) -Force -ErrorAction Stop
            }
        }
    }
    $receiptSrc=Join-Path $DataDirectory 'install.json'
    if(Test-Path -LiteralPath $receiptSrc -PathType Leaf){
        Copy-Item -LiteralPath $receiptSrc -Destination (Join-Path $SnapshotRoot 'install.json') -Force -ErrorAction Stop
    }
    # Record every existing relative file so rollback removes newly added files deterministically even if the new receipt is unreadable.
    $existingSet=New-Object 'System.Collections.Generic.List[string]'
    $prefixLen=$root.Length+1
    foreach($f in @(Get-ChildItem -LiteralPath $root -Recurse -File -Force -ErrorAction Stop)){
        if(($f.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){continue}
        if($f.FullName.Length -gt $prefixLen){
            $existingSet.Add($f.FullName.Substring($prefixLen).Replace('\','/'))
        }
    }
    return [pscustomobject]@{
        SnapshotRoot=$SnapshotRoot
        PayloadRoot=$payloadRoot
        Version=$snapshotVersion
        InstallDirectory=$root
        Files=$copied.ToArray()
        ExistingFiles=$existingSet.ToArray()
    }
}

function Restore-DeviceBatteryStableInstallation($Snapshot,[string]$DataDirectory) {
    if($null -eq $Snapshot -or [string]::IsNullOrWhiteSpace($Snapshot.SnapshotRoot)){return $false}
    $root=$Snapshot.InstallDirectory
    $incomplete=$false
    $knownOld=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach($f in @($Snapshot.Files)){$null=$knownOld.Add(([string]$f).Replace('\','/'))}
    foreach($f in @($Snapshot.ExistingFiles)){$null=$knownOld.Add(([string]$f).Replace('\','/'))}
    $null=$knownOld.Add('.myfinder-device-battery-install.json')
    $null=$knownOld.Add('package-manifest.json')
    $newReceipt=try{Read-DeviceBatteryReceipt $DataDirectory}catch{$null}
    $toDelete=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    if($newReceipt -and $newReceipt.Schema -eq 2 -and [IO.Path]::GetFullPath([string]$newReceipt.InstallDirectory).TrimEnd([char]92) -ieq $root){
        foreach($entry in @($newReceipt.Files)){
            $rel=([string]$entry.path).Replace('\','/')
            if(-not $knownOld.Contains($rel)){$null=$toDelete.Add($rel)}
        }
    }
    if($Snapshot.ExistingFiles -and @($Snapshot.ExistingFiles).Count -gt 0){
        $prefixLen=$root.Length+1
        foreach($f in @(Get-ChildItem -LiteralPath $root -Recurse -File -Force -ErrorAction SilentlyContinue)){
            if(($f.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){continue}
            if($f.FullName.Length -gt $prefixLen){
                $rel=$f.FullName.Substring($prefixLen).Replace('\','/')
                if(-not $knownOld.Contains($rel)){$null=$toDelete.Add($rel)}
            }
        }
    }
    foreach($rel in $toDelete){
        try{
            $candidate=Resolve-DeviceBatteryPayloadPath $root $rel
            if(Test-Path -LiteralPath $candidate -PathType Leaf){
                $item=Get-Item -LiteralPath $candidate -Force
                if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0){
                    Remove-Item -LiteralPath $candidate -Force -ErrorAction Stop
                }
            }
        }catch{
            $incomplete=$true
            try{Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback-delete-error' $Snapshot.Version ($rel+': '+$_.Exception.Message)}catch{}
        }
    }
    foreach($rel in @($Snapshot.Files)) {
        $src=Resolve-DeviceBatteryPayloadPath $Snapshot.PayloadRoot ([string]$rel)
        $dst=Resolve-DeviceBatteryPayloadPath $root ([string]$rel)
        if(-not (Test-Path -LiteralPath $src -PathType Leaf)){$incomplete=$true;continue}
        New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
        Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
    }
    foreach($meta in @('.myfinder-device-battery-install.json','package-manifest.json')) {
        $src=Join-Path $Snapshot.SnapshotRoot $meta
        if(Test-Path -LiteralPath $src -PathType Leaf){
            Copy-Item -LiteralPath $src -Destination (Join-Path $root $meta) -Force -ErrorAction Stop
        }
    }
    $receiptBackup=Join-Path $Snapshot.SnapshotRoot 'install.json'
    if(Test-Path -LiteralPath $receiptBackup -PathType Leaf){
        $raw=[IO.File]::ReadAllText($receiptBackup,(New-Object Text.UTF8Encoding($false)))
        Write-DeviceBatteryTextAtomic (Join-Path $DataDirectory 'install.json') $raw
    }
    return (-not $incomplete)
}

function Stop-DeviceBatteryUnhealthyProcess($Process,[string]$Executable) {
    if($null -eq $Process){return}
    try {
        if($Process.HasExited){return}
        # First request a graceful exit so settings/IPC close cleanly.
        try {
            $exitInfo=New-Object Diagnostics.ProcessStartInfo
            $exitInfo.FileName=$Executable;$exitInfo.Arguments='--exit'
            $exitInfo.UseShellExecute=$false;$exitInfo.CreateNoWindow=$true;$exitInfo.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
            $exitProc=[Diagnostics.Process]::Start($exitInfo)
            if($exitProc){try{$null=$exitProc.WaitForExit(3000)}finally{$exitProc.Dispose()}}
        }catch{}
        if($Process.WaitForExit(3000)){return}
        # Only terminate the exact child process started by this updater if it still failed to exit.
        try {
            if(-not $Process.HasExited -and $Process.MainModule.FileName -ieq [IO.Path]::GetFullPath($Executable)){
                $Process.Kill()
                $null=$Process.WaitForExit(5000)
            }
        }catch{}
    }catch{}
}

function Start-DeviceBatteryUpdatedApp([string]$Executable,[int]$ObserveMilliseconds=1500,[string]$DataDirectory='',[string]$ExpectedVersion='',[int]$HealthTimeoutMilliseconds=25000) {
    $useHealthHandshake=(-not [string]::IsNullOrWhiteSpace($DataDirectory)) -and (-not [string]::IsNullOrWhiteSpace($ExpectedVersion))
    $bootToken=if($useHealthHandshake){[Guid]::NewGuid().ToString('N')}else{''}
    $healthPath=if($useHealthHandshake){Join-Path $DataDirectory 'update-health.json'}else{''}
    if($useHealthHandshake -and (Test-Path -LiteralPath $healthPath -PathType Leaf)){
        try {
            $hItem=Get-Item -LiteralPath $healthPath -Force
            if(($hItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0){Remove-Item -LiteralPath $healthPath -Force -ErrorAction SilentlyContinue}
        }catch{}
    }
    $prevToken=$env:MYFINDER_UPDATE_HEALTH_TOKEN
    $prevDataDir=$env:MYFINDER_DATA_DIR
    $prevHealthV2=$env:MYFINDER_UPDATE_HEALTH_V2
    try {
        if($useHealthHandshake){
            $env:MYFINDER_UPDATE_HEALTH_TOKEN=$bootToken
            $env:MYFINDER_DATA_DIR=$DataDirectory
            $env:MYFINDER_UPDATE_HEALTH_V2='1'
        }
        $proc=Start-Process -FilePath $Executable -ArgumentList '--show-updated' -WorkingDirectory (Split-Path -Parent $Executable) -PassThru -ErrorAction Stop
    } finally {
        if($useHealthHandshake){
            $env:MYFINDER_UPDATE_HEALTH_TOKEN=$prevToken
            $env:MYFINDER_DATA_DIR=$prevDataDir
            $env:MYFINDER_UPDATE_HEALTH_V2=$prevHealthV2
        }
    }
    try {
        if($null -eq $proc){return}
        if(-not $useHealthHandshake){
            if($proc.WaitForExit($ObserveMilliseconds) -and $proc.ExitCode -ne 0) {
                throw ('The updated application exited unexpectedly with code '+$proc.ExitCode+'.')
            }
            return
        }
        $expectedStartUtc=$null
        try{$expectedStartUtc=$proc.StartTime.ToUniversalTime()}catch{}
        $timeoutMs=[Math]::Max(500,$HealthTimeoutMilliseconds)
        $clock=[Diagnostics.Stopwatch]::StartNew()
        while($clock.ElapsedMilliseconds -lt $timeoutMs) {
            if(Test-DeviceBatteryHealthSignal $healthPath $Executable $ExpectedVersion $proc.Id $bootToken $expectedStartUtc){
                if(-not $proc.HasExited -or $proc.ExitCode -eq 0){
                    Clear-DeviceBatteryBootFailure $DataDirectory
                    return
                }
            }
            if($proc.HasExited){
                if(Test-DeviceBatteryHealthSignal $healthPath $Executable $ExpectedVersion $proc.Id $bootToken $expectedStartUtc){
                    if($proc.ExitCode -eq 0){
                        Clear-DeviceBatteryBootFailure $DataDirectory
                        return
                    }
                }
                throw ('The updated application exited before completing UI and engine ready handshake (exit code '+$proc.ExitCode+').')
            }
            Start-Sleep -Milliseconds 100
        }
        if(Test-DeviceBatteryHealthSignal $healthPath $Executable $ExpectedVersion $proc.Id $bootToken $expectedStartUtc){
            Clear-DeviceBatteryBootFailure $DataDirectory
            return
        }
        Stop-DeviceBatteryUnhealthyProcess $proc $Executable
        throw ('The updated application did not confirm UI and Python engine ready handshake within '+([Math]::Round($timeoutMs/1000.0,1))+'s.')
    } finally { if($proc){ $proc.Dispose() } }
}

function Write-DeviceBatteryUpdateLogLine([string]$DataDirectory,[string]$Kind,[string]$Version,[string]$Detail) {
    $utf8=New-Object Text.UTF8Encoding($false)
    $log=Join-Path $DataDirectory 'update.log'
    if(Test-Path -LiteralPath $log -PathType Leaf){
        $logItem=Get-Item -LiteralPath $log -Force
        if(($logItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){return}
        if($logItem.Length -gt 1048576){[IO.File]::WriteAllText($log,'',$utf8)}
    }
    $safeDetail=if($null -eq $Detail){''}else{$Detail -replace '[\r\n]',' '}
    $line=[DateTime]::UtcNow.ToString('o')+' '+$Kind+' '+$Version+' '+$safeDetail+[Environment]::NewLine
    [IO.File]::AppendAllText($log,$line,$utf8)
}

function Write-DeviceBatteryUpdateResult([string]$DataDirectory,[string]$Status,[string]$Version,[string]$Reason) {
    New-Item -ItemType Directory -Path $DataDirectory -Force|Out-Null
    $safeReason=if($null -eq $Reason){''}else{$Reason}
    $result=[ordered]@{schema=1;status=$Status;version=$Version;reason=$safeReason.Substring(0,[Math]::Min(1500,$safeReason.Length));timeUtc=[DateTime]::UtcNow.ToString('o');notified=$false}
    $path=Join-Path $DataDirectory 'update-result.json'
    Write-DeviceBatteryTextAtomic $path ($result|ConvertTo-Json)
    Write-DeviceBatteryUpdateLogLine $DataDirectory $Status $Version $safeReason
}

function Assert-DeviceBatteryUpdateWork([string]$DataDirectory,[string]$WorkDirectory,[string]$Version) {
    if($Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.(0|[1-9][0-9]*))?\z'){throw 'Invalid update version.'}
    $updates=[IO.Path]::GetFullPath((Join-Path $DataDirectory 'updates')).TrimEnd([char]92)
    $work=[IO.Path]::GetFullPath($WorkDirectory).TrimEnd([char]92)
    if((Split-Path -Parent $work) -ine (Join-Path $updates $Version) -or (Split-Path -Leaf $work) -cnotmatch '\Arun-[0-9a-f]{32}\z'){throw 'The update work directory is outside the application data area.'}
    $null=Resolve-DeviceBatteryPayloadPath $updates ($Version+'/'+(Split-Path -Leaf $work)+'/sentinel')
    return $work
}

function Remove-DeviceBatteryUpdateWork([string]$WorkDirectory) {
    # Inspect every descendant before the recursive delete; never follow a reparse point.
    $pending=New-Object 'System.Collections.Generic.Stack[string]';$pending.Push($WorkDirectory)
    while($pending.Count -gt 0){
        $directory=$pending.Pop()
        if(-not (Test-Path -LiteralPath $directory)){continue}
        if(((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Linked update cleanup refused.'}
        foreach($item in (Get-ChildItem -LiteralPath $directory -Force)){
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Linked update cleanup refused.'}
            if($item.PSIsContainer){$pending.Push($item.FullName)}
        }
    }
    if(Test-Path -LiteralPath $WorkDirectory){Remove-Item -LiteralPath $WorkDirectory -Recurse -Force}
    $versionDirectory=Split-Path -Parent $WorkDirectory
    if((Test-Path -LiteralPath $versionDirectory) -and @(Get-ChildItem -LiteralPath $versionDirectory -Force).Count -eq 0){Remove-Item -LiteralPath $versionDirectory -Force}
}

function Remove-DeviceBatteryOldFlatFilesAfterSlotMigration([string]$InstallRoot,$OldReceipt) {
    $removed=0;$warnings=New-Object 'System.Collections.Generic.List[string]'
    if([string]::IsNullOrWhiteSpace($InstallRoot) -or $null -eq $OldReceipt){return [pscustomobject]@{RemovedCount=0;Warnings=@()}}
    $rootFull=[IO.Path]::GetFullPath($InstallRoot).TrimEnd([char]92)
    $launcherName=Get-DeviceBatteryLauncherName
    $protected=@($launcherName,'current.json','slot-journal.json','.myfinder-device-battery-install.json','unins000.exe','unins000.dat')
    $entries=if($OldReceipt.Schema -eq 2){@($OldReceipt.Files)}else{
        try{$m=Read-DeviceBatteryPackageManifest $rootFull;@($m.files)}catch{@()}
    }
    $touchedDirs=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach($entry in $entries){
        try {
            $rel=([string]$entry.path).Replace('\','/')
            if($rel -in $protected -or $rel.StartsWith('app-',[StringComparison]::OrdinalIgnoreCase)){continue}
            $path=Resolve-DeviceBatteryPayloadPath $rootFull $rel
            if(-not (Test-Path -LiteralPath $path -PathType Leaf)){continue}
            $item=Get-Item -LiteralPath $path -Force
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){continue}
            if($entry.sha256 -and ((Get-DeviceBatteryFileHash $path) -ine [string]$entry.sha256)){continue}
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
            $removed++
            $dir=Split-Path -Parent $path
            while(-not [string]::IsNullOrWhiteSpace($dir) -and $dir.Length -gt $rootFull.Length){
                $null=$touchedDirs.Add($dir)
                $dir=Split-Path -Parent $dir
            }
        } catch {
            $warnings.Add($entry.path+': '+$_.Exception.Message)
        }
    }
    foreach($dir in (@($touchedDirs) | Sort-Object { $_.Length } -Descending)){
        try {
            if((Test-Path -LiteralPath $dir -PathType Container) -and (((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0)){
                if(@(Get-ChildItem -LiteralPath $dir -Force).Count -eq 0){Remove-Item -LiteralPath $dir -Force -ErrorAction Stop}
            }
        } catch {}
    }
    return [pscustomobject]@{RemovedCount=$removed;Warnings=$warnings.ToArray()}
}

function Invoke-DeviceBatteryUpdate {
    param([string]$Executable,[string]$DataDirectory,[string]$Version,[string]$WorkDirectory,[int]$ParentId,[string]$ParentStartUtc,[string]$TargetInstallDirectory='',[switch]$PortableInstall,[switch]$UseSlots,[int]$HealthTimeoutMilliseconds=25000)
    $work=Assert-DeviceBatteryUpdateWork $DataDirectory $WorkDirectory $Version
    $layout=Resolve-DeviceBatteryInstallLayout $Executable
    $installDirectory=if($null -ne $layout){$layout.InstallRoot}else{(Split-Path -Parent (Split-Path -Parent ([IO.Path]::GetFullPath($Executable)))).TrimEnd([char]92)}
    $previousLayout=if($null -ne $layout){$layout.Layout}else{'flat'}
    $previousSlot=if($null -ne $layout){$layout.SlotName}else{''}
    $targetDirectory=$installDirectory
    $migrating=$false
    $stopped=$false
    $installerApplied=$false
    $effectiveSlots=$false
    $oldReceipt=$null
    $oldReceiptPath=Join-Path $DataDirectory 'install.json'
    $oldMarkerPath=Join-Path $installDirectory '.myfinder-device-battery-install.json'
    $oldCurrentPath=Join-Path $installDirectory 'current.json'
    $oldReceiptRaw=$null
    $oldMarkerRaw=$null
    $oldCurrentRaw=$null
    $previousVersion=''
    $newSlotName='app-'+$Version
    $stableSnapshot=$null
    $retainWork=$false
    $oldShortcuts=@()
    try {
        if($PortableInstall) {
            if([string]::IsNullOrWhiteSpace($TargetInstallDirectory)){throw 'Portable update installation requires an explicit target installation directory.'}
            if(-not [IO.Path]::IsPathRooted($TargetInstallDirectory) -or $TargetInstallDirectory.StartsWith('\\') -or $TargetInstallDirectory -notmatch '^[A-Za-z]:[\\/]'){
                throw 'The target installation directory must be a local drive path.'
            }
            $targetDirectory=[IO.Path]::GetFullPath($TargetInstallDirectory).TrimEnd([char]92)
            if($targetDirectory -ieq $installDirectory){throw 'Portable copies cannot be updated in place; choose a separate installation directory.'}
            $targetDirectory=Assert-DeviceBatteryInstallDirectory $targetDirectory $installDirectory $DataDirectory -CurrentInstallDirectory $installDirectory
            $existingTargetVer=Get-DeviceBatteryDirectoryVersion $targetDirectory
            if($existingTargetVer -and (Compare-DeviceBatterySemVer $Version $existingTargetVer) -lt 0){
                throw ('Target directory downgrade refused: '+$Version+' < '+$existingTargetVer)
            }
            Test-DeviceBatteryDirectoryWritable $targetDirectory
            if(-not (Wait-DeviceBatteryUpdateParent $ParentId $ParentStartUtc $Executable)){throw 'Timed out waiting for the application to exit normally; no installation was attempted.'}
            $stopped=$true
            if(Test-Path -LiteralPath $oldReceiptPath -PathType Leaf){
                $oldReceiptItem=Get-Item -LiteralPath $oldReceiptPath -Force
                if(($oldReceiptItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $oldReceiptItem.Length -le 2097152){
                    $oldReceiptRaw=[IO.File]::ReadAllText($oldReceiptPath,(New-Object Text.UTF8Encoding($false)))
                }
            }
            $targetDirectory=Assert-DeviceBatteryInstallDirectory $targetDirectory $installDirectory $DataDirectory -CurrentInstallDirectory $installDirectory
            Test-DeviceBatteryDirectoryWritable $targetDirectory
        } else {
            if(-not (Test-DeviceBatteryUpdateInstallation $Executable $DataDirectory)){throw 'The running copy is not the recorded stable installation.'}
            $checkTargetDir=if([string]::IsNullOrWhiteSpace($TargetInstallDirectory)){$installDirectory}else{[IO.Path]::GetFullPath($TargetInstallDirectory).TrimEnd([char]92)}
            $existingTargetVer=Get-DeviceBatteryDirectoryVersion $checkTargetDir
            if($existingTargetVer -and (Compare-DeviceBatterySemVer $Version $existingTargetVer) -lt 0){
                throw ('Target directory downgrade refused: '+$Version+' < '+$existingTargetVer)
            }
            if(-not (Wait-DeviceBatteryUpdateParent $ParentId $ParentStartUtc $Executable)){throw 'Timed out waiting for the application to exit normally; no installation was attempted.'}
            $stopped=$true
            if(-not (Test-DeviceBatteryUpdateInstallation $Executable $DataDirectory)){throw 'The stable installation changed while waiting.'}
            $oldReceipt=Read-DeviceBatteryReceipt $DataDirectory
            $previousVersion=if($oldReceipt){[string]$oldReceipt.Version}else{''}
            if(Test-Path -LiteralPath $oldReceiptPath -PathType Leaf){
                $oldReceiptItem=Get-Item -LiteralPath $oldReceiptPath -Force
                if(($oldReceiptItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $oldReceiptItem.Length -le 2097152){
                    $oldReceiptRaw=[IO.File]::ReadAllText($oldReceiptPath,(New-Object Text.UTF8Encoding($false)))
                }
            }
            if(Test-Path -LiteralPath $oldMarkerPath -PathType Leaf){
                $oldMarkerItem=Get-Item -LiteralPath $oldMarkerPath -Force
                if(($oldMarkerItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $oldMarkerItem.Length -le 2097152){
                    $oldMarkerRaw=[IO.File]::ReadAllText($oldMarkerPath,(New-Object Text.UTF8Encoding($false)))
                }
            }
            if(Test-Path -LiteralPath $oldCurrentPath -PathType Leaf){
                $oldCurrentItem=Get-Item -LiteralPath $oldCurrentPath -Force
                if(($oldCurrentItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $oldCurrentItem.Length -le 65536){
                    $oldCurrentRaw=[IO.File]::ReadAllText($oldCurrentPath,(New-Object Text.UTF8Encoding($false)))
                }
            }
            if(-not [string]::IsNullOrWhiteSpace($TargetInstallDirectory)) {
                if(-not [IO.Path]::IsPathRooted($TargetInstallDirectory) -or $TargetInstallDirectory.StartsWith('\\') -or $TargetInstallDirectory -notmatch '^[A-Za-z]:[\\/]'){
                    throw 'The target installation directory must be a local drive path.'
                }
                $targetDirectory=[IO.Path]::GetFullPath($TargetInstallDirectory).TrimEnd([char]92)
            }
            $migrating=$targetDirectory -ine $installDirectory
            if($migrating) {
                $targetDirectory=Assert-DeviceBatteryInstallDirectory $targetDirectory $installDirectory $DataDirectory -CurrentInstallDirectory $installDirectory
                Test-DeviceBatteryDirectoryWritable $targetDirectory
            }
            $effectiveSlots=(-not $migrating) -and ($UseSlots.IsPresent -or $previousLayout -ceq 'slots')
        }
        $package=Confirm-DeviceBatteryUpdatePackage $Executable $work $Version
        if($effectiveSlots){
            $null=Repair-DeviceBatterySlotJournal $installDirectory $DataDirectory
        } elseif(-not $PortableInstall -and -not $migrating) {
            # Fail closed: never overwrite an in-place flat stable install without a complete rollback snapshot.
            $stableSnapshot=Backup-DeviceBatteryStableInstallation $installDirectory $DataDirectory (Join-Path $work 'rollback-snapshot')
            if($null -eq $stableSnapshot){
                throw 'Unable to create rollback snapshot before in-place update; aborting to keep the current stable installation intact.'
            }
        }
        if(-not $PortableInstall -and ($migrating -or $effectiveSlots -or $null -ne $stableSnapshot)) {
            try {
                $ws=New-Object -ComObject WScript.Shell
                foreach($dir in @([Environment]::GetFolderPath('Startup'),[Environment]::GetFolderPath('Programs'),[Environment]::GetFolderPath('DesktopDirectory'))){
                    if([string]::IsNullOrWhiteSpace($dir) -or -not (Test-Path -LiteralPath $dir -PathType Container)){continue}
                    foreach($lnk in @(Get-ChildItem -LiteralPath $dir -Filter '*.lnk' -File -ErrorAction SilentlyContinue)){
                        try {
                            $sc=$ws.CreateShortcut($lnk.FullName)
                            if($sc.TargetPath -and $sc.TargetPath.StartsWith($installDirectory+'\',[StringComparison]::OrdinalIgnoreCase)){
                                $oldShortcuts+=@{Path=$lnk.FullName;TargetPath=$sc.TargetPath;Arguments=$sc.Arguments;WorkingDirectory=$sc.WorkingDirectory;IconLocation=$sc.IconLocation;Description=$sc.Description}
                            }
                        }catch{}
                    }
                }
            }catch{}
        }
        if($effectiveSlots){
            $null=Invoke-DeviceBatteryUpdateInstaller $package $targetDirectory $DataDirectory -UseSlots -DeferSlotCommit
        } else {
            $null=Invoke-DeviceBatteryUpdateInstaller $package $targetDirectory $DataDirectory
        }
        $installerApplied=$true
        $newReceipt=Read-DeviceBatteryReceipt $DataDirectory
        if(-not $newReceipt -or $newReceipt.Version -cne $Version -or [IO.Path]::GetFullPath([string]$newReceipt.InstallDirectory).TrimEnd([char]92) -ine $targetDirectory){
            throw 'The installer did not record the expected version or installation directory.'
        }
        $targetExecutable=if($effectiveSlots){Join-Path (Join-Path $targetDirectory $newSlotName) 'outputs\AtkMouseBattery.exe'}else{Join-Path $targetDirectory 'outputs\AtkMouseBattery.exe'}
        if(-not (Test-Path -LiteralPath $targetExecutable -PathType Leaf)){throw 'The updated application executable is missing.'}
        Start-DeviceBatteryUpdatedApp $targetExecutable 1500 $DataDirectory $Version $HealthTimeoutMilliseconds
        if($effectiveSlots){
            $journalNow=Read-DeviceBatterySlotJournal $targetDirectory
            $txCommit=if($journalNow -and $journalNow.transactionId){[string]$journalNow.transactionId}else{[Guid]::NewGuid().ToString('N')}
            Write-DeviceBatterySlotJournal $targetDirectory $txCommit 'committed' $Version $newSlotName $previousVersion $previousSlot $previousLayout
            if($previousLayout -ceq 'flat'){
                $migCleanup=Remove-DeviceBatteryOldFlatFilesAfterSlotMigration $targetDirectory $oldReceipt
                if($migCleanup -and @($migCleanup.Warnings).Count -gt 0){
                    Write-DeviceBatteryUpdateLogLine $DataDirectory 'slot-migrate-cleanup' $Version (@($migCleanup.Warnings) -join '; ')
                }
            } else {
                $keep=@($newSlotName)
                if(-not [string]::IsNullOrEmpty($previousSlot)){$keep+=$previousSlot}
                $gc=Invoke-DeviceBatterySlotGc $targetDirectory $keep
                if($gc -and @($gc.Warnings).Count -gt 0){
                    Write-DeviceBatteryUpdateLogLine $DataDirectory 'slot-gc' $Version (@($gc.Warnings) -join '; ')
                }
            }
        }
        Write-DeviceBatteryUpdateResult $DataDirectory 'success' $Version ''
        if($migrating -and -not $PortableInstall) {
            try {
                $cleanup=Remove-DeviceBatteryMigratedInstallation $installDirectory $oldReceipt $targetDirectory
                if($cleanup -and @($cleanup.Warnings).Count -gt 0) {
                    Write-DeviceBatteryUpdateLogLine $DataDirectory 'cleanup' $Version (@($cleanup.Warnings) -join '; ')
                }
            } catch {
                try { Write-DeviceBatteryUpdateLogLine $DataDirectory 'cleanup-error' $Version $_.Exception.Message } catch {}
            }
        }
    }catch {
        $reason=$_.Exception.Message
        if($installerApplied) {
            $failCount=Register-DeviceBatteryBootFailure $DataDirectory $Version $reason
            if($effectiveSlots){
                try {
                    if($previousLayout -ceq 'flat'){
                        if(Test-Path -LiteralPath $oldCurrentPath -PathType Leaf){
                            Remove-Item -LiteralPath $oldCurrentPath -Force -ErrorAction Stop
                        }
                    } elseif($null -ne $oldCurrentRaw){
                        Write-DeviceBatteryTextAtomic $oldCurrentPath $oldCurrentRaw
                    }
                    if($null -ne $oldMarkerRaw){Write-DeviceBatteryTextAtomic $oldMarkerPath $oldMarkerRaw}
                    if($null -ne $oldReceiptRaw){Write-DeviceBatteryTextAtomic $oldReceiptPath $oldReceiptRaw}
                    $journalRollback=Read-DeviceBatterySlotJournal $installDirectory
                    $txRollback=if($journalRollback -and $journalRollback.transactionId){[string]$journalRollback.transactionId}else{[Guid]::NewGuid().ToString('N')}
                    Write-DeviceBatterySlotJournal $installDirectory $txRollback 'rolled_back' $Version $newSlotName $previousVersion $previousSlot $previousLayout
                    if($newSlotName -ine $previousSlot){
                        $badSlotPath=Join-Path $installDirectory $newSlotName
                        if(Test-Path -LiteralPath $badSlotPath -PathType Container){
                            $delRes=Remove-DeviceBatteryTreeSafe $badSlotPath -BestEffort
                            if(@($delRes.Warnings).Count -gt 0){
                                Write-DeviceBatteryUpdateLogLine $DataDirectory 'slot-rollback-cleanup' $Version (@($delRes.Warnings) -join '; ')
                            }
                        }
                    }
                    $reason=$reason+' Automatic rollback restored previous stable version '+$previousVersion+' (boot failure #'+$failCount+').'
                    Write-DeviceBatteryUpdateLogLine $DataDirectory 'slot-rollback' $Version ('Restored '+$previousVersion+' after failure #'+$failCount)
                } catch {
                    $reason=$reason+' Automatic slot rollback failed: '+$_.Exception.Message
                    try { Write-DeviceBatteryUpdateLogLine $DataDirectory 'slot-rollback-error' $Version $_.Exception.Message } catch {}
                }
            } elseif($null -ne $stableSnapshot) {
                try {
                    if(Restore-DeviceBatteryStableInstallation $stableSnapshot $DataDirectory) {
                        $reason=$reason+' Automatic rollback restored previous stable version '+$stableSnapshot.Version+' (boot failure #'+$failCount+').'
                        Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback' $Version ('Restored '+$stableSnapshot.Version+' after failure #'+$failCount)
                    } else {
                        $retainWork=$true
                        $reason=$reason+' Automatic rollback was incomplete; snapshot retained at '+$stableSnapshot.SnapshotRoot+'.'
                        Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback-incomplete' $Version $stableSnapshot.SnapshotRoot
                    }
                } catch {
                    $retainWork=$true
                    $reason=$reason+' Automatic rollback failed: '+$_.Exception.Message+' (snapshot retained at '+$stableSnapshot.SnapshotRoot+').'
                    try { Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback-error' $Version $_.Exception.Message } catch {}
                }
            } elseif(($migrating -or $PortableInstall) -and $null -ne $oldReceiptRaw -and (Test-Path -LiteralPath $Executable -PathType Leaf)) {
                try {
                    Write-DeviceBatteryTextAtomic $oldReceiptPath $oldReceiptRaw
                    $reason=$reason+' Restored previous installation receipt (boot failure #'+$failCount+').'
                } catch {
                    try { Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback-error' $Version $_.Exception.Message } catch {}
                }
            }
            if($oldShortcuts.Count -gt 0){
                try {
                    $ws=New-Object -ComObject WScript.Shell
                    foreach($saved in $oldShortcuts){
                        $sc=$ws.CreateShortcut($saved.Path)
                        $sc.TargetPath=$saved.TargetPath;$sc.Arguments=$saved.Arguments
                        $sc.WorkingDirectory=$saved.WorkingDirectory;$sc.IconLocation=$saved.IconLocation;$sc.Description=$saved.Description
                        $sc.Save()
                    }
                }catch{
                    try{Write-DeviceBatteryUpdateLogLine $DataDirectory 'shortcut-rollback-error' $Version $_.Exception.Message}catch{}
                }
            }
        }
        try {
            Write-DeviceBatteryUpdateResult $DataDirectory 'failed' $Version $reason
        }finally{
            if($stopped){
                # Validation or result writing may be the failure: still try the known executable.
                $recoveryProc=$null
                try {
                    $recoveryProc=Start-Process -FilePath $Executable -WorkingDirectory ([IO.Path]::GetDirectoryName($Executable)) -PassThru -ErrorAction Stop
                }catch {Write-DeviceBatteryUpdateResult $DataDirectory 'failed' $Version ($reason+' Recovery restart failed: '+$_.Exception.Message)}
                finally{if($recoveryProc -is [IDisposable]){$recoveryProc.Dispose()}}
            }
        }
    }finally{if(-not $retainWork){Remove-DeviceBatteryUpdateWork $work}}
}

# --- Release size budget, staged-release gate and immutable lock files -------------------------
# Shared by Package.ps1 and Sign-Release.ps1 (online, Authenticode-rebuilt and offline-signed ZIPs),
# so every ZIP that leaves the build passes the exact same final checks. Decimal megabytes, matching
# how mirrors and the QQ group file list show the size.
$script:DeviceBatteryZipWarnBytes=13500000
$script:DeviceBatteryZipMaxBytes=16000000

function Get-DeviceBatteryZipBudget {
    return [pscustomobject]@{WarnBytes=$script:DeviceBatteryZipWarnBytes;MaxBytes=$script:DeviceBatteryZipMaxBytes}
}

function Assert-DeviceBatteryZipBudget([string]$ZipPath,[string]$Label='Package ZIP') {
    if(-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)){throw ($Label+' is missing: '+$ZipPath)}
    $bytes=(Get-Item -LiteralPath $ZipPath).Length
    if($bytes -le 0){throw ($Label+' is empty.')}
    if($bytes -ge $script:DeviceBatteryZipMaxBytes){throw ($Label+' exceeds 16.0 MB size budget: '+$bytes+' bytes')}
    if($bytes -ge $script:DeviceBatteryZipWarnBytes){
        Write-Warning ($Label+' is '+$bytes+' bytes, at or above the 13.5 MB warning budget (hard cap 16.0 MB).')
    }
    return $bytes
}

function Read-DeviceBatteryZipEntryBytes([string]$ZipPath,[string]$EntryName,[int]$MaxBytes=2097152) {
    Add-Type -AssemblyName System.IO.Compression
    $zipInput=$null;$zip=$null;$stream=$null;$memory=$null
    try {
        $zipInput=[IO.File]::OpenRead($ZipPath)
        $zip=New-Object IO.Compression.ZipArchive($zipInput,[IO.Compression.ZipArchiveMode]::Read,$true)
        $entries=@($zip.Entries | Where-Object {$_.FullName.Replace('\','/') -ieq $EntryName})
        if($entries.Count -ne 1 -or $entries[0].Length -gt $MaxBytes){throw ('The ZIP must contain exactly one '+$EntryName+' within the size limit.')}
        $stream=$entries[0].Open();$memory=New-Object IO.MemoryStream
        $stream.CopyTo($memory);return ,$memory.ToArray()
    }finally{
        if($memory){$memory.Dispose()};if($stream){$stream.Dispose()};if($zip){$zip.Dispose()};if($zipInput){$zipInput.Dispose()}
    }
}

# Final gate for any release ZIP: size budget, exactly one root manifest, every manifest file present
# with matching length and SHA-256, no unlisted payload (only an optional embedded signature), the
# manifest identical to the staged copy when one is given, and the ZIP listed in SHA256SUMS.txt.
function Assert-StagedRelease {
    param(
        [Parameter(Mandatory=$true)][string]$ZipPath,
        [string]$StageDirectory,
        [string]$ChecksumsPath,
        [switch]$AllowEmbeddedSignature,
        [string]$Label='Package ZIP'
    )
    $zipFull=[IO.Path]::GetFullPath($ZipPath)
    $bytes=Assert-DeviceBatteryZipBudget $zipFull $Label
    $manifestBytes=Read-DeviceBatteryZipEntryBytes $zipFull 'package-manifest.json'
    $manifest=[Text.Encoding]::UTF8.GetString($manifestBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    if($manifest.schema -ne 1 -or [string]::IsNullOrWhiteSpace([string]$manifest.version) -or @($manifest.files).Count -eq 0 -or @($manifest.files).Count -gt 5000){
        throw ($Label+' manifest identity or file list is invalid.')
    }
    $expected=@{}
    foreach($entry in @($manifest.files)){
        $path=[string]$entry.path
        if($expected.ContainsKey($path) -or [string]$entry.sha256 -notmatch '^[a-fA-F0-9]{64}$'){throw ($Label+' manifest has a duplicate or invalid entry: '+$path)}
        $expected[$path]=$entry
    }
    Add-Type -AssemblyName System.IO.Compression
    $zipInput=$null;$zip=$null;$sha=$null;$fileCount=0;$signatureCount=0
    try {
        $zipInput=[IO.File]::OpenRead($zipFull)
        $zip=New-Object IO.Compression.ZipArchive($zipInput,[IO.Compression.ZipArchiveMode]::Read,$true)
        $sha=[Security.Cryptography.SHA256]::Create()
        $seen=@{}
        foreach($item in $zip.Entries){
            $name=$item.FullName.Replace('\','/')
            if($name.EndsWith('/')){continue}
            if($seen.ContainsKey($name)){throw ($Label+' contains a duplicate entry: '+$name)}
            $seen[$name]=$true
            if($name -ceq 'package-manifest.json'){continue}
            if($name -ceq 'package-manifest.json.sig'){
                if(-not $AllowEmbeddedSignature){throw ($Label+' must not embed package-manifest.json.sig.')}
                $signatureCount++;continue
            }
            if(-not $expected.ContainsKey($name)){throw ($Label+' contains an unlisted entry: '+$name)}
            $want=$expected[$name]
            if($item.Length -ne [long]$want.length){throw ($Label+' entry length differs from the manifest: '+$name)}
            $stream=$item.Open()
            try{$hash=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')}finally{$stream.Dispose()}
            if($hash -ine [string]$want.sha256){throw ($Label+' entry SHA-256 differs from the manifest: '+$name)}
            $fileCount++
        }
        foreach($path in $expected.Keys){if(-not $seen.ContainsKey($path)){throw ($Label+' is missing manifest file: '+$path)}}
    }finally{if($sha){$sha.Dispose()};if($zip){$zip.Dispose()};if($zipInput){$zipInput.Dispose()}}
    if($AllowEmbeddedSignature -and $signatureCount -ne 1){throw ($Label+' must embed exactly one package-manifest.json.sig.')}
    if($StageDirectory){
        $stagedManifest=Join-Path $StageDirectory 'package-manifest.json'
        if(-not (Test-Path -LiteralPath $stagedManifest -PathType Leaf)){throw ($Label+' staged manifest is missing.')}
        $stagedBytes=[IO.File]::ReadAllBytes($stagedManifest)
        if($stagedBytes.Length -ne $manifestBytes.Length -or [Convert]::ToBase64String($stagedBytes) -cne [Convert]::ToBase64String($manifestBytes)){
            throw ($Label+' manifest differs from the staged package manifest.')
        }
    }
    $zipHash=(Get-DeviceBatteryFileHash $zipFull).ToLowerInvariant()
    if($ChecksumsPath){
        $line=$zipHash+'  '+[IO.Path]::GetFileName($zipFull)
        $lines=@([IO.File]::ReadAllText($ChecksumsPath).Replace("`r",'').Split("`n") | Where-Object {$_.Length -gt 0})
        if(@($lines | Where-Object {$_ -ceq $line}).Count -ne 1){throw ($Label+' SHA-256 is not listed exactly once in SHA256SUMS.txt.')}
    }
    $manifestSha=$null
    $hasher=[Security.Cryptography.SHA256]::Create()
    try{$manifestSha=[BitConverter]::ToString($hasher.ComputeHash($manifestBytes)).Replace('-','').ToLowerInvariant()}finally{$hasher.Dispose()}
    return [pscustomobject][ordered]@{
        Path=$zipFull;Bytes=$bytes;Sha256=$zipHash;ManifestSha256=$manifestSha
        Version=[string]$manifest.version;AppId=[string]$manifest.appId;FileCount=$fileCount
    }
}

function Get-DeviceBatteryGitHead([string]$Root) {
    # Read-only: resolves HEAD without invoking git, so packaging stays offline and side-effect free.
    try {
        $gitDir=Join-Path $Root '.git'
        if(Test-Path -LiteralPath $gitDir -PathType Leaf){
            $pointer=([IO.File]::ReadAllText($gitDir)).Trim()
            if($pointer -notmatch '^gitdir:\s*(.+)$'){return $null}
            $gitDir=$Matches[1].Trim()
            if(-not [IO.Path]::IsPathRooted($gitDir)){$gitDir=[IO.Path]::GetFullPath((Join-Path $Root $gitDir))}
        }
        $headPath=Join-Path $gitDir 'HEAD'
        if(-not (Test-Path -LiteralPath $headPath -PathType Leaf)){return $null}
        $head=([IO.File]::ReadAllText($headPath)).Trim()
        if($head -match '^[0-9a-f]{40}$'){return $head}
        if($head -notmatch '^ref:\s*(refs/.+)$'){return $null}
        $ref=$Matches[1].Trim()
        $common=$gitDir
        $commonFile=Join-Path $gitDir 'commondir'
        if(Test-Path -LiteralPath $commonFile -PathType Leaf){
            $common=([IO.File]::ReadAllText($commonFile)).Trim()
            if(-not [IO.Path]::IsPathRooted($common)){$common=[IO.Path]::GetFullPath((Join-Path $gitDir $common))}
        }
        foreach($dir in @($gitDir,$common)){
            $refPath=Join-Path $dir $ref.Replace('/',[IO.Path]::DirectorySeparatorChar)
            if(Test-Path -LiteralPath $refPath -PathType Leaf){
                $value=([IO.File]::ReadAllText($refPath)).Trim()
                if($value -match '^[0-9a-f]{40}$'){return $value}
            }
            $packed=Join-Path $dir 'packed-refs'
            if(Test-Path -LiteralPath $packed -PathType Leaf){
                foreach($line in [IO.File]::ReadAllLines($packed)){
                    if($line -match ('^([0-9a-f]{40}) '+[regex]::Escape($ref)+'$')){return $Matches[1]}
                }
            }
        }
    }catch{return $null}
    return $null
}

function Write-DeviceBatteryLockFile([string]$Path,$Lock) {
    # Immutable: a lock is written once per output directory and never silently overwritten.
    if(Test-Path -LiteralPath $Path){throw ('Lock file already exists and is immutable: '+$Path)}
    $temporary=$Path+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($temporary,(($Lock | ConvertTo-Json -Depth 6)+[Environment]::NewLine),(New-Object Text.UTF8Encoding($false)))
        [IO.File]::Move($temporary,$Path)
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
    return $Path
}
