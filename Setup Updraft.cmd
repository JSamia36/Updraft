@echo off
setlocal
cd /d "%~dp0"
title Updraft for Windows - Setup

if not exist "%~dp0windows-app\setup.ps1" (
    echo ============================================================
    echo   Please Extract the ZIP Folder First!
    echo ============================================================
    echo.
    echo You opened "Setup Updraft.cmd" from inside the unextracted .zip file.
    echo Right-click Updraft-Windows-Setup.zip, choose "Extract All...",
    echo open the extracted folder, and double-click "Setup Updraft.cmd" there.
    echo.
    pause
    exit /b 1
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0windows-app\setup.ps1" -InstallShortcuts -NoPause %*
if errorlevel 1 (
    echo.
    echo Updraft setup failed. Review the details above ^(and %USERPROFILE%\.freefall\setup.log^).
    pause
    exit /b 1
)
exit /b 0
