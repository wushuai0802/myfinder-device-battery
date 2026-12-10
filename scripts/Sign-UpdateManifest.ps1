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
    [string]$Notice='已启用三网盘直连分发，请下载完整文件夹（勿只下载单个 .bat/.exe）后运行安装或启动。',
    [string]$MinSupportedVersion='',
    [Parameter(Mandatory=$true)][long]$Seq,
    [int]$ValidDays=90,
    [string]$KeyId='primary',
    [Parameter(Mandatory=$true)][string]$PrivateKeyPath,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$ExpectedPublicKeyXml=''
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
if(-not (Test-Path -LiteralPath $PrivateKeyPath -PathType Leaf) -or (Get-Item -LiteralPath $PrivateKeyPath).Length -gt 65536) {
    throw 'A private key XML file is required.'
}

$allowedHosts=@('pan.quark.cn','pan.baidu.com','drive.uc.cn','yun.uc.cn')
Assert-MirrorUrl $QuarkUrl $allowedHosts
Assert-MirrorUrl $BaiduUrl $allowedHosts
Assert-MirrorUrl $UcUrl $allowedHosts
if(-not [string]::IsNullOrEmpty($BaiduExtractCode) -and $BaiduExtractCode -notmatch '^[A-Za-z0-9_-]{1,32}$') {
    throw 'Invalid Baidu extract code.'
}

$publicKey=$ExpectedPublicKeyXml
if([string]::IsNullOrWhiteSpace($publicKey)) {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'UpdateValidation.cs'))
    $match=[regex]::Match($source,'internal const string PublicKeyXml = @"([^"]+)";')
    if(-not $match.Success) { throw 'The application public key constant could not be read from UpdateValidation.cs.' }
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

$channels=[ordered]@{
    stable=[ordered]@{
        version=$Version
        published_at_utc=$publishedAt
        highlights=@(Normalize-Highlights $Highlights)
        notes=$notes
    }
}
if(-not [string]::IsNullOrWhiteSpace($BetaVersion)) {
    $channels.beta=[ordered]@{
        version=$BetaVersion
        published_at_utc=$publishedAt
        highlights=@(Normalize-Highlights $BetaHighlights)
        notes=$betaNotes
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
if(-not [string]::IsNullOrWhiteSpace($Notice)) {
    $manifest.notice=$Notice
}
$manifest.mirrors=$mirrors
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
