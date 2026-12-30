param(
    [string]$OutputDirectory,
    [switch]$SkipTests,
    [ValidateSet('auto', 'sdk', 'roslyn', 'legacy')][string]$BuildEngine = 'auto',
    [switch]$RequireRoslyn
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Manifest.Common.ps1')
. (Join-Path $PSScriptRoot 'Roslyn.Common.ps1')
$release=Read-DeviceBatteryRelease $projectRoot
$expectedAssembly=($release.version.Split('-')[0]+'.0')
if($release.assemblyVersion -cne $expectedAssembly){throw ('release.json assemblyVersion ('+$release.assemblyVersion+') must match version base ('+$expectedAssembly+').')}
$buildOutput = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $projectRoot 'outputs' }
$toolchain = Resolve-DeviceBatteryRoslynToolchain -BuildEngine $BuildEngine -RequireRoslyn:$RequireRoslyn
Write-Host ('BUILD ENGINE: ' + $toolchain.Engine + ' (' + $(if ($toolchain.Engine -eq 'sdk') { $toolchain.Dotnet } else { $toolchain.Compiler }) + ')')
New-Item -ItemType Directory -Path $buildOutput -Force | Out-Null
$tempBuildRoot = Join-Path ([IO.Path]::GetTempPath()) ('myfinder-build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $tempBuildRoot -Force | Out-Null
try {
$analyzerDll = $null
if ($toolchain.Engine -in @('sdk', 'roslyn')) {
    $analyzerDll = Build-DeviceBatteryHandleAnalyzer -ProjectRoot $projectRoot -Toolchain $toolchain -OutputDirectory (Join-Path $tempBuildRoot 'analyzer')
    Write-Host ('HANDLE ANALYZER: ' + $analyzerDll)
}
# lang/*.lang is the single source of UI text; refresh the compiled-in fallback catalogs before compiling.
$localizationGenerator = Join-Path $projectRoot 'tools\generate_localization.py'
$python = Join-Path $projectRoot 'engine\runtime\python.exe'
if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    $pythonCommand = Get-Command python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $pythonCommand) { throw 'Python is required to generate scripts/src/Core/Localization.Generated.cs. Install Python 3 or run scripts/Build-Backend.ps1 first.' }
    $python = $pythonCommand.Source
}
& $python -X utf8 -I -B $localizationGenerator
if ($LASTEXITCODE -ne 0) { throw 'Localization generation failed.' }
$hidSource = Join-Path $PSScriptRoot 'src\Devices\HidBattery.cs'
$probeSource = Join-Path $PSScriptRoot 'src\Devices\Probe.cs'
$testsSource = Join-Path $PSScriptRoot 'src\Devices\Tests.cs'
$iconRelative = 'assets/app-icon.ico'
$iconPath = Join-Path $projectRoot $iconRelative
if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) { throw 'The application icon is missing. Restore assets/app-icon.ico or rebuild it with tools/Build-AppIcon.cjs.' }
$manifestRelative = 'scripts/app.manifest'
$manifestPath = Join-Path $PSScriptRoot 'app.manifest'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'The application DPI manifest is missing. Restore scripts/app.manifest.' }
Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain `
    -ProjectPath (Join-Path $projectRoot 'build\AtkBatteryProbe.csproj') `
    -OutputDirectory $buildOutput `
    -IntermediateDirectory (Join-Path $tempBuildRoot 'obj\AtkBatteryProbe') `
    -AnalyzerPath $analyzerDll `
    -TargetLabel 'Probe' `
    -CscArgs @('/target:exe', '/platform:x64', '/optimize+', '/debug:pdbonly', ('/out:' + (Join-Path $buildOutput 'AtkBatteryProbe.exe')), $hidSource, $probeSource, $testsSource)
$assembly=Join-Path $buildOutput 'AssemblyInfo.generated.cs'
$metadata=@'
using System.Reflection;
[assembly: AssemblyTitle("MyFinder Device Battery")]
[assembly: AssemblyProduct("MyFinder Device Battery")]
[assembly: AssemblyDescription("Local mouse, headset and keyboard battery cards for Windows")]
[assembly: AssemblyVersion("{ASSEMBLY}")]
[assembly: AssemblyFileVersion("{ASSEMBLY}")]
[assembly: AssemblyInformationalVersion("{VERSION}")]
'@
[IO.File]::WriteAllText($assembly,$metadata.Replace('{ASSEMBLY}',$release.assemblyVersion).Replace('{VERSION}',$release.version),(New-Object Text.UTF8Encoding($false)))
$uiSources=@(Get-DeviceBatteryCSharpSources $projectRoot | ForEach-Object {$_.FullName})
$uiSources+=@('/reference:System.IO.Compression.dll','/reference:System.IO.Compression.FileSystem.dll')
$uiSources+=('/resource:'+(Join-Path $projectRoot 'engine\device_pack_schema.json')+',DevicePackSchema')
$donateDir = Join-Path $projectRoot 'assets\donate'
$donateResources = @(
    @{ Name='SupportConfig'; File='support-config.json' },
    @{ Name='SupportWeChatQr'; File='wechat-qr.png' }
)
$donateExtraSources = @()
foreach ($res in $donateResources) {
    $resPath = Join-Path $donateDir $res.File
    if (Test-Path -LiteralPath $resPath -PathType Leaf) {
        $uiSources += ('/resource:' + $resPath + ',' + $res.Name)
        $donateExtraSources += [pscustomobject]@{
            path = ('assets/donate/' + $res.File)
            sha256 = (Get-FileHash -LiteralPath $resPath -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
}
# Companion previews are rendered from the plugin's own drawing code by tools/Render-CompanionPreviews.ps1.
$companionPreviews = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'assets\companions') -Filter '*.png' -File | Sort-Object Name)
if ($companionPreviews.Count -ne 32) { throw ('Expected 32 companion preview images in assets/companions, found ' + $companionPreviews.Count + '. Run tools/Render-CompanionPreviews.ps1.') }
foreach ($preview in $companionPreviews) {
    $uiSources += ('/resource:' + $preview.FullName + ',CompanionPreview.' + $preview.Name)
    $donateExtraSources += [pscustomobject]@{path=('assets/companions/' + $preview.Name);sha256=(Get-FileHash -LiteralPath $preview.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
}
$themePreviews = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'assets\themes') -Filter '*.png' -File | Sort-Object Name)
if ($themePreviews.Count -ne 12) { throw ('Expected 12 theme previews in assets/themes, found ' + $themePreviews.Count + '. Run tools/Render-ThemePreviews.ps1.') }
foreach ($preview in $themePreviews) {
    $uiSources += ('/resource:' + $preview.FullName + ',ThemePreview.' + $preview.Name)
    $donateExtraSources += [pscustomobject]@{path=('assets/themes/' + $preview.Name);sha256=(Get-FileHash -LiteralPath $preview.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
}
$trayArgs = @('/target:winexe', '/platform:x64', '/optimize+', '/debug:pdbonly', ('/win32icon:' + $iconPath), ('/win32manifest:' + $manifestPath), '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:Accessibility.dll', '/reference:System.Runtime.Serialization.dll', ('/out:' + (Join-Path $buildOutput 'AtkMouseBattery.exe'))) + $uiSources + @($assembly)
Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain `
    -ProjectPath (Join-Path $projectRoot 'build\AtkMouseBattery.csproj') `
    -OutputDirectory $buildOutput `
    -IntermediateDirectory (Join-Path $tempBuildRoot 'obj\AtkMouseBattery') `
    -AnalyzerPath $analyzerDll `
    -AssemblyInfoPath $assembly `
    -TargetLabel 'Tray' `
    -CscArgs $trayArgs
$launcherSource = Join-Path $PSScriptRoot 'launcher\MyFinderLauncher.cs'
if (-not (Test-Path -LiteralPath $launcherSource -PathType Leaf)) { throw 'The root brand launcher source scripts/launcher/MyFinderLauncher.cs is missing.' }
$launcherName = Get-DeviceBatteryLauncherName
Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain `
    -ProjectPath (Join-Path $projectRoot 'build\MyFinderLauncher.csproj') `
    -OutputDirectory $buildOutput `
    -IntermediateDirectory (Join-Path $tempBuildRoot 'obj\MyFinderLauncher') `
    -AnalyzerPath $analyzerDll `
    -AssemblyInfoPath $assembly `
    -TargetLabel 'Brand launcher' `
    -CscArgs @('/target:winexe', '/platform:x64', '/optimize+', '/debug:pdbonly', ('/win32icon:' + $iconPath), ('/win32manifest:' + $manifestPath), '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', ('/out:' + (Join-Path $buildOutput $launcherName)), $launcherSource, $assembly)
$bridgeSource = Join-Path $PSScriptRoot 'bt-bridge\MyFinderBtBridge.cs'
$bridge = Join-Path $buildOutput 'MyFinderBtBridge.exe'
$winRtRef = Join-Path $toolchain.FrameworkDir 'System.Runtime.WindowsRuntime.dll'
Invoke-DeviceBatteryRoslynBuild -Toolchain $toolchain `
    -ProjectPath (Join-Path $projectRoot 'build\MyFinderBtBridge.csproj') `
    -OutputDirectory $buildOutput `
    -IntermediateDirectory (Join-Path $tempBuildRoot 'obj\MyFinderBtBridge') `
    -AnalyzerPath $analyzerDll `
    -AssemblyInfoPath $assembly `
    -TargetLabel 'Bluetooth bridge' `
    -CscArgs @('/langversion:5', '/target:exe', '/platform:x64', '/optimize+', ('/reference:' + $winRtRef), '/reference:System.Runtime.Serialization.dll', ('/out:' + $bridge), $bridgeSource, $assembly)
if ((Get-Item -LiteralPath $bridge).Length -ge 40000) { throw ('Bluetooth bridge exceeds the 40 KB budget (' + (Get-Item -LiteralPath $bridge).Length + ' bytes).') }
& $bridge --self-test
if ($LASTEXITCODE -ne 0) { throw 'Bluetooth bridge offline self-test failed.' }
& (Join-Path $buildOutput 'AtkBatteryProbe.exe') --self-test
if ($LASTEXITCODE -ne 0) { throw 'Offline tests failed.' }
& (Join-Path $buildOutput 'AtkMouseBattery.exe') --preview $buildOutput
if ($LASTEXITCODE -ne 0) { throw 'Appearance preview failed.' }
$skinPluginBuild = Join-Path $projectRoot 'plugins\transparent-skin-widget\build.ps1'
$skinPluginOut = Join-Path $buildOutput 'plugins\transparent-skin-widget'
if (Test-Path -LiteralPath $skinPluginBuild -PathType Leaf) {
    $skinBuildParams = @{
        OutputDirectory = $skinPluginOut
        BuildEngine     = $toolchain.Engine
    }
    if ($analyzerDll) { $skinBuildParams['AnalyzerPath'] = $analyzerDll }
    & $skinPluginBuild @skinBuildParams
    if ($LASTEXITCODE -ne 0) { throw 'Transparent skin widget plugin build or tests failed.' }
}
} finally {
    if (Test-Path -LiteralPath $tempBuildRoot) {
        Remove-Item -LiteralPath $tempBuildRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
if (-not $SkipTests) {
    & (Join-Path $projectRoot 'tests\Run.ps1') -OutputDirectory (Join-Path $buildOutput 'tests')
    if(-not $?){throw 'Regression checks failed.'}
}
$builtFiles = @('AtkMouseBattery.exe','AtkBatteryProbe.exe',$launcherName,'MyFinderBtBridge.exe')
$extraSources = @($donateExtraSources) + @([pscustomobject]@{
    path = 'scripts/launcher/MyFinderLauncher.cs'
    sha256 = (Get-FileHash -LiteralPath $launcherSource -Algorithm SHA256).Hash.ToLowerInvariant()
},[pscustomobject]@{
    path = 'scripts/bt-bridge/MyFinderBtBridge.cs'
    sha256 = (Get-FileHash -LiteralPath $bridgeSource -Algorithm SHA256).Hash.ToLowerInvariant()
},[pscustomobject]@{
    path = 'scripts/Roslyn.Common.ps1'
    sha256 = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'Roslyn.Common.ps1') -Algorithm SHA256).Hash.ToLowerInvariant()
},[pscustomobject]@{
    path = 'tools/HandleLeakAnalyzer/HandleLeakAnalyzer.cs'
    sha256 = (Get-FileHash -LiteralPath (Join-Path $projectRoot 'tools\HandleLeakAnalyzer\HandleLeakAnalyzer.cs') -Algorithm SHA256).Hash.ToLowerInvariant()
})
if (Test-Path -LiteralPath (Join-Path $skinPluginOut 'MyFinderSkinWidget.exe') -PathType Leaf) {
    $builtFiles += 'plugins/transparent-skin-widget/MyFinderSkinWidget.exe'
    $pluginRoot = Join-Path $projectRoot 'plugins\transparent-skin-widget'
    foreach ($sub in @('src','skins','assets/defaults')) {
        $subDir = Join-Path $pluginRoot $sub
        if (Test-Path -LiteralPath $subDir -PathType Container) {
            foreach ($f in (Get-ChildItem -LiteralPath $subDir -File | Sort-Object Name)) {
                $rel = ('plugins/transparent-skin-widget/' + $sub + '/' + $f.Name)
                $extraSources += [pscustomobject]@{path=$rel;sha256=(Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
            }
        }
    }
}
foreach ($f in @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'lang') -Filter '*.lang' -File | Sort-Object Name) + @(Get-Item -LiteralPath $localizationGenerator)) {
    $extraSources += [pscustomobject]@{path=($f.Directory.Name + '/' + $f.Name);sha256=(Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
}
# Pin the loose, shared UI artwork to this build without embedding it in either executable.
$uiAssetDir = Join-Path $projectRoot 'assets\ui-v2'
$uiManifest = Get-Item -LiteralPath (Join-Path $uiAssetDir 'manifest.json') -ErrorAction Stop
$uiImages = @(Get-ChildItem -LiteralPath $uiAssetDir -File | Where-Object { $_.Extension -in @('.png','.jpg') } | Sort-Object Name)
if ($uiImages.Count -ne (Get-Content -LiteralPath $uiManifest.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).totals.fileCount) {
    throw 'UI image count does not match assets/ui-v2/manifest.json.'
}
foreach ($f in @($uiManifest) + $uiImages) {
    $extraSources += [pscustomobject]@{path=('assets/ui-v2/' + $f.Name);sha256=(Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
}
$projectRootFull=[IO.Path]::GetFullPath($projectRoot).TrimEnd([char]92,[char]47)
$buildInfo=[ordered]@{schema=2;version=$release.version;releaseSha256=(Get-FileHash -LiteralPath (Join-Path $projectRoot 'release.json') -Algorithm SHA256).Hash.ToLowerInvariant();
    files=@($builtFiles | ForEach-Object {[pscustomobject]@{path=$_;sha256=(Get-FileHash -LiteralPath (Join-Path $buildOutput ($_.Replace('/','\'))) -Algorithm SHA256).Hash.ToLowerInvariant()}});
    sources=@(Get-DeviceBatteryCSharpSources $projectRoot -IncludeStandalone | ForEach-Object {[pscustomobject]@{path=$_.FullName.Substring($projectRootFull.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}})+@([pscustomobject]@{path=$iconRelative;sha256=(Get-FileHash -LiteralPath $iconPath -Algorithm SHA256).Hash.ToLowerInvariant()},[pscustomobject]@{path=$manifestRelative;sha256=(Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()},[pscustomobject]@{path='engine/device_pack_schema.json';sha256=(Get-FileHash -LiteralPath (Join-Path $projectRoot 'engine\device_pack_schema.json') -Algorithm SHA256).Hash.ToLowerInvariant()})+$extraSources}
[IO.File]::WriteAllText((Join-Path $buildOutput 'build-info.json'),($buildInfo | ConvertTo-Json -Depth 6),(New-Object Text.UTF8Encoding($false)))
