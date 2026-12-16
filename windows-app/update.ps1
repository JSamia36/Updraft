<#
.SYNOPSIS
    Safe 1-click GitHub Auto-Updater for Updraft for Windows (PowerShell 5.1 compatible).

.DESCRIPTION
    1. Strictly validates -DownloadUrl against the trusted HTTPS GitHub host allowlist.
    2. Waits up to 10 seconds for the running Updraft instance (-WaitPid / FreefallWindows.exe
       running from -InstallDir) to exit cleanly.
    3. Downloads the release .zip over TLS 1.2 into a temporary staging directory.
    4. Extracts and validates windows-app\FreefallWindows.exe and src\freefall\__init__.py
       in staging BEFORE modifying -InstallDir.
    5. Copies updated files into -InstallDir while preserving .venv, .git, and ~/.freefall,
       and unblocks copied files.
    6. Automatically runs windows-app\setup.ps1 -NoLaunch -SkipShortcutsPrompt -NoPause if
       pyproject.toml or requirements-windows.txt changed or .venv fails a quick import check.
    7. Relaunches FreefallWindows.exe (unless -NoLaunch) and cleans up temporary staging files
       plus its own temp script copy.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InstallDir,

    [Parameter(Mandatory = $true)]
    [string]$DownloadUrl,

    [string]$TargetVersion = '',

    [int]$WaitPid = 0,

    [switch]$NoLaunch,

    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Test-IsInteractive {
    try {
        return ([Environment]::UserInteractive -and -not [Console]::IsInputRedirected)
    }
    catch {
        return $false
    }
}

function Test-TrustedDownloadUrl {
    param([string]$Url)
    if ([string]::IsNullOrWhiteSpace($Url)) { return $false }
    $trimmed = $Url.Trim()
    $uri = $null
    if (-not [System.Uri]::TryCreate($trimmed, [System.UriKind]::Absolute, [ref]$uri)) {
        return $false
    }
    if ($uri.Scheme -ine 'https') { return $false }
    if ($uri.Port -ne 443) { return $false }
    if (-not [string]::IsNullOrEmpty($uri.UserInfo)) { return $false }

    $allowedHosts = @(
        'github.com',
        'objects.githubusercontent.com',
        'release-assets.githubusercontent.com'
    )
    $hostLower = $uri.Host.ToLowerInvariant()
    if ($allowedHosts -notcontains $hostLower) {
        return $false
    }

    $absPath = $uri.AbsolutePath
    if ($absPath.Contains('..')) {
        return $false
    }
    if ($hostLower -eq 'github.com') {
        if (-not $absPath.StartsWith('/JSamia36/Updraft/', [System.StringComparison]::OrdinalIgnoreCase)) {
            return $false
        }
    }
    return $true
}

function Get-FileSha256OrEmpty {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) {
        return ''
    }
    try {
        return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    }
    catch {
        return ''
    }
}

function Get-MatchingUpdraftProcesses {
    param(
        [string]$InstallFullDir,
        [int]$ExplicitPid
    )
    $results = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
    $seenIds = @{}

    if ($ExplicitPid -gt 0 -and $ExplicitPid -ne $PID) {
        $p = Get-Process -Id $ExplicitPid -ErrorAction SilentlyContinue
        if ($p -and -not $p.HasExited) {
            [void]$results.Add($p)
            $seenIds[$p.Id] = $true
        }
    }

    $prefix = $InstallFullDir.TrimEnd('\') + '\'
    $all = Get-Process -Name 'FreefallWindows' -ErrorAction SilentlyContinue
    foreach ($proc in $all) {
        if ($seenIds.ContainsKey($proc.Id)) { continue }
        try {
            $exePath = $proc.MainModule.FileName
            if (-not [string]::IsNullOrEmpty($exePath) -and
                $exePath.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                [void]$results.Add($proc)
                $seenIds[$proc.Id] = $true
            }
        }
        catch {
            # Ignore processes whose MainModule cannot be queried
        }
    }
    return $results
}

function Wait-ForUpdraftExit {
    param(
        [string]$InstallFullDir,
        [int]$ExplicitPid,
        [int]$TimeoutSec = 10
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $running = Get-MatchingUpdraftProcesses -InstallFullDir $InstallFullDir -ExplicitPid $ExplicitPid
        if ($running.Count -eq 0) {
            return
        }
        Start-Sleep -Milliseconds 250
    }

    $stillRunning = Get-MatchingUpdraftProcesses -InstallFullDir $InstallFullDir -ExplicitPid $ExplicitPid
    if ($stillRunning.Count -gt 0) {
        Write-Host '  Closing running Updraft instance gently...'
        foreach ($p in $stillRunning) {
            try { [void]$p.CloseMainWindow() } catch {}
        }
        Start-Sleep -Seconds 2
    }

    $remaining = Get-MatchingUpdraftProcesses -InstallFullDir $InstallFullDir -ExplicitPid $ExplicitPid
    if ($remaining.Count -gt 0) {
        Write-Host '  Waiting for remaining Updraft process to release files...'
        foreach ($p in $remaining) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
        }
        Start-Sleep -Seconds 1
    }
}

function Test-VenvQuickImport {
    param([string]$PythonExe)
    if (-not (Test-Path -LiteralPath $PythonExe)) {
        return $false
    }
    $prevEap = $ErrorActionPreference
    $prevUtf8 = $env:PYTHONUTF8
    $ErrorActionPreference = 'Continue'
    $env:PYTHONUTF8 = '1'
    try {
        $checkCode = "import sys; assert sys.version_info >= (3, 11); import freefall, faster_whisper, PIL, mss, websockets, uvicorn, mcp, win32api; print('FREEFALL_VENV_OK')"
        $out = & $PythonExe -c $checkCode 2>&1
        $code = $LASTEXITCODE
        $joined = ($out | ForEach-Object { "$_" }) -join "`n"
        return ($code -eq 0 -and $joined -match 'FREEFALL_VENV_OK')
    }
    catch {
        return $false
    }
    finally {
        $ErrorActionPreference = $prevEap
        $env:PYTHONUTF8 = $prevUtf8
    }
}

function Copy-FileWithRetry {
    param(
        [string]$SourcePath,
        [string]$DestPath,
        [int]$MaxAttempts = 5
    )
    $parent = Split-Path -Parent $DestPath
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            Copy-Item -LiteralPath $SourcePath -Destination $DestPath -Force
            try { Unblock-File -LiteralPath $DestPath -ErrorAction SilentlyContinue } catch {}
            return
        }
        catch {
            if ($attempt -ge $MaxAttempts) {
                throw "Failed to copy '$SourcePath' to '$DestPath' after $MaxAttempts attempts: $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds (350 * $attempt)
        }
    }
}

$stagingRoot = $null
$selfScriptPath = $PSCommandPath

try {
    $verLabel = if ([string]::IsNullOrWhiteSpace($TargetVersion)) { 'latest' } else { "v$($TargetVersion.TrimStart('v','V'))" }
    Write-Host '============================================================'
    Write-Host "  Updraft for Windows - Auto-Updater ($verLabel)"
    Write-Host '============================================================'
    Write-Host "Install folder: $InstallDir"
    Write-Host ''

    # 1. Validate URL and install directory
    if (-not (Test-TrustedDownloadUrl -Url $DownloadUrl)) {
        throw "Untrusted download URL blocked: $DownloadUrl (must be HTTPS from github.com/JSamia36/Updraft/ or GitHub release-assets CDN)."
    }

    if (-not (Test-Path -LiteralPath $InstallDir)) {
        throw "Install directory does not exist: $InstallDir"
    }
    $installFull = (Resolve-Path -LiteralPath $InstallDir).Path.TrimEnd('\')

    # 2. Wait for running Updraft process to exit cleanly
    Write-Host '[1/6] Waiting for Updraft to close cleanly...'
    Wait-ForUpdraftExit -InstallFullDir $installFull -ExplicitPid $WaitPid -TimeoutSec 10
    Write-Host '  Updraft processes exited.'

    # 3. Download release .zip into isolated staging directory (TLS 1.2)
    $stagingRoot = Join-Path $env:TEMP ("updraft-update-" + [Guid]::NewGuid().ToString('N'))
    $zipPath = Join-Path $stagingRoot 'Updraft-Windows-Setup.zip'
    $extractDir = Join-Path $stagingRoot 'extracted'
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null

    Write-Host "[2/6] Downloading release archive from GitHub..."
    Write-Host "  URL: $DownloadUrl"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $wc = New-Object System.Net.WebClient
    try {
        $wc.Headers.Add('User-Agent', 'Updraft-Windows-Updater/0.2.1')
        $wc.DownloadFile($DownloadUrl, $zipPath)
    }
    finally {
        $wc.Dispose()
    }

    if (-not (Test-Path -LiteralPath $zipPath)) {
        throw 'Downloaded release archive was not found.'
    }
    $zipLen = (Get-Item -LiteralPath $zipPath).Length
    if ($zipLen -lt 4096) {
        throw "Downloaded release archive looks incomplete ($zipLen bytes)."
    }
    $zipMb = [Math]::Round($zipLen / 1MB, 2)
    Write-Host "  Downloaded $zipMb MB ($zipLen bytes)."

    # 4. Extract and verify staging bundle BEFORE touching -InstallDir
    Write-Host '[3/6] Extracting and verifying update package...'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $extractDir)

    $payloadRoot = $extractDir
    $stagedExe = Join-Path $payloadRoot 'windows-app\FreefallWindows.exe'
    $stagedInit = Join-Path $payloadRoot 'src\freefall\__init__.py'

    if (-not ((Test-Path -LiteralPath $stagedExe) -and (Test-Path -LiteralPath $stagedInit))) {
        # Handle archives wrapped inside a single top-level folder
        $topDirs = @(Get-ChildItem -LiteralPath $extractDir -Directory -ErrorAction SilentlyContinue)
        if ($topDirs.Count -eq 1) {
            $candRoot = $topDirs[0].FullName
            if ((Test-Path -LiteralPath (Join-Path $candRoot 'windows-app\FreefallWindows.exe')) -and
                (Test-Path -LiteralPath (Join-Path $candRoot 'src\freefall\__init__.py'))) {
                $payloadRoot = $candRoot
                $stagedExe = Join-Path $payloadRoot 'windows-app\FreefallWindows.exe'
                $stagedInit = Join-Path $payloadRoot 'src\freefall\__init__.py'
            }
        }
    }

    if (-not (Test-Path -LiteralPath $stagedExe)) {
        throw 'Update package verification failed: missing windows-app\FreefallWindows.exe. Your existing install was NOT modified.'
    }
    if (-not (Test-Path -LiteralPath $stagedInit)) {
        throw 'Update package verification failed: missing src\freefall\__init__.py. Your existing install was NOT modified.'
    }
    Write-Host '  Verified windows-app\FreefallWindows.exe and src\freefall\__init__.py.'

    # 5. Compute SHA-256 of existing dependency manifests BEFORE copying
    $pyprojectPath = Join-Path $installFull 'pyproject.toml'
    $reqWinPath = Join-Path $installFull 'requirements-windows.txt'
    $beforePyprojectHash = Get-FileSha256OrEmpty -Path $pyprojectPath
    $beforeReqHash = Get-FileSha256OrEmpty -Path $reqWinPath

    # 6. Copy updated files into -InstallDir without touching .venv, .git, or ~/.freefall
    Write-Host '[4/6] Applying updated files (preserving .venv, .git, and settings)...'
    $payloadFull = (Resolve-Path -LiteralPath $payloadRoot).Path.TrimEnd('\')
    $excludedTopDirs = @('.venv', '.git', '.scratch', 'dist')
    $stagedFiles = Get-ChildItem -LiteralPath $payloadFull -Recurse -File -Force
    $copiedCount = 0

    foreach ($f in $stagedFiles) {
        $rel = $f.FullName.Substring($payloadFull.Length + 1)
        $parts = $rel -split '\\'
        if ($parts.Length -gt 0 -and ($excludedTopDirs -contains $parts[0])) {
            continue
        }
        $nameLower = $f.Name.ToLowerInvariant()
        if ($nameLower -eq 'windows-app.json' -or $nameLower -eq '.env') {
            continue
        }

        $destPath = Join-Path $installFull $rel
        Copy-FileWithRetry -SourcePath $f.FullName -DestPath $destPath
        $copiedCount++
    }
    Write-Host "  Updated and unblocked $copiedCount files."

    # 7. Refresh Python deps automatically if manifests changed or .venv health check fails
    Write-Host '[5/6] Checking Python dependencies (.venv)...'
    $afterPyprojectHash = Get-FileSha256OrEmpty -Path $pyprojectPath
    $afterReqHash = Get-FileSha256OrEmpty -Path $reqWinPath
    $depsChanged = ($beforePyprojectHash -ne $afterPyprojectHash) -or ($beforeReqHash -ne $afterReqHash)

    $venvPython = Join-Path $installFull '.venv\Scripts\python.exe'
    $venvOk = Test-VenvQuickImport -PythonExe $venvPython
    $setupScript = Join-Path $installFull 'windows-app\setup.ps1'

    if ($depsChanged -or -not $venvOk) {
        if ($depsChanged) {
            Write-Host '  Dependency manifest changed (pyproject.toml or requirements-windows.txt); refreshing .venv...'
        }
        else {
            Write-Host '  .venv health check needs repair; running setup.ps1...'
        }

        if ($depsChanged -and $venvOk -and (Test-Path -LiteralPath $venvPython)) {
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $pipArgs = @('-m', 'pip', 'install', '--disable-pip-version-check', '-e', $installFull)
                if (Test-Path -LiteralPath $reqWinPath) {
                    $pipArgs += @('-r', $reqWinPath)
                }
                & $venvPython @pipArgs
            }
            catch {
                # Fall through to setup.ps1 below
            }
            finally {
                $ErrorActionPreference = $prevEap
            }
        }

        if (Test-Path -LiteralPath $setupScript) {
            & $setupScript -NoLaunch -SkipShortcutsPrompt -NoPause
            if ($LASTEXITCODE -ne 0) {
                throw "setup.ps1 failed while refreshing Python dependencies (exit code $LASTEXITCODE)."
            }
        }
        else {
            Write-Host "  Warning: $setupScript not found; skipping setup refresh." -ForegroundColor Yellow
        }
    }
    else {
        Write-Host '  Dependencies unchanged and .venv is healthy.'
    }

    # 8. Relaunch Updraft cleanly (unless -NoLaunch)
    Write-Host '[6/6] Finishing update...'
    $exePath = Join-Path $installFull 'windows-app\FreefallWindows.exe'
    if (-not $NoLaunch) {
        if (-not (Test-Path -LiteralPath $exePath)) {
            throw "Updated FreefallWindows.exe not found at $exePath"
        }
        Write-Host "  Relaunching Updraft ($verLabel)..."
        Start-Process -FilePath $exePath -WorkingDirectory $installFull
    }
    else {
        Write-Host '  Skipping relaunch (-NoLaunch).'
    }

    Write-Host ''
    Write-Host "Update complete! Updraft $verLabel is ready." -ForegroundColor Green
    exit 0
}
catch {
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor Red
    Write-Host '  Updraft Update Failed' -ForegroundColor Red
    Write-Host '============================================================' -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host ''
    Write-Host 'Your settings, API keys, and existing install remain safe.'
    Write-Host 'You can also download releases manually from:'
    Write-Host '  https://github.com/JSamia36/Updraft/releases'
    if (-not $NoPause -and (Test-IsInteractive)) {
        Write-Host ''
        [void](Read-Host 'Press Enter to close')
    }
    exit 1
}
finally {
    if (-not [string]::IsNullOrEmpty($stagingRoot) -and (Test-Path -LiteralPath $stagingRoot)) {
        try {
            Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
        catch {}
    }

    # Clean up our own temporary script copy if launched from %TEMP%\updraft-updater-*.ps1
    try {
        if (-not [string]::IsNullOrEmpty($selfScriptPath)) {
            $tempFull = [System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\'
            $selfFull = [System.IO.Path]::GetFullPath($selfScriptPath)
            $selfName = [System.IO.Path]::GetFileName($selfFull)
            if ($selfFull.StartsWith($tempFull, [System.StringComparison]::OrdinalIgnoreCase) -and
                $selfName -like 'updraft-updater-*.ps1') {
                Remove-Item -LiteralPath $selfFull -Force -ErrorAction SilentlyContinue
            }
        }
    }
    catch {}
}
