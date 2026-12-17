"""Instant commands: a small English grammar matched before any model call.

    open <app or folder>       -> open "<name>"
    scroll up|down [N]         -> scroll X Y 0 DY   (N notches of 3 lines, default 3)
    next tab | previous tab    -> press control+tab | press control+shift+tab
    zoom in | zoom out         -> press cmd+= | press cmd+-
    press <key chord>          -> press <chord>
    click | double click | right click   -> at the pointer
    type <text>                -> type "<text>"
    again | a little more      -> within 15 s of a scroll: the same scroll
                                  (a little more: half of it)

A match becomes ordinary command lines. The session runs them through the
safety gate and its mode (dry-run, background, drive) exactly like lines a
model wrote. Anything else, including a phrase that only looks like one of
these ("open the settings and turn on dark mode", "type a reply to Anna"),
returns None and goes to the model as before. No model, network or key is
needed for a match.
"""
from __future__ import annotations

import math
import re
import sys
from dataclasses import dataclass

from .act.keys import parse_combo
from .brain.app_profiles import is_code_editor, is_davinci_resolve, uses_ctrl_shift_z_redo
from .commands import MAX_TYPE_CHARS, quote

REPEAT_WINDOW_S = 15.0
NOTCH_PX = 120  # one scroll notch: 3 lines of 40 px in screenshot space
DEFAULT_NOTCHES = 3
MAX_NOTCHES = 30
MAX_OPEN_CHARS = 60

# Words that make a phrase a task for the model rather than an instant command.
_TASKY = re.compile(r"\b(and|then|in|into|on|onto|to|with|for|from|at|about|after|before|until|so|that|which|if)\b|[,;:!?]", re.I)
_ARTICLE = re.compile(r"^(a|an|the|my|some|this|that|new)\b", re.I)
_OPEN_NAME = re.compile(r"^[\w .'&+~/-]+$")
_POLITE = re.compile(
    r"^(?:please\s+|hey\s+(?:freefall|updraft)[,\s]+|(?:freefall|updraft)[,\s]+|can you\s+|could you\s+)+",
    re.I,
)
_SCROLL = re.compile(
    r"^scroll\s+(up|down)(?:\s+(?:by\s+)?(\d{1,3})(?:\s+(?:times|notches|steps|lines))?|\s+(a\s+(?:little\s+)?bit|a\s+little|a\s+lot|more))?$",
    re.I,
)
_TAB = re.compile(r"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?(next|previous|prev)\s+tab$", re.I)
_ZOOM = re.compile(r"^zoom\s+(in|out)$", re.I)
_CLICK = re.compile(r"^(double[\s-]?click|right[\s-]?click|click)(?:\s+(?:here|there|it|that))?$", re.I)
_REPEAT = re.compile(
    r"^(?:(again|once\s+more|one\s+more\s+time|keep\s+going|keep\s+scrolling|scroll\s+more|more)"
    r"|((?:a\s+)?(?:little|tiny|bit|wee)(?:\s+bit)?\s+more))$",
    re.I,
)
_WALKTHROUGH_LEAD = re.compile(
    r"^(?:(?:hey\s+(?:freefall|updraft)|freefall|updraft|please|okay|ok|alright|all\s+right|yeah|yep|yes|sure|um|uh|can\s+you|could\s+you)[,\s]+)+",
    re.I,
)
_WALKTHROUGH_TRAIL = re.compile(r"(?:[,\s]+(?:please|thanks|thank\s+you))+$", re.I)
_DAVINCI_PAGE = re.compile(
    r"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?(media|cut|edit|fusion|color|fairlight|audio|deliver|export)\s+page$",
    re.I,
)
_DAVINCI_PAGE_KEYS: dict[str, tuple[str, ...]] = {
    "media": ("shift", "2"),
    "cut": ("shift", "3"),
    "edit": ("shift", "4"),
    "fusion": ("shift", "5"),
    "color": ("shift", "6"),
    "fairlight": ("shift", "7"),
    "audio": ("shift", "7"),
    "deliver": ("shift", "8"),
    "export": ("shift", "8"),
}
_DAVINCI_COMMANDS: dict[str, tuple[str, ...]] = {
    # Playback & Navigation
    "play": ("space",),
    "pause": ("space",),
    "play pause": ("space",),
    "play/pause": ("space",),
    "reverse": ("j",),
    "rewind": ("j",),
    "play backward": ("j",),
    "stop playback": ("k",),
    "play forward": ("l",),
    "fast forward": ("l",),
    "next frame": ("right",),
    "step forward": ("right",),
    "frame forward": ("right",),
    "previous frame": ("left",),
    "prev frame": ("left",),
    "step back": ("left",),
    "frame back": ("left",),
    "jump forward": ("shift", "right"),
    "skip forward": ("shift", "right"),
    "skip forward one second": ("shift", "right"),
    "jump back": ("shift", "left"),
    "skip back": ("shift", "left"),
    "skip back one second": ("shift", "left"),
    "next cut": ("down",),
    "next edit": ("down",),
    "previous cut": ("up",),
    "prev cut": ("up",),
    "previous edit": ("up",),
    "prev edit": ("up",),
    "start of timeline": ("home",),
    "go to start": ("home",),
    "end of timeline": ("end",),
    "go to end": ("end",),
    "loop playback": ("MOD", "/"),
    "cinema viewer": ("MOD", "f"),
    "fullscreen preview": ("MOD", "f"),
    # Cutting, Trimming & Timeline
    "split": ("MOD", "b"),
    "split clip": ("MOD", "b"),
    "cut here": ("MOD", "b"),
    "split at playhead": ("MOD", "b"),
    "razor cut": ("MOD", "b"),
    "ripple delete": ("shift", "backspace"),
    "ripple delete clip": ("shift", "backspace"),
    "lift delete": ("backspace",),
    "trim start": ("MOD", "shift", "["),
    "trim to playhead": ("MOD", "shift", "["),
    "trim end": ("MOD", "shift", "]"),
    "trim out": ("MOD", "shift", "]"),
    "mark in": ("i",),
    "set in point": ("i",),
    "mark out": ("o",),
    "set out point": ("o",),
    "clear in and out": ("option", "x"),
    "clear marks": ("option", "x"),
    "selection tool": ("a",),
    "select tool": ("a",),
    "pointer tool": ("a",),
    "blade tool": ("b",),
    "razor tool": ("b",),
    "trim tool": ("t",),
    "dynamic trim": ("w",),
    "dynamic trim mode": ("w",),
    "toggle snapping": ("n",),
    "snapping": ("n",),
    "toggle clip": ("d",),
    "disable clip": ("d",),
    "enable clip": ("d",),
    "link clips": ("MOD", "option", "l"),
    "unlink clips": ("MOD", "option", "l"),
    "fit timeline": ("shift", "z"),
    "zoom to fit": ("shift", "z"),
    "zoom in timeline": ("MOD", "="),
    "zoom out timeline": ("MOD", "-"),
    # Transitions, Speed & Markers
    "add transition": ("MOD", "t"),
    "cross dissolve": ("MOD", "t"),
    "add cross dissolve": ("MOD", "t"),
    "audio transition": ("shift", "t"),
    "add audio transition": ("shift", "t"),
    "audio fade": ("shift", "t"),
    "crossfade": ("shift", "t"),
    "add marker": ("m",),
    "drop marker": ("m",),
    "place marker": ("m",),
    "retime controls": ("MOD", "r"),
    "speed controls": ("MOD", "r"),
    "freeze frame": ("shift", "r"),
    # Color Grading & Stills
    "add color node": ("option", "s"),
    "add serial node": ("option", "s"),
    "new node": ("option", "s"),
    "add parallel node": ("option", "p"),
    "bypass grade": ("MOD", "d"),
    "bypass all grades": ("shift", "d"),
    "reset grade": ("MOD", "home"),
    "grab still": ("MOD", "option", "g"),
    "split screen": ("MOD", "option", "w"),
}
_UNIVERSAL_COMMANDS: dict[str, tuple[str, ...]] = {
    "undo": ("MOD", "z"),
    "undo that": ("MOD", "z"),
    "save": ("MOD", "s"),
    "save file": ("MOD", "s"),
    "save project": ("MOD", "s"),
    "copy": ("MOD", "c"),
    "copy that": ("MOD", "c"),
    "paste": ("MOD", "v"),
    "paste that": ("MOD", "v"),
    "select all": ("MOD", "a"),
    "mute volume": ("mute",),
    "mute audio": ("mute",),
    "volume up": ("volumeup",),
    "volume down": ("volumedown",),
}
# Windows 0-ms window management & dev/browser power shortcuts.
# Canonical key names: "cmd" = Win key (0x5B), "control" = Ctrl, "option" = Alt, "`" = grave.
_WINDOWS_POWER_COMMANDS: dict[str, tuple[str, ...]] = {
    # Window management & virtual desktops
    "snap left": ("cmd", "left"),
    "snap window left": ("cmd", "left"),
    "snap right": ("cmd", "right"),
    "snap window right": ("cmd", "right"),
    "maximize window": ("cmd", "up"),
    "maximize": ("cmd", "up"),
    "minimize window": ("cmd", "down"),
    "minimize": ("cmd", "down"),
    "show desktop": ("cmd", "d"),
    "task view": ("cmd", "tab"),
    "clipboard history": ("cmd", "v"),
    "open clipboard history": ("cmd", "v"),
    "next desktop": ("control", "cmd", "right"),
    "previous desktop": ("control", "cmd", "left"),
    "prev desktop": ("control", "cmd", "left"),
    "take screenshot": ("cmd", "shift", "s"),
    "screenshot": ("cmd", "shift", "s"),
    # Dev / Browser power shortcuts
    "open devtools": ("f12",),
    "open dev tools": ("f12",),
    "toggle devtools": ("f12",),
    "toggle dev tools": ("f12",),
    "inspect element": ("control", "shift", "c"),
    "open console": ("control", "shift", "j"),
    "open dev console": ("control", "shift", "j"),
    "hard reload": ("control", "shift", "r"),
    "hard refresh": ("control", "shift", "r"),
    "reopen closed tab": ("control", "shift", "t"),
    "reopen tab": ("control", "shift", "t"),
    "format document": ("shift", "option", "f"),
    "format file": ("shift", "option", "f"),
    "comment line": ("control", "/"),
    "toggle comment": ("control", "/"),
    "command palette": ("control", "shift", "p"),
    "open command palette": ("control", "shift", "p"),
    "find on page": ("control", "f"),
}
_CODE_EDITOR_TERMINAL_PHRASES = frozenset({"open terminal", "toggle terminal", "show terminal"})
_WALKTHROUGH_COMMANDS: dict[str, str] = {
    "next": "next",
    "next step": "next",
    "continue": "next",
    "keep going": "next",
    "go on": "next",
    "next one": "next",
    "back": "prev",
    "go back": "prev",
    "previous": "prev",
    "previous step": "prev",
    "last step": "prev",
    "repeat": "repeat",
    "replay": "repeat",
    "say that again": "repeat",
    "repeat that": "repeat",
    "got it": "dismiss",
    "okay got it": "dismiss",
    "i got it": "dismiss",
    "dismiss": "dismiss",
    "done": "dismiss",
    "all done": "dismiss",
    "clear": "dismiss",
    "thanks": "dismiss",
    "thank you": "dismiss",
    "close": "dismiss",
    "hide": "dismiss",
}


_OFFICE_CONTENT_TASK = re.compile(
    r"\b(?:fill\s+out|fill\s+in|write|add|insert|append|create|expand|summarize|rewrite|"
    r"edit|change|update|replace|delete|remove|drop|sort|filter|calculate|compute|"
    r"formula|formulas|sum|average|vlookup|xlookup|pivot|chart|charts|graph|plot|"
    r"proofread|spellcheck|grammar|typo|typos|translate|highlight|explain|what|why|how|"
    r"where|who|which|check|review|audit|find|search|compare|merge|split|export|"
    r"save\s+as|print|email|send|more\s+content|more\s+details|more\s+sections|more\s+rows|more\s+columns)\b",
    re.I,
)
_OFFICE_THEME_TRAIL = r"(?:\s+(?:in|with|using)\s+(?:a\s+|the\s+)?(?:navy|blue|slate|gray|grey|forest|green)(?:\s+(?:theme|palette|style|colors?))?)?"
_EXCEL_REDESIGN_EXPLICIT = re.compile(
    r"^(?:"
    r"(?:redesign|format|reformat|restyle|style|polish|clean\s+up|tidy\s+up|beautify|spruce\s+up|fix(?:\s+the)?\s+formatting(?:\s+(?:of|on))?)"
    r"\s+(?:(?:this|the|my)\s+)?(?:excel\s+)?(?:spreadsheet|workbook|excel\s+sheet|excel\s+file|excel)"
    r"|make\s+(?:(?:this|the|my)\s+)?(?:excel\s+)?(?:spreadsheet|workbook|excel\s+sheet)\s+(?:look\s+)?(?:nicer|cleaner|better|prettier|more\s+readable|easier\s+to\s+read|executive|professional)"
    r"|(?:this|the|my)\s+(?:excel\s+)?spreadsheet\s+is\s+(?:hard\s+to\s+read|messy|ugly|hard\s+to\s+follow|unreadable)(?:[,\s]+(?:(?:can|could)\s+you\s+)?(?:please\s+)?(?:fix|format|redesign|clean|polish|improve)\s+(?:it|this)(?:\s+up)?(?:\s+for\s+me)?)?"
    r")" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)
_EXCEL_REDESIGN_FRONTMOST = re.compile(
    r"^(?:"
    r"(?:redesign|format|reformat|restyle|style|polish|clean\s+up|tidy\s+up|beautify|spruce\s+up|fix(?:\s+the)?\s+formatting(?:\s+(?:of|on))?)"
    r"\s+(?:(?:this|the|my)\s+)?(?:sheet|table|spreadsheet|workbook|excel|it)"
    r"|make\s+(?:(?:this|the|my)\s+)?(?:sheet|table|spreadsheet|workbook|it)\s+(?:look\s+)?(?:nicer|cleaner|better|prettier|more\s+readable|easier\s+to\s+read|executive|professional)"
    r"|(?:this|the|my)\s+(?:sheet|table|spreadsheet)\s+is\s+(?:hard\s+to\s+read|messy|ugly|hard\s+to\s+follow|unreadable)(?:[,\s]+(?:(?:can|could)\s+you\s+)?(?:please\s+)?(?:fix|format|redesign|clean|polish|improve)\s+(?:it|this)(?:\s+up)?(?:\s+for\s+me)?)?"
    r")" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)
_WORD_POLISH_EXPLICIT = re.compile(
    r"^(?:"
    r"(?:polish|format|reformat|restyle|redesign|style|clean\s+up|tidy\s+up|beautify|spruce\s+up|fix(?:\s+the)?\s+formatting(?:\s+(?:of|on))?)"
    r"\s+(?:(?:this|the|my)\s+)?word\s+(?:document|doc|file)"
    r"|make\s+(?:(?:this|the|my)\s+)?word\s+(?:document|doc|file)\s+(?:look\s+)?(?:nicer|cleaner|better|prettier|more\s+readable|easier\s+to\s+read|executive|professional)"
    r")" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)
_WORD_POLISH_FRONTMOST = re.compile(
    r"^(?:"
    r"(?:polish|format|reformat|restyle|redesign|style|clean\s+up|tidy\s+up|beautify|spruce\s+up|fix(?:\s+the)?\s+formatting(?:\s+(?:of|on))?)"
    r"\s+(?:(?:this|the|my)\s+)?(?:word\s+)?(?:document|doc|page|report|plan|memo|it)"
    r"|make\s+(?:(?:this|the|my)\s+)?(?:word\s+)?(?:document|doc|report|plan|memo|it)\s+(?:look\s+)?(?:nicer|cleaner|better|prettier|more\s+readable|easier\s+to\s+read|executive|professional)"
    r")" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)


def _is_excel_app(app: str | None) -> bool:
    return isinstance(app, str) and "excel" in app.lower()


def _is_word_app(app: str | None) -> bool:
    if not isinstance(app, str):
        return False
    low = app.lower()
    if "wordpad" in low:
        return False
    return "winword" in low or "microsoft word" in low or low.strip() == "word"


def _extract_office_theme(low: str) -> str:
    if re.search(r"\b(?:slate|gray|grey)\b", low):
        return "slate"
    if re.search(r"\b(?:forest|green)\b", low):
        return "forest"
    return "navy"


_EXCEL_TOTALS_RE = re.compile(
    r"^(?:add|insert|append|create)\s+(?:a\s+|an\s+|the\s+)?(?:grand\s+)?totals?\s+row(?:\s+(?:to|on)\s+(?:this|the|my)\s+(?:excel\s+)?(?:sheet|spreadsheet|table))?$",
    re.I,
)
_EXCEL_CLEAN_RE = re.compile(
    r"^(?:(?:clean(?:\s+up)?|dedupe|deduplicate)\s+(?:(?:this|the|my)\s+)?(?:excel\s+)?(?:spreadsheet|sheet|table|data)(?:\s+data)?|remove\s+duplicates(?:\s+(?:from|in|on)\s+(?:this|the|my)\s+(?:excel\s+)?(?:sheet|spreadsheet|table))?)$",
    re.I,
)
_EXCEL_CHART_RE = re.compile(
    r"^(?:add|insert|create|make)\s+(?:a\s+|an\s+)?(?:(column|bar|line|pie)\s+)?chart(?:\s+(?:of|for|from|to|on)\s+(?:this|the|my)\s+(?:excel\s+)?(?:sheet|spreadsheet|table|data))?$",
    re.I,
)
_WORD_TOC_RE = re.compile(
    r"^(?:add|insert|create|generate)\s+(?:a\s+|an\s+|the\s+)?table\s+of\s+contents(?:\s+(?:to|in|at\s+the\s+top\s+of)\s+(?:this|the|my)\s+(?:word\s+)?(?:document|doc))?$",
    re.I,
)
_PPT_POLISH_EXPLICIT = re.compile(
    r"^(?:polish|format|reformat|restyle|redesign|clean\s+up|beautify|style)\s+(?:(?:this|the|my)\s+)?(?:powerpoint|ppt|presentation|slide\s*deck|slides)" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)
_PPT_POLISH_FRONTMOST = re.compile(
    r"^(?:polish|format|reformat|restyle|redesign|clean\s+up|beautify|style)\s+(?:(?:this|the|my)\s+)?(?:powerpoint|ppt|presentation|slide\s*deck|slides|deck|it)" + _OFFICE_THEME_TRAIL + r"(?:\s+for\s+me)?$",
    re.I,
)
_DAVINCI_CAPTIONS_RE = re.compile(
    r"^(?:(?:generate|create|make|add)\s+(?:auto[\s-]?)?(?:captions|subtitles)|auto[\s-]?captions?)(?:\s+(?:in|for)\s+(?:davinci|resolve|this\s+clip|this\s+timeline))?$",
    re.I,
)
_DAVINCI_SILENCES_RE = re.compile(
    r"^(?:(?:detect|find|mark|highlight)\s+(?:all\s+)?(?:silences?|dead\s+air|pauses?)|auto[\s-]?jumpcut(?:\s+markers?)?)(?:\s+(?:in|on)\s+(?:davinci|resolve|this\s+clip|this\s+timeline))?$",
    re.I,
)
_DAVINCI_PUNCH_IN_RE = re.compile(
    r"^punch\s+in(?:\s+(?:by\s+)?(\d{1,3})\s*%?)?(?:\s+(?:on\s+)?(?:this\s+clip|here))?$",
    re.I,
)
_DAVINCI_NAMED_MARKER_RE = re.compile(
    r"^(?:drop|add|place)\s+(?:a\s+)?(?:(blue|cyan|green|yellow|red|pink|purple|fuchsia|rose|lavender|sky|mint|lemon|sand|cocoa|cream)\s+)?(?:chapter\s+)?marker\s+(?:called|named)\s+(.+)$",
    re.I,
)


def _is_ppt_app(app: str | None) -> bool:
    return isinstance(app, str) and any(k in app.lower() for k in ("powerpnt", "powerpoint"))


def _match_office_instant(raw_text: str, frontmost_app: str | None) -> Intent | None:
    """Match strictly formatting/COM-safe Office & DaVinci requests for 0-ms execution."""
    s = _clean(raw_text.rstrip(" ?").strip())
    if not s or len(s) > 120:
        return None
    low = re.sub(r"\s+", " ", s.lower()).rstrip(" ?").strip()

    # DaVinci Resolve API 0-ms power macros (captions, silences, punch-in, named marker)
    dv_explicit = ("davinci" in low or "resolve" in low)
    if is_davinci_resolve(frontmost_app) or dv_explicit:
        if _DAVINCI_CAPTIONS_RE.match(low):
            return Intent("davinci_captions")
        if _DAVINCI_SILENCES_RE.match(low):
            return Intent("davinci_silences")
        m_pi = _DAVINCI_PUNCH_IN_RE.match(low)
        if m_pi:
            pct = m_pi.group(1) or "15"
            return Intent("davinci_punch_in", text=pct)
        m_mk = _DAVINCI_NAMED_MARKER_RE.match(s.rstrip(" ?").strip())
        if m_mk:
            color = (m_mk.group(1) or "Blue").capitalize()
            raw_name = m_mk.group(2).strip()
            quoted_name = _quoted(raw_name)
            name = quoted_name if quoted_name is not None else raw_name
            if (
                name
                and len(name) <= 60
                and (quoted_name is not None or (not _TASKY.search(name) and len(name.split()) <= 5))
            ):
                return Intent("davinci_marker", text=f"{color}|{name}")

    if sys.platform != "win32":
        return None

    # Safe explicit Excel COM utilities (totals, clean/dedupe, chart) & Word TOC & PowerPoint polish
    if _is_excel_app(frontmost_app) or "excel" in low or "spreadsheet" in low or "sheet" in low:
        if _EXCEL_TOTALS_RE.match(low) and (_is_excel_app(frontmost_app) or "excel" in low or "spreadsheet" in low or "sheet" in low):
            lbl = "Grand Total" if "grand total" in low else "Total"
            return Intent("excel_add_totals", text=lbl)
        if _EXCEL_CLEAN_RE.match(low) and (_is_excel_app(frontmost_app) or "excel" in low or "spreadsheet" in low):
            return Intent("excel_clean_data")
        m_ch = _EXCEL_CHART_RE.match(low)
        if m_ch and (_is_excel_app(frontmost_app) or "excel" in low or "spreadsheet" in low):
            return Intent("excel_add_chart", text=(m_ch.group(1) or "column").lower())

    if _WORD_TOC_RE.match(low) and (_is_word_app(frontmost_app) or "word" in low):
        return Intent("word_add_toc")

    if _OFFICE_CONTENT_TASK.search(low):
        return None
    if _EXCEL_REDESIGN_EXPLICIT.match(low) or (
        _is_excel_app(frontmost_app) and _EXCEL_REDESIGN_FRONTMOST.match(low)
    ):
        return Intent("excel_redesign", text=_extract_office_theme(low))
    if _WORD_POLISH_EXPLICIT.match(low) or (
        _is_word_app(frontmost_app) and _WORD_POLISH_FRONTMOST.match(low)
    ):
        return Intent("word_polish", text=_extract_office_theme(low))
    if _PPT_POLISH_EXPLICIT.match(low) or (
        _is_ppt_app(frontmost_app) and _PPT_POLISH_FRONTMOST.match(low)
    ):
        return Intent("ppt_polish", text=_extract_office_theme(low))
    return None


class InstantError(ValueError):
    """A matched command that cannot run here; the message is for the user."""


@dataclass(frozen=True)
class Intent:
    kind: str  # open | scroll | press | click | type | repeat
    text: str = ""  # open: the name; type: the text
    keys: tuple[str, ...] = ()
    dx: int = 0
    dy: int = 0
    button: str = "left"
    count: int = 1
    scale: float = 1.0  # repeat: 1 = again, 0.5 = a little more


def _clean(text: str) -> str:
    s = text.strip().replace("’", "'")
    s = _POLITE.sub("", s)
    s = s.rstrip(" .!").strip()
    s = re.sub(r"[, ]+please$", "", s, flags=re.I)
    return s.rstrip(" .!").strip()


def match_walkthrough(text: str) -> str | None:
    """Match a short hands-free Guide walkthrough control phrase, or None.

    Strict whole-utterance matching (after stripping punctuation and polite
    fillers) ensures follow-up questions like "what does the next line do?"
    or "got it, now explain line 12" never false-trigger.
    """
    if not isinstance(text, str) or "\n" in text.strip() or len(text) > 80:
        return None
    s = text.strip().replace("’", "'").rstrip(" .!?").strip()
    if not s:
        return None
    low = re.sub(r"\s+", " ", s).lower()
    action = _WALKTHROUGH_COMMANDS.get(low)
    if action is not None:
        return action
    low = _WALKTHROUGH_LEAD.sub("", low).strip()
    low = _WALKTHROUGH_TRAIL.sub("", low).strip()
    return _WALKTHROUGH_COMMANDS.get(low)


def _quoted(s: str) -> str | None:
    s = s.strip()
    if len(s) >= 2 and s[0] == s[-1] and s[0] in "\"'“":
        return s[1:-1]
    if len(s) >= 2 and s[0] == "“" and s[-1] == "”":
        return s[1:-1]
    return None


def _resolve_mod(keys: tuple[str, ...]) -> tuple[str, ...]:
    mod = "control" if sys.platform == "win32" else "cmd"
    return tuple(mod if k == "MOD" else k for k in keys)


def match(
    text: str,
    *,
    last_scroll: tuple[float, int, int] | None = None,
    now: float | None = None,
    frontmost_app: str | None = None,
) -> Intent | None:
    """The instant command `text` asks for, or None (send it to the model).

    `last_scroll` is (time, dx, dy) of the last scroll that ran in this
    session; "again" and "a little more" match only within 15 s of it.
    `frontmost_app` enables app-scoped 0-ms editing shortcuts (e.g. DaVinci Resolve).
    """
    if not isinstance(text, str) or "\n" in text.strip() or len(text) > MAX_TYPE_CHARS + 16:
        return None
    s = _clean(text)
    if not s:
        return None
    low = re.sub(r"\s+", " ", s.lower())
    verb, _, rest = s.partition(" ")
    verb = verb.lower()
    rest = rest.strip()

    if verb == "type" and rest:
        q = _quoted(rest)
        if q is not None:
            body = q
        else:
            # Unquoted: literal text only when it does not read like a task
            # ("type a reply to Anna" goes to the model; quote it to type it).
            body = rest
            if _ARTICLE.match(body) or _TASKY.search(body):
                return None
        if not body or len(body) > MAX_TYPE_CHARS or "\n" in body or not body.isprintable():
            return None
        return Intent("type", text=body)

    # Check strictly formatting-only Windows Office COM shortcuts BEFORE generic
    # `_WINDOWS_POWER_COMMANDS` so "format document" in Microsoft Word runs `word_polish`
    # while "format document" in VS Code still runs Shift+Alt+F.
    office_intent = _match_office_instant(text, frontmost_app)
    if office_intent is not None:
        return office_intent

    # Check Windows 0-ms power shortcuts BEFORE generic `open <app>` so phrases like
    # "open devtools", "open console", "open clipboard history", "open command palette",
    # and VS Code's "open terminal" map directly to their 0-ms shortcut.
    if sys.platform == "win32":
        if low in _CODE_EDITOR_TERMINAL_PHRASES and is_code_editor(frontmost_app):
            return Intent("press", keys=("control", "grave"))
        win_keys = _WINDOWS_POWER_COMMANDS.get(low)
        if win_keys is not None:
            return Intent("press", keys=win_keys)

    if verb == "open" and rest:
        name = re.sub(r"^(the|my)\s+", "", rest, flags=re.I).strip()
        name = re.sub(r"\s+(app|application)$", "", name, flags=re.I).strip()
        name = re.sub(r"\s+folder$", "", name, flags=re.I).strip()
        if (
            not name
            or len(name) > MAX_OPEN_CHARS
            or len(name.split()) > 4
            or not _OPEN_NAME.match(name)
            or _ARTICLE.match(name)
            or _TASKY.search(name)
            or name.lower() in {
                "tab", "window", "it", "this", "that", "up", "a new tab", "new tab",
                "whiteboard", "blackboard", "chalkboard",
            }
        ):
            return None
        return Intent("open", text=name)

    m = _SCROLL.match(low)
    if m:
        sign = 1 if m.group(1) == "down" else -1
        notches = DEFAULT_NOTCHES
        if m.group(2):
            notches = int(m.group(2))
            if not 1 <= notches <= MAX_NOTCHES:
                return None
        elif m.group(3):
            word = m.group(3)
            notches = 8 if "lot" in word else DEFAULT_NOTCHES if word == "more" else 1
        return Intent("scroll", dy=sign * notches * NOTCH_PX)

    m = _TAB.match(low)
    if m:
        keys = ("control", "tab") if m.group(1) == "next" else ("control", "shift", "tab")
        return Intent("press", keys=keys)

    m = _ZOOM.match(low)
    if m:
        mod = "control" if sys.platform == "win32" else "cmd"
        return Intent("press", keys=(mod, "=") if m.group(1) == "in" else (mod, "-"))

    if verb == "press" and rest:
        chord = re.sub(r"^(the\s+)", "", rest, flags=re.I)
        chord = re.sub(r"\s+(key|keys)$", "", chord, flags=re.I).strip()
        words = chord.replace("+", " ").split()
        if not words or len(words) > 5:
            return None
        keys = parse_combo("+".join(words))
        if keys is None:
            return None
        return Intent("press", keys=tuple(keys))

    m = _CLICK.match(low)
    if m:
        word = m.group(1).replace("-", "").replace(" ", "")
        if word == "doubleclick":
            return Intent("click", count=2)
        if word == "rightclick":
            return Intent("click", button="right")
        return Intent("click")

    m = _REPEAT.match(low)
    if m and last_scroll is not None and now is not None:
        t, dx, dy = last_scroll
        if 0 <= now - t <= REPEAT_WINDOW_S and (dx or dy):
            return Intent("repeat", dx=dx, dy=dy, scale=0.5 if m.group(2) else 1.0)

    # DaVinci Resolve 0-ms editing commands: strictly scoped to Resolve.
    if is_davinci_resolve(frontmost_app):
        pm = _DAVINCI_PAGE.match(low)
        if pm:
            return Intent("press", keys=_DAVINCI_PAGE_KEYS[pm.group(1).lower()])
        dv_keys = _DAVINCI_COMMANDS.get(low)
        if dv_keys is not None:
            return Intent("press", keys=_resolve_mod(dv_keys))

    # Universal 0-ms editing & media commands (refused in Guide mode by Brain/WireSink).
    if low in {"redo", "redo that"}:
        if sys.platform != "win32":
            return Intent("press", keys=("cmd", "shift", "z"))
        if uses_ctrl_shift_z_redo(frontmost_app):
            return Intent("press", keys=("control", "shift", "z"))
        return Intent("press", keys=("control", "y"))
    if low in {"switch window", "switch app"}:
        keys = ("option", "tab") if sys.platform == "win32" else ("cmd", "tab")
        return Intent("press", keys=keys)
    uni_keys = _UNIVERSAL_COMMANDS.get(low)
    if uni_keys is not None:
        return Intent("press", keys=_resolve_mod(uni_keys))
    return None


def _scaled(v: int, k: float) -> int:
    """`v` times `k`, at least one 40 px line, same direction."""
    if not v:
        return 0
    return int(math.copysign(max(40, round(abs(v) * k)), v))


def plan(intent: Intent, width: int, height: int, pointer: tuple[int, int] | None = None) -> list[str]:
    """Command lines for `intent` on a frame of `width` x `height` pixels.

    `pointer` is the user's pointer in that frame's pixels, or None when it
    is unknown or outside the frame. Scrolls land at the pointer when known
    (the pointer then does not jump), else at the frame centre. A click
    needs the pointer.
    """
    if width <= 0 or height <= 0:
        raise InstantError("no screen frame yet")
    if pointer is not None and not (0 <= pointer[0] < width and 0 <= pointer[1] < height):
        pointer = None
    x, y = pointer if pointer is not None else (width // 2, height // 2)
    k = intent.kind
    if k == "scroll":
        return [f"scroll {x} {y} {intent.dx} {intent.dy}"]
    if k == "repeat":
        return [f"scroll {x} {y} {_scaled(intent.dx, intent.scale)} {_scaled(intent.dy, intent.scale)}"]
    if k == "press":
        return ["press " + "+".join(intent.keys)]
    if k == "type":
        return ["type " + quote(intent.text)]
    if k == "open":
        return ["open " + quote(intent.text)]
    if k == "excel_redesign":
        theme = intent.text if intent.text in ("navy", "slate", "forest") else "navy"
        return [f"excel_redesign {theme}"]
    if k == "excel_add_totals":
        lbl = intent.text.strip() or "Total"
        return [f"excel_add_totals {quote(lbl)}"]
    if k == "excel_clean_data":
        return ["excel_clean_data"]
    if k == "excel_add_chart":
        ctype = intent.text if intent.text in ("column", "bar", "line", "pie") else "column"
        return [f"excel_add_chart {ctype}"]
    if k == "word_polish":
        theme = intent.text if intent.text in ("navy", "slate", "forest") else "navy"
        return [f"word_polish {theme}"]
    if k == "word_add_toc":
        return ["word_add_toc"]
    if k == "ppt_polish":
        theme = intent.text if intent.text in ("navy", "slate", "forest") else "navy"
        return [f"ppt_polish {theme}"]
    if k == "davinci_captions":
        return ["davinci_captions"]
    if k == "davinci_silences":
        return ["davinci_silences"]
    if k == "davinci_punch_in":
        pct = intent.text.strip() or "15"
        return [f"davinci_punch_in {pct}"]
    if k == "davinci_marker":
        color, _, name = intent.text.partition("|")
        return [f"davinci_marker {color or 'Blue'} {quote(name or 'Marker')}"]
    if k == "click":
        if pointer is None:
            raise InstantError("Point at what to click, then hold the talk keys and say “click”: "
                               "the pointer is not over the screen Freefall sees.")
        if intent.count == 2:
            return [f"double {x} {y}"]
        return [f"click {x} {y}" + (" right" if intent.button == "right" else "")]
    raise InstantError(f"unknown instant command {k!r}")


def pointer_in_frame(gx: float, gy: float, frame, displays: dict) -> tuple[int, int] | None:
    """Global Quartz point -> pixels of `frame`, or None when outside it.

    A cropped frame (target-app capture) carries `region` [x, y, w, h] in
    global points; a whole-display frame maps through its display's origin
    and size from `session.create`.
    """
    if not (isinstance(gx, (int, float)) and isinstance(gy, (int, float)) and math.isfinite(gx) and math.isfinite(gy)):
        return None
    region = frame.meta.get("region")
    if isinstance(region, list) and len(region) == 4 and all(isinstance(v, (int, float)) for v in region):
        ox, oy, w_pt, h_pt = region
    else:
        d = displays.get(frame.meta.get("display"))
        if not d:
            return None
        try:
            ox, oy = float(d["origin"][0]), float(d["origin"][1])
            w_pt, h_pt = float(d["width_pt"]), float(d["height_pt"])
        except (KeyError, IndexError, TypeError, ValueError):
            return None
    if not (w_pt > 0 and h_pt > 0):
        return None
    lx, ly = gx - ox, gy - oy
    if not (0 <= lx < w_pt and 0 <= ly < h_pt):
        return None
    return int(lx * frame.width / w_pt), int(ly * frame.height / h_pt)
