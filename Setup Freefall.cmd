@echo off
setlocal
cd /d "%~dp0"
title Freefall for Windows - Setup

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0windows-app\setup.ps1" -InstallShortcuts -NoPause %*
if errorlevel 1 (
    echo.
    echo Freefall setup failed. Review the details above and try again.
    pause
    exit /b 1
)
exit /b 0
