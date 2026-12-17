"""Pluggable speech-to-text. Specs:

  openai:<model>      OpenAI /v1/audio/transcriptions (e.g. gpt-4o-mini-transcribe)
  groq:<model>        any OpenAI-compatible transcription endpoint via base_urls
  openai-compatible:<model>  a local or self-hosted server; the key is optional
  gemini:<model>      Google Gemini generateContent with inline WAV audio
  whisper:<model>     Local faster-whisper (e.g. whisper:base.en, no API key)
  windows:sapi        Built-in Windows offline speech recognition (no API key)
  fake:<text>         returns fixed text (tests)
"""
from __future__ import annotations

import asyncio
import base64
import io
import math
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
import wave
from typing import Any, Protocol

import httpx

from ..config import Config, split_spec
from ..providers._http import _safe_error_text, client


class STT(Protocol):
    name: str

    async def transcribe(self, pcm: bytes, rate: int) -> str: ...


def pcm_to_wav(pcm: bytes, rate: int) -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm)
    return buf.getvalue()


# Local OpenAI-compatible servers (LiteLLM, vLLM, faster-whisper-server, ...)
# often run without a key, like the openai-compatible planner provider.
KEYLESS_VENDORS = {"openai-compatible"}


class OpenAITranscription:
    def __init__(self, model: str, api_key: str | None, base_url: str, vendor: str = "openai"):
        self.model = model
        self.vendor = vendor
        self.name = f"{vendor}:{model}"
        self._key = api_key
        self.base_url = base_url
        self.last_ms = 0.0

    async def transcribe(self, pcm: bytes, rate: int) -> str:
        if not self._key and self.vendor not in KEYLESS_VENDORS:
            env_hint = {
                "openai": "OPENAI_API_KEY",
                "groq": "GROQ_API_KEY",
            }.get(self.vendor, f"{self.vendor.upper()}_API_KEY")
            raise RuntimeError(f"no API key for STT {self.name} (set {env_hint})")
        t0 = time.perf_counter()
        resp = await client(self.base_url).post(
            f"{self.base_url}/audio/transcriptions",
            headers={"authorization": f"Bearer {self._key}"} if self._key else {},
            data={"model": self.model, "response_format": "json"},
            files={"file": ("audio.wav", pcm_to_wav(pcm, rate), "audio/wav")},
            timeout=httpx.Timeout(30.0),
        )
        self.last_ms = (time.perf_counter() - t0) * 1000
        if resp.status_code >= 400:
            raise RuntimeError(f"STT HTTP {resp.status_code}: {resp.text[:200]}")
        return (resp.json().get("text") or "").strip()


class GeminiTranscription:
    _PROMPT = (
        "Transcribe this audio verbatim. Return only the spoken words, "
        "or an empty string if there is no speech."
    )

    def __init__(self, model: str, api_key: str | None, base_url: str):
        self.model = (model or "gemini-3.5-flash-lite").removeprefix("models/")
        self.name = f"gemini:{self.model}"
        self._key = api_key
        self.base_url = base_url
        self.last_ms = 0.0

    async def transcribe(self, pcm: bytes, rate: int) -> str:
        if not self._key:
            raise RuntimeError(f"no API key for STT {self.name}")
        audio_b64 = base64.b64encode(pcm_to_wav(pcm, rate)).decode("ascii")
        payload = {
            "contents": [
                {
                    "role": "user",
                    "parts": [
                        {"inline_data": {"mime_type": "audio/wav", "data": audio_b64}},
                        {"text": self._PROMPT},
                    ],
                }
            ],
            "generationConfig": {"temperature": 0.0, "maxOutputTokens": 256},
        }
        t0 = time.perf_counter()
        resp = await client(self.base_url).post(
            f"{self.base_url}/models/{self.model}:generateContent",
            headers={"x-goog-api-key": self._key, "content-type": "application/json"},
            json=payload,
            timeout=httpx.Timeout(30.0),
        )
        self.last_ms = (time.perf_counter() - t0) * 1000
        if resp.status_code >= 400:
            raise RuntimeError(f"STT HTTP {resp.status_code}: {_safe_error_text(resp.content, 200)}")
        parts = [
            part.get("text", "")
            for cand in resp.json().get("candidates", [])
            for part in cand.get("content", {}).get("parts", [])
            if part.get("text") and not part.get("thought")
        ]
        return "".join(parts).strip()


_WHISPER_MODELS: dict[str, Any] = {}
_WHISPER_LOCK = threading.Lock()

SUPPORTED_WHISPER_MODELS = (
    "tiny.en",
    "base.en",
    "small.en",
    "distil-small.en",
)

DEFAULT_INITIAL_PROMPT = (
    "Updraft, Freefall, DaVinci Resolve, timeline, playhead, blade, razor, ripple delete, trim, split clip, "
    "cross dissolve, keyframe, color wheels, serial node, Fairlight, Deliver, LUT, export, "
    "VS Code, Antigravity, Codex, Claude, Python, TypeScript, C#, DevTools, flexbox, subnetting, CIDR, "
    "whiteboard, chalkboard, clarify, scroll down, zoom in, next step, got it, "
    "Excel, workbook, spreadsheet, formula, SUM, pivot table, Word, PowerPoint, Outlook, paste, new tab."
)
_WHISPER_PROMPT = DEFAULT_INITIAL_PROMPT


def _resolve_whisper_model_name(model: str) -> str:
    raw = (model or "").strip()
    if raw in ("", "default", "local"):
        return "base.en"
    lower = raw.lower()
    aliases = {
        "tiny": "tiny.en",
        "tiny.en": "tiny.en",
        "base": "base.en",
        "base.en": "base.en",
        "small": "small.en",
        "small.en": "small.en",
        "distil-small": "distil-small.en",
        "distil-small.en": "distil-small.en",
    }
    return aliases.get(lower, raw)


def _load_whisper_model(model_name: str):
    resolved = _resolve_whisper_model_name(model_name)
    with _WHISPER_LOCK:
        cached = _WHISPER_MODELS.get(resolved)
        if cached is not None:
            return cached
        from faster_whisper import WhisperModel

        threads = min(12, max(2, (os.cpu_count() or 4) // 2))
        # Check local cache first so transcription never stalls on HuggingFace Hub HTTP checks,
        # then fall back to downloading automatically if not yet cached.
        try:
            model = WhisperModel(
                resolved, device="cpu", compute_type="int8", cpu_threads=threads, local_files_only=True
            )
        except Exception:
            model = WhisperModel(
                resolved, device="cpu", compute_type="int8", cpu_threads=threads, local_files_only=False
            )
        _WHISPER_MODELS[resolved] = model
        return model


_SILENCE_HALLUCINATIONS = {
    "thank you", "thank you.", "thank you!", "thanks.", "thanks for watching", "thanks for watching.",
    "you", "you.", "bye", "bye.", "...", "mb", "hmm",
}

_TRANSCRIPT_FIXUPS: tuple[tuple[re.Pattern[str], str], ...] = (
    (re.compile(r"\b(?:the|da)\s+vinci\b", re.IGNORECASE), "DaVinci"),
    (re.compile(r"\bdavinci\b", re.IGNORECASE), "DaVinci"),
    (re.compile(r"\bDaVinci\s+resolved\b", re.IGNORECASE), "DaVinci Resolve"),
    (re.compile(r"\btriple\s+delete\b", re.IGNORECASE), "ripple delete"),
    (re.compile(r"\banti[\s-]+gravity\b", re.IGNORECASE), "Antigravity"),
    (re.compile(r"\bkey[\s-]+frames\b", re.IGNORECASE), "keyframes"),
    (re.compile(r"\bkey[\s-]+frame\b", re.IGNORECASE), "keyframe"),
    (re.compile(r"\bfair[\s-]+light\b", re.IGNORECASE), "Fairlight"),
    (re.compile(r"\bplay[\s-]+head\b", re.IGNORECASE), "playhead"),
    (re.compile(r"\btime[\s-]+line\b", re.IGNORECASE), "timeline"),
    (re.compile(r"\bvs[\s-]+code\b", re.IGNORECASE), "VS Code"),
    (re.compile(r"\btype[\s-]+script\b", re.IGNORECASE), "TypeScript"),
    (re.compile(r"\bup[\s-]+draft\b", re.IGNORECASE), "Updraft"),
    (re.compile(r"\bdev[\s-]+tools\b", re.IGNORECASE), "DevTools"),
    (re.compile(r"\bflex[\s-]+box\b", re.IGNORECASE), "flexbox"),
    (re.compile(r"\bsub[\s-]+netting\b", re.IGNORECASE), "subnetting"),
    (re.compile(r"\bwhite[\s-]+board\b", re.IGNORECASE), "whiteboard"),
    (re.compile(r"\bchalk[\s-]+board\b", re.IGNORECASE), "chalkboard"),
    (re.compile(r"\b(?:c|sea)\s+sharp\b", re.IGNORECASE), "C#"),
    (re.compile(r"\bfree[\s-]+fall\b", re.IGNORECASE), "Freefall"),
    (re.compile(r"\bexcell\b", re.IGNORECASE), "Excel"),
    (re.compile(r"\bex[\s-]+cell\b", re.IGNORECASE), "Excel"),
    (re.compile(r"\bmicrosoft\s+excell?\b", re.IGNORECASE), "Microsoft Excel"),
    (re.compile(r"\bms[\s-]+excell?\b", re.IGNORECASE), "MS Excel"),
    (re.compile(r"\bpower[\s-]+point\b", re.IGNORECASE), "PowerPoint"),
    (re.compile(r"\bpowerpoint\b", re.IGNORECASE), "PowerPoint"),
    (re.compile(r"\bspread[\s-]+sheets\b", re.IGNORECASE), "spreadsheets"),
    (re.compile(r"\bspread[\s-]+sheet\b", re.IGNORECASE), "spreadsheet"),
    (re.compile(r"\bwork[\s-]+books\b", re.IGNORECASE), "workbooks"),
    (re.compile(r"\bwork[\s-]+book\b", re.IGNORECASE), "workbook"),
    (re.compile(r"\bpivot[\s-]+tables\b", re.IGNORECASE), "pivot tables"),
    (re.compile(r"\bpivot[\s-]+table\b", re.IGNORECASE), "pivot table"),
    (re.compile(r"\bv[\s-]+lookup\b", re.IGNORECASE), "VLOOKUP"),
    (re.compile(r"\bx[\s-]+lookup\b", re.IGNORECASE), "XLOOKUP"),
    (re.compile(r"\bacross\s+dissolve\b", re.IGNORECASE), "a cross dissolve"),
    (re.compile(r"\bchat[\s-]+gpt\b", re.IGNORECASE), "ChatGPT"),
    (re.compile(r"\bopen[\s-]+ai\b", re.IGNORECASE), "OpenAI"),
    (re.compile(r"\bpower[\s-]+shell\b", re.IGNORECASE), "PowerShell"),
    (re.compile(r"\bnote[\s-]+pad\b", re.IGNORECASE), "Notepad"),
)

_WAKE_PREFIX_STRIP_RE = re.compile(
    r"^(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+",
    re.IGNORECASE,
)
_DEFAULT_WAKE_RE = re.compile(
    r"""^[\s,.:;!\-\u2013\u2014"'(\[]*(?:(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+)?(?:free[\s-]*fall|up[\s-]*draft)\b[\s,.:;!\-\u2013\u2014]*""",
    re.IGNORECASE,
)


def _compile_wake_regex(wake_word: str) -> re.Pattern[str]:
    raw = (wake_word or "").strip().strip(",.:;!?-\u2013\u2014\"'()[]")
    raw = _WAKE_PREFIX_STRIP_RE.sub("", raw).strip()
    if not raw:
        return _DEFAULT_WAKE_RE
    compact = re.sub(r"[\s-]+", "", raw).lower()
    if compact in ("freefall", "updraft"):
        return _DEFAULT_WAKE_RE
    tokens = [tok for tok in re.split(r"[\s-]+", raw) if tok]
    if not tokens:
        return _DEFAULT_WAKE_RE
    core = r"[\s-]+".join(re.escape(tok) for tok in tokens)
    boundary = r"\b" if re.search(r"\w$", tokens[-1]) else r"(?=$|[\s,.:;!\-\u2013\u2014])"
    return re.compile(
        r"""^[\s,.:;!\-\u2013\u2014"'(\[]*(?:(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+)?(?:"""
        + core
        + r")"
        + boundary
        + r"[\s,.:;!\-\u2013\u2014]*",
        re.IGNORECASE,
    )


def strip_wake_word(text: str, wake_word: str = "freefall") -> tuple[bool, str]:
    """Match and strip a leading wake phrase (e.g. 'Hey Freefall', 'OK Freefall', 'Freefall').

    Returns ``(matched, remainder)`` tolerating case and punctuation. When unmatched,
    returns ``(False, text.strip())``.
    """
    if not text:
        return False, ""
    trimmed = text.strip()
    if not trimmed:
        return False, ""
    pattern = _compile_wake_regex(wake_word)
    m = pattern.match(trimmed)
    if not m:
        return False, trimmed
    remainder = trimmed[m.end() :].strip()
    return True, remainder


def normalize_transcript(text: str) -> str:
    """Conservatively normalize common Whisper phonetic misses on creative/coding/office terms."""
    if not text:
        return ""
    out = text.strip()
    if not out:
        return ""
    for pattern, replacement in _TRANSCRIPT_FIXUPS:
        out = pattern.sub(replacement, out)
    out = re.sub(r"\s{2,}", " ", out).strip()
    return out


_POLYPHASE_KERNEL_CACHE: dict[tuple[int, int, float, int, float], tuple[int, int, dict[int, Any]]] = {}
_LPF_KERNEL_CACHE: dict[tuple[int, int, float, float], tuple[int, Any]] = {}


def _design_polyphase_sinc(
    up: int,
    down: int,
    *,
    cutoff_ratio: float = 0.90,
    half_wings: int = 12,
    beta: float = 6.5,
):
    """Build Kaiser-windowed sinc polyphase FIR kernels for exact rational resampling."""
    key = (up, down, cutoff_ratio, half_wings, beta)
    cached = _POLYPHASE_KERNEL_CACHE.get(key)
    if cached is not None:
        return cached
    import numpy as np

    # Cutoff in cycles per source sample: 0.45 * min(1, dst/src) -> 7.2 kHz for 16 kHz output
    fc_src = 0.5 * cutoff_ratio * min(1.0, up / down)
    scale = max(1.0, down / up)
    half_src = int(math.ceil(half_wings * scale))
    taps = 2 * half_src + 1
    offsets = np.arange(-half_src, half_src + 1, dtype=np.float64)
    i0_beta = float(np.i0(beta))
    kernels: dict[int, Any] = {}
    for rem in range(up):
        frac = rem / up
        d = offsets - frac
        u = d / half_src
        win = np.where(
            np.abs(u) <= 1.0,
            np.i0(beta * np.sqrt(np.maximum(0.0, 1.0 - u * u))) / i0_beta,
            0.0,
        )
        h = 2.0 * fc_src * np.sinc(2.0 * fc_src * d) * win
        h_sum = float(np.sum(h))
        if h_sum != 0.0:
            h /= h_sum
        kernels[rem] = h.astype(np.float32)
    result = (half_src, taps, kernels)
    _POLYPHASE_KERNEL_CACHE[key] = result
    return result


def _design_lowpass_sinc(
    src_rate: int,
    dst_rate: int,
    *,
    cutoff_ratio: float = 0.90,
    beta: float = 6.5,
):
    """Build a cached Kaiser-windowed sinc anti-aliasing FIR kernel for arbitrary rates."""
    key = (src_rate, dst_rate, cutoff_ratio, beta)
    cached = _LPF_KERNEL_CACHE.get(key)
    if cached is not None:
        return cached
    import numpy as np

    fc_src = 0.5 * cutoff_ratio * min(1.0, dst_rate / src_rate)
    half = int(math.ceil(16 * max(1.0, src_rate / dst_rate)))
    n = np.arange(-half, half + 1, dtype=np.float64)
    u = n / half
    win = np.i0(beta * np.sqrt(np.maximum(0.0, 1.0 - u * u))) / float(np.i0(beta))
    h = 2.0 * fc_src * np.sinc(2.0 * fc_src * n) * win
    h_sum = float(np.sum(h))
    if h_sum != 0.0:
        h /= h_sum
    result = (half, h.astype(np.float32))
    _LPF_KERNEL_CACHE[key] = result
    return result


def resample_audio(audio: Any, src_rate: int, dst_rate: int = 16000):
    """Anti-aliased pure-NumPy windowed-sinc low-pass FIR resample.

    Uses a 7.2 kHz (0.90 * Nyquist) Kaiser-windowed sinc filter so high-frequency
    consonants (s, sh, t, f, k, ch) stay crisp while >8 kHz Nyquist energy is
    suppressed by >70 dB instead of aliasing into the speech band.
    """
    import numpy as np

    arr = np.asarray(audio, dtype=np.float32)
    if arr.size == 0 or src_rate <= 0 or dst_rate <= 0 or int(src_rate) == int(dst_rate):
        return arr

    src_i = int(src_rate)
    dst_i = int(dst_rate)
    new_len = max(1, int(round(arr.size * dst_i / src_i)))
    g = math.gcd(dst_i, src_i)
    up = dst_i // g
    down = src_i // g

    if up <= 16:
        half_src, taps, kernels = _design_polyphase_sinc(up, down)
        padded = np.pad(arr, (half_src, half_src + down + 2), mode="edge")
        out = np.empty(new_len, dtype=np.float32)
        for p in range(up):
            m_idx = np.arange(p, new_len, up)
            if m_idx.size == 0:
                continue
            b0 = int((m_idx[0] * down) // up)
            b_end = b0 + m_idx.size * down
            rem = int((p * down) % up)
            k = kernels[rem]
            acc = np.zeros(m_idx.size, dtype=np.float32)
            for j in range(taps):
                acc += k[j] * padded[b0 + j : b_end + j : down]
            out[p::up] = acc
        return out

    # General non-simple ratio (e.g. 44100 -> 16000): Kaiser-sinc LPF + Catmull-Rom cubic
    half, h = _design_lowpass_sinc(src_i, dst_i)
    padded = np.pad(arr, half, mode="edge")
    filtered = np.convolve(padded, h, mode="valid").astype(np.float32, copy=False)
    pos = np.arange(new_len, dtype=np.float64) * (src_i / dst_i)
    idx = np.clip(np.floor(pos).astype(np.int64), 0, max(0, filtered.size - 1))
    t = (pos - idx).astype(np.float32)
    p_arr = np.pad(filtered, (1, 2), mode="edge")
    i = idx + 1
    y0, y1, y2, y3 = p_arr[i - 1], p_arr[i], p_arr[i + 1], p_arr[i + 2]
    t2 = t * t
    t3 = t2 * t
    out = 0.5 * (
        (2.0 * y1)
        + (-y0 + y2) * t
        + (2.0 * y0 - 5.0 * y1 + 4.0 * y2 - y3) * t2
        + (-y0 + 3.0 * y1 - 3.0 * y2 + y3) * t3
    )
    return out.astype(np.float32, copy=False)


class WhisperTranscription:
    """Fast local offline speech-to-text powered by faster-whisper (CTranslate2 INT8).

    Supports `whisper:tiny.en`, `whisper:base.en`, `whisper:small.en`, and
    `whisper:distil-small.en` (checking local cache first, downloading on demand).
    Includes DC-offset removal, anti-aliased Kaiser-windowed sinc resampling,
    smooth peak/RMS adaptive normalization for quiet Bluetooth headsets (e.g.
    AirPods Pro HFP), neural Silero VAD with automatic fallback, beam_size=2
    decoding, domain-aware initial prompting, and conservative transcript normalization.
    """

    VAD_PARAMETERS: dict[str, int] = {"min_silence_duration_ms": 350, "speech_pad_ms": 180}

    def __init__(self, model: str = "base.en", initial_prompt: str | None = None):
        self.model_name = _resolve_whisper_model_name(model)
        self.name = f"whisper:{self.model_name}"
        self._initial_prompt = initial_prompt
        self.last_ms = 0.0

    def _get_initial_prompt(self) -> str | None:
        if self._initial_prompt is not None:
            return self._initial_prompt
        env_prompt = os.environ.get("FREEFALL_WHISPER_PROMPT", "").strip()
        if env_prompt:
            return env_prompt
        # Distil-Whisper checkpoints loop when fed long initial prompts; omit default prompt for distil-*
        if "distil" in self.model_name.lower():
            return None
        return DEFAULT_INITIAL_PROMPT

    def warmup(self) -> None:
        _load_whisper_model(self.model_name)
        try:
            from faster_whisper.vad import get_vad_model

            get_vad_model()
        except Exception:
            pass

    def _transcribe_sync(self, pcm: bytes, rate: int) -> str:
        import numpy as np

        t_pre0 = time.perf_counter()
        if not pcm or len(pcm) < 640:
            self.last_ms = (time.perf_counter() - t_pre0) * 1000.0
            return ""
        if len(pcm) % 2:
            pcm = pcm[:-1]
        audio = np.frombuffer(pcm, dtype=np.int16).astype(np.float32) / 32768.0
        if audio.size == 0:
            self.last_ms = (time.perf_counter() - t_pre0) * 1000.0
            return ""

        # Remove DC offset before resampling and level estimation
        audio = audio - float(np.mean(audio))

        if rate != 16000 and rate > 0:
            audio = resample_audio(audio, rate, 16000)
            audio = audio - float(np.mean(audio))

        # Reject pure silence quickly before running inference
        peak = float(np.max(np.abs(audio)))
        raw_rms = float(np.sqrt(np.mean(audio * audio)))
        if peak < 0.004 or raw_rms < 0.0008:
            self.last_ms = (time.perf_counter() - t_pre0) * 1000.0
            return ""

        # Smooth peak/RMS adaptive normalization (gently boosts quiet AirPods HFP audio without clipping)
        if peak < 0.80:
            rms_gain = 0.11 / max(raw_rms, 1e-5)
            peak_cap = 0.85 / max(peak, 1e-5)
            gain = min(12.0, rms_gain, peak_cap)
            if gain > 1.05:
                audio = audio * gain
                over = np.abs(audio) > 0.90
                if np.any(over):
                    mag = np.abs(audio[over])
                    audio[over] = np.sign(audio[over]) * (0.90 + 0.10 * np.tanh((mag - 0.90) / 0.10))
                audio = np.clip(audio, -1.0, 1.0).astype(np.float32, copy=False)

        # Trim far outer dead-silence (>200 ms away) so Silero VAD + Whisper process only active audio
        active = np.flatnonzero(np.abs(audio) > 0.025)
        if active.size == 0:
            self.last_ms = (time.perf_counter() - t_pre0) * 1000.0
            return ""
        pad = 3200  # 200 ms padding around speech for clean VAD boundaries
        start = max(0, int(active[0]) - pad)
        end = min(audio.size, int(active[-1]) + pad)
        audio = audio[start:end]
        if audio.size < 2400:  # < 150 ms of actual audio
            self.last_ms = (time.perf_counter() - t_pre0) * 1000.0
            return ""
        pre_ms = (time.perf_counter() - t_pre0) * 1000.0

        # Exclude one-time cold model loading from per-utterance transcription latency
        model = _load_whisper_model(self.model_name)

        t_inf0 = time.perf_counter()
        lang = "en" if self.model_name.endswith(".en") else None
        transcribe_kwargs: dict[str, Any] = {
            "language": lang,
            "beam_size": 2,
            "best_of": 1,
            "temperature": 0.0,
            "no_speech_threshold": 0.55,
            "without_timestamps": True,
            "condition_on_previous_text": False,
            "initial_prompt": self._get_initial_prompt(),
        }
        try:
            segments, _info = model.transcribe(
                audio,
                vad_filter=True,
                vad_parameters=dict(self.VAD_PARAMETERS),
                **transcribe_kwargs,
            )
            parts = [seg.text.strip() for seg in segments if seg.text and seg.text.strip()]
        except Exception:
            segments, _info = model.transcribe(
                audio,
                vad_filter=False,
                **transcribe_kwargs,
            )
            parts = [seg.text.strip() for seg in segments if seg.text and seg.text.strip()]
        text = " ".join(parts).strip()
        # Drop common Whisper artifacts on very quiet clicks/breaths
        if raw_rms < 0.004 and text.lower() in _SILENCE_HALLUCINATIONS:
            self.last_ms = pre_ms + (time.perf_counter() - t_inf0) * 1000.0
            return ""
        out = normalize_transcript(text)
        self.last_ms = pre_ms + (time.perf_counter() - t_inf0) * 1000.0
        return out

    async def transcribe(self, pcm: bytes, rate: int) -> str:
        return await asyncio.to_thread(self._transcribe_sync, pcm, rate)


# Public alias for callers importing FasterWhisperSTT directly
FasterWhisperSTT = WhisperTranscription


class WindowsSAPITranscription:
    """Offline speech-to-text via Windows System.Speech.Recognition (no API key)."""

    _PS_SCRIPT = r"""
$WavPath = $env:FREEFALL_STT_WAV
$Culture = $env:FREEFALL_STT_CULTURE
Add-Type -AssemblyName System.Speech
$rec = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
$info = $null
if ($Culture) {
    $info = $rec | Where-Object { $_.Culture.Name -eq $Culture } | Select-Object -First 1
}
if (-not $info) {
    $info = $rec | Where-Object { $_.Culture.Name -eq 'en-US' } | Select-Object -First 1
}
if (-not $info) {
    $info = $rec | Select-Object -First 1
}
if (-not $info) {
    [Console]::Error.WriteLine('No Windows speech recognizer installed.')
    exit 2
}
$engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine($info)
try {
    $engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
    $engine.SetInputToWaveFile($WavPath)
    $parts = New-Object System.Collections.Generic.List[string]
    while ($true) {
        try {
            $res = $engine.Recognize([TimeSpan]::FromSeconds(4))
        } catch [System.InvalidOperationException] {
            break
        }
        if ($null -eq $res) { break }
        if ($res.Text) { $parts.Add($res.Text) }
    }
    [Console]::Out.Write(($parts -join ' ').Trim())
} finally {
    $engine.Dispose()
}
"""

    def __init__(self, culture: str = "en-US"):
        self.culture = "" if culture in ("", "sapi", "default") else culture
        self.name = f"windows:{self.culture or 'sapi'}"
        self.last_ms = 0.0

    def _recognize_sync(self, wav_bytes: bytes) -> str:
        if sys.platform != "win32":
            raise RuntimeError("windows: STT is only available on Windows")
        fd, path = tempfile.mkstemp(prefix="freefall_stt_", suffix=".wav")
        try:
            with os.fdopen(fd, "wb") as fh:
                fh.write(wav_bytes)
            env = dict(os.environ)
            env["FREEFALL_STT_WAV"] = path
            env["FREEFALL_STT_CULTURE"] = self.culture
            r = subprocess.run(
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", self._PS_SCRIPT],
                capture_output=True, text=True, timeout=20,
                stdin=subprocess.DEVNULL, env=env,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
            if r.returncode != 0:
                raise RuntimeError(f"Windows SAPI STT failed: {(r.stderr or '').strip()[:200]}")
            return (r.stdout or "").strip()
        finally:
            try:
                os.unlink(path)
            except OSError:
                pass

    async def transcribe(self, pcm: bytes, rate: int) -> str:
        t0 = time.perf_counter()
        wav = pcm_to_wav(pcm, rate)
        text = await asyncio.to_thread(self._recognize_sync, wav)
        self.last_ms = (time.perf_counter() - t0) * 1000
        return text


class FakeSTT:
    def __init__(self, text: str = ""):
        self.text = text
        self.name = "fake"
        self.calls = 0

    async def transcribe(self, pcm: bytes, rate: int) -> str:
        self.calls += 1
        # Partial transcripts grow with audio length, like a real recognizer.
        words = self.text.split()
        secs = len(pcm) / 2 / rate
        n = max(1, min(len(words), int(secs * 3)))
        return " ".join(words[:n])


def make_stt(spec: str, config: Config) -> STT:
    vendor, model = split_spec(spec)
    if vendor == "fake":
        return FakeSTT(model)
    if vendor in {"openai", "groq", "openai-compatible"}:
        return OpenAITranscription(model, config.api_key(vendor), config.base_url(vendor), vendor)
    if vendor == "gemini":
        return GeminiTranscription(model, config.api_key("gemini"), config.base_url("gemini"))
    if vendor in {"whisper", "faster-whisper"}:
        return WhisperTranscription(model)
    if vendor in {"windows", "win", "sapi"}:
        return WindowsSAPITranscription(model)
    raise ValueError(f"unknown STT {spec!r}")
