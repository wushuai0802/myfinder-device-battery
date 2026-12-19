@echo off
setlocal
chcp 65001 >nul
if not exist "%~dp0scripts\Uninstall-Startup.ps1" goto missing_files
if not exist "%~dp0scripts\Install.Common.ps1" goto missing_files
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Uninstall-Startup.ps1" %*
if errorlevel 1 goto uninstall_failed
set "_MF_L1=\u5df2\u79fb\u9664\u6240\u9009\u7684\u81ea\u542f\u5feb\u6377\u65b9\u5f0f\uff0c\u7a0b\u5e8f\u6587\u4ef6\u548c\u8bbe\u7f6e\u5747\u5df2\u4fdd\u7559\u3002"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto uninstall_ok_done
echo Selected startup shortcuts removed. Program files and settings were preserved.
:uninstall_ok_done
pause
exit /b 0

:missing_files
set "_MF_L1=\u672a\u627e\u5230\u5b8c\u6574\u5b89\u88c5\u5305\u6587\u4ef6\uff08\u53ef\u80fd\u7f3a\u5c11 scripts\\Uninstall-Startup.ps1 \u6216 scripts\\Install.Common.ps1\uff09\u3002"
set "_MF_L2=\u2022 \u8bf7\u5728\u5b8c\u6574\u89e3\u538b\u540e\u7684\u7248\u672c\u6587\u4ef6\u5939\u4e2d\u8fd0\u884c\u672c\u811a\u672c\uff0c\u5207\u52ff\u53ea\u5355\u72ec\u4e0b\u8f7d\u5355\u4e2a .bat \u6587\u4ef6\uff01"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1','_MF_L2'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto missing_files_done
echo Complete package files were not found (missing scripts\Uninstall-Startup.ps1 or scripts\Install.Common.ps1).
echo Run this script from the fully extracted release folder instead of a single .bat file.
:missing_files_done
pause
exit /b 1

:uninstall_failed
set "_MF_L1=\u79fb\u9664\u81ea\u542f\u5931\u8d25\uff0c\u8bf7\u67e5\u770b\u4e0a\u9762\u7684\u9519\u8bef\u4fe1\u606f\u3002"
powershell.exe -NoProfile -Command "[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false); foreach($k in '_MF_L1'){ [Console]::WriteLine([regex]::Unescape([Environment]::GetEnvironmentVariable($k))) }"
if not errorlevel 1 goto uninstall_failed_done
echo Failed to remove startup entries. Check the error message above.
:uninstall_failed_done
pause
exit /b 1
