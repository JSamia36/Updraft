@echo off
setlocal
cd /d "%~dp0"

set "NEED_SETUP=0"
if not exist ".venv\Scripts\python.exe" set "NEED_SETUP=1"
if not exist "windows-app\FreefallWindows.exe" set "NEED_SETUP=1"

if "%NEED_SETUP%"=="0" (
    set "PYTHONUTF8=1"
    ".venv\Scripts\python.exe" -c "import freefall, faster_whisper, PIL, mss, websockets, uvicorn, mcp, win32api" >nul 2>&1
    if errorlevel 1 set "NEED_SETUP=1"
)

if "%NEED_SETUP%"=="1" (
    title Freefall for Windows - First-Time Setup
    echo Freefall for Windows needs first-time setup ^(or environment repair^).
    echo Running automatic setup...
    echo.
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0windows-app\setup.ps1" -NoLaunch -SkipShortcutsPrompt -NoPause
    if errorlevel 1 (
        echo.
        echo Freefall setup did not complete. Please review the message above.
        pause
        exit /b 1
    )
)

start "" /D "%~dp0" "%~dp0windows-app\FreefallWindows.exe"
exit /b 0
