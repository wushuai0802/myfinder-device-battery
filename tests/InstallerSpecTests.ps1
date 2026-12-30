$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$issPath = Join-Path $root 'installer\MyFinderDeviceBattery.iss'
$builderPath = Join-Path $root 'scripts\Build-Installer.ps1'
. (Join-Path $root 'scripts\Manifest.Common.ps1')

$script:passed = 0
function Assert([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw ('FAIL ' + $Name) }
    $script:passed++
}

function Assert-Rejected([scriptblock]$Action, [string]$ExpectedPattern, [string]$Name) {
    $threw = $false
    $message = ''
    try {
        & $Action | Out-Null
    } catch {
        $threw = $true
        $message = $_.Exception.Message
    }
    Assert $threw ($Name + ' (expected failure)')
    if (-not [string]::IsNullOrEmpty($ExpectedPattern)) {
        Assert ($message -match $ExpectedPattern) ($Name + ' (unexpected error: ' + $message + ')')
    }
}

function New-FakeStage([string]$StageDir, [string]$Version = '2.3.0', [string]$AppId = 'myfinder-device-battery') {
    New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
    $files = @(
        'MyFinder Device Battery.exe',
        'outputs/AtkMouseBattery.exe',
        'engine/server.py',
        'engine/runtime/python.exe',
        'plugins/transparent-skin-widget/MyFinderSkinWidget.exe',
        'plugins/transparent-skin-widget/skins/bento-glass.json',
        'assets/ui-v2/manifest.json',
        'lang/zh-CN.lang',
        'lang/en-US.lang',
        'scripts/Install-Startup.ps1',
        'LICENSE',
        'THIRD_PARTY_NOTICES.md'
    )
    foreach ($rel in $files) {
        $dest = Join-Path $StageDir ($rel.Replace('/', '\'))
        New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force | Out-Null
        [IO.File]::WriteAllText($dest, ('fixture:' + $rel), (New-Object Text.UTF8Encoding($false)))
    }
    $releaseObj = [ordered]@{
        schema = 1
        appId = $AppId
        version = $Version
        assemblyVersion = '2.3.0.0'
        configSchema = 1
        engineSchema = 2
    }
    [IO.File]::WriteAllText((Join-Path $StageDir 'release.json'), ($releaseObj | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))

    $entries = New-Object 'System.Collections.Generic.List[object]'
    foreach ($item in (Get-ChildItem -LiteralPath $StageDir -Recurse -File | Sort-Object FullName)) {
        $rel = $item.FullName.Substring($StageDir.Length + 1).Replace('\', '/')
        $entries.Add([pscustomobject][ordered]@{
            path = $rel
            length = $item.Length
            sha256 = (Get-DeviceBatteryFileHash $item.FullName).ToLowerInvariant()
        })
    }
    $manifest = [ordered]@{
        schema = 1
        appId = $AppId
        version = $Version
        configSchema = 1
        engineSchema = 2
        files = $entries.ToArray()
    }
    $manifestPath = Join-Path $StageDir 'package-manifest.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    return (Get-DeviceBatteryFileHash $manifestPath).ToLowerInvariant()
}

function Write-FakeLock([string]$Path, [string]$Kind, [string]$Version, [string]$AppId, [string]$ManifestSha256) {
    $lock = [ordered]@{
        schema = 1
        kind = $Kind
        appId = $AppId
        version = $Version
        manifestSha256 = $ManifestSha256
    }
    [IO.File]::WriteAllText($Path, ($lock | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
}

# Part 1: Static contract checks on installer/MyFinderDeviceBattery.iss
Assert (Test-Path -LiteralPath $issPath -PathType Leaf) 'ISS script exists'
Assert (Test-Path -LiteralPath $builderPath -PathType Leaf) 'Build-Installer.ps1 exists'
$iss = [IO.File]::ReadAllText($issPath, [Text.Encoding]::UTF8)

Assert ($iss -match '(?m)^PrivilegesRequired=lowest\s*$') 'ISS specifies PrivilegesRequired=lowest'
Assert ($iss -notmatch '(?m)^PrivilegesRequired\s*=\s*(?:admin|poweruser)\b') 'ISS does not require admin elevation'
Assert ($iss -notmatch '(?m)^PrivilegesRequiredOverridesAllowed\s*=') 'ISS does not allow privilege overrides'
Assert ($iss -match '(?m)^DefaultDirName=\{localappdata\}\\Programs\\MyFinderDeviceBattery\s*$') 'ISS default dir matches Install-Startup.ps1 contract'
Assert ($iss -match '(?m)^#ifndef\s+AppVersion\s*$' -and $iss -match '(?m)^#ifndef\s+StageDir\s*$' -and $iss -match '(?m)^#ifndef\s+OutputDir\s*$' -and $iss -match '(?m)^#ifndef\s+OutputBaseFilename\s*$') 'ISS exposes version/stage/output macros'
Assert ($iss -match 'chinesesimplified' -and $iss -match 'english') 'ISS supports Simplified Chinese and English languages'
Assert ($iss -match "'--exit'" -and $iss -notmatch '(?i)taskkill\s+/f') 'ISS requests graceful --exit without force-kill'
Assert ($iss -match 'StartupApproved\\StartupFolder' -and $iss -match 'FirstByte\s*=\s*3' -and $iss -match 'FirstByte\s*=\s*7') 'ISS honors Windows StartupApproved disabled state'
Assert ($iss -match 'install-receipt\.json' -and $iss -match 'install\.json' -and $iss -match '\.myfinder-device-battery-install\.json') 'ISS writes compatible portable/installer receipts'
Assert ($iss -match 'GetSHA256OfFile' -and $iss -match '"Schema": 2' -and $iss -match 'package-manifest\.json') 'ISS builds Schema 2 ownership receipt from package-manifest.json with SHA-256'
Assert ($iss -match 'UTF8Decode\s*\(\s*ManifestBytes\s*\)' -and $iss -notmatch 'String\s*\(\s*ManifestBytes\s*\)') 'ISS decodes package-manifest.json as UTF-8 instead of ANSI'
Assert ($iss -match 'UTF8Encode\s*\(\s*InstallJson\s*\)' -and $iss -match 'UTF8Encode\s*\(\s*ReceiptJson\s*\)') 'ISS writes install receipts as UTF-8 without ANSI transcoding'
Assert ($iss -match 'UTF8Decode\s*\(\s*CompatContent\s*\)') 'ISS decodes compat install.json as UTF-8 during uninstall'
Assert ($iss -notmatch '(?im)^\[UninstallDelete\]') 'ISS avoids [UninstallDelete] so user data is never wiped automatically'
$builderText = [IO.File]::ReadAllText($builderPath, [Text.Encoding]::UTF8)
Assert ($builderText -match 'Inno Setup 6_is1') 'Build-Installer.ps1 probes Inno Setup 6 registry keys'
Assert ($builderText -match 'DriveType\s*-eq\s*\[IO\.DriveType\]::Fixed' -and $builderText -notmatch '(?i)D:\\Program Files') 'Build-Installer.ps1 probes fixed drives without hardcoding D:'
# R-03 Authenticode / SignPath static contract checks
foreach ($rel in @(
    'scripts\Verify-Authenticode.ps1',
    'scripts\Import-SignedBinaries.ps1',
    'docs\code-signing-policy.md',
    '.github\workflows\signpath-release.yml'
)) {
    $full = Join-Path $root $rel
    Assert (Test-Path -LiteralPath $full -PathType Leaf) ('R-03 file exists: ' + $rel)
    $content = [IO.File]::ReadAllText($full, [Text.Encoding]::UTF8)
    Assert ($content -notmatch '(?i)D:\\AIWorkspace|E:\\AIArchive|C:\\Users\\') ('R-03 file has no hardcoded local paths: ' + $rel)
    Assert ($content -notmatch '(?i)BEGIN [A-Z0-9 ]*PRIVATE KEY|ghp_[A-Za-z0-9]{10,}|github_pat_') ('R-03 file has no hardcoded secrets: ' + $rel)
}
$spWorkflow = [IO.File]::ReadAllText((Join-Path $root '.github\workflows\signpath-release.yml'), [Text.Encoding]::UTF8)
Assert ($spWorkflow -match '(?m)^  workflow_dispatch:\s*$' -and $spWorkflow -notmatch '(?m)^  (?:push|pull_request|release):') 'signpath-release.yml runs only via workflow_dispatch'
Assert ($spWorkflow -match 'runs-on:\s*windows-latest' -and $spWorkflow -notmatch 'self-hosted') 'signpath-release.yml uses GitHub-hosted windows-latest runner only'
Assert ($spWorkflow -notmatch '(?i)gh\s+release\s+upload|action-gh-release') 'signpath-release.yml never uploads binary assets to GitHub Releases'
$usesLines = @([regex]::Matches($spWorkflow, '(?m)^\s*(?:-\s*)?uses:\s*([^\s#]+)'))
Assert ($usesLines.Count -ge 6) 'signpath-release.yml declares expected GitHub Actions'
foreach ($m in $usesLines) {
    Assert ($m.Groups[1].Value -match '@[0-9a-f]{40}$') ('signpath-release.yml pins action to 40-hex commit SHA: ' + $m.Groups[1].Value)
}
Assert ($iss -match 'MB_DEFBUTTON2' -and $iss -match 'IDNO') 'ISS uninstall data cleanup defaults safely to No'
Assert ($iss -match '\{localappdata\}\\MyFinderDeviceBattery') 'ISS preserves/references standard user data directory'

# No hardcoded personal paths or credentials
Assert ($iss -notmatch '(?i)[A-Z]:\\Users\\') 'ISS contains no hardcoded user profile path'
Assert ($iss -notmatch '(?i)D:\\AIWorkspace|E:\\AIArchive|C:\\Users\\') 'ISS contains no hardcoded local workspace paths'
Assert ($iss -notmatch '(?i)BEGIN [A-Z0-9 ]*PRIVATE KEY|ghp_[A-Za-z0-9]{10,}|github_pat_|password\s*=|signtool[^\r\n]*/p\b') 'ISS contains no hardcoded credentials or private keys'

# Required payload directories & files
foreach ($token in @(
    'MyFinder Device Battery.exe',
    'outputs\*',
    'engine\*',
    'plugins\transparent-skin-widget\*',
    'assets\ui-v2\*',
    'lang\*',
    'scripts\*',
    'package-manifest.json',
    'release.json',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md'
)) {
    Assert ($iss.Contains($token)) ('ISS includes required payload: ' + $token)
}

# Part 2: Build-Installer.ps1 -ValidateOnly happy & negative paths in isolated TEMP
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('myfinder-installer-spec-' + [Guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

    $validStage = Join-Path $tempRoot 'stage-valid'
    $manifestSha = New-FakeStage -StageDir $validStage -Version '2.3.0' -AppId 'myfinder-device-battery'
    $buildLock = Join-Path $tempRoot 'build-lock.json'
    $releaseLock = Join-Path $tempRoot 'release-lock.json'
    $outDir = Join-Path $tempRoot 'out'
    Write-FakeLock -Path $buildLock -Kind 'build-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 $manifestSha
    Write-FakeLock -Path $releaseLock -Kind 'release-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 $manifestSha

    $planBuild = & $builderPath -LockPath $buildLock -StageDirectory $validStage -OutputDirectory $outDir -ValidateOnly
    Assert ($planBuild.Valid -eq $true -and $planBuild.Mode -eq 'ValidateOnly' -and $planBuild.LockKind -eq 'build-lock') 'ValidateOnly accepts valid build-lock.json'
    Assert ($planBuild.AppId -ceq 'myfinder-device-battery' -and $planBuild.Version -ceq '2.3.0') 'ValidateOnly reports expected appId and version'
    Assert ($planBuild.PlannedInstallerPath.EndsWith('MyFinderDeviceBattery-Setup-v2.3.0-x64.exe')) 'ValidateOnly computes standard installer filename'
    Assert ($planBuild.ManifestSha256 -ceq $manifestSha -and $planBuild.SkinCount -ge 1) 'ValidateOnly verifies manifest hash and skin count'
    Assert (-not (Test-Path -LiteralPath $outDir)) 'ValidateOnly does not mutate or create OutputDirectory'

    $planRelease = & $builderPath -LockPath $releaseLock -StageDirectory $validStage -OutputDirectory $outDir -ValidateOnly
    Assert ($planRelease.Valid -eq $true -and $planRelease.LockKind -eq 'release-lock') 'ValidateOnly accepts valid release-lock.json'

    # Wrong appId in lock
    $badAppLock = Join-Path $tempRoot 'bad-appid-lock.json'
    Write-FakeLock -Path $badAppLock -Kind 'build-lock' -Version '2.3.0' -AppId 'evil-app' -ManifestSha256 $manifestSha
    Assert-Rejected { & $builderPath -LockPath $badAppLock -StageDirectory $validStage -OutputDirectory $outDir -ValidateOnly } 'appId' 'Rejects mismatched appId in lock file'

    # Version mismatch between lock and manifest
    $badVerLock = Join-Path $tempRoot 'bad-ver-lock.json'
    Write-FakeLock -Path $badVerLock -Kind 'build-lock' -Version '2.4.0' -AppId 'myfinder-device-battery' -ManifestSha256 $manifestSha
    Assert-Rejected { & $builderPath -LockPath $badVerLock -StageDirectory $validStage -OutputDirectory $outDir -ValidateOnly } 'version' 'Rejects version mismatch between lock and manifest'

    # Tampered manifestSha256 in lock
    $badShaLock = Join-Path $tempRoot 'bad-sha-lock.json'
    Write-FakeLock -Path $badShaLock -Kind 'build-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 ('0' * 64)
    Assert-Rejected { & $builderPath -LockPath $badShaLock -StageDirectory $validStage -OutputDirectory $outDir -ValidateOnly } 'SHA-256 mismatch' 'Rejects tampered manifestSha256 in lock'

    # Tampered payload file in stage
    $tamperedStage = Join-Path $tempRoot 'stage-tampered'
    $tamperedManifestSha = New-FakeStage -StageDir $tamperedStage -Version '2.3.0' -AppId 'myfinder-device-battery'
    $tamperedLock = Join-Path $tempRoot 'tampered-lock.json'
    Write-FakeLock -Path $tamperedLock -Kind 'build-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 $tamperedManifestSha
    [IO.File]::AppendAllText((Join-Path $tamperedStage 'engine\server.py'), '# tampered')
    Assert-Rejected { & $builderPath -LockPath $tamperedLock -StageDirectory $tamperedStage -OutputDirectory $outDir -ValidateOnly } 'length mismatch|SHA-256 mismatch' 'Rejects tampered stage file bytes'

    # Missing package-manifest.json
    $noManifestStage = Join-Path $tempRoot 'stage-no-manifest'
    $null = New-FakeStage -StageDir $noManifestStage -Version '2.3.0' -AppId 'myfinder-device-battery'
    Remove-Item -LiteralPath (Join-Path $noManifestStage 'package-manifest.json') -Force
    Assert-Rejected { & $builderPath -LockPath $buildLock -StageDirectory $noManifestStage -OutputDirectory $outDir -ValidateOnly } 'package-manifest\.json' 'Rejects stage missing package-manifest.json'

    # Directory traversal entry inside package-manifest.json
    $traversalStage = Join-Path $tempRoot 'stage-traversal'
    $null = New-FakeStage -StageDir $traversalStage -Version '2.3.0' -AppId 'myfinder-device-battery'
    $travManifestPath = Join-Path $traversalStage 'package-manifest.json'
    $travObj = Get-Content -LiteralPath $travManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $travObj.files = @($travObj.files) + @([pscustomobject][ordered]@{ path = '../escape.txt'; length = 4; sha256 = ('a' * 64) })
    [IO.File]::WriteAllText($travManifestPath, ($travObj | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    $travSha = (Get-DeviceBatteryFileHash $travManifestPath).ToLowerInvariant()
    $travLock = Join-Path $tempRoot 'traversal-lock.json'
    Write-FakeLock -Path $travLock -Kind 'build-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 $travSha
    Assert-Rejected { & $builderPath -LockPath $travLock -StageDirectory $traversalStage -OutputDirectory $outDir -ValidateOnly } 'Unsafe package-relative path' 'Rejects directory traversal entry in manifest'

    # Unsafe OutputBaseFilename
    Assert-Rejected { & $builderPath -LockPath $buildLock -StageDirectory $validStage -OutputDirectory $outDir -OutputBaseFilename '..\evil' -ValidateOnly } 'Unsafe OutputBaseFilename' 'Rejects unsafe OutputBaseFilename'

    # Missing required skins directory
    $noSkinsStage = Join-Path $tempRoot 'stage-no-skins'
    $noSkinsSha = New-FakeStage -StageDir $noSkinsStage -Version '2.3.0' -AppId 'myfinder-device-battery'
    Remove-Item -LiteralPath (Join-Path $noSkinsStage 'plugins\transparent-skin-widget\skins\bento-glass.json') -Force
    $nsManifestPath = Join-Path $noSkinsStage 'package-manifest.json'
    $nsObj = Get-Content -LiteralPath $nsManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $nsObj.files = @($nsObj.files | Where-Object { $_.path -ne 'plugins/transparent-skin-widget/skins/bento-glass.json' })
    [IO.File]::WriteAllText($nsManifestPath, ($nsObj | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    $nsSha = (Get-DeviceBatteryFileHash $nsManifestPath).ToLowerInvariant()
    $nsLock = Join-Path $tempRoot 'noskins-lock.json'
    Write-FakeLock -Path $nsLock -Kind 'build-lock' -Version '2.3.0' -AppId 'myfinder-device-battery' -ManifestSha256 $nsSha
    Assert-Rejected { & $builderPath -LockPath $nsLock -StageDirectory $noSkinsStage -OutputDirectory $outDir -ValidateOnly } 'skin JSON' 'Rejects stage missing required skin JSON'
} finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
Assert (-not (Test-Path -LiteralPath $tempRoot)) 'Temporary test directory cleaned up completely'
Write-Host ('PASS InstallerSpecTests: ' + $script:passed + ' checks passed')
