# Update policy delegates directory/receipt ownership to the existing installer.
. (Join-Path $PSScriptRoot 'Install.Common.ps1')

function Test-DeviceBatteryUpdateInstallation([string]$Executable,[string]$DataDirectory) {
    try {
        $exe=[IO.Path]::GetFullPath($Executable)
        if([IO.Path]::GetFileName($exe) -cne 'AtkMouseBattery.exe' -or -not (Test-Path -LiteralPath $exe -PathType Leaf)){return $false}
        $outputs=Split-Path -Parent $exe
        if((Split-Path -Leaf $outputs) -ine 'outputs'){return $false}
        $root=Split-Path -Parent $outputs
        $receipt=Read-DeviceBatteryReceipt $DataDirectory
        if(-not $receipt -or [IO.Path]::GetFullPath($receipt.InstallDirectory).TrimEnd([char]92) -ine $root.TrimEnd([char]92)){return $false}
        if(-not (Test-Path -LiteralPath (Join-Path $root '.myfinder-device-battery-install.json') -PathType Leaf)){return $false}
        $null=Assert-DeviceBatteryInstallDirectory $root $root $DataDirectory
        return $true
    }catch{return $false}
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

function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version) {
    $package=Join-Path $WorkDirectory 'verified'
    $arguments=@('--verify-update-package',(Join-Path $WorkDirectory ('myfinder-device-battery-v'+$Version+'-windows-x64.zip')),
        (Join-Path $WorkDirectory 'SHA256SUMS.txt'),(Join-Path $WorkDirectory 'SHA256SUMS.txt.sig'),$Version,$package)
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

function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory) {
    # Only this verified package's normal entry point may mutate the installation.
    & (Join-Path $Package 'scripts\Install-Startup.ps1') -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -PreserveStartup
}

function Start-DeviceBatteryUpdatedApp([string]$Executable,[int]$ObserveMilliseconds=1500) {
    $proc=Start-Process -FilePath $Executable -ArgumentList '--show-updated' -WorkingDirectory (Split-Path -Parent $Executable) -PassThru -ErrorAction Stop
    try {
        if($proc -and $proc.WaitForExit($ObserveMilliseconds) -and $proc.ExitCode -ne 0) {
            throw ('The updated application exited unexpectedly with code '+$proc.ExitCode+'.')
        }
    } finally { if($proc){ $proc.Dispose() } }
}

function Move-DeviceBatteryFileAtomic([string]$SourcePath,[string]$DestinationPath) {
    if(-not ('DeviceBatteryUpdate.AtomicFile' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
namespace DeviceBatteryUpdate {
    public static class AtomicFile {
        const uint MoveFileReplaceExisting = 0x1u;
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);
        public static void Replace(string sourcePath, string destinationPath) {
            if (String.IsNullOrEmpty(sourcePath)) throw new ArgumentNullException("sourcePath");
            if (String.IsNullOrEmpty(destinationPath)) throw new ArgumentNullException("destinationPath");
            string fullSource = Path.GetFullPath(sourcePath);
            string fullDestination = Path.GetFullPath(destinationPath);
            if (MoveFileExW(fullSource, fullDestination, MoveFileReplaceExisting)) return;
            int error = Marshal.GetLastWin32Error();
            if (error == 5) throw new UnauthorizedAccessException("Access to the path is denied.");
            if (error == 2) throw new FileNotFoundException("Could not find file.", fullSource);
            if (error == 3) throw new DirectoryNotFoundException("Could not find part of the path.");
            if (error == 123 || error == 161) throw new ArgumentException("Invalid file path.");
            throw new IOException("Atomic file replace failed (Win32 error " + error + ").", unchecked((int)(0x80070000u | (uint)error)));
        }
    }
}
'@
    }
    [DeviceBatteryUpdate.AtomicFile]::Replace($SourcePath,$DestinationPath)
}

function Write-DeviceBatteryTextAtomic([string]$Path,[string]$Content) {
    $full=[IO.Path]::GetFullPath($Path)
    $parent=Split-Path -Parent $full
    if(-not [string]::IsNullOrEmpty($parent)){New-Item -ItemType Directory -Path $parent -Force|Out-Null}
    $temporary=$full+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($temporary,$Content,(New-Object Text.UTF8Encoding($false)))
        Move-DeviceBatteryFileAtomic $temporary $full
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue}}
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

function Invoke-DeviceBatteryUpdate {
    param([string]$Executable,[string]$DataDirectory,[string]$Version,[string]$WorkDirectory,[int]$ParentId,[string]$ParentStartUtc,[string]$TargetInstallDirectory='',[switch]$PortableInstall)
    $work=Assert-DeviceBatteryUpdateWork $DataDirectory $WorkDirectory $Version
    $installDirectory=(Split-Path -Parent (Split-Path -Parent ([IO.Path]::GetFullPath($Executable)))).TrimEnd([char]92)
    $targetDirectory=$installDirectory
    $migrating=$false
    $stopped=$false
    $installerApplied=$false
    $oldReceiptPath=Join-Path $DataDirectory 'install.json'
    $oldReceiptRaw=$null
    try {
        if($PortableInstall) {
            if([string]::IsNullOrWhiteSpace($TargetInstallDirectory)){throw 'Portable update installation requires an explicit target installation directory.'}
            if(-not [IO.Path]::IsPathRooted($TargetInstallDirectory) -or $TargetInstallDirectory.StartsWith('\\') -or $TargetInstallDirectory -notmatch '^[A-Za-z]:[\\/]'){
                throw 'The target installation directory must be a local drive path.'
            }
            $targetDirectory=[IO.Path]::GetFullPath($TargetInstallDirectory).TrimEnd([char]92)
            if($targetDirectory -ieq $installDirectory){throw 'Portable copies cannot be updated in place; choose a separate installation directory.'}
            $targetDirectory=Assert-DeviceBatteryInstallDirectory $targetDirectory $installDirectory $DataDirectory -CurrentInstallDirectory $installDirectory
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
            if(-not (Wait-DeviceBatteryUpdateParent $ParentId $ParentStartUtc $Executable)){throw 'Timed out waiting for the application to exit normally; no installation was attempted.'}
            $stopped=$true
            if(-not (Test-DeviceBatteryUpdateInstallation $Executable $DataDirectory)){throw 'The stable installation changed while waiting.'}
            $oldReceipt=Read-DeviceBatteryReceipt $DataDirectory
            if(Test-Path -LiteralPath $oldReceiptPath -PathType Leaf){
                $oldReceiptItem=Get-Item -LiteralPath $oldReceiptPath -Force
                if(($oldReceiptItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $oldReceiptItem.Length -le 2097152){
                    $oldReceiptRaw=[IO.File]::ReadAllText($oldReceiptPath,(New-Object Text.UTF8Encoding($false)))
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
        }
        $package=Confirm-DeviceBatteryUpdatePackage $Executable $work $Version
        $null=Invoke-DeviceBatteryUpdateInstaller $package $targetDirectory $DataDirectory
        $installerApplied=$true
        $newReceipt=Read-DeviceBatteryReceipt $DataDirectory
        if(-not $newReceipt -or $newReceipt.Version -cne $Version -or [IO.Path]::GetFullPath([string]$newReceipt.InstallDirectory).TrimEnd([char]92) -ine $targetDirectory){
            throw 'The installer did not record the expected version or installation directory.'
        }
        $targetExecutable=Join-Path $targetDirectory 'outputs\AtkMouseBattery.exe'
        if(-not (Test-Path -LiteralPath $targetExecutable -PathType Leaf)){throw 'The updated application executable is missing.'}
        Start-DeviceBatteryUpdatedApp $targetExecutable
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
        if(($migrating -or $PortableInstall) -and $installerApplied -and $null -ne $oldReceiptRaw -and (Test-Path -LiteralPath $Executable -PathType Leaf)) {
            try {
                Write-DeviceBatteryTextAtomic $oldReceiptPath $oldReceiptRaw
            } catch {
                try { Write-DeviceBatteryUpdateLogLine $DataDirectory 'rollback-error' $Version $_.Exception.Message } catch {}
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
    }finally{Remove-DeviceBatteryUpdateWork $work}
}
