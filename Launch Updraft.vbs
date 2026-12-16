Option Explicit

' Updraft for Windows - Zero-Terminal Silent Launcher
' Double-click to launch Updraft directly with zero console window flash.
' If first-time setup is needed (.venv or FreefallWindows.exe missing),
' opens Setup Updraft.cmd visibly so setup progress is clear.

Dim fso, sh, repoRoot, venvPython, exePath, setupCmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")

repoRoot = fso.GetParentFolderName(WScript.ScriptFullName)
venvPython = fso.BuildPath(repoRoot, ".venv\Scripts\python.exe")
exePath = fso.BuildPath(repoRoot, "windows-app\FreefallWindows.exe")
setupCmd = fso.BuildPath(repoRoot, "Setup Updraft.cmd")

sh.CurrentDirectory = repoRoot

If fso.FileExists(venvPython) And fso.FileExists(exePath) Then
    ' Launch directly with window style 0 (no console flash) and do not wait.
    sh.Run """" & exePath & """", 0, False
ElseIf fso.FileExists(setupCmd) Then
    ' First-time setup: show visible setup console so progress is transparent.
    sh.Run "cmd.exe /c """ & setupCmd & """", 1, False
Else
    MsgBox "Updraft files are incomplete in:" & vbCrLf & repoRoot & vbCrLf & vbCrLf & _
           "Please extract the full Updraft-Windows-Setup.zip folder and run Setup Updraft.cmd.", _
           vbExclamation, "Updraft for Windows"
End If
