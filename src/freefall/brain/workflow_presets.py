"""Curated built-in multi-step pro workflow presets for spoken commands.

Matches high-value spoken phrases (e.g. "inspect css bug", "summarize this page",
"format and save", "clean up timeline", "auto color grade", "new excel report")
and returns compact, actionable multi-step context hints for the planner.
"""
from __future__ import annotations

import re
from dataclasses import dataclass


@dataclass(frozen=True)
class WorkflowPreset:
    id: str
    trigger: str
    title: str
    apps: tuple[str, ...]
    hint: str
    pattern: re.Pattern[str]


WORKFLOW_PRESETS: tuple[WorkflowPreset, ...] = (
    WorkflowPreset(
        id="inspect_css_bug",
        trigger="inspect css bug",
        title="Inspect CSS / Layout Bug in DevTools",
        apps=("chrome", "msedge", "firefox", "brave", "browser"),
        hint=(
            "Workflow preset (Inspect CSS Bug): "
            "1) Press ctrl+shift+c to open DevTools Element Picker directly (or f12 if already open). "
            "2) Click the broken element on the page so DevTools displays its HTML, Styles, and Computed CSS. "
            "3) Read the exact CSS rule, selector, and source filename:line from the updated screenshot, "
            "record it with note \"...\", then emit say \"<exact concise cause & fix>\" before done \"summary\"."
        ),
        pattern=re.compile(
            r"\b(?:inspect|debug|diagnose|check|find)\s+(?:this\s+|the\s+)?css\s+(?:bug|issue|problem|layout)\b"
            r"|\binspect\s+css\s+bug\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="summarize_this_page",
        trigger="summarize this page",
        title="Summarize Current Page / Document",
        apps=("chrome", "msedge", "firefox", "brave", "notion", "winword", "acrobat"),
        hint=(
            "Workflow preset (Summarize This Page): "
            "1) Read the visible headings, main content, and key figures on screen without clicking destructive controls. "
            "2) If key content continues below the fold and Drive/scrolling is allowed, scroll down once to check the rest; "
            "otherwise summarize what is visible right away. "
            "3) Emit a concise, natural spoken summary via say \"...\" covering the main topic and 3-4 key takeaways."
        ),
        pattern=re.compile(
            r"\b(?:summarize|summarise|tl;?dr|sum\s+up)\s+(?:this\s+|the\s+)?(?:page|article|webpage|site|tab|screen)\b"
            r"|\bsummarize\s+this\s+page\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="format_and_save",
        trigger="format and save",
        title="Format Document & Save",
        apps=("code", "vscode", "antigravity", "cursor", "windsurf"),
        hint=(
            "Workflow preset (Format and Save): "
            "1) Ensure the code editor pane is focused (prefer element #N or click inside the editor if unfocused). "
            "2) Run Format Document with press shift+alt+f, pause briefly (wait 300), then save with press ctrl+s. "
            "3) Confirm in the next screenshot that the unsaved dot cleared, then emit say \"Formatted and saved.\" and done."
        ),
        pattern=re.compile(
            r"\b(?:format|prettier|beautify|reformat)\s+(?:this\s+|the\s+)?(?:(?:file|document|code)\s+)?and\s+save\b"
            r"|\bformat\s+and\s+save\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="clean_up_timeline",
        trigger="clean up timeline",
        title="Clean Up Video Timeline",
        apps=("davinci", "resolve", "premiere", "capcut"),
        hint=(
            "Workflow preset (Clean Up Timeline): "
            "1) Switch to the Edit timeline (press shift+4 in DaVinci Resolve) and fit the full timeline (press shift+z in DaVinci or \\ in Premiere). "
            "2) Inspect gaps, muted/unused fragments, or selected dead air; use ripple delete (shift+backspace in DaVinci, shift+delete in Premiere/CapCut) so clips close cleanly without leaving gaps. "
            "3) Verify the cleaned timeline visually before emitting say and done."
        ),
        pattern=re.compile(
            r"\b(?:clean\s*up|tidy(?:\s+up)?|organize|organise)\s+(?:the\s+|this\s+|my\s+)?timeline\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="auto_color_grade",
        trigger="auto color grade",
        title="Auto Color Grade Clip",
        apps=("davinci", "resolve", "premiere", "capcut"),
        hint=(
            "Workflow preset (Auto Color Grade): "
            "1) Switch to the Color page (press shift+6 in DaVinci Resolve). "
            "2) Add a fresh serial node (press alt+s) so the base clip remains non-destructive, then trigger Auto Balance (press alt+a or press #N on Auto Color/Balance). "
            "3) Inspect the viewer/scopes in the updated screenshot and report the grade via say before done."
        ),
        pattern=re.compile(
            r"\b(?:auto[\s-]?color[\s-]?grade|auto[\s-]?grade|auto[\s-]?color|color\s+grade\s+(?:this\s+|the\s+)?clip)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="new_excel_report",
        trigger="new excel report",
        title="Create Formatted New Excel Report",
        apps=("excel", "libreoffice", "calc"),
        hint=(
            "Workflow preset (New Excel Report): "
            "1) If Excel is already open, call open \"Excel\" and press ctrl+n for a brand-new blank workbook (NEVER overwrite the user's open sheet!). "
            "2) Jump cleanly to A1 (press ctrl+g, type \"A1\", press return) and use paste \"Header1\\tHeader2\\n...\" with real Excel formulas (=SUM(...)) to populate the whole report in one shot. "
            "3) Bold the header row (ctrl+b), select all (ctrl+a) and auto-fit columns (alt+h, o, i), verify visually, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:(?:create|build|make|start)\s+(?:a\s+)?)?new\s+(?:excel|spreadsheet)\s+report\b"
            r"|\bnew\s+excel\s+report\b",
            re.I,
        ),
    ),
    # ------------------------------------------------------------------ DaVinci Resolve Pro Multi-Step Workflows (v0.5.0)
    WorkflowPreset(
        id="davinci_cut_silence",
        trigger="cut out silence",
        title="Cut Out Silence / Remove Dead Air",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Cut Out Silence): "
            "1) Switch to Edit page (press shift+4) and fit timeline (press shift+z) or zoom into the audio waveform (press ctrl+=). "
            "2) Position the playhead at the start and end of each flat/silent audio gap and split with ctrl+b (or switch to Blade tool with b, then back to Selection tool with a). "
            "3) Select the silent segment and press shift+backspace (Ripple Delete) so the remaining clips close smoothly with no gap. "
            "4) Confirm the edit visually in the updated timeline screenshot, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:cut\s+out|remove|delete|trim(?:\s+out)?|strip)\s+(?:the\s+|all\s+)?(?:silence|dead\s+air|pauses?|quiet\s+(?:parts?|gaps?))\b"
            r"|\b(?:remove\s+dead\s+air|cut\s+out\s+silence)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_auto_captions",
        trigger="add auto captions",
        title="Add Auto Captions / Generate Subtitles",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Auto Captions): "
            "1) Switch to Edit page (press shift+4) with the target timeline open. "
            "2) Open the top menu bar Timeline -> Create Subtitles from Audio... (prefer element #N or click Timeline menu). "
            "3) Verify language, max characters per line, and caption preset in the dialog, then click Create. "
            "4) Confirm the new Subtitle track (ST1) appears above the video tracks, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:add|create|generate|make|turn\s+on)\s+(?:auto[\s-]?)?(?:captions?|subtitles?)\b"
            r"|\b(?:auto[\s-]?captions?|subtitles?\s+from\s+audio)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_cinematic_grade",
        trigger="cinematic color grade",
        title="Cinematic Color Grade / Warm Up Colors",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Cinematic Color Grade): "
            "1) Switch to Color page (press shift+6) and add a new serial node (press alt+s) so adjustments stay non-destructive. "
            "2) In Primaries Color Wheels / HDR, subtly balance Lift (deepen shadows slightly), Gamma (midtones), and Gain (highlights), then warm Temp and nudge Contrast & Saturation for a natural cinematic look. "
            "3) Check the viewer and scopes in the updated screenshot (toggle bypass with ctrl+d if comparing), then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:cinematic\s+(?:color\s+)?grade|warm\s+up\s+(?:the\s+)?(?:colors?|footage|clip|video|look)|"
            r"make\s+(?:the\s+)?(?:colors?|footage|clip)\s+(?:warmer|cinematic)|warm\s+color\s+grade)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_clean_audio",
        trigger="clean up audio",
        title="Clean Up Audio / Voice Isolation & -14 LUFS",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Clean Up Audio): "
            "1) Switch to Fairlight (press shift+7) or open Inspector -> Audio on the Edit page with the dialogue clip selected. "
            "2) Enable Voice Isolation (toggle ON and set an appropriate isolation amount to remove background noise). "
            "3) Right-click the dialogue clip(s) -> Normalize Audio Levels -> set Target Level to -14 LUFS (ITU-R BS.1770-4 / True Peak) -> Normalize. "
            "4) Verify levels and waveform visually, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:clean\s*up|fix|enhance|denoise|de[\s-]?noise|polish)\s+(?:the\s+|my\s+)?(?:audio|voice|dialogue|mic|sound)\b"
            r"|\b(?:voice\s+isolation|isolate\s+(?:the\s+)?voice|normalize\s+(?:the\s+)?audio)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_export_youtube",
        trigger="export for youtube",
        title="Export for YouTube / Render MP4",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Export for YouTube): "
            "1) Switch to Deliver page (press shift+8). "
            "2) Select the YouTube 1080p or YouTube 2160p (4K) H.264 / MP4 export preset in Render Settings, confirm filename and output location. "
            "3) Click Add to Render Queue, verify the job appears in the Render Queue panel on the right, then click Render All. "
            "4) Confirm rendering started in the updated screenshot, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:export|render)\s+(?:this\s+|the\s+)?(?:video|timeline|project|clip)?\s*(?:for|to)\s+(?:youtube|mp4|h\.?264)\b"
            r"|\b(?:export\s+for\s+youtube|render\s+mp4|youtube\s+(?:export|render))\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_zoom_punch_in",
        trigger="zoom punch in",
        title="Add Zoom Punch-In Keyframes",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Zoom Punch-In): "
            "1) On Edit page (press shift+4), select the clip at the playhead and open Inspector -> Video -> Transform. "
            "2) Click the Zoom keyframe diamond at 1.000, step forward a few frames (or split the punch-in segment with ctrl+b), and set Zoom X/Y to 1.150 (adjusting Position Y slightly to keep eyes framed). "
            "3) Verify the tighter framing in the viewer, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:add\s+(?:a\s+)?)?(?:zoom\s+punch[\s-]?in|punch[\s-]?in\s+zoom|punch\s+in(?:\s+on\s+(?:this|the)\s+clip)?)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_add_broll",
        trigger="add b-roll",
        title="Add B-Roll / Picture-in-Picture on V2",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Add B-Roll / Picture-in-Picture): "
            "1) On Edit page (press shift+4), place or drag the B-roll clip onto track V2 directly above the main V1 dialogue track (leaving V1 audio untouched). "
            "2) Select the V2 clip, open Inspector -> Video -> Transform, and adjust Zoom (e.g. 0.35-0.45 for PiP or 1.0 for full cutaway) and Position X/Y (plus Cropping if needed). "
            "3) Verify the composite layout in the viewer, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:add|insert|overlay|place|put)\s+(?:a\s+|some\s+|the\s+)?b[\s-]?roll\b"
            r"|\b(?:add\s+(?:a\s+)?)?(?:picture[\s-]+in[\s-]+picture|pip\s+overlay)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="davinci_sync_audio",
        trigger="sync audio",
        title="Auto Sync Audio by Waveform",
        apps=("davinci", "resolve"),
        hint=(
            "Workflow preset (DaVinci Auto Sync Audio): "
            "1) In Media Pool (shift+2) or on the Edit timeline (shift+4), select both the camera video clip and the external audio clip together (Ctrl+click or marquee select). "
            "2) Right-click the selection -> Auto Sync Audio -> Based on Waveform (or Based on Waveform and Append Tracks to keep scratch audio). "
            "3) Verify the synced clip/waveforms align cleanly, then emit say and done."
        ),
        pattern=re.compile(
            r"\b(?:auto[\s-]?)?sync(?:hronize|hronise)?\s+(?:the\s+|my\s+)?(?:audio|sound|mic|clips?)\b"
            r"|\bsync\s+audio\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="redesign_excel_sheet",
        trigger="redesign excel sheet",
        title="Executive Excel Sheet Redesign",
        apps=("excel",),
        hint=(
            "Workflow preset (Executive Excel Redesign): "
            "1) Emit excel_redesign navy (or slate/forest if requested) to instantly style the active Excel sheet "
            "with navy bold headers, zebra row banding, subtle borders, smart AutoFit columns/rows, Wrap Text, AutoFilter, and Freeze Panes. "
            "2) Verify the refreshed screenshot and emit say \"Redesigned the spreadsheet.\" before done \"Redesigned Excel sheet\"."
        ),
        pattern=re.compile(
            r"\b(?:redesign|reformat|clean\s+up|polish|beautify|make\s+.+\s+nicer|easier\s+to\s+read)\b"
            r"[^.?!]*\b(?:excel|spreadsheet|sheet|workbook|table)\b"
            r"|\b(?:excel|spreadsheet|sheet|workbook)\b[^.?!]*\b(?:hard\s+to\s+read|easier\s+to\s+read|redesign|nicer|prettier|cleaner|polish)\b",
            re.I,
        ),
    ),
    WorkflowPreset(
        id="polish_word_document",
        trigger="polish word document",
        title="Executive Word Document Polish",
        apps=("winword", "word"),
        hint=(
            "Workflow preset (Executive Word Polish): "
            "1) If the user also asked to add/fill out content, write the tailored sections first using Active document text (press ctrl+end -> ctrl+alt+2 -> heading -> ctrl+shift+n -> paste). "
            "2) Emit word_polish navy (or slate/forest) to apply instant executive typography, clean margins, Title/Heading hierarchy, and styled tables with single-step Ctrl+Z undo. "
            "3) Inspect the updated screenshot and emit say before done."
        ),
        pattern=re.compile(
            r"\b(?:polish|redesign|beautify|make\s+.+\s+look\s+nicer|improve\s+the\s+design)\b"
            r"[^.?!]*\b(?:word|document|doc|report|plan)\b"
            r"|\bfill\s+out\b[^.?!]*\b(?:document|doc|report|plan)\b",
            re.I,
        ),
    ),
)

_SPACE_RE = re.compile(r"\s+")


def _clean_text(text: str | None) -> str:
    if not isinstance(text, str):
        return ""
    return _SPACE_RE.sub(" ", text).strip()


def match_workflow_preset(
    text: str | None,
    *,
    frontmost_app: str | None = None,
) -> WorkflowPreset | None:
    """Return the first curated WorkflowPreset matching spoken/typed `text`, or None."""
    cleaned = _clean_text(text)
    if not cleaned:
        return None
    app_norm = (frontmost_app or "").strip().lower()
    matches: list[WorkflowPreset] = [p for p in WORKFLOW_PRESETS if p.pattern.search(cleaned)]
    if not matches:
        return None
    if len(matches) == 1 or not app_norm:
        return matches[0]
    for preset in matches:
        if any(a in app_norm for a in preset.apps):
            return preset
    return matches[0]


def workflow_hint_for_prompt(
    text: str | None,
    *,
    frontmost_app: str | None = None,
) -> str | None:
    """Return the planner context hint string when `text` matches a workflow preset."""
    preset = match_workflow_preset(text, frontmost_app=frontmost_app)
    return preset.hint if preset is not None else None


def list_workflow_presets() -> list[dict[str, object]]:
    """Return a clean metadata list of all curated built-in workflow presets."""
    return [
        {
            "id": p.id,
            "trigger": p.trigger,
            "title": p.title,
            "apps": list(p.apps),
        }
        for p in WORKFLOW_PRESETS
    ]
