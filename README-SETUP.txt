======================================================================
  Updraft for Windows — Quick Setup Guide
======================================================================

Talk, it clicks — or explains, highlights, and teaches right on your screen.
Project: https://github.com/JSamia36/Updraft
Built on open-source Freefall (MIT) by Walid Boulanouar (github.com/walidboulanouar/freefall).

4-Step Setup:
  1. EXTRACT THE ENTIRE ZIP
     Right-click Updraft-Windows-Setup.zip -> "Extract All..." and pick a
     normal folder (for example, C:\Users\<you>\Updraft).
     Do NOT run files directly from inside the compressed .zip preview.

  2. RUN FIRST-TIME SETUP
     Double-click "Setup Updraft.cmd" (creates Desktop & Start Menu shortcuts)
     OR double-click "Launch Updraft.cmd" directly.
     - First run automatically installs Python (via no-admin uv if needed) and
       local Whisper voice packages into a self-contained ".venv" folder.
     - Subsequent runs launch Updraft immediately.

  3. CONNECT A MODEL / PROVIDER
     On launch, open Settings -> Models & Links (or complete quick onboarding):
     - Works with Codex Desktop App ("chatgpt:"), Claude Code CLI ("claude-cli:"),
       local Ollama vision models, or your own API key (OpenAI, Anthropic,
       Google Gemini, OpenRouter — stored encrypted via Windows DPAPI).
     - No key yet? Pick Demo mode ("fake:demo") to try Updraft immediately.

  4. TALK, DRAW, OR TEACH FROM ANY APP
     - Hold Ctrl+Space to speak (e.g., "Explain what's highlighted on screen").
     - Say "Hey Updraft" (or "Hey Freefall") in Hands-Free mode (Ctrl+Shift+M).
     - Press Ctrl+Shift+D (or click Draw) for Epic Pen screen annotations.
     - Press Ctrl+Shift+B (or click Board) for the Updraft Blackboard visual tutor.
     - Press Esc twice within 1 second anytime for an immediate emergency stop.

----------------------------------------------------------------------
Notes:
  * Windows SmartScreen / Antivirus:
    Because this is an open-source local build without a commercial EV code
    signing certificate, Windows SmartScreen may show "Windows protected your
    PC" the first time you run a .cmd or FreefallWindows.exe. Click "More info"
    -> "Run anyway" if you trust the sender. Setup also automatically unblocks
    the extracted files.

  * Repair / Reinstall Python Environment:
    If you move this folder to another PC or packages ever get out of sync,
    double-click "Setup Updraft.cmd" (or run:
    powershell -ExecutionPolicy Bypass -File windows-app\setup.ps1 -ForceReinstall).

  * Backwards Compatibility:
    Existing settings and DPAPI-encrypted keys in %USERPROFILE%\.freefall\
    continue to work automatically with zero reconfiguration.

  * Full documentation: see WINDOWS.md in this folder.
======================================================================
