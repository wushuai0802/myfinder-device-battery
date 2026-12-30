[CmdletBinding()]
param(
    [string]$StageDirectory = '',
    [string]$InstallerPath = '',
    [string[]]$FilePaths = @(),
    [string]$ExpectedSubjectContains = '',
    [string]$ExpectedThumbprint = '',
    [switch]$RequireTimestamp,
    [switch]$AllowUntrustedTestChain,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'

function Assert-RegularFileNoLinks([string]$Path, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw ($Label + ' path is empty.')
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.StartsWith('\\')) {
        throw ($Label + ' must be a local file path (UNC is not supported): ' + $full)
    }
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        throw ($Label + ' does not exist: ' + $full)
    }
    $item = Get-Item -LiteralPath $full -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw ($Label + ' cannot be a reparse point / symlink: ' + $full)
    }
    $root = [IO.Path]::GetPathRoot($full).TrimEnd([char]92, [char]47)
    $cursor = Split-Path -Parent $full
    while (-not [string]::IsNullOrWhiteSpace($cursor)) {
        $trimmed = $cursor.TrimEnd([char]92, [char]47)
        if ($trimmed -ieq $root) { break }
        if (Test-Path -LiteralPath $trimmed) {
            $anc = Get-Item -LiteralPath $trimmed -Force
            if (($anc.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw ($Label + ' ancestor cannot be a reparse point / symlink: ' + $trimmed)
            }
        }
        $parent = Split-Path -Parent $trimmed
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -ieq $trimmed) { break }
        $cursor = $parent
    }
    return $full
}

function Assert-RegularDirectoryNoLinks([string]$Path, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw ($Label + ' path is empty.')
    }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd([char]92, [char]47)
    if ($full.StartsWith('\\')) {
        throw ($Label + ' must be a local directory path (UNC is not supported): ' + $full)
    }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) {
        throw ($Label + ' does not exist: ' + $full)
    }
    $item = Get-Item -LiteralPath $full -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw ($Label + ' cannot be a reparse point / symlink: ' + $full)
    }
    $root = [IO.Path]::GetPathRoot($full).TrimEnd([char]92, [char]47)
    $cursor = Split-Path -Parent $full
    while (-not [string]::IsNullOrWhiteSpace($cursor)) {
        $trimmed = $cursor.TrimEnd([char]92, [char]47)
        if ($trimmed -ieq $root) { break }
        if (Test-Path -LiteralPath $trimmed) {
            $anc = Get-Item -LiteralPath $trimmed -Force
            if (($anc.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw ($Label + ' ancestor cannot be a reparse point / symlink: ' + $trimmed)
            }
        }
        $parent = Split-Path -Parent $trimmed
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -ieq $trimmed) { break }
        $cursor = $parent
    }
    return $full
}

if ([string]::IsNullOrWhiteSpace($StageDirectory) -and [string]::IsNullOrWhiteSpace($InstallerPath) -and @($FilePaths).Count -eq 0) {
    throw 'Specify at least one of -StageDirectory, -InstallerPath, or -FilePaths.'
}

$expectedThumbNormalized = ''
if (-not [string]::IsNullOrWhiteSpace($ExpectedThumbprint)) {
    $expectedThumbNormalized = ($ExpectedThumbprint -replace '[\s:-]', '').ToUpperInvariant()
    if ($expectedThumbNormalized -cnotmatch '\A[0-9A-F]{40}\z') {
        throw 'ExpectedThumbprint must be a 40-character hexadecimal SHA-1 thumbprint.'
    }
}
if ($AllowUntrustedTestChain -and [string]::IsNullOrEmpty($expectedThumbNormalized)) {
    throw 'AllowUntrustedTestChain requires an explicit 40-hex -ExpectedThumbprint.'
}

$launcherName = 'MyFinder Device Battery.exe'
$manifestCommon = Join-Path $PSScriptRoot 'Manifest.Common.ps1'
if (Test-Path -LiteralPath $manifestCommon -PathType Leaf) {
    . $manifestCommon
    $launcherName = Get-DeviceBatteryLauncherName
}

$targets = New-Object 'System.Collections.Generic.List[object]'
$seenPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

if (-not [string]::IsNullOrWhiteSpace($StageDirectory)) {
    $stageFull = Assert-RegularDirectoryNoLinks $StageDirectory 'StageDirectory'
    $stageTargets = @(
        $launcherName,
        'outputs/AtkMouseBattery.exe',
        'outputs/MyFinderBtBridge.exe',
        'plugins/transparent-skin-widget/MyFinderSkinWidget.exe'
    )
    foreach ($rel in $stageTargets) {
        $cand = Assert-RegularFileNoLinks (Join-Path $stageFull ($rel.Replace('/', '\'))) ('Stage binary ' + $rel)
        if ($seenPaths.Add($cand)) {
            $targets.Add([pscustomobject]@{ Label = $rel; Path = $cand })
        }
    }
}

if (-not [string]::IsNullOrWhiteSpace($InstallerPath)) {
    $instFull = Assert-RegularFileNoLinks $InstallerPath 'InstallerPath'
    if ($seenPaths.Add($instFull)) {
        $targets.Add([pscustomobject]@{ Label = [IO.Path]::GetFileName($instFull); Path = $instFull })
    }
}

foreach ($fp in @($FilePaths)) {
    if ([string]::IsNullOrWhiteSpace($fp)) { continue }
    $fullFp = Assert-RegularFileNoLinks $fp 'FilePath'
    if ($seenPaths.Add($fullFp)) {
        $targets.Add([pscustomobject]@{ Label = [IO.Path]::GetFileName($fullFp); Path = $fullFp })
    }
}

if ($targets.Count -eq 0) {
    throw 'No target executable files found for Authenticode verification.'
}

$results = New-Object 'System.Collections.Generic.List[object]'
foreach ($target in $targets) {
    $sig = Get-AuthenticodeSignature -LiteralPath $target.Path
    if ($null -eq $sig) {
        throw ('Authenticode signature could not be read: ' + $target.Label)
    }
    $statusText = [string]$sig.Status
    if ($null -eq $sig.SignerCertificate) {
        throw ('Authenticode signer certificate is missing (' + $statusText + '): ' + $target.Label)
    }
    if ($AllowUntrustedTestChain) {
        if ($statusText -notin @('Valid', 'UnknownError')) {
            throw ('Authenticode verification failed with status ' + $statusText + ' for ' + $target.Label)
        }
    } else {
        if ($statusText -cne 'Valid') {
            throw ('Authenticode signature is not trusted/valid (status=' + $statusText + '): ' + $target.Label)
        }
    }
    $algName = ''
    try {
        if ($null -ne $sig.SignerCertificate.SignatureAlgorithm) {
            $algName = [string]$sig.SignerCertificate.SignatureAlgorithm.FriendlyName
        }
    } catch { $algName = '' }
    if (-not [string]::IsNullOrWhiteSpace($algName) -and $algName -match '(?i)(?:md5|sha-?1(?![0-9]))') {
        throw ('Weak Authenticode signature algorithm (' + $algName + ') rejected for ' + $target.Label)
    }
    $thumb = ([string]$sig.SignerCertificate.Thumbprint).ToUpperInvariant()
    if (-not [string]::IsNullOrEmpty($expectedThumbNormalized) -and $thumb -cne $expectedThumbNormalized) {
        throw ('Authenticode certificate thumbprint mismatch for ' + $target.Label + ' (expected ' + $expectedThumbNormalized + ', got ' + $thumb + ').')
    }
    $subject = [string]$sig.SignerCertificate.Subject
    $issuer = [string]$sig.SignerCertificate.Issuer
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSubjectContains) -and $subject.IndexOf($ExpectedSubjectContains, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw ('Authenticode signer subject does not contain "' + $ExpectedSubjectContains + '" for ' + $target.Label + ' (got "' + $subject + '").')
    }
    $hasTs = ($null -ne $sig.TimeStamperCertificate)
    if ($RequireTimestamp -and -not $hasTs) {
        throw ('Authenticode signature is missing a required timestamp counter-signature: ' + $target.Label)
    }
    $tsSubject = if ($hasTs) { [string]$sig.TimeStamperCertificate.Subject } else { '' }
    $results.Add([pscustomobject][ordered]@{
        path = $target.Label
        status = $statusText
        subject = $subject
        issuer = $issuer
        thumbprint = $thumb
        timestamped = $hasTs
        timestampSubject = $tsSubject
    })
}

$summary = [pscustomobject][ordered]@{
    Verified = $true
    Count = $results.Count
    Files = $results.ToArray()
}

if ($Json) {
    Write-Output ($summary | ConvertTo-Json -Depth 6)
} else {
    return $summary
}
