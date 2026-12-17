# Builds FreefallWindows.exe using the built-in Windows .NET Framework 4.x C# compiler (csc.exe).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$outExe = Join-Path $root 'FreefallWindows.exe'

$csc = Get-ChildItem 'C:\Windows\Microsoft.NET\Framework64\v4.*\csc.exe' -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $csc) {
    throw 'Could not find .NET Framework 4.x csc.exe in C:\Windows\Microsoft.NET\Framework64.'
}

$fxDir = Split-Path -Parent $csc.FullName
$wpfDir = Join-Path $fxDir 'WPF'

$sources = @(
    'Win32.cs',
    'BuddyState.cs',
    'SecureConfig.cs',
    'ScreenCapture.cs',
    'SnipOverlayForm.cs',
    'ScreenWatcher.cs',
    'OverlayForm.cs',
    'BoardHistoryStore.cs',
    'WhiteboardForm.cs',
    'GuideWalkthrough.cs',
    'ElevenLabsTts.cs',
    'NeuralTts.cs',
    'VoicePack.cs',
    'VoiceEngine.cs',
    'SafetyHooks.cs',
    'InputExecutor.cs',
    'RoutineRecorder.cs',
    'BrainHost.cs',
    'AppUpdater.cs',
    'ProtocolClient.cs',
    'FreefallControls.cs',
    'Dialogs.cs',
    'MainForm.cs',
    'Program.cs'
) | ForEach-Object { Join-Path $root $_ }

$speechDll = $null
$speechCandidates = @(
    (Join-Path $fxDir 'System.Speech.dll')
)
$gacSpeech = Get-ChildItem 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4.0_*\System.Speech.dll' -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
if ($gacSpeech) { $speechCandidates += $gacSpeech.FullName }
foreach ($cand in $speechCandidates) {
    if ($cand -and (Test-Path -LiteralPath $cand)) {
        $speechDll = $cand
        break
    }
}
if (-not $speechDll) {
    Add-Type -AssemblyName System.Speech
    $speechDll = [System.Speech.Recognition.SpeechRecognitionEngine].Assembly.Location
}

$refs = @(
    'System.dll',
    'System.Core.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll',
    $speechDll,
    'System.Security.dll',
    'System.Web.Extensions.dll',
    (Join-Path $wpfDir 'WindowsBase.dll'),
    (Join-Path $wpfDir 'UIAutomationClient.dll'),
    (Join-Path $wpfDir 'UIAutomationTypes.dll')
)

$argsList = @(
    '/nologo',
    '/optimize+',
    '/warn:4',
    '/warnaserror+',
    '/target:winexe',
    "/out:$outExe"
)
foreach ($r in $refs) { $argsList += "/reference:$r" }
$argsList += $sources

Write-Host "Compiling FreefallWindows.exe with $($csc.FullName)..."
& $csc.FullName @argsList
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}
Write-Host "Built: $outExe"
