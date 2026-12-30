[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$LockPath,
    [string]$StageDirectory,
    [string]$OutputDirectory,
    [string]$OutputBaseFilename,
    [string]$IssPath,
    [string]$IsccPath,
    [switch]$ValidateOnly
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Manifest.Common.ps1')

function Assert-RegularLocalPath([string]$Path, [string]$Label, [switch]$ExpectContainer) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw ($Label + ' path is empty.')
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.StartsWith('\\')) {
        throw ($Label + ' must be a local path (UNC is not supported): ' + $full)
    }
    if (-not (Test-Path -LiteralPath $full)) {
        throw ($Label + ' does not exist: ' + $full)
    }
    $item = Get-Item -LiteralPath $full -Force
    if ($ExpectContainer) {
        if (-not $item.PSIsContainer) { throw ($Label + ' must be a directory: ' + $full) }
    } else {
        if ($item.PSIsContainer) { throw ($Label + ' must be a file: ' + $full) }
    }
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw ($Label + ' cannot be a reparse point / symlink: ' + $full)
    }
    $root = [IO.Path]::GetPathRoot($full).TrimEnd([char]92, [char]47)
    $cursor = Split-Path -Parent $full
    while (-not [string]::IsNullOrWhiteSpace($cursor)) {
        $trimmed = $cursor.TrimEnd([char]92, [char]47)
        if ($trimmed -ieq $root) { break }
        if (Test-Path -LiteralPath $trimmed) {
            $ancestorItem = Get-Item -LiteralPath $trimmed -Force
            if (($ancestorItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw ($Label + ' ancestor cannot be a reparse point / symlink: ' + $trimmed)
            }
        }
        $parent = Split-Path -Parent $trimmed
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -ieq $trimmed) { break }
        $cursor = $parent
    }
    return $full
}

function Find-InnoSetupCompiler([string]$ExplicitPath) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        $resolved = Assert-RegularLocalPath $ExplicitPath 'ISCC.exe'
        return $resolved
    }
    $cmd = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd -and -not [string]::IsNullOrWhiteSpace($cmd.Source) -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
        return [IO.Path]::GetFullPath($cmd.Source)
    }
    $candidates = @()
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    $pf = [Environment]::GetEnvironmentVariable('ProgramFiles')
    $localApp = [Environment]::GetFolderPath('LocalApplicationData')
    if (-not [string]::IsNullOrWhiteSpace($pf86)) { $candidates += (Join-Path $pf86 'Inno Setup 6\ISCC.exe') }
    if (-not [string]::IsNullOrWhiteSpace($pf)) { $candidates += (Join-Path $pf 'Inno Setup 6\ISCC.exe') }
    if (-not [string]::IsNullOrWhiteSpace($localApp)) { $candidates += (Join-Path $localApp 'Programs\Inno Setup 6\ISCC.exe') }
    foreach ($drive in @([IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq [IO.DriveType]::Fixed -and $_.IsReady })) {
        $candidates += (Join-Path $drive.RootDirectory.FullName 'Program Files (x86)\Inno Setup 6\ISCC.exe')
        $candidates += (Join-Path $drive.RootDirectory.FullName 'Program Files\Inno Setup 6\ISCC.exe')
    }
    foreach ($regPath in @(
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1'
    )) {
        try {
            if (Test-Path -LiteralPath $regPath) {
                $installLoc = [string](Get-ItemProperty -LiteralPath $regPath -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
                if (-not [string]::IsNullOrWhiteSpace($installLoc)) {
                    $candidates += (Join-Path $installLoc 'ISCC.exe')
                }
            }
        } catch {}
    }
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            return [IO.Path]::GetFullPath($cand)
        }
    }
    return $null
}

function Test-IssMacroExpansion([string]$IssText, [hashtable]$Defines) {
    $requiredDefines = @('AppVersion', 'StageDir', 'OutputDir', 'OutputBaseFilename', 'AppIconPath')
    foreach ($name in $requiredDefines) {
        if ($IssText -notmatch ('(?m)^#ifndef\s+' + [regex]::Escape($name) + '\s*$')) {
            throw ('ISS script is missing required #ifndef macro declaration: ' + $name)
        }
    }
    if ($IssText -notmatch '(?m)^PrivilegesRequired=lowest\s*$') {
        throw 'ISS script must specify PrivilegesRequired=lowest.'
    }
    if ($IssText -match '(?m)^PrivilegesRequired\s*=\s*(?:admin|poweruser)\b' -or $IssText -match '(?m)^PrivilegesRequiredOverridesAllowed\s*=') {
        throw 'ISS script must not request elevation or allow privilege override.'
    }
    if ($IssText -notmatch '(?m)^DefaultDirName=\{localappdata\}\\Programs\\MyFinderDeviceBattery\s*$') {
        throw 'ISS script DefaultDirName must match {localappdata}\Programs\MyFinderDeviceBattery.'
    }
    $expanded = [regex]::Replace($IssText, '\{#([A-Za-z_][A-Za-z0-9_]*)\}', {
        param($match)
        $key = $match.Groups[1].Value
        if (-not $Defines.ContainsKey($key)) {
            throw ('ISS script references undefined macro: {#' + $key + '}')
        }
        return [string]$Defines[$key]
    })
    if ($expanded -match '\{#[^}]+\}') {
        throw 'ISS script contains unresolved macro expression after expansion.'
    }
}

$lockFull = Assert-RegularLocalPath $LockPath 'Lock file'
if ((Get-Item -LiteralPath $lockFull -Force).Length -gt 2097152) {
    throw 'Lock file exceeds the 2 MB size limit.'
}
$lock = Get-Content -LiteralPath $lockFull -Raw -Encoding UTF8 | ConvertFrom-Json
if ($null -eq $lock -or $lock.schema -ne 1) {
    throw 'Lock file schema must be 1.'
}
$lockKind = [string]$lock.kind
if ($lockKind -notin @('build-lock', 'release-lock')) {
    throw ('Unsupported lock kind (expected build-lock or release-lock): ' + $lockKind)
}
$lockAppId = [string]$lock.appId
if ($lockAppId -cne $script:DeviceBatteryAppId) {
    throw ('Invalid appId in lock file (expected ' + $script:DeviceBatteryAppId + '): ' + $lockAppId)
}
$version = [string]$lock.version
if ($version -cnotmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw ('Invalid version in lock file: ' + $version)
}
$expectedManifestSha = [string]$lock.manifestSha256
if ($expectedManifestSha -cnotmatch '^[a-fA-F0-9]{64}$') {
    throw 'Lock file manifestSha256 must be a 64-character hex string.'
}

if ([string]::IsNullOrWhiteSpace($StageDirectory)) {
    $lockDir = Split-Path -Parent $lockFull
    $StageDirectory = Join-Path $lockDir ('myfinder-device-battery-v' + $version + '-windows-x64')
}
$stageFull = Assert-RegularLocalPath $StageDirectory 'Stage directory' -ExpectContainer

$manifestPath = Assert-RegularLocalPath (Join-Path $stageFull 'package-manifest.json') 'package-manifest.json'
if ((Get-Item -LiteralPath $manifestPath -Force).Length -gt 2097152) {
    throw 'package-manifest.json exceeds the 2 MB size limit.'
}
$actualManifestSha = (Get-DeviceBatteryFileHash $manifestPath).ToLowerInvariant()
if ($actualManifestSha -ine $expectedManifestSha) {
    throw ('package-manifest.json SHA-256 mismatch against lock file (expected ' + $expectedManifestSha.ToLowerInvariant() + ', got ' + $actualManifestSha + ').')
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($null -eq $manifest -or $manifest.schema -ne 1) {
    throw 'package-manifest.json schema must be 1.'
}
if ([string]$manifest.appId -cne $script:DeviceBatteryAppId) {
    throw ('package-manifest.json appId mismatch (expected ' + $script:DeviceBatteryAppId + '): ' + [string]$manifest.appId)
}
if ([string]$manifest.version -cne $version) {
    throw ('package-manifest.json version (' + [string]$manifest.version + ') does not match lock version (' + $version + ').')
}
$manifestFiles = @($manifest.files)
if ($manifestFiles.Count -eq 0 -or $manifestFiles.Count -gt 5000) {
    throw ('package-manifest.json file count out of range: ' + $manifestFiles.Count)
}

$releasePath = Assert-RegularLocalPath (Join-Path $stageFull 'release.json') 'Stage release.json'
$stageRelease = Get-Content -LiteralPath $releasePath -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]$stageRelease.appId -cne $script:DeviceBatteryAppId -or [string]$stageRelease.version -cne $version) {
    throw 'Stage release.json appId/version does not match lock metadata.'
}

$seen = @{}
foreach ($entry in $manifestFiles) {
    $rel = [string]$entry.path
    $entryPath = Resolve-DeviceBatteryPayloadPath $stageFull $rel
    if ($seen.ContainsKey($rel) -or $rel -in @('package-manifest.json', 'package-manifest.json.sig', '.myfinder-device-battery-install.json')) {
        throw ('Invalid or duplicate entry in package-manifest.json: ' + $rel)
    }
    if ([string]$entry.sha256 -notmatch '^[a-fA-F0-9]{64}$' -or $entry.length -isnot [ValueType] -or [long]$entry.length -lt 0) {
        throw ('Invalid length or sha256 entry in package-manifest.json: ' + $rel)
    }
    $seen[$rel] = $true
    if (-not (Test-Path -LiteralPath $entryPath -PathType Leaf)) {
        throw ('Stage file missing: ' + $rel)
    }
    if ((Get-Item -LiteralPath $entryPath -Force).Length -ne [long]$entry.length) {
        throw ('Stage file length mismatch: ' + $rel)
    }
    if ((Get-DeviceBatteryFileHash $entryPath) -ine [string]$entry.sha256) {
        throw ('Stage file SHA-256 mismatch: ' + $rel)
    }
}

$launcherName = Get-DeviceBatteryLauncherName
$requiredPayload = @(
    'outputs/AtkMouseBattery.exe',
    $launcherName,
    'engine/server.py',
    'engine/runtime/python.exe',
    'plugins/transparent-skin-widget/MyFinderSkinWidget.exe',
    'assets/ui-v2/manifest.json',
    'lang/zh-CN.lang',
    'lang/en-US.lang',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md',
    'release.json'
)
foreach ($req in $requiredPayload) {
    if (-not $seen.ContainsKey($req)) {
        throw ('Required payload missing from package-manifest.json: ' + $req)
    }
}
$skinsDir = Assert-RegularLocalPath (Join-Path $stageFull 'plugins\transparent-skin-widget\skins') 'Stage skins directory' -ExpectContainer
$skinFiles = @(Get-ChildItem -LiteralPath $skinsDir -Filter '*.json' -File)
if ($skinFiles.Count -eq 0) {
    throw 'Stage plugins/transparent-skin-widget/skins must contain at least one skin JSON file.'
}

$mainExePath = Join-Path $stageFull 'outputs\AtkMouseBattery.exe'
$productVersion = [string](Get-Item -LiteralPath $mainExePath -Force).VersionInfo.ProductVersion
if (-not [string]::IsNullOrEmpty($productVersion) -and $productVersion -cne $version) {
    throw ('AtkMouseBattery.exe ProductVersion (' + $productVersion + ') does not match lock version (' + $version + ').')
}
if (-not $ValidateOnly -and [string]::IsNullOrEmpty($productVersion)) {
    throw 'AtkMouseBattery.exe has no ProductVersion metadata; refusing to compile installer.'
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $projectRoot 'outputs\installer'
}
$outputFull = [IO.Path]::GetFullPath($OutputDirectory)
if ($outputFull.StartsWith('\\')) {
    throw 'OutputDirectory must be a local path.'
}

if ([string]::IsNullOrWhiteSpace($OutputBaseFilename)) {
    $OutputBaseFilename = 'MyFinderDeviceBattery-Setup-v' + $version + '-x64'
}
if ($OutputBaseFilename -cnotmatch '^[A-Za-z0-9._-]+$' -or $OutputBaseFilename.Contains('..')) {
    throw ('Unsafe OutputBaseFilename: ' + $OutputBaseFilename)
}

if ([string]::IsNullOrWhiteSpace($IssPath)) {
    $IssPath = Join-Path $projectRoot 'installer\MyFinderDeviceBattery.iss'
}
$issFull = Assert-RegularLocalPath $IssPath 'ISS script'
$iconFull = Assert-RegularLocalPath (Join-Path $projectRoot 'assets\app-icon.ico') 'Application icon'

$defines = [ordered]@{
    AppVersion = $version
    StageDir = $stageFull
    OutputDir = $outputFull
    OutputBaseFilename = $OutputBaseFilename
    AppIconPath = $iconFull
}
$issText = [IO.File]::ReadAllText($issFull, [Text.Encoding]::UTF8)
Test-IssMacroExpansion $issText $defines

$resolvedIscc = Find-InnoSetupCompiler $IsccPath
$plannedPath = Join-Path $outputFull ($OutputBaseFilename + '.exe')

if ($ValidateOnly) {
    return [pscustomobject][ordered]@{
        Mode = 'ValidateOnly'
        Valid = $true
        AppId = $lockAppId
        Version = $version
        LockKind = $lockKind
        StageDirectory = $stageFull
        OutputDirectory = $outputFull
        OutputBaseFilename = $OutputBaseFilename
        PlannedInstallerPath = $plannedPath
        FileCount = $manifestFiles.Count
        SkinCount = $skinFiles.Count
        ManifestSha256 = $actualManifestSha
        IsccFound = ($null -ne $resolvedIscc)
        IsccPath = $resolvedIscc
        Defines = [pscustomobject]$defines
    }
}

if ($null -eq $resolvedIscc) {
    throw 'Inno Setup 6 compiler (ISCC.exe) was not found. Install Inno Setup 6 or run with -ValidateOnly.'
}

New-Item -ItemType Directory -Path $outputFull -Force | Out-Null
$isccArgs = @('/Qp')
foreach ($entry in $defines.GetEnumerator()) {
    $isccArgs += ('/D' + $entry.Key + '=' + $entry.Value)
}
$isccArgs += $issFull

& $resolvedIscc @isccArgs
if ($LASTEXITCODE -ne 0) {
    throw ('ISCC.exe compilation failed with exit code ' + $LASTEXITCODE)
}
if (-not (Test-Path -LiteralPath $plannedPath -PathType Leaf)) {
    throw ('Expected installer output was not created: ' + $plannedPath)
}

$installerHash = (Get-DeviceBatteryFileHash $plannedPath).ToLowerInvariant()
$installerBytes = (Get-Item -LiteralPath $plannedPath -Force).Length
$shaFile = $plannedPath + '.sha256'
[IO.File]::WriteAllText($shaFile, ($installerHash + '  ' + [IO.Path]::GetFileName($plannedPath) + [Environment]::NewLine), (New-Object Text.UTF8Encoding($false)))

return [pscustomobject][ordered]@{
    Mode = 'Build'
    Valid = $true
    AppId = $lockAppId
    Version = $version
    LockKind = $lockKind
    InstallerPath = $plannedPath
    Bytes = $installerBytes
    Sha256 = $installerHash
    Sha256File = $shaFile
    ManifestSha256 = $actualManifestSha
    FileCount = $manifestFiles.Count
    IsccPath = $resolvedIscc
}
