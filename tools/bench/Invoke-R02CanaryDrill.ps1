<#
.SYNOPSIS
    Runs an isolated R-02 canary rollout, recall, replay, parallel-slot, power-loss recovery, and corrupt-ZIP drill.

.DESCRIPTION
    Executes entirely inside a uniquely named %TEMP% sandbox using an ephemeral RSA-3072 key pair.
    Verifies host %LocalAppData% fingerprints before and after so zero host state is mutated.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repoRoot 'scripts\Manifest.Common.ps1')
. (Join-Path $repoRoot 'scripts\Update.Common.ps1')

function Get-HostFingerprint([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return 'ABSENT' }
    $info = Get-Item -LiteralPath $Path -Force
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    return "$($info.Length):$hash"
}

function Write-Utf8NoBom([string]$Path, [string]$Text) {
    $parent = Split-Path -Parent $Path
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false)))
}

function New-DummyVersionedExe([string]$Compiler, [string]$SourceDir, [string]$OutExe, [string]$Version) {
    $csPath = Join-Path $SourceDir ('dummy-' + $Version + '.cs')
    $code = "[assembly:System.Reflection.AssemblyInformationalVersion(`"$Version`")]`nclass DummyApp { static void Main() {} }`n"
    Write-Utf8NoBom $csPath $code
    $parent = Split-Path -Parent $OutExe
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    & $Compiler /nologo /target:exe /platform:x64 ("/out:$OutExe") $csPath
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile dummy exe for $Version" }
}

function New-FakeCompleteSlot([string]$SlotDir, [string]$Version, [int]$ConfigSchema, [int]$EngineSchema, [string]$Compiler, [string]$ScratchDir) {
    New-Item -ItemType Directory -Path $SlotDir -Force | Out-Null
    $releaseObj = [ordered]@{
        schema          = 1
        appId           = 'myfinder-device-battery'
        version         = $Version
        assemblyVersion = "$Version.0"
        configSchema    = $ConfigSchema
        engineSchema    = $EngineSchema
    }
    Write-Utf8NoBom (Join-Path $SlotDir 'release.json') ($releaseObj | ConvertTo-Json -Compress)
    New-DummyVersionedExe $Compiler $ScratchDir (Join-Path $SlotDir 'outputs\AtkMouseBattery.exe') $Version
    $placeholders = @(
        'LICENSE',
        'THIRD_PARTY_NOTICES.md',
        'scripts/Manifest.Common.ps1',
        'scripts/Install.Common.ps1',
        'scripts/Install-Startup.ps1',
        'scripts/Uninstall-Startup.ps1',
        'engine/server.py',
        'engine/runtime/python.exe'
    )
    foreach ($rel in $placeholders) {
        Write-Utf8NoBom (Join-Path $SlotDir ($rel.Replace('/', '\'))) ("fixture:${Version}:$rel`n")
    }
    $allFiles = @('release.json', 'outputs/AtkMouseBattery.exe') + $placeholders
    $entries = New-Object 'System.Collections.Generic.List[object]'
    foreach ($rel in $allFiles) {
        $full = Join-Path $SlotDir ($rel.Replace('/', '\'))
        $entries.Add([ordered]@{
            path   = $rel
            length = (Get-Item -LiteralPath $full).Length
            sha256 = (Get-DeviceBatteryFileHash $full).ToLowerInvariant()
        })
    }
    $manifestObj = [ordered]@{
        schema       = 1
        appId        = 'myfinder-device-battery'
        version      = $Version
        configSchema = $ConfigSchema
        engineSchema = $EngineSchema
        files        = $entries.ToArray()
    }
    Write-Utf8NoBom (Join-Path $SlotDir 'package-manifest.json') ($manifestObj | ConvertTo-Json -Depth 6)
}

$hostTrial = Join-Path $env:LOCALAPPDATA 'MyFinderDeviceBattery\supporter-trial.dat'
$hostRelease = Join-Path $env:LOCALAPPDATA 'Programs\MyFinderDeviceBattery\release.json'
$hostCurrent = Join-Path $env:LOCALAPPDATA 'Programs\MyFinderDeviceBattery\current.json'
$beforeTrial = Get-HostFingerprint $hostTrial
$beforeRelease = Get-HostFingerprint $hostRelease
$beforeCurrent = Get-HostFingerprint $hostCurrent

$sandbox = Join-Path $env:TEMP ('myfinder-r02-drill-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null

$prevDataDir = $env:MYFINDER_DATA_DIR
$prevSkinDir = $env:MYFINDER_SKIN_DATA_DIR
$env:MYFINDER_DATA_DIR = Join-Path $sandbox 'env-data'
$env:MYFINDER_SKIN_DATA_DIR = Join-Path $sandbox 'env-skin'
New-Item -ItemType Directory -Path $env:MYFINDER_DATA_DIR, $env:MYFINDER_SKIN_DATA_DIR -Force | Out-Null

try {
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework csc.exe is unavailable.' }

    $repoRelease = Read-DeviceBatteryRelease $repoRoot
    $configSchema = [int]$repoRelease.configSchema
    $engineSchema = [int]$repoRelease.engineSchema

    # Ephemeral RSA-3072 key pair (never touches any real key).
    $keyPath = Join-Path $sandbox 'ephemeral-key.xml'
    $rsa = New-Object Security.Cryptography.RSACryptoServiceProvider(3072)
    $rsa.PersistKeyInCsp = $false
    try {
        $pubXml = $rsa.ToXmlString($false)
        Write-Utf8NoBom $keyPath ($rsa.ToXmlString($true))
    } finally {
        $rsa.Dispose()
    }

    $signScript = Join-Path $repoRoot 'scripts\Sign-UpdateManifest.ps1'
    $m5Dir = Join-Path $sandbox 'm-seq100-p5'
    $m25Dir = Join-Path $sandbox 'm-seq101-p25'
    $m100Dir = Join-Path $sandbox 'm-seq102-p100'
    $mUrgentDir = Join-Path $sandbox 'm-seq103-urgent'
    $mRevokedDir = Join-Path $sandbox 'm-seq104-revoked'

    $null = & $signScript -Version '2.4.9' -Seq 100 -RolloutPercent 5 -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $m5Dir
    $null = & $signScript -Version '2.4.9' -Seq 101 -RolloutPercent 25 -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $m25Dir
    $null = & $signScript -Version '2.4.9' -Seq 102 -RolloutPercent 100 -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $m100Dir
    $null = & $signScript -Version '2.4.10' -Seq 103 -RolloutPercent 5 -MinSafeVersion '2.4.8' -RevokedVersions @('2.4.9') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $mUrgentDir
    $publisherRefusedRevokedActive = $false
    try {
        $null = & $signScript -Version '2.4.9' -Seq 104 -RolloutPercent 100 -RevokedVersions @('2.4.9') -PrivateKeyPath $keyPath -ExpectedPublicKeyXml $pubXml -OutputDirectory $mRevokedDir
    } catch {
        $publisherRefusedRevokedActive = ($_.Exception.Message -match 'Refusing to revoke the active stable version')
    }
    if (-not $publisherRefusedRevokedActive) { throw 'DRILL FAIL: Sign-UpdateManifest.ps1 did not refuse revoking the active stable version.' }
    # Also craft a raw signed manifest pointing directly to revoked 2.4.9 (bypassing publisher guard) to test client-side defense in depth.
    New-Item -ItemType Directory -Path $mRevokedDir -Force | Out-Null
    $rawRevokedObj = [ordered]@{
        schema           = 2
        app_id           = 'myfinder-device-battery'
        key_id           = 'primary'
        seq              = 104
        published_at_utc = [DateTime]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        expires_at_utc   = [DateTime]::UtcNow.AddDays(30).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        revoked          = @('2.4.9')
        mirrors          = @([ordered]@{ id = 'quark'; label = 'Quark'; url = 'https://pan.quark.cn/s/830cd77d3acc' })
        channels         = [ordered]@{
            stable = [ordered]@{
                version         = '2.4.9'
                rollout_percent = 100
                highlights      = @('Revoked drill')
            }
        }
    }
    $rawRevokedBytes = [Text.Encoding]::UTF8.GetBytes(($rawRevokedObj | ConvertTo-Json -Depth 6 -Compress))
    $rsaSign = New-Object Security.Cryptography.RSACryptoServiceProvider
    $rsaSign.PersistKeyInCsp = $false
    try {
        $rsaSign.FromXmlString([IO.File]::ReadAllText($keyPath, [Text.Encoding]::UTF8))
        $rawRevokedSig = $rsaSign.SignData($rawRevokedBytes, [Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))
    } finally {
        $rsaSign.Dispose()
    }
    [IO.File]::WriteAllBytes((Join-Path $mRevokedDir 'latest.json'), $rawRevokedBytes)
    [IO.File]::WriteAllBytes((Join-Path $mRevokedDir 'latest.json.sig'), $rawRevokedSig)

    # Compile in-sandbox C# drill harness using the real Updates implementation.
    $harnessCs = Join-Path $sandbox 'R02DrillHarness.cs'
    $harnessCode = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AtkBattery;

static class R02DrillHarness {
    static void Require(bool ok, string msg) {
        if (!ok) throw new Exception("DRILL FAIL: " + msg);
    }

    static UpdateManifestV2 Load(string dir, long minSeq, string pubXml) {
        byte[] raw = File.ReadAllBytes(Path.Combine(dir, "latest.json"));
        byte[] sig = File.ReadAllBytes(Path.Combine(dir, "latest.json.sig"));
        return UpdateManifestV2Validator.VerifyAndParse(raw, sig, minSeq, pubXml, DateTime.UtcNow);
    }

    static HashSet<string> EligibleSalts(UpdateManifestV2 manifest, string current, List<string> salts) {
        var releases = UpdateManifestV2Validator.ToReleases(manifest);
        var hits = new HashSet<string>(StringComparer.Ordinal);
        foreach (string salt in salts) {
            string heldVer;
            int? heldPct;
            var picked = UpdateCatalog.Select(releases, current, null, false, salt, manifest.MinSafeVersion, manifest.Revoked, out heldVer, out heldPct);
            if (picked != null) hits.Add(salt);
        }
        return hits;
    }

    static int Main(string[] args) {
        string pubXml = File.ReadAllText(args[0], Encoding.UTF8);
        string m5Dir = args[1], m25Dir = args[2], m100Dir = args[3], mUrgentDir = args[4], mRevokedDir = args[5];

        var m5 = Load(m5Dir, 100, pubXml);
        var m25 = Load(m25Dir, 101, pubXml);
        var m100 = Load(m100Dir, 102, pubXml);

        var salts = new List<string>(200);
        for (int i = 0; i < 200; i++) {
            salts.Add(i.ToString("x16") + "deadbeefcafebabe");
        }

        // Drill 1: 5% -> 25% -> 100% monotonic cohort progression
        var c5 = EligibleSalts(m5, "2.4.8", salts);
        var c25 = EligibleSalts(m25, "2.4.8", salts);
        var c100 = EligibleSalts(m100, "2.4.8", salts);
        Require(c5.IsSubsetOf(c25), "cohort_5 must be subset of cohort_25");
        Require(c25.IsSubsetOf(c100), "cohort_25 must be subset of cohort_100");
        Require(c5.Count >= 1 && c5.Count <= 25, "cohort_5 count out of expected range: " + c5.Count);
        Require(c25.Count >= 30 && c25.Count <= 75, "cohort_25 count out of expected range: " + c25.Count);
        Require(c100.Count == 200, "cohort_100 must include all 200 salts: " + c100.Count);

        // Drill 2: Emergency recall (revoked[] + minSafeVersion bypasses 5% rollout hold)
        var mUrgent = Load(mUrgentDir, 103, pubXml);
        Require(UpdateRolloutPolicy.IsVersionRevoked("2.4.9", mUrgent.Revoked), "2.4.9 must be revoked");
        Require(!UpdateRolloutPolicy.IsVersionRevoked("2.4.8", mUrgent.Revoked), "2.4.8 must not be revoked");
        var urgentReleases = UpdateManifestV2Validator.ToReleases(mUrgent);
        int urgentAll = 0;
        foreach (string salt in salts) {
            string heldVer; int? heldPct;
            var picked = UpdateCatalog.Select(urgentReleases, "2.4.7", null, false, salt, mUrgent.MinSafeVersion, mUrgent.Revoked, out heldVer, out heldPct);
            if (picked != null && picked.Version == "2.4.10" && picked.Urgent) urgentAll++;
        }
        Require(urgentAll == 200, "minSafeVersion urgent bypass must reach all 200 salts: " + urgentAll);

        var mRevoked = Load(mRevokedDir, 104, pubXml);
        var revHits = EligibleSalts(mRevoked, "2.4.8", salts);
        Require(revHits.Count == 0, "revoked version 2.4.9 must never be offered: " + revHits.Count);

        // Drill 3: Replay / sequence rollback rejection
        bool replayRejected = false;
        try {
            Load(m25Dir, 103, pubXml);
        } catch (InvalidDataException ex) {
            replayRejected = ex.Message.IndexOf("sequence rollback", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        Require(replayRejected, "Seq=101 must be rejected when minimumSeq=103");

        Console.WriteLine("{\"cohort5\":" + c5.Count + ",\"cohort25\":" + c25.Count + ",\"cohort100\":" + c100.Count + ",\"urgentBypass\":" + urgentAll + ",\"revokedOffered\":" + revHits.Count + ",\"replayRejected\":" + replayRejected.ToString().ToLowerInvariant() + "}");
        return 0;
    }
}
'@
    Write-Utf8NoBom $harnessCs $harnessCode
    $pubPath = Join-Path $sandbox 'ephemeral-pub.xml'
    Write-Utf8NoBom $pubPath $pubXml

    $appSources = @(Get-DeviceBatteryCSharpSources $repoRoot | ForEach-Object { $_.FullName })
    $resources = @('/resource:' + (Join-Path $repoRoot 'engine\device_pack_schema.json') + ',DevicePackSchema')
    foreach ($res in @(@{ Name = 'SupportConfig'; File = 'support-config.json' }, @{ Name = 'SupportWeChatQr'; File = 'wechat-qr.png' })) {
        $resPath = Join-Path (Join-Path $repoRoot 'assets\donate') $res.File
        if (Test-Path -LiteralPath $resPath -PathType Leaf) { $resources += '/resource:' + $resPath + ',' + $res.Name }
    }
    $harnessExe = Join-Path $sandbox 'R02DrillHarness.exe'
    & $compiler /nologo /nowarn:0649 /target:exe /platform:x64 /optimize+ /define:UPDATE_TESTS /define:MYFINDER_TESTS /main:R02DrillHarness `
        /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll `
        /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
        ("/out:$harnessExe") $resources $appSources $harnessCs
    if ($LASTEXITCODE -ne 0) { throw 'Failed to compile R02DrillHarness.exe' }

    $manifestMetricsRaw = & $harnessExe $pubPath $m5Dir $m25Dir $m100Dir $mUrgentDir $mRevokedDir
    if ($LASTEXITCODE -ne 0) { throw "R02DrillHarness failed with exit code $LASTEXITCODE" }
    $manifestMetrics = ($manifestMetricsRaw | Select-Object -Last 1) | ConvertFrom-Json

    # Drill 4: Parallel slot upgrade under active exclusive file lock on old slot
    $installRoot = Join-Path $sandbox 'install'
    $dataDir = Join-Path $sandbox 'data'
    $scratch = Join-Path $sandbox 'dummy-src'
    New-Item -ItemType Directory -Path $installRoot, $dataDir, $scratch -Force | Out-Null
    $slot248 = Join-Path $installRoot 'app-2.4.8'
    $slot249 = Join-Path $installRoot 'app-2.4.9'
    New-FakeCompleteSlot $slot248 '2.4.8' $configSchema $engineSchema $compiler $scratch
    if (-not (Test-DeviceBatterySlotComplete $slot248)) { throw 'DRILL FAIL: slot248 incomplete' }
    Write-DeviceBatteryCurrentPointer $installRoot '2.4.8' 'app-2.4.8' '' ''

    $oldExe = Join-Path $slot248 'outputs\AtkMouseBattery.exe'
    $lockStream = [IO.File]::Open($oldExe, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $drill4Ok = $false
    try {
        $tx4 = [Guid]::NewGuid().ToString('N')
        Write-DeviceBatterySlotJournal $installRoot $tx4 'pending_commit' '2.4.9' 'app-2.4.9' '2.4.8' 'app-2.4.8' 'slots'
        New-FakeCompleteSlot $slot249 '2.4.9' $configSchema $engineSchema $compiler $scratch
        if (-not (Test-DeviceBatterySlotComplete $slot249)) { throw 'DRILL FAIL: slot249 incomplete' }
        Write-DeviceBatteryCurrentPointer $installRoot '2.4.9' 'app-2.4.9' '2.4.8' 'app-2.4.8'
        Write-DeviceBatterySlotJournal $installRoot $tx4 'committed' '2.4.9' 'app-2.4.9' '2.4.8' 'app-2.4.8' 'slots'
        $ptr4 = Read-DeviceBatteryCurrentPointer $installRoot
        $ver4 = Get-DeviceBatteryDirectoryVersion $installRoot
        $drill4Ok = ($null -ne $ptr4 -and $ptr4.activeSlot -ceq 'app-2.4.9' -and $ptr4.activeVersion -ceq '2.4.9' -and $ver4 -ceq '2.4.9')
    } finally {
        $lockStream.Dispose()
    }
    if (-not $drill4Ok) { throw 'DRILL FAIL: Drill 4 parallel slot commit under active old-slot lock failed.' }

    # Drill 5: Power-loss / interrupted journal automatic recovery
    $slot2410 = Join-Path $installRoot 'app-2.4.10'
    New-Item -ItemType Directory -Path $slot2410 -Force | Out-Null
    Write-Utf8NoBom (Join-Path $slot2410 'partial.tmp') 'truncated-write'
    $tx5 = [Guid]::NewGuid().ToString('N')
    Write-DeviceBatterySlotJournal $installRoot $tx5 'switching' '2.4.10' 'app-2.4.10' '2.4.9' 'app-2.4.9' 'slots'
    Write-DeviceBatteryCurrentPointer $installRoot '2.4.10' 'app-2.4.10' '2.4.9' 'app-2.4.9'
    $repair = Repair-DeviceBatterySlotJournal $installRoot $dataDir
    $ptr5 = Read-DeviceBatteryCurrentPointer $installRoot
    $ver5 = Get-DeviceBatteryDirectoryVersion $installRoot
    $drill5Ok = ($repair.Repaired -and $repair.Action -ceq 'reverted-to-previous-slot' -and $null -ne $ptr5 -and $ptr5.activeSlot -ceq 'app-2.4.9' -and $ptr5.activeVersion -ceq '2.4.9' -and $ver5 -ceq '2.4.9' -and -not (Test-Path -LiteralPath $slot2410))
    if (-not $drill5Ok) { throw "DRILL FAIL: Drill 5 power-loss journal recovery failed (action=$($repair.Action), ver=$ver5, orphanExists=$(Test-Path -LiteralPath $slot2410))." }

    # Drill 6: Corrupt / tampered candidate ZIP rejection
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $corruptDir = Join-Path $sandbox 'corrupt-test'
    New-Item -ItemType Directory -Path $corruptDir -Force | Out-Null
    $releaseBytes = [Text.Encoding]::UTF8.GetBytes('{"schema":1,"appId":"myfinder-device-battery","version":"2.4.9"}')
    $releasePath = Join-Path $corruptDir 'release.json'
    [IO.File]::WriteAllBytes($releasePath, $releaseBytes)
    $relSha = (Get-DeviceBatteryFileHash $releasePath).ToLowerInvariant()
    $miniManifest = ([ordered]@{
        schema = 1
        appId = 'myfinder-device-battery'
        version = '2.4.9'
        files = @([ordered]@{ path = 'release.json'; length = $releaseBytes.Length; sha256 = $relSha })
    } | ConvertTo-Json -Depth 4)
    $zipPath = Join-Path $corruptDir 'candidate.zip'
    $zipStream = [IO.File]::Create($zipPath)
    try {
        $archive = New-Object IO.Compression.ZipArchive($zipStream, [IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            $e1 = $archive.CreateEntry('package-manifest.json')
            $s1 = $e1.Open()
            try { $b1 = [Text.Encoding]::UTF8.GetBytes($miniManifest); $s1.Write($b1, 0, $b1.Length) } finally { $s1.Dispose() }
            $e2 = $archive.CreateEntry('release.json')
            $s2 = $e2.Open()
            try {
                $tampered = [byte[]]$releaseBytes.Clone()
                $tampered[2] = $tampered[2] -bxor 0x01
                $s2.Write($tampered, 0, $tampered.Length)
            } finally { $s2.Dispose() }
        } finally {
            $archive.Dispose()
        }
    } finally {
        $zipStream.Dispose()
    }
    $corruptHash = (Get-DeviceBatteryFileHash $zipPath).ToLowerInvariant()
    $sumsPath = Join-Path $corruptDir 'SHA256SUMS.txt'
    Write-Utf8NoBom $sumsPath ($corruptHash + '  candidate.zip' + "`n")
    $drill6Ok = $false
    try {
        $null = Assert-StagedRelease -ZipPath $zipPath -ChecksumsPath $sumsPath -Label 'Drill6 ZIP'
    } catch {
        $drill6Ok = ($_.Exception.Message -match 'SHA-256 differs')
    }
    if (-not $drill6Ok) { throw 'DRILL FAIL: Drill 6 tampered ZIP was not rejected.' }

    # Drill 7: Slot target directory anti-downgrade
    $installedVer = Get-DeviceBatteryDirectoryVersion $installRoot
    $cmp = Compare-DeviceBatterySemVer '2.4.8' $installedVer
    $drill7Ok = ($installedVer -ceq '2.4.9' -and $cmp -lt 0)
    if (-not $drill7Ok) { throw "DRILL FAIL: Drill 7 anti-downgrade failed (installed=$installedVer, cmp=$cmp)." }

    # Verify zero host pollution
    $afterTrial = Get-HostFingerprint $hostTrial
    $afterRelease = Get-HostFingerprint $hostRelease
    $afterCurrent = Get-HostFingerprint $hostCurrent
    $hostClean = ($afterTrial -ceq $beforeTrial -and $afterRelease -ceq $beforeRelease -and $afterCurrent -ceq $beforeCurrent)
    if (-not $hostClean) { throw 'DRILL FAIL: Host %LocalAppData% fingerprint changed during isolated drill!' }

    $summary = [ordered]@{
        ok                  = $true
        drill1Rollout       = [ordered]@{
            passed    = $true
            cohort5   = $manifestMetrics.cohort5
            cohort25  = $manifestMetrics.cohort25
            cohort100 = $manifestMetrics.cohort100
        }
        drill2Emergency     = [ordered]@{
            passed                        = $true
            publisherRefusedRevokedActive = $publisherRefusedRevokedActive
            urgentBypass                  = $manifestMetrics.urgentBypass
            revokedOffered                = $manifestMetrics.revokedOffered
        }
        drill3Replay        = $manifestMetrics.replayRejected
        drill4LockedSlot    = $drill4Ok
        drill5JournalRepair = $drill5Ok
        drill6CorruptZip    = $drill6Ok
        drill7AntiDowngrade = $drill7Ok
        hostPollution       = (-not $hostClean)
    }
    $summary | ConvertTo-Json -Depth 4
} finally {
    $env:MYFINDER_DATA_DIR = $prevDataDir
    $env:MYFINDER_SKIN_DATA_DIR = $prevSkinDir
    if (Test-Path -LiteralPath $sandbox) {
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }
}
