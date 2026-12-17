param(
    [switch]$SkipExport
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$zipPath = Join-Path $repoRoot "dist\Updraft-Windows-Setup.zip"
$outExe = Join-Path $repoRoot "dist\Updraft-Setup.exe"
$srcCs = Join-Path $scriptDir "InstallerBootstrap.cs"

if (-not $SkipExport -or -not (Test-Path $zipPath)) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $scriptDir "export-zip.ps1")
    if ($LASTEXITCODE -ne 0) {
        throw "export-zip.ps1 failed (exit $LASTEXITCODE)."
    }
}

if (-not (Test-Path $zipPath)) {
    throw "Expected payload archive not found at $zipPath"
}

$cscCandidates = @(
    "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) {
    throw "Could not find .NET Framework 4.x csc.exe"
}

Write-Host "Building single-file installer $outExe..." -ForegroundColor Cyan
$args = @(
    "/nologo",
    "/optimize+",
    "/warn:4",
    "/warnaserror+",
    "/target:winexe",
    "/out:$outExe",
    "/r:System.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.IO.Compression.dll",
    "/r:System.IO.Compression.FileSystem.dll",
    "/resource:$zipPath,UpdraftPayload.zip",
    $srcCs
)
& $csc @args
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed building Updraft-Setup.exe (exit $LASTEXITCODE)"
}

Write-Host "Verifying Updraft-Setup.exe --self-test..." -ForegroundColor Cyan
& $outExe --self-test
if ($LASTEXITCODE -ne 0) {
    throw "Updraft-Setup.exe --self-test failed (exit $LASTEXITCODE)"
}

$sizeMb = [Math]::Round((Get-Item $outExe).Length / 1MB, 2)
Write-Host "Built single-file installer: $outExe ($sizeMb MB, self-test exit 0)" -ForegroundColor Green
