[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [Parameter(Mandatory=$true)][string]$PrivateKeyPath,
    [string]$UnpackedDirectory,
    [string]$AuthenticodePfxPath,
    [string]$AuthenticodePfxPasswordEnv,
    [string]$AuthenticodeThumbprint,
    [string]$TimestampUrl='http://timestamp.digicert.com',
    # Writes a separate offline ZIP (online ZIP + embedded package-manifest.json.sig) under
    # <ReleaseDirectory>\offline-signed\. The online ZIP and SHA256SUMS.txt stay byte-identical,
    # because v2.0.x online clients reject any unlisted entry such as an embedded signature.
    # offline-signed ZIP may carry package-manifest.json.sig; online ZIP stays clean.
    [switch]$CreateOfflineSignedZip,
    [string]$InstallerPath,
    [switch]$RequireAuthenticode,
    [string]$ExpectedAuthenticodeSubject='',
    [switch]$RequireAuthenticodeTimestamp
)
$ErrorActionPreference='Stop'
$release=[IO.Path]::GetFullPath($ReleaseDirectory)
$sums=Join-Path $release 'SHA256SUMS.txt'
if(-not (Test-Path -LiteralPath $sums -PathType Leaf) -or (Get-Item -LiteralPath $sums).Length -gt 262144){throw 'Release checksums are missing or too large.'}
if(-not (Test-Path -LiteralPath $PrivateKeyPath -PathType Leaf) -or (Get-Item -LiteralPath $PrivateKeyPath).Length -gt 65536){throw 'A private key XML file is required.'}
$source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\Updates\UpdateValidation.cs'))
$match=[regex]::Match($source,'internal const string PublicKeyXml = @"([^"]+)";')
if(-not $match.Success){throw 'The application public key constant could not be read.'}
# Same decimal budget as Package.ps1 (warn >= 13.5 MB, hard cap 16.0 MB as shown by mirrors and the
# QQ group file list). Update.Common.ps1 holds the shared final gate used for every ZIP below.
$maxZipBytes=16000000
$warnZipBytes=13500000
# Fail closed: the shared gate is required, so no ZIP is ever signed with a weaker check.
$updateCommon=Join-Path $PSScriptRoot 'Update.Common.ps1'
if(-not (Test-Path -LiteralPath $updateCommon -PathType Leaf)){throw 'Update.Common.ps1 (shared release gate) is required next to Sign-Release.ps1.'}
. $updateCommon
if($maxZipBytes -ne (Get-DeviceBatteryZipBudget).MaxBytes -or $warnZipBytes -ne (Get-DeviceBatteryZipBudget).WarnBytes){throw 'Release size budget drifted from Update.Common.ps1.'}
# Final consistency gate for every ZIP this script publishes or rebuilds: identical for the online,
# the Authenticode-rebuilt and the offline-signed ZIP (budget, manifest, SHA-256, stage, checksums).
function Assert-ReleaseFinalZip([string]$ZipPath,[string]$StageDirectory,[string]$ChecksumsPath,[switch]$Offline,[string]$Label){
    return Assert-StagedRelease -ZipPath $ZipPath -StageDirectory $StageDirectory -ChecksumsPath $ChecksumsPath -AllowEmbeddedSignature:$Offline -Label $Label
}
# release-lock.json is immutable: a re-run may only re-sign the identical release (RSA PKCS#1 v1.5
# signatures are deterministic). Anything that would change locked bytes is refused before any write.
$releaseLockPath=Join-Path $release 'release-lock.json'
$existingLock=$null
if(Test-Path -LiteralPath $releaseLockPath){
    try{$existingLock=Get-Content -LiteralPath $releaseLockPath -Raw -Encoding UTF8 | ConvertFrom-Json}catch{throw 'release-lock.json is unreadable; restore it or use a fresh release directory.'}
    if($existingLock.schema -ne 1 -or $existingLock.kind -cne 'release-lock'){throw 'release-lock.json has an unknown schema.'}
    if($AuthenticodePfxPath -or $AuthenticodeThumbprint -or $CreateOfflineSignedZip -or $InstallerPath){
        throw 'This release is already locked (release-lock.json); Authenticode, a new offline ZIP or installer signing needs a fresh release directory.'
    }
}
# Root brand launcher; Manifest.Common.ps1 is the source of truth when it is available.
$launcherName='MyFinder Device Battery.exe'
$manifestCommon=Join-Path $PSScriptRoot 'Manifest.Common.ps1'
if(Test-Path -LiteralPath $manifestCommon -PathType Leaf){
    . $manifestCommon
    $launcherName=Get-DeviceBatteryLauncherName
}

function Write-ReleaseSignature([string]$Destination,[byte[]]$Signature){
    $temporary=$Destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllBytes($temporary,$Signature)
        if(Test-Path -LiteralPath $Destination){[IO.File]::Replace($temporary,$Destination,[NullString]::Value)}else{[IO.File]::Move($temporary,$Destination)}
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
}
function Read-ReleaseZipManifest([string]$ZipPath){
    Add-Type -AssemblyName System.IO.Compression
    $zipInput=$null;$zip=$null;$entryStream=$null;$memory=$null
    try {
        $zipInput=[IO.File]::OpenRead($ZipPath)
        $zip=New-Object IO.Compression.ZipArchive($zipInput,[IO.Compression.ZipArchiveMode]::Read,$true)
        $entries=@($zip.Entries | Where-Object {$_.FullName -ieq 'package-manifest.json'})
        if($entries.Count -ne 1 -or $entries[0].Length -gt 2097152){throw 'The ZIP must contain one root package manifest within the size limit.'}
        $entryStream=$entries[0].Open();$memory=New-Object IO.MemoryStream
        $entryStream.CopyTo($memory);return ,$memory.ToArray()
    }finally{
        if($memory){$memory.Dispose()};if($entryStream){$entryStream.Dispose()};if($zip){$zip.Dispose()};if($zipInput){$zipInput.Dispose()}
    }
}
function Test-ReleaseBytesEqual([byte[]]$Left,[byte[]]$Right){
    if($null -eq $Left -or $null -eq $Right -or $Left.Length -ne $Right.Length){return $false}
    for($i=0;$i -lt $Left.Length;$i++){if($Left[$i] -ne $Right[$i]){return $false}}
    return $true
}
# Mirrors Package.ps1 archive layout. The root package-manifest.json.sig is never part of the online ZIP.
function New-ReleaseZipFromDirectory([string]$Directory,[string]$Destination){
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $root=[IO.Path]::GetFullPath($Directory).TrimEnd([char]92,[char]47)
    $archive=[IO.Compression.ZipFile]::Open($Destination,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach($item in (Get-ChildItem -LiteralPath $root -Recurse -Force)) {
            $relative=$item.FullName.Substring($root.Length+1).Replace('\','/')
            if($item.PSIsContainer) {
                if(@(Get-ChildItem -LiteralPath $item.FullName -Force).Count -eq 0){$null=$archive.CreateEntry($relative+'/',[IO.Compression.CompressionLevel]::Optimal)}
                continue
            }
            if($relative -ieq 'package-manifest.json.sig'){continue}
            $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$item.FullName,$relative,[IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {$archive.Dispose()}
}
function Update-ReleaseChecksumLine([string]$SumsPath,[string]$ZipPath){
    $name=[IO.Path]::GetFileName($ZipPath)
    $hash=(Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $lines=@([IO.File]::ReadAllText($SumsPath).Replace("`r",'').Split("`n") | Where-Object {$_.Length -gt 0})
    $hits=@($lines | Where-Object {$_ -cmatch ('\A[a-fA-F0-9]{64}  '+[regex]::Escape($name)+'\z')})
    if($hits.Count -ne 1){throw 'SHA256SUMS.txt must list the release ZIP exactly once before it can be refreshed.'}
    $updated=@($lines | ForEach-Object {if($_ -cmatch ('\A[a-fA-F0-9]{64}  '+[regex]::Escape($name)+'\z')){$hash+'  '+$name}else{$_}})
    $temporary=$SumsPath+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($temporary,(($updated -join [Environment]::NewLine)+[Environment]::NewLine),(New-Object Text.UTF8Encoding($false)))
        [IO.File]::Replace($temporary,$SumsPath,[NullString]::Value)
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
}
function Write-ReleaseTextAtomic([string]$Destination,[string]$Text){
    $temporary=$Destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($temporary,$Text,(New-Object Text.UTF8Encoding($false)))
        if(Test-Path -LiteralPath $Destination){[IO.File]::Replace($temporary,$Destination,[NullString]::Value)}else{[IO.File]::Move($temporary,$Destination)}
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
}
function Assert-ReleaseInstallerCandidate([string]$Path,[string]$ReleaseDir){
    if([string]::IsNullOrWhiteSpace($Path)){throw 'Installer path is empty.'}
    $full=[IO.Path]::GetFullPath($Path)
    if($full.StartsWith('\\')){throw 'InstallerPath must be a local file path (UNC is not supported).'}
    if(-not (Test-Path -LiteralPath $full -PathType Leaf)){throw ('Installer file does not exist: '+$full)}
    $item=Get-Item -LiteralPath $full -Force
    if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw ('InstallerPath cannot be a symlink or reparse point: '+$full)}
    $root=[IO.Path]::GetPathRoot($full).TrimEnd([char]92,[char]47)
    $cursor=Split-Path -Parent $full
    while(-not [string]::IsNullOrWhiteSpace($cursor)){
        $trimmed=$cursor.TrimEnd([char]92,[char]47)
        if($trimmed -ieq $root){break}
        if(Test-Path -LiteralPath $trimmed){
            $anc=Get-Item -LiteralPath $trimmed -Force
            if(($anc.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw ('InstallerPath ancestor cannot be a symlink or reparse point: '+$trimmed)}
        }
        $parent=Split-Path -Parent $trimmed
        if([string]::IsNullOrWhiteSpace($parent) -or $parent -ieq $trimmed){break}
        $cursor=$parent
    }
    $instDir=[IO.Path]::GetDirectoryName($full).TrimEnd([char]92,[char]47)
    $relNorm=$ReleaseDir.TrimEnd([char]92,[char]47)
    if($instDir -ine $relNorm){throw 'InstallerPath must reside directly inside ReleaseDirectory.'}
    if($item.Length -lt 2 -or $item.Length -gt 104857600){throw ('Installer size out of bounds (2..104857600): '+$item.Length)}
    $magic=New-Object byte[] 2
    $fs=[IO.File]::OpenRead($full)
    try{$read=$fs.Read($magic,0,2)}finally{$fs.Dispose()}
    if($read -ne 2 -or $magic[0] -ne 0x4D -or $magic[1] -ne 0x5A){throw 'Installer file is not a valid Windows PE executable (missing MZ header).'}
    return $full
}
function Update-ReleaseChecksumEntry([string]$SumsPath,[string]$FileName,[string]$Sha256Hex){
    $pattern='\A[a-fA-F0-9]{64}  '+[regex]::Escape($FileName)+'\z'
    $lines=@([IO.File]::ReadAllText($SumsPath).Replace("`r",'').Split("`n") | Where-Object {$_.Length -gt 0})
    $hits=@($lines | Where-Object {$_ -cmatch $pattern})
    if($hits.Count -gt 1){throw ('SHA256SUMS.txt lists '+$FileName+' more than once.')}
    $newLine=$Sha256Hex.ToLowerInvariant()+'  '+$FileName
    $updated=if($hits.Count -eq 1){
        @($lines | ForEach-Object {if($_ -cmatch $pattern){$newLine}else{$_}})
    }else{
        @($lines + @($newLine))
    }
    Write-ReleaseTextAtomic $SumsPath (($updated -join [Environment]::NewLine)+[Environment]::NewLine)
}
function Invoke-ReleaseAuthenticode([string]$Directory,[string]$ReleaseDir,[string]$ExtraInstaller=''){
    if(-not $AuthenticodePfxPath -and -not $AuthenticodeThumbprint){return}
    if($AuthenticodePfxPath -and $AuthenticodeThumbprint){throw 'Specify either a PFX path or a certificate thumbprint.'}
    $existingZips=@(Get-ChildItem -LiteralPath $ReleaseDir -File -Filter '*.zip' -ErrorAction SilentlyContinue)
    $separateUnpacked=$Directory.TrimEnd([char]92,[char]47) -ine $ReleaseDir.TrimEnd([char]92,[char]47)
    $rebuildZip=$null
    if($existingZips.Count -gt 0){
        # Post-ZIP: only safe when the matching unpacked package is available, so the signed EXEs
        # can be re-archived and SHA256SUMS.txt refreshed. Without it the ZIP would diverge.
        if(-not $separateUnpacked -or $existingZips.Count -ne 1 -or -not (Test-Path -LiteralPath (Join-Path $Directory 'package-manifest.json') -PathType Leaf)){
            throw 'Authenticode must run before Package.ps1 builds the release ZIP and SHA256SUMS.txt to avoid archive/unpacked divergence, or receive the matching unpacked package so the ZIP can be rebuilt.'
        }
        $rebuildZip=$existingZips[0].FullName
        $zipManifest=Read-ReleaseZipManifest $rebuildZip
        if(-not (Test-ReleaseBytesEqual $zipManifest ([IO.File]::ReadAllBytes((Join-Path $Directory 'package-manifest.json'))))){throw 'The unpacked package does not match the release ZIP; Authenticode was not applied.'}
    }
    $targetFiles=New-Object 'System.Collections.Generic.List[object]'
    foreach($relative in @($launcherName,'AtkMouseBattery.exe','MyFinderBtBridge.exe','MyFinderSkinWidget.exe','outputs/AtkMouseBattery.exe','outputs/MyFinderBtBridge.exe','outputs/MyFinderSkinWidget.exe','plugins/transparent-skin-widget/MyFinderSkinWidget.exe','outputs/plugins/transparent-skin-widget/MyFinderSkinWidget.exe')){
        $file=Join-Path $Directory $relative
        if(Test-Path -LiteralPath $file -PathType Leaf){$targetFiles.Add(@{Relative=$relative;Full=$file})}
    }
    if($targetFiles.Count -eq 0){throw 'Authenticode was requested, but no executable files were found to sign.'}
    $tool=Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    $toolPath=$null
    if($tool){$toolPath=$tool.Source}
    if(-not $toolPath){
        $sdk=Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Windows Kits/10/bin'
        $tools=@(Get-ChildItem -Path (Join-Path $sdk '*/x64/signtool.exe') -ErrorAction SilentlyContinue | Sort-Object FullName -Descending)
        if($tools.Count -gt 0){$toolPath=$tools[0].FullName}
    }
    if(-not $toolPath){throw 'Windows SDK signtool.exe was not found.'}
    $signArgs=@('sign','/fd','SHA256')
    if($TimestampUrl){$signArgs+=@('/tr',$TimestampUrl,'/td','SHA256')}
    $password=$null
    try {
        if($AuthenticodePfxPath){
            if(-not (Test-Path -LiteralPath $AuthenticodePfxPath -PathType Leaf)){throw 'The Authenticode PFX file is missing.'}
            $signArgs+=@('/f',[IO.Path]::GetFullPath($AuthenticodePfxPath))
            if($AuthenticodePfxPasswordEnv){
                $password=[Environment]::GetEnvironmentVariable($AuthenticodePfxPasswordEnv)
                if($null -eq $password){throw 'The Authenticode password environment variable is missing.'}
                $signArgs+=@('/p',$password)
            }
        }else{$signArgs+=@('/sha1',$AuthenticodeThumbprint)}
        $signedFiles=@{}
        foreach($item in $targetFiles){
            $relative=$item.Relative
            $file=$item.Full
            # Capture tool diagnostics so command-line passwords cannot enter release logs.
            try{$toolOutput=& $toolPath @signArgs $file 2>&1}catch{throw 'Authenticode signing failed.'}
            if($LASTEXITCODE -ne 0){throw 'Authenticode signing failed.'}
            if((Get-AuthenticodeSignature -LiteralPath $file).Status -ne 'Valid'){throw 'Authenticode verification failed.'}
            $signedFiles[$relative]=$file
        }
        if(-not [string]::IsNullOrWhiteSpace($ExtraInstaller)){
            try{$toolOutput=& $toolPath @signArgs $ExtraInstaller 2>&1}catch{throw 'Authenticode signing failed for installer.'}
            if($LASTEXITCODE -ne 0){throw 'Authenticode signing failed for installer.'}
            if((Get-AuthenticodeSignature -LiteralPath $ExtraInstaller).Status -ne 'Valid'){throw 'Authenticode verification failed for installer.'}
        }
        if($signedFiles.Count -eq 0){throw 'Authenticode was requested, but no executable files were found to sign.'}
        if($signedFiles.Count -gt 0 -and (Test-Path -LiteralPath (Join-Path $Directory 'package-manifest.json'))){
            if(-not (Get-Command Get-DeviceBatteryFileHash -ErrorAction SilentlyContinue)){throw 'Manifest.Common.ps1 is required to refresh the package manifest.'}
            # Refresh only signed payload entries; release attachments are not package payload.
            $manifestPath=Join-Path $Directory 'package-manifest.json'
            $manifest=Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8|ConvertFrom-Json
            foreach($entry in $manifest.files){
                if($signedFiles.ContainsKey([string]$entry.path)){
                    $file=$signedFiles[[string]$entry.path]
                    $entry.length=(Get-Item -LiteralPath $file).Length
                    $entry.sha256=(Get-DeviceBatteryFileHash $file).ToLowerInvariant()
                }
            }
            [IO.File]::WriteAllText($manifestPath,($manifest|ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
        }
    }finally{$password=$null;$signArgs=$null;$toolOutput=$null}
    if($rebuildZip){
        $temporaryZip=$rebuildZip+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
        try {
            New-ReleaseZipFromDirectory $Directory $temporaryZip
            $null=Assert-ReleaseFinalZip $temporaryZip $Directory $null -Label 'Re-signed package ZIP'
            [IO.File]::Replace($temporaryZip,$rebuildZip,[NullString]::Value)
        }finally{if(Test-Path -LiteralPath $temporaryZip){Remove-Item -LiteralPath $temporaryZip -Force}}
        Update-ReleaseChecksumLine (Join-Path $ReleaseDir 'SHA256SUMS.txt') $rebuildZip
    }
}
function New-OfflineSignedZip([string]$OnlineZip,[byte[]]$ZipManifestBytes,[byte[]]$Signature,[string]$ReleaseDir){
    Add-Type -AssemblyName System.IO.Compression
    $offlineDir=Join-Path $ReleaseDir 'offline-signed'
    New-Item -ItemType Directory -Path $offlineDir -Force|Out-Null
    $destination=Join-Path $offlineDir ([IO.Path]::GetFileName($OnlineZip))
    $temporary=$destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::Copy($OnlineZip,$temporary,$false)
        $stream=$null;$zip=$null
        try {
            $stream=New-Object IO.FileStream($temporary,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            $zip=New-Object IO.Compression.ZipArchive($stream,[IO.Compression.ZipArchiveMode]::Update,$true)
            if(@($zip.Entries | Where-Object {$_.FullName.Replace('\','/') -ieq 'package-manifest.json.sig'}).Count -ne 0){throw 'The online ZIP already embeds a manifest signature.'}
            $entry=$zip.CreateEntry('package-manifest.json.sig',[IO.Compression.CompressionLevel]::NoCompression)
            $entryStream=$entry.Open();try{$entryStream.Write($Signature,0,$Signature.Length)}finally{$entryStream.Dispose()}
        }finally{if($zip){$zip.Dispose()};if($stream){$stream.Dispose()}}
        if(-not (Test-ReleaseBytesEqual (Read-ReleaseZipManifest $temporary) $ZipManifestBytes)){throw 'Offline ZIP manifest does not match the online ZIP.'}
        # Same final gate as the online ZIP, plus exactly one embedded signature entry.
        $null=Assert-ReleaseFinalZip $temporary $null $null -Offline -Label 'Offline signed ZIP'
        if(Test-Path -LiteralPath $destination){[IO.File]::Replace($temporary,$destination,[NullString]::Value)}else{[IO.File]::Move($temporary,$destination)}
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
    return $destination
}
$private=$null;$public=$null
try {
    $private=New-Object Security.Cryptography.RSACryptoServiceProvider
    $private.PersistKeyInCsp=$false
    try{$private.FromXmlString([IO.File]::ReadAllText($PrivateKeyPath))}catch{throw 'Unable to load the release signing key.'}
    if($private.PublicOnly){throw 'The supplied XML has no private key.'}
    $oid=[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256')
    $public=New-Object Security.Cryptography.RSACryptoServiceProvider
    $public.PersistKeyInCsp=$false;$public.FromXmlString($match.Groups[1].Value)
    # Prove the key matches before any Authenticode or ZIP mutation happens.
    $probe=[Text.Encoding]::UTF8.GetBytes('myfinder-release-key-probe')
    if(-not $public.VerifyData($probe,$oid,$private.SignData($probe,$oid))){throw 'The signing key does not match the application public key; no signature was written.'}
    $unpacked=$null;$manifestBytes=$null
    if($UnpackedDirectory){
        $unpacked=[IO.Path]::GetFullPath($UnpackedDirectory)
        if(-not (Test-Path -LiteralPath (Join-Path $unpacked 'package-manifest.json') -PathType Leaf)){throw 'The unpacked package manifest is missing.'}
    }elseif(Test-Path -LiteralPath (Join-Path $release 'package-manifest.json') -PathType Leaf){$unpacked=$release}
    else {
        $directories=@(Get-ChildItem -LiteralPath $release -Directory -Filter 'myfinder-device-battery-v*' | Where-Object {Test-Path -LiteralPath (Join-Path $_.FullName 'package-manifest.json') -PathType Leaf})
        if($directories.Count -gt 1){throw 'Multiple unpacked packages require an explicit UnpackedDirectory.'}
        if($directories.Count -eq 1){$unpacked=$directories[0].FullName}
    }
    # A release directory holds exactly one online ZIP. Several ZIPs are ambiguous: the final gate,
    # build-lock.json and release-lock.json would describe only one of them, so refuse up front.
    if(@(Get-ChildItem -LiteralPath $release -File -Filter '*.zip').Count -gt 1){
        throw 'Multiple ZIP files in the release directory are ambiguous; keep exactly one release ZIP. No signature was written.'
    }
    $zipsBefore=@(Get-ChildItem -LiteralPath $release -File -Filter '*.zip')
    if($zipsBefore.Count -gt 1){
        throw 'Multiple ZIP files in the release directory are ambiguous; keep exactly one release ZIP. No signature was written.'
    }
    $installerFull=$null
    if(-not [string]::IsNullOrWhiteSpace($InstallerPath)){
        if($zipsBefore.Count -ne 1){throw 'InstallerPath requires exactly one online release ZIP.'}
        $installerFull=Assert-ReleaseInstallerCandidate $InstallerPath $release
        $preCheckFinal=Assert-ReleaseFinalZip $zipsBefore[0].FullName $unpacked $sums -Label 'Online release ZIP'
        $expectedInstName='MyFinderDeviceBattery-Setup-v'+$preCheckFinal.Version+'-x64.exe'
        if([IO.Path]::GetFileName($installerFull) -cne $expectedInstName){
            throw ('Installer filename mismatch (expected '+$expectedInstName+'): '+[IO.Path]::GetFileName($installerFull))
        }
    }
    $authTarget=$release;if($unpacked){$authTarget=$unpacked}
    $authenticodeRebuild=[bool]($AuthenticodePfxPath -or $AuthenticodeThumbprint)
    $extraInstallerArg=if($null -ne $installerFull){$installerFull}else{''}
    Invoke-ReleaseAuthenticode $authTarget $release $extraInstallerArg
    $zips=@(Get-ChildItem -LiteralPath $release -File -Filter '*.zip')
    if($zips.Count -gt 1){throw 'Multiple ZIP files in the release directory are ambiguous; keep exactly one release ZIP. No signature was written.'}
    if($unpacked){$manifestBytes=[IO.File]::ReadAllBytes((Join-Path $unpacked 'package-manifest.json'))}
    elseif($zips.Count -eq 1){$manifestBytes=Read-ReleaseZipManifest $zips[0].FullName}
    $offlineZipManifest=$null
    if($CreateOfflineSignedZip){
        if($zips.Count -ne 1){throw 'CreateOfflineSignedZip requires exactly one online release ZIP.'}
        $offlineZipManifest=Read-ReleaseZipManifest $zips[0].FullName
        if($offlineZipManifest.Length -eq 0 -or $offlineZipManifest.Length -gt 2097152){throw 'The package manifest is empty or too large.'}
    }
    # Online ZIP final gate before any signature is written (same gate as Package.ps1).
    $onlineFinal=$null
    if($zips.Count -eq 1){
        $onlineFinal=Assert-ReleaseFinalZip $zips[0].FullName $unpacked $sums -Label 'Online release ZIP'
    }
    # Package.ps1 pins the ZIP it built in build-lock.json. Unless Authenticode just rebuilt that ZIP
    # here, the ZIP being signed must be exactly the locked build.
    $buildLockPath=Join-Path $release 'build-lock.json'
    if((Test-Path -LiteralPath $buildLockPath) -and -not $authenticodeRebuild){
        if(-not $onlineFinal){throw 'build-lock.json exists but the release directory has no release ZIP; no signature was written.'}
        try{$buildLock=Get-Content -LiteralPath $buildLockPath -Raw -Encoding UTF8 | ConvertFrom-Json}catch{throw 'build-lock.json is unreadable; no signature was written.'}
        if($buildLock.schema -ne 1 -or $buildLock.kind -cne 'build-lock' -or $null -eq $buildLock.zip){throw 'build-lock.json has an unknown schema; no signature was written.'}
        $lockedZipName=[string]$buildLock.zip.path
        if([string]$buildLock.version -cne $onlineFinal.Version -or
            [string]$buildLock.zip.sha256 -cne $onlineFinal.Sha256 -or
            [long]$buildLock.zip.bytes -ne [long]$onlineFinal.Bytes -or
            [string]$buildLock.manifestSha256 -cne $onlineFinal.ManifestSha256 -or
            ($lockedZipName -and $lockedZipName -cne [IO.Path]::GetFileName($onlineFinal.Path))){
            throw 'The release ZIP does not match build-lock.json (version, ZIP SHA-256/bytes or manifest SHA-256); no signature was written.'
        }
    }
    $installerLock=$null
    if($null -ne $installerFull){
        $instName=[IO.Path]::GetFileName($installerFull)
        $instBytes=(Get-Item -LiteralPath $installerFull -Force).Length
        $instSha=(Get-DeviceBatteryFileHash $installerFull).ToLowerInvariant()
        Update-ReleaseChecksumEntry $sums $instName $instSha
        Write-ReleaseTextAtomic ($installerFull+'.sha256') ($instSha+'  '+$instName+[Environment]::NewLine)
        $installerLock=[ordered]@{path=$instName;bytes=[long]$instBytes;sha256=$instSha}
    }
    if($existingLock -and $existingLock.PSObject.Properties['installer'] -and $null -ne $existingLock.installer){
        $lockedInstPath=Join-Path $release ([string]$existingLock.installer.path)
        if(-not (Test-Path -LiteralPath $lockedInstPath -PathType Leaf)){
            throw 'release-lock.json references an installer file that is missing on disk; no signature was written.'
        }
        $actualInstBytes=(Get-Item -LiteralPath $lockedInstPath -Force).Length
        $actualInstSha=(Get-DeviceBatteryFileHash $lockedInstPath).ToLowerInvariant()
        if([long]$existingLock.installer.bytes -ne $actualInstBytes -or [string]$existingLock.installer.sha256 -cne $actualInstSha){
            throw 'On-disk installer differs from release-lock.json; no signature was written.'
        }
    }
    $authenticodeAudit=$null
    $verifyAuthScript=Join-Path $PSScriptRoot 'Verify-Authenticode.ps1'
    if($RequireAuthenticode -or $authenticodeRebuild){
        if(-not (Test-Path -LiteralPath $verifyAuthScript -PathType Leaf)){
            throw 'Verify-Authenticode.ps1 is required next to Sign-Release.ps1 when Authenticode verification is enabled.'
        }
        $authParams=@{}
        if($RequireAuthenticode){
            if(-not $unpacked -and $null -eq $installerFull){
                throw 'RequireAuthenticode requires an unpacked package directory or InstallerPath.'
            }
            if($unpacked){$authParams['StageDirectory']=$unpacked}
            if($null -ne $installerFull){$authParams['InstallerPath']=$installerFull}
        }else{
            $authFiles=New-Object 'System.Collections.Generic.List[string]'
            foreach($rel in @($launcherName,'AtkMouseBattery.exe','MyFinderBtBridge.exe','MyFinderSkinWidget.exe','outputs/AtkMouseBattery.exe','outputs/MyFinderBtBridge.exe','outputs/MyFinderSkinWidget.exe','plugins/transparent-skin-widget/MyFinderSkinWidget.exe','outputs/plugins/transparent-skin-widget/MyFinderSkinWidget.exe')){
                $cand=Join-Path $authTarget ($rel.Replace('/',[IO.Path]::DirectorySeparatorChar))
                if(Test-Path -LiteralPath $cand -PathType Leaf){$authFiles.Add($cand)}
            }
            if($authFiles.Count -gt 0){$authParams['FilePaths']=$authFiles.ToArray()}
            if($null -ne $installerFull){$authParams['InstallerPath']=$installerFull}
        }
        if(-not [string]::IsNullOrWhiteSpace($ExpectedAuthenticodeSubject)){$authParams['ExpectedSubjectContains']=$ExpectedAuthenticodeSubject}
        if($RequireAuthenticodeTimestamp){$authParams['RequireTimestamp']=$true}
        $authResult=& $verifyAuthScript @authParams
        $authenticodeAudit=[ordered]@{
            verified=$true
            files=@($authResult.Files | ForEach-Object {[ordered]@{path=$_.path;status=$_.status;subject=$_.subject;thumbprint=$_.thumbprint;timestamped=$_.timestamped}})
        }
    }elseif((Test-Path -LiteralPath $verifyAuthScript -PathType Leaf) -and ($unpacked -or $null -ne $installerFull)){
        try{
            $probeParams=@{}
            if($unpacked){$probeParams['StageDirectory']=$unpacked}
            if($null -ne $installerFull){$probeParams['InstallerPath']=$installerFull}
            if(-not [string]::IsNullOrWhiteSpace($ExpectedAuthenticodeSubject)){$probeParams['ExpectedSubjectContains']=$ExpectedAuthenticodeSubject}
            if($RequireAuthenticodeTimestamp){$probeParams['RequireTimestamp']=$true}
            $probeResult=& $verifyAuthScript @probeParams
            if($probeResult -and $probeResult.Verified){
                $authenticodeAudit=[ordered]@{
                    verified=$true
                    files=@($probeResult.Files | ForEach-Object {[ordered]@{path=$_.path;status=$_.status;subject=$_.subject;thumbprint=$_.thumbprint;timestamped=$_.timestamped}})
                }
            }
        }catch{
            $authenticodeAudit=$null
        }
    }
    # Read checksums only after Authenticode and optional installer checksum upsert.
    $bytes=[IO.File]::ReadAllBytes($sums)
    $signature=$private.SignData($bytes,$oid)
    if(-not $public.VerifyData($bytes,$oid,$signature)){throw 'The signing key does not match the application public key; no signature was written.'}
    $checksumsSha=(Get-DeviceBatteryFileHash $sums).ToLowerInvariant()
    if($existingLock -and (-not $onlineFinal -or $existingLock.onlineZip.sha256 -cne $onlineFinal.Sha256 -or
        $existingLock.manifestSha256 -cne $onlineFinal.ManifestSha256 -or $existingLock.checksumsSha256 -cne $checksumsSha)){
        throw 'release-lock.json describes a different release; no signature was written. Use a fresh release directory.'
    }
    $checks=New-Object 'System.Collections.Generic.List[object]'
    Write-ReleaseSignature ($sums+'.sig') $signature
    $checks.Add(@{Path=($sums+'.sig');Bytes=$bytes})
    if($null -ne $manifestBytes){
        if($manifestBytes.Length -eq 0 -or $manifestBytes.Length -gt 2097152){throw 'The package manifest is empty or too large.'}
        $manifestSignature=$private.SignData($manifestBytes,$oid)
        $destinations=@((Join-Path $release 'package-manifest.json.sig'))
        if($unpacked -and $unpacked.TrimEnd([char]92,[char]47) -ine $release.TrimEnd([char]92,[char]47)){$destinations+=Join-Path $unpacked 'package-manifest.json.sig'}
        foreach($destination in $destinations){
            Write-ReleaseSignature $destination $manifestSignature
            $checks.Add(@{Path=$destination;Bytes=$manifestBytes})
        }
    }
    $offlineZip=$null
    if($null -ne $offlineZipManifest){
        $offlineSignature=$private.SignData($offlineZipManifest,$oid)
        if(-not $public.VerifyData($offlineZipManifest,$oid,$offlineSignature)){throw 'Persisted release signature verification failed.'}
        $offlineZip=New-OfflineSignedZip $zips[0].FullName $offlineZipManifest $offlineSignature $release
    }
    foreach($check in $checks){
        if(-not $public.VerifyData($check.Bytes,$oid,[IO.File]::ReadAllBytes($check.Path))){throw 'Persisted release signature verification failed.'}
    }
    if($onlineFinal){
        $signatureFiles=New-Object 'System.Collections.Generic.List[object]'
        foreach($check in $checks){
            $location=[IO.Path]::GetFileName($check.Path)
            if($check.Path.StartsWith($release+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){$location=$check.Path.Substring($release.Length+1).Replace([string][char]92,'/')}
            $signatureFiles.Add([ordered]@{path=$location;sha256=(Get-DeviceBatteryFileHash $check.Path).ToLowerInvariant()})
        }
        $offlineLock=$null
        if($offlineZip){
            $offlineFinal=Assert-ReleaseFinalZip $offlineZip $null $null -Offline -Label 'Offline signed ZIP'
            $offlineLock=[ordered]@{path=('offline-signed/'+[IO.Path]::GetFileName($offlineZip));bytes=$offlineFinal.Bytes;sha256=$offlineFinal.Sha256}
        }
        if($existingLock){
            # Identical re-sign: the deterministic signatures must reproduce the locked hashes.
            $locked=@{};foreach($row in @($existingLock.signatureFiles)){$locked[[string]$row.path]=[string]$row.sha256}
            if($locked.Count -ne $signatureFiles.Count -or @($signatureFiles | Where-Object {$locked[$_.path] -cne $_.sha256}).Count -ne 0){
                throw 'Re-signed files differ from release-lock.json; the lock was left unchanged.'
            }
            Write-Output ('Release lock unchanged (identical re-sign): '+$releaseLockPath)
        }else{
            $releaseLock=[ordered]@{
                schema=1;kind='release-lock';appId=$onlineFinal.AppId;version=$onlineFinal.Version
                gitHead=(Get-DeviceBatteryGitHead (Split-Path -Parent $PSScriptRoot))
                onlineZip=[ordered]@{path=[IO.Path]::GetFileName($onlineFinal.Path);bytes=$onlineFinal.Bytes;sha256=$onlineFinal.Sha256}
                offlineSignedZip=$offlineLock
                budget=[ordered]@{warnBytes=$warnZipBytes;maxBytes=$maxZipBytes}
                manifestSha256=$onlineFinal.ManifestSha256;checksumsSha256=$checksumsSha
                signatureFiles=$signatureFiles.ToArray()
                timestampUtc=[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ',[Globalization.CultureInfo]::InvariantCulture)
            }
            if($null -ne $installerLock){$releaseLock['installer']=$installerLock}
            if($null -ne $authenticodeAudit){$releaseLock['authenticode']=$authenticodeAudit}
            $null=Write-DeviceBatteryLockFile $releaseLockPath $releaseLock
            Write-Output ('Release lock written: '+$releaseLockPath)
        }
    }
    Write-Output 'SHA256SUMS.txt.sig and available package-manifest.json.sig files created and verified with the built-in public key.'
    if($null -ne $installerFull){Write-Output ('Signed installer recorded in SHA256SUMS.txt and release-lock.json: '+$installerFull)}
    if($offlineZip){Write-Output ('Offline signed ZIP (embedded package-manifest.json.sig, not for online mirrors): '+$offlineZip)}
}finally{if($private){$private.Dispose()};if($public){$public.Dispose()}}
