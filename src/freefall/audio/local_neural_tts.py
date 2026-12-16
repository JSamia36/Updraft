"""Optional 100% offline local neural TTS backed by Kokoro ONNX (Apache 2.0).

Loads ``kokoro_onnx`` lazily only when BOTH the package is installed AND local
model files exist under ``~/.freefall/models/kokoro/`` (or ``FREEFALL_KOKORO_DIR``).
When unavailable, reports ``available=False`` cleanly and never crashes.
"""
from __future__ import annotations

import asyncio
import importlib
import importlib.util
import io
import os
import re
import shutil
import subprocess
import sys
import threading
import wave
from pathlib import Path
from typing import Any, Callable

DEFAULT_KOKORO_MODELS_DIR = Path.home() / ".freefall" / "models" / "kokoro"
DEFAULT_KOKORO_VOICE = "af_heart"
KOKORO_MODEL_FILENAME = "kokoro-v1.0.int8.onnx"
KOKORO_VOICES_FILENAME = "voices-v1.0.bin"
KOKORO_MODEL_URL = (
    "https://github.com/thewh1teagle/kokoro-onnx/releases/download/"
    "model-files-v1.0/kokoro-v1.0.int8.onnx"
)
KOKORO_VOICES_URL = (
    "https://github.com/thewh1teagle/kokoro-onnx/releases/download/"
    "model-files-v1.0/voices-v1.0.bin"
)

# Map Updraft / Edge Neural voices and aliases to Kokoro voice IDs.
_EDGE_TO_KOKORO_VOICE: dict[str, str] = {
    "en-us-avamultilingualneural": "af_heart",
    "ava": "af_heart",
    "en-us-andrewmultilingualneural": "am_michael",
    "andrew": "am_michael",
    "en-us-arianeural": "af_bella",
    "aria": "af_bella",
    "en-us-brianmultilingualneural": "am_adam",
    "brian": "am_adam",
    "en-us-emmamultilingualneural": "af_sarah",
    "emma": "af_sarah",
}

_KOKORO_VOICE_RE = re.compile(r"^[a-z]{2}_[a-z0-9_]{2,32}$")
_EDGE_RATE_STR_RE = re.compile(r"^([+-]?)(\d{1,3})%$")
_MODEL_CANDIDATES = (
    "kokoro-v1.0.int8.onnx",
    "kokoro-v1.0.onnx",
    "kokoro-v0_19.onnx",
    "kokoro.onnx",
)
_VOICES_CANDIDATES = ("voices-v1.0.bin", "voices.bin", "voices.json")


class LocalNeuralTtsUnavailable(RuntimeError):
    """Raised when Kokoro ONNX or its local model files are unavailable."""


def _default_models_dir() -> Path:
    env_dir = os.environ.get("FREEFALL_KOKORO_DIR", "").strip()
    if env_dir:
        return Path(env_dir).expanduser()
    return DEFAULT_KOKORO_MODELS_DIR


def resolve_kokoro_voice(voice: str | None) -> str:
    """Map an Updraft/Edge voice id, short alias, or Kokoro voice id to Kokoro."""
    if not isinstance(voice, str):
        return DEFAULT_KOKORO_VOICE
    cleaned = voice.strip()
    if not cleaned:
        return DEFAULT_KOKORO_VOICE
    low = cleaned.lower()
    if low in _EDGE_TO_KOKORO_VOICE:
        return _EDGE_TO_KOKORO_VOICE[low]
    if _KOKORO_VOICE_RE.match(low):
        return low
    return DEFAULT_KOKORO_VOICE


def rate_to_kokoro_speed(rate: int | float | str | None) -> float:
    """Map integer rate (-10..+10) or Edge rate string ('-20%'..'+40%') to speed (0.8..1.4)."""
    if rate is None:
        return 1.0
    if isinstance(rate, str):
        s = rate.strip()
        if not s:
            return 1.0
        m = _EDGE_RATE_STR_RE.match(s)
        if m:
            sign = -1 if m.group(1) == "-" else 1
            pct = max(-20, min(40, sign * int(m.group(2))))
            return round(max(0.8, min(1.4, 1.0 + pct / 100.0)), 3)
        try:
            rate = float(s)
        except ValueError:
            return 1.0
    if isinstance(rate, bool) or not isinstance(rate, (int, float)):
        return 1.0
    clamped = max(-10.0, min(10.0, float(rate)))
    pct = clamped * 2.0 if clamped <= 0 else clamped * 4.0
    return round(max(0.8, min(1.4, 1.0 + pct / 100.0)), 3)


def _find_model_files(models_dir: Path) -> tuple[Path | None, Path | None]:
    """Locate (model_onnx_path, voices_path) inside `models_dir`, or (None, None)."""
    if not models_dir.is_dir():
        return None, None
    model_path: Path | None = None
    for name in _MODEL_CANDIDATES:
        cand = models_dir / name
        if cand.is_file() and cand.stat().st_size > 0:
            model_path = cand
            break
    if model_path is None:
        for cand in sorted(models_dir.glob("*.onnx")):
            if cand.is_file() and cand.stat().st_size > 0:
                model_path = cand
                break

    voices_path: Path | None = None
    for name in _VOICES_CANDIDATES:
        cand = models_dir / name
        if cand.is_file() and cand.stat().st_size > 0:
            voices_path = cand
            break
    if voices_path is None:
        for pattern in ("*voices*.bin", "*voices*.json", "*.bin"):
            for cand in sorted(models_dir.glob(pattern)):
                if cand.is_file() and cand.stat().st_size > 0:
                    voices_path = cand
                    break
            if voices_path is not None:
                break
    return model_path, voices_path


def _samples_to_wav_bytes(samples: Any, sample_rate: int) -> bytes:
    """Encode float32 [-1, 1] or int16 mono audio samples into a 16-bit PCM WAV."""
    rate = int(sample_rate) if sample_rate and int(sample_rate) > 0 else 24000
    if isinstance(samples, (bytes, bytearray)):
        pcm = bytes(samples)
    else:
        try:
            import numpy as np

            arr = np.asarray(samples)
            if arr.ndim > 1:
                arr = arr.reshape(-1)
            if np.issubdtype(arr.dtype, np.floating):
                clipped = np.clip(arr, -1.0, 1.0)
                pcm = (clipped * 32767.0).astype("<i2").tobytes()
            else:
                pcm = np.clip(arr, -32768, 32767).astype("<i2").tobytes()
        except Exception:
            import array

            buf = array.array("h")
            for val in samples:
                f = float(val)
                if -1.0 <= f <= 1.0:
                    buf.append(max(-32768, min(32767, int(round(f * 32767.0)))))
                else:
                    buf.append(max(-32768, min(32767, int(round(f)))))
            pcm = buf.tobytes()

    if not pcm:
        raise LocalNeuralTtsUnavailable("Kokoro returned empty audio samples")

    out = io.BytesIO()
    with wave.open(out, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(rate)
        wf.writeframes(pcm)
    return out.getvalue()


def _package_installed() -> bool:
    try:
        return importlib.util.find_spec("kokoro_onnx") is not None
    except Exception:
        return False


class LocalNeuralTts:
    """Lazy offline Kokoro ONNX neural TTS synthesizer."""

    def __init__(self, models_dir: Path | str | None = None):
        self._explicit_dir = Path(models_dir).expanduser() if models_dir is not None else None
        self._engine: Any = None
        self._lock = threading.Lock()

    @property
    def models_dir(self) -> Path:
        return self._explicit_dir if self._explicit_dir is not None else _default_models_dir()

    def model_files(self) -> tuple[Path | None, Path | None]:
        return _find_model_files(self.models_dir)

    def status(self) -> dict[str, Any]:
        pkg = _package_installed()
        model_path, voices_path = self.model_files()
        models_ok = model_path is not None and voices_path is not None
        ready = bool(pkg and models_ok)
        return {
            "available": ready,
            "installed": ready,
            "package_installed": pkg,
            "models_present": models_ok,
            "models_dir": str(self.models_dir),
            "model_dir": str(self.models_dir),
            "model_file": str(model_path) if model_path is not None else "",
        }

    def is_available(self) -> bool:
        return bool(self.status()["available"])

    @property
    def available(self) -> bool:
        return self.is_available()

    def _load_engine(self) -> Any:
        if self._engine is not None:
            return self._engine
        with self._lock:
            if self._engine is not None:
                return self._engine
            try:
                from kokoro_onnx import Kokoro
            except Exception as exc:
                raise LocalNeuralTtsUnavailable(
                    "kokoro-onnx is not installed; install kokoro-onnx and place models in ~/.freefall/models/kokoro/"
                ) from exc
            model_path, voices_path = self.model_files()
            if model_path is None or voices_path is None:
                raise LocalNeuralTtsUnavailable(
                    f"Kokoro model files not found in {self.models_dir}"
                )
            try:
                self._engine = Kokoro(str(model_path), str(voices_path))
            except Exception as exc:
                raise LocalNeuralTtsUnavailable(
                    f"Failed to initialize Kokoro ONNX ({type(exc).__name__}): {str(exc)[:180]}"
                ) from exc
            return self._engine

    def _synthesize_sync(self, text: str, voice: str | None, rate: int | float | str | None) -> tuple[bytes, str]:
        engine = self._load_engine()
        kokoro_voice = resolve_kokoro_voice(voice)
        speed = rate_to_kokoro_speed(rate)
        try:
            samples, sample_rate = engine.create(text, voice=kokoro_voice, speed=speed, lang="en-us")
        except TypeError:
            samples, sample_rate = engine.create(text, voice=kokoro_voice, speed=speed)
        except Exception as exc:
            raise LocalNeuralTtsUnavailable(
                f"Kokoro synthesis failed ({type(exc).__name__}): {str(exc)[:180]}"
            ) from exc
        wav = _samples_to_wav_bytes(samples, sample_rate)
        return wav, "audio/wav"

    async def synthesize(
        self,
        text: str,
        *,
        voice: str | None = None,
        rate: int | float | str | None = 0,
    ) -> tuple[bytes, str]:
        """Synthesize `text` offline via Kokoro ONNX, returning (wav_bytes, 'audio/wav')."""
        if not isinstance(text, str) or not text.strip():
            raise ValueError("text must be a non-empty string")
        return await asyncio.to_thread(self._synthesize_sync, text.strip(), voice, rate)


default_local_tts = LocalNeuralTts()


def is_available() -> bool:
    """True when kokoro_onnx is installed and ~/.freefall/models/kokoro/ has model files."""
    return default_local_tts.is_available()


def status() -> dict[str, Any]:
    """Structured availability details for diagnostics and GET /v1/tts/voices."""
    return default_local_tts.status()


def kokoro_status(models_dir: Path | str | None = None) -> dict[str, Any]:
    """Return compact Kokoro installation status for CLI `--check` and UI dialogs."""
    target_dir = Path(models_dir).expanduser() if models_dir is not None else _default_models_dir()
    pkg = _package_installed()
    model_path, voices_path = _find_model_files(target_dir)
    models_ok = model_path is not None and voices_path is not None
    return {
        "installed": bool(pkg and models_ok),
        "package_installed": pkg,
        "models_present": models_ok,
        "model_dir": str(target_dir),
        "model_file": str(model_path) if model_path is not None else "",
    }


def _emit_progress(progress_cb: Callable[[str], None] | None, msg: str) -> None:
    if progress_cb is not None:
        try:
            progress_cb(msg)
        except Exception:
            pass


def _install_kokoro_package(progress_cb: Callable[[str], None] | None = None) -> None:
    """Install the `kokoro-onnx` Python package using `uv` (preferred) or `pip`."""
    commands: list[tuple[str, list[str]]] = []
    uv = shutil.which("uv")
    if uv:
        commands.append(("uv", [uv, "pip", "install", "--python", sys.executable, "kokoro-onnx"]))
    commands.append(("pip", [sys.executable, "-m", "pip", "install", "kokoro-onnx"]))

    last_err = ""
    for tool_name, argv in commands:
        _emit_progress(progress_cb, f"Installing kokoro-onnx package via {tool_name}...")
        try:
            proc = subprocess.run(argv, capture_output=True, text=True, timeout=300)
        except Exception as exc:
            last_err = f"{tool_name} failed to launch ({type(exc).__name__}: {exc})"
            continue
        if proc.returncode == 0:
            importlib.invalidate_caches()
            _emit_progress(progress_cb, f"Installed kokoro-onnx via {tool_name}.")
            return
        err_tail = (proc.stderr or proc.stdout or "").strip().splitlines()
        snippet = err_tail[-1][:200] if err_tail else f"exit code {proc.returncode}"
        last_err = f"{tool_name} install failed: {snippet}"

    raise RuntimeError(last_err or "Failed to install kokoro-onnx via uv or pip")


def _download_file_atomic(
    url: str,
    dest: Path,
    label: str,
    progress_cb: Callable[[str], None] | None = None,
) -> Path:
    """Download `url` to `dest` atomically via `.tmp` -> rename with progress reporting."""
    import httpx

    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = dest.parent / f"{dest.name}.tmp"
    _emit_progress(progress_cb, f"Downloading {label}...")

    written = 0
    last_pct = -1
    last_mb_reported = 0
    try:
        timeout = httpx.Timeout(30.0, read=120.0)
        with httpx.Client(follow_redirects=True, timeout=timeout) as client:
            with client.stream("GET", url) as resp:
                resp.raise_for_status()
                total_hdr = resp.headers.get("content-length")
                total_bytes = int(total_hdr) if total_hdr and total_hdr.isdigit() else 0
                with tmp_path.open("wb") as fh:
                    for chunk in resp.iter_bytes(chunk_size=256 * 1024):
                        if not chunk:
                            continue
                        fh.write(chunk)
                        written += len(chunk)
                        if total_bytes > 0:
                            pct = min(100, int((written * 100) / total_bytes))
                            if pct >= last_pct + 10 or (pct == 100 and last_pct < 100):
                                last_pct = pct
                                _emit_progress(
                                    progress_cb,
                                    f"Downloading {label}: {pct}% ({written / (1024 * 1024):.1f} / {total_bytes / (1024 * 1024):.1f} MB)",
                                )
                        else:
                            mb = written // (5 * 1024 * 1024)
                            if mb > last_mb_reported:
                                last_mb_reported = mb
                                _emit_progress(
                                    progress_cb,
                                    f"Downloading {label}: {written / (1024 * 1024):.1f} MB",
                                )
        if written <= 0:
            raise RuntimeError(f"Downloaded empty file for {label}")
        os.replace(tmp_path, dest)
        _emit_progress(progress_cb, f"Saved {label} ({written / (1024 * 1024):.1f} MB).")
        return dest
    except Exception:
        try:
            if tmp_path.exists():
                tmp_path.unlink()
        except OSError:
            pass
        raise


def install_kokoro(
    progress_cb: Callable[[str], None] | None = None,
    *,
    models_dir: Path | str | None = None,
    force: bool = False,
) -> dict[str, Any]:
    """Install `kokoro-onnx` and download int8 ONNX model + voices atomically.

    Downloads `kokoro-v1.0.int8.onnx` (~88 MB) and `voices-v1.0.bin` from the
    official `thewh1teagle/kokoro-onnx` v1.0 GitHub release into
    `~/.freefall/models/kokoro/` (or `models_dir`).
    """
    target_dir = Path(models_dir).expanduser() if models_dir is not None else _default_models_dir()

    if not _package_installed():
        _install_kokoro_package(progress_cb=progress_cb)
    else:
        _emit_progress(progress_cb, "kokoro-onnx package already installed.")

    target_dir.mkdir(parents=True, exist_ok=True)
    artifacts = (
        (KOKORO_MODEL_URL, target_dir / KOKORO_MODEL_FILENAME, KOKORO_MODEL_FILENAME),
        (KOKORO_VOICES_URL, target_dir / KOKORO_VOICES_FILENAME, KOKORO_VOICES_FILENAME),
    )
    for url, dest, label in artifacts:
        if not force and dest.is_file() and dest.stat().st_size > 0:
            _emit_progress(progress_cb, f"Already present: {label}")
            continue
        _download_file_atomic(url, dest, label, progress_cb=progress_cb)

    # Clear any cached engine so freshly installed models are picked up immediately.
    default_local_tts._engine = None

    st = kokoro_status(models_dir=target_dir)
    if st["installed"]:
        _emit_progress(progress_cb, f"Kokoro offline neural voice ready ({Path(st['model_file']).name}).")
    return {"ok": bool(st["installed"]), **st}
