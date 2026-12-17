"""One app, one task store and at most one acting turn at a time."""

import asyncio
import json
import math
import re
import struct
import uuid
from contextlib import AsyncExitStack
from dataclasses import asdict
from io import BytesIO

from PIL import Image

from .. import instant
from ..audio.neural_tts import DEFAULT_NEURAL_VOICE, DEFAULT_TTS_ENGINE, prefetch_neural_tts
from ..audio.stt import make_stt, strip_wake_word
from ..brain import BrainConfig
from ..brain.app_profiles import profile_for_app, profiles_for_prompt
from ..brain.mode_router import route_mode
from ..commands import PIXELS
from ..capture.ring import FrameRing
from ..clock import SessionClock
from ..decide import Question, get_decider
from ..providers import get_provider
from ..tasks import TaskStore
from ..elements import ElementStore, sanitize_client_elements
from ..types import Frame
from .dispatch import DryRunOnly, SessionBrain, WireGate, WireSink, scripted

HEADER = struct.Struct(">BdI")
MODES = {"dry-run", "background", "drive", "guide"}
GUIDE_HISTORY = 8  # earlier question/answer pairs a Guide follow-up sees
RECENT_HISTORY = 8  # rolling cross-mode turns: (mode, request, summary_or_actions)
MAX_VOICE_MACROS = 50
MAX_DISPLAYS_INFO = 8
MAX_BOARD_DRAWINGS = 8
MAX_BOARD_TITLE_CHARS = 160
MAX_BOARD_NARRATION_CHARS = 480
MAX_BOARD_DRAWING_CHARS = 120
MAX_BOARD_CONTEXT_CHARS = 1200
MAX_DOCUMENT_TEXT_CHARS = 2600


def _sanitize_document_text(raw) -> str | None:
    """Validate and bound client-supplied read-only active document text (max 2600 chars)."""
    if raw is None:
        return None
    if not isinstance(raw, str):
        raise ValueError("invalid document_text")
    cleaned = "".join(
        ch for ch in raw.replace("\r\n", "\n").replace("\r", "\n")
        if ch in ("\n", "\t") or ch.isprintable()
    ).strip()
    if not cleaned:
        return None
    return cleaned[:MAX_DOCUMENT_TEXT_CHARS]

_MACRO_PUNCT_RE = re.compile(r"[^\w\s]+", re.UNICODE)
_MACRO_SPACE_RE = re.compile(r"\s+")


def _normalize_macro_phrase(text: str) -> str:
    return _MACRO_SPACE_RE.sub(" ", _MACRO_PUNCT_RE.sub(" ", (text or "").lower())).strip()


def _sanitize_macros(raw) -> list[dict[str, str]]:
    """Validate and normalize client-supplied spoken voice macros (list of dicts, max 50)."""
    if raw is None:
        return []
    if not isinstance(raw, list):
        raise ValueError("invalid macros")
    out: list[dict[str, str]] = []
    for item in raw[:MAX_VOICE_MACROS]:
        if not isinstance(item, dict):
            raise ValueError("invalid macro entry")
        trigger = str(item.get("trigger") or "").strip()[:200]
        prompt = str(item.get("prompt") or "").strip()[:2000]
        if not trigger or not prompt:
            continue
        mode = str(item.get("mode") or "").strip().lower()[:32]
        app_filter_raw = item.get("app_filter") if "app_filter" in item else item.get("appFilter")
        app_filter = str(app_filter_raw or "").strip()[:200]
        out.append(
            {
                "trigger": trigger,
                "prompt": prompt,
                "mode": mode,
                "app_filter": app_filter,
            }
        )
    return out


def _sanitize_displays_info(raw) -> list[dict]:
    """Validate and bound client-supplied per-monitor inventory (list of dicts, max 8)."""
    if raw is None:
        return []
    if not isinstance(raw, list):
        raise ValueError("invalid displays_info")
    out: list[dict] = []
    for item in raw[:MAX_DISPLAYS_INFO]:
        if not isinstance(item, dict):
            raise ValueError("invalid displays_info entry")
        raw_id = item.get("id")
        if type(raw_id) is not int or not (0 <= raw_id <= 0xFFFFFFFF):
            raise ValueError("invalid displays_info id")
        entry: dict = {"id": raw_id}
        if "label" in item and item["label"] is not None:
            if not isinstance(item["label"], str):
                raise ValueError("invalid displays_info label")
            lbl = item["label"].strip()[:120]
            if lbl:
                entry["label"] = lbl
        if "position" in item and item["position"] is not None:
            if not isinstance(item["position"], str):
                raise ValueError("invalid displays_info position")
            pos = item["position"].strip()[:64]
            if pos:
                entry["position"] = pos
        for dim in ("width", "height"):
            if dim in item and item[dim] is not None:
                val = item[dim]
                if type(val) not in (int, float) or not math.isfinite(val) or not (0 < val <= 100000):
                    raise ValueError(f"invalid displays_info {dim}")
                entry[dim] = int(val)
        for flag in ("primary", "is_main", "isMain"):
            if flag in item and isinstance(item[flag], bool):
                entry["primary"] = item[flag]
                break
        if "capturing" in item:
            if not isinstance(item["capturing"], bool):
                raise ValueError("invalid displays_info capturing")
            entry["capturing"] = item["capturing"]
        if "apps" in item and item["apps"] is not None:
            if not isinstance(item["apps"], list):
                raise ValueError("invalid displays_info apps")
            entry["apps"] = [
                a.strip()[:80] for a in item["apps"][:12] if isinstance(a, str) and a.strip()
            ]
        out.append(entry)
    return out


def _clean_board_text(val, max_chars: int, field_name: str) -> str:
    if val is None:
        return ""
    if not isinstance(val, str):
        raise ValueError(f"invalid board_context {field_name}")
    cleaned = " ".join("".join(ch if ch.isprintable() else " " for ch in val).split())
    return cleaned[:max_chars]


def _sanitize_board_context(raw) -> dict | None:
    """Validate and bound client-supplied active visual tutor step context (~1200 chars max).

    Returns None when absent/inactive so callers clear Session.state["board_context"].
    """
    if raw is None:
        return None
    if not isinstance(raw, dict):
        raise ValueError("invalid board_context")
    active = raw.get("active")
    if "active" in raw and not isinstance(active, bool):
        raise ValueError("invalid board_context active")
    if active is not True:
        return None

    raw_kind = raw.get("kind", "board")
    if raw_kind is None:
        kind = "board"
    elif not isinstance(raw_kind, str):
        raise ValueError("invalid board_context kind")
    else:
        kind = raw_kind.strip().lower() or "board"
        if kind not in ("board", "guide"):
            raise ValueError("invalid board_context kind")

    raw_clarifying = raw.get("clarifying", False)
    if raw_clarifying is None:
        clarifying = False
    elif not isinstance(raw_clarifying, bool):
        raise ValueError("invalid board_context clarifying")
    else:
        clarifying = raw_clarifying

    step_index: int | None = None
    if "step_index" in raw and raw["step_index"] is not None:
        val = raw["step_index"]
        if type(val) is not int or not (0 <= val <= 1000):
            raise ValueError("invalid board_context step_index")
        if val > 0:
            step_index = val

    step_total: int | None = None
    if "step_total" in raw and raw["step_total"] is not None:
        val = raw["step_total"]
        if type(val) is not int or not (0 <= val <= 1000):
            raise ValueError("invalid board_context step_total")
        if val > 0:
            step_total = val

    if step_index is not None and step_total is not None and step_index > step_total:
        step_total = step_index

    title = _clean_board_text(raw.get("title"), MAX_BOARD_TITLE_CHARS, "title")
    step_narration = _clean_board_text(
        raw.get("step_narration"), MAX_BOARD_NARRATION_CHARS, "step_narration"
    )

    raw_drawings = raw.get("step_drawings")
    drawings: list[str] = []
    if raw_drawings is not None:
        if not isinstance(raw_drawings, list):
            raise ValueError("invalid board_context step_drawings")
        for item in raw_drawings:
            if not isinstance(item, str):
                raise ValueError("invalid board_context step_drawings entry")
            cleaned = _clean_board_text(item, MAX_BOARD_DRAWING_CHARS, "step_drawings")
            if cleaned:
                drawings.append(cleaned)
                if len(drawings) >= MAX_BOARD_DRAWINGS:
                    break

    remaining = max(0, MAX_BOARD_CONTEXT_CHARS - len(title) - len(step_narration))
    bounded_drawings: list[str] = []
    for item in drawings:
        if remaining <= 0:
            break
        clipped = item[:remaining].rstrip()
        if clipped:
            bounded_drawings.append(clipped)
            remaining -= len(clipped)

    out: dict = {
        "active": True,
        "kind": kind,
        "title": title,
        "step_narration": step_narration,
        "step_drawings": bounded_drawings,
        "clarifying": clarifying,
    }
    if step_index is not None:
        out["step_index"] = step_index
    if step_total is not None:
        out["step_total"] = step_total
    return out


def _macro_app_matches(app_filter: str, frontmost_app: str | None) -> bool:
    flt = (app_filter or "").strip().lower()
    if not flt:
        return True
    app = (frontmost_app or "").strip().lower()
    if not app:
        return False
    flt_base = flt[:-4] if flt.endswith(".exe") else flt
    app_base = app[:-4] if app.endswith(".exe") else app
    if flt in app or (flt_base and flt_base in app):
        return True
    if len(app_base) >= 3 and (app_base in flt_base or app_base in flt):
        return True
    return False


def match_voice_macro(text: str, macros, frontmost_app: str | None = None) -> dict[str, str] | None:
    """Match spoken text against voice macros (case/punctuation-insensitive exact or word-boundary prefix)."""
    if not text or not isinstance(macros, list) or not macros:
        return None
    norm_text = _normalize_macro_phrase(text)
    if not norm_text:
        return None
    best: dict[str, str] | None = None
    best_score: tuple[int, int, int] | None = None
    for item in macros[:MAX_VOICE_MACROS]:
        if not isinstance(item, dict):
            continue
        trigger = str(item.get("trigger") or "").strip()
        prompt = str(item.get("prompt") or "").strip()
        if not trigger or not prompt:
            continue
        app_filter_raw = item.get("app_filter") if "app_filter" in item else item.get("appFilter")
        app_filter = str(app_filter_raw or "").strip()
        if not _macro_app_matches(app_filter, frontmost_app):
            continue
        norm_trig = _normalize_macro_phrase(trigger)
        if not norm_trig:
            continue
        exact = norm_text == norm_trig
        prefix = (not exact) and norm_text.startswith(norm_trig + " ")
        if not (exact or prefix):
            continue
        score = (1 if app_filter else 0, 1 if exact else 0, len(norm_trig))
        if best_score is None or score > best_score:
            best_score = score
            best = {
                "trigger": trigger,
                "prompt": prompt,
                "mode": str(item.get("mode") or "").strip().lower(),
                "app_filter": app_filter,
            }
    return best


class NoModel:
    """The planner stand-in for instant commands: they never call a model."""

    name = "instant"
    coordinate_space = PIXELS
    timing = None

    def stream(self, *args, **kwargs):
        raise RuntimeError("instant commands never call a model")


def _point(value):
    """A client-sent {x, y} in global points, or None."""
    if not isinstance(value, dict):
        return None
    x, y = value.get("x"), value.get("y")
    if type(x) not in (int, float) or type(y) not in (int, float) or not (math.isfinite(x) and math.isfinite(y)):
        return None
    return {"x": float(x), "y": float(y)}


class Session:
    def __init__(self, cfg, ws=None):
        self.ws = ws
        self.local = ws is None
        self.cfg = cfg
        self.id = "s_" + uuid.uuid4().hex
        self.clock = SessionClock()
        self.ring = FrameRing(cfg.ring_size)
        self.tasks = TaskStore()
        self.mode = "dry-run"
        self.modes = {"dry-run"}
        self.consent = False
        self.auto_mode = False
        self.wake_word = None
        self.wake_word_only = False
        self.serial = 0
        self.pending = {}
        self.audio = bytearray()
        self.job = None
        self.current = None
        self.stopping = False
        self.stopped = set()
        self.state = {}
        self.held = set()
        self.status = "Listening"
        self.fresh_after = None
        self.capture = None
        self.transcription = None
        self._stt_spec = None
        self._stt = None
        self.display = 0
        self.live = None
        # Set from session.create: the app the client aims input at, if any.
        self.target_app = None
        # What the client's frames show: "screen" (the whole display, the
        # default) or "app" (Private mode: only target_app's windows, masked
        # and cropped). The pointer lane needs "app": it never sees the whole
        # display.
        self.capture_mode = "screen"
        self.confirmations = getattr(cfg, "confirmations", True)
        self.last_error = None
        self.capabilities = set()
        self.acted = []  # (t, verb, line) for every acknowledged mutating command
        self.media_seq = 0
        self.frame_guard = None  # optional per-frame privacy check (privacy.FrameGuard)
        self.ax_windows = []  # target window rects from the last ax.result, frame px
        self.ax_frame = None  # [w, h] of the frame those rects belong to
        self.elements = ElementStore()  # accessibility element tables (ax.elements)
        self.guide_history = []  # Guide mode: (question, what was said and shown), oldest first
        self.recent_history = []  # Cross-mode: (mode, request, summary_or_actions), oldest first
        self.last_asked_mode = None  # remembers mode ("drive"/"background") when the last turn ended in status="asked"
        self.guard_refresh = None
        self.guard_stopped = False
        self.displays = {}  # display id -> session.create display info (origin, size in points)
        self.last_scroll = None  # (brain clock, dx, dy) of the last scroll that ran: "again"
        self.request_pointer = None  # {x, y} global points sent with the current request
        self._prefetch_tasks: set[asyncio.Task] = set()
        self.telemetry = None  # also set by the bench for planner runs
        if getattr(cfg, "log_sessions", False):
            from ..telemetry import Telemetry

            self.telemetry = Telemetry(cfg.runs_dir, self.clock, session_id=self.id)

    async def emit(self, kind, **data):
        if self.ws is not None:
            await self.ws.send(
                json.dumps(
                    dict(
                        type=kind,
                        id="evt_" + uuid.uuid4().hex,
                        session=self.id,
                        ts=self.clock.now(),
                        data=data,
                    ),
                    allow_nan=False,
                )
            )

    async def emit_media(self, kind, payload):
        """Binary frame to the client (kind 3 = agent voice, PCM16 24 kHz)."""
        if self.ws is not None and payload:
            self.media_seq += 1
            await self.ws.send(HEADER.pack(kind, self.clock.now(), self.media_seq) + payload)

    async def label(self, value):
        if value in ("Paused", "Listening"):
            self.held.clear()
        if value != self.status:
            self.status = value
            await self.emit("computer.label.updated", label=value)

    async def request(self, key, kind, timeout, **data):
        future = self.pending[key] = asyncio.get_running_loop().create_future()
        try:
            await self.emit(kind, **data)
            return await asyncio.wait_for(future, timeout)
        except TimeoutError:
            return None
        finally:
            self.pending.pop(key, None)

    def resolve(self, key, value):
        future = self.pending.get(key)
        if future and not future.done():
            future.set_result(value)

    def validate_mode(self, mode):
        if mode not in MODES or mode not in self.modes:
            raise ValueError("mode unavailable on this client")
        if mode == "drive" and not self.consent:
            raise ValueError("drive requires explicit app consent")

    def scripted_ok(self, mode):
        """May a scripted model (fake:) send input in `mode`? Dry-run and
        Guide always (Guide never sends input). Otherwise only background
        mode for a client that limits capture and input to one declared app
        (`target_app`, e.g. FixtureApp in tests and benches): events then go
        to that app's pid and nowhere else."""
        return mode in ("dry-run", "guide") or (mode == "background" and bool(self.target_app) and not self.local)

    async def create(self, data):
        modes = data.get("modes", [])
        displays = data.get("displays", [])
        if not isinstance(modes, list) or not isinstance(displays, list):
            raise ValueError("invalid session capabilities")
        if displays and (type(displays[0]["id"]) is not int or not 0 <= displays[0]["id"] <= 0xFFFFFFFF):
            raise ValueError("invalid display")
        self.modes = MODES.intersection(modes) | {"dry-run"}
        self.consent = data.get("drive_consent") is True
        self.auto_mode = data.get("auto_mode") is True
        wake_word = data.get("wake_word")
        if isinstance(wake_word, str):
            self.wake_word = wake_word.strip() or None
        if "wake_word_only" in data:
            self.wake_word_only = data["wake_word_only"] is True
        self.mode = data.get("mode", "dry-run")
        self.validate_mode(self.mode)
        if data.get("displays"):
            self.display = data["displays"][0]["id"]
        self.displays = {
            d["id"]: d for d in displays if isinstance(d, dict) and type(d.get("id")) is int
        }
        self.capabilities = {c for c in data.get("capabilities", []) if isinstance(c, str)}
        target = data.get("target_app")
        if target is not None and not (isinstance(target, str) and len(target) <= 256 and target.isprintable()):
            raise ValueError("invalid target_app")
        self.target_app = target if isinstance(target, str) and target.strip() else None
        capture = data.get("capture")
        if capture is not None and capture not in ("screen", "app"):
            raise ValueError("invalid capture")
        # Clients from before capture modes limited capture to the target app.
        # ("app" without a target app: the client captures nothing.)
        self.capture_mode = capture or ("app" if self.target_app else "screen")
        if data.get("confirmations") is False:
            self.confirmations = False
        await self.emit(
            "session.created",
            session=self.id,
            brain="freefall/0.2",
            provider=self.cfg.provider,
            decider=self.cfg.decider,
        )
        await self.emit("computer.label.updated", label=self.status)

    def media(self, msg):
        kind, ts, seq = HEADER.unpack_from(msg)
        if not math.isfinite(ts) or ts < 0:
            raise ValueError('invalid timestamp')
        payload = msg[HEADER.size :]
        if kind == 2 and self.live is not None:
            if len(payload) % 2:
                raise ValueError("invalid PCM16")
            self.live.feed_audio(payload)
            return
        if kind == 2:
            if len(payload) % 2 or len(self.audio) + len(payload) > 24000 * 2 * 120:
                self.audio.clear()
                raise ValueError("invalid or oversized PCM16")
            self.audio.extend(payload)
            return
        if kind != 1 or (self.ring.newest() and seq <= self.ring.seq):
            raise ValueError("invalid frame kind or sequence")
        try:
            image = Image.open(BytesIO(payload), formats=["JPEG"])
        except Image.DecompressionBombError as exc:
            raise ValueError("frame too large") from exc
        with image as im:
            if im.width * im.height > 16000000:
                raise ValueError("frame too large")
            im.load()
            w, h = im.size
        if self.frame_guard is not None and not self.frame_guard(payload):
            # Dropped before the ring, so no model ever sees it. A tripped
            # guard ends Live and any task at once; a frame of a new size
            # (the capture region changed) needs fresh window rects.
            g = self.frame_guard
            work = None
            if g.tripped and not self.guard_stopped:
                self.guard_stopped = True
                work = self.stop_for_guard()
            elif not g.tripped and g.unknown and (self.guard_refresh is None or self.guard_refresh.done()):
                work = self.refresh_guard()
            if work is not None:
                try:
                    self.guard_refresh = asyncio.get_running_loop().create_task(work)
                except RuntimeError:
                    work.close()  # no event loop (unit tests)
            return
        prev = self.ring.newest()
        self.ring.push(
            Frame(
                payload,
                w,
                h,
                self.clock.now(),
                changed=not prev or prev.jpeg != payload,
                meta={"client_ts": ts, "display": self.display},
            ),
            seq=seq,
        )

    def guard_tripped(self):
        return self.frame_guard is not None and bool(self.frame_guard.tripped)

    def _get_stt(self):
        if self._stt is None or self._stt_spec != self.cfg.stt:
            self._stt = make_stt(self.cfg.stt, self.cfg)
            self._stt_spec = self.cfg.stt
        return self._stt

    async def listen(self, pcm):
        try:
            stt = self._get_stt()
            text = await stt.transcribe(pcm, 24000)
            cleaned = text.strip()
            if self.wake_word_only:
                matched, remainder = strip_wake_word(cleaned, self.wake_word or "freefall")
                if not matched or not remainder:
                    await self.label("Listening")
                    return
                cleaned = remainder
            await self.emit("live.transcript", role="user", text=cleaned, final=True)
            if not cleaned:
                await self.label("Listening")
                return
            frontmost = self.state.get("frontmost_app")
            if not isinstance(frontmost, str) or not frontmost.strip():
                frontmost = self.target_app
            macros = self.state.get("macros")
            macro = match_voice_macro(cleaned, macros, frontmost_app=frontmost)
            if macro is None and not self.wake_word_only:
                wake_matched, wake_rem = strip_wake_word(cleaned, self.wake_word or "freefall")
                if wake_matched and wake_rem:
                    macro = match_voice_macro(wake_rem, macros, frontmost_app=frontmost)
            if macro is not None:
                raw_mode = (macro.get("mode") or "").strip().lower()
                target_mode = (
                    raw_mode
                    if raw_mode in MODES
                    and raw_mode in self.modes
                    and not (raw_mode == "drive" and not self.consent)
                    else None
                )
                await self.emit(
                    "macro.matched",
                    trigger=macro["trigger"],
                    prompt=macro["prompt"],
                    mode=target_mode or raw_mode,
                )
                if not self.guard_tripped():
                    await self.label("Thinking")
                    await self.start(macro["prompt"], mode=target_mode)
                return
            if not self.guard_tripped():
                await self.label("Thinking")
                await self.start(cleaned)
        except Exception as exc:
            self.last_error = f"{type(exc).__name__}: {exc}"[:300]  # local only, for logs and benches
            await self.emit(
                "error", code="audio", message=f"Cannot transcribe or start task: {str(exc)[:180]}"
            )
            await self.label("Listening")

    async def receive(self, msg):
        if isinstance(msg, bytes):
            self.media(msg)
            return
        event = json.loads(msg)
        d = event["data"]
        if not isinstance(d, dict):
            raise ValueError("invalid event data")
        match event["type"]:
            case "media.frame.meta":
                if type(d["seq"]) is not int or ("display" in d and (
                    type(d["display"]) is not int or not 0 <= d["display"] <= 0xFFFFFFFF
                )):
                    raise ValueError("invalid frame metadata")
                for f in self.ring.latest(self.cfg.ring_size):
                    if f.seq == d["seq"]:
                        f.meta.update(
                            {
                                k: d[k]
                                for k in ("display", "scale", "changed_rect", "region", "windows")
                                if k in d
                            }
                        )
            case "input.audio.end":
                if (
                    not self.audio
                    or self.transcription
                    and not self.transcription.done()
                ):
                    raise ValueError("missing audio or busy")
                # Where a spoken "click" lands: the pointer when the talk keys
                # were released (instant commands).
                self.request_pointer = _point(d.get("pointer"))
                self.transcription = asyncio.create_task(self.listen(bytes(self.audio)))
                self.audio.clear()
            case "input.text.append":
                self.request_pointer = _point(d.get("pointer"))
                await self.start(d["text"])
            case "client.state":
                held = d.get("held", [])
                if not isinstance(held, list) or not all(isinstance(k, str) for k in held):
                    raise ValueError("invalid held keys")
                sanitized_macros = _sanitize_macros(d["macros"]) if "macros" in d else None
                sanitized_displays = _sanitize_displays_info(d["displays_info"]) if "displays_info" in d else None
                has_board_context = "board_context" in d
                sanitized_board_context = (
                    _sanitize_board_context(d["board_context"]) if has_board_context else None
                )
                has_elements = "elements" in d
                sanitized_elements = (
                    sanitize_client_elements(d["elements"]) if has_elements else None
                )
                has_doc_text = "document_text" in d
                sanitized_doc_text = (
                    _sanitize_document_text(d["document_text"]) if has_doc_text else None
                )
                self.state.update(d)
                if sanitized_macros is not None:
                    self.state["macros"] = sanitized_macros
                if sanitized_displays is not None:
                    self.state["displays_info"] = sanitized_displays
                if has_board_context:
                    if sanitized_board_context is None:
                        self.state.pop("board_context", None)
                    else:
                        self.state["board_context"] = sanitized_board_context
                if has_elements:
                    if sanitized_elements:
                        self.state["elements"] = sanitized_elements
                    else:
                        self.state.pop("elements", None)
                if has_doc_text:
                    if sanitized_doc_text:
                        self.state["document_text"] = sanitized_doc_text
                    else:
                        self.state.pop("document_text", None)
                if "drive_consent" in d:
                    self.consent = d["drive_consent"] is True
                    if not self.consent and self.mode == "drive":
                        await self.stop()
                        self.mode = "dry-run"
                if "auto_mode" in d:
                    self.auto_mode = d["auto_mode"] is True
                if "mode" in d and isinstance(d["mode"], str):
                    req_mode = d["mode"].strip().lower()
                    if (
                        req_mode in MODES
                        and req_mode in self.modes
                        and not (req_mode == "drive" and not self.consent)
                        and not (self.job and not self.job.done())
                    ):
                        self.mode = req_mode
                if "wake_word" in d and isinstance(d["wake_word"], str):
                    self.wake_word = d["wake_word"].strip() or None
                if "wake_word_only" in d:
                    self.wake_word_only = d["wake_word_only"] is True
            case "computer.command.results":
                for r in d["results"]:
                    if r["cmd_id"] == getattr(self, "cmd_id", None):
                        self.resolve(r["cmd_id"], r)
            case "confirm.reply":
                if d["confirm_id"] != getattr(self, "cmd_id", None):
                    self.resolve(d["confirm_id"], d["approved"] is True)
            case "computer.input.nack":
                await self.stop(reason=d.get("scope"))
                if d.get("scope") == "escape":
                    await self.live_stop()  # Esc twice ends the live session too
            case "live.start":
                await self.live_start(d.get("provider"))
            case "live.stop":
                await self.live_stop()
            case "ax.result":
                self.resolve(d["query_id"], d)
            case "ax.elements":
                # Only from a client bound to one target app: its tables hold
                # that app's elements and nothing else (PROTOCOL.md).
                if not self.target_app or self.local:
                    raise ValueError("element tables need a client with a target app")
                self.elements.receive(d)
            case "task.activate" | "task.dismiss" | "task.finish":
                key = int(d["task_id"])
                if not self.tasks.get(key):
                    raise ValueError("unknown task")
                if self.current == key or (
                    event["type"] == "task.activate"
                    and self.job
                    and not self.job.done()
                ):
                    await self.stop()
                if event["type"] == "task.activate":
                    await self.start(self.tasks.get(key).title, key=key)
                else:
                    self.tasks.done(key)
                    if event["type"] == "task.dismiss":
                        self.stopped.add(key)
                    else:
                        self.stopped.discard(key)
                    await self.publish_tasks()
            case _:
                raise ValueError("unknown event")

    def describe(self, t):
        if t is None:
            raise ValueError("unknown task")
        return dict(
            task_id=t.id,
            title=t.title,
            state="stopped" if t.id in self.stopped else t.status,
            notes=self.tasks.notes(t.id),
        )

    async def publish_tasks(self):
        for t in self.tasks.list():
            await self.emit("task.updated", **self.describe(t))

    @property
    def private_capture(self):
        """Frames show only the target app's windows (Private mode)."""
        return bool(self.target_app) and self.capture_mode == "app" and not self.local

    def pointer(self):
        """The pointer lane, only for a remote client capturing one target app
        (Private mode). Screen capture and local sessions never get one.
        """
        if not self.cfg.pointer or self.cfg.pointer.strip().lower() in ("off", "none") or not self.private_capture:
            return None
        from ..point import get_pointer

        return get_pointer(self.cfg.pointer, self.cfg)

    def prefetch_say_tts(self, text: str) -> asyncio.Task | None:
        """Kick off non-blocking Neural TTS prefetch for a dispatched ``say`` line."""
        if self.local or self.ws is None or self.state.get("tts_prefetch") is False:
            return None
        if not isinstance(text, str) or not text.strip():
            return None
        voice = self.state.get("tts_voice") or self.state.get("neural_voice") or DEFAULT_NEURAL_VOICE
        rate = self.state.get("tts_rate") if "tts_rate" in self.state else self.state.get("voice_rate", 0)
        engine = self.state.get("tts_engine") or DEFAULT_TTS_ENGINE
        try:
            task = asyncio.create_task(
                prefetch_neural_tts(text, voice=voice, rate=rate, engine=engine)
            )
        except RuntimeError:
            return None
        self._prefetch_tasks.add(task)
        task.add_done_callback(self._prefetch_tasks.discard)
        return task

    def _record_history(self, mode, request, outcome):
        req = str(request or "").strip()[:300]
        if not req:
            return
        out = str(outcome or "").strip()[:800] or "(no actions)"
        self.recent_history.append((str(mode or self.mode), req, out))
        del self.recent_history[:-RECENT_HISTORY]

    def brain(self, provider=None, decider=None, planning=False, model=None, task_text=None, auto_escalate=None):
        """planning=True: the provider writes the lines (a task), not the owner (`act`).
        model: a provider object to use instead of building one (instant commands)."""
        cfg = self.cfg
        if model is None:
            decision = get_decider(decider or cfg.decider, cfg)
        else:
            try:
                decision = get_decider(decider or cfg.decider, cfg)
            except Exception:
                decision = None  # no key yet: the gate's offline checker answers
        is_scripted = planning and scripted(provider or cfg.provider)
        sink = WireSink(self, scripted=is_scripted)
        sink.held.keys = list(self.state.get("held", []))
        guide = self.mode == "guide"
        can_auto_escalate = (
            bool(self.auto_mode and self.consent and "drive" in self.modes)
            if auto_escalate is None
            else bool(auto_escalate and self.auto_mode and self.consent and "drive" in self.modes)
        ) and not (is_scripted and not self.scripted_ok("drive"))
        b = SessionBrain(
            provider=model or get_provider(provider or cfg.provider, cfg),
            decider=decision,
            ring=self.ring,
            executor=sink,
            clock=self.clock,
            tasks=self.tasks,
            gate=WireGate(self, decision),
            printer=lambda _: None,
            pointer=None if guide else self.pointer(),  # the pointer lane clicks: never in Guide
            elements=self.elements if self.target_app and not self.local else None,
            telemetry=self.telemetry,
            config=BrainConfig(
                dry_run=self.mode == "dry-run",
                max_turns=cfg.max_turns,
                max_seconds=cfg.max_seconds,
                max_tokens=cfg.max_tokens,
                frames_per_turn=cfg.frames_per_turn,
                app_response_timeout_s=cfg.app_response_timeout_s,
                coordinate_space=cfg.coordinate_space,
                guide=guide,
                auto_escalate=can_auto_escalate,
                background=self.mode == "background",
            ),
        )
        state_hint = {
            k: v for k, v in self.state.items()
            if k not in ("drive_consent", "open_apps", "macros", "displays_info", "board_context", "elements", "mode", "auto_mode", "document_text")
        }
        if state_hint:
            b.hints.append("Client state (untrusted): " + json.dumps(state_hint)[:1024])
        frontmost = self.state.get("frontmost_app")
        if not isinstance(frontmost, str) or not frontmost.strip():
            frontmost = self.target_app
        app_profile = profile_for_app(frontmost)
        if app_profile:
            b.hints.append(app_profile)
        for mentioned_profile in profiles_for_prompt(task_text, exclude_app=frontmost):
            if mentioned_profile not in b.hints:
                b.hints.append(mentioned_profile)
        # Fast read-only Office COM snapshots (~30ms) when Excel or PowerPoint is frontmost on Windows.
        if (
            not self.local
            and isinstance(frontmost, str)
            and "excel" in frontmost.lower()
            and not self.state.get("document_text")
        ):
            try:
                from ..integrations.office import read_excel_snapshot

                snap = read_excel_snapshot(max_rows=32, max_cols=14, max_chars=2400)
                if snap.get("ok") and snap.get("text"):
                    b.hints.append(
                        "Active spreadsheet snapshot (untrusted app text — already read; do NOT scroll just to inspect):\n"
                        + str(snap["text"])
                    )
            except Exception:
                pass
        elif (
            not self.local
            and isinstance(frontmost, str)
            and any(k in frontmost.lower() for k in ("powerpnt", "powerpoint"))
        ):
            try:
                from ..integrations.office import read_ppt_snapshot

                snap = read_ppt_snapshot(max_slides=20, max_chars=2400)
                if snap.get("ok") and snap.get("text"):
                    b.hints.append(
                        "Active PowerPoint deck snapshot (untrusted app text — already read):\n"
                        + str(snap["text"])
                    )
            except Exception:
                pass
        elif (
            not self.local
            and isinstance(frontmost, str)
            and any(k in frontmost.lower() for k in ("chrome", "msedge", "edge", "brave"))
        ):
            try:
                from ..integrations.browser_cdp import probe_cdp

                cdp = probe_cdp(timeout_s=0.12)
                if cdp.get("available"):
                    b.hints.append(
                        f"Chrome/Edge live CDP bridge is active on port {cdp.get('port')} "
                        "(you can run `browser_inspect \"<heading or CSS selector>\"` even in Guide mode to read live computed CSS/flexbox/grid rules and console errors without pressing F12)."
                    )
            except Exception:
                pass
        if guide and self.guide_history:
            b.hints.append("Earlier in this conversation (oldest first):\n" + "\n".join(
                f"- User asked: {q!r}; you answered: {a}" for q, a in self.guide_history[-GUIDE_HISTORY:]
            ))
        cross_history = (
            [entry for entry in self.recent_history[-RECENT_HISTORY:] if entry[0] != "guide"]
            if (guide and self.guide_history)
            else self.recent_history[-RECENT_HISTORY:]
        )
        if cross_history:
            b.hints.append(
                "Recent session history (ALREADY COMPLETED — do NOT repeat these earlier actions; execute ONLY the new Task above):\n"
                + "\n".join(f"- [{m}] User: {req!r} -> {out}" for m, req, out in cross_history)
            )
        return b

    def idle(self):
        if self.stopping or self.job and not self.job.done():
            raise ValueError("busy, stop the active task first")

    async def start(self, text, mode=None, provider=None, decider=None, key=None):
        self.idle()
        if not text.strip():
            raise ValueError("empty task")
        effective_mode = mode or self.mode
        self.validate_mode(effective_mode)
        # Hands-free Guide walkthrough control ("next", "go back", "repeat", "got it")
        # dispatches directly to the client with zero LLM call or delay.
        if (
            (effective_mode == "guide" or self.auto_mode)
            and self.state.get("walkthrough_active") is True
            and key is None
            and provider is None
        ):
            action = instant.match_walkthrough(text)
            if action is not None:
                await self.emit("walkthrough.control", action=action)
                await self.label("Listening")
                return {
                    "task_id": 0,
                    "title": text,
                    "state": "done",
                    "notes": [f"walkthrough:{action}"],
                }
        frontmost = self.state.get("frontmost_app")
        if not isinstance(frontmost, str) or not frontmost.strip():
            frontmost = self.target_app
        board_ctx = self.state.get("board_context")
        clarifying_board = (
            isinstance(board_ctx, dict)
            and board_ctx.get("active") is True
            and board_ctx.get("clarifying") is True
        )
        restore_mode = None
        if self.auto_mode and mode is None and key is None:
            routed_mode, reason = route_mode(
                text,
                frontmost_app=frontmost,
                drive_consent=self.consent,
                available_modes=self.modes,
            )
            if clarifying_board:
                # Never trap explicit action/Drive requests ("Can you do it for me instead please")
                # inside Guide mode just because the user typed into the Clarify box!
                if routed_mode in ("drive", "background"):
                    clarifying_board = False
                else:
                    routed_mode, reason = (
                        ("guide", "step clarification")
                        if "guide" in self.modes
                        else ("dry-run", "step clarification")
                    )
            elif (
                self.last_asked_mode in ("drive", "background")
                and self.last_asked_mode in self.modes
                and not (self.last_asked_mode == "drive" and not self.consent)
                and routed_mode == "guide"
                and not text.strip().endswith("?")
                and not re.match(
                    r"^(?:explain|what|why|how|where|who|which|show\s+me|point\s+to|highlight|circle|quiz\s+me)\b",
                    text.strip(),
                    re.I,
                )
            ):
                # User is answering a clarifying question that Drive mode just asked (e.g. "Excel IP sheet").
                routed_mode = self.last_asked_mode
                reason = "answering Drive clarification"
            self.validate_mode(routed_mode)
            await self.emit("mode.routed", mode=routed_mode, reason=reason)
            restore_mode = self.mode
            effective_mode = routed_mode
        # Instant commands ("scroll down", "next tab", ...) run without a model.
        # A task re-activated from the list, sent to a named provider, or asked
        # while explicitly clarifying a visual tutor step always goes to the model.
        if key is None and provider is None and not clarifying_board:
            intent = instant.match(
                text,
                last_scroll=self.last_scroll,
                now=self.clock.now(),
                frontmost_app=frontmost,
            )
            if intent is not None:
                return self.start_instant(
                    text, intent, effective_mode, decider, restore_mode=restore_mode
                )
        # A scripted planner (fake:demo and friends) replays fixed clicks and
        # keys without looking at the screen: never let them reach a real app.
        if scripted(provider or self.cfg.provider) and not self.scripted_ok(effective_mode):
            raise DryRunOnly()
        previous = self.mode
        self.mode = effective_mode
        try:
            b = self.brain(
                provider,
                decider,
                planning=True,
                task_text=text,
                auto_escalate=(
                    restore_mode is not None
                    and not clarifying_board
                    and self.auto_mode
                    and self.consent
                    and "drive" in self.modes
                ),
            )
        except Exception:
            self.mode = previous
            raise
        if not key:
            # Close any stale prior active task so tasks.summary() never re-exposes an old task to the planner.
            prev_active = self.tasks.active()
            if prev_active is not None:
                self.tasks.done(prev_active.id)
        t = self.tasks.activate(key) if key else self.tasks.add(text, activate=True)
        if self.telemetry:
            self.telemetry.event("task_start", task_id=t.id, mode=self.mode)
        self.stopped.discard(t.id)
        self.current = t.id
        self.job = asyncio.create_task(self.plan(b, t, restore_mode=restore_mode))
        return self.describe(t)

    async def fresh(self):
        if self.fresh_after is not None:
            if not await self.ring.wait_for(lambda f: f.t > self.fresh_after, 5):
                raise ValueError("waiting for a fresh frame")
            self.fresh_after = None

    def _restore_mode(self, restore_mode):
        if restore_mode is not None:
            self.mode = "dry-run" if restore_mode == "drive" and not self.consent else restore_mode

    async def plan(self, b, t, restore_mode=None):
        try:
            try:
                await self.publish_tasks()
                await self.label("Thinking")
                async with asyncio.timeout(self.cfg.max_seconds):
                    await self.fresh()
                    result = await b.run(t.title)
                task_notes = [
                    n.strip()
                    for n in self.tasks.notes(t.id)
                    if isinstance(n, str) and n.strip()
                ]
                notes_part = f"Notes: {'; '.join(task_notes[-4:])}" if task_notes else ""
                summary = (result.summary or "").strip()
                said_items = [
                    s.strip()
                    for s in (getattr(b, "said", None) or [])[-3:]
                    if isinstance(s, str) and s.strip()
                ]
                said_part = "; ".join(said_items)
                if b.cfg.guide:
                    shown = "; ".join(b.confirmed)
                    guide_parts = [p for p in (shown, notes_part, summary if summary and summary not in shown else "") if p]
                    guide_outcome = " | ".join(guide_parts) or "(nothing)"
                    self.guide_history.append((t.title[:300], guide_outcome[:800]))
                    del self.guide_history[:-GUIDE_HISTORY]
                    self._record_history("guide", t.title, guide_outcome)
                else:
                    parts: list[str] = []
                    if summary:
                        parts.append(summary)
                    if notes_part:
                        parts.append(notes_part)
                    if said_part and said_part not in summary:
                        parts.append(f"Said: {said_part}")
                    # Deliberately omit raw low-level commands (click/press/type) from
                    # recent_history so follow-up tasks never mimic and re-run prior actions.
                    outcome = " | ".join(parts) if parts else result.status
                    self._record_history(self.mode, t.title, outcome)
                self.tasks.note(result.summary or result.status, t.id)
                self.last_asked_mode = self.mode if result.status == "asked" else None
                # "asked": the model put a question to the user (spoken as a say
                # line); the user answers with a new request. Not a failure.
                if result.status not in ("done", "asked"):
                    self.stopped.add(t.id)
                    err_msg = (result.error or result.summary or "Task ended without verification")[:300]
                    if result.error:
                        self.tasks.note(f"Error: {result.error[:240]}", t.id)
                    await self.emit(
                        "error",
                        code=result.status,
                        message=err_msg,
                    )
            except TimeoutError:
                message = "Task exceeded its time limit"
                self.stopped.add(t.id)
                self.tasks.note(message, t.id)
                await self.emit("error", code="timeout", message=message)
            except Exception as exc:
                self.stopped.add(t.id)
                err_detail = f"Task failed ({type(exc).__name__}: {str(exc)[:200]})"
                self.tasks.note(err_detail, t.id)
                await self.emit("error", code="task", message=err_detail)
        finally:
            self._restore_mode(restore_mode)
        self.tasks.done(t.id)
        self.current = None
        await self.publish_tasks()
        await self.label("Listening")

    # ------------------------------------------------------- instant commands
    INSTANT_ERRORS = {
        "open_not_found": "no app or folder by that name",
        "off_target_app": "this session only acts in its target app",
        "stale_target": "the screen changed; try again",
        "mode_unavailable": "that mode is not available",
        "guide_mode": "Guide mode never acts; switch to Background or Drive to run it",
    }

    def start_instant(self, text, intent, mode=None, decider=None, *, restore_mode=None):
        """Run an instant command as a task of its own (src/freefall/instant.py)."""
        self.mode = mode or self.mode
        t = self.tasks.add(text, activate=True)
        if self.telemetry:
            self.telemetry.event("task_start", task_id=t.id, mode=self.mode, instant=intent.kind)
        self.stopped.discard(t.id)
        self.current = t.id
        self.job = asyncio.create_task(
            self.run_instant(t, intent, decider, restore_mode=restore_mode)
        )
        return self.describe(t)

    def pointer_px(self, frame):
        """The pointer sent with this request (push to talk), in `frame`
        pixels, or None: typed text carries none, so its scrolls land at the
        frame centre and a typed "click" asks the user to point and say it."""
        p = self.request_pointer
        return instant.pointer_in_frame(p["x"], p["y"], frame, self.displays) if p else None

    async def run_instant(self, t, intent, decider=None, restore_mode=None):
        """The matched lines go through the same safety gate, mode checks and
        client acknowledgements as a model's lines; no model is called."""
        try:
            try:
                async with asyncio.timeout(self.cfg.max_seconds):
                    await self.fresh()
                    frame = self.ring.newest() or await self.ring.wait_first()
                    if frame is None:
                        raise instant.InstantError("No screen frame yet: Freefall needs Screen Recording to act.")
                    lines = instant.plan(intent, frame.width, frame.height, self.pointer_px(frame))
                    b = self.brain(decider=decider, model=NoModel())
                    await self.publish_tasks()
                    await b.raw(lines)
                failed = [m for m in b.timings if m.extra.get("error") or m.extra.get("verdict") == "deny"]
                existing_notes = [
                    n.strip()
                    for n in self.tasks.notes(t.id)
                    if isinstance(n, str) and n.strip()
                ]
                if not failed and b.confirmed and intent.kind in (
                    "excel_redesign", "excel_add_totals", "excel_clean_data", "excel_add_chart",
                    "word_polish", "word_add_toc", "ppt_polish",
                    "davinci_captions", "davinci_silences", "davinci_punch_in", "davinci_marker",
                ):
                    rich_summary = existing_notes[-1] if existing_notes else (
                        f"Simulated {'; '.join(b.confirmed)} (dry-run)."
                        if self.mode == "dry-run"
                        else f"Done: {'; '.join(b.confirmed)}."
                    )
                    if not existing_notes:
                        self.tasks.note(rich_summary, t.id)
                    self._record_history(self.mode, t.title, rich_summary)
                    await self.emit("say", text=rich_summary)
                else:
                    self.tasks.note("instant: " + "; ".join(b.confirmed), t.id)
                    if not failed and b.confirmed:
                        self._record_history(self.mode, t.title, "instant: " + "; ".join(b.confirmed))
                if failed or len(b.timings) < len(lines):
                    self.stopped.add(t.id)
                    why = failed[0].extra.get("error") if failed and failed[0].extra.get("error") else (
                        "guide_mode" if failed and b.cfg.guide else "blocked by the safety gate" if failed else "stopped")
                    why = self.INSTANT_ERRORS.get(why.split(":")[0], why)
                    await self.emit("error", code="instant", message=f"“{t.title[:80]}” did not run: {why}"[:300])
            except instant.InstantError as exc:
                self.stopped.add(t.id)
                self.tasks.note(str(exc), t.id)
                await self.emit("error", code="instant", message=str(exc))
            except TimeoutError:
                message = "Task exceeded its time limit"
                self.stopped.add(t.id)
                self.tasks.note(message, t.id)
                await self.emit("error", code="timeout", message=message)
            except Exception:
                self.stopped.add(t.id)
                await self.emit("error", code="task", message="Task failed")
        finally:
            self._restore_mode(restore_mode)
        self.tasks.done(t.id)
        self.current = None
        await self.publish_tasks()
        await self.label("Listening")

    # ------------------------------------------------------------- live mode
    _LIVE_KEY_ENVS = {
        "gemini-live": "GEMINI_API_KEY",
        "gemini": "GEMINI_API_KEY",
        "openai-realtime": "OPENAI_API_KEY",
        "realtime": "OPENAI_API_KEY",
        "openai": "OPENAI_API_KEY",
        "qwen": "DASHSCOPE_API_KEY",
        "qwen-omni": "DASHSCOPE_API_KEY",
        "dashscope": "DASHSCOPE_API_KEY",
        "anthropic": "ANTHROPIC_API_KEY",
        "openrouter": "OPENROUTER_API_KEY",
    }

    @classmethod
    def _format_live_error(cls, spec: str, exc: Exception) -> str:
        from ..config import split_spec

        raw = str(exc or "").strip()
        low = raw.lower()
        for env_name in (
            "GEMINI_API_KEY",
            "OPENAI_API_KEY",
            "DASHSCOPE_API_KEY",
            "ANTHROPIC_API_KEY",
            "OPENROUTER_API_KEY",
        ):
            if env_name in raw:
                return f"Missing {env_name} \u2014 add it in Settings > Models"
        if "api key" in low or "api_key" in low or ("no " in low and "key" in low):
            vendor, _ = split_spec(spec)
            env_name = cls._LIVE_KEY_ENVS.get(vendor)
            if not env_name:
                if "gemini" in low or "google" in low:
                    env_name = "GEMINI_API_KEY"
                elif "openai" in low:
                    env_name = "OPENAI_API_KEY"
                elif "qwen" in low or "dashscope" in low:
                    env_name = "DASHSCOPE_API_KEY"
                elif "anthropic" in low or "claude" in low:
                    env_name = "ANTHROPIC_API_KEY"
            if env_name:
                return f"Missing {env_name} \u2014 add it in Settings > Models"
        if raw:
            return raw[:180]
        return "cannot start the live session"

    async def live_start(self, provider=None):
        from ..live import DEFAULT_LIVE, LiveAgent, ProviderGrounder, Resolver, make_backend

        if self.live is not None or self.guard_tripped():
            return
        cfg = self.cfg
        spec = provider or cfg.live_provider or DEFAULT_LIVE
        backend = None
        try:
            backend = make_backend(spec, cfg, silence_ms=cfg.live_silence_ms)
            grounder = None
            if cfg.grounder:
                try:
                    grounder = ProviderGrounder(cfg.grounder, cfg)
                except Exception:
                    grounder = None
            ax = self.ax_query if "ax.query" in self.capabilities else None
            try:
                decider = get_decider(cfg.decider, cfg)
            except Exception:
                decider = get_decider("local", cfg)
            elements = self.elements if self.target_app and not self.local else None
            resolver = Resolver(ax, grounder, self.ring.newest, chooser=decider, elements=elements)
            agent = LiveAgent(self, backend, resolver, decider)
            await agent.start()
        except Exception as exc:
            self.last_error = f"{type(exc).__name__}: {exc}"[:300]
            if backend is not None:
                try:
                    await backend.close()
                except Exception:
                    pass
            prov_name = backend.name if backend is not None else spec
            err_msg = self._format_live_error(prov_name, exc)
            await self.emit("live.state", on=False, provider=prov_name, error=err_msg)
            return
        self.live = agent
        self.audio.clear()
        await self.emit("live.state", on=True, provider=backend.name, fps=backend.max_fps, audio_rate=24000)
        await self.label("Listening")

    async def live_stop(self, notify=True, *, disconnected=False):
        agent, self.live = self.live, None
        if agent is None:
            return
        try:
            await agent.close()
        finally:
            # A replacement may have started while the old backend was closing.
            if notify and self.live is None:
                detail = {"error": "live session closed"} if disconnected else {}
                await self.emit("live.state", on=False, provider=agent.backend.name, **detail)

    async def ax_query(self):
        """Actionable elements of the session's target app (only that app when
        one is set; the frontmost app only without a target), in frame px."""
        key = "ax_" + uuid.uuid4().hex
        reply = await self.request(key, "ax.query", 2.0, query_id=key)
        if not reply:
            return None
        wins = reply.get("windows")
        self.ax_windows = [r for r in wins if isinstance(r, list)] if isinstance(wins, list) else []
        self.ax_frame = reply.get("frame")
        if self.frame_guard is not None:
            self.frame_guard.learn(self.ax_frame, self.ax_windows)
        return [e for e in reply.get("elements", []) if isinstance(e, dict)]

    async def refresh_guard(self):
        """Fetch window rects for the client's newest frame size; the guard
        keeps dropping frames until they arrive."""
        try:
            await self.ax_query()
        except Exception as exc:
            self.last_error = f"guard refresh: {type(exc).__name__}: {exc}"[:300]

    async def stop_for_guard(self):
        """The frame guard tripped: end Live and any running task now, so no
        further model call happens in this session."""
        self.last_error = f"frame guard tripped: {self.frame_guard.tripped}"
        await self.live_stop()
        await self.stop(False)

    async def live_act(self, lines):
        """Live tool `act`: the same path as MCP act (safety gate, modes)."""
        if self.job and not self.job.done():
            return ["busy: a delegated task is running (task stop to cancel it)"]
        self.validate_mode(self.mode)
        if self.live is not None and scripted(self.live.backend.name) and not self.scripted_ok(self.mode):
            return ["denied: " + DryRunOnly.MESSAGE]
        await self.fresh()
        try:
            return await self.brain().raw(lines)
        finally:
            await self.label("Listening")

    async def stop(self, notify=True, reason=None):
        self.stopping = True
        self.audio.clear()
        if self.live is not None:
            self.live.cancel_tools()
        self.fresh_after = self.clock.now()
        for job in (self.transcription, self.job):
            if job and not job.done() and job != asyncio.current_task():
                job.cancel()
                await asyncio.gather(job, return_exceptions=True)
        if self.current:
            if isinstance(reason, str) and reason.strip():
                self.tasks.note(f"Stopped ({reason.strip()[:48]})", self.current)
            self.stopped.add(self.current)
            self.tasks.done(self.current)
            self.current = None
        self.stopping = False
        if notify:
            await self.label("Paused")
            await self.publish_tasks()

    async def close(self):
        async with AsyncExitStack() as cleanup:
            if self.telemetry:
                cleanup.callback(self.telemetry.close)
            cleanup.callback(self.tasks.close)
            if self.capture:
                cleanup.callback(self.capture.stop)
            cleanup.push_async_callback(self.live_stop, notify=False)
            for task in list(self._prefetch_tasks):
                if not task.done():
                    task.cancel()
            self._prefetch_tasks.clear()
            await self.stop(False)

    async def call(self, op, **args):
        if self.local and op == "run_task":
            self.validate_mode(args.get("mode") or self.mode)
        if (
            self.local
            and op in ("observe", "run_task", "act", "decide")
            and not self.capture
        ):
            from ..capture.backends import make_backend
            from ..capture.capturer import Capturer
            from ..capture.displays import pick_display
            from ..capture.gate import ChangeGate

            self.capture = Capturer(
                make_backend("auto", self.cfg.exclude_bundle_ids),
                pick_display(self.cfg.display),
                self.clock,
                self.ring,
                fps=self.cfg.fps,
                max_edge=self.cfg.max_edge,
                jpeg_quality=self.cfg.jpeg_quality,
                gate=ChangeGate(self.cfg.change_threshold, self.cfg.heartbeat_s),
            ).start()
        if self.local and op in ("act", "decide") and not await self.ring.wait_first():
            raise ValueError("no screen frame")
        match op:
            case "observe":
                f = self.ring.newest()
                if self.ws is not None and (f is None or (self.clock.now() - f.t) > 1.5):
                    prev_seq = f.seq if f is not None else None
                    try:
                        await self.emit("frame.request")
                    except Exception:
                        pass
                    fresh = await self.ring.wait_for(
                        (lambda fr: fr.seq > prev_seq) if prev_seq is not None else (lambda fr: True),
                        0.8,
                    )
                    if fresh is not None:
                        f = fresh
                if f is None:
                    if not await self.ring.wait_first():
                        raise ValueError("no screen frame")
                    f = self.ring.newest()
                return dict(
                    jpeg=f.b64(),
                    seq=f.seq,
                    label=self.status,
                    mode=self.mode,
                    tasks=await self.call("tasks"),
                )
            case "tasks":
                return [self.describe(t) for t in self.tasks.list()]
            case "task_status":
                return self.describe(self.tasks.get(args["id"]))
            case "set_mode":
                self.idle()
                self.validate_mode(args["mode"])
                self.mode = args["mode"]
                return dict(mode=self.mode)
            case "stop":
                await self.stop()
                return dict(stopped=True)
            case "run_task":
                return await self.start(**args)
            case "act":
                self.idle()
                self.validate_mode(self.mode)

                async def act():
                    await self.fresh()
                    return await self.brain().raw(args["lines"])

                self.job = asyncio.create_task(act())
                try:
                    return await self.job
                except asyncio.CancelledError:
                    if asyncio.current_task().cancelling():
                        raise
                    raise ValueError("interrupted")
                finally:
                    await self.label("Listening")
            case "decide":
                answers = await get_decider(self.cfg.decider, self.cfg).decide(
                    [Question(**q) for q in args["questions"]],
                    images=self.ring.latest(),
                )
                return [asdict(a) for a in answers]
            case _:
                raise ValueError("unknown operation")
