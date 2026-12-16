# Freefall for Windows

**Talk, it clicks — or explains and highlights right on your screen.**

Freefall for Windows faithfully brings the open-source [Freefall](https://github.com/walidboulanouar/freefall) voice-and-screen agent to Windows 10/11, matching the macOS Freefall UX and adding interactive **Epic Pen** screen drawing, **local Whisper** speech recognition, behind-window **Private** capture, Windows 11 **Dark/Light/System + Acrylic** styling, and **1-click Codex App, Antigravity App & Claude** linking.

---

## Highlights

- **Windows 11 Native Popover & Flying Canopy Drop (`windows-app/FreefallWindows.exe`)**:
  - **Dark / Light / System Theme + Windows 11 Acrylic Backdrop**: switch between Dark, Light, or System-synced theme (following `AppsUseLightTheme`) with optional Windows 11 Acrylic translucent chrome (`DWMWA_SYSTEMBACKDROP_TYPE`), rounded corners, custom Canopy Drop system tray icon, first-run screen-sharing disclosure, and **Start with Windows** auto-start.
  - **Adaptive Per-Pixel Alpha Layered Overlay** (`UpdateLayeredWindow` + `AC_SRC_ALPHA`) across all monitors: 60 FPS during flights, mic pulses, and mark blooms; low-CPU idle pacing when calm.
  - **Iconic Canopy Orange Drop (`#FF6233`)**: follows your cursor with spring physics, pulses to your mic volume while listening, shimmers Sky Blue while thinking, flies along a smooth Bezier arc for clicks, drags, scrolls, and callouts (honoring `fast` / `normal` / `careful` speed), and shows an attached **Speech Bubble** and **Label Pill**.
  - **Main Popover, Now Card & 6-Clock History**: live `Screen → [Model]` transparency row, circular mic button + Ask field, **Live** voice/screen mode toggle, 5 Mode Segments (**Auto** | **Guide** | **Dry-run** | **Bg** | **Drive**), live **Now** card, **History** dialog with 6-clock timings, and subtle **sound cues**.
  - **Auto (Smart) Mode**: zero-latency (`< 0.1 ms`, no LLM call) per-turn intent router so you can stay in one mode without manual switching — routes explanations, questions, and anything ambiguous fail-safe to **Guide** (never clicking unexpectedly), explicit previews (*"dry run"*, *"preview"*, *"without clicking"*) to **Dry-run**, and actions, 0-ms DaVinci/universal shortcuts, or mixed requests (*"find the bug and fix it"*) to **Drive** (falling back to **Background** or **Dry-run** when Drive consent is not granted), restoring the safe resting mode automatically after every turn.
  - **7-Tab Settings Dialog**: **General** (Theme, Acrylic backdrop, Private single-app capture, Pointer lane, auto-start), **Models** (Codex, Claude CLI, Ollama, DPAPI-encrypted API keys, **Live API Key Ping**, MCP linking), **Voice** (Whisper / SAPI STT, TTS voice & rate, sound cues), **Safety**, **Shortcuts**, **Privacy**, and **About**.

- **Behind-Window Private Capture & Mode-Adaptive Speed**:
  - **True Behind-Window Private Single-App Capture**: when capturing a chosen app in Private mode, Freefall captures the target window directly via `PrintWindow` (`PW_RENDERFULLCONTENT`) so it sees that app cleanly even when another window overlaps it, falling back automatically to Z-order masked screen capture if a window does not support direct rendering. All Freefall UI windows also set `WDA_EXCLUDEFROMCAPTURE` so screenshots stay clean.
  - **Fast Drive Mode vs High-Detail Guide Mode**: **Guide** mode captures high-detail frames (`1600px` max edge, JPEG quality `82`) for crisp code and math reading; **Drive / Background / Dry-run** modes switch automatically to fast compact frames (`1280px` max edge, JPEG quality `74`) and push an immediate post-action frame (~`90ms` after mutating actions) so the agent reacts smoothly without waiting for the next capture tick.
  - **Pointer Lane (`dexter`)**: optionally enable the `dexter` pointer lane (`--pointer dexter`) in Settings for dedicated high-accuracy cursor targeting.

- **Hands-Free Step-by-Step Voice Walkthrough**:
  - Ask Freefall in **Guide** mode to explain code, math, or any UI: it walks through 2–5 focused steps one at a time with tight highlights, step badges (`1/4`), arrows, circles, spoken narration, and a floating **Explanation Card** (`Back` / `Replay` / `Next` / `Got it`).
  - **Zero-latency hands-free voice control**: while a walkthrough is active, hold **`Ctrl+Space`** (or type) and say *"next"*, *"continue"*, *"go back"*, *"repeat"*, or *"got it"* to step through or dismiss instantly with zero LLM round-trip — while normal follow-up questions go straight to the tutor.

- **Epic Pen-Style Drawing & Highlighting (AI + User Co-Drawing)**:
  - **Interactive Epic Pen Dock** (click **Draw** or press **`Ctrl+Shift+D`** anywhere): Cursor (pass-through), Highlighter, Pen, Box, Circle, Arrow, Undo, Clear, plus 5 color swatches.
  - **AI Sees Your Drawings**: circle or highlight anything on screen, hold **`Ctrl+Space`**, and ask about it — Freefall composites your ink onto the captured frame and draws its own annotations back. Press **`Esc`** once to exit Draw mode; press **`Esc` twice** within 1 second to emergency-stop.

- **Offline Voice Input, Providers, Live Key Ping & App Linking**:
  - **Local `faster-whisper` (`whisper:base.en`)**: pre-warmed offline STT via **`Ctrl+Space`** or **Live** mode, paired with local Windows TTS (`System.Speech.Synthesis`).
  - **Providers & Live API Key Ping**: works out-of-the-box with **Codex Desktop App (`chatgpt:`)**, **Claude Code CLI (`claude-cli:`)**, **Local Ollama Vision**, and **DPAPI-encrypted API keys** (Anthropic, OpenAI, Gemini, OpenRouter). Verify any API key or provider spec directly from **Settings → Models** (or `freefall doctor --ping-spec "<spec>"`) with redacted output.
  - **1-Click App Linking**: link/unlink **Codex App**, **Antigravity**, and **Claude** MCP tools right from the main panel (or `freefall link all`).

---

## Repository Structure

```text
Freefall-Windows/
├── Launch Freefall.cmd       # 1-click launcher (auto-builds if needed)
├── WINDOWS.md                # Windows guide (this file)
├── windows-app/              # Native Windows 10/11 client (C# / .NET Framework 4.x)
│   ├── build.ps1             # Compiles FreefallWindows.exe via csc.exe
│   ├── package.ps1           # Build + --self-test + pytest + optional shortcuts
│   └── *.cs                  # Overlay, capture, protocol, voice, UI & controls
├── src/freefall/             # Python brain, Whisper STT, vision providers, MCP & CLI
├── tests/                    # Automated test suite (test_windows_*.py + core tests)
├── protocol/                 # Shared Freefall v1 WebSocket protocol specification
└── archive/prototypes/       # Archived early Windows exploration scripts & guides
```

---

## Quick Start

1. Double-click **`Launch Freefall.cmd`** (or install Desktop & Start Menu shortcuts via `windows-app\package.ps1 -InstallShortcuts`).
2. **Talk from any app**: Hold **`Ctrl+Space`** and speak (e.g., *"Highlight step 1 and explain why 140 is positive"* or *"Scroll down"*).
3. **Draw with Epic Pen**: Click **Draw** or press **`Ctrl+Shift+D`**, highlight or circle something on screen, then hold **`Ctrl+Space`** to ask about it.
4. **Link with Codex App / Antigravity / Claude**: Click any pill on the panel (or run `.\.venv\Scripts\freefall.exe link all`).
5. **Emergency Stop**: Press **`Esc` twice** within 1 second from any app.

---

## Build, Package & Test

```powershell
# Full build + native --self-test + Python Windows test suite
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\windows-app\package.ps1

# Build, verify, and install Desktop + Start Menu shortcuts
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\windows-app\package.ps1 -InstallShortcuts

# Fast rebuild + native --self-test only (skip pytest)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\windows-app\package.ps1 -SkipTests

# Direct build only (~2 seconds)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\windows-app\build.ps1

# Check providers, live key ping & MCP link status
.\.venv\Scripts\freefall.exe doctor
.\.venv\Scripts\freefall.exe link status
```
