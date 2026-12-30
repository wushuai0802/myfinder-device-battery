param(
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'scripts\Manifest.Common.ps1')
. (Join-Path $root 'scripts\Roslyn.Common.ps1')

$script:passed = 0
function Assert([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw ('FAIL ' + $Name) }
    $script:passed++
}

# Part 1: Static contract checks on global.json, Directory.Build.props, .sln, and all 6 .csproj files
$globalJsonPath = Join-Path $root 'global.json'
$propsPath = Join-Path $root 'Directory.Build.props'
$slnPath = Join-Path $root 'MyFinderDeviceBattery.sln'
$ciPath = Join-Path $root '.github\workflows\ci.yml'
$roslynCommonPath = Join-Path $root 'scripts\Roslyn.Common.ps1'
$analyzerSrcPath = Join-Path $root 'tools\HandleLeakAnalyzer\HandleLeakAnalyzer.cs'

foreach ($p in @($globalJsonPath, $propsPath, $slnPath, $ciPath, $roslynCommonPath, $analyzerSrcPath)) {
    Assert (Test-Path -LiteralPath $p -PathType Leaf) ('Exists: ' + $p.Substring($root.Length + 1))
}

$globalJson = Get-Content -LiteralPath $globalJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
Assert ($globalJson.sdk.version -ceq '8.0.100') 'global.json pins SDK 8.0.100'
Assert ($globalJson.sdk.rollForward -ceq 'latestMajor') 'global.json uses rollForward=latestMajor'
Assert ($globalJson.sdk.allowPrerelease -eq $false) 'global.json disallows prerelease SDK'

$propsText = [IO.File]::ReadAllText($propsPath, [Text.Encoding]::UTF8)
Assert ($propsText -match '<TargetFramework>net48</TargetFramework>') 'Directory.Build.props targets net48'
Assert ($propsText -match '<PlatformTarget>x64</PlatformTarget>') 'Directory.Build.props targets x64'
Assert ($propsText -match '<Deterministic>true</Deterministic>') 'Directory.Build.props enables Deterministic builds'
Assert ($propsText -match '<EnableDefaultItems>false</EnableDefaultItems>') 'Directory.Build.props disables default items'
Assert ($propsText -match '<DisableImplicitNuGetFallbackFolder>true</DisableImplicitNuGetFallbackFolder>') 'Directory.Build.props disables implicit NuGet fallback folder'
Assert ($propsText -match 'FrameworkPathOverride') 'Directory.Build.props provides FrameworkPathOverride fallback'
foreach ($rule in @('MFH0001', 'MFH0002', 'MFH0003', 'MFH0004', 'MFH0005', 'MFH0006')) {
    Assert ($propsText -match $rule) ('Directory.Build.props escalates ' + $rule + ' as error')
}
Assert ($propsText -notmatch 'PackageReference') 'Directory.Build.props has zero PackageReference'

$slnText = [IO.File]::ReadAllText($slnPath, [Text.Encoding]::UTF8)
$projects = @(
    'tools\HandleLeakAnalyzer\MyFinder.HandleLeakAnalyzer.csproj',
    'build\AtkMouseBattery.csproj',
    'build\AtkBatteryProbe.csproj',
    'build\MyFinderLauncher.csproj',
    'build\MyFinderBtBridge.csproj',
    'build\MyFinderSkinWidget.csproj'
)
foreach ($rel in $projects) {
    $full = Join-Path $root $rel
    Assert (Test-Path -LiteralPath $full -PathType Leaf) ('Project exists: ' + $rel)
    Assert ($slnText.Contains($rel)) ('Solution references: ' + $rel)
    $text = [IO.File]::ReadAllText($full, [Text.Encoding]::UTF8)
    Assert ($text -match '<Project Sdk="Microsoft\.NET\.Sdk">') ($rel + ' is SDK-style')
    Assert ($text -notmatch '<PackageReference\b') ($rel + ' has zero PackageReference')
    Assert ($text -notmatch '(?i)D:\\AIWorkspace|C:\\Users\\') ($rel + ' has no hardcoded personal paths')
}

# Validate every project GUID in the solution configuration section is declared in the Project header section.
$declaredGuids = [regex]::Matches($slnText, 'EndProject|Project\("[^"]+"\)\s*=\s*"[^"]+",\s*"[^"]+",\s*"(\{[0-9A-F-]+\})"') |
    ForEach-Object { $_.Groups[1].Value } | Where-Object { $_ }
$configGuids = [regex]::Matches($slnText, '^\s*(\{[0-9A-F-]+\})\.(?:Debug|Release)\|x64\.', [Text.RegularExpressions.RegexOptions]::Multiline) |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
Assert ($declaredGuids.Count -eq 6) 'Solution declares exactly 6 projects'
foreach ($cg in $configGuids) {
    Assert ($declaredGuids -contains $cg) ('Solution config GUID declared: ' + $cg)
}

$bridgeProj = [IO.File]::ReadAllText((Join-Path $root 'build\MyFinderBtBridge.csproj'), [Text.Encoding]::UTF8)
Assert ($bridgeProj -match '<LangVersion>5</LangVersion>') 'MyFinderBtBridge.csproj keeps LangVersion 5'
Assert ($bridgeProj -match '<DebugType>none</DebugType>') 'MyFinderBtBridge.csproj keeps DebugType none'
Assert ($bridgeProj -match '<DebugSymbols>false</DebugSymbols>') 'MyFinderBtBridge.csproj keeps DebugSymbols false'

$roslynCommonText = [IO.File]::ReadAllText($roslynCommonPath, [Text.Encoding]::UTF8)
Assert ($roslynCommonText -notmatch '(?i)D:\\AIWorkspace|C:\\Users\\') 'Roslyn.Common.ps1 has no hardcoded personal paths'

$ciText = [IO.File]::ReadAllText($ciPath, [Text.Encoding]::UTF8)
Assert ($ciText -match '-BuildEngine\s+sdk') 'ci.yml invokes Build.ps1 with -BuildEngine sdk'

# Part 2: Dynamic Roslyn compile tests for MFH0001-MFH0006 + full-repo zero-warning check
$toolchain = Resolve-DeviceBatteryRoslynToolchain -BuildEngine roslyn -RequireRoslyn
$tempBase = if ($OutputDirectory) { $OutputDirectory } else { [IO.Path]::GetTempPath() }
$workDir = Join-Path $tempBase ('mf-hla-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $workDir -Force | Out-Null

function Invoke-SampleCompile([string]$Name, [string]$Code, [string]$AnalyzerDll, [string]$WorkDir, [pscustomobject]$Tc) {
    $src = Join-Path $WorkDir ($Name + '.cs')
    $out = Join-Path $WorkDir ($Name + '.dll')
    [IO.File]::WriteAllText($src, $Code, (New-Object Text.UTF8Encoding($false)))
    $argsList = @(
        '/nologo', '/target:library', '/langversion:7.3', '/deterministic',
        ('/analyzer:' + $AnalyzerDll),
        '/warnaserror:MFH0001,MFH0002,MFH0003,MFH0004,MFH0005,MFH0006',
        '/r:System.Drawing.dll',
        '/r:System.Windows.Forms.dll',
        ('/out:' + $out),
        $src
    )
    $output = & $Tc.Compiler @argsList 2>&1
    return [pscustomobject]@{
        ExitCode = $LASTEXITCODE
        Output   = ($output | Out-String)
    }
}

try {
    $analyzerDll = Build-DeviceBatteryHandleAnalyzer -ProjectRoot $root -Toolchain $toolchain -OutputDirectory $workDir
    Assert (Test-Path -LiteralPath $analyzerDll -PathType Leaf) 'HandleLeakAnalyzer DLL built cleanly'

    $badCases = @(
        @{
            Name = 'bad_mfh0001_local_brush'
            Rule = 'MFH0001'
            Code = 'using System.Drawing; class T { void M() { var b = new SolidBrush(Color.Red); if (b != null) {} } }'
        },
        @{
            Name = 'bad_mfh0001_pen_inline_brush'
            Rule = 'MFH0001'
            Code = 'using System.Drawing; class T { void M() { using (var p = new Pen(new SolidBrush(Color.Red))) { if (p != null) {} } } }'
        },
        @{
            Name = 'bad_mfh0001_using_order'
            Rule = 'MFH0001'
            Code = 'using System.Drawing; class T { Font F() { return new Font("Arial", 9f); } void M() { StringFormat sf = new StringFormat(); using (var f = F()) using (sf) { if (f != null && sf != null) {} } } }'
        },
        @{
            Name = 'bad_mfh0002_field_no_dispose'
            Rule = 'MFH0002'
            Code = 'using System.Drawing; class T { SolidBrush b = new SolidBrush(Color.Red); void M() { if (b != null) {} } }'
        },
        @{
            Name = 'bad_mfh0003_gethbitmap'
            Rule = 'MFH0003'
            Code = 'using System; using System.Drawing; class T { void M(Bitmap b) { IntPtr h = b.GetHbitmap(); if (h != IntPtr.Zero) {} } }'
        },
        @{
            Name = 'bad_mfh0004_createcompatibledc'
            Rule = 'MFH0004'
            Code = 'using System; using System.Runtime.InteropServices; class T { [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc); void M(IntPtr s) { IntPtr m = CreateCompatibleDC(s); if (m != IntPtr.Zero) {} } }'
        },
        @{
            Name = 'bad_mfh0005_com_unreleased'
            Rule = 'MFH0005'
            Code = 'using System; using System.Runtime.InteropServices; [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDev {} class T { void M() { var c = new MMDev(); if (c != null) {} } }'
        },
        @{
            Name = 'bad_mfh0006_selectobject_unpaired'
            Rule = 'MFH0006'
            Code = 'using System; using System.Runtime.InteropServices; class T { [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj); void M(IntPtr dc, IntPtr obj) { var old = SelectObject(dc, obj); if (old != IntPtr.Zero) {} } }'
        },
        @{
            Name = 'bad_mfh0006_selectobject_discarded'
            Rule = 'MFH0006'
            Code = 'using System; using System.Runtime.InteropServices; class T { [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj); void M(IntPtr dc, IntPtr obj) { SelectObject(dc, obj); var old = SelectObject(dc, obj); if (old != IntPtr.Zero) {} } }'
        }
    )

    foreach ($case in $badCases) {
        $res = Invoke-SampleCompile -Name $case.Name -Code $case.Code -AnalyzerDll $analyzerDll -WorkDir $workDir -Tc $toolchain
        Assert ($res.ExitCode -ne 0 -and $res.Output -match $case.Rule) ($case.Name + ' rejected with ' + $case.Rule + ' (got: ' + $res.Output.Trim() + ')')
    }

    $goodCases = @(
        @{
            Name = 'good_mfh0001_using_order'
            Code = 'using System.Drawing; class T { Font F() { return new Font("Arial", 9f); } void M() { StringFormat sf = new StringFormat(); using (sf) using (var f = F()) { if (f != null && sf != null) {} } } }'
        },
        @{
            Name = 'good_mfh0001_finally'
            Code = 'using System.Drawing; class T { void M() { SolidBrush b = null; try { b = new SolidBrush(Color.Red); } finally { if (b != null) b.Dispose(); } } }'
        },
        @{
            Name = 'good_mfh0002_disposable'
            Code = 'using System; using System.Drawing; class T : IDisposable { SolidBrush b = new SolidBrush(Color.Red); public void Dispose() { if (b != null) b.Dispose(); } }'
        },
        @{
            Name = 'good_mfh0003_finally_and_out'
            Code = 'using System; using System.Drawing; using System.Runtime.InteropServices; class T { [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h); void M(Bitmap b) { IntPtr h = IntPtr.Zero; try { h = b.GetHbitmap(); } finally { if (h != IntPtr.Zero) DeleteObject(h); } } Icon Make(Bitmap b, out IntPtr h) { h = b.GetHicon(); return Icon.FromHandle(h); } }'
        },
        @{
            Name = 'good_mfh0004_dispose_helper'
            Code = 'using System; using System.Runtime.InteropServices; class T : IDisposable { [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc); [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc); IntPtr mem; void Init(IntPtr s) { mem = CreateCompatibleDC(s); } void Cleanup() { if (mem != IntPtr.Zero) { DeleteDC(mem); mem = IntPtr.Zero; } } public void Dispose() { Cleanup(); } }'
        },
        @{
            Name = 'good_mfh0005_release_helper'
            Code = 'using System; using System.Runtime.InteropServices; [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDev {} class T { static void ReleaseCom(object o) { if (o != null) Marshal.ReleaseComObject(o); } void M() { object c = null; try { c = new MMDev(); } finally { ReleaseCom(c); } } }'
        },
        @{
            Name = 'good_mfh0006_paired_restore'
            Code = 'using System; using System.Runtime.InteropServices; class T { [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj); void M(IntPtr dc, IntPtr obj) { IntPtr old = IntPtr.Zero; try { old = SelectObject(dc, obj); } finally { if (old != IntPtr.Zero) SelectObject(dc, old); } } }'
        }
    )

    foreach ($case in $goodCases) {
        $res = Invoke-SampleCompile -Name $case.Name -Code $case.Code -AnalyzerDll $analyzerDll -WorkDir $workDir -Tc $toolchain
        Assert ($res.ExitCode -eq 0 -and $res.Output -notmatch 'MFH000') ($case.Name + ' passed cleanly (got: ' + $res.Output.Trim() + ')')
    }

    # Part 3: Full-repo Roslyn analyzer pass across all 5 executables (0 MFH warnings)
    $asmInfo = Join-Path $workDir 'AsmInfo.cs'
    $release = Read-DeviceBatteryRelease $root
    [IO.File]::WriteAllText($asmInfo, ('[assembly: System.Reflection.AssemblyInformationalVersion("' + $release.version + '")]'), (New-Object Text.UTF8Encoding($false)))

    $mainSources = @(Get-DeviceBatteryCSharpSources $root | ForEach-Object { $_.FullName })
    Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain -AnalyzerPath $analyzerDll -TargetLabel 'AtkMouseBattery-scan' -CscArgs (
        @('/target:winexe', '/platform:x64', '/optimize+', '/nowarn:0649,0414,0169,0219',
          '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:Accessibility.dll',
          '/r:System.Runtime.Serialization.dll', '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll',
          ('/out:' + (Join-Path $workDir 'AtkMouseBattery.exe'))) + $mainSources + @($asmInfo)
    )
    Assert $true 'Main app passes Roslyn handle leak analyzer with 0 MFH warnings'

    $skinSources = @(Get-ChildItem -LiteralPath (Join-Path $root 'plugins\transparent-skin-widget\src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName }) +
                   @(Get-ChildItem -LiteralPath (Join-Path $root 'scripts\src\Shared') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
    Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain -AnalyzerPath $analyzerDll -TargetLabel 'MyFinderSkinWidget-scan' -CscArgs (
        @('/target:winexe', '/platform:x64', '/optimize+', '/nowarn:0649,0414,0169,0219',
          '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Runtime.Serialization.dll',
          ('/out:' + (Join-Path $workDir 'MyFinderSkinWidget.exe'))) + $skinSources + @($asmInfo)
    )
    Assert $true 'Skin widget passes Roslyn handle leak analyzer with 0 MFH warnings'

    Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain -AnalyzerPath $analyzerDll -TargetLabel 'AtkBatteryProbe-scan' -CscArgs @(
        '/target:exe', '/platform:x64', '/optimize+', '/nowarn:0649,0414,0169,0219',
        ('/out:' + (Join-Path $workDir 'AtkBatteryProbe.exe')),
        (Join-Path $root 'scripts\src\Devices\HidBattery.cs'),
        (Join-Path $root 'scripts\src\Devices\Probe.cs'),
        (Join-Path $root 'scripts\src\Devices\Tests.cs')
    )
    Assert $true 'Probe passes Roslyn handle leak analyzer with 0 MFH warnings'

    Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain -AnalyzerPath $analyzerDll -TargetLabel 'MyFinderLauncher-scan' -CscArgs @(
        '/target:winexe', '/platform:x64', '/optimize+', '/nowarn:0649,0414,0169,0219',
        '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
        ('/out:' + (Join-Path $workDir 'MyFinderLauncher.exe')),
        (Join-Path $root 'scripts\launcher\MyFinderLauncher.cs'),
        $asmInfo
    )
    Assert $true 'Launcher passes Roslyn handle leak analyzer with 0 MFH warnings'

    $winRtRef = Join-Path $toolchain.FrameworkDir 'System.Runtime.WindowsRuntime.dll'
    Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain -AnalyzerPath $analyzerDll -TargetLabel 'MyFinderBtBridge-scan' -CscArgs @(
        '/langversion:5', '/target:exe', '/platform:x64', '/optimize+', '/nowarn:0649,0414,0169,0219',
        ('/r:' + $winRtRef), '/r:System.Runtime.Serialization.dll',
        ('/out:' + (Join-Path $workDir 'MyFinderBtBridge.exe')),
        (Join-Path $root 'scripts\bt-bridge\MyFinderBtBridge.cs'),
        $asmInfo
    )
    Assert $true 'Bluetooth bridge passes Roslyn handle leak analyzer with 0 MFH warnings'
} finally {
    if (Test-Path -LiteralPath $workDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ('HandleLeakAnalyzerTests OK: ' + $script:passed + ' assertions passed.')
