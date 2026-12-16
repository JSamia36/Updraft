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
