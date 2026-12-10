@echo off
if not exist "%~dp0outputs\AtkMouseBattery.exe" goto missing_files
if not exist "%~dp0engine\server.py" goto missing_files
if not exist "%~dp0engine\runtime\python.exe" goto missing_files
start "" "%~dp0outputs\AtkMouseBattery.exe" --show --takeover
exit /b 0

:missing_files
chcp 65001 >nul
echo 未找到完整程序文件（可能缺少 outputs\AtkMouseBattery.exe 或 engine\runtime\python.exe）。
echo • 如从网盘下载：请用网盘客户端下载【完整版本文件夹】并全部解压，切勿只单独下载单个启动脚本或 .exe！
echo • 如从源码仓库运行：请在根目录的 PowerShell 中依次执行：
echo   1. 不带参数运行 scripts\Build.ps1（输出到 outputs\）
echo   2. 运行 scripts\Build-Backend.ps1 -OutputDirectory .\engine\runtime
pause
exit /b 1
