[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Nickname,
    [ValidateSet('star','coffee','bolt','heart','diamond','flame','shield','rocket')][string]$Badge='star',
    [string]$Tier='supporter',
    [string]$Issued='',
    [string]$KeyId='primary',
    [int]$MaxDevices=-1,
    [string]$TokenId='',
    [Parameter(Mandatory=$true)][string]$PrivateKeyPath,
    [string]$ExpectedPublicKeyXml=''
)

$ErrorActionPreference='Stop'

function ConvertTo-Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
}

$cleanNick = ($Nickname -replace '[\x00-\x1f\r\n\t]+',' ').Trim()
if([string]::IsNullOrWhiteSpace($cleanNick) -or $cleanNick.Length -gt 24) {
    throw 'Nickname must be 1..24 non-empty characters.'
}
$cleanTier = ($Tier -replace '[^A-Za-z0-9_-]+','').ToLowerInvariant()
if([string]::IsNullOrWhiteSpace($cleanTier)) { $cleanTier = 'supporter' }
if($cleanTier.Length -gt 16) { $cleanTier = $cleanTier.Substring(0,16) }

$issuedValue = if([string]::IsNullOrWhiteSpace($Issued)) {
    [DateTime]::UtcNow.ToString('yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture)
} else {
    $Issued.Trim()
}

if(-not (Test-Path -LiteralPath $PrivateKeyPath -PathType Leaf) -or (Get-Item -LiteralPath $PrivateKeyPath).Length -gt 65536) {
    throw 'A valid private key XML file is required.'
}

$publicKey = $ExpectedPublicKeyXml
if([string]::IsNullOrWhiteSpace($publicKey)) {
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'src\Updates\UpdateValidation.cs'))
    $match = [regex]::Match($source,'internal const string PublicKeyXml = @"([^"]+)";')
    if(-not $match.Success) { throw 'Could not read PublicKeyXml from scripts\src\Updates\UpdateValidation.cs.' }
    $publicKey = $match.Groups[1].Value
}

$effectiveMaxDevices = if($MaxDevices -lt 0) {
    if($cleanTier -eq 'founder') { 5 } else { 3 }
} else {
    $MaxDevices
}
if($effectiveMaxDevices -gt 20) {
    throw 'MaxDevices must be between 0 and 20.'
}

$payload = [ordered]@{
    v = 1
    app = 'myfinder-device-battery'
    nick = $cleanNick
    badge = $Badge
    tier = $cleanTier
    issued = $issuedValue
    key_id = $KeyId
}
if($effectiveMaxDevices -gt 0) {
    $jtiValue = if([string]::IsNullOrWhiteSpace($TokenId)) {
        $randBytes = New-Object byte[] 6
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($randBytes) } finally { $rng.Dispose() }
        'sup-' + [DateTime]::UtcNow.ToString('yyyyMMdd',[Globalization.CultureInfo]::InvariantCulture) + '-' + ([BitConverter]::ToString($randBytes).Replace('-','').ToLowerInvariant())
    } else {
        $TokenId.Trim()
    }
    $payload['jti'] = $jtiValue
    $payload['max_dev'] = $effectiveMaxDevices
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$payloadJson = ($payload | ConvertTo-Json -Compress -Depth 4)
$payloadBytes = $utf8NoBom.GetBytes($payloadJson)
if($payloadBytes.Length -eq 0 -or $payloadBytes.Length -gt 1024) {
    throw "Supporter payload exceeds 1024 bytes: $($payloadBytes.Length)"
}

$private=$null;$public=$null
try {
    $private = New-Object Security.Cryptography.RSACryptoServiceProvider
    $private.PersistKeyInCsp = $false
    try { $private.FromXmlString([IO.File]::ReadAllText($PrivateKeyPath)) } catch { throw 'Unable to load private key XML.' }
    if($private.PublicOnly) { throw 'The supplied XML has no private key.' }

    $signature = $private.SignData($payloadBytes,[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))

    $public = New-Object Security.Cryptography.RSACryptoServiceProvider
    $public.PersistKeyInCsp = $false
    $public.FromXmlString($publicKey)
    if(-not $public.VerifyData($payloadBytes,[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'),$signature)) {
        throw 'Signing key does not match the expected public key.'
    }

    $token = 'MF-SUP1.' + (ConvertTo-Base64Url $payloadBytes) + '.' + (ConvertTo-Base64Url $signature)
    Write-Output $token
} finally {
    if($private){$private.Dispose()}
    if($public){$public.Dispose()}
}
