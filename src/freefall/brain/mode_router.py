"""Zero-latency Smart Auto Mode intent router (< 0.1 ms, zero LLM calls).

Routes each user request in Auto mode to the safest matching execution mode:
  1. Explicit preview / dry-run phrases -> "dry-run"
  2. Instant commands or clear imperative / mixed action requests ->
     "drive" (when drive_consent and available), else "background" (when
     available), else "dry-run"
  3. Questions, explanations, inspections, trailing "?", or anything
     ambiguous -> "guide" (fail-safe: never clicks on ambiguous requests)
"""
from __future__ import annotations

import re

from .. import instant

_DEFAULT_MODES = frozenset({"dry-run", "background", "drive", "guide"})
_GUIDE_ONLY_INSTANT_KINDS = frozenset(
    {"guide", "walkthrough", "say", "point", "point_at", "highlight", "circle", "arrow"}
)

# Leading conversational / wake fillers that do not change imperative intent.
_WAKE_PREFIX = re.compile(
    r"^(?:(?:(?:(?:hey|ok|okay|hi|yo)\s+)?(?:up[\s-]?draft|free[\s-]?fall)|ok|okay|alright|all\s+right|"
    r"please|now|just|go\s+ahead\s+and|let'?s)[,:!\s]+)+",
    re.I,
)
_POLITE_PREFIX = re.compile(
    r"^(?:(?:(?:can|could|would|will)\s+(?:you|we)|please|just|go\s+ahead\s+and|help\s+me(?:\s+to)?(?=\s+(?!understand\b)))[,\s]+)+",
    re.I,
)
_POLITE_QUESTION_LEAD = re.compile(
    r"^(?:can|could|would|will)\s+(?:you|we)\b",
    re.I,
)
_TRAILING_POLITE_REQUEST = re.compile(
    r"(?:[,;.!]\s*|\b(?:so|and)\s+)(?:can|could|would|will)\s+(?:you|we)\s+(?P<rest>.+)$",
    re.I,
)

# Active browser DevTools / Console / Network / live DOM/CSS inspection commands -> Action.
_ACTIVE_DEVTOOLS_INSPECT = re.compile(
    r"^(?:"
    r"(?:open|launch|toggle|press\s+(?:f12|ctrl\+shift\+[cijp])|use)\b[^.?!]*\b"
    r"(?:dev\s*tools|console|network\s+tab|elements?\s+tab|element\s+picker|inspector)\b"
    r"|(?:inspect|check|look\s+(?:in|at))\s+(?:the\s+|this\s+|that\s+)?(?:browser\s+)?"
    r"(?:dev\s*tools|console|network\s+tab|elements?\s+tab|styles?\s+(?:tab|pane|panel)|computed\s+styles?|css(?:\s+rules?)?|dom|element\b)"
    r"|(?:inspect|check)\b[^.?!]*\b(?:in|with|using|via)\s+(?:browser\s+)?dev\s*tools\b"
    r"|(?:inspect|check)\b[^.?!]*\b(?:browser\s+)?(?:console|network\s+tab|elements?\s+tab|computed\s+styles?)\b"
    r")",
    re.I,
)

# Direct follow-up "do it yourself" delegation phrases -> Action.
_DIRECT_DO_IT = re.compile(
    r"^(?:"
    r"(?:just\s+)?do\s+(?:it|that|this)(?:\s+(?:for\s+me|yourself|instead|now|please|directly))*[.!]*"
    r"|go\s+ahead(?:\s+(?:and\s+(?:do|check|inspect|try|run|fix|open|apply)\s+(?:it|that|this)|please|now))*[.!]*"
    r"|you\s+(?:do|check|inspect|open|fix|click|try|run|apply)\s+(?:it|that|this)(?:\s+(?:for\s+me|yourself|instead|now|please))*[.!]*"
    r"|(?:check|inspect|open|fix|do|try|run|apply)\s+(?:it|that|this)\s+yourself(?:\s+(?:instead|now|please))*[.!]*"
    r")$",
    re.I,
)

# 1. Explicit dry-run / preview intent.
_DRY_RUN_STRONG = re.compile(
    r"\b(?:dry[\s-]?run|simulate|without\s+(?:actually\s+)?(?:clicking|acting|modifying|changing|executing)"
    r"|(?:don'?t|do\s+not)\s+(?:actually\s+)?(?:click|act|execute|make\s+changes))\b",
    re.I,
)
_PREVIEW_WORD = re.compile(r"\bpreview\b", re.I)
_PREVIEW_UI_QUESTION = re.compile(
    r"^(?:what(?:'s|\s+is|\s+does|\s+are)|where(?:'s|\s+is|\s+are)|why\b|explain\b|describe\b"
    r"|point\s+(?:to|at)\b|highlight\b|circle\b|fullscreen\s+preview\b)",
    re.I,
)

# Updraft Board / Chalkboard / Whiteboard visual tutoring -> always Guide (uses wb_* commands).
# Keeps "khan academy" recognized as a user phrasing so requests like "explain like khan academy" route to Guide.
_WHITEBOARD_TUTOR = re.compile(
    r"(?:"
    r"\bkhan\s+academy\b"
    r"|\b(?:on|using|with|in)\s+(?:a|the|your)\s+(?:white\s*board|black\s*board|chalk\s*board)\b"
    r"|^(?:open|pull\s+up|bring\s+up|show|start|use|launch)\s+(?:a\s+|the\s+|your\s+)?(?:white\s*board|black\s*board|chalk\s*board)\b"
    r"|^(?:draw|sketch|diagram|illustrate|plot|graph|solve|work\s+(?:out|through)|break\s+down)\b"
    r"[^.?!]*\b(?:white\s*board|black\s*board|chalk\s*board|step[\s-]+by[\s-]+step|visually|diagram)\b"
    r"|\b(?:quiz|test)\s+me\b"
    r"|\bpractice\s+(?:problems?|questions?|quiz|exercises?)\b"
    r"|^(?:graph|plot)\s+(?!.*\bexcel\b)(?:(?:the\s+(?:function|equation|curve|parabola|line|wave)\s+)?(?:(?:y|f\s*\(\s*x\s*\))\s*=|[0-9a-zA-Z(\-][^?!]*))"
    r")",
    re.I,
)

# Follow-up step clarification / slower / simpler / example requests -> always Guide.
_CLARIFY_FOLLOWUP = re.compile(
    r"^(?:"
    r"clarify\b"
    r"|break\s+(?:down\s+(?:this|that|it|step\b)|(?:this|that|it)\s+down)\b"
    r"|(?:explain|say|walk\s+(?:me\s+)?through|go\s+over)\s+(?:this|that|it|step\s+\d+)\s+(?:again|slower|more\s+slowly|simpler|more\s+simply|in\s+more\s+detail)\b"
    r"|explain\s+(?:why|where)\b"
    r"|(?:make|keep|put)\s+(?:this|that|it)\s+(?:simpler|easier|clearer)\b"
    r"|simplify\s+(?:this|that|it|step\b|the\s+(?:explanation|math|steps?))\b"
    r"|(?:slow\s+down|go\s+slower)\b"
    r"|(?:give(?:\s+(?:me|us))?|show(?:\s+(?:me|us))?|walk(?:\s+(?:me|us))?\s+through|work\s+through)\s+(?:a\s+|an\s+|another\s+|one\s+|one\s+more\s+)?(?:quick\s+|short\s+|simple\s+|concrete\s+|mini\s+|worked\s+)*example\b"
    r"|where\s+did\s+.+?\s+come\s+from\b"
    r"|why\s+(?:is|are|was|were|do|does|did|would|should|\d+)\b"
    r")",
    re.I,
)

# 2. How-to / hypothetical guide leads whose subordinate "and <verb>" stays an explanation.
_HOW_TO_GUIDE_LEAD = re.compile(
    r"^(?:how\s+(?:do|does|did|can|could|would|should|to)\b"
    r"|where\s+(?:do|can)\s+(?:i|we|you)\b"
    r"|what\s+happens\s+(?:if|when)\b"
    r"|(?:explain|show\s+(?:me|us)|walk\s+(?:me\s+)?through|tell\s+(?:me|us))\s+(?:how|where|what\s+happens)\b)",
    re.I,
)

# Explicit guide / question / inspection leads (fail-safe to Guide unless paired with a mixed edit clause).
_GUIDE_LEAD = re.compile(
    r"^(?:explain|what(?:'s|s)?\s+(?:is|does|do|are|was|were|would|should|happens|causes|went|wrong|kind)\b"
    r"|what(?:'s|s)\b"
    r"|why\b"
    r"|how\s+(?:do|does|did|can|could|would|should|to|is|are|'s)\b"
    r"|where(?:'s|s|\s+(?:is|are|do|does|did|was|were|can))\b"
    r"|which\b|who\b|when\b"
    r"|(?:is|are|was|were|does|do|did|should|has|have|am)\s+(?:this|that|there|these|those|it|i|we|my|the)\b"
    r"|show\s+(?:me|us|where|how)\b"
    r"|point\s+(?:to|at|out)\b"
    r"|highlight\b|circle\b|annotate\b"
    r"|walk\s+(?:me\s+)?through\b|guide\s+me\b"
    r"|tell\s+(?:me|us)\b"
    r"|describe\b|summari[sz]e\b|summary\b"
    r"|read\s+(?:this|that|the|line|out|what|it)\b"
    r"|check\s+(?:this|that|the|my|if|whether|for|it)\b"
    r"|review\s+(?:this|that|the|my|code|line|it)\b"
    r"|inspect\b|analy[sz]e\b|look\s+at\b|take\s+a\s+look\b"
    r"|help\s+me\s+understand\b|teach\s+me\b|clarify\b|define\b|compare\b)",
    re.I,
)

# "find bugs" / "find the error" without a fix/edit clause stays Guide.
_FIND_BUGS_GUIDE = re.compile(
    r"^find\s+(?:any\s+|all\s+|the\s+|a\s+)?(?:bugs?|errors?|issues?|problems?|mistakes?|typos?|what'?s\s+wrong|why\b)",
    re.I,
)

# 3. Clear imperative action verbs and phrases (sorted longest-first for multi-word matches).
_ACTION_VERBS = (
    r"double[\s-]?click|right[\s-]?click|cinematic\s+(?:color\s+)?grade|color\s+grade|"
    r"picture[\s-]+in[\s-]+picture|voice\s+isolation|clear\s+in\s+and\s+out|"
    r"switch\s+to|fill\s+out|fill\s+in|auto[\s-]?fit|auto[\s-]?sync|turn\s+(?:on|off|up|down)|"
    r"go\s+to|ripple\s+delete|lift\s+delete|warm\s+up|clean\s+up|punch\s+in|"
    r"freeze\s+frame|grab\s+still|fast\s+forward|step\s+(?:forward|back)|"
    r"jump\s+(?:forward|back)|skip\s+(?:forward|back)|mark\s+(?:in|out)|"
    r"click|type|press|open|launch|close|switch|navigate|scroll|zoom|drag|move|"
    r"play|pause|split|cut|trim|ripple|delete|remove|erase|add|insert|create|make|build|"
    r"put|populate|enter|draft|compose|generate|duplicate|calculate|bold|italicize|underline|"
    r"edit|modify|fix|change|update|refactor|rename|replace|save|undo|redo|copy|paste|"
    r"format|reformat|redesign|restyle|clean(?:\s+up)?|tidy(?:\s+up)?|polish|beautify|organize|style|improve|align|freeze|wrap|"
    r"export|render|apply|set|toggle|enable|disable|mute|unmute|volume|"
    r"search|find|run|start|stop|adjust|increase|decrease|boost|lower|"
    r"select|submit|send|write|sync(?:hronize|hronise)?|normalize|isolate|"
    r"bypass|reset|link|unlink|loop|rewind|reverse|retime"
)

_IMPERATIVE_ACTION = re.compile(rf"^(?:{_ACTION_VERBS})\b", re.I)

# Short imperative "new <document/app>" requests (e.g. "new excel workbook", "new spreadsheet").
_OFFICE_NEW_IMPERATIVE = re.compile(
    r"^(?:a\s+)?new\s+(?:excel|spreadsheet|workbook|sheet|word(?:\s+doc(?:ument)?)?|"
    r"doc(?:ument)?|powerpoint|presentation|slide(?:\s+deck)?|tab|window|folder|file)\b",
    re.I,
)

# Pure definitional/location queries whose mid-sentence "and <word>" is descriptive,
# not a mixed command (e.g. "what is the difference between copy and paste").
_PURE_INFO_LEAD = re.compile(
    r"^(?:what\s+(?:is|does|do|are|was|were)\b"
    r"|where(?:'s|s|\s+(?:is|are|do|does|did|was|were|can))\b"
    r"|which\b|who\b|tell\s+(?:me|us)\s+about\b)",
    re.I,
)

# Paired feature names ("copy and paste", "cut and edit", "find and replace") and
# UI/concept nouns ("edit pages", "save buttons") inside explanations.
_VERB_AND_VERB = re.compile(
    rf"\b(?:{_ACTION_VERBS})\s+and\s+(?:{_ACTION_VERBS})\b",
    re.I,
)
_CONCEPT_NOUN_AFTER = re.compile(
    r"^\s+(?:pages?|buttons?|panels?|modes?|menus?|dialogs?|features?|shortcuts?|"
    r"keys?|tools?|controls?|tabs?|stack|methods?|functions?|commands?|options?|settings?)\b",
    re.I,
)

# Mixed-request action clause after a separator ("find the bug and fix it",
# "explain this error and fix it", "what's wrong here? fix it").
_MIXED_ACTION_CLAUSE = re.compile(
    rf"(?:(?:\b(?:and\s+then|and|then)\b|[;,!?\.])\s+(?:(?:please|just|go\s+ahead\s+and|actually)\s+)*)(?P<verb>{_ACTION_VERBS})\b",
    re.I,
)
_SENTENCE_BREAK_ACTION = re.compile(
    rf"[.?!;]\s+(?:(?:please|just|actually|now|go\s+ahead\s+and)\s+)*(?:{_ACTION_VERBS})\b",
    re.I,
)
_SUBORDINATE_CONDITION = re.compile(r"\b(?:when|if|whenever)\s+(?:i|you|we|they|someone|a\s+user)\b", re.I)

# Short contextual lead before a comma, e.g. "in VS Code, rename foo to bar".
_CONTEXT_LEAD_ACTION = re.compile(
    rf"^(?:in|on|at|for|inside|from)\s+[^,?.!:]{{1,48}},\s*(?:(?:please|just)\s+)*(?:{_ACTION_VERBS})\b",
    re.I,
)


def _has_mixed_action(stripped: str) -> bool:
    if _PURE_INFO_LEAD.match(stripped) or _SUBORDINATE_CONDITION.search(stripped):
        return False
    for m in _MIXED_ACTION_CLAUSE.finditer(stripped):
        tail = stripped[m.end() :]
        if _CONCEPT_NOUN_AFTER.match(tail):
            continue
        # Ignore paired concept names like "undo and redo" or "copy and paste"
        # inside a guide sentence ("explain the undo and redo stack").
        pair_start = max(0, m.start() - 24)
        pair_slice = stripped[pair_start : m.end()]
        if _VERB_AND_VERB.search(pair_slice) and _GUIDE_LEAD.match(stripped):
            continue
        return True
    return False


def _resolve_action(
    drive_consent: bool,
    modes: set[str] | frozenset[str],
    reason: str = "action requested",
) -> tuple[str, str]:
    if drive_consent and "drive" in modes:
        return "drive", reason
    if "background" in modes:
        return "background", reason if drive_consent else "action (no drive consent)"
    return "dry-run", "action preview (no drive consent)" if not drive_consent else "action preview"


def _resolve_guide(
    modes: set[str] | frozenset[str],
    reason: str = "explanation / question",
) -> tuple[str, str]:
    if "guide" in modes:
        return "guide", reason
    return "dry-run", reason


def route_mode(
    text: str,
    *,
    frontmost_app: str | None = None,
    drive_consent: bool = False,
    available_modes: set[str] | None = None,
) -> tuple[str, str]:
    """Classify `text` into `(resolved_mode, short_reason)` in < 0.1 ms.

    Fail-safe: ambiguous prompts, questions, and explanations always resolve
    to `"guide"` (never clicking unexpectedly).
    """
    modes = available_modes if available_modes is not None else _DEFAULT_MODES
    if not isinstance(text, str):
        return _resolve_guide(modes)

    raw = re.sub(r"\s+", " ", text.strip().replace("’", "'"))
    if not raw:
        return _resolve_guide(modes)

    body = _WAKE_PREFIX.sub("", raw).strip() or raw
    stripped = _POLITE_PREFIX.sub("", body).strip() or body

    # 1. Explicit dry-run / preview phrases always take precedence (except pure
    #    questions about a UI preview window/panel like "where is the preview button?").
    if _DRY_RUN_STRONG.search(raw):
        return "dry-run", "preview requested"
    if _PREVIEW_WORD.search(raw) and not _PREVIEW_UI_QUESTION.match(stripped):
        return "dry-run", "preview requested"

    # 2. Trailing '?' is a question -> fail-safe Guide UNLESS it is a polite
    #    action request ("Can you open DevTools and inspect the heading?",
    #    "Could you press F12 and check?", "Can you fix this?", "Can you just do it?",
    #    "This spreadsheet is hard to read, could you fix it for me?").
    if raw.endswith("?"):
        q_body = None
        if _POLITE_QUESTION_LEAD.match(body):
            q_body = stripped.rstrip("? ").strip()
        else:
            m_tail = _TRAILING_POLITE_REQUEST.search(body)
            if m_tail:
                q_body = _POLITE_PREFIX.sub("", m_tail.group("rest")).strip().rstrip("? ").strip()
        if not q_body:
            return _resolve_guide(modes)
        if (
            _HOW_TO_GUIDE_LEAD.match(q_body)
            or _WHITEBOARD_TUTOR.search(q_body)
            or _CLARIFY_FOLLOWUP.match(q_body)
        ):
            return _resolve_guide(modes)
        if _DIRECT_DO_IT.match(q_body) or _ACTIVE_DEVTOOLS_INSPECT.match(q_body):
            return _resolve_action(drive_consent, modes, "action requested")
        q_intent = instant.match(q_body, frontmost_app=frontmost_app)
        if q_intent is not None and q_intent.kind not in _GUIDE_ONLY_INSTANT_KINDS:
            return _resolve_action(drive_consent, modes, "instant command")
        if _has_mixed_action(q_body):
            return _resolve_action(drive_consent, modes, "action requested")
        if _GUIDE_LEAD.match(q_body) or _FIND_BUGS_GUIDE.match(q_body):
            return _resolve_guide(modes)
        if (
            _IMPERATIVE_ACTION.match(q_body)
            or _CONTEXT_LEAD_ACTION.match(q_body)
            or _OFFICE_NEW_IMPERATIVE.match(q_body)
        ):
            return _resolve_action(drive_consent, modes, "action requested")
        return _resolve_guide(modes)

    # 2b. Updraft Board / Chalkboard / Whiteboard visual tutoring and step clarifications
    #     always route to Guide (wb_* commands run directly in Guide mode without touching mouse/keyboard).
    if (
        _WHITEBOARD_TUTOR.search(body)
        or _WHITEBOARD_TUTOR.search(stripped)
        or _CLARIFY_FOLLOWUP.match(body)
        or _CLARIFY_FOLLOWUP.match(stripped)
    ):
        return _resolve_guide(modes)

    # 3. Zero-ms instant commands (excluding guide-only intents) -> Action.
    intent = instant.match(text, frontmost_app=frontmost_app)
    if intent is None and body != raw:
        intent = instant.match(body, frontmost_app=frontmost_app)
    if intent is not None and intent.kind not in _GUIDE_ONLY_INSTANT_KINDS:
        return _resolve_action(drive_consent, modes, "instant command")

    # 4. How-to / hypothetical guide leads ("how do I split and export",
    #    "explain how to cut and ripple delete") stay Guide unless a new sentence
    #    explicitly commands an action.
    if _HOW_TO_GUIDE_LEAD.match(body) or _HOW_TO_GUIDE_LEAD.match(stripped):
        if _SENTENCE_BREAK_ACTION.search(raw):
            return _resolve_action(drive_consent, modes, "action requested")
        return _resolve_guide(modes)

    # 5. Direct "do it yourself" delegation phrases and active DevTools / Console /
    #    Network / live DOM-CSS inspection commands -> Action.
    if (
        _DIRECT_DO_IT.match(raw)
        or _DIRECT_DO_IT.match(body)
        or _DIRECT_DO_IT.match(stripped)
        or _ACTIVE_DEVTOOLS_INSPECT.match(body)
        or _ACTIVE_DEVTOOLS_INSPECT.match(stripped)
    ):
        return _resolve_action(drive_consent, modes, "action requested")

    # 6. Mixed requests: inspection/explanation + explicit edit/action clause
    #    ("find the bug and fix it", "explain this error and fix it",
    #     "what's wrong here? fix it").
    if _SENTENCE_BREAK_ACTION.search(raw):
        return _resolve_action(drive_consent, modes, "action requested")
    if _has_mixed_action(stripped):
        return _resolve_action(drive_consent, modes, "action requested")

    # 7. Pure Guide / question / inspection leads (including "find bugs" without fix/edit).
    if _GUIDE_LEAD.match(body) or _GUIDE_LEAD.match(stripped) or _FIND_BUGS_GUIDE.match(stripped):
        return _resolve_guide(modes)

    # 8. Clear imperative action intent (including short context lead like
    #    "in VS Code, rename foo to bar" or "new excel workbook").
    if (
        _IMPERATIVE_ACTION.match(stripped)
        or _CONTEXT_LEAD_ACTION.match(stripped)
        or _OFFICE_NEW_IMPERATIVE.match(stripped)
    ):
        return _resolve_action(drive_consent, modes, "action requested")

    # 9. Fail-safe default: anything ambiguous routes to Guide.
    return _resolve_guide(modes)
