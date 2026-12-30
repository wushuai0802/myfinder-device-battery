[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StageDirectory,
    [Parameter(Mandatory = $true)][string]$SignedDirectory,
    [string]$OutputReleaseDirectory = '',
    [string]$ExpectedSubjectContains = '',
    [string]$ExpectedThumbprint = '',
    [switch]$RequireTimestamp,
    [switch]$AllowUntrustedTestChain
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Install.Common.ps1')
. (Join-Path $PSScriptRoot 'Update.Common.ps1')

function Assert-RegularDir([string]$Path, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw ($Label + ' path is empty.') }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd([char]92, [char]47)
    if ($full.StartsWith('\\')) { throw ($Label + ' must be a local directory path (UNC is not supported): ' + $full) }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw ($Label + ' does not exist: ' + $full) }
    Assert-DeviceBatteryNoReparseAncestors $full
    return $full
}

$stageFull = Assert-RegularDir $StageDirectory 'StageDirectory'
$signedFull = Assert-RegularDir $SignedDirectory 'SignedDirectory'
$verifyScript = Join-Path $PSScriptRoot 'Verify-Authenticode.ps1'
if (-not (Test-Path -LiteralPath $verifyScript -PathType Leaf)) {
    throw 'Verify-Authenticode.ps1 is required next to Import-SignedBinaries.ps1.'
}

$release = Read-DeviceBatteryRelease $stageFull
$version = [string]$release.version
$launcherName = Get-DeviceBatteryLauncherName

$targetSpecs = @(
    $launcherName,
    'outputs/AtkMouseBattery.exe',
    'outputs/MyFinderBtBridge.exe',
    'plugins/transparent-skin-widget/MyFinderSkinWidget.exe'
)

$mappings = New-Object 'System.Collections.Generic.List[object]'
$allSignedFiles = @(Get-ChildItem -LiteralPath $signedFull -Recurse -File -Force | Where-Object {
    ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0
})

foreach ($rel in $targetSpecs) {
    $destPath = Resolve-DeviceBatteryPayloadPath $stageFull $rel
    if (-not (Test-Path -LiteralPath $destPath -PathType Leaf)) {
        throw ('Stage directory is missing required self-built binary: ' + $rel)
    }
    $relWin = $rel.Replace('/', '\')
    $directCandidate = Join-Path $signedFull $relWin
    $srcPath = $null
    if (Test-Path -LiteralPath $directCandidate -PathType Leaf) {
        $candItem = Get-Item -LiteralPath $directCandidate -Force
        if (($candItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw ('Signed binary cannot be a reparse point / symlink: ' + $directCandidate)
        }
        $srcPath = $directCandidate
    } else {
        $leafName = [IO.Path]::GetFileName($relWin)
        $matches = @($allSignedFiles | Where-Object { $_.Name -ieq $leafName })
        if ($matches.Count -eq 0) {
            throw ('Signed binary not found in SignedDirectory for ' + $rel)
        }
        if ($matches.Count -gt 1) {
            throw ('Multiple ambiguous signed binaries found in SignedDirectory for ' + $rel)
        }
        $srcPath = $matches[0].FullName
    }
    Assert-DeviceBatteryNoReparseAncestors $srcPath
    $mappings.Add([pscustomobject]@{
        Relative = $rel
        Source = $srcPath
        Destination = $destPath
    })
}

$verifyParams = @{
    FilePaths = @($mappings | ForEach-Object { $_.Source })
}
if (-not [string]::IsNullOrWhiteSpace($ExpectedSubjectContains)) { $verifyParams['ExpectedSubjectContains'] = $ExpectedSubjectContains }
if (-not [string]::IsNullOrWhiteSpace($ExpectedThumbprint)) { $verifyParams['ExpectedThumbprint'] = $ExpectedThumbprint }
if ($RequireTimestamp) { $verifyParams['RequireTimestamp'] = $true }
if ($AllowUntrustedTestChain) { $verifyParams['AllowUntrustedTestChain'] = $true }

$null = & $verifyScript @verifyParams

foreach ($map in $mappings) {
    $pv = [string](Get-Item -LiteralPath $map.Source -Force).VersionInfo.ProductVersion
    if ($map.Relative -ceq 'outputs/AtkMouseBattery.exe') {
        if ([string]::IsNullOrWhiteSpace($pv) -or $pv -cne $version) {
            throw ('Signed AtkMouseBattery.exe ProductVersion (' + $pv + ') does not match release.json (' + $version + ').')
        }
    } elseif (-not [string]::IsNullOrWhiteSpace($pv) -and $pv -cne $version) {
        throw ('Signed binary ' + $map.Relative + ' ProductVersion (' + $pv + ') does not match release.json (' + $version + ').')
    }
}

foreach ($map in $mappings) {
    $tmpPath = $map.Destination + '.' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    try {
        Copy-Item -LiteralPath $map.Source -Destination $tmpPath -Force -ErrorAction Stop
        Move-DeviceBatteryFileAtomic $tmpPath $map.Destination
    } finally {
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue }
    }
}

$manifestPath = Join-Path $stageFull 'package-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw 'Stage package-manifest.json is missing.'
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$byRel = @{}
foreach ($map in $mappings) { $byRel[$map.Relative] = $map.Destination }
$updatedCount = 0
foreach ($entry in @($manifest.files)) {
    $relKey = [string]$entry.path
    if ($byRel.ContainsKey($relKey)) {
        $file = $byRel[$relKey]
        $entry.length = (Get-Item -LiteralPath $file -Force).Length
        $entry.sha256 = (Get-DeviceBatteryFileHash $file).ToLowerInvariant()
        $updatedCount++
    }
}
if ($updatedCount -ne $mappings.Count) {
    throw ('package-manifest.json is missing one or more signed binary entries (updated ' + $updatedCount + ' of ' + $mappings.Count + ').')
}
Write-DeviceBatteryTextAtomic $manifestPath ($manifest | ConvertTo-Json -Depth 8)

$verifiedManifest = Read-DeviceBatteryPackageManifest $stageFull

$stageVerifyParams = @{
    StageDirectory = $stageFull
}
if (-not [string]::IsNullOrWhiteSpace($ExpectedSubjectContains)) { $stageVerifyParams['ExpectedSubjectContains'] = $ExpectedSubjectContains }
if (-not [string]::IsNullOrWhiteSpace($ExpectedThumbprint)) { $stageVerifyParams['ExpectedThumbprint'] = $ExpectedThumbprint }
if ($RequireTimestamp) { $stageVerifyParams['RequireTimestamp'] = $true }
if ($AllowUntrustedTestChain) { $stageVerifyParams['AllowUntrustedTestChain'] = $true }

$postVerify = & $verifyScript @stageVerifyParams

$outZip = $null
$outSums = $null
$outBuildLock = $null
if (-not [string]::IsNullOrWhiteSpace($OutputReleaseDirectory)) {
    $outFull = [IO.Path]::GetFullPath($OutputReleaseDirectory).TrimEnd([char]92, [char]47)
    if ($outFull.StartsWith('\\')) { throw 'OutputReleaseDirectory must be a local directory path.' }
    New-Item -ItemType Directory -Path $outFull -Force | Out-Null
    $zipName = 'myfinder-device-battery-v' + $version + '-windows-x64.zip'
    $outZip = Join-Path $outFull $zipName
    $outSums = Join-Path $outFull 'SHA256SUMS.txt'
    $buildLockPath = Join-Path $outFull 'build-lock.json'
    if (Test-Path -LiteralPath $buildLockPath) {
        throw 'build-lock.json already exists in OutputReleaseDirectory; choose a fresh directory.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $tmpZip = $outZip + '.' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    try {
        $archive = [IO.Compression.ZipFile]::Open($tmpZip, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($item in (Get-ChildItem -LiteralPath $stageFull -Recurse -Force)) {
                $rel = $item.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
                if ($item.PSIsContainer) {
                    if (@(Get-ChildItem -LiteralPath $item.FullName -Force).Count -eq 0) {
                        $null = $archive.CreateEntry($rel + '/', [IO.Compression.CompressionLevel]::Optimal)
                    }
                    continue
                }
                if ($rel -ieq 'package-manifest.json.sig') { continue }
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $item.FullName, $rel, [IO.Compression.CompressionLevel]::Optimal)
            }
        } finally {
            $archive.Dispose()
        }
        if (Test-Path -LiteralPath $outZip) {
            Move-DeviceBatteryFileAtomic $tmpZip $outZip
        } else {
            [IO.File]::Move($tmpZip, $outZip)
        }
    } finally {
        if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue }
    }
    $zipSha = (Get-DeviceBatteryFileHash $outZip).ToLowerInvariant()
    Write-DeviceBatteryTextAtomic $outSums ($zipSha + '  ' + $zipName + [Environment]::NewLine)
    $final = Assert-StagedRelease -ZipPath $outZip -StageDirectory $stageFull -ChecksumsPath $outSums -Label 'Authenticode-signed release ZIP'
    $budget = Get-DeviceBatteryZipBudget
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $buildLock = [ordered]@{
        schema = 1
        kind = 'build-lock'
        appId = $final.AppId
        version = $version
        gitHead = (Get-DeviceBatteryGitHead $repoRoot)
        zip = [ordered]@{
            path = $zipName
            bytes = $final.Bytes
            sha256 = $final.Sha256
        }
        budget = [ordered]@{
            warnBytes = $budget.WarnBytes
            maxBytes = $budget.MaxBytes
        }
        manifestSha256 = $final.ManifestSha256
        fileCount = @($verifiedManifest.files).Count
        timestampUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
    }
    $outBuildLock = Write-DeviceBatteryLockFile $buildLockPath $buildLock
}

return [pscustomobject][ordered]@{
    Version = $version
    ImportedCount = $mappings.Count
    StageDirectory = $stageFull
    Authenticode = $postVerify
    Zip = $outZip
    Checksums = $outSums
    BuildLock = $outBuildLock
}
