<#
.SYNOPSIS
    Builds, verifies, and optionally installs Desktop and Start Menu shortcuts for Updraft for Windows.

.DESCRIPTION
    1. Builds windows-app\FreefallWindows.exe via windows-app\build.ps1.
    2. Runs windows-app\FreefallWindows.exe --self-test and verifies exit code 0.
    3. Unless -SkipTests is passed, runs .venv\Scripts\pytest.exe on tests\test_windows_*.py.
    4. When -InstallShortcuts is passed, creates Desktop and Start Menu shortcuts ("Updraft.lnk")
       pointing to windows-app\FreefallWindows.exe (using %USERPROFILE%\.freefall\freefall.ico if present).
#>
[CmdletBinding()]
param(
    [switch]$InstallShortcuts,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$appDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $appDir
$buildScript = Join-Path $appDir 'build.ps1'
$exePath = Join-Path $appDir 'FreefallWindows.exe'
$pytestExe = Join-Path $repoRoot '.venv\Scripts\pytest.exe'

if (-not (Test-Path -LiteralPath $buildScript)) {
    throw "Missing build script: $buildScript"
}

Write-Host '============================================================'
Write-Host '  Updraft for Windows - Build & Verify'
Write-Host '============================================================'
Write-Host '[1/4] Building Updraft (windows-app\FreefallWindows.exe)...'
& $buildScript
if ($LASTEXITCODE -ne 0) {
    throw "build.ps1 failed with exit code $LASTEXITCODE"
}
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Expected built executable not found: $exePath"
}

Write-Host '[2/4] Running FreefallWindows.exe --self-test...'
$selfTestProc = Start-Process -FilePath $exePath -ArgumentList '--self-test' -WorkingDirectory $repoRoot -Wait -PassThru
if ($selfTestProc.ExitCode -ne 0) {
    throw "FreefallWindows.exe --self-test failed with exit code $($selfTestProc.ExitCode)"
}
Write-Host 'Self-test passed (exit code 0).'

if ($SkipTests) {
    Write-Host '[3/4] Skipping Python Windows tests (-SkipTests).'
}
else {
    Write-Host '[3/4] Running Python Windows test suite...'
    if (-not (Test-Path -LiteralPath $pytestExe)) {
        throw "Python test runner not found: $pytestExe"
    }
    $testDir = Join-Path $repoRoot 'tests'
    $testFiles = Get-ChildItem -LiteralPath $testDir -Filter 'test_windows_*.py' -File | Sort-Object Name | ForEach-Object { $_.FullName }
    if (-not $testFiles -or $testFiles.Count -eq 0) {
        throw "No tests\test_windows_*.py files found under $testDir"
    }

    Push-Location -LiteralPath $repoRoot
    try {
        & $pytestExe @testFiles -v
        if ($LASTEXITCODE -ne 0) {
            throw "pytest failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
}

$createdShortcuts = @()
if ($InstallShortcuts) {
    Write-Host '[4/4] Installing Desktop and Start Menu shortcuts...'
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
    $bundledIcon = Join-Path $appDir 'freefall.ico'
    $iconLocation = "$exePath,0"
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
            $shortcut.TargetPath = $exePath
            $shortcut.WorkingDirectory = $repoRoot
            $shortcut.WindowStyle = 1
            $shortcut.Description = 'Updraft for Windows - Talk, it clicks or explains on screen'
            $shortcut.IconLocation = $iconLocation
            $shortcut.Save()
            $createdShortcuts += $lnkPath
            Write-Host "  Created shortcut: $lnkPath"
        }
    }
    finally {
        if ($null -ne $wshShell) {
            [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($wshShell)
        }
    }
}
else {
    Write-Host '[4/4] Skipping shortcut installation (pass -InstallShortcuts to create Desktop & Start Menu shortcuts).'
}

Write-Host ''
Write-Host "Updraft for Windows package complete: $exePath"
if ($createdShortcuts.Count -gt 0) {
    Write-Host 'Shortcuts installed:'
    foreach ($s in $createdShortcuts) {
        Write-Host "  - $s"
    }
}
