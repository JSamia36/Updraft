"""App-aware Windows shortcut and workflow profiles injected into planner context."""
from __future__ import annotations

import re

_DAVINCI_PROFILE = """Active app profile — DaVinci Resolve (Windows):
- Pages: shift+2 Media, shift+3 Cut, shift+4 Edit, shift+5 Fusion, shift+6 Color, shift+7 Fairlight, shift+8 Deliver.
- Playback & nav: space play/pause, j/k/l shuttle (reverse/stop/forward), left/right 1-frame step, shift+left/shift+right 1-second jump, up/down prev/next cut, home/end timeline start/end, ctrl+/ loop playback, ctrl+f cinema viewer.
- Edit timeline: ctrl+b split clip at playhead, shift+backspace ripple delete, backspace lift delete, ctrl+shift+[ trim start to playhead, ctrl+shift+] trim end to playhead, i/o mark in/out, alt+x clear in/out, a selection tool, b blade tool, t trim tool, w dynamic trim, n toggle snapping, d enable/disable clip, ctrl+alt+l link/unlink clips, shift+z fit timeline, ctrl+= / ctrl+- zoom timeline.
- Transitions, speed & markers: ctrl+t cross dissolve (video transition), shift+t audio transition, m add marker, ctrl+r retime controls, shift+r freeze frame, ctrl+s save, ctrl+z undo, ctrl+shift+z redo.
- Timeline mouse: middle-drag pans timeline, alt+scroll zooms at cursor.
- Color page: alt+s add serial node, alt+p add parallel node, alt+a auto balance, ctrl+d bypass active node, shift+d bypass all grades, ctrl+home reset grade, ctrl+alt+g grab still, ctrl+alt+w split screen.
- Pro workflows: Auto Captions (Timeline -> Create Subtitles from Audio), Voice Isolation + Normalize Audio Levels -14 LUFS (Fairlight shift+7 / Inspector Audio), Zoom Punch-In (Inspector Transform Zoom 1.0 -> 1.15 keyframes), B-Roll / PiP (V2 track + Inspector Zoom/Position), Auto Sync Audio (select video+audio -> Auto Sync Audio -> Based on Waveform).
- Deliver page workflow: press shift+8 -> pick YouTube 1080p/4K H.264 MP4 preset -> set filename/location -> click Add to Render Queue -> click Render All."""

_PREMIERE_PROFILE = """Active app profile — Adobe Premiere Pro (Windows):
- Tools & edit: v selection tool, c razor tool, ctrl+k split clip at playhead, shift+delete ripple delete, backspace delete, space play/pause, j/k/l shuttle (reverse/stop/forward), i/o mark in/out, m add marker.
- Transitions & view: ctrl+d default video transition, ctrl+shift+d default audio transition, \\ fit timeline, =/- zoom timeline, up/down prev/next edit, left/right 1-frame step.
- Export & save: ctrl+m export media, ctrl+s save, ctrl+z undo, ctrl+shift+z redo."""

_CAPCUT_PROFILE = """Active app profile — CapCut (Windows):
- Tools & edit: a selection tool, b split/blade tool, ctrl+b split clip at playhead, shift+delete ripple delete, backspace delete, space play/pause, j/k/l shuttle, i/o mark in/out, m marker.
- Timeline & export: ctrl+= / ctrl+- zoom timeline, ctrl+e or ctrl+m export, ctrl+s save, ctrl+z undo, ctrl+shift+z redo."""

_VSCODE_PROFILE = """Active app profile — VS Code / Antigravity / Cursor (Windows):
- Navigation: ctrl+p quick open file, ctrl+shift+p command palette, ctrl+g go to line, ctrl+home top of file, ctrl+end bottom of file, pagedown/pageup page through code, ctrl+` toggle terminal, ctrl+b toggle sidebar, ctrl+shift+f search across files.
- Editing: ctrl+f find, ctrl+h find and replace, ctrl+/ toggle line comment, f2 rename symbol, ctrl+. quick fix, paste for multi-line code blocks, ctrl+s save, ctrl+z undo, ctrl+shift+z redo.
- Full-file code & security reviews (when reviewing, auditing, or hunting bugs across a file that extends off-screen):
  1. Do NOT modify the user's code during a review unless they asked to edit/fix it.
  2. Click inside the code editor pane, jump to top (press ctrl+home) if lines above are hidden, and step downward with press pagedown (or scroll X Y 0 600) until you have inspected the relevant sections (imports, secret key, session cookies, auth checks, DB connections, SQL queries, routes).
  3. Emit a brief note "Lines/Section: key findings" on EVERY section you inspect so earlier findings stay in context across turns — never scroll back up just to re-read.
  4. When done reviewing, highlight any key visible line if helpful and finish with a clear, comprehensive say "..." covering all sections reviewed, followed by done "summary"."""

_BROWSER_PROFILE = """Active app profile — Web Browser (Chrome / Edge / Firefox, Windows):
- Navigation & tabs: ctrl+l focus address bar, ctrl+t new tab, ctrl+w close tab, ctrl+shift+t reopen closed tab, ctrl+tab next tab, ctrl+shift+tab previous tab, ctrl+f find on page, alt+left back, alt+right forward, ctrl+r reload, ctrl+=/ctrl+- zoom.
- DevTools & live CSS/DOM inspection: ctrl+shift+c opens DevTools AND activates the Element Picker in one step (then click the target element on the page to inspect its HTML, Styles, and Computed CSS rules). f12 or ctrl+shift+i toggles DevTools; ctrl+shift+j opens Console; ctrl+shift+p inside DevTools opens the DevTools Command Menu. Never tell the user to open DevTools or inspect an element manually — press ctrl+shift+c (or f12), click the element yourself, and confirm the exact CSS/DOM/Console cause in the next screenshot."""

_PHOTOSHOP_PROFILE = """Active app profile — Adobe Photoshop (Windows):
- Tools: v move, b brush, e eraser, m marquee, l lasso, w quick select, c crop, t type, h hand, z zoom.
- Layers & transform: ctrl+j duplicate layer, ctrl+t free transform, ctrl+d deselect, ctrl+shift+n new layer, ctrl+0 fit on screen, ctrl+s save, ctrl+z undo, ctrl+shift+z redo."""

_BLENDER_PROFILE = """Active app profile — Blender (Windows):
- Transform & modeling: g grab/move, r rotate, s scale (press x/y/z to lock axis), tab toggle Object/Edit mode, shift+a add menu, e extrude, ctrl+b bevel, x delete, a select all, alt+a deselect all, f3 operator search.
- Viewport & render: middle-drag orbit, shift+middle-drag pan, n sidebar, t toolbar, z shading pie, space play animation, f12 render image, ctrl+s save, ctrl+z undo, ctrl+shift+z redo."""

_EXCEL_PROFILE = """Active app profile — Microsoft Excel (Windows):
- CRITICAL NEW WORKBOOK RULE: If the user asks to create a NEW spreadsheet/workbook and Excel is ALREADY open (frontmost or listed in Open apps), call open "Excel" to focus it, then press ctrl+n for a brand-new blank workbook — NEVER overwrite the user's currently open sheet! If Excel lands on the Start screen, click Blank workbook or press return.
- High-impact visual redesign of an existing messy/hard-to-read spreadsheet (preserve all existing data! Do NOT stop at just AutoFit — deliver a complete visual upgrade!):
  1. Focus the workbook and click inside the main data table (below any top summary/title rows) or press ctrl+home.
  2. Instant professional Table styling (dark header row + white bold text + alternating banded rows + filter dropdowns + clean borders in ONE move!): click a cell inside the main data table, press ctrl+t, verify the Create Table dialog range includes the data table, and press return.
  3. Clean modern typography & generous breathing room across the whole sheet: select all used cells (ctrl+a), set font to Segoe UI or Calibri 11pt (alt+h -> f -> f -> type "Segoe UI" -> return; alt+h -> f -> s -> type "11" -> return), and enable Vertical Middle Align (alt+h -> a -> m).
  4. Eliminate every clipped cell or ### immediately: with the sheet selected (ctrl+a), AutoFit all column widths (alt+h -> o -> i), AutoFit all row heights (alt+h -> o -> a), and enable Wrap Text (alt+h -> w) for long notes/description columns.
  5. Polish header & title blocks: if there is a top title or network summary block above the main table, style its header cell bold + larger font (ctrl+b, alt+h -> f -> g) with a clean subtle fill (alt+h -> h) and clean borders (alt+h -> b -> a).
  6. Freeze the header row so scrolling stays effortless: select the row directly below the main table header and press alt+w -> f -> f (or alt+w -> f -> r for row 1).
  7. Batch reliable key sequences (6-8 commands per turn) so the full redesign finishes fast; verify the final screenshot visibly looks polished, then emit say "brief summary of redesign" before done "summary".
- Fast table entry: press ctrl+g (Go To), type "A1", press return (or click the Name Box) to jump to A1 cleanly; then use paste "Header1\\tHeader2\\nVal1\\t=SUM(B2:B5)" to populate entire multi-row, multi-column tables and formulas in ONE shot (\\t = next column, \\n = next row).
- Formatting & layout: ctrl+t Format as Table, ctrl+b bold, ctrl+1 format cells, alt+= AutoSum, ctrl+shift+l toggle filters, alt+h b a all borders, alt+h o i AutoFit columns, alt+h o a AutoFit rows.
- Cells & sheets: f2 edit cell, ctrl+arrow jump to data edge, ctrl+shift+arrow select to edge, ctrl+space select column, shift+space select row, ctrl+f find, ctrl+h replace, ctrl+pageup/ctrl+pagedown switch sheets, ctrl+s save, ctrl+z undo, ctrl+y redo."""

_WORD_PROFILE = """Active app profile — Microsoft Word (Windows):
- CRITICAL NEW DOCUMENT RULE: If Word is ALREADY open (frontmost or in Open apps) and the user wants a new document, focus Word with open "Word" then press ctrl+n for a fresh blank document — NEVER overwrite an existing open document!
- Filling out AND redesigning an existing Word document (ACT ON TURN 1 — NEVER get stuck scrolling or wipe existing styling!):
  - NEVER run ctrl+a followed by ctrl+shift+n — that wipes ALL existing headings, title styling, and colors, making the document look worse! Preserve existing styling and ONLY press ctrl+shift+n on a brand-new blank line right before pasting new body text.
  - NEVER press ctrl+shift+8 (Show/Hide ¶) — it wastes turns and adds clutter!
  - NEVER ping-pong between ctrl+home, ctrl+end, and scroll! When Active document text is provided in context, you ALREADY have the document's full text — do NOT scroll to re-read it!
  1. Start editing IMMEDIATELY on Turn 1: click inside the document body, jump to the end (press ctrl+end) to add rich new sections (or click directly under a sparse section heading), and start writing/styling right away.
  2. Write structured, domain-accurate sections matching the document's EXACT subject, company/team names, and tone:
     - Press return, apply Heading 2 (press ctrl+alt+2), type "Section Title", press return, switch to Normal (press ctrl+shift+n), and paste "Concise paragraph and key details..." (avoid double quotes inside paste "...").
     - Use bulleted lists (ctrl+shift+l) with bold lead-ins (ctrl+b) for action items, controls, timelines, or checklists.
  3. Upgrade visual design & typography cleanly using keyboard shortcuts (never wipe existing headings!):
     - Apply a cohesive modern Word Design Theme: press alt+g, press t, press right, press return (instant coordinated fonts, heading colors, and spacing across the whole document!).
     - Style the document title at the top (press ctrl+home, press ctrl+alt+1) and apply Heading 2 (ctrl+alt+2) to any unstyled section headings.
  4. Verify the updated document visually, then emit say "brief summary of what was added and redesigned" before done "summary".
- Editing & formatting: paste "paragraph1\\nparagraph2" for multi-line body text, ctrl+b bold, ctrl+i italic, ctrl+u underline, ctrl+alt+1/2/3 headings, ctrl+shift+n normal style, ctrl+shift+l bullets, ctrl+e center, ctrl+l left align, ctrl+f find, ctrl+h replace, ctrl+s save, ctrl+z undo, ctrl+y redo."""

_POWERPOINT_PROFILE = """Active app profile — Microsoft PowerPoint (Windows):
- New deck & slides: if PowerPoint is ALREADY open and user wants a new presentation, focus it with open "PowerPoint" then press ctrl+n (never overwrite the open deck!). Press ctrl+m to insert a new slide, ctrl+d duplicate slide/shape, f5 start slideshow from beginning, shift+f5 present from current slide.
- Editing: use paste for multi-line slide bullet text, ctrl+b bold, ctrl+i italic, ctrl+s save, ctrl+z undo, ctrl+y redo."""

_EXPLORER_PROFILE = """Active app profile — Windows File Explorer:
- Navigation: ctrl+l or alt+d focus address bar, ctrl+f search current folder, alt+left back, alt+right forward, alt+up parent folder, ctrl+t new tab, ctrl+w close tab.
- File actions: ctrl+shift+n new folder, f2 rename selected item, enter open, ctrl+c copy, ctrl+x cut, ctrl+v paste, ctrl+z undo."""

_TERMINAL_PROFILE = """Active app profile — Windows Terminal / PowerShell:
- Tabs & panes: ctrl+shift+t new tab, ctrl+shift+w close pane/tab, ctrl+tab next tab, alt+shift+d split pane, ctrl+l clear screen, ctrl+c cancel running command.
- Input: use paste or ctrl+shift+v to paste commands cleanly, ctrl+shift+c copy selection. Never run destructive shell commands."""

_OUTLOOK_PROFILE = """Active app profile — Microsoft Outlook (Windows):
- Mail shortcuts: ctrl+n new email, ctrl+r reply, ctrl+shift+r reply all, ctrl+f forward, ctrl+e search mail, tab move between To/Subject/Body, paste for multi-line email drafts.
- Safety: NEVER press ctrl+enter or click Send unless the user explicitly asked to send the email."""

_CHAT_PROFILE = """Active app profile — Slack / Microsoft Teams / Discord (Windows):
- Navigation: ctrl+k quick jump to channel or DM (ctrl+e search in Teams), ctrl+f search in channel, alt+left/alt+right history.
- Composing: shift+enter inserts a newline without sending, paste inserts multi-line drafts cleanly. NEVER press enter to send a message unless the user explicitly asked to send."""

_NOTION_PROFILE = """Active app profile — Notion (Windows):
- Navigation & blocks: ctrl+p or ctrl+k quick find/switch page, ctrl+n new page, type "/" for slash block menu (headings, tables, callouts), paste for multi-line notes or Markdown.
- Editing: ctrl+b bold, ctrl+i italic, ctrl+shift+h last text color, ctrl+shift+l toggle dark mode, ctrl+z undo, ctrl+shift+z redo."""

_FIGMA_PROFILE = """Active app profile — Figma (Windows):
- Tools: v move, f frame, r rectangle, o ellipse, l line, t text, p pen, k scale, c comment, h hand tool.
- Layout & actions: shift+a add auto layout, ctrl+g group, ctrl+alt+g frame selection, ctrl+d duplicate, ctrl+/ or ctrl+k quick actions search, shift+1 zoom to fit, ctrl+z undo, ctrl+shift+z redo."""


# Prompt mention detectors -> canonical app key (ordered most specific first).
_PROMPT_MENTIONS: tuple[tuple[re.Pattern[str], str], ...] = (
    (re.compile(r"\b(?:excel|spreadsheet|workbook|xlsx?)\b", re.I), "excel"),
    (
        re.compile(
            r"\b(?:microsoft\s+word|ms\s+word|winword|docx?|word\s+doc(?:ument)?|"
            r"(?:in|into|open|launch|create\s+(?:a\s+)?(?:new\s+)?|new)\s+word)\b",
            re.I,
        ),
        "winword",
    ),
    (re.compile(r"\b(?:powerpoint|power\s+point|powerpnt|pptx?|slide\s+deck)\b", re.I), "powerpnt"),
    (re.compile(r"\b(?:davinci(?:\s+resolve)?)\b", re.I), "davinci resolve"),
    (re.compile(r"\b(?:premiere(?:\s+pro)?)\b", re.I), "premiere"),
    (re.compile(r"\bcapcut\b", re.I), "capcut"),
    (re.compile(r"\b(?:vs\s*code|visual\s+studio\s+code|antigravity|cursor)\b", re.I), "vscode"),
    (
        re.compile(
            r"\b(?:google\s+chrome|chrome|microsoft\s+edge|msedge|firefox|brave|"
            r"dev\s*tools|inspect\s+element|flexbox|css\s+(?:rule|grid)|dom)\b",
            re.I,
        ),
        "chrome",
    ),
    (re.compile(r"\bphotoshop\b", re.I), "photoshop"),
    (re.compile(r"\bblender\b", re.I), "blender"),
    (re.compile(r"\b(?:file\s+explorer|windows\s+explorer)\b", re.I), "explorer"),
    (re.compile(r"\b(?:windows\s+terminal|powershell|pwsh|command\s+prompt)\b", re.I), "windowsterminal"),
    (re.compile(r"\boutlook\b", re.I), "outlook"),
    (re.compile(r"\b(?:slack|microsoft\s+teams|ms\s+teams|discord)\b", re.I), "slack"),
    (re.compile(r"\bnotion\b", re.I), "notion"),
    (re.compile(r"\bfigma\b", re.I), "figma"),
)


def _normalize_app(frontmost_app: str | None) -> str:
    if not isinstance(frontmost_app, str):
        return ""
    s = frontmost_app.strip().lower()
    if s.endswith(".exe"):
        s = s[:-4]
    elif s.endswith(".app"):
        s = s[:-4]
    return re.sub(r"\s+", " ", s).strip()


def is_davinci_resolve(frontmost_app: str | None) -> bool:
    """True when `frontmost_app` identifies DaVinci Resolve."""
    norm = _normalize_app(frontmost_app)
    if not norm:
        return False
    return "davinci" in norm or norm == "resolve" or bool(re.search(r"\bresolve\b", norm))


def is_code_editor(frontmost_app: str | None) -> bool:
    """True when `frontmost_app` identifies VS Code, Antigravity, or Cursor."""
    norm = _normalize_app(frontmost_app)
    if not norm:
        return False
    return (
        norm in {"code", "code - insiders", "vscode", "vs code", "cursor", "antigravity"}
        or "visual studio code" in norm
        or "antigravity" in norm
        or bool(re.search(r"\b(?:vscode|cursor)\b", norm))
    )


def uses_ctrl_shift_z_redo(frontmost_app: str | None) -> bool:
    """True for apps where Redo is Ctrl+Shift+Z rather than Ctrl+Y on Windows."""
    norm = _normalize_app(frontmost_app)
    if not norm:
        return False
    if is_davinci_resolve(norm):
        return True
    if norm in {"code", "code - insiders", "vscode", "vs code", "cursor", "antigravity", "figma", "notion"}:
        return True
    for token in (
        "visual studio code",
        "antigravity",
        "cursor",
        "premiere",
        "capcut",
        "photoshop",
        "blender",
        "figma",
        "notion",
    ):
        if token in norm:
            return True
    return False


def profile_for_app(frontmost_app: str | None) -> str | None:
    """Return concise Windows shortcut & workflow guidance for `frontmost_app`, or None."""
    norm = _normalize_app(frontmost_app)
    if not norm:
        return None
    if is_davinci_resolve(norm):
        return _DAVINCI_PROFILE
    if "premiere" in norm:
        return _PREMIERE_PROFILE
    if "capcut" in norm:
        return _CAPCUT_PROFILE
    if (
        norm in {"code", "code - insiders", "vscode", "vs code", "cursor", "antigravity"}
        or "visual studio code" in norm
        or "antigravity" in norm
        or bool(re.search(r"\b(?:vscode|cursor)\b", norm))
    ):
        return _VSCODE_PROFILE
    if any(
        token in norm
        for token in ("chrome", "msedge", "microsoft edge", "firefox", "brave", "vivaldi")
    ) or norm in {"edge", "arc"}:
        return _BROWSER_PROFILE
    if "photoshop" in norm:
        return _PHOTOSHOP_PROFILE
    if "blender" in norm:
        return _BLENDER_PROFILE
    if "excel" in norm:
        return _EXCEL_PROFILE
    if norm in {"winword", "word", "microsoft word"} or "winword" in norm or "microsoft word" in norm:
        return _WORD_PROFILE
    if norm in {"powerpnt", "powerpoint", "microsoft powerpoint"} or "powerpnt" in norm or "powerpoint" in norm:
        return _POWERPOINT_PROFILE
    if norm in {"explorer", "file explorer", "windows explorer"}:
        return _EXPLORER_PROFILE
    if (
        norm in {"windowsterminal", "windows terminal", "wt", "powershell", "pwsh", "cmd", "command prompt"}
        or "windowsterminal" in norm
        or "powershell" in norm
    ):
        return _TERMINAL_PROFILE
    if norm in {"olk", "outlook", "microsoft outlook"} or "outlook" in norm:
        return _OUTLOOK_PROFILE
    if (
        norm in {"slack", "ms-teams", "teams", "microsoft teams", "discord"}
        or any(token in norm for token in ("slack", "ms-teams", "microsoft teams", "discord"))
    ):
        return _CHAT_PROFILE
    if norm == "notion" or "notion" in norm:
        return _NOTION_PROFILE
    if norm == "figma" or "figma" in norm:
        return _FIGMA_PROFILE
    return None


def profiles_for_prompt(text: str | None, *, exclude_app: str | None = None) -> list[str]:
    """Return deduplicated app workflow profiles mentioned in a user's prompt.

    Lets the planner receive e.g. the Excel profile right on Turn 1 even when
    the user is currently in Chrome and says "create a new Excel budget".
    """
    if not isinstance(text, str) or not text.strip():
        return []
    excluded = profile_for_app(exclude_app) if exclude_app else None
    out: list[str] = []
    for pattern, app_key in _PROMPT_MENTIONS:
        if pattern.search(text):
            prof = profile_for_app(app_key)
            if prof and prof != excluded and prof not in out:
                out.append(prof)
    return out
