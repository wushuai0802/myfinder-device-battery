param([switch]$Detached)
$projectRoot = Split-Path -Parent $PSScriptRoot
$required = @(
    'outputs\AtkMouseBattery.exe',
    'engine\server.py',
    'engine\runtime\python.exe'
)
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $projectRoot $_) -PathType Leaf) })
if ($missing.Count -gt 0) {
    Write-Host '未找到完整运行所需文件（缺失以下关键文件）：'
    foreach ($item in $missing) { Write-Host ('  - ' + $item) }
    Write-Host '• 如从网盘下载：请使用网盘客户端下载【完整版本文件夹】后再整体解压运行，切勿只单独下载 .bat/.ps1/.exe。'
    Write-Host '• 如从源码仓库编译：请先在项目根目录依次运行 scripts\Build.ps1 与 scripts\Build-Backend.ps1 -OutputDirectory .\engine\runtime。'
    exit 1
}
$trayExe = Join-Path $projectRoot 'outputs\AtkMouseBattery.exe'
$trayDir = Split-Path -Parent $trayExe
$hasEnvOverride = @(Get-ChildItem Env:MYFINDER_* -ErrorAction SilentlyContinue).Count -gt 0
$useDetached = ($Detached -or ([Console]::IsInputRedirected -and [Environment]::UserInteractive)) -and -not $hasEnvOverride
if ($useDetached) {
    # Break away from caller Job Objects (e.g. automation shells) so the tray app stays alive after exit.
    $cmdLine = '"' + $trayExe + '" --show --takeover'
    try {
        $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
            CommandLine = $cmdLine
            CurrentDirectory = $trayDir
        } -ErrorAction Stop
        if ($res.ReturnValue -eq 0) { exit 0 }
    } catch {
        Write-Warning ('Detached launch via WMI failed, falling back to Start-Process: ' + $_.Exception.Message)
    }
}
# This is a GUI-subsystem tray application: no console is created. Normal lets
# the user-opened details panel remain visible instead of inheriting Hidden.
Start-Process -FilePath $trayExe -ArgumentList '--show','--takeover' -WorkingDirectory $trayDir -WindowStyle Normal
