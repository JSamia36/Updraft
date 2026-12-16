<#
.SYNOPSIS
    Builds, self-tests, verifies, and exports a clean portable Updraft-Windows-Setup.zip bundle.

.DESCRIPTION
    1. Rebuilds windows-app\FreefallWindows.exe via windows-app\build.ps1 (unless -SkipBuild).
    2. Runs windows-app\FreefallWindows.exe --self-test and verifies exit code 0.
    3. Stages ONLY runtime/setup files into a clean temporary directory.
    4. Verifies strict exclusions (no .venv, .git, .scratch, archive, dist, tests, .env,
       windows-app.json, __pycache__) and scans all staged text files for API keys/secrets.
    5. Compresses the staged bundle into dist\Updraft-Windows-Setup.zip and reports exact size
       and file count.
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'

$appDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $appDir
$buildScript = Join-Path $appDir 'build.ps1'
$exePath = Join-Path $appDir 'FreefallWindows.exe'

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot 'dist\Updraft-Windows-Setup.zip'
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputPath)) {
    $OutputPath = Join-Path $repoRoot $OutputPath
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Copy-FilteredTree {
    param(
        [string]$SourceDir,
        [string]$DestDir,
        [string[]]$ExcludeDirNames = @('__pycache__', '.pytest_cache', '.git', '.venv'),
        [string[]]$ExcludeExtensions = @('.pyc', '.pyo')
    )
    if (-not (Test-Path -LiteralPath $SourceDir)) {
        return
    }
    if (-not (Test-Path -LiteralPath $DestDir)) {
        New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
    }

    $sourceFull = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd('\')
    $files = Get-ChildItem -LiteralPath $sourceFull -Recurse -File -Force
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($sourceFull.Length + 1)
        $parts = $rel -split '\\'
        $skip = $false
        for ($i = 0; $i -lt ($parts.Length - 1); $i++) {
            $seg = $parts[$i]
            if ($ExcludeDirNames -contains $seg -or $seg -like '*.egg-info') {
                $skip = $true
                break
            }
        }
        if ($skip) { continue }
        if ($ExcludeExtensions -contains $f.Extension.ToLowerInvariant()) { continue }

        $targetPath = Join-Path $DestDir $rel
        $targetParent = Split-Path -Parent $targetPath
        if (-not (Test-Path -LiteralPath $targetParent)) {
            New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $f.FullName -Destination $targetPath -Force
    }
}

# Step 1: Build FreefallWindows.exe
if ($SkipBuild) {
    Write-Host '[1/5] Skipping build (-SkipBuild).'
    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "FreefallWindows.exe not found at $exePath (cannot use -SkipBuild)."
    }
}
else {
    Write-Host '[1/5] Building windows-app\FreefallWindows.exe...'
    & $buildScript
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exePath)) {
        throw "build.ps1 failed (exit code $LASTEXITCODE)."
    }
}

# Step 2: Run --self-test
Write-Host '[2/5] Running FreefallWindows.exe --self-test...'
$selfTestProc = Start-Process -FilePath $exePath -ArgumentList '--self-test' -WorkingDirectory $repoRoot -Wait -PassThru
if ($selfTestProc.ExitCode -ne 0) {
    throw "FreefallWindows.exe --self-test failed with exit code $($selfTestProc.ExitCode)."
}
Write-Host '  Self-test passed (exit code 0).'

# Step 3: Stage clean portable bundle
$stageDir = Join-Path $env:TEMP ("updraft-stage-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    Write-Host "[3/5] Staging portable bundle in $stageDir..."

    $requiredRootFiles = @(
        'Launch Updraft.vbs',
        'Launch Updraft.cmd',
        'Setup Updraft.cmd',
        'README-SETUP.txt',
        'README.md',
        'WINDOWS.md',
        'LICENSE',
        'pyproject.toml',
        'requirements-windows.txt',
        '.env.example'
    )
    foreach ($rf in $requiredRootFiles) {
        $src = Join-Path $repoRoot $rf
        if (-not (Test-Path -LiteralPath $src)) {
            throw "Required root file missing: $src"
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir $rf) -Force
    }

    # src\freefall\** (excluding __pycache__, *.pyc, *.pyo, *.egg-info)
    $srcFreefall = Join-Path $repoRoot 'src\freefall'
    if (-not (Test-Path -LiteralPath $srcFreefall)) {
        throw "Missing src\freefall directory: $srcFreefall"
    }
    Copy-FilteredTree -SourceDir $srcFreefall -DestDir (Join-Path $stageDir 'src\freefall')

    # protocol\**
    $protocolDir = Join-Path $repoRoot 'protocol'
    if (Test-Path -LiteralPath $protocolDir) {
        Copy-FilteredTree -SourceDir $protocolDir -DestDir (Join-Path $stageDir 'protocol')
    }

    # assets\** (if exists)
    $assetsDir = Join-Path $repoRoot 'assets'
    if (Test-Path -LiteralPath $assetsDir) {
        Copy-FilteredTree -SourceDir $assetsDir -DestDir (Join-Path $stageDir 'assets')
    }

    # windows-app\ (strict whitelist)
    $stageWinApp = Join-Path $stageDir 'windows-app'
    New-Item -ItemType Directory -Path $stageWinApp -Force | Out-Null

    $winAppExactFiles = @(
        'FreefallWindows.exe',
        'build.ps1',
        'setup.ps1',
        'update.ps1',
        'package.ps1'
    )
    foreach ($wf in $winAppExactFiles) {
        $src = Join-Path $appDir $wf
        if (-not (Test-Path -LiteralPath $src)) {
            throw "Required windows-app file missing: $src"
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $stageWinApp $wf) -Force
    }

    $winAppPatterns = @('*.cs', '*.manifest', '*.ico')
    foreach ($pat in $winAppPatterns) {
        $matches = Get-ChildItem -LiteralPath $appDir -Filter $pat -File -ErrorAction SilentlyContinue
        foreach ($m in $matches) {
            Copy-Item -LiteralPath $m.FullName -Destination (Join-Path $stageWinApp $m.Name) -Force
        }
    }

    # Step 4: Verify exclusions & zero secrets
    Write-Host '[4/5] Verifying exclusions and scanning for secrets...'
    $forbiddenDirs = @('.venv', '.scratch', '.git', '.pytest_cache', 'archive', 'dist', 'tests', '__pycache__', 'runs')
    $allDirs = Get-ChildItem -LiteralPath $stageDir -Recurse -Directory -Force
    foreach ($d in $allDirs) {
        if ($forbiddenDirs -contains $d.Name -or $d.Name -like '*.egg-info') {
            throw "Forbidden directory found in staged bundle: $($d.FullName)"
        }
    }

    $allFiles = Get-ChildItem -LiteralPath $stageDir -Recurse -File -Force
    $textExts = @('.py', '.cs', '.ps1', '.cmd', '.bat', '.vbs', '.txt', '.md', '.toml', '.json', '.example', '.manifest', '.cfg', '.ini', '.yml', '.yaml')
    $secretRegexes = @(
        'sk-(?:proj-|ant-|or-v1-)?[A-Za-z0-9_\-]{20,}',
        'AIza[0-9A-Za-z_\-]{30,}',
        'ghp_[A-Za-z0-9]{30,}',
        'github_pat_[A-Za-z0-9_]{30,}'
    )

    foreach ($f in $allFiles) {
        $nameLower = $f.Name.ToLowerInvariant()
        if ($nameLower -eq 'windows-app.json') {
            throw "Forbidden user config file found in staged bundle: $($f.FullName)"
        }
        if (($nameLower -eq '.env' -or $nameLower -like '.env.*') -and $nameLower -ne '.env.example') {
            throw "Forbidden .env secret file found in staged bundle: $($f.FullName)"
        }
        if ($f.Extension.ToLowerInvariant() -in @('.pyc', '.pyo', '.log', '.sqlite', '.bak', '.tmp')) {
            throw "Forbidden temporary/compiled file found in staged bundle: $($f.FullName)"
        }

        if ($textExts -contains $f.Extension.ToLowerInvariant()) {
            $content = [System.IO.File]::ReadAllText($f.FullName)
            foreach ($rx in $secretRegexes) {
                if ([System.Text.RegularExpressions.Regex]::IsMatch($content, $rx)) {
                    throw "Potential secret matching '$rx' found in staged file: $($f.FullName)"
                }
            }
        }
    }
    Write-Host "  Verified $($allFiles.Count) staged files: 0 forbidden items, 0 secrets."

    # Step 5: Create zip archive
    Write-Host "[5/5] Creating archive $OutputPath..."
    $outDir = Split-Path -Parent $OutputPath
    if (-not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
    if (Test-Path -LiteralPath $OutputPath) {
        Remove-Item -LiteralPath $OutputPath -Force
    }

    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageDir,
        $OutputPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )

    $zipInfo = Get-Item -LiteralPath $OutputPath
    $entryCount = 0
    $zipArchive = [System.IO.Compression.ZipFile]::OpenRead($OutputPath)
    try {
        $entryCount = $zipArchive.Entries.Count
    }
    finally {
        $zipArchive.Dispose()
    }

    $sizeMb = [Math]::Round($zipInfo.Length / 1MB, 2)
    Write-Host ''
    Write-Host "Export complete: $OutputPath"
    Write-Host "  Files: $entryCount"
    Write-Host "  Size : $sizeMb MB ($($zipInfo.Length) bytes)"
}
finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
