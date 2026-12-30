param([string]$OutputDirectory,[string]$BuildDirectory,[switch]$SkipBuild,[string]$Prerelease,[switch]$SkipRuntimeSlim)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
# Shared final release gate (size budget, manifest/SHA-256/stage consistency) and lock writer.
. (Join-Path $PSScriptRoot 'Update.Common.ps1')

function Optimize-DeviceBatteryStagedRuntime([string]$StageRoot) {
    $stagedRuntimePath=Join-Path $StageRoot 'engine\runtime'
    if(-not (Test-Path -LiteralPath $stagedRuntimePath -PathType Container)){throw 'Staged Python runtime directory is missing.'}
    $stagedRuntime=(Get-Item -LiteralPath $stagedRuntimePath -Force).FullName.TrimEnd([char]92)
    # Prune CPython extensions and stdlib packages unused by the packaged engine/hid_inventory runtime.
    # Repository engine\runtime stays intact for CI unittest/mock runs; pruning happens only on the release stage.
    # Keep _wmi.pyd (fast platform metadata in hid_inventory) and compression/_common (needed by stdlib gzip).
    $removeBinaries=@(
        'libcrypto-3.dll','libssl-3.dll','_ssl.pyd','_hashlib.pyd',
        'sqlite3.dll','_sqlite3.pyd',
        '_zstd.pyd','_lzma.pyd','_bz2.pyd',
        'pyexpat.pyd','_elementtree.pyd',
        '_decimal.pyd','libtommath.dll',
        '_remote_debugging.pyd',
        '_multiprocessing.pyd','_asyncio.pyd','_overlapped.pyd',
        'winsound.pyd','_zoneinfo.pyd','_uuid.pyd',
        'python.cat','pythonw.exe'
    )
    $removedBinaryCount=0
    foreach($name in $removeBinaries) {
        $candidate=Join-Path $stagedRuntime $name
        if(Test-Path -LiteralPath $candidate -PathType Leaf){
            Remove-Item -LiteralPath $candidate -Force -ErrorAction Stop
            $removedBinaryCount++
        }
    }
    if($removedBinaryCount -le 0){throw 'Runtime binary slimming matched zero files; check upstream CPython layout.'}

    $pyZips=@(Get-ChildItem -LiteralPath $stagedRuntime -Filter 'python3*.zip' -File -Force)
    if($pyZips.Count -ne 1){throw ('Expected exactly one staged CPython stdlib zip, found: '+$pyZips.Count)}
    $pyZipPath=$pyZips[0].FullName
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $pruneStdlibPrefixes=@(
        'unittest/','email/','http/','xml/','xmlrpc/','pydoc_data/',
        'asyncio/','multiprocessing/','sqlite3/','urllib/','curses/',
        'dbm/','ensurepip/','idlelib/','lib2to3/','tkinter/',
        'turtledemo/','venv/','wsgiref/','zoneinfo/',
        'compression/zstd/','compression/bz2/','compression/lzma/',
        'html/','_pyrepl/','concurrent/'
    )
    $pruneStdlibExact=@(
        'pdb.pyc','bdb.pyc','pydoc.pyc','_pydecimal.pyc','decimal.pyc',
        'tarfile.pyc','mailbox.pyc','doctest.pyc','_pyio.pyc',
        'imaplib.pyc','poplib.pyc','smtplib.pyc','ftplib.pyc',
        'telnetlib.pyc','nntplib.pyc','pickletools.pyc','optparse.pyc',
        'ssl.pyc','statistics.pyc','profile.pyc',
        'pstats.pyc','cProfile.pyc','cmd.pyc','code.pyc',
        'compileall.pyc','py_compile.pyc','tabnanny.pyc','modulefinder.pyc',
        'symtable.pyc','trace.pyc','timeit.pyc','webbrowser.pyc',
        # Residual developer helpers (never imported at runtime).
        'tomllib/mypy.ini','ctypes/macholib/fetch_macholib','ctypes/macholib/fetch_macholib.bat',
        'ctypes/macholib/README.ctypes'
    )
    $tempZip=$pyZipPath+'.slim.tmp'
    if(Test-Path -LiteralPath $tempZip){Remove-Item -LiteralPath $tempZip -Force -ErrorAction Stop}
    $src=$null;$dst=$null;$zipOk=$false;$prunedEntryCount=0
    try {
        $src=[IO.Compression.ZipFile]::OpenRead($pyZipPath)
        $dst=[IO.Compression.ZipFile]::Open($tempZip,[IO.Compression.ZipArchiveMode]::Create)
        foreach($entry in $src.Entries) {
            $normName=$entry.FullName.Replace('\','/')
            $skip=$normName -in $pruneStdlibExact
            if(-not $skip){
                foreach($prefix in $pruneStdlibPrefixes) {
                    if($normName.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){$skip=$true;break}
                }
            }
            if($skip){$prunedEntryCount++;continue}
            if($normName.EndsWith('/')) {
                $dirEntry=$dst.CreateEntry($normName,[IO.Compression.CompressionLevel]::Optimal)
                try {$dirEntry.LastWriteTime=$entry.LastWriteTime} catch {}
                continue
            }
            $targetEntry=$dst.CreateEntry($normName,[IO.Compression.CompressionLevel]::Optimal)
            try {$targetEntry.LastWriteTime=$entry.LastWriteTime} catch {}
            $inStream=$entry.Open()
            try {
                $outStream=$targetEntry.Open()
                try {$inStream.CopyTo($outStream)} finally {$outStream.Dispose()}
            } finally {$inStream.Dispose()}
        }
        $zipOk=$true
    } finally {
        if($dst){$dst.Dispose()}
        if($src){$src.Dispose()}
        if(-not $zipOk -and (Test-Path -LiteralPath $tempZip)){Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue}
    }
    if($prunedEntryCount -le 0){throw 'Runtime stdlib zip slimming pruned zero entries; check upstream CPython layout.'}
    Move-Item -LiteralPath $tempZip -Destination $pyZipPath -Force -ErrorAction Stop

    $python=Join-Path $stagedRuntime 'python.exe'
    $verifyCode="import hashlib,hid,ctypes,json,unicodedata,queue,shutil,zlib,zipfile,gzip,platform,hid_inventory; assert hashlib.sha256(b'abc').hexdigest()=='ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'; assert platform.system()=='Windows'"
    & $python -I -B -c $verifyCode
    if($LASTEXITCODE -ne 0){throw 'Slimmed portable Python core import, gzip/platform, and built-in SHA-256 check failed.'}
    $strayPycache=@(Get-ChildItem -LiteralPath $stagedRuntime -Directory -Recurse -Force | Where-Object {$_.Name -ieq '__pycache__'})
    if($strayPycache.Count -gt 0){throw 'Unexpected __pycache__ created in staged runtime during slimming verification.'}

    $manifestPath=Join-Path $stagedRuntime 'runtime-manifest.json'
    if(-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)){throw 'Staged runtime-manifest.json is missing; cannot finalize slimmed runtime.'}
    $old=Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifestFull=(Get-Item -LiteralPath $manifestPath -Force).FullName
    $files=@(Get-ChildItem -LiteralPath $stagedRuntime -Recurse -File -Force | Where-Object {$_.FullName -ine $manifestFull} | ForEach-Object {
        [pscustomobject][ordered]@{
            path=$_.FullName.Substring($stagedRuntime.Length+1).Replace('\','/')
            length=$_.Length
            sha256=(Get-DeviceBatteryFileHash $_.FullName).ToLowerInvariant()
        }
    } | Sort-Object path)
    $updated=[ordered]@{}
    foreach($prop in $old.PSObject.Properties) {
        if($prop.Name -ne 'files'){$updated[$prop.Name]=$prop.Value}
    }
    $updated['slimmed']=$true
    $updated['removedBinaries']=$removeBinaries
    $updated['prunedStdlibPrefixes']=$pruneStdlibPrefixes
    $updated['prunedStdlibExact']=$pruneStdlibExact
    $updated['files']=$files
    [IO.File]::WriteAllText($manifestPath,($updated | ConvertTo-Json -Depth 6),(New-Object Text.UTF8Encoding($false)))
}
$release=Read-DeviceBatteryRelease $root
if($Prerelease -and $release.version -cne ($release.version.Split('-')[0]+'-'+$Prerelease)){throw 'Release suffix must match the single release.json version source.'}
if(-not $OutputDirectory){$OutputDirectory=Join-Path $root 'outputs\releases'}
if(-not $BuildDirectory){$BuildDirectory=Join-Path $root 'tmp\package-build'}
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory);$BuildDirectory=[IO.Path]::GetFullPath($BuildDirectory)
if(-not $SkipBuild){& (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $BuildDirectory}
$exe=Join-Path $BuildDirectory 'AtkMouseBattery.exe'
$buildInfoPath=Join-Path $BuildDirectory 'build-info.json'
if(-not (Test-Path -LiteralPath $buildInfoPath -PathType Leaf)){throw 'Build with Build.ps1 and use its complete validated build directory.'}
$info=Get-Content -LiteralPath $buildInfoPath -Raw -Encoding UTF8 | ConvertFrom-Json
if($info.schema -ne 2 -or $info.version -cne $release.version -or
    $info.releaseSha256 -ine (Get-FileHash -LiteralPath (Join-Path $root 'release.json') -Algorithm SHA256).Hash) {throw 'Build metadata does not match this release.'}
if(@($info.sources | Where-Object {$_.path -ceq 'assets/app-icon.ico'}).Count -ne 1){throw 'Build metadata does not include the application icon. Build again before packaging.'}
if(@($info.files | Where-Object {$_.path -ceq 'MyFinderBtBridge.exe'}).Count -ne 1 -or
   @($info.sources | Where-Object {$_.path -ceq 'scripts/bt-bridge/MyFinderBtBridge.cs'}).Count -ne 1){throw 'Build metadata is missing the Bluetooth bridge. Build again before packaging.'}
foreach($entry in @($info.files)) {
    $file=Resolve-DeviceBatteryPayloadPath $BuildDirectory $entry.path
    if(-not (Test-Path -LiteralPath $file -PathType Leaf) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $entry.sha256){throw 'Built binaries changed after validation.'}
}
foreach($entry in @($info.sources)) {
    $file=Resolve-DeviceBatteryPayloadPath $root $entry.path
    if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $entry.sha256){throw 'Source changed after the validated build. Build again before packaging.'}
}
if((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $release.version){throw 'Binary informational version does not match release.json.'}
$name='myfinder-device-battery-v'+$release.version+'-windows-x64'
$stage=Join-Path $OutputDirectory $name;$zip=Join-Path $OutputDirectory ($name+'.zip')
if((Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $zip)){throw 'Package output already exists; choose a new output directory.'}
# build-lock.json is immutable: one locked build per output directory.
if(Test-Path -LiteralPath (Join-Path $OutputDirectory 'build-lock.json')){throw 'build-lock.json already exists in the output directory; choose a new output directory.'}
$runtime=Join-Path $root 'engine\runtime'
$null=& (Join-Path $PSScriptRoot 'Build-Backend.ps1') -OutputDirectory $runtime
$launcherName=Get-DeviceBatteryLauncherName
$builtLauncher=Join-Path $BuildDirectory $launcherName
if(-not (Test-Path -LiteralPath $builtLauncher -PathType Leaf)){throw ('Root brand launcher is missing from build output: '+$launcherName)}
New-Item -ItemType Directory -Path (Join-Path $stage 'outputs'),(Join-Path $stage 'scripts') -Force|Out-Null
Copy-Item -LiteralPath (Join-Path $BuildDirectory 'AtkMouseBattery.exe') -Destination (Join-Path $stage 'outputs')
Copy-Item -LiteralPath (Join-Path $BuildDirectory 'MyFinderBtBridge.exe') -Destination (Join-Path $stage 'outputs')
Copy-Item -LiteralPath $builtLauncher -Destination (Join-Path $stage $launcherName)
$builtSkinPlugin=Join-Path $BuildDirectory 'plugins\transparent-skin-widget'
if(Test-Path -LiteralPath (Join-Path $builtSkinPlugin 'MyFinderSkinWidget.exe') -PathType Leaf) {
    $stagePlugin=Join-Path $stage 'plugins\transparent-skin-widget'
    $stageSkins=Join-Path $stagePlugin 'skins'
    New-Item -ItemType Directory -Path $stageSkins -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $builtSkinPlugin 'MyFinderSkinWidget.exe') -Destination $stagePlugin
    if(Test-Path -LiteralPath (Join-Path $builtSkinPlugin 'skins') -PathType Container) {
        Copy-Item -Path (Join-Path $builtSkinPlugin 'skins\*') -Destination $stageSkins -Force
    }
    $pluginReadme=Join-Path $root 'plugins\transparent-skin-widget\README.md'
    if(Test-Path -LiteralPath $pluginReadme -PathType Leaf) {
        Copy-Item -LiteralPath $pluginReadme -Destination $stagePlugin
    }
}
foreach($file in @('Install.Common.ps1','Manifest.Common.ps1','Install-Startup.ps1','Uninstall-Startup.ps1','Start.ps1','Apply-Update.ps1','Update.Common.ps1')){Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $stage 'scripts')}
foreach($file in @('README.md','CHANGELOG.md','THIRD_PARTY_NOTICES.md','LICENSE','release.json')){Copy-Item -LiteralPath (Join-Path $root $file) -Destination $stage}
$stageReadme=Join-Path $stage 'README.md'
if(Test-Path -LiteralPath $stageReadme -PathType Leaf){
    $readmeText=[IO.File]::ReadAllText($stageReadme,[Text.Encoding]::UTF8)
    $rawImagesBase='https://raw.githubusercontent.com/wushuai0802/myfinder-device-battery/main/docs/images/'
    $readmeRewritten=$readmeText.Replace('(docs/images/',('('+$rawImagesBase)).Replace('src="docs/images/',('src="'+$rawImagesBase))
    if($readmeRewritten -cne $readmeText){
        [IO.File]::WriteAllText($stageReadme,$readmeRewritten,(New-Object Text.UTF8Encoding($false)))
    }
}
foreach($file in (Get-DeviceBatteryEngineFiles (Join-Path $root 'engine'))) {
    $relative=$file.FullName.Substring($root.Length+1).Replace('\','/')
    $destination=Resolve-DeviceBatteryPayloadPath $stage $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}
Get-ChildItem -LiteralPath $root -Filter '*.bat' -File | Copy-Item -Destination $stage
# Every docs/*.md link in README.md must resolve inside the shipped ZIP (privacy and antivirus included).
foreach($document in @('compatibility.md','verification.md','privacy.md','antivirus.md','antivirus-faq.md','code-signing-policy.md','cherry-mx2-pro.md','lingbao-m1pro.md','zhuaudio-zg4.md','rog-omni-ghelper.md')) {
    if(Test-Path -LiteralPath (Join-Path $root ('docs\'+$document))){
        New-Item -ItemType Directory -Path (Join-Path $stage 'docs') -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $root ('docs\'+$document)) -Destination (Join-Path $stage ('docs\'+$document))
    }
}
# Rewrite relative links in all shipped Markdown files that point to repo files not shipped in the ZIP.
$stagePrefix=[IO.Path]::GetFullPath($stage).TrimEnd([char]92,[char]47)+[IO.Path]::DirectorySeparatorChar
$rootPrefix=[IO.Path]::GetFullPath($root).TrimEnd([char]92,[char]47)+[IO.Path]::DirectorySeparatorChar
$mdLinkRx=[regex]'(?<!`)\]\(([^)\s]+)\)'
$blobBase='https://github.com/wushuai0802/myfinder-device-battery/blob/main/'
$rawBase='https://raw.githubusercontent.com/wushuai0802/myfinder-device-battery/main/'
foreach($mdFile in Get-ChildItem -LiteralPath $stage -Filter '*.md' -Recurse -File){
    $mdText=[IO.File]::ReadAllText($mdFile.FullName,[Text.Encoding]::UTF8)
    $mdDir=$mdFile.DirectoryName
    $rewritten=$mdLinkRx.Replace($mdText,{
        param($m)
        $target=$m.Groups[1].Value
        if($target -match '^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|//|#|<)'){return $m.Value}
        $qIdx=$target.IndexOf('?'); $hIdx=$target.IndexOf('#')
        $split=$target.Length
        if($qIdx -ge 0 -and $qIdx -lt $split){$split=$qIdx}
        if($hIdx -ge 0 -and $hIdx -lt $split){$split=$hIdx}
        $relPath=$target.Substring(0,$split)
        $suffix=$target.Substring($split)
        if([string]::IsNullOrEmpty($relPath)){return $m.Value}
        $decoded=[Uri]::UnescapeDataString($relPath).Replace('/',[IO.Path]::DirectorySeparatorChar)
        try{$candidate=[IO.Path]::GetFullPath([IO.Path]::Combine($mdDir,$decoded))}catch{return $m.Value}
        if(-not $candidate.StartsWith($stagePrefix,[StringComparison]::OrdinalIgnoreCase)){
            return $m.Value
        }
        $relFromStage=$candidate.Substring($stagePrefix.Length)
        if(Test-Path -LiteralPath $candidate){return $m.Value}
        $repoCandidate=[IO.Path]::GetFullPath([IO.Path]::Combine($root,$relFromStage))
        if(-not $repoCandidate.StartsWith($rootPrefix,[StringComparison]::OrdinalIgnoreCase)){return $m.Value}
        if(-not (Test-Path -LiteralPath $repoCandidate)){throw ('Broken relative link in shipped markdown ' + $mdFile.Name + ': ' + $target)}
        $posix=$relFromStage.Replace('\','/')
        $base=if($posix -match '\.(?:png|jpe?g|gif|webp|svg|bmp|ico)$'){$rawBase}else{$blobBase}
        return ']('+$base+$posix+$suffix+')'
    })
    if($rewritten -cne $mdText){
        [IO.File]::WriteAllText($mdFile.FullName,$rewritten,(New-Object Text.UTF8Encoding($false)))
    }
}
# Copy the exact build-verified set once at the install root, shared with the widget.
$uiAssets=@($info.sources | Where-Object {$_.path -cmatch '^assets/ui-v2/(manifest\.json|[^/\\]+\.(png|jpg))$'})
$uiManifest=Get-Content -LiteralPath (Join-Path $root 'assets\ui-v2\manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if(@($uiAssets | Where-Object {$_.path -ceq 'assets/ui-v2/manifest.json'}).Count -ne 1 -or $uiAssets.Count -ne (1 + $uiManifest.totals.fileCount)){
    throw 'Missing UI assets in build metadata. Build again before packaging.'
}
$stageUi=Join-Path $stage 'assets\ui-v2'
New-Item -ItemType Directory -Path $stageUi -Force | Out-Null
foreach($entry in $uiAssets){
    Copy-Item -LiteralPath (Resolve-DeviceBatteryPayloadPath $root $entry.path) -Destination $stageUi
}
$langSource=Join-Path $root 'lang'
if(Test-Path -LiteralPath $langSource -PathType Container){
    $langFiles=@(Get-ChildItem -LiteralPath $langSource -Filter '*.lang' -File)
    if($langFiles.Count -gt 0){
        $stageLang=Join-Path $stage 'lang'
        New-Item -ItemType Directory -Path $stageLang -Force | Out-Null
        foreach($lf in $langFiles){Copy-Item -LiteralPath $lf.FullName -Destination (Join-Path $stageLang $lf.Name)}
    }
}
if(-not $SkipRuntimeSlim){Optimize-DeviceBatteryStagedRuntime $stage}
Write-DeviceBatteryProviderCount $stage
# Hash release.json only after adding the engine-derived count.
$manifest=New-DeviceBatteryPackageManifest $stage
if(@($manifest.files | Where-Object {$_.path -ceq $launcherName}).Count -ne 1){throw ('Root brand launcher is missing from package manifest: '+$launcherName)}
if(@($manifest.files | Where-Object {$_.path -ceq 'outputs/MyFinderBtBridge.exe'}).Count -ne 1){throw 'Bluetooth bridge is missing from package manifest.'}
if(@($manifest.files | Where-Object {$_.path -ceq 'THIRD_PARTY_NOTICES.md'}).Count -ne 1){throw 'THIRD_PARTY_NOTICES.md is missing from package manifest.'}
if(@($manifest.files | Where-Object {$_.path -like 'assets/ui-v2/*'}).Count -ne $uiAssets.Count){throw 'UI asset payload is incomplete.'}
# Package hygiene & size budget gate: keep internal research notes and README screenshots out of user releases.
$forbiddenPayload=@($manifest.files | Where-Object {
    $_.path -like 'engine/research/*' -or $_.path -ceq 'engine/upstream-protocols.md' -or
    $_.path -ceq 'engine/upstream-devices.md' -or
    $_.path -like '*/assets/ui-v2/*' -or $_.path -eq 'assets/ui-v2/BUDGET.md' -or
    $_.path -like 'docs/images/*' -or $_.path -ceq 'build-info.json'
})
if($forbiddenPayload.Count -gt 0){throw ('Package contains excluded internal file(s): '+(($forbiddenPayload | Select-Object -ExpandProperty path) -join ', '))}
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$archive=[IO.Compression.ZipFile]::Open($zip,[IO.Compression.ZipArchiveMode]::Create)
try {
    foreach($item in (Get-ChildItem -LiteralPath $stage -Recurse -Force)) {
        $relative=$item.FullName.Substring($stage.Length+1).Replace('\','/')
        if($item.PSIsContainer) {
            if(@(Get-ChildItem -LiteralPath $item.FullName -Force).Count -eq 0){$null=$archive.CreateEntry($relative+'/',[IO.Compression.CompressionLevel]::Optimal)}
            continue
        }
        $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$item.FullName,$relative,[IO.Compression.CompressionLevel]::Optimal)
    }
} finally {$archive.Dispose()}
$maxZipBytes=16000000   # decimal 16.0 MB hard cap, matching how mirrors and QQ display the size
$warnZipBytes=13500000  # decimal 13.5 MB early warning
if($maxZipBytes -ne (Get-DeviceBatteryZipBudget).MaxBytes -or $warnZipBytes -ne (Get-DeviceBatteryZipBudget).WarnBytes){throw 'Package size budget drifted from Update.Common.ps1.'}
$sum=Join-Path $OutputDirectory 'SHA256SUMS.txt'
[IO.File]::WriteAllText($sum,((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()+'  '+[IO.Path]::GetFileName($zip)+[Environment]::NewLine),(New-Object Text.UTF8Encoding($false)))
# Final gate: budget (warn >= 13.5 MB, fail >= 16.0 MB), manifest == stage, every entry's SHA-256, checksum line.
$final=Assert-StagedRelease -ZipPath $zip -StageDirectory $stage -ChecksumsPath $sum -Label 'Package ZIP'
$zipBytes=$final.Bytes
$buildLock=[ordered]@{
    schema=1;kind='build-lock';appId=$final.AppId;version=$release.version
    gitHead=(Get-DeviceBatteryGitHead $root)
    zip=[ordered]@{path=[IO.Path]::GetFileName($zip);bytes=$final.Bytes;sha256=$final.Sha256}
    budget=[ordered]@{warnBytes=$warnZipBytes;maxBytes=$maxZipBytes}
    manifestSha256=$final.ManifestSha256;fileCount=@($manifest.files).Count
    timestampUtc=[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ',[Globalization.CultureInfo]::InvariantCulture)
}
$buildLockPath=Write-DeviceBatteryLockFile (Join-Path $OutputDirectory 'build-lock.json') $buildLock
[pscustomobject]@{Version=$release.version;Zip=$zip;Bytes=$zipBytes;Checksums=$sum;Stage=$stage;Manifest=(Join-Path $stage 'package-manifest.json');Files=@($manifest.files).Count;BuildLock=$buildLockPath}
