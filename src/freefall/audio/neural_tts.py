"""Free built-in Neural TTS backed by Microsoft Edge neural voices + optional offline Kokoro ONNX.

Provides natural human MP3 synthesis via ``edge-tts``, optional 100% offline WAV
synthesis via ``kokoro-onnx``, an in-memory LRU cache for < 1 ms replay of
repeated phrases, and in-flight request deduplication so background prefetching
and incoming HTTP requests share a single synthesis task.
"""
from __future__ import annotations

import asyncio
import re
import time
from collections import OrderedDict
from dataclasses import dataclass
from typing import Any

from . import local_neural_tts

DEFAULT_NEURAL_VOICE = "en-US-AvaMultilingualNeural"
DEFAULT_TTS_ENGINE = "auto"
VALID_TTS_ENGINES: frozenset[str] = frozenset({"auto", "edge", "kokoro"})
MAX_TTS_TEXT_CHARS = 1200
CACHE_MAX_ENTRIES = 48
DEFAULT_SYNTH_TIMEOUT_S = 12.0

NEURAL_VOICES: tuple[dict[str, str], ...] = (
    {
        "id": "en-US-AvaMultilingualNeural",
        "name": "Ava — Natural Female (Default)",
        "gender": "female",
        "description": "Warm, conversational female neural voice",
    },
    {
        "id": "en-US-AndrewMultilingualNeural",
        "name": "Andrew — Natural Male",
        "gender": "male",
        "description": "Warm, conversational male neural voice",
    },
    {
        "id": "en-US-AriaNeural",
        "name": "Aria — Crisp Female",
        "gender": "female",
        "description": "Crisp, articulate female neural voice",
    },
    {
        "id": "en-US-BrianMultilingualNeural",
        "name": "Brian — Friendly Male",
        "gender": "male",
        "description": "Calm, friendly male neural voice",
    },
    {
        "id": "en-US-EmmaMultilingualNeural",
        "name": "Emma — Bright Female",
        "gender": "female",
        "description": "Clear, bright female neural voice",
    },
)

NEURAL_VOICE_IDS: frozenset[str] = frozenset(v["id"] for v in NEURAL_VOICES)

_VOICE_ALIASES: dict[str, str] = {
    "ava": "en-US-AvaMultilingualNeural",
    "andrew": "en-US-AndrewMultilingualNeural",
    "aria": "en-US-AriaNeural",
    "brian": "en-US-BrianMultilingualNeural",
    "emma": "en-US-EmmaMultilingualNeural",
}
_EDGE_VOICE_ID_RE = re.compile(r"^[a-z]{2,3}-[A-Z]{2}-[A-Za-z0-9]+Neural$")
_EDGE_RATE_STR_RE = re.compile(r"^([+-]?)(\d{1,3})%$")


class NeuralTtsUnavailable(RuntimeError):
    """Raised when edge-tts is unavailable, offline, or synthesis fails."""


@dataclass(frozen=True)
class TtsResult:
    audio: bytes
    voice: str
    rate: str
    cache_hit: bool
    elapsed_ms: float
    engine: str = "edge"
    content_type: str = "audio/mpeg"
    cache_state: str = "miss"


def normalize_engine(engine: str | None) -> str:
    """Normalize requested TTS engine ('auto' | 'edge' | 'kokoro')."""
    if engine is None:
        return DEFAULT_TTS_ENGINE
    if not isinstance(engine, str):
        raise ValueError("engine must be one of: auto, edge, kokoro")
    cleaned = engine.strip().lower()
    if not cleaned:
        return DEFAULT_TTS_ENGINE
    if cleaned not in VALID_TTS_ENGINES:
        raise ValueError(f"unsupported engine {engine!r}; expected auto, edge, or kokoro")
    return cleaned


def list_voices() -> list[dict[str, str]]:
    """Return the curated neural voices payload for GET /v1/tts/voices."""
    return [{"id": v["id"], "name": v["name"]} for v in NEURAL_VOICES]


def normalize_voice(voice: str | None) -> str:
    """Resolve a requested voice id or short name to a valid neural voice id."""
    if not isinstance(voice, str):
        return DEFAULT_NEURAL_VOICE
    cleaned = voice.strip()
    if not cleaned:
        return DEFAULT_NEURAL_VOICE
    if cleaned in NEURAL_VOICE_IDS:
        return cleaned
    low = cleaned.lower()
    if low in _VOICE_ALIASES:
        return _VOICE_ALIASES[low]
    for vid in NEURAL_VOICE_IDS:
        if vid.lower() == low:
            return vid
    if _EDGE_VOICE_ID_RE.match(cleaned):
        return cleaned
    return DEFAULT_NEURAL_VOICE


def rate_to_edge_str(rate: int | float | str | None) -> str:
    """Map integer rate (-10..+10) cleanly to an Edge TTS rate string ('-20%'..'+40%').

    -10 -> '-20%', 0 -> '+0%', +10 -> '+40%'.
    Also accepts pre-formatted percentage strings like '+15%' or '-10%'.
    """
    if rate is None:
        return "+0%"
    if isinstance(rate, str):
        s = rate.strip()
        if not s:
            return "+0%"
        m = _EDGE_RATE_STR_RE.match(s)
        if m:
            sign = -1 if m.group(1) == "-" else 1
            val = max(-20, min(40, sign * int(m.group(2))))
            return f"{val:+d}%"
        try:
            rate = float(s)
        except ValueError:
            return "+0%"
    if isinstance(rate, bool) or not isinstance(rate, (int, float)):
        return "+0%"
    clamped = max(-10.0, min(10.0, float(rate)))
    pct = round(clamped * 2.0) if clamped <= 0 else round(clamped * 4.0)
    pct = max(-20, min(40, int(pct)))
    return f"{pct:+d}%"


def sanitize_tts_text(text: Any, *, max_chars: int = MAX_TTS_TEXT_CHARS) -> str:
    """Normalize and cap input text for TTS synthesis; raises ValueError if empty."""
    if not isinstance(text, str):
        raise ValueError("text must be a non-empty string")
    cleaned = " ".join(ch for ch in "".join(c if (c.isprintable() or c in "\r\n\t") else " " for c in text).split())
    cleaned = cleaned[:max_chars].strip()
    if not cleaned:
        raise ValueError("text must be a non-empty string")
    return cleaned


class NeuralTtsService:
    """Async Edge + optional offline Kokoro TTS synthesizer with LRU cache & in-flight deduplication."""

    def __init__(
        self,
        *,
        max_entries: int = CACHE_MAX_ENTRIES,
        timeout_s: float = DEFAULT_SYNTH_TIMEOUT_S,
        local_tts: local_neural_tts.LocalNeuralTts | None = None,
    ):
        self.max_entries = max(1, int(max_entries))
        self.timeout_s = float(timeout_s)
        self._local_tts = local_tts or local_neural_tts.default_local_tts
        # Cache values: (audio_bytes, actual_engine, content_type)
        self._cache: OrderedDict[tuple[str, str, str, str], tuple[bytes, str, str]] = OrderedDict()
        # Shared in-flight synthesis tasks keyed by (engine_mode, voice, rate_str, clean_text)
        self._inflight: dict[tuple[str, str, str, str], asyncio.Task[tuple[bytes, str, str]]] = {}

    @property
    def cache_size(self) -> int:
        return len(self._cache)

    @property
    def inflight_count(self) -> int:
        return len(self._inflight)

    def clear_cache(self) -> None:
        self._cache.clear()

    def _cache_get(
        self,
        key: tuple[str, str, str, str],
        *,
        allow_cross_lookup: bool = True,
    ) -> tuple[bytes, str, str] | None:
        entry = self._cache.get(key)
        if entry is not None:
            self._cache.move_to_end(key)
            return entry
        if not allow_cross_lookup:
            return None
        engine_mode, voice, rate_str, text = key
        if engine_mode == "auto":
            for alt in ("edge", "kokoro"):
                alt_key = (alt, voice, rate_str, text)
                alt_entry = self._cache.get(alt_key)
                if alt_entry is not None:
                    self._cache.move_to_end(alt_key)
                    return alt_entry
        elif engine_mode in ("edge", "kokoro"):
            auto_key = ("auto", voice, rate_str, text)
            auto_entry = self._cache.get(auto_key)
            if auto_entry is not None and auto_entry[1] == engine_mode:
                self._cache.move_to_end(auto_key)
                return auto_entry
        return None

    def _cache_put(self, key: tuple[str, str, str, str], entry: tuple[bytes, str, str]) -> None:
        self._cache[key] = entry
        self._cache.move_to_end(key)
        while len(self._cache) > self.max_entries:
            self._cache.popitem(last=False)

    def _kokoro_available(self) -> bool:
        try:
            return bool(self._local_tts.is_available())
        except Exception:
            return False

    async def _synthesize_edge(self, text: str, voice: str, rate_str: str) -> bytes:
        try:
            import edge_tts
        except ImportError as exc:
            raise NeuralTtsUnavailable(
                "edge-tts is not installed; run: uv pip install edge-tts"
            ) from exc

        communicate = edge_tts.Communicate(text, voice=voice, rate=rate_str)
        chunks: list[bytes] = []
        async for chunk in communicate.stream():
            if isinstance(chunk, dict) and chunk.get("type") == "audio":
                data = chunk.get("data")
                if isinstance(data, (bytes, bytearray)) and data:
                    chunks.append(bytes(data))
        audio = b"".join(chunks)
        if not audio:
            raise NeuralTtsUnavailable("edge-tts returned empty audio stream")
        return audio

    async def _synthesize_kokoro(self, text: str, voice: str, rate_str: str) -> tuple[bytes, str]:
        try:
            return await self._local_tts.synthesize(text, voice=voice, rate=rate_str)
        except local_neural_tts.LocalNeuralTtsUnavailable as exc:
            raise NeuralTtsUnavailable(str(exc)) from exc
        except NeuralTtsUnavailable:
            raise
        except Exception as exc:
            raise NeuralTtsUnavailable(
                f"Kokoro offline TTS failed ({type(exc).__name__}): {str(exc)[:180]}"
            ) from exc

    async def _run_engine(
        self,
        clean_text: str,
        resolved_voice: str,
        rate_str: str,
        engine_mode: str,
        effective_timeout: float,
    ) -> tuple[bytes, str, str]:
        if engine_mode == "kokoro":
            try:
                audio, ctype = await asyncio.wait_for(
                    self._synthesize_kokoro(clean_text, resolved_voice, rate_str),
                    timeout=effective_timeout,
                )
            except NeuralTtsUnavailable:
                raise
            except TimeoutError as exc:
                raise NeuralTtsUnavailable(
                    f"Kokoro offline TTS timed out after {effective_timeout:.1f}s"
                ) from exc
            except Exception as exc:
                raise NeuralTtsUnavailable(
                    f"Kokoro offline TTS failed ({type(exc).__name__}): {str(exc)[:180]}"
                ) from exc
            return audio, "kokoro", ctype

        # "edge" or "auto" (Edge first; "auto" falls back to Kokoro if available)
        edge_exc: NeuralTtsUnavailable | None = None
        try:
            audio = await asyncio.wait_for(
                self._synthesize_edge(clean_text, resolved_voice, rate_str),
                timeout=effective_timeout,
            )
            return audio, "edge", "audio/mpeg"
        except NeuralTtsUnavailable as exc:
            edge_exc = exc
        except TimeoutError as exc:
            edge_exc = NeuralTtsUnavailable(
                f"Neural TTS timed out after {effective_timeout:.1f}s (offline or slow network)"
            )
            edge_exc.__cause__ = exc
        except Exception as exc:
            edge_exc = NeuralTtsUnavailable(
                f"Neural TTS synthesis failed ({type(exc).__name__}): {str(exc)[:180]}"
            )
            edge_exc.__cause__ = exc

        if engine_mode == "auto" and self._kokoro_available():
            try:
                audio, ctype = await asyncio.wait_for(
                    self._synthesize_kokoro(clean_text, resolved_voice, rate_str),
                    timeout=effective_timeout,
                )
                return audio, "kokoro", ctype
            except Exception:
                pass
        raise edge_exc

    def _start_inflight_task(
        self,
        key: tuple[str, str, str, str],
        clean_text: str,
        resolved_voice: str,
        rate_str: str,
        engine_mode: str,
        effective_timeout: float,
    ) -> asyncio.Task[tuple[bytes, str, str]]:
        async def _runner() -> tuple[bytes, str, str]:
            try:
                entry = await self._run_engine(
                    clean_text,
                    resolved_voice,
                    rate_str,
                    engine_mode,
                    effective_timeout,
                )
                self._cache_put(key, entry)
                return entry
            finally:
                if self._inflight.get(key) is task:
                    self._inflight.pop(key, None)

        task: asyncio.Task[tuple[bytes, str, str]] = asyncio.create_task(_runner())
        self._inflight[key] = task

        def _consume_exception(t: asyncio.Task[tuple[bytes, str, str]]) -> None:
            if not t.cancelled():
                try:
                    t.exception()
                except Exception:
                    pass

        task.add_done_callback(_consume_exception)
        return task

    def _find_inflight(self, key: tuple[str, str, str, str]) -> asyncio.Task[tuple[bytes, str, str]] | None:
        task = self._inflight.get(key)
        if task is not None and not task.done():
            return task
        engine_mode, voice, rate_str, text = key
        if engine_mode == "edge":
            alt = self._inflight.get(("auto", voice, rate_str, text))
            if alt is not None and not alt.done():
                return alt
        elif engine_mode == "auto":
            alt = self._inflight.get(("edge", voice, rate_str, text))
            if alt is not None and not alt.done():
                return alt
        return None

    async def synthesize(
        self,
        text: str,
        *,
        voice: str | None = None,
        rate: int | float | str | None = 0,
        engine: str | None = DEFAULT_TTS_ENGINE,
        timeout_s: float | None = None,
    ) -> TtsResult:
        """Synthesize `text` to audio bytes using LRU cache & in-flight task deduplication."""
        t0 = time.perf_counter()
        clean_text = sanitize_tts_text(text)
        resolved_voice = normalize_voice(voice)
        rate_str = rate_to_edge_str(rate)
        engine_mode = normalize_engine(engine)
        key = (engine_mode, resolved_voice, rate_str, clean_text)

        cached = self._cache_get(key)
        if cached is not None:
            audio, used_engine, ctype = cached
            elapsed_ms = (time.perf_counter() - t0) * 1000.0
            return TtsResult(
                audio=audio,
                voice=resolved_voice,
                rate=rate_str,
                cache_hit=True,
                elapsed_ms=elapsed_ms,
                engine=used_engine,
                content_type=ctype,
                cache_state="hit",
            )

        effective_timeout = self.timeout_s if timeout_s is None else float(timeout_s)
        existing = self._find_inflight(key)
        joined_inflight = existing is not None
        task = existing or self._start_inflight_task(
            key, clean_text, resolved_voice, rate_str, engine_mode, effective_timeout
        )

        try:
            audio, used_engine, ctype = await asyncio.wait_for(
                asyncio.shield(task),
                timeout=effective_timeout,
            )
        except NeuralTtsUnavailable:
            raise
        except TimeoutError as exc:
            raise NeuralTtsUnavailable(
                f"Neural TTS timed out after {effective_timeout:.1f}s (offline or slow network)"
            ) from exc
        except Exception as exc:
            raise NeuralTtsUnavailable(
                f"Neural TTS synthesis failed ({type(exc).__name__}): {str(exc)[:180]}"
            ) from exc

        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        return TtsResult(
            audio=audio,
            voice=resolved_voice,
            rate=rate_str,
            cache_hit=False,
            elapsed_ms=elapsed_ms,
            engine=used_engine,
            content_type=ctype,
            cache_state="inflight" if joined_inflight else "miss",
        )

    async def prefetch(
        self,
        text: str,
        *,
        voice: str | None = None,
        rate: int | float | str | None = 0,
        engine: str | None = DEFAULT_TTS_ENGINE,
        timeout_s: float | None = None,
    ) -> bool:
        """Warm the cache in the background without ever raising."""
        try:
            await self.synthesize(
                text,
                voice=voice,
                rate=rate,
                engine=engine,
                timeout_s=timeout_s,
            )
            return True
        except Exception:
            return False


default_service = NeuralTtsService()


async def synthesize(
    text: str,
    *,
    voice: str | None = None,
    rate: int | float | str | None = 0,
    engine: str | None = DEFAULT_TTS_ENGINE,
    timeout_s: float | None = None,
) -> TtsResult:
    """Synthesize text using the shared default NeuralTtsService."""
    return await default_service.synthesize(
        text,
        voice=voice,
        rate=rate,
        engine=engine,
        timeout_s=timeout_s,
    )


async def prefetch_neural_tts(
    text: str,
    *,
    voice: str | None = None,
    rate: int | float | str | None = 0,
    engine: str | None = DEFAULT_TTS_ENGINE,
    service: NeuralTtsService | None = None,
) -> bool:
    """Non-throwing background prefetch helper sharing in-flight tasks with POST /v1/tts."""
    svc = service or default_service
    return await svc.prefetch(text, voice=voice, rate=rate, engine=engine)


def clear_cache() -> None:
    """Clear the shared default NeuralTtsService cache."""
    default_service.clear_cache()
