"""Accessibility element tables from the client (`ax.elements`, PROTOCOL.md).

The client reads the target app's accessibility tree into a numbered table
(id, role, name, value, enabled, rect in the frame's pixels) and pushes it
when it changes. The planner gets it next to the screenshot and may act on an
element by id (`press #12`, `type #7 "Jev"`, `focus #3`) instead of guessing
pixels. The client re-reads the element before acting and refuses with
`stale_target` when its role, name or frame changed since the table.

Privacy: tables are accepted only from a client that limits capture and input
to one target app; the client reads only that app's process. Elements whose
centre is outside the frame are dropped here as well, so nothing the
screenshot does not show reaches a model through the table.
"""
from __future__ import annotations

import asyncio
import re
import time
from dataclasses import dataclass, field
from typing import Any

from .commands import element_name, element_role, quote

MAX_ELEMENTS = 150  # what the prompt may carry; the client sends at most this many
MAX_CLIENT_ELEMENTS = 45  # Windows UIA element lines sent via client.state["elements"]
MAX_CLIENT_ELEMENT_CHARS = 220
MAX_WIRE_ELEMENTS = 300  # a table longer than this is refused outright
MAX_TEXT = 200
PROMPT_VALUE_CHARS = 60
TEXT_KEYS = ("title", "label", "placeholder", "id", "value")
ACTIONABLE = {
    "AXButton", "AXCheckBox", "AXRadioButton", "AXMenuItem", "AXMenuButton", "AXPopUpButton", "AXLink",
    "AXDisclosureTriangle", "AXTab", "AXTextField", "AXTextArea", "AXSearchField", "AXComboBox", "AXCell", "AXRow",
    "AXSlider", "AXIncrementor", "AXColorWell",
}


def _clean_text(v: Any) -> str | None:
    """One line of printable text, capped; None when empty or not a string."""
    if not isinstance(v, str):
        return None
    s = " ".join("".join(ch if ch.isprintable() else " " for ch in v).split())
    return s[:MAX_TEXT] or None


def _int(v: Any) -> int | None:
    return v if type(v) is int and -(2**31) <= v < 2**31 else None


@dataclass
class ElementTable:
    table: str  # the client's id for this table; element commands carry it back
    frame_seq: int
    width: int  # the frame size the rects are in
    height: int
    elements: dict[int, dict]
    truncated: bool = False
    t: float = field(default_factory=time.monotonic)

    def get(self, n: int) -> dict | None:
        return self.elements.get(n)

    def __len__(self) -> int:
        return len(self.elements)

    def fits(self, width: int, height: int) -> bool:
        return (self.width, self.height) == (width, height)

    def lines(self, space: str = "pixels", limit: int = MAX_ELEMENTS) -> list[str]:
        """Compact prompt lines: `#2 button "Search" @734,144`.

        The point is the element's centre in the coordinate space the model
        writes (pixels or the 0-1000 grid), so it can match ids to the image.
        """
        out = []
        for n, el in list(self.elements.items())[:limit]:
            cx, cy = el["x"] + el["w"] // 2, el["y"] + el["h"] // 2
            if space == "norm1000":
                cx, cy = round(cx * 1000 / max(1, self.width)), round(cy * 1000 / max(1, self.height))
            name = element_name(el)
            line = f"#{n} {element_role(el)}"
            if name:
                line += " " + quote(name[:PROMPT_VALUE_CHARS])
            value = el.get("value")
            if value and value != name:
                line += " = " + quote(value[:PROMPT_VALUE_CHARS])
            if el.get("enabled") is False:
                line += " (disabled)"
            out.append(f"{line} @{cx},{cy}")
        return out

    def state_text(self, limit: int = 40) -> str:
        """Names and values for a decision question ("App state ...")."""
        parts = []
        for n, el in list(self.elements.items())[:limit]:
            name, value = element_name(el), el.get("value")
            if not (name or value):
                continue
            s = f"{element_role(el)} {quote(name[:40])}" if name else element_role(el)
            if value and value != name:
                s += f" = {quote(value[:PROMPT_VALUE_CHARS])}"
            parts.append(s)
        return "; ".join(parts)


def parse_table(data: dict) -> ElementTable:
    """Validate an `ax.elements` payload. Raises ValueError when malformed.

    Keeps elements whose centre lies inside the frame and caps the table at
    MAX_ELEMENTS in the client's order (actionable and enabled first).
    """
    table, seq, frame, els = data.get("table"), data.get("frame_seq"), data.get("frame"), data.get("elements")
    if not (isinstance(table, str) and 0 < len(table) <= 64 and table.isprintable()):
        raise ValueError("invalid element table id")
    if _int(seq) is None or seq < 0:
        raise ValueError("invalid element table frame_seq")
    if not (isinstance(frame, list) and len(frame) == 2 and all(_int(v) is not None and v > 0 for v in frame)):
        raise ValueError("invalid element table frame size")
    if not isinstance(els, list) or len(els) > MAX_WIRE_ELEMENTS:
        raise ValueError("invalid or oversized element list")
    w, h = frame
    out: dict[int, dict] = {}
    for e in els:
        if not isinstance(e, dict):
            raise ValueError("invalid element")
        n, role = _int(e.get("n")), _clean_text(e.get("role"))
        box = [_int(e.get(k)) for k in ("x", "y", "w", "h")]
        if n is None or n < 1 or role is None or None in box or n in out:
            raise ValueError("invalid element")
        x, y, ew, eh = box
        if ew <= 0 or eh <= 0 or not (0 <= x + ew // 2 < w and 0 <= y + eh // 2 < h):
            continue  # not on the frame: the model cannot see it, so it does not get it
        el: dict[str, Any] = {"role": role[:64], "x": x, "y": y, "w": ew, "h": eh}
        for k in TEXT_KEYS:
            v = _clean_text(e.get(k))
            if v:
                el[k] = v
        if e.get("enabled") is False:
            el["enabled"] = False
        out[n] = el
        if len(out) >= MAX_ELEMENTS:
            break
    capped = len(out) >= MAX_ELEMENTS and len(els) > len(out)
    return ElementTable(table, seq, w, h, out, truncated=data.get("truncated") is True or capped)


_UIA_LINE_RE = re.compile(
    r"^#(\d{1,6})\s+(?:\[([^\]]+)\]|([A-Za-z0-9_.-]+))(?:\s+(.*?))?(?:\s*@\s*(-?\d+)\s*[,\s]\s*(-?\d+))?\s*$"
)
_QUOTED_NAME_RE = re.compile(r'"((?:[^"\\]|\\.)*)"')


def sanitize_client_elements(
    raw: Any,
    *,
    max_items: int = MAX_CLIENT_ELEMENTS,
    max_chars: int = MAX_CLIENT_ELEMENT_CHARS,
) -> list[str]:
    """Validate, sanitize, deduplicate, and bound client-supplied UIA element lines.

    Accepts strings like ``#1 [Button] "Save" @ 420 88`` from ``client.state["elements"]``.
    Strips control/non-printable characters, collapses whitespace, deduplicates preserving
    order, and prioritizes ``#N``-prefixed entries up to ``max_items`` (default 45).
    """
    if raw is None:
        return []
    if not isinstance(raw, list):
        raise ValueError("invalid elements")
    limit = max(1, int(max_items))
    numbered: list[str] = []
    other: list[str] = []
    seen: set[str] = set()
    for item in raw:
        if not isinstance(item, str):
            continue
        cleaned = " ".join("".join(ch if ch.isprintable() else " " for ch in item).split())[:max_chars].strip()
        if not cleaned or cleaned in seen:
            continue
        seen.add(cleaned)
        if cleaned.startswith("#"):
            numbered.append(cleaned)
        else:
            other.append(cleaned)
        if len(numbered) >= limit:
            break
    combined = numbered + other
    return combined[:limit]


def parse_client_element_lines(
    lines: list[str] | None,
    *,
    frame_seq: int = 0,
    width: int = 1920,
    height: int = 1080,
    table_id: str = "uia",
) -> ElementTable | None:
    """Build a lightweight ``ElementTable`` from sanitized Windows UIA element lines.

    Enables ``LineParser`` and ``WireSink`` to parse and dispatch ``press #N``,
    ``type #N "text"``, ``focus #N``, and ``point #N "label"`` when the client
    provides ``client.state["elements"]`` (e.g. ``#1 [Button] "Save" @ 420 88``).
    """
    if not lines:
        return None
    out: dict[int, dict[str, Any]] = {}
    for line in lines[:MAX_CLIENT_ELEMENTS]:
        if not isinstance(line, str):
            continue
        m = _UIA_LINE_RE.match(line.strip())
        if not m:
            continue
        n = int(m.group(1))
        if n < 1 or n in out:
            continue
        role = (m.group(2) or m.group(3) or "element").strip()[:64]
        middle = (m.group(4) or "").strip()
        cx = int(m.group(5)) if m.group(5) is not None else 0
        cy = int(m.group(6)) if m.group(6) is not None else 0
        title = ""
        if middle:
            qm = _QUOTED_NAME_RE.search(middle)
            if qm:
                title = qm.group(1).replace('\\"', '"').replace("\\\\", "\\").strip()[:MAX_TEXT]
            else:
                title = middle[:MAX_TEXT]
        el: dict[str, Any] = {
            "role": role,
            "x": max(0, cx),
            "y": max(0, cy),
            "w": 1,
            "h": 1,
        }
        if title:
            el["title"] = title
        out[n] = el
    if not out:
        return None
    return ElementTable(
        table=table_id,
        frame_seq=max(0, int(frame_seq)),
        width=max(1, int(width)),
        height=max(1, int(height)),
        elements=out,
        truncated=len(lines) >= MAX_CLIENT_ELEMENTS,
    )


class ElementStore:
    """The newest table from the client, and a way to wait for one that
    matches a frame (the client reads AX right after it sends the frame)."""

    def __init__(self) -> None:
        self.latest: ElementTable | None = None
        self._changed = asyncio.Event()  # frame updates, including unchanged tables
        self._replaced = asyncio.Event()  # Live lookups wait for new contents only
        self.received = 0

    def put(self, table: ElementTable) -> None:
        self.latest = table
        self.received += 1
        self._changed.set()
        self._replaced.set()

    def receive(self, data: dict) -> None:
        """An `ax.elements` payload: a full table, or `unchanged: true` saying
        the table it names still holds for a newer frame."""
        if data.get("unchanged") is True:
            t, seq, frame = self.latest, data.get("frame_seq"), data.get("frame")
            if t is not None and data.get("table") == t.table and _int(seq) is not None and frame == [t.width, t.height]:
                t.frame_seq = max(t.frame_seq, seq)
                self.received += 1
                self._changed.set()
            return
        self.put(parse_table(data))

    def clear(self) -> None:
        self.latest = None

    def for_frame(self, width: int, height: int) -> ElementTable | None:
        t = self.latest
        return t if t is not None and t.fits(width, height) else None

    async def next_table(self, previous: ElementTable | None) -> ElementTable:
        """Wait for new contents. An `unchanged` update only advances frame_seq."""
        while self.latest is None or self.latest is previous:
            self._replaced.clear()
            await self._replaced.wait()
        return self.latest

    async def wait_for(self, seq: int, width: int, height: int, timeout: float = 0.3) -> ElementTable | None:
        """The newest table for this frame size, waiting (bounded) for one
        read at or after frame `seq` when the newest is older."""
        loop = asyncio.get_running_loop()
        end = loop.time() + timeout
        while True:
            t = self.latest
            if t is not None and t.frame_seq >= seq:
                break
            left = end - loop.time()
            if left <= 0 or self.received == 0:
                break
            self._changed.clear()
            try:
                await asyncio.wait_for(self._changed.wait(), left)
            except TimeoutError:
                break
        return self.for_frame(width, height)
