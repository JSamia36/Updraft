"""Free built-in Neural TTS backed by Microsoft Edge neural voices (zero API key).

Provides natural human MP3 synthesis via ``edge-tts``, an in-memory LRU cache
for < 1 ms replay of repeated phrases, and graceful error handling so offline
environments or missing packages never crash the local brain server.
"""
from __future__ import annotations

import asyncio
import re
import time
from collections import OrderedDict
from dataclasses import dataclass
from typing import Any

DEFAULT_NEURAL_VOICE = "en-US-AvaMultilingualNeural"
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
    """Async Edge Neural TTS synthesizer with bounded in-memory LRU cache."""

    def __init__(self, *, max_entries: int = CACHE_MAX_ENTRIES, timeout_s: float = DEFAULT_SYNTH_TIMEOUT_S):
        self.max_entries = max(1, int(max_entries))
        self.timeout_s = float(timeout_s)
        self._cache: OrderedDict[tuple[str, str, str], bytes] = OrderedDict()

    @property
    def cache_size(self) -> int:
        return len(self._cache)

    def clear_cache(self) -> None:
        self._cache.clear()

    def _cache_get(self, key: tuple[str, str, str]) -> bytes | None:
        audio = self._cache.get(key)
        if audio is not None:
            self._cache.move_to_end(key)
        return audio

    def _cache_put(self, key: tuple[str, str, str], audio: bytes) -> None:
        self._cache[key] = audio
        self._cache.move_to_end(key)
        while len(self._cache) > self.max_entries:
            self._cache.popitem(last=False)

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

    async def synthesize(
        self,
        text: str,
        *,
        voice: str | None = None,
        rate: int | float | str | None = 0,
        timeout_s: float | None = None,
    ) -> TtsResult:
        """Synthesize `text` to MP3 bytes, using the LRU cache when available."""
        t0 = time.perf_counter()
        clean_text = sanitize_tts_text(text)
        resolved_voice = normalize_voice(voice)
        rate_str = rate_to_edge_str(rate)
        key = (resolved_voice, rate_str, clean_text)

        cached = self._cache_get(key)
        if cached is not None:
            elapsed_ms = (time.perf_counter() - t0) * 1000.0
            return TtsResult(
                audio=cached,
                voice=resolved_voice,
                rate=rate_str,
                cache_hit=True,
                elapsed_ms=elapsed_ms,
            )

        effective_timeout = self.timeout_s if timeout_s is None else float(timeout_s)
        try:
            audio = await asyncio.wait_for(
                self._synthesize_edge(clean_text, resolved_voice, rate_str),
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

        self._cache_put(key, audio)
        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        return TtsResult(
            audio=audio,
            voice=resolved_voice,
            rate=rate_str,
            cache_hit=False,
            elapsed_ms=elapsed_ms,
        )


default_service = NeuralTtsService()


async def synthesize(
    text: str,
    *,
    voice: str | None = None,
    rate: int | float | str | None = 0,
    timeout_s: float | None = None,
) -> TtsResult:
    """Synthesize text using the shared default NeuralTtsService."""
    return await default_service.synthesize(text, voice=voice, rate=rate, timeout_s=timeout_s)


def clear_cache() -> None:
    """Clear the shared default NeuralTtsService cache."""
    default_service.clear_cache()
