<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/updraft-logo-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="assets/updraft-logo-light.png">
    <img src="assets/updraft-logo-light.png" alt="Updraft for Windows" width="380">
  </picture>
</h1>

<p align="center">
  <a href="https://github.com/JSamia36/Updraft/releases/latest/download/Updraft-Windows-Setup.zip"><img src="https://img.shields.io/badge/Download-Updraft%20for%20Windows%20(.zip)-FF6233?style=for-the-badge&logo=windows11&logoColor=white" alt="Download Updraft for Windows (.zip)"></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Windows 10 / 11">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="License: MIT"></a>
</p>

<p align="center">
  <b>Talk, it flies — clicks, draws, and teaches on your Windows screen.</b><br/>
  <sub>A native Windows 10/11 voice, vision, and interactive chalk-blackboard AI companion that works with Codex, Claude, OpenAI, Anthropic, Gemini, OpenRouter, or local Ollama models.</sub>
</p>

<p align="center">
  <img src="assets/updraft-companion-demo.gif" alt="Updraft for Windows companion in motion: you speak your request, the Canopy Drop flies across your screen with a comet trail, highlights the issue, explains step-by-step, and applies the fix." width="840">
</p>

---

## Download & Install in 60 Seconds

No terminal setup or admin rights required.

1. **[Download `Updraft-Windows-Setup.zip`](https://github.com/JSamia36/Updraft/releases/latest/download/Updraft-Windows-Setup.zip)**
2. **Extract the zip** anywhere on your Windows 10/11 PC.
3. **Double-click `Setup Updraft.cmd`** (creates Desktop & Start Menu shortcuts) or **`Launch Updraft.cmd`** directly.
   - Automatically bootstraps Python / `uv` and all voice & vision dependencies on first launch.
   - Sign in with your existing **Codex (ChatGPT plan)** or **Claude CLI** — or paste an API key (**OpenAI**, **Anthropic**, **Google Gemini**, **OpenRouter**, or local **Ollama**) during onboarding.
   - Optionally add your **ElevenLabs** API key in **Settings → Voice** (encrypted locally via Windows DPAPI) for natural, ultra-low-latency AI speech.

> **Windows SmartScreen note:** Because `FreefallWindows.exe` is an unsigned open-source community build, Windows Defender SmartScreen may display a prompt on first launch. Click **More info → Run anyway** to proceed.

### Or: Install with Your AI Agent (Antigravity, Claude Code, Codex, Cursor)

Just paste this into your AI coding agent on Windows:

> Install Updraft for Windows from `https://github.com/JSamia36/Updraft` into `%USERPROFILE%\Updraft`, run the non-interactive setup script, verify `--self-test`, and launch it for me.

<details>
<summary><b>Instructions for AI Agents (exact Windows PowerShell steps)</b></summary>

Run these commands in **Windows PowerShell** (no admin rights required):

```powershell
# 1. Clone (or download & extract the latest release zip)
$dest = Join-Path $env:USERPROFILE 'Updraft'
if (Get-Command git -ErrorAction SilentlyContinue) {
    git clone https://github.com/JSamia36/Updraft.git $dest
} else {
    $zip = Join-Path $env:TEMP 'Updraft-Windows-Setup.zip'
    Invoke-WebRequest -Uri 'https://github.com/JSamia36/Updraft/releases/latest/download/Updraft-Windows-Setup.zip' -OutFile $zip
    Expand-Archive -Path $zip -DestinationPath $dest -Force
    Remove-Item $zip -Force
}

# 2. Install Python / uv + .venv + local Whisper voice deps, build if needed, and create shortcuts (non-interactive)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$dest\windows-app\setup.ps1" -InstallShortcuts -NoLaunch -SkipShortcutsPrompt

# 3. Verify the native app & local brain dependencies
& "$dest\windows-app\FreefallWindows.exe" --self-test
& "$dest\.venv\Scripts\python.exe" -c "import freefall, faster_whisper, PIL, mss, websockets, uvicorn, mcp, win32api; print('ALL_OK')"

# 4. (Optional) Link Updraft MCP tools into installed Codex / Antigravity / Claude apps
& "$dest\.venv\Scripts\freefall.exe" link all

# 5. Launch Updraft (background)
Start-Process -FilePath "$dest\windows-app\FreefallWindows.exe" -WorkingDirectory $dest
```

**Notes for Agents:**
- `windows-app\setup.ps1` automatically unblocks downloaded files (`Unblock-File`), bootstraps `uv` + standalone Python 3.13 without admin privileges if Python 3.11+ is missing, installs `freefall` + `requirements-windows.txt`, and builds `windows-app\FreefallWindows.exe` via built-in .NET Framework 4.x `csc.exe` if not already present.
- After launch, tell the user to complete onboarding (sign in with Codex/Claude or enter an API key, and optionally add an ElevenLabs key in **Settings → Voice**).
- To check provider readiness at any time: `& "$dest\.venv\Scripts\freefall.exe" doctor`.

</details>

---

## Interactive Chalkboard & Visual Tutor (Updraft Board)

Ask Updraft to explain a math proof, statistics concept, network subnet, or system architecture — or press **`Ctrl+Shift+B`** anytime to open the interactive **Updraft Board**.

- **Speech-paced 60 FPS hand-drawn chalk strokes** with deterministic sketch wobble, glowing chalk-tip sparks, adjustable drawing speed (`Slow` / `1×` / `Fast`), exact AST-evaluated math **Function Graphing** (`y = x² - 4`, `sin(x)`, etc.), and synchronized step-by-step narration below the canvas.
- **Step Clarify, Quiz Mode & Co-Drawing:** Pause on any step and click **Clarify** (or press **`/`**) to ask *"why?"*, *"simpler"*, or *"example"* without losing the rest of the lesson; ask *"quiz me"* for interactive practice; sketch with Chalk (`Shift` for straight lines) + **Eraser**, toggle **Dark Chalkboard** / **Light Whiteboard**, or click **Copy Notes** (Markdown) / **Copy PNG**.

<p align="center">
  <img src="assets/updraft-blackboard-demo.gif" alt="Updraft Board interactive chalkboard drawing Sample Population and Standard Error diagrams step by step with synchronized narration." width="800">
</p>

---

## Native Windows 11 Experience

Built specifically for Windows 10 and 11 with synchronized **Dark & Light themes**, native DWM rounded corners, crisp vector controls, and DPAPI-encrypted credential storage.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/updraft-showcase-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="assets/updraft-showcase-light.png">
    <img src="assets/updraft-showcase-light.png" alt="Updraft for Windows 11 native UI showcase: Smart Auto Popover, Monitor Picker, Settings Voice tab with Local Whisper and ElevenLabs Natural AI, Interactive Blackboard, and Explanation Card." width="960">
  </picture>
</p>

---

## Feature Highlights

- **Smart Auto Mode (`Auto | Guide | Dry-run | Bg | Drive`) + Autonomous Scroll-and-Review & DevTools**
  Ask a question and Updraft automatically answers, points, highlights, and walks you through step by step in **Guide** mode. Need to check off-screen code (e.g. a full-file security audit of `app.py`) or diagnose a CSS/layout bug? Auto mode automatically scrolls through the file or opens DevTools (`Ctrl+Shift+C`/`F12`), records findings per section without modifying your code, and displays a copyable **UPDRAFT ANSWER** card with a 1-click **`⚡ Fix it`** button.
- **Native Windows Office Executive Redesign (Excel & Word in `< 1 s`)**
  Reads your open Excel sheet (via read-only COM) and Word document (via fast time-bounded UIA `TextPattern`) on Turn 1, then applies non-destructive executive styling (`excel_redesign` / `word_polish`, also in **`Ctrl+K`** and MCP `freefall_office`) — deep-navy headers, zebra row banding, borders, smart AutoFit + Wrap Text, AutoFilter, Freeze Panes, Segoe UI typography, Title/Heading hierarchy, and styled Word tables with single-step `Ctrl+Z` undo.
- **Interactive Chalkboard & Visual Tutor (`Ctrl+Shift+B`) + Saved Lessons**
  Speech-paced animated chalk lessons on **Updraft Board** with automatic Unicode math typography (`x²`, `√`, `≤`, `π`, `→`, `∞`), step-by-step narration, auto-saved **Saved** board lesson history, chained non-destructive **Clarify** sub-steps (`/`), exact AST math **Function Graphing**, interactive **Quiz Mode**, multi-page history, adjustable speed (`Slow / 1× / Fast`), Chalk + Eraser co-drawing, **Copy Notes** (Markdown), and **Copy PNG**.
- **Snip-to-Ask (`Ctrl+Shift+S`), Watch & Notify, and Teach-a-Routine Macros**
  - **Snip-to-Ask (`Ctrl+Shift+S`):** Drag any screen area for lossless 1:1 native-resolution vision capture (ideal for tiny error logs, formulas, and spreadsheets).
  - **Watch & Notify:** Drag over a DaVinci render bar, build output, or download (*"watch this render"*) — monitors locally at 0 LLM calls and speaks + alerts you the moment it finishes.
  - **Teach-a-Routine:** Record repetitive click & hotkey workflows and replay them in `< 1 s` with zero AI calls (*"run routine <name>"*, cancelled anytime with `Esc × 2`).
- **Epic Pen Co-Drawing (`Ctrl+Shift+D`)**
  Circle a bug, underline a formula, or draw arrows directly on top of any Windows app — Updraft sees your ink on screen and draws visual callouts right back.
- **Smart Multi-Monitor Vision**
  Automatically detects which display holds your active code or app, lets you switch displays on the fly from the popover pill or **Choose Monitor — Updraft** quick picker (`1–2` or `B` for **Both Monitors**), and supports dual-display awareness mid-task.
- **Free Built-In Natural Neural Voice + 1-Click Offline Kokoro + Local Whisper + Optional ElevenLabs**
  Pre-warmed offline `whisper:base.en` (~280 ms local CPU speech-to-text) via customizable **Push-to-Talk** (`Ctrl+Space`, `Alt+Space`, `F9`, `F10`, etc. in **Settings → Shortcuts**) or **Hands-Free VAD (`Ctrl+Shift+M`)**, paired with a **built-in 44-phrase 0-ms offline voice pack**, **free Updraft Neural Voice** (Ava, Andrew, Aria, Brian, Emma), 1-click **Offline Kokoro Neural (~88 MB)** in **Settings → Voice**, and optional streaming **ElevenLabs Natural AI** (`eleven_flash_v2_5`).
- **DaVinci Resolve Editing Superpowers, Office & 0-ms Windows Power Commands**
  Instant 0-ms timeline/navigation shortcuts and 1-click **`Ctrl+K`** editing workflows for **DaVinci Resolve** (*cut silence / dead air*, *auto captions*, *cinematic color grade*, *voice isolation*, *YouTube 1080p/4K export*, *watch & notify render*), fast **Excel / Word / PowerPoint** automation, and 20+ instant Windows/Dev voice commands.
- **Automatic GitHub Updates + 1-Click MCP Linking**
  Automatically checks `JSamia36/Updraft` for new releases with a 1-click **Update Now** banner (preserving settings, DPAPI keys, and `.venv`), and exposes Updraft's screen vision, guided overlays, and safe action execution directly to **Codex**, **Antigravity**, and **Claude** via local MCP (`127.0.0.1`).
- **Privacy & Safety First**
  - **Windows DPAPI key encryption** — API keys stay encrypted on your machine and are passed only to the local brain process; zero telemetry.
  - **Private Mode** — restrict screen capture and UI Automation reads to a single app window; password/secure fields are never read.
  - **Confirmation gates** — asks before irreversible actions (sending, deleting, paying, credentials).
  - **Instant emergency stop** — press **`Esc` twice** within one second to halt everything immediately and release all held keys, or simply move your mouse/type to take over in Drive mode.

---

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| **`Ctrl+Space`** *(hold · customizable)* | Push-to-talk from any Windows app (remap in Settings → Shortcuts) |
| **`Ctrl+Shift+S`** | Snip-to-Ask — drag any region for 1:1 crisp capture |
| **`Ctrl+Shift+M`** | Toggle Hands-Free Voice (VAD) listening |
| **`Ctrl+Shift+D`** | Toggle Epic Pen screen co-drawing overlay |
| **`Ctrl+Shift+B`** | Open or focus the Updraft Board (Interactive Chalkboard) |
| **`Ctrl+K`** | Open Quick Workflow Actions, Routines & Voice Macros palette |
| **`Esc` × 2** | Emergency stop — immediately halts all actions, routines, and speech |

---

## Supported Models

Use any model you already have access to — switch anytime from the popover model pill or **Settings → Models & Links**:

| Provider | Format / Option | Notes |
|---|---|---|
| **Codex App (ChatGPT Plan)** | `chatgpt:` | Uses your signed-in Codex CLI with no API key required |
| **Claude CLI** | `claude-cli:haiku`, `claude-cli:sonnet` | Uses your signed-in Claude CLI with no API key required |
| **OpenAI** | `openai:<model>` | Responses API & OpenAI Realtime |
| **Anthropic** | `anthropic:<model>` | Claude Messages API, streamed |
| **Google Gemini** | `gemini:<model>`, `gemini-live:<model>` | Gemini streaming, Live & Computer Use |
| **OpenRouter** | `openrouter:<org/model>` | Access hundreds of models with one key |
| **Local / Self-Hosted** | `ollama:<model>`, `lmstudio:<model>`, `vllm:<model>` | 100% private on-device inference (e.g. `ollama:gemma4:e4b`) |

---

## Build & Run from Source

Requires Windows 10/11, PowerShell, Python 3.11+ (or [`uv`](https://docs.astral.sh/uv/)), and the built-in .NET Framework 4.x C# compiler (`csc.exe` ships with Windows — no Visual Studio installation needed).

```powershell
git clone https://github.com/JSamia36/Updraft.git
cd Updraft

# First-time Python environment setup (or run Launch Updraft.cmd)
.\Setup Updraft.cmd

# Build FreefallWindows.exe, run --self-test & Windows pytest suite, and install shortcuts
powershell -ExecutionPolicy Bypass -File .\windows-app\package.ps1 -InstallShortcuts

# Export a clean, secret-scanned portable dist\Updraft-Windows-Setup.zip release bundle
powershell -ExecutionPolicy Bypass -File .\windows-app\export-zip.ps1
```

For deeper Windows architecture, voice configuration, and troubleshooting notes, see [WINDOWS.md](WINDOWS.md).

---

## Architecture Overview

```mermaid
flowchart LR
    S[Windows Screen Stream<br/>DXGI / GDI · Multi-Monitor] --> P
    V[Voice Input<br/>Local Whisper base.en / VAD] --> D
    D{Decision Model<br/>Auto Guide vs Act · Safety} --> P
    P[Planner Model<br/>Codex · Claude · OpenAI · Gemini · Ollama] -->|streamed commands| G
    D --> G
    G[Safety Gate<br/>Confirmations · Private Mode] --> E[Windows Executor & Overlays<br/>UIA · Input · Canopy Drop · Blackboard]
    E --> W[Your Windows 11 Desktop]
    W -->|fresh frames & ink| S
    U[You: Esc × 2 or mouse/keyboard] -.->|instant stop| E
```

---

## Credits & License

Updraft for Windows is built upon the original open-source **[walidboulanouar/freefall](https://github.com/walidboulanouar/freefall)** project (MIT License). Huge thanks to Walid Boulanouar and the Freefall contributors for the core screen-and-voice agent architecture, Canopy Drop design language, and command protocol that inspired this native Windows 10/11 edition.

Licensed under the **MIT License** — see [LICENSE](LICENSE) for details.
