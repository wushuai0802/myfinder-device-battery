@echo off
setlocal
chcp 65001 >nul
if not exist "%~dp0outputs\AtkMouseBattery.exe" goto missing_files
if not exist "%~dp0scripts\Install-Startup.ps1" goto missing_files
if not exist "%~dp0engine\server.py" goto missing_files
if not exist "%~dp0engine\runtime\python.exe" goto missing_files
goto install_program

:missing_files
echo 未找到完整安装包文件（可能缺少 outputs\AtkMouseBattery.exe、scripts\Install-Startup.ps1 或 engine\runtime\python.exe）。
echo • 如从网盘下载：请用网盘客户端下载【完整版本文件夹】并全部解压，切勿只单独下载单个 .bat 文件！
echo • 如从源码仓库运行：请在根目录的 PowerShell 中依次执行：
echo   1. 不带参数运行 scripts\Build.ps1（输出到 outputs\）
echo   2. 运行 scripts\Build-Backend.ps1 -OutputDirectory .\engine\runtime
pause
exit /b 1

:install_program
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Install-Startup.ps1" -StopRunning -LaunchAfterInstall %*
if errorlevel 1 (
    echo 安装失败，请查看上面的错误信息。
    pause
    exit /b 1
)
echo 已安装到固定目录并已尝试启动新版，也可随时从开始菜单打开 MyFinder 设备电量。
pause
