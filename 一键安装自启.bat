@echo off
setlocal
chcp 65001 >nul
if not exist "%~dp0outputs\AtkMouseBattery.exe" goto missing_files
if not exist "%~dp0scripts\Install-Startup.ps1" goto missing_files
if not exist "%~dp0engine\server.py" goto missing_files
if not exist "%~dp0engine\runtime\python.exe" goto missing_files
goto install_program

:missing_files
set "_MF_L1=\u672a\u627e\u5230\u5b8c\u6574\u5b89\u88c5\u5305\u6587\u4ef6\uff08\u53ef\u80fd\u7f3a\u5c11 outputs\\AtkMouseBattery.exe\u3001scripts\\Install-Startup.ps1 \u6216 engine\\runtime\\python.exe\uff09\u3002"
set "_MF_L2=\u2022 \u5982\u4ece\u7f51\u76d8\u4e0b\u8f7d\uff1a\u8bf7\u7528\u7f51\u76d8\u5ba2\u6237\u7aef\u4e0b\u8f7d\u3010\u5b8c\u6574\u7248\u672c\u6587\u4ef6\u5939\u3011\u5e76\u5168\u90e8\u89e3\u538b\uff0c\u5207\u52ff\u53ea\u5355\u72ec\u4e0b\u8f7d\u5355\u4e2a .bat \u6587\u4ef6\uff01"
set "_MF_L3=\u2022 \u5982\u4ece\u6e90\u7801\u4ed3\u5e93\u8fd0\u884c\uff1a\u8bf7\u5728\u6839\u76ee\u5f55\u7684 PowerShell \u4e2d\u4f9d\u6b21\u6267\u884c\uff1a"
set "_MF_L4=  1. \u4e0d\u5e26\u53c2\u6570\u8fd0\u884c scripts\\Build.ps1\uff08\u8f93\u51fa\u5230 outputs\\\uff09"
set "_MF_L5=  2. \u8fd0\u884c scripts\\Build-Backend.ps1 -OutputDirectory .\\engine\\runtime"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1','_MF_L2','_MF_L3','_MF_L4','_MF_L5'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto missing_files_done
echo Complete package files were not found (missing outputs\AtkMouseBattery.exe, scripts\Install-Startup.ps1, engine\server.py, or engine\runtime\python.exe).
echo Download and fully extract the complete release folder instead of a single .bat file.
echo If running from source, run scripts\Build.ps1 and then scripts\Build-Backend.ps1 -OutputDirectory .\engine\runtime in PowerShell.
:missing_files_done
pause
exit /b 1

:install_program
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Install-Startup.ps1" -StopRunning -LaunchAfterInstall %*
if errorlevel 1 goto install_failed
set "_MF_L1=\u5df2\u5b89\u88c5\u5230\u56fa\u5b9a\u76ee\u5f55\u5e76\u5df2\u5c1d\u8bd5\u542f\u52a8\u65b0\u7248\uff0c\u4e5f\u53ef\u968f\u65f6\u4ece\u5f00\u59cb\u83dc\u5355\u6253\u5f00 MyFinder \u8bbe\u5907\u7535\u91cf\u3002"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto install_ok_done
echo Installed to the fixed directory and launched. You can also open MyFinder Device Battery from the Start menu.
:install_ok_done
pause
exit /b 0

:install_failed
set "_MF_L1=\u5b89\u88c5\u5931\u8d25\uff0c\u8bf7\u67e5\u770b\u4e0a\u9762\u7684\u9519\u8bef\u4fe1\u606f\u3002"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto install_failed_done
echo Installation failed. Check the error message above.
:install_failed_done
pause
exit /b 1
