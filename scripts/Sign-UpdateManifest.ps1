[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Version,
    [string]$BetaVersion='',
    [string]$NotesFile='',
    [string]$BetaNotesFile='',
    [string[]]$Highlights=@(),
    [string[]]$BetaHighlights=@(),
    [string]$QuarkUrl='https://pan.quark.cn/s/830cd77d3acc',
    [string]$BaiduUrl='https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787',
    [string]$BaiduExtractCode='w787',
    [string]$UcUrl='https://drive.uc.cn/s/bb1c3997ffb14?public=1',
    [string]$XunleiUrl='https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr',
    [string]$XunleiExtractCode='uigr',
    [string]$Notice='已启用国内四网盘直连分发，支持单文件 .exe 一键安装版或免解压完整文件夹版（绿色版勿只下载单个 .bat/.exe）。',
    [string]$MinSupportedVersion='',
    [int]$RolloutPercent=100,
    [int]$BetaRolloutPercent=100,
    [string]$MinSafeVersion='',
    [string[]]$RevokedVersions=@(),
    [Parameter(Mandatory=$true)][long]$Seq,
    [int]$ValidDays=90,
    [string]$KeyId='primary',
    [Parameter(Mandatory=$true)][string]$PrivateKeyPath,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$ExpectedPublicKeyXml='',
    [string]$PackageDirectory='',
    [string]$BetaPackageDirectory=''
)

$ErrorActionPreference='Stop'

function Assert-MirrorUrl([string]$Url,[string[]]$AllowedHosts) {
    $uri=$null
    if([string]::IsNullOrWhiteSpace($Url) -or $Url.Contains('..') -or -not [Uri]::TryCreate($Url,[UriKind]::Absolute,[ref]$uri)) {
        throw "Invalid mirror URL: $Url"
    }
    if($uri.Scheme -ne 'https' -or -not $uri.IsDefaultPort -or $uri.UserInfo.Length -ne 0 -or $uri.Fragment.Length -ne 0 -or $uri.IdnHost -notin $AllowedHosts) {
        throw "Mirror URL host is not allowed: $Url"
    }
}

function Normalize-Highlights([string[]]$Items) {
    $result=New-Object 'System.Collections.Generic.List[string]'
    foreach($item in @($Items)) {
        if([string]::IsNullOrWhiteSpace($item)){continue}
        $clean=($item -replace '[\r\n\t\x00-\x1f]+',' ').Trim()
        if($clean.Length -gt 240){$clean=$clean.Substring(0,240)}
        if(-not [string]::IsNullOrEmpty($clean)){$result.Add($clean)}
        if($result.Count -ge 12){break}
    }
    return @($result.ToArray())
}

if($Seq -lt 1) { throw 'Seq must be >= 1.' }
if($ValidDays -lt 1 -or $ValidDays -gt 365) { throw 'ValidDays must be between 1 and 365.' }
if($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Stable channel -Version must be X.Y.Z semver without prerelease suffix.' }
if(-not [string]::IsNullOrWhiteSpace($BetaVersion) -and $BetaVersion -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)$') {
    throw 'Beta channel -BetaVersion must include a prerelease suffix.'
}
if(-not [string]::IsNullOrWhiteSpace($MinSupportedVersion) -and $MinSupportedVersion -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw 'Invalid -MinSupportedVersion.'
}
if($RolloutPercent -lt 0 -or $RolloutPercent -gt 100) { throw 'RolloutPercent must be between 0 and 100.' }
if($BetaRolloutPercent -lt 0 -or $BetaRolloutPercent -gt 100) { throw 'BetaRolloutPercent must be between 0 and 100.' }
$semverStrict='^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-beta\.(?:0|[1-9][0-9]*))?$'
if(-not [string]::IsNullOrWhiteSpace($MinSafeVersion) -and $MinSafeVersion -cnotmatch $semverStrict) {
    throw 'Invalid -MinSafeVersion.'
}
$normalizedRevoked=New-Object 'System.Collections.Generic.List[string]'
$revokedSeen=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach($rawRev in @($RevokedVersions)) {
    if([string]::IsNullOrWhiteSpace($rawRev)) { continue }
    $cleanRev=$rawRev.Trim()
    if($cleanRev -cnotmatch $semverStrict) { throw "Invalid version in -RevokedVersions: $cleanRev" }
    if($revokedSeen.Add($cleanRev)) { $normalizedRevoked.Add($cleanRev) }
}
if($normalizedRevoked.Count -gt 64) { throw 'Too many entries in -RevokedVersions (maximum 64).' }
if($revokedSeen.Contains($Version)) { throw "Refusing to revoke the active stable version: $Version" }
if(-not [string]::IsNullOrWhiteSpace($BetaVersion) -and $revokedSeen.Contains($BetaVersion)) {
    throw "Refusing to revoke the active beta version: $BetaVersion"
}
if(-not (Test-Path -LiteralPath $PrivateKeyPath -PathType Leaf) -or (Get-Item -LiteralPath $PrivateKeyPath).Length -gt 65536) {
    throw 'A private key XML file is required.'
}

$legacyAllowedHosts=@('pan.quark.cn','pan.baidu.com','drive.uc.cn','yun.uc.cn')
$extraAllowedHosts=@('pan.quark.cn','pan.baidu.com','drive.uc.cn','yun.uc.cn','pan.xunlei.com')
Assert-MirrorUrl $QuarkUrl $legacyAllowedHosts
Assert-MirrorUrl $BaiduUrl $legacyAllowedHosts
Assert-MirrorUrl $UcUrl $legacyAllowedHosts
if(-not [string]::IsNullOrEmpty($BaiduExtractCode) -and $BaiduExtractCode -notmatch '^[A-Za-z0-9_-]{1,32}$') {
    throw 'Invalid Baidu extract code.'
}
if(-not [string]::IsNullOrWhiteSpace($XunleiUrl)) {
    Assert-MirrorUrl $XunleiUrl $extraAllowedHosts
    if(-not [string]::IsNullOrEmpty($XunleiExtractCode) -and $XunleiExtractCode -notmatch '^[A-Za-z0-9_-]{1,32}$') {
        throw 'Invalid Xunlei extract code.'
    }
}

$publicKey=$ExpectedPublicKeyXml
if([string]::IsNullOrWhiteSpace($publicKey)) {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\Updates\UpdateValidation.cs'))
    $match=[regex]::Match($source,'internal const string PublicKeyXml = @"([^"]+)";')
    if(-not $match.Success) { throw 'The application public key constant could not be read from scripts/src/Updates/UpdateValidation.cs.' }
    $publicKey=$match.Groups[1].Value
}

$notes=''
if(-not [string]::IsNullOrWhiteSpace($NotesFile)) {
    if(-not (Test-Path -LiteralPath $NotesFile -PathType Leaf)) { throw "NotesFile not found: $NotesFile" }
    $notes=[IO.File]::ReadAllText($NotesFile,[Text.Encoding]::UTF8)
}
$betaNotes=''
if(-not [string]::IsNullOrWhiteSpace($BetaNotesFile)) {
    if(-not (Test-Path -LiteralPath $BetaNotesFile -PathType Leaf)) { throw "BetaNotesFile not found: $BetaNotesFile" }
    $betaNotes=[IO.File]::ReadAllText($BetaNotesFile,[Text.Encoding]::UTF8)
}

$now=[DateTime]::UtcNow
$publishedAt=$now.ToString('yyyy-MM-dd''T''HH:mm:ss''Z''',[Globalization.CultureInfo]::InvariantCulture)
$expiresAt=$now.AddDays($ValidDays).ToString('yyyy-MM-dd''T''HH:mm:ss''Z''',[Globalization.CultureInfo]::InvariantCulture)

$mirrors=@(
    [ordered]@{id='quark';label='夸克网盘';url=$QuarkUrl},
    [ordered]@{id='baidu';label='百度网盘';url=$BaiduUrl;extract_code=$BaiduExtractCode},
    [ordered]@{id='uc';label='UC 网盘';url=$UcUrl}
)
$extraMirrors=@()
if(-not [string]::IsNullOrWhiteSpace($XunleiUrl)) {
    $xunleiEntry=[ordered]@{id='xunlei';label='迅雷网盘';url=$XunleiUrl}
    if(-not [string]::IsNullOrEmpty($XunleiExtractCode)) {
        $xunleiEntry.extract_code=$XunleiExtractCode
    }
    $extraMirrors=@($xunleiEntry)
}

function Build-SponsorPackageMetadata([string]$Directory,[string]$TargetVersion,[string]$ExpectedPubKey) {
    $dirFull = [IO.Path]::GetFullPath($Directory)
    if(-not (Test-Path -LiteralPath $dirFull -PathType Container)) {
        throw "Sponsor package directory not found: $Directory"
    }
    $zipName = "myfinder-device-battery-v$TargetVersion-windows-x64.zip"
    $zipPath = Join-Path $dirFull $zipName
    $sumsPath = Join-Path $dirFull 'SHA256SUMS.txt'
    $sigPath = Join-Path $dirFull 'SHA256SUMS.txt.sig'
    foreach($req in @($zipPath,$sumsPath,$sigPath)) {
        if(-not (Test-Path -LiteralPath $req -PathType Leaf)) {
            throw "Required sponsor package artifact missing: $req"
        }
    }
    $zipLen = (Get-Item -LiteralPath $zipPath).Length
    $sumsLen = (Get-Item -LiteralPath $sumsPath).Length
    $sigLen = (Get-Item -LiteralPath $sigPath).Length
    if($zipLen -lt 1 -or $zipLen -gt 104857600) { throw "Sponsor ZIP size out of bounds: $zipLen" }
    if($sumsLen -lt 1 -or $sumsLen -gt 262144) { throw "Sponsor SHA256SUMS.txt size out of bounds: $sumsLen" }
    if($sigLen -lt 1 -or $sigLen -gt 16384) { throw "Sponsor SHA256SUMS.txt.sig size out of bounds: $sigLen" }

    $sumsBytes = [IO.File]::ReadAllBytes($sumsPath)
    $sigBytes = [IO.File]::ReadAllBytes($sigPath)
    $pub = New-Object Security.Cryptography.RSACryptoServiceProvider
    try {
        $pub.PersistKeyInCsp = $false
        $pub.FromXmlString($ExpectedPubKey)
        if(-not $pub.VerifyData($sumsBytes,[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'),$sigBytes)) {
            throw "Sponsor SHA256SUMS.txt signature verification failed in $Directory."
        }
    } finally {
        $pub.Dispose()
    }

    $sumsText = (New-Object Text.UTF8Encoding($false,$true)).GetString($sumsBytes)
    $recordedHash = $null
    foreach($line in ($sumsText -split "`n")) {
        $clean = $line.TrimEnd("`r")
        if([string]::IsNullOrEmpty($clean)) { continue }
        $m = [regex]::Match($clean,'^([a-fA-F0-9]{64})  ([^\r\n]+)$')
        if(-not $m.Success) { throw "Malformed line inside sponsor SHA256SUMS.txt." }
        if($m.Groups[2].Value -ceq $zipName) {
            if($null -ne $recordedHash) { throw "Duplicate zip entry inside sponsor SHA256SUMS.txt." }
            $recordedHash = $m.Groups[1].Value.ToLowerInvariant()
        }
    }
    if([string]::IsNullOrEmpty($recordedHash)) {
        throw "Sponsor SHA256SUMS.txt does not contain exact entry $zipName."
    }
    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if($actualHash -cne $recordedHash) {
        throw "Sponsor ZIP SHA-256 mismatch against SHA256SUMS.txt ($actualHash != $recordedHash)."
    }
    return [ordered]@{
        zip_size  = [long]$zipLen
        sums_size = [long]$sumsLen
        sig_size  = [long]$sigLen
    }
}

$channels=[ordered]@{
    stable=[ordered]@{
        version=$Version
        published_at_utc=$publishedAt
        highlights=@(Normalize-Highlights $Highlights)
        notes=$notes
    }
}
if($RolloutPercent -lt 100) {
    $channels.stable.rollout_percent = $RolloutPercent
}
if(-not [string]::IsNullOrWhiteSpace($PackageDirectory)) {
    $channels.stable.sponsor_package = Build-SponsorPackageMetadata $PackageDirectory $Version $publicKey
}
if(-not [string]::IsNullOrWhiteSpace($BetaVersion)) {
    $channels.beta=[ordered]@{
        version=$BetaVersion
        published_at_utc=$publishedAt
        highlights=@(Normalize-Highlights $BetaHighlights)
        notes=$betaNotes
    }
    if($BetaRolloutPercent -lt 100) {
        $channels.beta.rollout_percent = $BetaRolloutPercent
    }
    if(-not [string]::IsNullOrWhiteSpace($BetaPackageDirectory)) {
        $channels.beta.sponsor_package = Build-SponsorPackageMetadata $BetaPackageDirectory $BetaVersion $publicKey
    }
}

$manifest=[ordered]@{
    schema=2
    app_id='myfinder-device-battery'
    key_id=$KeyId
    seq=$Seq
    published_at_utc=$publishedAt
    expires_at_utc=$expiresAt
}
if(-not [string]::IsNullOrWhiteSpace($MinSupportedVersion)) {
    $manifest.min_supported_version=$MinSupportedVersion
}
if(-not [string]::IsNullOrWhiteSpace($MinSafeVersion)) {
    $manifest.min_safe_version=$MinSafeVersion
}
if($normalizedRevoked.Count -gt 0) {
    $manifest.revoked=[System.Collections.ArrayList]@($normalizedRevoked.ToArray())
}
if(-not [string]::IsNullOrWhiteSpace($Notice)) {
    $manifest.notice=$Notice
}
$manifest.mirrors=$mirrors
if($extraMirrors.Count -gt 0) {
    $manifest.extra_mirrors=$extraMirrors
}
$manifest.channels=$channels

$utf8NoBom=New-Object System.Text.UTF8Encoding($false)
$jsonText=($manifest | ConvertTo-Json -Depth 10)
$jsonBytes=$utf8NoBom.GetBytes($jsonText)
if($jsonBytes.Length -eq 0 -or $jsonBytes.Length -gt 262144) {
    throw "Manifest size out of bounds: $($jsonBytes.Length) bytes."
}

$outFull=[IO.Path]::GetFullPath($OutputDirectory)
$null=New-Item -ItemType Directory -Path $outFull -Force
$manifestPath=Join-Path $outFull 'latest.json'
$sigPath=Join-Path $outFull 'latest.json.sig'
$tmpManifest=$manifestPath+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
$tmpSig=$sigPath+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'

$private=$null;$public=$null
try {
    $private=New-Object Security.Cryptography.RSACryptoServiceProvider
    $private.PersistKeyInCsp=$false
    try { $private.FromXmlString([IO.File]::ReadAllText($PrivateKeyPath)) } catch { throw 'Unable to load the manifest signing private key.' }
    if($private.PublicOnly) { throw 'The supplied XML has no private key.' }
    $signature=$private.SignData($jsonBytes,[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))

    $public=New-Object Security.Cryptography.RSACryptoServiceProvider
    $public.PersistKeyInCsp=$false
    $public.FromXmlString($publicKey)
    if(-not $public.VerifyData($jsonBytes,[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'),$signature)) {
        throw 'The signing key does not match the expected public key; no files were written.'
    }

    [IO.File]::WriteAllBytes($tmpManifest,$jsonBytes)
    [IO.File]::WriteAllBytes($tmpSig,$signature)
    if(Test-Path -LiteralPath $manifestPath){[IO.File]::Replace($tmpManifest,$manifestPath,[NullString]::Value)}else{[IO.File]::Move($tmpManifest,$manifestPath)}
    if(Test-Path -LiteralPath $sigPath){[IO.File]::Replace($tmpSig,$sigPath,[NullString]::Value)}else{[IO.File]::Move($tmpSig,$sigPath)}
    Write-Output "Created and verified latest.json ($($jsonBytes.Length) bytes) + latest.json.sig for v$Version (seq=$Seq)."
} finally {
    if($private){$private.Dispose()}
    if($public){$public.Dispose()}
    if(Test-Path -LiteralPath $tmpManifest){Remove-Item -LiteralPath $tmpManifest -Force}
    if(Test-Path -LiteralPath $tmpSig){Remove-Item -LiteralPath $tmpSig -Force}
}
