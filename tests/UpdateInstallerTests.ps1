param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
. (Join-Path $project 'scripts\Install.Common.ps1')
$updateCommon=Join-Path $project 'scripts\Update.Common.ps1'
if(-not (Test-Path -LiteralPath $updateCommon)){throw 'FAIL signed update helper and stable-install rules are missing.'}
. $updateCommon
$script:realUpdateInstaller=${function:Invoke-DeviceBatteryUpdateInstaller}
$script:realConfirmUpdatePackage=${function:Confirm-DeviceBatteryUpdatePackage}

$script:passed=0
function Assert([bool]$Value,[string]$Name){if(-not $Value){throw ('FAIL '+$Name)};$script:passed++}
$script:startupApproval=$null;$script:approvalUnreadable=$false
function Get-DeviceBatteryStartupApproval([string]$Name){
    if($script:approvalUnreadable){throw 'fixture unreadable startup decision'}
    if($null -ne $script:startupApproval){return ,$script:startupApproval}
    return $null
}
function Update-DeviceBatteryShellIcons([string]$Executable,[string]$StartupShortcut,[string]$ManualShortcut){}
$fixture=Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ('update-installer-'+$PSVersionTable.PSVersion.Major+'-'+[Guid]::NewGuid().ToString('N'))
$old=Join-Path $fixture 'old package';$candidate=Join-Path $fixture 'new package'
$target=Join-Path $fixture (([string][char]0x4e2d)+[char]0x6587+' installed program')
$data=Join-Path $fixture 'fake data';$startup=Join-Path $fixture 'fake Startup';$programs=Join-Path $fixture 'fake Programs'
function New-Package([string]$Directory,[string]$Version){
    New-Item -ItemType Directory -Path (Join-Path $Directory 'outputs'),(Join-Path $Directory 'scripts'),(Join-Path $Directory 'engine\runtime'),$startup,$programs -Force|Out-Null
    foreach($name in @('Install.Common.ps1','Manifest.Common.ps1','Install-Startup.ps1')){Copy-Item -LiteralPath (Join-Path $project ('scripts\'+$name)) -Destination (Join-Path $Directory ('scripts\'+$name))}
    foreach($name in @('Uninstall-Startup.ps1')){[IO.File]::WriteAllText((Join-Path $Directory ('scripts\'+$name)),'# fixture')}
    foreach($name in @('LICENSE','THIRD_PARTY_NOTICES.md')){[IO.File]::WriteAllText((Join-Path $Directory $name),'fixture')}
    $release=[ordered]@{schema=1;appId='myfinder-device-battery';version=$Version;assemblyVersion='1.3.6.0';configSchema=1;engineSchema=2}
    [IO.File]::WriteAllText((Join-Path $Directory 'release.json'),($release|ConvertTo-Json))
    [IO.File]::WriteAllText((Join-Path $Directory 'engine\server.py'),('# payload '+$Version))
    $cs=Join-Path $fixture ('host-'+$Version+'.cs')
    $hostCode=@'
[assembly:System.Reflection.AssemblyInformationalVersion("{VER}")]
class Fixture {
    static int Main(string[] args) {
        string exe = typeof(Fixture).Assembly.Location;
        string dir = System.IO.Path.GetDirectoryName(exe);
        if (args.Length == 0 || (args.Length == 1 && args[0] == "--show-updated")) {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "started.txt"), "{VER}|" + string.Join(" ", args));
            string token = System.Environment.GetEnvironmentVariable("MYFINDER_UPDATE_HEALTH_TOKEN");
            string dataDir = System.Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
            string mode = System.Environment.GetEnvironmentVariable("MYFINDER_FIXTURE_HEALTH_MODE") ?? "ok";
            if (!string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(dataDir)) {
                if (mode == "crash") { return 7; }
                if (mode == "hang") { System.Threading.Thread.Sleep(15000); return 0; }
                if (mode == "slow_ok") { System.Threading.Thread.Sleep(1800); }
                int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                string escExe = System.IO.Path.GetFullPath(exe).Replace("\\", "\\\\");
                string healthV2 = System.Environment.GetEnvironmentVariable("MYFINDER_UPDATE_HEALTH_V2");
                string startField = "";
                if (healthV2 == "1") {
                    string procStart = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("o");
                    startField = "\"processStartTimeUtc\":\"" + procStart + "\",";
                }
                string json = "{\"schema\":1,\"pid\":" + pid + ",\"version\":\"{VER}\",\"executablePath\":\"" + escExe + "\",\"uiLoopAlive\":true,\"engineReady\":true,\"deviceCount\":0,\"bootToken\":\"" + token + "\"," + startField + "\"confirmedAtUtc\":\"2026-12-25T00:00:00Z\"}";
                System.IO.File.WriteAllText(System.IO.Path.Combine(dataDir, "update-health.json"), json, new System.Text.UTF8Encoding(false));
                System.Threading.Thread.Sleep(250);
            }
        }
        return 0;
    }
}
'@
    [IO.File]::WriteAllText($cs,$hostCode.Replace('{VER}',$Version),(New-Object Text.UTF8Encoding($false)))
    & (Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:winexe /platform:x64 ('/out:'+(Join-Path $Directory 'outputs\AtkMouseBattery.exe')) $cs
    if($LASTEXITCODE -ne 0){throw 'Fixture build failed.'}
    Copy-Item -LiteralPath (Join-Path $Directory 'outputs\AtkMouseBattery.exe') -Destination (Join-Path $Directory 'engine\runtime\python.exe')
    Copy-Item -LiteralPath (Join-Path $Directory 'outputs\AtkMouseBattery.exe') -Destination (Join-Path $Directory (Get-DeviceBatteryLauncherName))
    $null=New-DeviceBatteryPackageManifest $Directory
}
function Test-ReleaseManifestSignatures {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $testRoot=Join-Path $fixture 'ephemeral release signing'
    $scripts=Join-Path $testRoot 'scripts'
    New-Item -ItemType Directory -Path $scripts -Force|Out-Null
    # Sign-Release.ps1 fails closed without its shared release gate (Update.Common.ps1 and its imports).
    foreach($name in @('Sign-Release.ps1','Update.Common.ps1','Install.Common.ps1','Manifest.Common.ps1')){Copy-Item -LiteralPath (Join-Path $project ('scripts\'+$name)) -Destination $scripts}
    $key=New-Object Security.Cryptography.RSACryptoServiceProvider -ArgumentList 2048
    $key.PersistKeyInCsp=$false
    $keyPath=Join-Path $testRoot 'ephemeral.xml'
    try {
        # Test-only copy trusts this process's generated public key. Production trust is untouched.
        $validation=[IO.File]::ReadAllText((Join-Path $project 'scripts\src\Updates\UpdateValidation.cs'))
        $pattern='internal const string PublicKeyXml = @"[^"]+";'
        $validation=[regex]::Replace($validation,$pattern,('internal const string PublicKeyXml = @"'+$key.ToXmlString($false)+'";'))
        $scriptsUpdates=Join-Path $scripts 'src\Updates'
        New-Item -ItemType Directory -Path $scriptsUpdates -Force|Out-Null
        [IO.File]::WriteAllText((Join-Path $scriptsUpdates 'UpdateValidation.cs'),$validation)
        [IO.File]::WriteAllText($keyPath,$key.ToXmlString($true))
        $oid=[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256')
        $manifestBytes=[IO.File]::ReadAllBytes((Join-Path $candidate 'package-manifest.json'))
        foreach($mode in @('zip-only','unpacked-child','explicit-unpacked','root-manifest','legacy')){
            $release=Join-Path $testRoot $mode
            New-Item -ItemType Directory -Path $release|Out-Null
            $zipPath=Join-Path $release 'myfinder-device-battery-v1.3.6-windows-x64.zip'
            if($mode -ne 'legacy'){
                [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$zipPath)
                $zipHash=Get-DeviceBatteryFileHash $zipPath
            }
            # Real checksums: the shared final gate requires the ZIP to be listed exactly once.
            $sumLine=('0'*64)+'  fixture.zip'
            if($mode -ne 'legacy'){$sumLine=$zipHash.ToLowerInvariant()+'  '+[IO.Path]::GetFileName($zipPath)}
            $sumBytes=[Text.Encoding]::UTF8.GetBytes($sumLine+[Environment]::NewLine)
            [IO.File]::WriteAllBytes((Join-Path $release 'SHA256SUMS.txt'),$sumBytes)
            $parameters=@{ReleaseDirectory=$release;PrivateKeyPath=$keyPath}
            $unpacked=$null
            if($mode -in @('unpacked-child','explicit-unpacked')){
                $name=if($mode -eq 'unpacked-child'){'myfinder-device-battery-v1.3.6'}else{'custom unpacked'}
                $unpacked=Join-Path $release $name
                Copy-Item -LiteralPath $candidate -Destination $unpacked -Recurse
                if($mode -eq 'explicit-unpacked'){$parameters.UnpackedDirectory=$unpacked}
                [IO.File]::WriteAllText((Join-Path $unpacked 'package-manifest.json.sig'),'old signature')
                $regenerated=New-DeviceBatteryPackageManifest $unpacked
                Assert (@($regenerated.files | Where-Object {$_.path -ieq 'package-manifest.json.sig'}).Count -eq 0) 'manifest generation excludes the root signature'
                $manifestBytes=[IO.File]::ReadAllBytes((Join-Path $unpacked 'package-manifest.json'))
            }elseif($mode -eq 'root-manifest'){
                [IO.File]::WriteAllBytes((Join-Path $release 'package-manifest.json'),$manifestBytes)
            }
            # Repeated signing also covers atomic replacement of existing signature files.
            foreach($attempt in @(1,2)){
                & (Join-Path $scripts 'Sign-Release.ps1') @parameters|Out-Null
                $sumSig=[IO.File]::ReadAllBytes((Join-Path $release 'SHA256SUMS.txt.sig'))
                Assert ($key.VerifyData($sumBytes,$oid,$sumSig)) ($mode+' checksum signature verifies from disk, attempt '+$attempt)
                if($mode -eq 'legacy'){continue}
                $manifestSig=[IO.File]::ReadAllBytes((Join-Path $release 'package-manifest.json.sig'))
                Assert ($manifestSig.Length -eq 256 -and $key.VerifyData($manifestBytes,$oid,$manifestSig)) ($mode+' manifest signature is raw RSA bytes and verifies')
                if($unpacked){
                    $copySig=[IO.File]::ReadAllBytes((Join-Path $unpacked 'package-manifest.json.sig'))
                    Assert ($key.VerifyData($manifestBytes,$oid,$copySig)) ($mode+' synchronized unpacked signature verifies')
                    $null=Read-DeviceBatteryPackageManifest $unpacked
                }
                Assert ((Get-DeviceBatteryFileHash $zipPath) -ceq $zipHash) ($mode+' signing leaves ZIP bytes unchanged')
            }
            if($unpacked){
                $bad=Get-Content -LiteralPath (Join-Path $unpacked 'package-manifest.json') -Raw|ConvertFrom-Json
                $bad.files+= [pscustomobject]@{path='package-manifest.json.sig';length=256;sha256=('0'*64)}
                [IO.File]::WriteAllText((Join-Path $unpacked 'package-manifest.json'),($bad|ConvertTo-Json -Depth 8))
                $rejected=$false
                try{$null=Read-DeviceBatteryPackageManifest $unpacked}catch{$rejected=$true}
                Assert $rejected 'PowerShell manifest reader rejects self-listed signature'
            }
        }
        # Authenticode hooks must fail closed when ZIP already exists or when zero EXEs exist to sign.
        $authZipRelease=Join-Path $testRoot 'auth-zip-guard';New-Item -ItemType Directory -Path $authZipRelease -Force|Out-Null
        [IO.File]::WriteAllBytes((Join-Path $authZipRelease 'SHA256SUMS.txt'),([Text.Encoding]::UTF8.GetBytes(('0'*64)+'  fixture.zip'+[Environment]::NewLine)))
        [IO.File]::WriteAllText((Join-Path $authZipRelease 'myfinder-device-battery-v1.3.6-windows-x64.zip'),'dummy-zip')
        $authZipRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $authZipRelease -PrivateKeyPath $keyPath -AuthenticodeThumbprint '0123456789ABCDEF0123456789ABCDEF01234567'|Out-Null}catch{$authZipRejected=($_.Exception.Message -like '*before Package.ps1*')}
        Assert $authZipRejected 'Authenticode refuses to run when release ZIP already exists'

        $authZeroExeRelease=Join-Path $testRoot 'auth-zero-guard';New-Item -ItemType Directory -Path $authZeroExeRelease -Force|Out-Null
        [IO.File]::WriteAllBytes((Join-Path $authZeroExeRelease 'SHA256SUMS.txt'),([Text.Encoding]::UTF8.GetBytes(('0'*64)+'  fixture.zip'+[Environment]::NewLine)))
        $authZeroRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $authZeroExeRelease -PrivateKeyPath $keyPath -AuthenticodeThumbprint '0123456789ABCDEF0123456789ABCDEF01234567'|Out-Null}catch{$authZeroRejected=($_.Exception.Message -like '*no executable files were found*')}
        Assert $authZeroRejected 'Authenticode rejects directories with zero matching executables'

        # W0: post-ZIP Authenticode is allowed only with the matching unpacked package (ZIP gets rebuilt);
        # a mismatched unpacked folder is refused before any EXE or ZIP is touched.
        $authPostRelease=Join-Path $testRoot 'auth-post-zip';New-Item -ItemType Directory -Path $authPostRelease -Force|Out-Null
        $authPostZip=Join-Path $authPostRelease 'myfinder-device-battery-v1.3.6-windows-x64.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$authPostZip)
        $authPostHash=Get-DeviceBatteryFileHash $authPostZip
        [IO.File]::WriteAllBytes((Join-Path $authPostRelease 'SHA256SUMS.txt'),([Text.Encoding]::UTF8.GetBytes($authPostHash.ToLowerInvariant()+'  myfinder-device-battery-v1.3.6-windows-x64.zip'+[Environment]::NewLine)))
        $authPostUnpacked=Join-Path $authPostRelease 'myfinder-device-battery-v1.3.6'
        Copy-Item -LiteralPath $candidate -Destination $authPostUnpacked -Recurse
        $authPostMessage=$null
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $authPostRelease -PrivateKeyPath $keyPath -AuthenticodeThumbprint 'C42A21953233D4068B4DC751FE9A26C6BBAC5618'|Out-Null}catch{$authPostMessage=$_.Exception.Message}
        Assert ($null -ne $authPostMessage -and $authPostMessage -notlike '*before Package.ps1*' -and $authPostMessage -notlike '*does not match the release ZIP*') 'Authenticode with matching unpacked package is not refused by the pre-ZIP guard'
        Assert ((Get-DeviceBatteryFileHash $authPostZip) -ceq $authPostHash) 'failed post-ZIP Authenticode leaves the ZIP untouched'
        $authPostManifest=Join-Path $authPostUnpacked 'package-manifest.json'
        [IO.File]::AppendAllText($authPostManifest,' ')
        $authMismatch=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $authPostRelease -PrivateKeyPath $keyPath -AuthenticodeThumbprint 'C42A21953233D4068B4DC751FE9A26C6BBAC5618'|Out-Null}catch{$authMismatch=($_.Exception.Message -like '*does not match the release ZIP*')}
        Assert $authMismatch 'post-ZIP Authenticode refuses an unpacked package that differs from the ZIP'
        $signText=[IO.File]::ReadAllText((Join-Path $project 'scripts\Sign-Release.ps1'))
        Assert ($signText.Contains('$launcherName,''AtkMouseBattery.exe''') -and $signText.Contains('Get-DeviceBatteryLauncherName')) 'Authenticode targets include the root brand launcher'

        # W0: -CreateOfflineSignedZip writes a separate ZIP with an embedded signature; the online ZIP stays clean.
        $offlineRelease=Join-Path $testRoot 'offline-signed-zip';New-Item -ItemType Directory -Path $offlineRelease -Force|Out-Null
        $onlineZip=Join-Path $offlineRelease 'myfinder-device-battery-v1.3.6-windows-x64.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$onlineZip)
        $onlineHash=Get-DeviceBatteryFileHash $onlineZip
        $offlineSums=[Text.Encoding]::UTF8.GetBytes($onlineHash.ToLowerInvariant()+'  myfinder-device-battery-v1.3.6-windows-x64.zip'+[Environment]::NewLine)
        [IO.File]::WriteAllBytes((Join-Path $offlineRelease 'SHA256SUMS.txt'),$offlineSums)
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $offlineRelease -PrivateKeyPath $keyPath -CreateOfflineSignedZip|Out-Null
        Assert ((Get-DeviceBatteryFileHash $onlineZip) -ceq $onlineHash) 'offline ZIP option leaves the online ZIP byte-identical'
        Assert ($key.VerifyData([IO.File]::ReadAllBytes((Join-Path $offlineRelease 'SHA256SUMS.txt')),$oid,[IO.File]::ReadAllBytes((Join-Path $offlineRelease 'SHA256SUMS.txt.sig')))) 'offline ZIP option keeps online checksums signed'
        $onlineArchive=[IO.Compression.ZipFile]::OpenRead($onlineZip)
        try{$onlineEntryCount=$onlineArchive.Entries.Count;Assert (@($onlineArchive.Entries|Where-Object {$_.FullName -ieq 'package-manifest.json.sig'}).Count -eq 0) 'online ZIP carries no embedded manifest signature'}finally{$onlineArchive.Dispose()}
        $offlineZip=Join-Path $offlineRelease 'offline-signed\myfinder-device-battery-v1.3.6-windows-x64.zip'
        Assert (Test-Path -LiteralPath $offlineZip -PathType Leaf) 'offline signed ZIP is written to a separate folder'
        $offlineArchive=[IO.Compression.ZipFile]::OpenRead($offlineZip)
        try{
            $readEntry={param($archive,$name)$e=@($archive.Entries|Where-Object {$_.FullName -ieq $name});if($e.Count -ne 1){return $null};$s=$e[0].Open();$m=New-Object IO.MemoryStream;try{$s.CopyTo($m);return ,$m.ToArray()}finally{$s.Dispose();$m.Dispose()}}
            $embeddedManifest=& $readEntry $offlineArchive 'package-manifest.json'
            $embeddedSig=& $readEntry $offlineArchive 'package-manifest.json.sig'
            Assert ($null -ne $embeddedSig -and $key.VerifyData($embeddedManifest,$oid,$embeddedSig)) 'offline ZIP embeds a verifying package-manifest.json.sig'
            Assert ($offlineArchive.Entries.Count -eq ($onlineEntryCount+1)) 'offline ZIP adds only the signature entry'
        }finally{$offlineArchive.Dispose()}
        $offlineNoZip=Join-Path $testRoot 'offline-no-zip';New-Item -ItemType Directory -Path $offlineNoZip -Force|Out-Null
        [IO.File]::WriteAllBytes((Join-Path $offlineNoZip 'SHA256SUMS.txt'),$offlineSums)
        $offlineRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $offlineNoZip -PrivateKeyPath $keyPath -CreateOfflineSignedZip|Out-Null}catch{$offlineRejected=($_.Exception.Message -like '*exactly one online release ZIP*')}
        Assert $offlineRejected 'offline ZIP option requires one online ZIP'

        # RC3: release-lock.json records the online + offline ZIP, manifest and signature hashes.
        $lockPath=Join-Path $offlineRelease 'release-lock.json'
        Assert (Test-Path -LiteralPath $lockPath -PathType Leaf) 'signing writes release-lock.json'
        $lock=Get-Content -LiteralPath $lockPath -Raw -Encoding UTF8|ConvertFrom-Json
        $onlineBytes=(Get-Item -LiteralPath $onlineZip).Length
        Assert ($lock.schema -eq 1 -and $lock.kind -ceq 'release-lock' -and $lock.appId -ceq 'myfinder-device-battery' -and $lock.version -ceq '1.3.6') 'release lock identity'
        Assert ($lock.onlineZip.sha256 -ceq $onlineHash.ToLowerInvariant() -and $lock.onlineZip.bytes -eq $onlineBytes) 'release lock pins the online ZIP bytes and SHA-256'
        Assert ($lock.offlineSignedZip.sha256 -ceq (Get-DeviceBatteryFileHash $offlineZip).ToLowerInvariant() -and $lock.offlineSignedZip.bytes -eq (Get-Item -LiteralPath $offlineZip).Length) 'release lock pins the offline signed ZIP'
        Assert ($lock.manifestSha256 -ceq (Get-DeviceBatteryFileHash (Join-Path $candidate 'package-manifest.json')).ToLowerInvariant()) 'release lock pins the manifest SHA-256'
        # Raw text: PowerShell 7 ConvertFrom-Json turns ISO strings into DateTime objects.
        Assert ($lock.budget.maxBytes -eq 16000000 -and $lock.budget.warnBytes -eq 13500000 -and [IO.File]::ReadAllText($lockPath) -match '"timestampUtc":\s*"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ"') 'release lock records budget and UTC time'
        $sigRow=@($lock.signatureFiles|Where-Object {$_.path -ceq 'SHA256SUMS.txt.sig'})
        Assert ($sigRow.Count -eq 1 -and $sigRow[0].sha256 -ceq (Get-DeviceBatteryFileHash (Join-Path $offlineRelease 'SHA256SUMS.txt.sig')).ToLowerInvariant()) 'release lock pins signature file hashes'
        $lockHash=Get-DeviceBatteryFileHash $lockPath
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $offlineRelease -PrivateKeyPath $keyPath|Out-Null
        Assert ((Get-DeviceBatteryFileHash $lockPath) -ceq $lockHash) 'identical re-sign leaves release-lock.json byte-identical'
        $relockRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $offlineRelease -PrivateKeyPath $keyPath -CreateOfflineSignedZip|Out-Null}catch{$relockRejected=($_.Exception.Message -like '*already locked*')}
        Assert ($relockRejected -and (Get-DeviceBatteryFileHash $lockPath) -ceq $lockHash) 'a locked release refuses a new offline ZIP and keeps the lock'

        # RC3: the online and offline paths share one final gate (manifest/SHA-256/checksum consistency).
        $tamperRelease=Join-Path $testRoot 'tampered-zip';New-Item -ItemType Directory -Path $tamperRelease -Force|Out-Null
        $tamperZip=Join-Path $tamperRelease 'myfinder-device-battery-v1.3.6-windows-x64.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$tamperZip)
        $tamperArchive=[IO.Compression.ZipFile]::Open($tamperZip,[IO.Compression.ZipArchiveMode]::Update)
        try{$extra=$tamperArchive.CreateEntry('engine/unlisted.py');$w=New-Object IO.StreamWriter($extra.Open());try{$w.Write('# not in manifest')}finally{$w.Dispose()}}finally{$tamperArchive.Dispose()}
        [IO.File]::WriteAllText((Join-Path $tamperRelease 'SHA256SUMS.txt'),((Get-DeviceBatteryFileHash $tamperZip).ToLowerInvariant()+'  '+[IO.Path]::GetFileName($tamperZip)+[Environment]::NewLine))
        foreach($offlineFlag in @($false,$true)){
            $tamperRejected=$false
            try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $tamperRelease -PrivateKeyPath $keyPath -CreateOfflineSignedZip:$offlineFlag|Out-Null}catch{$tamperRejected=($_.Exception.Message -like '*unlisted entry*')}
            Assert ($tamperRejected -and -not (Test-Path -LiteralPath (Join-Path $tamperRelease 'SHA256SUMS.txt.sig')) -and -not (Test-Path -LiteralPath (Join-Path $tamperRelease 'release-lock.json')) -and -not (Test-Path -LiteralPath (Join-Path $tamperRelease 'offline-signed'))) ('unlisted ZIP entry is refused before any signature (offline='+$offlineFlag+')')
        }
        $staleRelease=Join-Path $testRoot 'stale-checksum';New-Item -ItemType Directory -Path $staleRelease -Force|Out-Null
        [IO.Compression.ZipFile]::CreateFromDirectory($candidate,(Join-Path $staleRelease 'myfinder-device-battery-v1.3.6-windows-x64.zip'))
        [IO.File]::WriteAllText((Join-Path $staleRelease 'SHA256SUMS.txt'),(('1'*64)+'  myfinder-device-battery-v1.3.6-windows-x64.zip'+[Environment]::NewLine))
        $staleRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $staleRelease -PrivateKeyPath $keyPath -CreateOfflineSignedZip|Out-Null}catch{$staleRejected=($_.Exception.Message -like '*not listed exactly once*')}
        Assert ($staleRejected -and -not (Test-Path -LiteralPath (Join-Path $staleRelease 'offline-signed'))) 'offline ZIP path refuses a ZIP whose SHA-256 is not in SHA256SUMS.txt'

        # RC4: a release directory with several ZIPs is ambiguous and refused before any signature.
        $zipName='myfinder-device-battery-v1.3.6-windows-x64.zip'
        $newSingleZipRelease={param($name)
            $dir=Join-Path $testRoot $name;New-Item -ItemType Directory -Path $dir -Force|Out-Null
            $path=Join-Path $dir $zipName
            [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$path)
            [IO.File]::WriteAllText((Join-Path $dir 'SHA256SUMS.txt'),((Get-DeviceBatteryFileHash $path).ToLowerInvariant()+'  '+$zipName+[Environment]::NewLine))
            return $dir}
        $noSignatureWritten={param($dir)-not (Test-Path -LiteralPath (Join-Path $dir 'SHA256SUMS.txt.sig')) -and -not (Test-Path -LiteralPath (Join-Path $dir 'package-manifest.json.sig')) -and -not (Test-Path -LiteralPath (Join-Path $dir 'release-lock.json'))}
        $multiRelease=& $newSingleZipRelease 'multi-zip'
        Copy-Item -LiteralPath (Join-Path $multiRelease $zipName) -Destination (Join-Path $multiRelease 'myfinder-device-battery-v1.3.6-extra.zip')
        $multiRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $multiRelease -PrivateKeyPath $keyPath|Out-Null}catch{$multiRejected=($_.Exception.Message -like '*Multiple ZIP files*ambiguous*')}
        Assert ($multiRejected -and (& $noSignatureWritten $multiRelease)) 'a multi-ZIP release directory is refused before any signature or release-lock.json'

        # RC4: build-lock.json written by Package.ps1 must describe exactly the ZIP being signed.
        $writeBuildLock={param($dir,$override)
            $zipPath=Join-Path $dir $zipName
            $lockZip=[ordered]@{path=$zipName;bytes=(Get-Item -LiteralPath $zipPath).Length;sha256=(Get-DeviceBatteryFileHash $zipPath).ToLowerInvariant()}
            $lock=[ordered]@{schema=1;kind='build-lock';appId='myfinder-device-battery';version='1.3.6';gitHead=$null;zip=$lockZip
                budget=[ordered]@{warnBytes=13500000;maxBytes=16000000}
                manifestSha256=(Get-DeviceBatteryFileHash (Join-Path $candidate 'package-manifest.json')).ToLowerInvariant();fileCount=1
                timestampUtc='2026-12-25T00:00:00Z'}
            foreach($field in @($override.Keys)){
                if($field -like 'zip.*'){$lock.zip[$field.Substring(4)]=$override[$field]}else{$lock[$field]=$override[$field]}
            }
            $null=Write-DeviceBatteryLockFile (Join-Path $dir 'build-lock.json') $lock}
        $mismatches=[ordered]@{
            'version'=@{version='1.3.7'}
            'zip sha256'=@{'zip.sha256'=('f'*64)}
            'zip bytes'=@{'zip.bytes'=1}
            'manifest sha256'=@{manifestSha256=('e'*64)}
        }
        $caseIndex=0
        foreach($case in $mismatches.Keys){
            $caseIndex++
            $mismatchRelease=& $newSingleZipRelease ('build-lock-mismatch-'+$caseIndex)
            & $writeBuildLock $mismatchRelease $mismatches[$case]
            $mismatchRejected=$false
            try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $mismatchRelease -PrivateKeyPath $keyPath|Out-Null}catch{$mismatchRejected=($_.Exception.Message -like '*does not match build-lock.json*')}
            Assert ($mismatchRejected -and (& $noSignatureWritten $mismatchRelease)) ('build-lock.json '+$case+' mismatch is refused before any signature or release-lock.json')
        }
        $lockedRelease=& $newSingleZipRelease 'build-lock-match'
        & $writeBuildLock $lockedRelease @{}
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $lockedRelease -PrivateKeyPath $keyPath|Out-Null
        $lockedZipHash=(Get-DeviceBatteryFileHash (Join-Path $lockedRelease $zipName)).ToLowerInvariant()
        $matchLock=Get-Content -LiteralPath (Join-Path $lockedRelease 'release-lock.json') -Raw -Encoding UTF8|ConvertFrom-Json
        Assert ((Test-Path -LiteralPath (Join-Path $lockedRelease 'SHA256SUMS.txt.sig')) -and $matchLock.onlineZip.sha256 -ceq $lockedZipHash -and $null -eq $matchLock.offlineSignedZip) 'a ZIP matching build-lock.json is signed and always gets release-lock.json'
        $plainRelease=& $newSingleZipRelease 'single-zip-no-build-lock'
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $plainRelease -PrivateKeyPath $keyPath|Out-Null
        Assert (Test-Path -LiteralPath (Join-Path $plainRelease 'release-lock.json') -PathType Leaf) 'signing a single release ZIP without build-lock.json still writes release-lock.json'
        $orphanRelease=Join-Path $testRoot 'build-lock-no-zip';New-Item -ItemType Directory -Path $orphanRelease -Force|Out-Null
        [IO.File]::WriteAllBytes((Join-Path $orphanRelease 'SHA256SUMS.txt'),$offlineSums)
        $null=Write-DeviceBatteryLockFile (Join-Path $orphanRelease 'build-lock.json') ([ordered]@{schema=1;kind='build-lock';version='1.3.6'})
        $orphanRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $orphanRelease -PrivateKeyPath $keyPath|Out-Null}catch{$orphanRejected=($_.Exception.Message -like '*build-lock.json exists but*no release ZIP*')}
        Assert ($orphanRejected -and (& $noSignatureWritten $orphanRelease)) 'build-lock.json without its ZIP is refused before any signature'

        # v2.4.0 Option B: Sign-Release.ps1 -InstallerPath signs 2-line SHA256SUMS.txt, writes .sha256, records lock.
        $instRelease=& $newSingleZipRelease 'installer-sign'
        $instName='MyFinderDeviceBattery-Setup-v1.3.6-x64.exe'
        $instPath=Join-Path $instRelease $instName
        [IO.File]::WriteAllBytes($instPath,[byte[]](0x4D,0x5A,0x90,0x00,0x03,0x00,0x00,0x00))
        $instHash=(Get-DeviceBatteryFileHash $instPath).ToLowerInvariant()
        $instBytes=(Get-Item -LiteralPath $instPath).Length
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $instRelease -PrivateKeyPath $keyPath -InstallerPath $instPath -CreateOfflineSignedZip|Out-Null
        $instSumsBytes=[IO.File]::ReadAllBytes((Join-Path $instRelease 'SHA256SUMS.txt'))
        $instSumsLines=@([Text.Encoding]::UTF8.GetString($instSumsBytes).Replace("`r",'').Split("`n")|Where-Object {$_.Length -gt 0})
        Assert ($instSumsLines.Count -eq 2 -and ($instSumsLines -ccontains ($instHash+'  '+$instName))) 'installer signing writes 2-line SHA256SUMS.txt containing ZIP and installer'
        Assert ($key.VerifyData($instSumsBytes,$oid,[IO.File]::ReadAllBytes((Join-Path $instRelease 'SHA256SUMS.txt.sig')))) '2-line SHA256SUMS.txt signature verifies'
        Assert ((Test-Path -LiteralPath ($instPath+'.sha256') -PathType Leaf) -and ([IO.File]::ReadAllText($instPath+'.sha256').Trim() -ceq ($instHash+'  '+$instName))) 'installer .sha256 sidecar matches exact digest'
        $instLock=Get-Content -LiteralPath (Join-Path $instRelease 'release-lock.json') -Raw -Encoding UTF8|ConvertFrom-Json
        Assert ($instLock.installer.path -ceq $instName -and [long]$instLock.installer.bytes -eq $instBytes -and $instLock.installer.sha256 -ceq $instHash) 'release-lock.json pins installer path/bytes/sha256'
        Assert (Test-Path -LiteralPath (Join-Path $instRelease ('offline-signed\'+$zipName)) -PathType Leaf) 'offline signed ZIP still produced alongside installer'
        # Re-sign without -InstallerPath passes when installer is intact, fails if tampered.
        & (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $instRelease -PrivateKeyPath $keyPath|Out-Null
        $savedInst=[IO.File]::ReadAllBytes($instPath)
        [IO.File]::WriteAllBytes($instPath,[byte[]](0x4D,0x5A,0xFF,0xFF,0x03,0x00,0x00,0x00))
        $instTamperRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $instRelease -PrivateKeyPath $keyPath|Out-Null}catch{$instTamperRejected=($_.Exception.Message -like '*installer differs from release-lock.json*')}
        Assert $instTamperRejected 're-sign refuses tampered installer on disk'
        [IO.File]::WriteAllBytes($instPath,$savedInst)
        # Negative checks: wrong name, non-MZ payload, installer outside ReleaseDirectory.
        $badInstNameRelease=& $newSingleZipRelease 'installer-bad-name'
        $badNamePath=Join-Path $badInstNameRelease 'WrongSetup.exe'
        [IO.File]::WriteAllBytes($badNamePath,[byte[]](0x4D,0x5A,0x90,0x00))
        $badNameRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $badInstNameRelease -PrivateKeyPath $keyPath -InstallerPath $badNamePath|Out-Null}catch{$badNameRejected=($_.Exception.Message -like '*Installer filename mismatch*')}
        Assert ($badNameRejected -and (& $noSignatureWritten $badInstNameRelease)) 'wrong installer filename rejected before signing'
        $badMzRelease=& $newSingleZipRelease 'installer-bad-mz'
        $badMzPath=Join-Path $badMzRelease $instName
        [IO.File]::WriteAllBytes($badMzPath,[byte[]](0x50,0x4B,0x03,0x04))
        $badMzRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $badMzRelease -PrivateKeyPath $keyPath -InstallerPath $badMzPath|Out-Null}catch{$badMzRejected=($_.Exception.Message -like '*missing MZ header*')}
        Assert ($badMzRejected -and (& $noSignatureWritten $badMzRelease)) 'non-PE installer rejected before signing'
        $outsideRelease=& $newSingleZipRelease 'installer-outside'
        $outsideRejected=$false
        try{& (Join-Path $scripts 'Sign-Release.ps1') -ReleaseDirectory $outsideRelease -PrivateKeyPath $keyPath -InstallerPath $instPath|Out-Null}catch{$outsideRejected=($_.Exception.Message -like '*reside directly inside ReleaseDirectory*')}
        Assert ($outsideRejected -and (& $noSignatureWritten $outsideRelease)) 'installer outside ReleaseDirectory rejected before signing'
    }finally{
        $key.Dispose()
        if(Test-Path -LiteralPath $keyPath){Remove-Item -LiteralPath $keyPath -Force}
    }
}
function Test-PackagedDocsAllowlist {
    # RC4: every relative docs/*.md link in README.md ships inside the ZIP (Package.ps1 allowlist).
    $packageText=[IO.File]::ReadAllText((Join-Path $project 'scripts\Package.ps1'))
    $allow=[regex]::Match($packageText,'foreach\(\$document in @\(([^)]*)\)\)')
    Assert $allow.Success 'Package.ps1 has a docs allowlist'
    $allowed=@([regex]::Matches($allow.Groups[1].Value,"'([^']+)'")|ForEach-Object {$_.Groups[1].Value})
    foreach($required in @('privacy.md','antivirus.md','antivirus-faq.md','compatibility.md','verification.md')){
        Assert ($allowed -contains $required) ('packaged docs allowlist includes '+$required)
    }
    $readme=[IO.File]::ReadAllText((Join-Path $project 'README.md'),[Text.Encoding]::UTF8)
    $links=@([regex]::Matches($readme,'\]\(docs/([^)#\s/]+\.md)(#[^)]*)?\)')|ForEach-Object {$_.Groups[1].Value}|Sort-Object -Unique)
    Assert ($links.Count -ge 5) 'README.md links the packaged docs'
    foreach($link in $links){
        Assert ($allowed -contains $link) ('README.md link docs/'+$link+' resolves inside the shipped ZIP')
        Assert (Test-Path -LiteralPath (Join-Path $project ('docs\'+$link)) -PathType Leaf) ('README.md link docs/'+$link+' exists in the repository')
    }
}
function Test-ReleaseSizeBudget {
    $budget=Get-DeviceBatteryZipBudget
    Assert ($budget.MaxBytes -eq 16000000 -and $budget.WarnBytes -eq 13500000) 'shared ZIP budget is 13.5 MB warn / 16.0 MB hard cap (decimal)'
    $root=Join-Path $fixture ('budget-'+[Guid]::NewGuid().ToString('N'));New-Item -ItemType Directory -Path $root -Force|Out-Null
    try {
        $small=Join-Path $root 'small.zip';$fs=[IO.File]::Create($small);try{$fs.SetLength(1024)}finally{$fs.Dispose()}
        $budgetWarnings={param($out)@($out|Where-Object {$_ -is [Management.Automation.WarningRecord]})}
        $out=@(Assert-DeviceBatteryZipBudget $small 'fixture ZIP' 3>&1)
        Assert ((@($out|Where-Object {$_ -is [long]}) -contains 1024) -and (& $budgetWarnings $out).Count -eq 0) 'small ZIP passes without a warning'
        $warn=Join-Path $root 'warn.zip';$fs=[IO.File]::Create($warn);try{$fs.SetLength(13500000)}finally{$fs.Dispose()}
        $warnings=& $budgetWarnings @(Assert-DeviceBatteryZipBudget $warn 'fixture ZIP' 3>&1)
        Assert ($warnings.Count -eq 1 -and $warnings[0].Message -like '*13.5 MB*') 'ZIP at 13.5 MB emits one budget warning'
        $edge=Join-Path $root 'edge.zip';$fs=[IO.File]::Create($edge);try{$fs.SetLength(15999999)}finally{$fs.Dispose()}
        $edgeOut=@(Assert-DeviceBatteryZipBudget $edge 'fixture ZIP' 3>&1)
        Assert ((@($edgeOut|Where-Object {$_ -is [long]}) -contains 15999999) -and (& $budgetWarnings $edgeOut).Count -eq 1) 'ZIP one byte under 16.0 MB passes the hard cap with a warning'
        $big=Join-Path $root 'big.zip';$fs=[IO.File]::Create($big);try{$fs.SetLength(16000000)}finally{$fs.Dispose()}
        $capRejected=$false
        try{$null=Assert-DeviceBatteryZipBudget $big 'fixture ZIP' 3>$null}catch{$capRejected=($_.Exception.Message -like '*16.0 MB size budget*')}
        Assert $capRejected 'ZIP at 16.0 MB fails the hard cap'
        $lockPath=Join-Path $root 'build-lock.json'
        $null=Write-DeviceBatteryLockFile $lockPath ([ordered]@{schema=1;kind='build-lock'})
        $lockRejected=$false
        try{$null=Write-DeviceBatteryLockFile $lockPath ([ordered]@{schema=1;kind='other'})}catch{$lockRejected=($_.Exception.Message -like '*immutable*')}
        Assert ($lockRejected -and (Get-Content -LiteralPath $lockPath -Raw|ConvertFrom-Json).kind -ceq 'build-lock') 'lock files are written once and never overwritten'
        $head=Get-DeviceBatteryGitHead $project
        Assert ($null -eq $head -or $head -match '^[0-9a-f]{40}$') 'git HEAD helper returns a full hash or null without invoking git'
    } finally {
        if(Test-Path -LiteralPath $root){Remove-Item -LiteralPath $root -Recurse -Force}
    }
}
function Test-PackageVerificationRouting {
    # W0: an unpacked local folder hand-off has no ZIP; it must be re-verified with
    # --verify-unpacked-package on the staged folder, never --verify-local-zip on a missing ZIP.
    $root=Join-Path $fixture ('route-'+[Guid]::NewGuid().ToString('N'))
    $ver='9.8.7'
    $zipName='myfinder-device-battery-v'+$ver+'-windows-x64.zip'
    try {
        $w1=Join-Path $root 'online';New-Item -ItemType Directory -Force $w1|Out-Null
        foreach($n in @($zipName,'SHA256SUMS.txt','SHA256SUMS.txt.sig')){[IO.File]::WriteAllText((Join-Path $w1 $n),'x')}
        $p1=Get-DeviceBatteryPackageVerification $w1 $ver
        Assert ($p1.Kind -eq 'update-package' -and $p1.Arguments[0] -eq '--verify-update-package' -and $p1.Package -eq (Join-Path $w1 'verified')) 'online/checksum ZIP routes to --verify-update-package'

        $w2=Join-Path $root 'localzip';New-Item -ItemType Directory -Force $w2|Out-Null
        foreach($n in @($zipName,'package-manifest.json.sig')){[IO.File]::WriteAllText((Join-Path $w2 $n),'x')}
        $p2=Get-DeviceBatteryPackageVerification $w2 $ver
        Assert ($p2.Kind -eq 'local-zip' -and $p2.Arguments[0] -eq '--verify-local-zip' -and $p2.Arguments[1] -eq (Join-Path $w2 $zipName) -and $p2.Arguments.Count -eq 5) 'manifest-signed local ZIP routes to --verify-local-zip'

        $w3=Join-Path $root 'unpacked';New-Item -ItemType Directory -Force (Join-Path $w3 'package')|Out-Null
        [IO.File]::WriteAllText((Join-Path $w3 'package-manifest.json.sig'),'x')
        $p3=Get-DeviceBatteryPackageVerification $w3 $ver
        Assert ($p3.Kind -eq 'unpacked' -and $p3.Arguments[0] -eq '--verify-unpacked-package' -and $p3.Arguments[1] -eq (Join-Path $w3 'package') -and $p3.Arguments[2] -eq $ver -and $p3.Arguments.Count -eq 4) 'unpacked folder routes to --verify-unpacked-package (3/4-arg CLI contract)'
        Assert ($p3.Package -eq (Join-Path $w3 'package')) 'unpacked folder is installed from the verified staged package in place'

        $w4=Join-Path $root 'unpacked-missing';New-Item -ItemType Directory -Force $w4|Out-Null
        [IO.File]::WriteAllText((Join-Path $w4 'package-manifest.json.sig'),'x')
        $threw=$false;try{Get-DeviceBatteryPackageVerification $w4 $ver|Out-Null}catch{$threw=$true}
        Assert $threw 'unpacked hand-off without a staged package fails closed'

        $fake=Join-Path $root 'fake-verifier.cmd'
        [IO.File]::WriteAllText($fake,"@echo off`r`necho %*> `"%~dp0args.txt`"`r`nexit /b 0`r`n")
        $pkg=& $script:realConfirmUpdatePackage $fake $w3 $ver
        $seen=[IO.File]::ReadAllText((Join-Path $root 'args.txt'))
        Assert ($pkg -eq (Join-Path $w3 'package') -and $seen -match '^"?--verify-unpacked-package"? ') 'Confirm-DeviceBatteryUpdatePackage invokes --verify-unpacked-package for unpacked hand-offs'
    } finally {
        if(Test-Path -LiteralPath $root){Remove-Item -LiteralPath $root -Recurse -Force}
    }
}

function Test-ModuleIndependentHashes {
    Assert ([bool](Get-Command Get-DeviceBatteryFileHash -ErrorAction SilentlyContinue)) 'shared module-independent SHA256 function exists'
    foreach($name in @('empty.txt','ordinary.txt',(([string][char]0x4e2d)+[char]0x6587+'.txt'),'hash with spaces.txt')) {
        $path=Join-Path $fixture $name
        $bytes=[byte[]]@()
        if($name -ne 'empty.txt'){$bytes=[byte[]]@(0,1,2,127,128,255,13,10)}
        [IO.File]::WriteAllBytes($path,$bytes)
        $expected=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        Assert ((Get-DeviceBatteryFileHash $path) -ceq $expected) ('shared SHA256 matches uppercase Get-FileHash for '+$name)
        $handle=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        $handle.Dispose()
    }
}
function Test-IsolatedHelperEnvironment([switch]$ValidationFailure) {
    $null=Install-DeviceBattery @install
    $started=Join-Path $target 'outputs\started.txt'
    if(Test-Path -LiteralPath $started){Remove-Item -LiteralPath $started -Force}
    $package=Join-Path $fixture ('isolated helper package-'+[Guid]::NewGuid().ToString('N'))
    Copy-Item -LiteralPath $candidate -Destination $package -Recurse
    # Keep real transaction/hash/rollback code, but route shortcuts and registry probes to fixtures.
    [IO.File]::WriteAllText((Join-Path $package 'scripts\Install-Startup.ps1'),@'
param([string]$InstallDirectory,[string]$DataDirectory,[switch]$PreserveStartup)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
function Get-DeviceBatteryStartupApproval([string]$Name){return $null}
function Update-DeviceBatteryShellIcons([string]$Executable,[string]$StartupShortcut,[string]$ManualShortcut){}
$fixture=Split-Path -Parent $DataDirectory
Install-DeviceBattery -SourceRoot (Split-Path -Parent $PSScriptRoot) -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory (Join-Path $fixture 'fake Startup') -ProgramsDirectory (Join-Path $fixture 'fake Programs') -PreserveStartup:$PreserveStartup
'@)
    $null=New-DeviceBatteryPackageManifest $package
    $work=Work
    # The harmless fixture executable accepts the independent verifier invocation. Its C# verifier
    # is covered in UpdateTests; seed that boundary's output before running the real helper.
    Copy-Item -LiteralPath $package -Destination (Join-Path $work 'verified') -Recurse
    if($ValidationFailure){[IO.File]::WriteAllText((Join-Path $work 'verified\engine\server.py'),'# fixture validation failure')}
    $modules=Join-Path $fixture 'PowerShell 7 modules only'
    if(-not (Test-Path -LiteralPath $modules)){
        New-Item -ItemType Directory -Path $modules|Out-Null
        $pwsh=Get-Command pwsh.exe -ErrorAction Stop
        Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $pwsh.Source) 'Modules\Microsoft.PowerShell.Utility') -Destination $modules -Recurse
    }
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
    $arguments=@((Join-Path $project 'scripts\Apply-Update.ps1'),'-ExecutablePath',$exe,'-DataDirectory',$data,'-Version','1.3.6','-WorkDirectory',$work,'-ParentId','2147483647','-ParentStartUtc','2026-01-01T00:00:00Z')
    $info.Arguments='-NoProfile -ExecutionPolicy Bypass -File '+(@($arguments|ForEach-Object {ConvertTo-DeviceBatteryUpdateArgument $_}) -join ' ')
    $info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.WindowStyle='Hidden'
    $info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true;$info.EnvironmentVariables['PSModulePath']=$modules
    $process=[Diagnostics.Process]::Start($info)
    try {
        $output=$process.StandardOutput.ReadToEndAsync();$errors=$process.StandardError.ReadToEndAsync()
        $finished=$process.WaitForExit(30000)
        if(-not $finished){$process.Kill();$process.WaitForExit()}
        [IO.File]::WriteAllText((Join-Path $fixture 'helper-stdout.txt'),$output.Result)
        [IO.File]::WriteAllText((Join-Path $fixture 'helper-stderr.txt'),$errors.Result)
        Assert ($finished -and $process.ExitCode -eq 0) ('isolated Windows PowerShell helper exits normally: '+$errors.Result)
    }finally{$process.Dispose()}
    $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw -Encoding UTF8|ConvertFrom-Json
    $expectedStatus=if($ValidationFailure){'failed'}else{'success'}
    $expectedVersion=if($ValidationFailure){'1.3.4'}else{'1.3.6'}
    Assert ($result.status -ceq $expectedStatus) ('Windows PowerShell helper handles PowerShell 7-only PSModulePath: '+$result.reason)
    if($ValidationFailure){Assert ($result.reason -like '*Package file is missing or changed: engine/server.py*' -and $result.reason -notlike '*Recovery restart failed*') 'isolated helper records validation failure without misreporting recovery'}
    Assert ((Read-DeviceBatteryReceipt $data).Version -ceq $expectedVersion) 'isolated helper records the expected installed version'
    $clock=[Diagnostics.Stopwatch]::StartNew()
    while(-not (Test-Path -LiteralPath $started) -and $clock.ElapsedMilliseconds -lt 5000){Start-Sleep -Milliseconds 25}
    $expectedArguments=if($ValidationFailure){''}else{'--show-updated'}
    Assert ((Test-Path -LiteralPath $started) -and [IO.File]::ReadAllText($started) -ceq ($expectedVersion+'|'+$expectedArguments)) ('isolated helper launches fixture version '+$expectedVersion+' with the correct success/recovery arguments')
    Assert (-not (Test-Path -LiteralPath $work)) 'isolated helper cleans its staging directory'
    $exitClock=[Diagnostics.Stopwatch]::StartNew()
    while(@(Get-DeviceBatteryOwnedProcesses $target).Count -gt 0 -and $exitClock.ElapsedMilliseconds -lt 5000){Start-Sleep -Milliseconds 25}
}
function Test-RecoveryRestart([string]$Fault,[switch]$LaunchFailure,[switch]$ResultFailure) {
    $null=Install-DeviceBattery @install
    $manifestReader=${function:Read-DeviceBatteryPackageManifest};$receiptReader=${function:Read-DeviceBatteryReceipt}
    $hashReader=${function:Get-DeviceBatteryFileHash};$resultWriter=${function:Write-DeviceBatteryUpdateResult}
    $script:validationFault=$Fault;$script:validationFaultActive=$false;$script:recovering=$false;$script:recoveryReads=0
    $script:restarts=@();$script:restartFailure=$LaunchFailure.IsPresent
    $previousWaitResult=$script:waitResult;$script:waitResult=$true
    function Read-DeviceBatteryPackageManifest([string]$Root) {
        if($script:recovering){$script:recoveryReads++;throw 'fixture recovery manifest unavailable'}
        if($script:validationFaultActive -and $script:validationFault -eq 'manifest'){throw 'fixture manifest validation failure'}
        & $manifestReader $Root
    }
    function Read-DeviceBatteryReceipt([string]$DataDirectory) {
        if($script:recovering){$script:recoveryReads++;throw 'fixture recovery receipt unavailable'}
        if($script:validationFaultActive -and $script:validationFault -eq 'receipt'){throw 'fixture receipt validation failure'}
        & $receiptReader $DataDirectory
    }
    function Get-FileHash {
        param([string]$LiteralPath,[string]$Algorithm)
        if($script:recovering){$script:recoveryReads++;throw 'fixture recovery hash unavailable'}
        if($script:validationFaultActive -and $script:validationFault -eq 'hash'){throw 'fixture hash validation failure'}
        Microsoft.PowerShell.Utility\Get-FileHash @PSBoundParameters
    }
    function Get-DeviceBatteryFileHash([string]$LiteralPath) {
        if($script:recovering){$script:recoveryReads++;throw 'fixture recovery hash unavailable'}
        if($script:validationFaultActive -and $script:validationFault -eq 'hash'){throw 'fixture hash validation failure'}
        & $hashReader $LiteralPath
    }
    function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory) {
        $script:validationFaultActive=$true
        try {Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $startup -ProgramsDirectory $programs -PreserveStartup}
        catch {$script:recovering=$true;throw}
    }
    function Write-DeviceBatteryUpdateResult([string]$DataDirectory,[string]$Status,[string]$Version,[string]$Reason) {
        if($ResultFailure){throw 'fixture result write failure'}
        & $resultWriter $DataDirectory $Status $Version $Reason
    }
    try {
        $parameters.WorkDirectory=Work;$thrown=$null
        try {$null=Invoke-DeviceBatteryUpdate @parameters}catch{$thrown=$_.Exception.Message}
        Assert ($script:restarts.Count -eq 1 -and $script:restarts[0] -ceq $exe) ('recovery attempts the known executable after '+$Fault+' failure; launchFailure='+$LaunchFailure+'; resultFailure='+$ResultFailure)
        Assert (-not $script:lastRestartHasWindowStyle) ('recovery restart omits WindowStyle after '+$Fault+' failure')
        Assert (-not $script:lastRestartHasArguments) ('recovery restart has no show arguments after '+$Fault+' failure')
        Assert ($script:recoveryReads -eq 0) 'recovery performs no hash, manifest or receipt checks'
        if($ResultFailure){Assert ($thrown -ceq 'fixture result write failure') 'result-write failure still attempts recovery'}
        else {
            Assert ($null -eq $thrown) 'installer failure is recorded without escaping the helper'
            $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw -Encoding UTF8|ConvertFrom-Json
            Assert ($result.status -ceq 'failed' -and $result.reason -like ('*fixture '+$Fault+' validation failure*')) 'result preserves the original validation failure'
            if($LaunchFailure){Assert ($result.reason -like '*Recovery restart failed: fixture launch failure*') 'only a launch failure records Recovery restart failed'}
            else {Assert ($result.reason -notlike '*Recovery restart failed*') 'unavailable validation never becomes a recovery launch failure'}
        }
        Assert (-not (Test-Path -LiteralPath $parameters.WorkDirectory)) 'validation-failure staging is cleaned'
    }finally{$script:validationFaultActive=$false;$script:recovering=$false;$script:restartFailure=$false;$script:waitResult=$previousWaitResult}
}
New-Item -ItemType Directory -Path $fixture -Force|Out-Null
try {
    New-Package $old '1.3.4';New-Package $candidate '1.3.6'
    Test-ReleaseManifestSignatures
    $install=@{SourceRoot=$old;InstallDirectory=$target;DataDirectory=$data;StartupDirectory=$startup;ProgramsDirectory=$programs}
    $null=Install-DeviceBattery @install
    $exe=Join-Path $target 'outputs\AtkMouseBattery.exe'
    $shell=New-DeviceBatteryShortcutShell;$shortcutName=Get-DeviceBatteryShortcutName
    $startupPath=Join-Path $startup $shortcutName;$manualPath=Join-Path $programs $shortcutName
    Assert (Test-DeviceBatteryUpdateInstallation $exe $data) 'stable qualification reuses receipt and ownership rules'
    $probeInfo=New-Object Diagnostics.ProcessStartInfo
    $probeInfo.FileName=Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
    $probeInfo.Arguments='-NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $project 'scripts\Apply-Update.ps1')+'" "-Probe" "-ExecutablePath" "'+$exe+'" "-DataDirectory" "'+$data+'"'
    $probeInfo.UseShellExecute=$false;$probeInfo.CreateNoWindow=$true;$probeInfo.WindowStyle='Hidden';$probeInfo.RedirectStandardOutput=$true
    $probe=[Diagnostics.Process]::Start($probeInfo)
    try{
        $probeText=$probe.StandardOutput.ReadToEndAsync()
        Assert ($probe.WaitForExit(30000) -and $probeText.Wait(1000) -and $probe.ExitCode -eq 0 -and $probeText.Result -ceq 'stable') 'hidden PowerShell parses quoted switches, spaces and Chinese paths correctly'
    }finally{$probe.Dispose()}
    Assert (-not (Test-DeviceBatteryUpdateInstallation (Join-Path $old 'outputs\AtkMouseBattery.exe') $data)) 'portable copy cannot update recorded installation'
    $marker=Join-Path $target '.myfinder-device-battery-install.json';$saved=[IO.File]::ReadAllText($marker)
    [IO.File]::WriteAllText($marker,$saved.Replace('myfinder-device-battery','another-app'))
    Assert (-not (Test-DeviceBatteryUpdateInstallation $exe $data)) 'foreign ownership is refused'
    [IO.File]::WriteAllText($marker,$saved)
    $receiptPath=Join-Path $data 'install.json';$receiptText=[IO.File]::ReadAllText($receiptPath)
    [IO.File]::WriteAllText($receiptPath,'{"AppId":"another-app","Schema":1,"InstallDirectory":"D:\\invalid"}')
    Assert (-not (Test-DeviceBatteryUpdateInstallation $exe $data)) 'invalid receipt cannot qualify as stable'
    [IO.File]::WriteAllText($receiptPath,$receiptText)
    $settings=Join-Path $data 'audio-settings.json';[IO.File]::WriteAllText($settings,'{"Theme":"dark","AutoCheckUpdates":false,"private":"unchanged"}')
    $settingsHash=(Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash
    $self=[Diagnostics.Process]::GetCurrentProcess()
    try {
        Assert (-not (Wait-DeviceBatteryUpdateParent $self.Id $self.StartTime.ToUniversalTime().ToString('o') $self.MainModule.FileName 5)) 'real parent wait times out without terminating the process'
        $wrongIdentity=$false
        try{$null=Wait-DeviceBatteryUpdateParent $self.Id $self.StartTime.ToUniversalTime().AddTicks(1).ToString('o') $self.MainModule.FileName 5}catch{$wrongIdentity=$true}
        Assert $wrongIdentity 'PID reuse with a different start time is refused'
        Assert (-not $self.HasExited) 'waiting never kills the parent'
    }finally{$self.Dispose()}
    $script:waitResult=$true;$script:restarts=@();$script:installCalls=0
    function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable){return $script:waitResult}
    # Signature, ZIP and directory rejection are tested by UpdateTests. This fixture only substitutes
    # the already-verified package boundary, never the transactional installer or rollback code.
    function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
    $script:restartFailure=$false
    function Start-Process {
        [CmdletBinding()]param([string]$FilePath,[string]$ArgumentList,[string]$WorkingDirectory,[string]$WindowStyle,[switch]$PassThru)
        $script:restarts+=,$FilePath
        $script:lastRestartHasWindowStyle=$PSBoundParameters.ContainsKey('WindowStyle')
        $script:lastRestartHasArguments=$PSBoundParameters.ContainsKey('ArgumentList')
        $script:lastRestartArguments=$ArgumentList
        Assert ($WorkingDirectory -ceq (Split-Path -Parent $FilePath)) 'restart directly uses the exact executable directory'
        if($script:restartFailure){throw 'fixture launch failure'}
    }
    function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
        $script:installCalls++
        # Invoke the same transaction in this scope so the fake registry/icon functions remain
        # effective. Launching a separate PowerShell entry point would lose those overrides.
        Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $startup -ProgramsDirectory $programs -PreserveStartup
    }
    function Work {
        $directory=Join-Path (Join-Path (Join-Path $data 'updates') '1.3.6') ('run-'+[Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $directory -Force|Out-Null
        return $directory
    }
    $work=Work
    $parameters=@{Executable=$exe;DataDirectory=$data;Version='1.3.6';WorkDirectory=$work;ParentId=123;ParentStartUtc='2026-01-01T00:00:00Z'}
    $link=$shell.CreateShortcut($startupPath);$link.TargetPath=Join-Path $old 'outputs\AtkMouseBattery.exe';$link.Save()
    $null=Invoke-DeviceBatteryUpdate @parameters
    Assert ((Read-DeviceBatteryReceipt $data).Version -ceq '1.3.6') 'old version updates transactionally'
    Assert ((Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash -ceq $settingsHash) 'settings preserved on success'
    Assert ($script:restarts.Count -eq 1 -and $script:restarts[0] -ceq $exe) 'restart uses exact Unicode install path'
    Assert (-not $script:lastRestartHasWindowStyle) 'successful restart omits WindowStyle so the first dialog can appear'
    Assert ($script:lastRestartArguments -ceq '--show-updated') 'successful restart requests the tray-anchored updated panel'
    Assert (-not (Test-Path -LiteralPath $work)) 'successful handoff staging cleaned'
    $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw|ConvertFrom-Json
    Assert ($result.status -ceq 'success') 'success result persisted'
    Assert ($shell.CreateShortcut($startupPath).TargetPath -ceq $exe -and $shell.CreateShortcut($startupPath).Arguments -ceq '') 'update refreshes an existing quiet startup target'
    $null=Install-DeviceBattery @install
    $null=Uninstall-DeviceBatteryStartup -SourceRoot $old -DataDirectory $data -StartupDirectory $startup -ProgramsDirectory $programs
    $parameters.WorkDirectory=Work
    $null=Invoke-DeviceBatteryUpdate @parameters
    Assert (-not (Test-Path -LiteralPath $startupPath)) 'update preserves the users removal of autostart'
    Assert ((Read-DeviceBatteryReceipt $data).Version -ceq '1.3.6') 'update without autostart succeeds'
    Assert ($shell.CreateShortcut($manualPath).TargetPath -ceq $exe -and $shell.CreateShortcut($manualPath).Arguments -ceq '--show') 'update without autostart maintains the Start menu launcher'
    foreach($decision in @(3,7,255,-1,-2)) {
        $null=Install-DeviceBattery @install
        $script:startupApproval=if($decision -lt 0){,([byte[]]@())}else{,([byte[]]@($decision,0,0,0))}
        $script:approvalUnreadable=$decision -eq -2
        $approvalBytes=[Convert]::ToBase64String($script:startupApproval)
        $parameters.WorkDirectory=Work
        $null=Invoke-DeviceBatteryUpdate @parameters
        $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw|ConvertFrom-Json
        Assert ($result.status -ceq 'success' -and (Read-DeviceBatteryReceipt $data).Version -ceq '1.3.6') ('update accepts disabled or unknown startup decision '+$decision)
        Assert ([Convert]::ToBase64String($script:startupApproval) -ceq $approvalBytes) ('update preserves Windows startup decision bytes '+$decision)
        Assert ($shell.CreateShortcut($startupPath).TargetPath -ceq $exe) ('startup target maintained for decision '+$decision)
        if($decision -in @(3,7)){Assert ((Get-DeviceBatteryStartupState $startup $exe).Status -ceq 'disabled') ('startup stays disabled '+$decision)}
        $script:startupApproval=$null;$script:approvalUnreadable=$false
    }
    # StartupApproved is keyed by shortcut filename. Keep legacy startup names in place.
    $null=Install-DeviceBattery @install
    $legacyName=@(Get-DeviceBatteryShortcutNames | Where-Object {$_ -cne $shortcutName})[0]
    $legacyPath=Join-Path $startup $legacyName
    Move-Item -LiteralPath $startupPath -Destination $legacyPath
    $script:startupApproval=[byte[]]@(3,0,0,0);$parameters.WorkDirectory=Work
    $null=Invoke-DeviceBatteryUpdate @parameters
    Assert ((Test-Path -LiteralPath $legacyPath) -and -not (Test-Path -LiteralPath $startupPath)) 'update preserves a legacy startup filename and its Windows decision'
    Assert ($shell.CreateShortcut($legacyPath).TargetPath -ceq $exe -and (Get-DeviceBatteryStartupState $startup $exe).Status -ceq 'disabled') 'legacy startup target is refreshed without enabling it'
    $script:startupApproval=$null
    # Return only the isolated fixture to its old version, then fail during a payload copy.
    $null=Install-DeviceBattery @install
    $script:restarts=@();$script:copyFailure=$false
    function Copy-Item {
        [CmdletBinding()]param([string]$LiteralPath,[string]$Destination,[switch]$Force)
        if(-not $script:copyFailure -and $Destination -ieq (Join-Path $target 'engine\server.py')){$script:copyFailure=$true;throw 'fixture mid-install failure'}
        Microsoft.PowerShell.Management\Copy-Item @PSBoundParameters
    }
    $parameters.WorkDirectory=Work
    $null=Invoke-DeviceBatteryUpdate @parameters
    Remove-Item Function:\Copy-Item
    Assert ($script:copyFailure -and (Read-DeviceBatteryReceipt $data).Version -ceq '1.3.4') 'mid-install failure rolls back receipt'
    Assert ((Read-DeviceBatteryPackageManifest $target).version -ceq '1.3.4') 'all old payload hashes restored'
    Assert ((Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash -ceq $settingsHash) 'settings preserved on rollback'
    Assert ($script:restarts.Count -eq 1 -and $script:restarts[0] -ceq $exe) 'old version restarts after rollback'
    Assert (-not $script:lastRestartHasWindowStyle) 'rollback restart omits WindowStyle so the first dialog can appear'
    Assert (-not $script:lastRestartHasArguments) 'rollback restart is quiet without either show argument'
    $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw|ConvertFrom-Json
    Assert ($result.status -ceq 'failed' -and $result.reason -like '*fixture mid-install failure*') 'failure reason available next launch'
    Assert (-not (Test-Path -LiteralPath $parameters.WorkDirectory)) 'failed handoff staging cleaned'
    # Fail after the startup link would have been saved, exercising shortcut undo as well as payload undo.
    $script:originalUndo=${function:Add-DeviceBatteryUndo}
    foreach($hasStartup in @($true,$false)) {
        $null=Install-DeviceBattery @install
        if(-not $hasStartup){$null=Uninstall-DeviceBatteryStartup -SourceRoot $old -DataDirectory $data -StartupDirectory $startup -ProgramsDirectory $programs}
        $startupHash=if($hasStartup){(Get-FileHash -LiteralPath $startupPath -Algorithm SHA256).Hash}else{$null}
        $manualHash=(Get-FileHash -LiteralPath $manualPath -Algorithm SHA256).Hash
        $script:startupApproval=[byte[]]@(3,0,0,0)
        function Add-DeviceBatteryUndo($Undo,[string]$Path,[string]$Temporary) {
            & $script:originalUndo $Undo $Path $Temporary
            if($Path -ieq $manualPath){throw 'fixture late shortcut failure'}
        }
        try{$parameters.WorkDirectory=Work;$null=Invoke-DeviceBatteryUpdate @parameters}
        finally{Set-Item Function:\Add-DeviceBatteryUndo $script:originalUndo}
        $result=Get-Content -LiteralPath (Join-Path $data 'update-result.json') -Raw|ConvertFrom-Json
        Assert ($result.status -ceq 'failed' -and $result.reason -like '*fixture late shortcut failure*') ('late shortcut failure reaches rollback; startup='+$hasStartup)
        Assert ((Read-DeviceBatteryPackageManifest $target).version -ceq '1.3.4') ('late shortcut failure restores old payload; startup='+$hasStartup)
        Assert ((Test-Path -LiteralPath $startupPath) -eq $hasStartup) ('rollback restores startup presence; startup='+$hasStartup)
        if($hasStartup){Assert ((Get-FileHash -LiteralPath $startupPath -Algorithm SHA256).Hash -ceq $startupHash) 'rollback restores exact original startup bytes'}
        Assert ((Get-FileHash -LiteralPath $manualPath -Algorithm SHA256).Hash -ceq $manualHash) ('rollback restores exact Start menu bytes; startup='+$hasStartup)
        Assert ([Convert]::ToBase64String($script:startupApproval) -ceq 'AwAAAA==') ('rollback preserves Windows startup decision; startup='+$hasStartup)
        $script:startupApproval=$null
    }
    $null=Install-DeviceBattery @install
    Assert (Test-Path -LiteralPath $startupPath) 'ordinary installation still creates a missing startup link'
    foreach($decision in @(3,255)) {
        $script:startupApproval=[byte[]]@($decision,0,0,0);$rejected=$false
        try{$null=Install-DeviceBattery @install}catch{$rejected=$true}
        Assert $rejected ('ordinary installation still rejects disabled or unknown Windows decision '+$decision)
        $script:startupApproval=$null
    }
    $script:waitResult=$false;$script:restarts=@();$before=$script:installCalls;$parameters.WorkDirectory=Work
    $null=Invoke-DeviceBatteryUpdate @parameters
    Assert ($script:installCalls -eq $before -and $script:restarts.Count -eq 0) 'parent timeout never installs or starts another app'
    Assert ((Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash -ceq $settingsHash) 'timeout preserves settings'
    # A temporary unrelated key must be rejected by the real signing command without replacing
    # an existing signature or leaking private XML into command output.
    $signing=Join-Path $fixture 'signing';New-Item -ItemType Directory -Path $signing|Out-Null
    [IO.File]::WriteAllText((Join-Path $signing 'SHA256SUMS.txt'),('0'*64+'  fixture.zip'+[Environment]::NewLine))
    $signaturePath=Join-Path $signing 'SHA256SUMS.txt.sig';[IO.File]::WriteAllText($signaturePath,'keep existing signature')
    $key=New-Object Security.Cryptography.RSACryptoServiceProvider -ArgumentList 2048;$key.PersistKeyInCsp=$false
    $privatePath=Join-Path $signing 'temporary-test-key.xml'
    try {
        [IO.File]::WriteAllText($privatePath,$key.ToXmlString($true));$rejected=$false
        try{& (Join-Path $project 'scripts\Sign-Release.ps1') -ReleaseDirectory $signing -PrivateKeyPath $privatePath|Out-Null}catch{$rejected=$true}
        Assert $rejected 'signing tool rejects a key other than the built-in release key'
        Assert ([IO.File]::ReadAllText($signaturePath) -ceq 'keep existing signature') 'failed signing preserves existing signature'
    }finally{$key.Dispose();if(Test-Path -LiteralPath $privatePath){Remove-Item -LiteralPath $privatePath -Force}}
    # Exercise both real forwarding layers with a harmless installer boundary in fake folders.
    $forwardPackage=Join-Path $fixture 'forward package';$forwardScripts=Join-Path $forwardPackage 'scripts'
    New-Item -ItemType Directory -Path $forwardScripts -Force|Out-Null
    Copy-Item -LiteralPath (Join-Path $project 'scripts\Install-Startup.ps1') -Destination (Join-Path $forwardScripts 'Install-Startup.ps1')
    [IO.File]::WriteAllText((Join-Path $forwardScripts 'Install.Common.ps1'),@'
function Install-DeviceBattery {
    param($SourceRoot,$InstallDirectory,$DataDirectory,$StartupDirectory,$ProgramsDirectory,[switch]$PreserveStartup)
    [pscustomobject]@{InstallDirectory=$InstallDirectory;DataDirectory=$DataDirectory;PreserveStartup=$PreserveStartup.IsPresent}
}
'@)
    $forwarded=& $script:realUpdateInstaller $forwardPackage $target $data
    Assert ($forwarded.PreserveStartup -and $forwarded.InstallDirectory -ceq $target -and $forwarded.DataDirectory -ceq $data) 'real update helper and entry point forward preserve mode and exact paths'
    $ordinary=& (Join-Path $forwardScripts 'Install-Startup.ps1') -InstallDirectory $target -DataDirectory $data -StartupDirectory $startup -ProgramsDirectory $programs
    Assert (-not $ordinary.PreserveStartup) 'ordinary entry point defaults to the original install mode'
    function Test-CustomInstallPathMigration {
        $migRoot=Join-Path $fixture ('migration-'+[Guid]::NewGuid().ToString('N'))
        $migOld=Join-Path $migRoot 'old install'
        $migNew=Join-Path $migRoot (([string][char]0x4e2d)+[char]0x6587+' custom dir')
        $migCleanOld=Join-Path $migRoot 'clean old'
        $migCleanNew=Join-Path $migRoot 'clean new'
        $migData=Join-Path $migRoot 'mig data'
        $migStartup=Join-Path $migRoot 'mig startup'
        $migPrograms=Join-Path $migRoot 'mig programs'
        New-Item -ItemType Directory -Path $migData,$migStartup,$migPrograms -Force | Out-Null

        $migInstall=@{SourceRoot=$old;InstallDirectory=$migOld;DataDirectory=$migData;StartupDirectory=$migStartup;ProgramsDirectory=$migPrograms}
        $null=Install-DeviceBattery @migInstall
        $oldExe=Join-Path $migOld 'outputs\AtkMouseBattery.exe'
        $userNote=Join-Path $migOld 'user-notes.txt'
        [IO.File]::WriteAllText($userNote,'keep user note')
        $editedOwned=Join-Path $migOld 'LICENSE'
        [IO.File]::WriteAllText($editedOwned,'user edited license')

        $savedConfirm=${function:Confirm-DeviceBatteryUpdatePackage}
        $savedInstaller=${function:Invoke-DeviceBatteryUpdateInstaller}
        $savedWait=${function:Wait-DeviceBatteryUpdateParent}
        $savedStart=${function:Start-DeviceBatteryUpdatedApp}
        $script:migStarted=$null
        try {
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $migStartup -ProgramsDirectory $migPrograms -PreserveStartup
            }
            function Start-DeviceBatteryUpdatedApp([string]$Executable){$script:migStarted=$Executable}

            function New-MigWork([string]$Version) {
                $w=Join-Path $migData ('updates\'+$Version+'\run-'+[Guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $w -Force | Out-Null
                return $w
            }

            # 1) Reject nested / data-overlap / nonempty foreign targets without mutating old installation
            $nonEmptyForeign=Join-Path $migRoot 'foreign nonempty'
            New-Item -ItemType Directory -Path $nonEmptyForeign -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $nonEmptyForeign 'other.txt'),'foreign')
            foreach($badTarget in @((Join-Path $migOld 'nested child'), (Join-Path $migData 'inside data'), $nonEmptyForeign, '\\server\share\myfinder')) {
                $script:migStarted=$null
                $null=Invoke-DeviceBatteryUpdate -Executable $oldExe -DataDirectory $migData -Version '1.3.6' -WorkDirectory (New-MigWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $badTarget
                $res=Get-Content -LiteralPath (Join-Path $migData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
                Assert ($res.status -ceq 'failed' -and $null -eq $script:migStarted) ('migration rejects invalid target '+$badTarget)
                Assert ([IO.Path]::GetFullPath((Read-DeviceBatteryReceipt $migData).InstallDirectory).TrimEnd([char]92) -ieq $migOld.TrimEnd([char]92)) ('rejected migration preserves old receipt for '+$badTarget)
                Assert (Test-Path -LiteralPath $oldExe -PathType Leaf) ('rejected migration preserves old executable for '+$badTarget)
            }

            # 1b) If starting the migrated app fails, old receipt is restored and old files remain untouched
            $migFailNew=Join-Path $migRoot 'launch-fail-new'
            function Start-DeviceBatteryUpdatedApp([string]$Executable){throw 'simulated migrated launch failure'}
            $null=Invoke-DeviceBatteryUpdate -Executable $oldExe -DataDirectory $migData -Version '1.3.6' -WorkDirectory (New-MigWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $migFailNew
            $failRes=Get-Content -LiteralPath (Join-Path $migData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $restoredReceipt=Read-DeviceBatteryReceipt $migData
            Assert ($failRes.status -ceq 'failed' -and $restoredReceipt.Version -ceq '1.3.4' -and [IO.Path]::GetFullPath($restoredReceipt.InstallDirectory).TrimEnd([char]92) -ieq $migOld.TrimEnd([char]92)) 'migrated launch failure restores previous receipt'
            Assert (Test-Path -LiteralPath $oldExe -PathType Leaf) 'migrated launch failure keeps old executable intact'
            function Start-DeviceBatteryUpdatedApp([string]$Executable){$script:migStarted=$Executable}

            # 2) Valid cross-directory migration with user files in old directory
            $script:migStarted=$null
            $null=Invoke-DeviceBatteryUpdate -Executable $oldExe -DataDirectory $migData -Version '1.3.6' -WorkDirectory (New-MigWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $migNew
            $res=Get-Content -LiteralPath (Join-Path $migData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $newExe=Join-Path $migNew 'outputs\AtkMouseBattery.exe'
            $newReceipt=Read-DeviceBatteryReceipt $migData
            Assert ($res.status -ceq 'success') ('cross-directory migration reports success (reason='+$res.reason+')')
            Assert ($script:migStarted -ieq $newExe) 'cross-directory migration launches the new executable'
            Assert ($newReceipt.Version -ceq '1.3.6' -and [IO.Path]::GetFullPath($newReceipt.InstallDirectory).TrimEnd([char]92) -ieq $migNew.TrimEnd([char]92)) 'receipt updates to migrated version and directory'
            Assert (Test-Path -LiteralPath $newExe -PathType Leaf) 'migrated executable exists in new directory'
            $shell=New-DeviceBatteryShortcutShell
            $linkName=Get-DeviceBatteryShortcutName
            Assert ($shell.CreateShortcut((Join-Path $migStartup $linkName)).TargetPath -ieq $newExe) 'startup shortcut retargets to migrated executable'
            Assert ($shell.CreateShortcut((Join-Path $migPrograms $linkName)).TargetPath -ieq $newExe) 'programs shortcut retargets to migrated executable'
            Assert (-not (Test-Path -LiteralPath $oldExe)) 'migration removes unmodified old owned executable'
            Assert (-not (Test-Path -LiteralPath (Join-Path $migOld 'engine\server.py'))) 'migration removes unmodified old owned engine files'
            Assert (-not (Test-Path -LiteralPath (Join-Path $migOld '.myfinder-device-battery-install.json'))) 'migration removes old ownership marker'
            Assert ([IO.File]::ReadAllText($userNote) -ceq 'keep user note') 'migration preserves unknown user files in old directory'
            Assert ([IO.File]::ReadAllText($editedOwned) -ceq 'user edited license') 'migration preserves user-modified files in old directory'

            # 3) Clean old directory migration removes the empty old root completely
            $migData2=Join-Path $migRoot 'mig data 2'
            $migStartup2=Join-Path $migRoot 'mig startup 2'
            $migPrograms2=Join-Path $migRoot 'mig programs 2'
            New-Item -ItemType Directory -Path $migData2,$migStartup2,$migPrograms2 -Force | Out-Null
            $null=Install-DeviceBattery -SourceRoot $old -InstallDirectory $migCleanOld -DataDirectory $migData2 -StartupDirectory $migStartup2 -ProgramsDirectory $migPrograms2
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $migStartup2 -ProgramsDirectory $migPrograms2 -PreserveStartup
            }
            $w2=Join-Path $migData2 ('updates\1.3.6\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $w2 -Force | Out-Null
            $null=Invoke-DeviceBatteryUpdate -Executable (Join-Path $migCleanOld 'outputs\AtkMouseBattery.exe') -DataDirectory $migData2 -Version '1.3.6' -WorkDirectory $w2 -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $migCleanNew
            Assert (-not (Test-Path -LiteralPath $migCleanOld)) 'clean old installation directory is removed once empty'
            Assert (Test-Path -LiteralPath (Join-Path $migCleanNew 'outputs\AtkMouseBattery.exe') -PathType Leaf) 'clean migration installs into target directory'
        } finally {
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart
        }
    }
    function Test-PortableUpdateInstall {
        $pRoot=Join-Path $fixture ('portable-install-'+[Guid]::NewGuid().ToString('N'))
        $pSource=Join-Path $pRoot 'downloads portable copy'
        $pTarget=Join-Path $pRoot 'fixed target dir'
        $pData=Join-Path $pRoot 'data'
        $pStartup=Join-Path $pRoot 'startup'
        $pPrograms=Join-Path $pRoot 'programs'
        New-Item -ItemType Directory -Path $pData,$pStartup,$pPrograms -Force | Out-Null
        Copy-Item -LiteralPath $old -Destination $pSource -Recurse
        $pExe=Join-Path $pSource 'outputs\AtkMouseBattery.exe'
        $pUserFile=Join-Path $pSource 'downloaded-photo.jpg'
        [IO.File]::WriteAllText($pUserFile,'unrelated user file in downloads')

        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStart=(Get-Item Function:\Start-DeviceBatteryUpdatedApp).ScriptBlock
        $pState=[pscustomobject]@{StartedExe=''}
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $pStartup -ProgramsDirectory $pPrograms -PreserveStartup
            }
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}
            function Start-DeviceBatteryUpdatedApp([string]$Executable){$pState.StartedExe=$Executable}

            # 1) Reject portable install with empty target or same-as-portable target
            $wBad=Join-Path $pData ('updates\1.3.6\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $wBad -Force | Out-Null
            $null=Invoke-DeviceBatteryUpdate -Executable $pExe -DataDirectory $pData -Version '1.3.6' -WorkDirectory $wBad -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $pSource -PortableInstall
            $badRes=Get-Content -LiteralPath (Join-Path $pData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($badRes.status -ceq 'failed' -and $badRes.reason -like '*separate installation directory*') 'portable install refuses in-place overwrite of portable directory'

            # 2) Valid separate target installs signed update without forcing autostart and leaves portable copy intact
            $wGood=Join-Path $pData ('updates\1.3.6\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $wGood -Force | Out-Null
            $null=Invoke-DeviceBatteryUpdate -Executable $pExe -DataDirectory $pData -Version '1.3.6' -WorkDirectory $wGood -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $pTarget -PortableInstall
            $goodRes=Get-Content -LiteralPath (Join-Path $pData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($goodRes.status -ceq 'success') ('portable install to fixed directory succeeds: '+$goodRes.reason)
            Assert ($pState.StartedExe -ieq (Join-Path $pTarget 'outputs\AtkMouseBattery.exe')) 'portable install launches newly installed fixed executable'
            Assert ((Read-DeviceBatteryReceipt $pData).Version -ceq '1.3.6') 'portable install records new fixed installation receipt'
            Assert (@(Get-ChildItem -LiteralPath $pStartup -Filter '*.lnk').Count -eq 0) 'portable install uses PreserveStartup and never forces autostart'
            Assert ((Test-Path -LiteralPath $pExe -PathType Leaf) -and [IO.File]::ReadAllText($pUserFile) -ceq 'unrelated user file in downloads') 'portable install leaves original portable folder and user files completely untouched'
        } finally {
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart
        }
    }
    function Test-AtomicResultAndRollbackHardening {
        $aData=Join-Path $fixture ('atomic-result-'+[Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $aData -Force | Out-Null
        # Repeated overwrites must replace atomically via MoveFileExW without leaving ~RF*.TMP or *.tmp artifacts.
        Write-DeviceBatteryUpdateResult $aData 'failed' '1.3.6' 'first attempt'
        Write-DeviceBatteryUpdateResult $aData 'success' '1.3.6' ''
        $finalRes=Get-Content -LiteralPath (Join-Path $aData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert ($finalRes.status -ceq 'success' -and $finalRes.version -ceq '1.3.6') 'atomic Write-DeviceBatteryUpdateResult overwrites existing update-result.json cleanly'
        $leftovers=@(Get-ChildItem -LiteralPath $aData -Force | Where-Object { $_.Name -like '*.tmp' -or $_.Name -like '~RF*' })
        Assert ($leftovers.Count -eq 0) 'atomic update-result write leaves zero temp or ~RF*.TMP artifacts'

        # Oversized update.log (>1MB) truncates cleanly as UTF-8 without BOM and records newest line.
        $logPath=Join-Path $aData 'update.log'
        [IO.File]::WriteAllText($logPath,('x' * 1050000),(New-Object Text.UTF8Encoding($false)))
        Write-DeviceBatteryUpdateResult $aData 'success' '1.3.6' 'post-rotate-marker'
        $logBytes=[IO.File]::ReadAllBytes($logPath)
        $hasBom=$logBytes.Length -ge 3 -and $logBytes[0] -eq 0xEF -and $logBytes[1] -eq 0xBB -and $logBytes[2] -eq 0xBF
        $logText=[IO.File]::ReadAllText($logPath,(New-Object Text.UTF8Encoding($false)))
        Assert (-not $hasBom -and $logBytes.Length -lt 4096 -and $logText.Contains('post-rotate-marker')) 'oversized update.log rotates cleanly as UTF-8 without BOM'

        # Post-install launch failure during migration atomically restores prior install.json receipt without temp leftovers.
        $rRoot=Join-Path $fixture ('rollback-atomic-'+[Guid]::NewGuid().ToString('N'))
        $rOld=Join-Path $rRoot 'old dir'
        $rNew=Join-Path $rRoot 'new dir'
        $rData=Join-Path $rRoot 'data'
        $rStartup=Join-Path $rRoot 'startup'
        $rPrograms=Join-Path $rRoot 'programs'
        New-Item -ItemType Directory -Path $rData,$rStartup,$rPrograms -Force | Out-Null
        $null=Install-DeviceBattery -SourceRoot $old -InstallDirectory $rOld -DataDirectory $rData -StartupDirectory $rStartup -ProgramsDirectory $rPrograms
        $origReceipt=[IO.File]::ReadAllText((Join-Path $rData 'install.json'),(New-Object Text.UTF8Encoding($false)))
        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStart=(Get-Item Function:\Start-DeviceBatteryUpdatedApp).ScriptBlock
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $rStartup -ProgramsDirectory $rPrograms -PreserveStartup
            }
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}
            function Start-DeviceBatteryUpdatedApp([string]$Executable){throw 'simulated launch crash after migration'}
            $wFail=Join-Path $rData ('updates\1.3.6\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $wFail -Force | Out-Null
            $null=Invoke-DeviceBatteryUpdate -Executable (Join-Path $rOld 'outputs\AtkMouseBattery.exe') -DataDirectory $rData -Version '1.3.6' -WorkDirectory $wFail -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -TargetInstallDirectory $rNew
            $restoredReceipt=[IO.File]::ReadAllText((Join-Path $rData 'install.json'),(New-Object Text.UTF8Encoding($false)))
            Assert ($restoredReceipt -ceq $origReceipt) 'failed post-migration launch atomically restores exact prior install.json receipt'
            $rLeftovers=@(Get-ChildItem -LiteralPath $rData -Force | Where-Object { $_.Name -like '*.tmp' -or $_.Name -like '~RF*' })
            Assert ($rLeftovers.Count -eq 0) 'atomic receipt rollback leaves zero temp artifacts'

            # Verify DeviceBatteryUpdate.AtomicFile pins kernel32.dll MoveFileExW to System32
            $atomicType='DeviceBatteryUpdate.AtomicFile' -as [type]
            Assert ($null -ne $atomicType) 'DeviceBatteryUpdate.AtomicFile type loaded'
            $moveMethod=$atomicType.GetMethod('MoveFileExW',[Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::Static)
            Assert ($null -ne $moveMethod) 'MoveFileExW P/Invoke exists'
            $searchAttr=[Attribute]::GetCustomAttribute($moveMethod,[Runtime.InteropServices.DefaultDllImportSearchPathsAttribute])
            Assert ($null -ne $searchAttr -and $searchAttr.Paths -eq [Runtime.InteropServices.DllImportSearchPath]::System32) 'Update.Common.ps1 pins MoveFileExW to System32'
        } finally {
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart
        }
    }
    function Test-HealthHandshakeAndAutoRollback {
        $hRoot=Join-Path $fixture ('hh-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
        $hTarget=Join-Path $hRoot 'installed app'
        $hData=Join-Path $hRoot 'data'
        $hStartup=Join-Path $hRoot 'startup'
        $hPrograms=Join-Path $hRoot 'programs'
        New-Item -ItemType Directory -Path $hData,$hStartup,$hPrograms -Force | Out-Null
        $null=Install-DeviceBattery -SourceRoot $old -InstallDirectory $hTarget -DataDirectory $hData -StartupDirectory $hStartup -ProgramsDirectory $hPrograms
        $hExe=Join-Path $hTarget 'outputs\AtkMouseBattery.exe'
        $hLauncher=Join-Path $hTarget (Get-DeviceBatteryLauncherName)
        Assert (Test-Path -LiteralPath $hLauncher -PathType Leaf) 'root brand launcher is installed and tracked in receipt'

        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStartProcess=if(Test-Path Function:\Start-Process){(Get-Item Function:\Start-Process).ScriptBlock}else{$null}
        if($savedStartProcess){Remove-Item Function:\Start-Process}
        $prevMode=$env:MYFINDER_FIXTURE_HEALTH_MODE
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $hStartup -ProgramsDirectory $hPrograms -PreserveStartup
            }
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}
            function New-HWork([string]$Version) {
                $w=Join-Path $hData ('updates\'+$Version+'\run-'+[Guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $w -Force | Out-Null
                return $w
            }

            # 1) Crash before health confirmation -> automatic rollback to 1.3.4 & boot failure #1 recorded
            $env:MYFINDER_FIXTURE_HEALTH_MODE='crash'
            $null=Invoke-DeviceBatteryUpdate -Executable $hExe -DataDirectory $hData -Version '1.3.6' -WorkDirectory (New-HWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 3000
            $res1=Get-Content -LiteralPath (Join-Path $hData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $fail1=Get-Content -LiteralPath (Join-Path $hData 'update-boot-failures.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($res1.status -ceq 'failed' -and $res1.reason -like '*Automatic rollback restored previous stable version 1.3.4*') 'early crash before health handshake rolls back to previous stable version'
            Assert ((Read-DeviceBatteryReceipt $hData).Version -ceq '1.3.4' -and (Read-DeviceBatteryPackageManifest $hTarget).version -ceq '1.3.4') 'rollback restores 1.3.4 receipt and payload manifest'
            Assert ($fail1.consecutiveFailures -eq 1 -and $fail1.version -ceq '1.3.6') 'first boot failure increments counter to 1'

            # 2) Hang/timeout without health confirmation -> stops unhealthy process, rolls back & increments consecutive failures to 2
            $env:MYFINDER_FIXTURE_HEALTH_MODE='hang'
            $null=Invoke-DeviceBatteryUpdate -Executable $hExe -DataDirectory $hData -Version '1.3.6' -WorkDirectory (New-HWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 1200
            $res2=Get-Content -LiteralPath (Join-Path $hData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $fail2=Get-Content -LiteralPath (Join-Path $hData 'update-boot-failures.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($res2.status -ceq 'failed' -and $res2.reason -like '*did not confirm UI and Python engine ready handshake*' -and $res2.reason -like '*boot failure #2*') 'timeout without ready handshake triggers automatic rollback and logs consecutive failure #2'
            Assert ((Read-DeviceBatteryReceipt $hData).Version -ceq '1.3.4' -and (Read-DeviceBatteryPackageManifest $hTarget).version -ceq '1.3.4') 'timeout rollback preserves 1.3.4 intact'
            Assert ($fail2.consecutiveFailures -eq 2) 'consecutive boot failure counter reaches 2'

            # 3) Slow startup (1.8s > legacy 1.5s) with 0 online devices succeeds inside 25s grace window and clears failure counter
            $env:MYFINDER_FIXTURE_HEALTH_MODE='slow_ok'
            $null=Invoke-DeviceBatteryUpdate -Executable $hExe -DataDirectory $hData -Version '1.3.6' -WorkDirectory (New-HWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 25000
            $res3=Get-Content -LiteralPath (Join-Path $hData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($res3.status -ceq 'success') ('slow startup with 0 online devices completes health handshake inside 25s grace window: '+$res3.reason)
            Assert ((Read-DeviceBatteryReceipt $hData).Version -ceq '1.3.6' -and (Read-DeviceBatteryPackageManifest $hTarget).version -ceq '1.3.6') 'healthy upgrade settles on 1.3.6'
            Assert (-not (Test-Path -LiteralPath (Join-Path $hData 'update-boot-failures.json'))) 'successful health handshake clears consecutive boot failure counter'

            # 4) Direct PS5.1/PS7 regression for processStartTimeUtc (Nullable[DateTime] unboxing in PS 5.1)
            $sigPath=Join-Path $hData 'ps-compat-health.json'
            $nowUtc=[DateTime]::UtcNow
            $sigWithStart=([ordered]@{schema=1;pid=4242;version='2.4.2';executablePath=$hExe;uiLoopAlive=$true;engineReady=$true;deviceCount=0;bootToken='tok-ps51';processStartTimeUtc=$nowUtc.ToString('o');confirmedAtUtc=$nowUtc.ToString('o')} | ConvertTo-Json -Compress)
            [IO.File]::WriteAllText($sigPath,$sigWithStart,(New-Object Text.UTF8Encoding($false)))
            Assert (Test-DeviceBatteryHealthSignal $sigPath $hExe '2.4.2' 4242 'tok-ps51' $nowUtc) 'health signal with processStartTimeUtc passes on current PowerShell host'
            Assert (-not (Test-DeviceBatteryHealthSignal $sigPath $hExe '2.4.2' 4242 'tok-ps51' ($nowUtc.AddSeconds(12)))) 'health signal rejects processStartTimeUtc skewed by 12s'
            $sigLegacy=([ordered]@{schema=1;pid=4242;version='2.4.2';executablePath=$hExe;uiLoopAlive=$true;engineReady=$true;deviceCount=0;bootToken='tok-leg';confirmedAtUtc=$nowUtc.ToString('o')} | ConvertTo-Json -Compress)
            [IO.File]::WriteAllText($sigPath,$sigLegacy,(New-Object Text.UTF8Encoding($false)))
            Assert (Test-DeviceBatteryHealthSignal $sigPath $hExe '2.4.2' 4242 'tok-leg' $nowUtc) 'legacy updater health signal without processStartTimeUtc still validates token/pid/version/path'
        } finally {
            $env:MYFINDER_FIXTURE_HEALTH_MODE=$prevMode
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            if($savedStartProcess){Set-Item Function:\Start-Process $savedStartProcess}
        }
    }
    function Test-InnoSchema1InPlaceUpdateAndRollback {
        $iRoot=Join-Path $fixture ('inno-s1-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
        $iStartup=Join-Path $iRoot 'startup'
        $iPrograms=Join-Path $iRoot 'programs'
        New-Item -ItemType Directory -Path $iStartup,$iPrograms -Force | Out-Null

        function Reset-InnoSchema1Fixture([string]$CaseName) {
            $caseRoot=Join-Path $iRoot $CaseName
            $AppDir=Join-Path $caseRoot 'installed app'
            $DataDir=Join-Path $caseRoot 'data'
            New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
            Copy-Item -LiteralPath $old -Destination $AppDir -Recurse -Force
            [IO.File]::WriteAllText((Join-Path $AppDir 'unins000.exe'),'fake-uninstaller',(New-Object Text.UTF8Encoding($false)))
            [IO.File]::WriteAllText((Join-Path $AppDir 'unins000.dat'),'fake-uninstaller-data',(New-Object Text.UTF8Encoding($false)))
            $exePath=Join-Path $AppDir 'outputs\AtkMouseBattery.exe'
            $schema1=[ordered]@{
                AppId='myfinder-device-battery'
                Schema=1
                Version='1.3.4'
                InstallDirectory=$AppDir
                ExecutablePath=$exePath
            } | ConvertTo-Json -Depth 4
            [IO.File]::WriteAllText((Join-Path $AppDir '.myfinder-device-battery-install.json'),$schema1,(New-Object Text.UTF8Encoding($false)))
            [IO.File]::WriteAllText((Join-Path $DataDir 'install.json'),$schema1,(New-Object Text.UTF8Encoding($false)))
            $settingsPath=Join-Path $DataDir 'audio-settings.json'
            [IO.File]::WriteAllText($settingsPath,'{"Theme":"light","keep":"yes"}',(New-Object Text.UTF8Encoding($false)))
            return @{AppDir=$AppDir;DataDir=$DataDir;Exe=$exePath;Settings=$settingsPath;SettingsHash=(Get-FileHash -LiteralPath $settingsPath -Algorithm SHA256).Hash}
        }
        function New-IWork([string]$DataDir,[string]$Version) {
            $w=Join-Path $DataDir ('updates\'+$Version+'\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $w -Force | Out-Null
            return $w
        }

        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStartProcess=if(Test-Path Function:\Start-Process){(Get-Item Function:\Start-Process).ScriptBlock}else{$null}
        if($savedStartProcess){Remove-Item Function:\Start-Process}
        $prevMode=$env:MYFINDER_FIXTURE_HEALTH_MODE
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $candidate}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $iStartup -ProgramsDirectory $iPrograms -PreserveStartup
            }
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}

            # 1) Schema 1 (Inno Setup) upgrades in place to Schema 2 v1.3.6 and preserves settings + unins000.*
            $fx=Reset-InnoSchema1Fixture 'upgrade'
            Assert (Test-DeviceBatteryUpdateInstallation $fx.Exe $fx.DataDir) 'Inno Schema 1 install qualifies as stable'
            $env:MYFINDER_FIXTURE_HEALTH_MODE='slow_ok'
            $null=Invoke-DeviceBatteryUpdate -Executable $fx.Exe -DataDirectory $fx.DataDir -Version '1.3.6' -WorkDirectory (New-IWork $fx.DataDir '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 25000
            $res1=Get-Content -LiteralPath (Join-Path $fx.DataDir 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $rec1=Read-DeviceBatteryReceipt $fx.DataDir
            Assert ($res1.status -ceq 'success') ('Inno Schema 1 in-place update succeeds: '+$res1.reason)
            Assert ($rec1.Schema -eq 2 -and $rec1.Version -ceq '1.3.6') 'Inno Schema 1 receipt upgrades to Schema 2 v1.3.6'
            Assert ((Get-FileHash -LiteralPath $fx.Settings -Algorithm SHA256).Hash -ceq $fx.SettingsHash) 'Inno Schema 1 update preserves user settings'
            Assert ((Test-Path -LiteralPath (Join-Path $fx.AppDir 'unins000.exe') -PathType Leaf) -and (Test-Path -LiteralPath (Join-Path $fx.AppDir 'unins000.dat') -PathType Leaf)) 'Inno Schema 1 update preserves unins000.*'

            # 2) Schema 1 install with crashing 1.3.6 rolls back cleanly to 1.3.4 Schema 1 receipt and keeps unins000.*
            $fx=Reset-InnoSchema1Fixture 'rollback'
            $newRel='outputs/new-in-136.txt'
            [IO.File]::WriteAllText((Join-Path $candidate 'outputs\new-in-136.txt'),'only-136',(New-Object Text.UTF8Encoding($false)))
            $null=New-DeviceBatteryPackageManifest $candidate
            try {
                $env:MYFINDER_FIXTURE_HEALTH_MODE='crash'
                $null=Invoke-DeviceBatteryUpdate -Executable $fx.Exe -DataDirectory $fx.DataDir -Version '1.3.6' -WorkDirectory (New-IWork $fx.DataDir '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 3000
                $res2=Get-Content -LiteralPath (Join-Path $fx.DataDir 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
                $rec2=Read-DeviceBatteryReceipt $fx.DataDir
                Assert ($res2.status -ceq 'failed' -and $res2.reason -like '*Automatic rollback restored previous stable version 1.3.4*') 'Schema 1 crash rolls back to 1.3.4'
                Assert ($rec2.Schema -eq 1 -and $rec2.Version -ceq '1.3.4' -and (Read-DeviceBatteryPackageManifest $fx.AppDir).version -ceq '1.3.4') 'Schema 1 rollback restores original Schema 1 receipt and 1.3.4 manifest'
                Assert ((Test-Path -LiteralPath (Join-Path $fx.AppDir 'unins000.exe') -PathType Leaf) -and (Test-Path -LiteralPath (Join-Path $fx.AppDir 'unins000.dat') -PathType Leaf)) 'Schema 1 rollback preserves unins000.*'
                Assert (-not (Test-Path -LiteralPath (Join-Path $fx.AppDir $newRel))) 'Schema 1 rollback removes file added only in 1.3.6'
            } finally {
                Remove-Item -LiteralPath (Join-Path $candidate 'outputs\new-in-136.txt') -Force -ErrorAction SilentlyContinue
                $null=New-DeviceBatteryPackageManifest $candidate
            }

            # 3) Schema 1 fail-closed when package-manifest.json is tampered or missing
            $fx=Reset-InnoSchema1Fixture 'failclosed'
            [IO.File]::AppendAllText((Join-Path $fx.AppDir 'engine\server.py'),'# tampered')
            Assert ($null -eq (Backup-DeviceBatteryStableInstallation $fx.AppDir $fx.DataDir (Join-Path $iRoot 'snap-tampered'))) 'Schema 1 backup fails closed on tampered payload'
            $script:failClosedRestarts=@()
            function Start-Process {
                [CmdletBinding()]param([string]$FilePath,[string]$ArgumentList,[string]$WorkingDirectory,[string]$WindowStyle,[switch]$PassThru)
                $script:failClosedRestarts+=,$FilePath
            }
            $null=Invoke-DeviceBatteryUpdate -Executable $fx.Exe -DataDirectory $fx.DataDir -Version '1.3.6' -WorkDirectory (New-IWork $fx.DataDir '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 3000
            $res3=Get-Content -LiteralPath (Join-Path $fx.DataDir 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert ($res3.status -ceq 'failed' -and $res3.reason -like '*Unable to create rollback snapshot*') 'Schema 1 tampered payload aborts in-place overwrite'
            Assert ($script:failClosedRestarts.Count -eq 1 -and $script:failClosedRestarts[0] -ceq $fx.Exe) 'Schema 1 tampered payload restarts old executable'
            Remove-Item -LiteralPath (Join-Path $fx.AppDir 'package-manifest.json') -Force
            Assert ($null -eq (Backup-DeviceBatteryStableInstallation $fx.AppDir $fx.DataDir (Join-Path $iRoot 'snap-missing'))) 'Schema 1 backup fails closed when package-manifest.json is missing'
        } finally {
            $env:MYFINDER_FIXTURE_HEALTH_MODE=$prevMode
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            if($savedStartProcess){Set-Item Function:\Start-Process $savedStartProcess}
            elseif(Test-Path Function:\Start-Process){Remove-Item Function:\Start-Process}
        }
    }
    function Test-SignUpdateManifestRolloutAndRevoked {
        $smRoot=Join-Path $fixture ('sign-manifest-rollout-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
        $smOut=Join-Path $smRoot 'out'
        New-Item -ItemType Directory -Path $smRoot,$smOut -Force | Out-Null
        $key=New-Object Security.Cryptography.RSACryptoServiceProvider -ArgumentList 2048
        $key.PersistKeyInCsp=$false
        $keyPath=Join-Path $smRoot 'ephemeral.xml'
        $signScript=Join-Path $project 'scripts\Sign-UpdateManifest.ps1'
        try {
            $pubXml=$key.ToXmlString($false)
            [IO.File]::WriteAllText($keyPath,$key.ToXmlString($true),(New-Object Text.UTF8Encoding($false)))
            $oid=[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256')

            # 1) Valid canary rollout + min_safe_version + single-element revoked array
            & $signScript -Version '2.5.0' -Seq 42 -RolloutPercent 5 -MinSafeVersion '2.4.4' -RevokedVersions @('2.4.2') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut | Out-Null
            $manBytes=[IO.File]::ReadAllBytes((Join-Path $smOut 'latest.json'))
            $sigBytes=[IO.File]::ReadAllBytes((Join-Path $smOut 'latest.json.sig'))
            $manRaw=[Text.Encoding]::UTF8.GetString($manBytes)
            $manObj=$manRaw | ConvertFrom-Json
            Assert ($key.VerifyData($manBytes,$oid,$sigBytes)) 'Sign-UpdateManifest rollout manifest signature verifies'
            Assert ($manObj.channels.stable.rollout_percent -eq 5 -and $manObj.min_safe_version -ceq '2.4.4') 'Sign-UpdateManifest emits rollout_percent=5 and min_safe_version'
            Assert ($manRaw -match '"revoked"\s*:\s*\[\s*"2\.4\.2"\s*\]') 'single-element revoked serializes as JSON array on current PowerShell host'

            # 2) Deduplication + 100% rollout omits rollout_percent
            & $signScript -Version '2.5.0' -Seq 43 -RolloutPercent 100 -RevokedVersions @('2.4.1','2.4.2','2.4.2') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut | Out-Null
            $manObj2=(Get-Content -LiteralPath (Join-Path $smOut 'latest.json') -Raw -Encoding UTF8) | ConvertFrom-Json
            Assert ($null -eq $manObj2.channels.stable.rollout_percent) 'rollout_percent=100 omits field for backward compatibility'
            Assert (@($manObj2.revoked).Count -eq 2 -and $manObj2.revoked[0] -ceq '2.4.1' -and $manObj2.revoked[1] -ceq '2.4.2') 'Sign-UpdateManifest deduplicates revoked entries'

            # 3) Negative guardrails
            foreach($bad in @(
                { & $signScript -Version '2.5.0' -Seq 44 -RolloutPercent -1 -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut },
                { & $signScript -Version '2.5.0' -Seq 44 -RolloutPercent 101 -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut },
                { & $signScript -Version '2.5.0' -Seq 44 -MinSafeVersion 'bad' -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut },
                { & $signScript -Version '2.5.0' -Seq 44 -RevokedVersions @('2.5.0') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut },
                { & $signScript -Version '2.5.0' -BetaVersion '2.5.1-beta.1' -Seq 44 -RevokedVersions @('2.5.1-beta.1') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $smOut }
            )) {
                $threw=$false;try{& $bad | Out-Null}catch{$threw=$true}
                Assert $threw 'Sign-UpdateManifest rejects invalid rollout/min_safe/self-revoke parameters'
            }
        } finally {
            $key.Dispose()
            if(Test-Path -LiteralPath $keyPath){Remove-Item -LiteralPath $keyPath -Force -ErrorAction SilentlyContinue}
        }
    }
    function Test-ParallelSlotLifecycleAndDrills {
        $sRoot=Join-Path $fixture ('slots-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
        $sTarget=Join-Path $sRoot 'installed slots'
        $sData=Join-Path $sRoot 'data'
        $sStartup=Join-Path $sRoot 'startup'
        $sPrograms=Join-Path $sRoot 'programs'
        New-Item -ItemType Directory -Path $sData,$sStartup,$sPrograms -Force | Out-Null
        $launcherName=Get-DeviceBatteryLauncherName

        # Create clean versioned packages 1.3.6, 1.3.7, 1.3.8, 1.3.9 with identical launcher binary for 1.3.6/1.3.7
        $pkg136=Join-Path $sRoot 'pkg-1.3.6'
        $pkg137=Join-Path $sRoot 'pkg-1.3.7'
        $pkg138=Join-Path $sRoot 'pkg-1.3.8'
        $pkg139=Join-Path $sRoot 'pkg-1.3.9'
        New-Package $pkg136 '1.3.6'
        New-Package $pkg137 '1.3.7'
        Copy-Item -LiteralPath (Join-Path $pkg136 $launcherName) -Destination (Join-Path $pkg137 $launcherName) -Force
        $null=New-DeviceBatteryPackageManifest $pkg137
        New-Package $pkg138 '1.3.8'
        New-Package $pkg139 '1.3.9'

        # Start from flat 1.3.4 install + user note + unins000.exe
        $null=Install-DeviceBattery -SourceRoot $old -InstallDirectory $sTarget -DataDirectory $sData -StartupDirectory $sStartup -ProgramsDirectory $sPrograms
        $userNote=Join-Path $sTarget 'user-note.txt'
        [IO.File]::WriteAllText($userNote,'preserve-me',(New-Object Text.UTF8Encoding($false)))
        [IO.File]::WriteAllText((Join-Path $sTarget 'unins000.exe'),'fake-unins',(New-Object Text.UTF8Encoding($false)))
        $flatExe=Join-Path $sTarget 'outputs\AtkMouseBattery.exe'

        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStart=if(Test-Path Function:\Start-DeviceBatteryUpdatedApp){(Get-Item Function:\Start-DeviceBatteryUpdatedApp).ScriptBlock}else{$null}
        $savedStartProcess=if(Test-Path Function:\Start-Process){(Get-Item Function:\Start-Process).ScriptBlock}else{$null}
        if($savedStartProcess){Remove-Item Function:\Start-Process}
        $script:slotMockPkg=$pkg136
        $prevMode=$env:MYFINDER_FIXTURE_HEALTH_MODE
        $lockedStream=$null
        $lockedBadStream=$null
        function New-SWork([string]$Version) {
            $w=Join-Path $sData ('updates\'+$Version+'\run-'+[Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $w -Force | Out-Null
            return $w
        }
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $script:slotMockPkg}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory,[switch]$UseSlots,[switch]$DeferSlotCommit){
                $null=Install-DeviceBattery -SourceRoot $Package -InstallDirectory $InstallDirectory -DataDirectory $DataDirectory -StartupDirectory $sStartup -ProgramsDirectory $sPrograms -PreserveStartup -UseSlots:$UseSlots -DeferSlotCommit:$DeferSlotCommit
            }
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable,[int]$TimeoutMilliseconds=60000){return $true}

            # 1) Flat 1.3.4 -> parallel slot 1.3.6 migration
            $env:MYFINDER_FIXTURE_HEALTH_MODE='ok'
            $null=Invoke-DeviceBatteryUpdate -Executable $flatExe -DataDirectory $sData -Version '1.3.6' -WorkDirectory (New-SWork '1.3.6') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -UseSlots -HealthTimeoutMilliseconds 15000
            $res136=Get-Content -LiteralPath (Join-Path $sData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $ptr136=Read-DeviceBatteryCurrentPointer $sTarget
            $j136=Read-DeviceBatterySlotJournal $sTarget
            $exe136=Join-Path $sTarget 'app-1.3.6\outputs\AtkMouseBattery.exe'
            $launcherPath=Join-Path $sTarget $launcherName
            Assert ($res136.status -ceq 'success') ('flat->slot migration succeeds: '+$res136.reason)
            Assert ($ptr136.activeSlot -ceq 'app-1.3.6' -and $j136.state -ceq 'committed') 'current.json and slot-journal.json committed on app-1.3.6'
            Assert (Test-DeviceBatteryUpdateInstallation $exe136 $sData) 'slot 1.3.6 qualifies as stable installation'
            $probeInfo=New-Object Diagnostics.ProcessStartInfo
            $probeInfo.FileName=(Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe')
            $probeInfo.Arguments='-NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $project 'scripts\Apply-Update.ps1')+'" -Probe -ExecutablePath "'+$exe136+'" -DataDirectory "'+$sData+'"'
            $probeInfo.UseShellExecute=$false;$probeInfo.CreateNoWindow=$true;$probeInfo.RedirectStandardOutput=$true
            $pp=[Diagnostics.Process]::Start($probeInfo)
            try { $probeOut=$pp.StandardOutput.ReadToEnd(); $null=$pp.WaitForExit(15000); Assert ($pp.ExitCode -eq 0 -and $probeOut -ceq 'stable') 'Apply-Update.ps1 -Probe reports stable for slot layout' } finally { $pp.Dispose() }
            $shell=New-DeviceBatteryShortcutShell
            $linkName=Get-DeviceBatteryShortcutName
            $su=$shell.CreateShortcut((Join-Path $sStartup $linkName))
            $pr=$shell.CreateShortcut((Join-Path $sPrograms $linkName))
            Assert ($su.TargetPath -ieq $launcherPath -and $su.Arguments -ceq '--silent') 'startup shortcut targets stable launcher with --silent'
            Assert ($pr.TargetPath -ieq $launcherPath -and $pr.Arguments -ceq '--show') 'programs shortcut targets stable launcher with --show'
            Assert ((Get-DeviceBatteryStartupState $sStartup $exe136).Status -ceq 'enabled') 'Get-DeviceBatteryStartupState accepts stable launcher --silent shortcut'
            Assert (-not (Test-Path -LiteralPath (Join-Path $sTarget 'engine\server.py'))) 'flat engine files cleaned after slot migration'
            Assert ((Test-Path -LiteralPath $userNote) -and (Test-Path -LiteralPath (Join-Path $sTarget 'unins000.exe'))) 'unknown user file and unins000.exe preserved after slot migration'

            # 2) Locked-file drill: lock old slot file exclusively; upgrade to 1.3.7 still succeeds and keeps identical launcher untouched
            $launcherHashBefore=(Get-DeviceBatteryFileHash $launcherPath).ToLowerInvariant()
            $launcherTimeBefore=(Get-Item -LiteralPath $launcherPath).LastWriteTimeUtc
            $lockedStream=[IO.File]::Open((Join-Path $sTarget 'app-1.3.6\engine\server.py'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            $script:slotMockPkg=$pkg137
            $null=Invoke-DeviceBatteryUpdate -Executable $exe136 -DataDirectory $sData -Version '1.3.7' -WorkDirectory (New-SWork '1.3.7') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 15000
            $res137=Get-Content -LiteralPath (Join-Path $sData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $ptr137=Read-DeviceBatteryCurrentPointer $sTarget
            $exe137=Join-Path $sTarget 'app-1.3.7\outputs\AtkMouseBattery.exe'
            Assert ($res137.status -ceq 'success') ('slot upgrade with locked old slot file succeeds: '+$res137.reason)
            Assert ($ptr137.activeSlot -ceq 'app-1.3.7' -and $ptr137.previousSlot -ceq 'app-1.3.6') 'pointer advances to app-1.3.7 keeping app-1.3.6 as previousSlot'
            Assert (((Get-DeviceBatteryFileHash $launcherPath).ToLowerInvariant() -ceq $launcherHashBefore) -and ((Get-Item -LiteralPath $launcherPath).LastWriteTimeUtc -eq $launcherTimeBefore)) 'byte-identical root launcher is never rewritten'
            $lockedStream.Dispose();$lockedStream=$null

            # 3) Bad-package / crash drill with locked file inside failed new slot: rollback restores 1.3.7 cleanly
            $script:slotMockPkg=$pkg138
            function Start-DeviceBatteryUpdatedApp([string]$Executable,[int]$ObserveMilliseconds=1500,[string]$DataDirectory='',[string]$ExpectedVersion='',[int]$HealthTimeoutMilliseconds=25000){
                $script:lockedBadStream=[IO.File]::Open((Join-Path $sTarget 'app-1.3.8\engine\server.py'),[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
                throw 'simulated crash in slot 1.3.8'
            }
            $null=Invoke-DeviceBatteryUpdate -Executable $exe137 -DataDirectory $sData -Version '1.3.8' -WorkDirectory (New-SWork '1.3.8') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 5000
            if($script:lockedBadStream){$script:lockedBadStream.Dispose();$script:lockedBadStream=$null}
            $res138=Get-Content -LiteralPath (Join-Path $sData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $ptrAfterFail=Read-DeviceBatteryCurrentPointer $sTarget
            $jAfterFail=Read-DeviceBatterySlotJournal $sTarget
            Assert ($res138.status -ceq 'failed' -and $res138.reason -like '*Automatic rollback restored previous stable version 1.3.7*') 'crashing slot 1.3.8 rolls back to 1.3.7 even with locked file'
            Assert ($ptrAfterFail.activeSlot -ceq 'app-1.3.7' -and (Read-DeviceBatteryReceipt $sData).Version -ceq '1.3.7' -and $jAfterFail.state -ceq 'rolled_back') 'slot rollback restores pointer, receipt, and rolled_back journal'
            if(Test-Path -LiteralPath (Join-Path $sTarget 'app-1.3.8')){$null=Remove-DeviceBatteryTreeSafe (Join-Path $sTarget 'app-1.3.8') -BestEffort}
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart

            # 4) Power-loss + replay drill: staging dir + half-written targetSlot + switching journal -> idempotent repair
            $staleStaging=Join-Path $sTarget ('app-1.3.9.staging-'+('a'*32))
            $bad139=Join-Path $sTarget 'app-1.3.9'
            New-Item -ItemType Directory -Path $staleStaging,(Join-Path $bad139 'outputs') -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $staleStaging 'partial.bin'),'half')
            Write-DeviceBatteryCurrentPointer $sTarget '1.3.9' 'app-1.3.9' '1.3.7' 'app-1.3.7'
            Write-DeviceBatterySlotJournal $sTarget ('b'*32) 'switching' '1.3.9' 'app-1.3.9' '1.3.7' 'app-1.3.7' 'slots'
            $rep1=Repair-DeviceBatterySlotJournal $sTarget $sData
            Assert ($rep1.Repaired -and $rep1.Action -ceq 'reverted-to-previous-slot' -and $rep1.ActiveSlot -ceq 'app-1.3.7') 'Repair-DeviceBatterySlotJournal reverts half-written switching slot to 1.3.7'
            Assert ((-not (Test-Path -LiteralPath $staleStaging)) -and (-not (Test-Path -LiteralPath $bad139))) 'repair cleans staging dir and incomplete target slot'
            $rep2=Repair-DeviceBatterySlotJournal $sTarget $sData
            Assert ((-not $rep2.Repaired) -and $rep2.Action -ceq 'none' -and $rep2.ActiveSlot -ceq 'app-1.3.7') 'Repair-DeviceBatterySlotJournal is idempotent on replay'

            # 5) Slot GC drill: upgrade 1.3.7 -> 1.3.9 retains only app-1.3.9 and app-1.3.7, removing app-1.3.6
            $script:slotMockPkg=$pkg139
            $null=Invoke-DeviceBatteryUpdate -Executable $exe137 -DataDirectory $sData -Version '1.3.9' -WorkDirectory (New-SWork '1.3.9') -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -HealthTimeoutMilliseconds 15000
            Assert ((Test-Path -LiteralPath (Join-Path $sTarget 'app-1.3.9')) -and (Test-Path -LiteralPath (Join-Path $sTarget 'app-1.3.7')) -and (-not (Test-Path -LiteralPath (Join-Path $sTarget 'app-1.3.6')))) 'slot GC keeps latest 2 slots and removes app-1.3.6'

            # 6) Slot uninstall preserves unknown user files (wait briefly for the 250ms fixture stub started in step 5 to exit)
            $waitStop=[Diagnostics.Stopwatch]::StartNew()
            while(@(Get-DeviceBatteryOwnedProcesses $sTarget).Count -gt 0 -and $waitStop.ElapsedMilliseconds -lt 5000){Start-Sleep -Milliseconds 50}
            $extraInSlot=Join-Path $sTarget 'app-1.3.9\user-extra.txt'
            [IO.File]::WriteAllText($extraInSlot,'keep-user-slot-file',(New-Object Text.UTF8Encoding($false)))
            $null=Uninstall-DeviceBatteryStartup -SourceRoot $pkg139 -DataDirectory $sData -StartupDirectory $sStartup -ProgramsDirectory $sPrograms -RemoveProgram
            Assert ((-not (Test-Path -LiteralPath (Join-Path $sTarget 'current.json'))) -and (-not (Test-Path -LiteralPath (Join-Path $sTarget 'slot-journal.json'))) -and (-not (Test-Path -LiteralPath $launcherPath))) 'slot uninstall removes pointer, journal, and launcher'
            Assert ((-not (Test-Path -LiteralPath (Join-Path $sTarget 'app-1.3.9\outputs\AtkMouseBattery.exe'))) -and [IO.File]::ReadAllText($extraInSlot) -ceq 'keep-user-slot-file') 'slot uninstall removes verified payload while preserving unknown user files'
        } finally {
            if($lockedStream){$lockedStream.Dispose()}
            if($script:lockedBadStream){$script:lockedBadStream.Dispose();$script:lockedBadStream=$null}
            $env:MYFINDER_FIXTURE_HEALTH_MODE=$prevMode
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart
            if($savedStartProcess){Set-Item Function:\Start-Process $savedStartProcess}
            elseif(Test-Path Function:\Start-Process){Remove-Item Function:\Start-Process}
        }
    }
    function Test-AuthenticodeImportAndVerifyTools {
        $authRoot=Join-Path $fixture ('auth-tools-'+[Guid]::NewGuid().ToString('N').Substring(0,8))
        $stageDir=Join-Path $authRoot 'stage-1.3.6'
        $signedDir=Join-Path $authRoot 'signed-1.3.6'
        $wrongVerDir=Join-Path $authRoot 'signed-9.9.9'
        $relOut=Join-Path $authRoot 'rel-out'
        $unsignedRel=Join-Path $authRoot 'unsigned-rel'
        $scriptsCopy=Join-Path $authRoot 'scripts'
        New-Item -ItemType Directory -Path $authRoot,$unsignedRel,$scriptsCopy -Force | Out-Null
        $launcherName=Get-DeviceBatteryLauncherName
        New-Package $stageDir '1.3.6'
        New-Item -ItemType Directory -Path (Join-Path $stageDir 'plugins\transparent-skin-widget') -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $stageDir 'outputs\AtkMouseBattery.exe') -Destination (Join-Path $stageDir 'outputs\MyFinderBtBridge.exe') -Force
        Copy-Item -LiteralPath (Join-Path $stageDir 'outputs\AtkMouseBattery.exe') -Destination (Join-Path $stageDir 'plugins\transparent-skin-widget\MyFinderSkinWidget.exe') -Force
        $null=New-DeviceBatteryPackageManifest $stageDir

        $verifyScript=Join-Path $project 'scripts\Verify-Authenticode.ps1'
        $importScript=Join-Path $project 'scripts\Import-SignedBinaries.ps1'

        # 1) Unsigned stage must be rejected by Verify-Authenticode.ps1
        $unsignedRejected=$false
        try { $null=& $verifyScript -StageDirectory $stageDir } catch { $unsignedRejected=$true }
        Assert $unsignedRejected 'Verify-Authenticode rejects unsigned stage directory'

        # 2) Sign-Release.ps1 -RequireAuthenticode fails closed on unsigned package without writing .sig or lock
        foreach($name in @('Sign-Release.ps1','Verify-Authenticode.ps1','Update.Common.ps1','Install.Common.ps1','Manifest.Common.ps1')){
            Copy-Item -LiteralPath (Join-Path $project ('scripts\'+$name)) -Destination $scriptsCopy -Force
        }
        $rsaKey=New-Object Security.Cryptography.RSACryptoServiceProvider -ArgumentList 2048
        $rsaKey.PersistKeyInCsp=$false
        $rsaKeyPath=Join-Path $authRoot 'ephemeral-rsa.xml'
        $cert=$null;$pfxPath=Join-Path $authRoot 'ephemeral-cs.pfx'
        try {
            $validation=[IO.File]::ReadAllText((Join-Path $project 'scripts\src\Updates\UpdateValidation.cs'))
            $validation=[regex]::Replace($validation,'internal const string PublicKeyXml = @"[^"]+";',('internal const string PublicKeyXml = @"'+$rsaKey.ToXmlString($false)+'";'))
            $valDir=Join-Path $scriptsCopy 'src\Updates'
            New-Item -ItemType Directory -Path $valDir -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $valDir 'UpdateValidation.cs'),$validation,(New-Object Text.UTF8Encoding($false)))
            [IO.File]::WriteAllText($rsaKeyPath,$rsaKey.ToXmlString($true),(New-Object Text.UTF8Encoding($false)))

            $uUnpacked=Join-Path $unsignedRel 'myfinder-device-battery-v1.3.6'
            Copy-Item -LiteralPath $stageDir -Destination $uUnpacked -Recurse -Force
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $uZip=Join-Path $unsignedRel 'myfinder-device-battery-v1.3.6-windows-x64.zip'
            [IO.Compression.ZipFile]::CreateFromDirectory($uUnpacked,$uZip)
            [IO.File]::WriteAllText((Join-Path $unsignedRel 'SHA256SUMS.txt'),((Get-DeviceBatteryFileHash $uZip).ToLowerInvariant()+'  myfinder-device-battery-v1.3.6-windows-x64.zip'+[Environment]::NewLine),(New-Object Text.UTF8Encoding($false)))
            $reqAuthRejected=$false
            try { & (Join-Path $scriptsCopy 'Sign-Release.ps1') -ReleaseDirectory $unsignedRel -PrivateKeyPath $rsaKeyPath -RequireAuthenticode | Out-Null } catch { $reqAuthRejected=$true }
            Assert ($reqAuthRejected -and -not (Test-Path -LiteralPath (Join-Path $unsignedRel 'SHA256SUMS.txt.sig')) -and -not (Test-Path -LiteralPath (Join-Path $unsignedRel 'release-lock.json'))) 'Sign-Release -RequireAuthenticode fails closed on unsigned binaries'

            # 3) Real signtool.exe ephemeral self-signed test (NEVER installed into Root or TrustedPublisher)
            $toolCmd=Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -First 1
            $signtoolPath=if($toolCmd){$toolCmd.Source}else{$null}
            if(-not $signtoolPath){
                $sdk=Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Windows Kits\10\bin'
                if(Test-Path -LiteralPath $sdk){
                    $found=@(Get-ChildItem -Path (Join-Path $sdk '*\x64\signtool.exe') -ErrorAction SilentlyContinue | Sort-Object FullName -Descending)
                    if($found.Count -gt 0){$signtoolPath=$found[0].FullName}
                }
            }
            if($signtoolPath -and (Get-Command New-SelfSignedCertificate -ErrorAction SilentlyContinue)){
                $pfxPwdPlain='Tmp'+[Guid]::NewGuid().ToString('N')
                $pfxPwd=ConvertTo-SecureString -String $pfxPwdPlain -Force -AsPlainText
                $cert=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=MyFinder Test Only' -CertStoreLocation 'Cert:\CurrentUser\My' -KeyExportPolicy Exportable -NotAfter (Get-Date).AddHours(1) -HashAlgorithm SHA256
                $thumb=$cert.Thumbprint.ToUpperInvariant()
                $null=Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $pfxPwd
                # Immediately delete from CurrentUser\My so only the temporary PFX exists during this test.
                Remove-Item -LiteralPath ('Cert:\CurrentUser\My\'+$thumb) -Force -ErrorAction SilentlyContinue
                $cert=$null

                $fourTargets=@($launcherName,'outputs\AtkMouseBattery.exe','outputs\MyFinderBtBridge.exe','plugins\transparent-skin-widget\MyFinderSkinWidget.exe')
                foreach($rel in $fourTargets){
                    $dst=Join-Path $signedDir $rel
                    New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
                    Copy-Item -LiteralPath (Join-Path $stageDir $rel) -Destination $dst -Force
                    $signOut=& $signtoolPath sign /fd SHA256 /f $pfxPath /p $pfxPwdPlain $dst 2>&1
                    if($LASTEXITCODE -ne 0){throw ('signtool failed for '+$rel+': '+($signOut -join ' '))}
                }
                $untrustedRejected=$false
                try { $null=& $verifyScript -StageDirectory $signedDir } catch { $untrustedRejected=$true }
                Assert $untrustedRejected 'Verify-Authenticode default mode rejects untrusted self-signed chain'

                $okTest=& $verifyScript -StageDirectory $signedDir -AllowUntrustedTestChain -ExpectedThumbprint $thumb
                Assert ($okTest.Verified -eq $true -and $okTest.Count -eq 4) 'Verify-Authenticode test-chain mode accepts matching thumbprint for all 4 EXEs'

                $wrongThumbRejected=$false
                try { $null=& $verifyScript -StageDirectory $signedDir -AllowUntrustedTestChain -ExpectedThumbprint ('0'*40) } catch { $wrongThumbRejected=$true }
                Assert $wrongThumbRejected 'Verify-Authenticode rejects wrong thumbprint'

                $imp=& $importScript -StageDirectory $stageDir -SignedDirectory $signedDir -OutputReleaseDirectory $relOut -AllowUntrustedTestChain -ExpectedThumbprint $thumb
                Assert ($imp.ImportedCount -eq 4 -and (Test-Path -LiteralPath $imp.Zip -PathType Leaf) -and (Test-Path -LiteralPath $imp.BuildLock -PathType Leaf)) 'Import-SignedBinaries imports 4 EXEs, refreshes manifest, and builds ZIP + build-lock.json'
                $null=Assert-StagedRelease -ZipPath $imp.Zip -StageDirectory $stageDir -ChecksumsPath $imp.Checksums -Label 'Imported signed ZIP'
                $null=Read-DeviceBatteryPackageManifest $stageDir

                # Tamper 1 byte inside the signed PE payload (.text region) -> HashMismatch rejected
                $tamperedExe=Join-Path $signedDir 'outputs\AtkMouseBattery.exe'
                $peBytes=[IO.File]::ReadAllBytes($tamperedExe)
                $flipOffset=[Math]::Min(512,$peBytes.Length-1)
                $peBytes[$flipOffset]=$peBytes[$flipOffset] -bxor 0xFF
                [IO.File]::WriteAllBytes($tamperedExe,$peBytes)
                $tamperRejected=$false
                $tamperMsg=''
                try { $null=& $verifyScript -StageDirectory $signedDir -AllowUntrustedTestChain -ExpectedThumbprint $thumb } catch { $tamperMsg=$_.Exception.Message; $tamperRejected=($tamperMsg -match 'HashMismatch') }
                Assert $tamperRejected ('Verify-Authenticode rejects tampered signed binary (HashMismatch): '+$tamperMsg)

                # Version mismatch (9.9.9) rejected by Import-SignedBinaries
                $pkg999=Join-Path $authRoot 'pkg-9.9.9'
                New-Package $pkg999 '9.9.9'
                foreach($rel in $fourTargets){
                    $dst=Join-Path $wrongVerDir $rel
                    New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
                    $src999=if($rel -ceq 'outputs\AtkMouseBattery.exe'){Join-Path $pkg999 'outputs\AtkMouseBattery.exe'}else{Join-Path $stageDir $rel}
                    Copy-Item -LiteralPath $src999 -Destination $dst -Force
                    $null=& $signtoolPath sign /fd SHA256 /f $pfxPath /p $pfxPwdPlain $dst 2>&1
                    if($LASTEXITCODE -ne 0){throw 'signtool failed on 9.9.9 mismatch fixture'}
                }
                $verMismatchRejected=$false
                try { $null=& $importScript -StageDirectory $stageDir -SignedDirectory $wrongVerDir -AllowUntrustedTestChain -ExpectedThumbprint $thumb } catch { $verMismatchRejected=($_.Exception.Message -match 'ProductVersion') }
                Assert $verMismatchRejected 'Import-SignedBinaries rejects mismatched ProductVersion binary'
            } else {
                Write-Output 'SKIP ephemeral signtool sub-checks: signtool.exe or New-SelfSignedCertificate unavailable'
            }
        } finally {
            if($cert){ Remove-Item -LiteralPath ('Cert:\CurrentUser\My\'+$cert.Thumbprint) -Force -ErrorAction SilentlyContinue }
            if(Test-Path -LiteralPath $pfxPath){ Remove-Item -LiteralPath $pfxPath -Force -ErrorAction SilentlyContinue }
            $rsaKey.Dispose()
            if(Test-Path -LiteralPath $rsaKeyPath){ Remove-Item -LiteralPath $rsaKeyPath -Force -ErrorAction SilentlyContinue }
        }
    }
    function Test-TargetDirectoryDowngradeRefused {
        Assert ((Compare-DeviceBatterySemVer '2.4.5' '2.4.6') -eq -1) 'semver 2.4.5 < 2.4.6'
        Assert ((Compare-DeviceBatterySemVer '2.4.6-beta.1' '2.4.6') -eq -1) 'semver 2.4.6-beta.1 < 2.4.6'
        Assert ((Compare-DeviceBatterySemVer '2.4.6' '2.4.6') -eq 0) 'semver 2.4.6 == 2.4.6'
        Assert ((Compare-DeviceBatterySemVer '2.4.7' '2.4.6') -eq 1) 'semver 2.4.7 > 2.4.6'

        $dRoot=Join-Path $fixture ('downgrade-guard-'+[Guid]::NewGuid().ToString('N'))
        $dSource=Join-Path $dRoot 'portable-src'
        $dFlat=Join-Path $dRoot 'flat-target'
        $dSlot=Join-Path $dRoot 'slot-target'
        $dData=Join-Path $dRoot 'data'
        New-Item -ItemType Directory -Path $dFlat,$dData,(Join-Path $dSlot 'app-1.3.6') -Force | Out-Null
        Copy-Item -LiteralPath $old -Destination $dSource -Recurse
        $dExe=Join-Path $dSource 'outputs\AtkMouseBattery.exe'
        $flatMarker=[ordered]@{AppId='myfinder-device-battery';Schema=2;Version='1.3.6';InstallDirectory=$dFlat} | ConvertTo-Json -Compress
        $slotMarker=[ordered]@{AppId='myfinder-device-battery';Schema=2;Version='1.3.6';InstallDirectory=$dSlot} | ConvertTo-Json -Compress
        [IO.File]::WriteAllText((Join-Path $dFlat '.myfinder-device-battery-install.json'),$flatMarker)
        [IO.File]::WriteAllText((Join-Path $dFlat 'release.json'),'{"schema":1,"appId":"myfinder-device-battery","version":"1.3.6"}')
        [IO.File]::WriteAllText((Join-Path $dSlot '.myfinder-device-battery-install.json'),$slotMarker)
        [IO.File]::WriteAllText((Join-Path $dSlot 'current.json'),'{"schema":1,"activeSlot":"app-1.3.6"}')
        [IO.File]::WriteAllText((Join-Path $dSlot 'app-1.3.6\release.json'),'{"schema":1,"appId":"myfinder-device-battery","version":"1.3.6"}')

        $savedConfirm=(Get-Item Function:\Confirm-DeviceBatteryUpdatePackage).ScriptBlock
        $savedInstaller=(Get-Item Function:\Invoke-DeviceBatteryUpdateInstaller).ScriptBlock
        $savedWait=(Get-Item Function:\Wait-DeviceBatteryUpdateParent).ScriptBlock
        $savedStart=(Get-Item Function:\Start-DeviceBatteryUpdatedApp).ScriptBlock
        $script:dgMutated=$false
        try {
            function Confirm-DeviceBatteryUpdatePackage([string]$Executable,[string]$WorkDirectory,[string]$Version){return $old}
            function Invoke-DeviceBatteryUpdateInstaller([string]$Package,[string]$InstallDirectory,[string]$DataDirectory){$script:dgMutated=$true}
            function Wait-DeviceBatteryUpdateParent([int]$ParentId,[string]$ParentStartUtc,[string]$Executable){$script:dgMutated=$true;return $true}
            function Start-DeviceBatteryUpdatedApp([string]$Executable){$script:dgMutated=$true}
            foreach($caseTarget in @(@{Label='flat';Dir=$dFlat},@{Label='slot';Dir=$dSlot})){
                $w=Join-Path $dData ('updates\1.3.4\run-'+[Guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $w -Force | Out-Null
                $null=Invoke-DeviceBatteryUpdate -Executable $dExe -DataDirectory $dData -Version '1.3.4' -WorkDirectory $w -ParentId 999999 -ParentStartUtc '2026-01-01T00:00:00.0000000Z' -PortableInstall -TargetInstallDirectory $caseTarget.Dir
                $res=Get-Content -LiteralPath (Join-Path $dData 'update-result.json') -Raw -Encoding UTF8 | ConvertFrom-Json
                Assert ($res.status -ceq 'failed' -and $res.reason -match 'Target directory downgrade refused') ('refuses downgrade into '+$caseTarget.Label+' 1.3.6 target')
                Assert (-not $script:dgMutated) ('downgrade refusal never stops parent or mutates '+$caseTarget.Label+' target')
                Assert ((Get-DeviceBatteryDirectoryVersion $caseTarget.Dir) -ceq '1.3.6') ($caseTarget.Label+' target remains 1.3.6')
            }
        } finally {
            Set-Item Function:\Confirm-DeviceBatteryUpdatePackage $savedConfirm
            Set-Item Function:\Invoke-DeviceBatteryUpdateInstaller $savedInstaller
            Set-Item Function:\Wait-DeviceBatteryUpdateParent $savedWait
            Set-Item Function:\Start-DeviceBatteryUpdatedApp $savedStart
        }
    }
    $regressionFailures=@()
    foreach($regression in @(
        {Test-ModuleIndependentHashes},
        {Test-ReleaseSizeBudget},
        {Test-PackagedDocsAllowlist},
        {Test-PackageVerificationRouting},
        {Test-IsolatedHelperEnvironment},
        {Test-IsolatedHelperEnvironment -ValidationFailure},
        {Test-RecoveryRestart 'hash'},
        {Test-RecoveryRestart 'manifest'},
        {Test-RecoveryRestart 'receipt'},
        {Test-RecoveryRestart 'manifest' -LaunchFailure},
        {Test-RecoveryRestart 'manifest' -ResultFailure},
        {Test-CustomInstallPathMigration},
        {Test-PortableUpdateInstall},
        {Test-AtomicResultAndRollbackHardening},
        {Test-HealthHandshakeAndAutoRollback},
        {Test-InnoSchema1InPlaceUpdateAndRollback},
        {Test-SignUpdateManifestRolloutAndRevoked},
        {Test-ParallelSlotLifecycleAndDrills},
        {Test-TargetDirectoryDowngradeRefused},
        {Test-AuthenticodeImportAndVerifyTools}
    )) {
        try {& $regression}catch{$regressionFailures+=,$_.Exception.Message;Write-Output $_.Exception.Message}
    }
    if($regressionFailures.Count -gt 0){throw ($regressionFailures -join [Environment]::NewLine)}
    Write-Output ('PASS '+$script:passed+' update installer checks on PowerShell '+$PSVersionTable.PSVersion+'; fake folders only')
}finally {
    if(Test-Path Function:\Copy-Item){Remove-Item Function:\Copy-Item}
}
