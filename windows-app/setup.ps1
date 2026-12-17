<#
.SYNOPSIS
    Zero-friction Windows 10/11 installer and environment repair tool for Updraft for Windows.

.DESCRIPTION
    1. Unblocks extracted files (Mark-of-the-Web) so Windows does not block scripts or DLLs.
    2. Verifies .venv\Scripts\python.exe with a real runtime import health check; if missing or
       broken (e.g., copied from another PC), rebuilds .venv using uv or Python 3.11+ (automatically
       bootstrapping no-admin uv if neither is installed) and installs Updraft + Windows voice deps.
    3. Builds windows-app\FreefallWindows.exe via windows-app\build.ps1 only if missing.
    4. Optionally creates Desktop & Start Menu shortcuts ("Updraft.lnk") and launches Updraft for Windows.
#>
[CmdletBinding()]
param(
    [switch]$InstallShortcuts,
    [switch]$ForceReinstall,
    [switch]$NoLaunch,
    [switch]$SkipShortcutsPrompt,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$venvDir = Join-Path $repoRoot '.venv'
$venvPython = Join-Path $venvDir 'Scripts\python.exe'
$reqWindows = Join-Path $repoRoot 'requirements-windows.txt'
$exePath = Join-Path $scriptDir 'FreefallWindows.exe'
$buildScript = Join-Path $scriptDir 'build.ps1'

function Test-IsInteractive {
    try {
        return ([Environment]::UserInteractive -and -not [Console]::IsInputRedirected)
    }
    catch {
        return $false
    }
}

function Invoke-NativeCapture {
    param(
        [string]$FilePath,
        [string[]]$Arguments
    )
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $FilePath @Arguments 2>&1
        $code = $LASTEXITCODE
        return @{
            ExitCode = $code
            Output   = ($output | ForEach-Object { "$_" }) -join "`n"
        }
    }
    catch {
        return @{
            ExitCode = 1
            Output   = $_.Exception.Message
        }
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
}

function Invoke-NativeStreaming {
    param(
        [string]$FilePath,
        [string[]]$Arguments
    )
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $FilePath @Arguments
        return $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
}

$setupLogDir = Join-Path $env:USERPROFILE '.freefall'
$setupLogPath = Join-Path $setupLogDir 'setup.log'
try {
    if (-not (Test-Path -LiteralPath $setupLogDir)) {
        New-Item -ItemType Directory -Path $setupLogDir -Force | Out-Null
    }
    Start-Transcript -Path $setupLogPath -Force | Out-Null
} catch {}

function Test-VenvHealth {
    param([string]$PythonExe)
    if (-not (Test-Path -LiteralPath $PythonExe)) {
        return $false
    }
    $prevUtf8 = $env:PYTHONUTF8
    $env:PYTHONUTF8 = '1'
    try {
        $checkCode = "import sys; assert (3, 11) <= sys.version_info < (3, 14); import freefall, faster_whisper, edge_tts, PIL, mss, websockets, uvicorn, mcp, win32api; print('FREEFALL_VENV_OK')"
        $res = Invoke-NativeCapture -FilePath $PythonExe -Arguments @('-c', $checkCode)
        return ($res.ExitCode -eq 0 -and $res.Output -match 'FREEFALL_VENV_OK')
    }
    finally {
        $env:PYTHONUTF8 = $prevUtf8
    }
}

function Find-UvExe {
    $candidates = New-Object System.Collections.Generic.List[string]
    $cmd = Get-Command uv.exe -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { [void]$candidates.Add($cmd.Source) }
    $cmd2 = Get-Command uv -ErrorAction SilentlyContinue
    if ($cmd2 -and $cmd2.Source) { [void]$candidates.Add($cmd2.Source) }

    $known = @(
        (Join-Path $env:USERPROFILE '.local\bin\uv.exe'),
        (Join-Path $env:USERPROFILE '.cargo\bin\uv.exe'),
        (Join-Path $env:LOCALAPPDATA 'uv\uv.exe')
    )
    foreach ($k in $known) {
        if (-not [string]::IsNullOrWhiteSpace($k)) {
            [void]$candidates.Add($k)
        }
    }

    $seen = @{}
    foreach ($c in $candidates) {
        if ($seen.ContainsKey($c)) { continue }
        $seen[$c] = $true
        if (Test-Path -LiteralPath $c) {
            $res = Invoke-NativeCapture -FilePath $c -Arguments @('--version')
            if ($res.ExitCode -eq 0) {
                return $c
            }
        }
    }
    return $null
}

function Test-SystemPythonCandidate {
    param(
        [string]$ExePath,
        [string[]]$PrefixArgs
    )
    if ([string]::IsNullOrWhiteSpace($ExePath)) { return $null }

    $argsList = @()
    if ($PrefixArgs) { $argsList += $PrefixArgs }
    # Restrict to Python 3.11-3.13 so prebuilt binary wheels (onnxruntime, pywin32, faster-whisper) always exist.
    $argsList += @('-c', "import sys, venv; assert (3, 11) <= sys.version_info < (3, 14); print('FREEFALL_PY_OK:' + sys.executable)")

    $res = Invoke-NativeCapture -FilePath $ExePath -Arguments $argsList
    if ($res.ExitCode -ne 0) { return $null }

    $markerLine = ($res.Output -split "`r?`n") | Where-Object { $_ -like 'FREEFALL_PY_OK:*' } | Select-Object -Last 1
    if (-not $markerLine) { return $null }
    $resolved = $markerLine.Substring('FREEFALL_PY_OK:'.Length).Trim()
    if (-not [string]::IsNullOrWhiteSpace($resolved) -and (Test-Path -LiteralPath $resolved)) {
        return $resolved
    }
    return $null
}

function Find-SystemPython {
    # 1. Try Windows py launcher first (preferring 3.13, 3.12, 3.11, then latest 3.x)
    $pyCmd = Get-Command py.exe -ErrorAction SilentlyContinue
    if ($pyCmd -and $pyCmd.Source) {
        foreach ($verFlag in @('-3.13', '-3.12', '-3.11', '-3')) {
            $found = Test-SystemPythonCandidate -ExePath $pyCmd.Source -PrefixArgs @($verFlag)
            if ($found) { return $found }
        }
    }

    # 2. Try python / python3 on PATH (excluding Windows Store stub aliases)
    foreach ($name in @('python.exe', 'python3.exe')) {
        $cmds = Get-Command $name -All -ErrorAction SilentlyContinue
        foreach ($c in $cmds) {
            if ($c -and $c.Source) {
                $found = Test-SystemPythonCandidate -ExePath $c.Source -PrefixArgs @()
                if ($found) { return $found }
            }
        }
    }

    # 3. Try common per-user / per-machine Python 3.11+ install directories
    $roots = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Python'),
        'C:\Python313',
        'C:\Python312',
        'C:\Python311'
    )
    foreach ($r in $roots) {
        if (-not (Test-Path -LiteralPath $r)) { continue }
        $direct = Join-Path $r 'python.exe'
        if (Test-Path -LiteralPath $direct) {
            $found = Test-SystemPythonCandidate -ExePath $direct -PrefixArgs @()
            if ($found) { return $found }
        }
        $subDirs = Get-ChildItem -LiteralPath $r -Directory -Filter 'Python3*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending
        foreach ($d in $subDirs) {
            $cand = Join-Path $d.FullName 'python.exe'
            if (Test-Path -LiteralPath $cand) {
                $found = Test-SystemPythonCandidate -ExePath $cand -PrefixArgs @()
                if ($found) { return $found }
            }
        }
    }

    return $null
}

function Install-UvBootstrap {
    Write-Host '  No uv or compatible Python 3.11-3.13 found on this PC.'
    Write-Host '  Installing uv (fast, no-admin Python manager from https://astral.sh/uv)...'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $bootstrapErr = $null
    try {
        $installScript = Invoke-RestMethod -Uri 'https://astral.sh/uv/install.ps1'
        if ([string]::IsNullOrWhiteSpace($installScript)) {
            throw 'Downloaded uv installer script was empty.'
        }
        Invoke-Expression $installScript
    }
    catch {
        $bootstrapErr = $_.Exception.Message
        Write-Host "  Direct uv script failed ($bootstrapErr); trying winget fallback..." -ForegroundColor Yellow
        $wingetCmd = Get-Command winget.exe -ErrorAction SilentlyContinue
        if ($wingetCmd -and $wingetCmd.Source) {
            [void](Invoke-NativeStreaming -FilePath $wingetCmd.Source -Arguments @('install', '-e', '--id', 'astral-sh.uv', '--accept-package-agreements', '--accept-source-agreements', '--silent'))
        }
    }

    $localBin = Join-Path $env:USERPROFILE '.local\bin'
    $cargoBin = Join-Path $env:USERPROFILE '.cargo\bin'
    $wingetLinks = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links'
    foreach ($dir in @($localBin, $cargoBin, $wingetLinks)) {
        if ((Test-Path -LiteralPath $dir) -and ($env:PATH -notlike "*$dir*")) {
            $env:PATH = "$dir;$env:PATH"
        }
    }

    $uvExe = Find-UvExe
    if (-not $uvExe) {
        $extra = if ($bootstrapErr) { " ($bootstrapErr)" } else { '' }
        throw "uv installation did not succeed$extra. Please install Python 3.13 from https://www.python.org/downloads/ (check 'Add python.exe to PATH') and re-run Setup Updraft.cmd."
    }
    return $uvExe
}

function Install-FreefallShortcuts {
    param(
        [string]$ExePath,
        [string]$WorkingDir
    )
    $desktopDir = [Environment]::GetFolderPath('Desktop')
    $startMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    if (-not (Test-Path -LiteralPath $startMenuPrograms)) {
        New-Item -ItemType Directory -Path $startMenuPrograms -Force | Out-Null
    }

    $shortcutTargets = @(
        (Join-Path $desktopDir 'Updraft.lnk'),
        (Join-Path $startMenuPrograms 'Updraft.lnk')
    )

    $customIcon = Join-Path $env:USERPROFILE '.freefall\freefall.ico'
    $bundledIcon = Join-Path (Split-Path -Parent $ExePath) 'freefall.ico'
    $iconLocation = "$ExePath,0"
    if (Test-Path -LiteralPath $customIcon) {
        $iconLocation = "$customIcon,0"
    }
    elseif (Test-Path -LiteralPath $bundledIcon) {
        $iconLocation = "$bundledIcon,0"
    }

    $wshShell = New-Object -ComObject WScript.Shell
    try {
        foreach ($lnkPath in $shortcutTargets) {
            $shortcut = $wshShell.CreateShortcut($lnkPath)
            $shortcut.TargetPath = $ExePath
            $shortcut.WorkingDirectory = $WorkingDir
            $shortcut.WindowStyle = 1
            $shortcut.Description = 'Updraft for Windows - Talk, it clicks or explains on screen'
            $shortcut.IconLocation = $iconLocation
            $shortcut.Save()
            Write-Host "  Created shortcut: $lnkPath"
        }
    }
    finally {
        if ($null -ne $wshShell) {
            [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($wshShell)
        }
    }
}

try {
    Write-Host '============================================================'
    Write-Host '  Updraft for Windows - Setup'
    Write-Host '============================================================'
    Write-Host "Folder: $repoRoot"
    Write-Host ''

    # Step 1: Unblock extracted files (Mark-of-the-Web)
    Write-Host '[1/4] Unblocking extracted files...'
    $unblockCount = 0
    $filesToUnblock = Get-ChildItem -LiteralPath $repoRoot -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.FullName -notlike '*\.git\*' -and
            $_.FullName -notlike '*\.venv\*' -and
            $_.FullName -notlike '*\.scratch\*' -and
            $_.FullName -notlike '*\archive\*' -and
            $_.FullName -notlike '*\dist\*'
        }
    foreach ($f in $filesToUnblock) {
        try {
            Unblock-File -LiteralPath $f.FullName -ErrorAction SilentlyContinue
            $unblockCount++
        }
        catch {
            # Ignore non-NTFS or already unblocked files
        }
    }
    Write-Host "  Checked $unblockCount files."

    # Step 2: Check / provision Python .venv
    Write-Host '[2/4] Checking Python runtime (.venv)...'
    $venvHealthy = $false
    if (-not $ForceReinstall) {
        $venvHealthy = Test-VenvHealth -PythonExe $venvPython
    }

    if ($venvHealthy) {
        Write-Host '  Existing .venv passed runtime health check.'
    }
    else {
        if ($ForceReinstall) {
            Write-Host '  -ForceReinstall specified: rebuilding .venv...'
        }
        elseif (Test-Path -LiteralPath $venvDir) {
            Write-Host '  Existing .venv is incomplete or from another PC; rebuilding cleanly...'
        }
        else {
            Write-Host '  No .venv found; setting up Python runtime and voice dependencies...'
        }

        if (Test-Path -LiteralPath $venvDir) {
            Remove-Item -LiteralPath $venvDir -Recurse -Force
        }

        $uvExe = Find-UvExe
        $sysPython = $null
        if ($uvExe) {
            Write-Host "  Using uv: $uvExe"
        }
        else {
            $sysPython = Find-SystemPython
            if ($sysPython) {
                Write-Host "  Using system Python: $sysPython"
            }
            else {
                $uvExe = Install-UvBootstrap
                Write-Host "  Installed uv: $uvExe"
            }
        }

        $installedOk = $false
        if ($sysPython -and -not $uvExe) {
            Write-Host '  Creating virtual environment (.venv)...'
            $venvCode = Invoke-NativeStreaming -FilePath $sysPython -Arguments @('-m', 'venv', $venvDir)
            if ($venvCode -eq 0 -and (Test-Path -LiteralPath $venvPython)) {
                $pipCheck = Invoke-NativeCapture -FilePath $venvPython -Arguments @('-m', 'pip', '--version')
                if ($pipCheck.ExitCode -ne 0) {
                    Write-Host '  Bootstrapping pip inside .venv...'
                    [void](Invoke-NativeStreaming -FilePath $venvPython -Arguments @('-m', 'ensurepip', '--upgrade'))
                }

                Write-Host '  Installing Updraft and Windows voice/runtime dependencies (this may take 1-3 minutes on first run)...'
                $pipArgs = @('-m', 'pip', 'install', '--disable-pip-version-check', '-e', $repoRoot)
                if (Test-Path -LiteralPath $reqWindows) {
                    $pipArgs += @('-r', $reqWindows)
                }
                $instCode = Invoke-NativeStreaming -FilePath $venvPython -Arguments $pipArgs
                if ($instCode -eq 0) {
                    $installedOk = $true
                }
                else {
                    Write-Host "  System Python pip install failed (exit code $instCode); switching automatically to uv + standalone Python 3.13..." -ForegroundColor Yellow
                    if (Test-Path -LiteralPath $venvDir) {
                        Remove-Item -LiteralPath $venvDir -Recurse -Force
                    }
                    $uvExe = Install-UvBootstrap
                }
            }
            else {
                Write-Host "  System Python venv creation failed (exit code $venvCode); switching automatically to uv + standalone Python 3.13..." -ForegroundColor Yellow
                if (Test-Path -LiteralPath $venvDir) {
                    Remove-Item -LiteralPath $venvDir -Recurse -Force
                }
                $uvExe = Install-UvBootstrap
            }
        }

        if (-not $installedOk -and $uvExe) {
            Write-Host '  Creating virtual environment (.venv) with standalone Python 3.13...'
            $venvCode = Invoke-NativeStreaming -FilePath $uvExe -Arguments @('venv', '--python', '3.13', $venvDir)
            if ($venvCode -ne 0) {
                Write-Host '  Python 3.13 unavailable; falling back to Python 3.12...'
                $venvCode = Invoke-NativeStreaming -FilePath $uvExe -Arguments @('venv', '--python', '3.12', $venvDir)
            }
            if ($venvCode -ne 0 -or -not (Test-Path -LiteralPath $venvPython)) {
                throw "Failed to create .venv with uv (exit code $venvCode)."
            }

            Write-Host '  Installing Updraft and Windows voice/runtime dependencies (this may take 1-2 minutes on first run)...'
            $installArgs = @('pip', 'install', '--python', $venvPython, '-e', $repoRoot)
            if (Test-Path -LiteralPath $reqWindows) {
                $installArgs += @('-r', $reqWindows)
            }
            $instCode = Invoke-NativeStreaming -FilePath $uvExe -Arguments $installArgs
            if ($instCode -ne 0) {
                throw "uv pip install failed with exit code $instCode."
            }
            $installedOk = $true
        }

        if (-not $installedOk) {
            throw 'Could not provision Python 3.11-3.13 virtual environment.'
        }

        Write-Host '  Verifying installed runtime imports...'
        if (-not (Test-VenvHealth -PythonExe $venvPython)) {
            $diag = Invoke-NativeCapture -FilePath $venvPython -Arguments @('-c', "import freefall, faster_whisper, edge_tts, PIL, mss, websockets, uvicorn, mcp, win32api; print('FREEFALL_VENV_OK')")
            throw "Python runtime health check failed after installation.`n$($diag.Output)"
        }
        Write-Host '  Python runtime (.venv) is healthy and ready.'
    }

    # Step 3: Ensure FreefallWindows.exe exists
    Write-Host '[3/4] Checking FreefallWindows.exe...'
    if (Test-Path -LiteralPath $exePath) {
        Write-Host "  Found $exePath"
    }
    else {
        if (-not (Test-Path -LiteralPath $buildScript)) {
            throw "FreefallWindows.exe is missing and build script was not found: $buildScript"
        }
        Write-Host '  FreefallWindows.exe not found; compiling via windows-app\build.ps1...'
        & $buildScript
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exePath)) {
            throw 'Failed to build windows-app\FreefallWindows.exe.'
        }
    }

    # Step 4: Shortcuts & launch
    Write-Host '[4/4] Finalizing shortcuts & launch...'
    $doShortcuts = $false
    if ($InstallShortcuts) {
        $doShortcuts = $true
    }
    elseif (-not $SkipShortcutsPrompt -and (Test-IsInteractive)) {
        $answer = Read-Host 'Create Desktop and Start Menu shortcuts for Updraft? [Y/n]'
        if ([string]::IsNullOrWhiteSpace($answer) -or $answer.Trim().ToLowerInvariant().StartsWith('y')) {
            $doShortcuts = $true
        }
    }

    if ($doShortcuts) {
        Install-FreefallShortcuts -ExePath $exePath -WorkingDir $repoRoot
    }
    else {
        Write-Host '  Skipping shortcut creation.'
    }

    Write-Host ''
    Write-Host 'Setup complete! Updraft for Windows is ready.'
    if (-not $NoLaunch) {
        Write-Host 'Launching Updraft for Windows...'
        Start-Process -FilePath $exePath -WorkingDirectory $repoRoot
    }
    try { Stop-Transcript | Out-Null } catch {}
    exit 0
}
catch {
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor Red
    Write-Host '  Updraft Setup Failed' -ForegroundColor Red
    Write-Host '============================================================' -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host ''
    Write-Host "Full log saved to: $setupLogPath"
    Write-Host ''
    Write-Host 'Troubleshooting tips:'
    Write-Host '  1. Make sure you extracted the entire .zip folder before running setup.'
    Write-Host '  2. Check your internet connection (first-time setup downloads Python packages).'
    Write-Host '  3. Re-run Setup Updraft.cmd after fixing any issue above.'
    try { Stop-Transcript | Out-Null } catch {}
    if (-not $NoPause -and (Test-IsInteractive)) {
        Write-Host ''
        [void](Read-Host 'Press Enter to close')
    }
    exit 1
}
