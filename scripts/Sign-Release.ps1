[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [Parameter(Mandatory=$true)][string]$PrivateKeyPath,
    [string]$UnpackedDirectory,
    [string]$AuthenticodePfxPath,
    [string]$AuthenticodePfxPasswordEnv,
    [string]$AuthenticodeThumbprint,
    [string]$TimestampUrl='http://timestamp.digicert.com'
)
$ErrorActionPreference='Stop'
$release=[IO.Path]::GetFullPath($ReleaseDirectory)
$sums=Join-Path $release 'SHA256SUMS.txt'
if(-not (Test-Path -LiteralPath $sums -PathType Leaf) -or (Get-Item -LiteralPath $sums).Length -gt 262144){throw 'Release checksums are missing or too large.'}
if(-not (Test-Path -LiteralPath $PrivateKeyPath -PathType Leaf) -or (Get-Item -LiteralPath $PrivateKeyPath).Length -gt 65536){throw 'A private key XML file is required.'}
$source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\Updates\UpdateValidation.cs'))
$match=[regex]::Match($source,'internal const string PublicKeyXml = @"([^"]+)";')
if(-not $match.Success){throw 'The application public key constant could not be read.'}

function Write-ReleaseSignature([string]$Destination,[byte[]]$Signature){
    $temporary=$Destination+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllBytes($temporary,$Signature)
        if(Test-Path -LiteralPath $Destination){[IO.File]::Replace($temporary,$Destination,[NullString]::Value)}else{[IO.File]::Move($temporary,$Destination)}
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
}
function Invoke-ReleaseAuthenticode([string]$Directory,[string]$ReleaseDir){
    if(-not $AuthenticodePfxPath -and -not $AuthenticodeThumbprint){return}
    if($AuthenticodePfxPath -and $AuthenticodeThumbprint){throw 'Specify either a PFX path or a certificate thumbprint.'}
    $existingZips=@(Get-ChildItem -LiteralPath $ReleaseDir -File -Filter '*.zip' -ErrorAction SilentlyContinue)
    if($existingZips.Count -gt 0){throw 'Authenticode must run before Package.ps1 builds the release ZIP and SHA256SUMS.txt to avoid archive/unpacked divergence.'}
    $targetFiles=New-Object 'System.Collections.Generic.List[object]'
    foreach($relative in @('AtkMouseBattery.exe','MyFinderSkinWidget.exe','outputs/AtkMouseBattery.exe','outputs/MyFinderSkinWidget.exe','plugins/transparent-skin-widget/MyFinderSkinWidget.exe','outputs/plugins/transparent-skin-widget/MyFinderSkinWidget.exe')){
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
        if($signedFiles.Count -eq 0){throw 'Authenticode was requested, but no executable files were found to sign.'}
        if($signedFiles.Count -gt 0 -and (Test-Path -LiteralPath (Join-Path $Directory 'package-manifest.json'))){
            . (Join-Path $PSScriptRoot 'Manifest.Common.ps1')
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
}
$private=$null;$public=$null
try {
    $private=New-Object Security.Cryptography.RSACryptoServiceProvider
    $private.PersistKeyInCsp=$false
    try{$private.FromXmlString([IO.File]::ReadAllText($PrivateKeyPath))}catch{throw 'Unable to load the release signing key.'}
    if($private.PublicOnly){throw 'The supplied XML has no private key.'}
    $bytes=[IO.File]::ReadAllBytes($sums)
    $oid=[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256')
    $signature=$private.SignData($bytes,$oid)
    $public=New-Object Security.Cryptography.RSACryptoServiceProvider
    $public.PersistKeyInCsp=$false;$public.FromXmlString($match.Groups[1].Value)
    if(-not $public.VerifyData($bytes,$oid,$signature)){throw 'The signing key does not match the application public key; no signature was written.'}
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
    $authTarget=$release;if($unpacked){$authTarget=$unpacked}
    Invoke-ReleaseAuthenticode $authTarget $release
    if($unpacked){$manifestBytes=[IO.File]::ReadAllBytes((Join-Path $unpacked 'package-manifest.json'))}
    else {
        $zips=@(Get-ChildItem -LiteralPath $release -File -Filter '*.zip')
        if($zips.Count -eq 1){
            Add-Type -AssemblyName System.IO.Compression
            $zipInput=$null;$zip=$null;$entryStream=$null;$memory=$null
            try {
                $zipInput=[IO.File]::OpenRead($zips[0].FullName)
                $zip=New-Object IO.Compression.ZipArchive($zipInput,[IO.Compression.ZipArchiveMode]::Read,$true)
                $entries=@($zip.Entries | Where-Object {$_.FullName -ieq 'package-manifest.json'})
                if($entries.Count -ne 1 -or $entries[0].Length -gt 2097152){throw 'The ZIP must contain one root package manifest within the size limit.'}
                $entryStream=$entries[0].Open();$memory=New-Object IO.MemoryStream
                $entryStream.CopyTo($memory);$manifestBytes=$memory.ToArray()
            }finally{
                if($memory){$memory.Dispose()};if($entryStream){$entryStream.Dispose()};if($zip){$zip.Dispose()};if($zipInput){$zipInput.Dispose()}
            }
        }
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
    foreach($check in $checks){
        if(-not $public.VerifyData($check.Bytes,$oid,[IO.File]::ReadAllBytes($check.Path))){throw 'Persisted release signature verification failed.'}
    }
    Write-Output 'SHA256SUMS.txt.sig and available package-manifest.json.sig files created and verified with the built-in public key.'
}finally{if($private){$private.Dispose()};if($public){$public.Dispose()}}
