param(
    [string]$OutputDirectory,
    [ValidateSet('all','core','ui','scripts')][string]$Suite = 'all'
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
# Each test group (build + run) is isolated: a failure is recorded and the next group still runs,
# so one run reports every broken group. Failures are summarised and the script exits non-zero at the end.
$script:testFailures=New-Object System.Collections.Generic.List[string]
function Invoke-TestGroup([string]$Name,[scriptblock]$Body){
    try {
        & $Body
    } catch {
        $script:testFailures.Add($Name+': '+$_.Exception.Message)
        Write-Host ('FAILED group: '+$Name+' - '+$_.Exception.Message)
    }
}
if($Suite -in @('all','core')) {
Invoke-TestGroup 'device pack publication' {
    foreach($hostName in @('powershell.exe','pwsh.exe')){
        if(Get-Command $hostName -ErrorAction SilentlyContinue){
            & $hostName -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Test-PublishDevicePack.ps1')
            if($LASTEXITCODE -ne 0){throw ('Device pack publication tests failed on '+$hostName)}
        }
    }
}
}
if(-not $OutputDirectory){$OutputDirectory=Join-Path $root 'tmp\tests'}
# Resolve against the caller's location before switching to the repository root below.
$OutputDirectory=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force|Out-Null
$isolatedAppData=Join-Path $OutputDirectory 'isolated-appdata'
$isolatedSkinAppData=Join-Path $OutputDirectory 'isolated-skin-appdata'
# Start every run from empty isolated app data. Persisted update state (manifest sequence) from an earlier run
# otherwise trips rollback detection and silently suppresses automatic-check requests (UpdateBadgeTests).
foreach($isolatedDir in @($isolatedAppData,$isolatedSkinAppData)){
    if(Test-Path -LiteralPath $isolatedDir){Remove-Item -LiteralPath $isolatedDir -Recurse -Force}
}
New-Item -ItemType Directory -Path $isolatedAppData -Force|Out-Null
New-Item -ItemType Directory -Path $isolatedSkinAppData -Force|Out-Null
$previousMyFinderDataDir=$env:MYFINDER_DATA_DIR
$previousMyFinderSkinDataDir=$env:MYFINDER_SKIN_DATA_DIR
$env:MYFINDER_DATA_DIR=$isolatedAppData
$env:MYFINDER_SKIN_DATA_DIR=$isolatedSkinAppData
# Tests read repository files (engine catalog, lang packs, built-in skins) relative to the working directory.
Push-Location -LiteralPath $root
try {
if($Suite -in @('all','core','ui')) {
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
. (Join-Path $root 'scripts\Manifest.Common.ps1')
$testRelease=Read-DeviceBatteryRelease $root
$testMetadata=Join-Path $OutputDirectory 'AssemblyInfo.tests.cs'
[IO.File]::WriteAllText($testMetadata,('[assembly:System.Reflection.AssemblyInformationalVersion("'+$testRelease.version+'")]'),(New-Object Text.UTF8Encoding($false)))
$appSources=@(Get-DeviceBatteryCSharpSources $root | ForEach-Object {$_.FullName})
$appSources+=$testMetadata
$appSources+='/define:MYFINDER_TESTS'
$appSources+=@('/reference:System.IO.Compression.dll','/reference:System.IO.Compression.FileSystem.dll')
$appSources+=('/resource:'+(Join-Path $root 'engine\device_pack_schema.json')+',DevicePackSchema')
foreach($res in @(@{Name='SupportConfig';File='support-config.json'},@{Name='SupportWeChatQr';File='wechat-qr.png'})) {
    $resPath=Join-Path (Join-Path $root 'assets\donate') $res.File
    if(Test-Path -LiteralPath $resPath -PathType Leaf){$appSources+=('/resource:'+$resPath+','+$res.Name)}
}
foreach($preview in @(Get-ChildItem -LiteralPath (Join-Path $root 'assets\companions') -Filter '*.png' -File | Sort-Object Name)){
    $appSources+=('/resource:'+$preview.FullName+',CompanionPreview.'+$preview.Name)
}
foreach($preview in @(Get-ChildItem -LiteralPath (Join-Path $root 'assets\themes') -Filter '*.png' -File | Sort-Object Name)){
    $appSources+=('/resource:'+$preview.FullName+',ThemePreview.'+$preview.Name)
}
$menuSources=$appSources
}
$coreRegressions=@('AudioStateRegressionTests','VolumeMixerTests','BatteryHistoryTests','PopupStateRegressionTests','GenericDpiTests','WirelessDpiUiTests','MouseActivityTests','ActivityRefreshTests','NativeIdentityTests','NativeEventBusTests','UnadaptedDiagnosticTests','CardsFeedbackTests','FeedbackFormTests','FeedbackImagesTests','FeedbackRepliesTests','UiFeedbackTests','UiMenusTests','AssetPackArchiveTests')
$uiRegressions=@('SharedUiFoundationTests','MainAppIdleLayoutTests','ThemeTests','PanelDesignTests','ThemedDialogTests','TrayGroupsTests','FamilyUiTests','ControlCenterTests','DesktopWidgetTests','LocalApiTests','TaskbarOverlayTests','BackdropAndMicroAnimTests','WindowsVersionTests','UpdateAnchorTests','UpdateBadgeTests','AdaptationEvidenceTests','FeedbackAgreementTests','MotionTactileTests','GoldenMatrixTests','StressAndHandleGateTests','PeripheralHealthTesterTests')
if($Suite -in @('all','core')) {
Invoke-TestGroup 'DevicePackTests' {
    $packTest=Join-Path $OutputDirectory 'DevicePackTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /define:DEVICE_PACK_TESTS /main:DevicePackTests /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$packTest" $appSources (Join-Path $PSScriptRoot 'DevicePackTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Device pack test build failed.'}
    & $packTest $OutputDirectory $root
    if($LASTEXITCODE -ne 0){throw 'Device pack tests failed.'}
}
Invoke-TestGroup 'UpdateTests' {
    $updateTest=Join-Path $OutputDirectory 'UpdateTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /define:UPDATE_TESTS /main:UpdateTests /reference:System.Runtime.Serialization.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$updateTest" $appSources (Join-Path $PSScriptRoot 'UpdateTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Update test build failed.'}
    & $updateTest $OutputDirectory $root
    if($LASTEXITCODE -ne 0){throw 'Update tests failed.'}
}
Invoke-TestGroup 'LauncherTests' {
    $launcherTest=Join-Path $OutputDirectory 'LauncherTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:LauncherTests /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/out:$launcherTest" (Join-Path $root 'scripts\launcher\MyFinderLauncher.cs') (Join-Path $PSScriptRoot 'LauncherTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Launcher test build failed.'}
    & $launcherTest $OutputDirectory $root
    if($LASTEXITCODE -ne 0){throw 'Launcher tests failed.'}
}
Invoke-TestGroup 'AudioSettingsTests' {
    $test=Join-Path $OutputDirectory 'AudioSettingsTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:AudioSettingsTests /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$test" $appSources (Join-Path $PSScriptRoot 'AudioSettingsTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Audio/settings test build failed.'}
    & $test $OutputDirectory
    if($LASTEXITCODE -ne 0){throw 'Audio/settings tests failed.'}
}
Invoke-TestGroup 'AudioMenuTests' {
    $menuTest=Join-Path $OutputDirectory 'AudioMenuTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:AudioMenuTests /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$menuTest" $menuSources (Join-Path $PSScriptRoot 'AudioMenuTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Audio menu test build failed.'}
    & $menuTest
    if($LASTEXITCODE -ne 0){throw 'Audio menu tests failed.'}
}
Invoke-TestGroup 'UiAndControllerTests' {
    $uiTest=Join-Path $OutputDirectory 'UiAndControllerTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:UiAndControllerTests /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$uiTest" $menuSources (Join-Path $PSScriptRoot 'UiAndControllerTests.cs')
    if($LASTEXITCODE -ne 0){throw 'UI/controller test build failed.'}
    & $uiTest $OutputDirectory
    if($LASTEXITCODE -ne 0){throw 'UI/controller tests failed.'}
}
foreach($regressionName in $coreRegressions) {
    Invoke-TestGroup $regressionName {
        $regression=Join-Path $OutputDirectory ($regressionName+'.exe')
        & $compiler /nologo /target:exe /platform:x64 /optimize+ ("/main:"+$regressionName) /reference:System.Runtime.Serialization.dll `
            /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll ("/out:"+$regression) $menuSources (Join-Path $PSScriptRoot ($regressionName+'.cs'))
        if($LASTEXITCODE -ne 0){throw ($regressionName+' build failed.')}
        & $regression $OutputDirectory
        if($LASTEXITCODE -ne 0){throw ($regressionName+' failed.')}
    }
}
}
if($Suite -in @('all','ui')) {
# The all suite already ran the shared menu/feedback groups in core.
if($Suite -eq 'ui'){$uiRegressions+=@('UiMenusTests','UiFeedbackTests')}
foreach($regressionName in $uiRegressions) {
    Invoke-TestGroup $regressionName {
        $regression=Join-Path $OutputDirectory ($regressionName+'.exe')
        & $compiler /nologo /target:exe /platform:x64 /optimize+ ("/main:"+$regressionName) /reference:System.Runtime.Serialization.dll `
            /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll ("/out:"+$regression) $menuSources (Join-Path $PSScriptRoot ($regressionName+'.cs'))
        if($LASTEXITCODE -ne 0){throw ($regressionName+' build failed.')}
        if($regressionName -eq 'SharedUiFoundationTests'){ & $regression $root }
        else { & $regression $OutputDirectory }
        if($LASTEXITCODE -ne 0){throw ($regressionName+' failed.')}
    }
}
Invoke-TestGroup 'TrayInteractionTests' {
    $trayTest=Join-Path $OutputDirectory 'TrayInteractionTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:TrayInteractionTests /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$trayTest" $menuSources (Join-Path $PSScriptRoot 'TrayInteractionTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Tray interaction test build failed.'}
    & $trayTest
    if($LASTEXITCODE -ne 0){throw 'Tray interaction tests failed.'}
}
Invoke-TestGroup 'WirelessTests' {
    $wirelessTest=Join-Path $OutputDirectory 'WirelessTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:WirelessTests /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$wirelessTest" $menuSources (Join-Path $PSScriptRoot 'WirelessTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Universal battery test build failed.'}
    & $wirelessTest $OutputDirectory
    if($LASTEXITCODE -ne 0){throw 'Universal battery tests failed.'}
}
Invoke-TestGroup 'RuntimeTests' {
    $runtimeTest=Join-Path $OutputDirectory 'RuntimeTests.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /main:RuntimeTests /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll "/out:$runtimeTest" $menuSources (Join-Path $PSScriptRoot 'RuntimeTests.cs')
    if($LASTEXITCODE -ne 0){throw 'Runtime integration test build failed.'}
    & $runtimeTest $OutputDirectory
    if($LASTEXITCODE -ne 0){throw 'Runtime integration tests failed.'}
}
}
if($Suite -in @('all','scripts')) {
$installer=Join-Path $PSScriptRoot 'InstallerTests.ps1'
foreach($hostName in @('powershell.exe','pwsh.exe')){
    if(Get-Command $hostName -ErrorAction SilentlyContinue){
        Invoke-TestGroup ('UpdateInstallerTests on '+$hostName) {
            & $hostName -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'UpdateInstallerTests.ps1') -OutputDirectory $OutputDirectory
            if($LASTEXITCODE -ne 0){throw ('Update installer tests failed on '+$hostName)}
        }
    }
}
Invoke-TestGroup 'Windows PowerShell installer tests' {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -OutputDirectory $OutputDirectory
    if($LASTEXITCODE -ne 0){throw 'Windows PowerShell installer tests failed.'}
}
if(Get-Command pwsh.exe -ErrorAction SilentlyContinue){
    Invoke-TestGroup 'PowerShell 7 installer tests' {
        & pwsh.exe -NoProfile -File $installer -OutputDirectory $OutputDirectory
        if($LASTEXITCODE -ne 0){throw 'PowerShell 7 installer tests failed.'}
    }
}
$samplerTests=Join-Path $PSScriptRoot 'RuntimeSamplerTests.ps1'
Invoke-TestGroup 'Windows PowerShell runtime sampler tests' {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $samplerTests -OutputDirectory (Join-Path $OutputDirectory 'runtime-sampler')
    if($LASTEXITCODE -ne 0){throw 'Windows PowerShell runtime sampler tests failed.'}
}
if(Get-Command pwsh.exe -ErrorAction SilentlyContinue){
    Invoke-TestGroup 'PowerShell 7 runtime sampler tests' {
        & pwsh.exe -NoProfile -File $samplerTests -OutputDirectory (Join-Path $OutputDirectory 'runtime-sampler')
        if($LASTEXITCODE -ne 0){throw 'PowerShell 7 runtime sampler tests failed.'}
    }
}
$installerSpec=Join-Path $PSScriptRoot 'InstallerSpecTests.ps1'
foreach($hostName in @('powershell.exe','pwsh.exe')){
    if(Get-Command $hostName -ErrorAction SilentlyContinue){
        Invoke-TestGroup ('InstallerSpecTests on '+$hostName) {
            & $hostName -NoProfile -ExecutionPolicy Bypass -File $installerSpec
            if($LASTEXITCODE -ne 0){throw ('Installer spec tests failed on '+$hostName)}
        }
    }
}
$handleLeakTests=Join-Path $PSScriptRoot 'HandleLeakAnalyzerTests.ps1'
foreach($hostName in @('powershell.exe','pwsh.exe')){
    if(Get-Command $hostName -ErrorAction SilentlyContinue){
        Invoke-TestGroup ('HandleLeakAnalyzerTests on '+$hostName) {
            & $hostName -NoProfile -ExecutionPolicy Bypass -File $handleLeakTests -OutputDirectory $OutputDirectory
            if($LASTEXITCODE -ne 0){throw ('Handle leak analyzer tests failed on '+$hostName)}
        }
    }
}
}
} finally {
    Pop-Location
    $env:MYFINDER_DATA_DIR=$previousMyFinderDataDir
    $env:MYFINDER_SKIN_DATA_DIR=$previousMyFinderSkinDataDir
}
if($script:testFailures.Count -gt 0){
    Write-Host ''
    Write-Host ('Test run finished with '+$script:testFailures.Count+' failed group(s):')
    foreach($failure in $script:testFailures){Write-Host ('  - '+$failure)}
    throw ('Test run failed: '+$script:testFailures.Count+' group(s).')
}
Write-Host 'All test groups passed.'
