======================================================================
  Freefall for Windows — Quick Setup Guide
======================================================================

Talk, it clicks — or explains and highlights right on your screen.

4-Step Setup:
  1. EXTRACT THE ENTIRE ZIP
     Right-click Freefall-Windows-Setup.zip -> "Extract All..." and pick a
     normal folder (for example, C:\Users\<you>\Freefall-Windows).
     Do NOT run files directly from inside the compressed .zip preview.

  2. RUN FIRST-TIME SETUP
     Double-click "Setup Freefall.cmd" (creates Desktop & Start Menu shortcuts)
     OR double-click "Launch Freefall.cmd" directly.
     - First run automatically installs Python (via no-admin uv if needed) and
       local Whisper voice packages into a self-contained ".venv" folder.
     - Subsequent runs launch Freefall immediately.

  3. CONNECT A MODEL / PROVIDER
     On launch, open Settings -> Models (or complete the quick onboarding):
     - Works with Codex Desktop App ("chatgpt:"), Claude Code CLI ("claude-cli:"),
       local Ollama vision models, or your own API key (OpenAI, Anthropic,
       Google Gemini, OpenRouter — stored encrypted via Windows DPAPI).
     - No key yet? Pick Demo mode ("fake:demo") to try Freefall immediately.

  4. TALK OR DRAW FROM ANY APP
     - Hold Ctrl+Space to speak (e.g., "Explain what's highlighted on screen").
     - Press Ctrl+Shift+D (or click Draw) for Epic Pen screen annotations.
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
    double-click "Setup Freefall.cmd" (or run:
    powershell -ExecutionPolicy Bypass -File windows-app\setup.ps1 -ForceReinstall).

  * Full documentation: see WINDOWS.md in this folder.
======================================================================
