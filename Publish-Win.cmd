@echo off
setlocal
title ShareUSB - Publish Windows x64

set "publishShell=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
where.exe /q pwsh.exe
if not errorlevel 1 set "publishShell=pwsh.exe"

"%publishShell%" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Publish.ps1" -Runtimes win-x64
set "publishExitCode=%errorlevel%"
if not "%publishExitCode%"=="0" goto failed

echo.
echo Publish succeeded: %~dp0artifacts\publish\win-x64
start "" "%SystemRoot%\explorer.exe" "%~dp0artifacts\publish\win-x64"
exit /b 0

:failed
echo.
echo Publish FAILED. Exit code: %publishExitCode%
pause
exit /b %publishExitCode%
