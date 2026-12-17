"""Optional local DaVinci Resolve scripting bridge.

Probes `%PROGRAMDATA%\\Blackmagic Design\\DaVinci Resolve\\Support\\Developer\\Scripting\\Modules`
(and `RESOLVE_SCRIPT_API`) lazily and degrades gracefully whenever Resolve is not
installed, not running, or external scripting is disabled.
"""
from __future__ import annotations

import importlib
import os
import re
import sys
from pathlib import Path
from typing import Any

FALLBACK_NOTE = "DaVinci Resolve scripting unavailable; use Freefall Drive mode + shortcuts"
VALID_PAGES = frozenset({"media", "cut", "edit", "fusion", "color", "fairlight", "deliver"})
VALID_MARKER_COLORS = {
    "blue": "Blue",
    "cyan": "Cyan",
    "green": "Green",
    "yellow": "Yellow",
    "red": "Red",
    "pink": "Pink",
    "purple": "Purple",
    "fuchsia": "Fuchsia",
    "rose": "Rose",
    "lavender": "Lavender",
    "sky": "Sky",
    "mint": "Mint",
    "lemon": "Lemon",
    "sand": "Sand",
    "cocoa": "Cocoa",
    "cream": "Cream",
}
_TC_RE = re.compile(r"^(\d+):(\d{2}):(\d{2})[:;](\d{2})$")


def _module_search_paths() -> list[Path]:
    paths: list[Path] = []
    env_api = os.environ.get("RESOLVE_SCRIPT_API", "").strip()
    if env_api:
        base = Path(env_api)
        paths.append(base / "Modules")
        paths.append(base)
    if sys.platform == "win32":
        program_data = os.environ.get("PROGRAMDATA") or r"C:\ProgramData"
        paths.append(
            Path(program_data)
            / "Blackmagic Design"
            / "DaVinci Resolve"
            / "Support"
            / "Developer"
            / "Scripting"
            / "Modules"
        )
    elif sys.platform == "darwin":
        paths.append(
            Path(
                "/Library/Application Support/Blackmagic Design/DaVinci Resolve/Developer/Scripting/Modules"
            )
        )
    else:
        paths.append(Path("/opt/resolve/Developer/Scripting/Modules"))
    return paths


def _ensure_script_lib_env() -> None:
    if sys.platform != "win32" or os.environ.get("RESOLVE_SCRIPT_LIB"):
        return
    program_files = os.environ.get("PROGRAMFILES") or r"C:\Program Files"
    dll = Path(program_files) / "Blackmagic Design" / "DaVinci Resolve" / "fusionscript.dll"
    if dll.is_file():
        os.environ.setdefault("RESOLVE_SCRIPT_LIB", str(dll))


def _load_resolve_module() -> tuple[Any | None, str]:
    _ensure_script_lib_env()
    for p in _module_search_paths():
        try:
            if p.is_dir():
                s = str(p)
                if s not in sys.path:
                    sys.path.append(s)
        except OSError:
            continue
    try:
        mod = importlib.import_module("DaVinciResolveScript")
    except Exception as exc:
        return None, f"DaVinciResolveScript module unavailable ({type(exc).__name__}: {exc})"
    return mod, ""


def _connect() -> tuple[Any | None, str]:
    mod, err = _load_resolve_module()
    if mod is None:
        return None, err
    scriptapp = getattr(mod, "scriptapp", None)
    if not callable(scriptapp):
        return None, "DaVinciResolveScript.scriptapp not found"
    try:
        resolve = scriptapp("Resolve")
    except Exception as exc:
        return None, f"Resolve scripting connection failed ({type(exc).__name__}: {exc})"
    if resolve is None:
        return None, "DaVinci Resolve is not running or external scripting is disabled"
    return resolve, "connected"


def _safe_call(obj: Any, method: str, *args: Any) -> Any:
    if obj is None:
        return None
    fn = getattr(obj, method, None)
    if not callable(fn):
        return None
    try:
        return fn(*args)
    except Exception:
        return None


def _unavailable(reason: str) -> dict[str, Any]:
    return {
        "available": False,
        "reason": reason,
        "note": FALLBACK_NOTE,
        "page": None,
        "project": None,
        "timeline": None,
        "timecode": None,
        "video_tracks": None,
        "audio_tracks": None,
    }


def _timecode_to_frames(tc: str | None, fps: float) -> int | None:
    if not isinstance(tc, str) or fps <= 0:
        return None
    m = _TC_RE.match(tc.strip())
    if not m:
        return None
    h, mn, sec, fr = (int(g) for g in m.groups())
    rate = round(fps)
    if rate <= 0:
        return None
    return ((h * 3600) + (mn * 60) + sec) * rate + fr


def _current_timeline_frame_offset(timeline: Any) -> int:
    tc = _safe_call(timeline, "GetCurrentTimecode")
    start_frame = _safe_call(timeline, "GetStartFrame")
    fps_raw = _safe_call(timeline, "GetSetting", "timelineFrameRate")
    try:
        fps = float(fps_raw) if fps_raw is not None else 24.0
    except (TypeError, ValueError):
        fps = 24.0
    cur_frames = _timecode_to_frames(tc, fps)
    if cur_frames is None:
        return 0
    if isinstance(start_frame, int):
        return max(0, cur_frames - start_frame)
    return max(0, cur_frames)


def davinci_status() -> dict[str, Any]:
    """Return current DaVinci Resolve status, or graceful unavailable payload."""
    resolve, reason = _connect()
    if resolve is None:
        return _unavailable(reason)

    page = _safe_call(resolve, "GetCurrentPage")
    pm = _safe_call(resolve, "GetProjectManager")
    proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
    project_name = _safe_call(proj, "GetName") if proj is not None else None
    tl = _safe_call(proj, "GetCurrentTimeline") if proj is not None else None
    timeline_name = _safe_call(tl, "GetName") if tl is not None else None
    timecode = _safe_call(tl, "GetCurrentTimecode") if tl is not None else None
    video_tracks = _safe_call(tl, "GetTrackCount", "video") if tl is not None else None
    audio_tracks = _safe_call(tl, "GetTrackCount", "audio") if tl is not None else None

    return {
        "available": True,
        "reason": reason,
        "page": page,
        "project": project_name,
        "timeline": timeline_name,
        "timecode": timecode,
        "video_tracks": video_tracks,
        "audio_tracks": audio_tracks,
    }


def _parse_fps(raw: Any) -> float | None:
    if raw is None:
        return None
    try:
        val = float(raw)
        return val if val > 0 else None
    except (TypeError, ValueError):
        return None


def _resolve_resolution(tl: Any, proj: Any) -> str | None:
    w = _safe_call(tl, "GetSetting", "timelineResolutionWidth") if tl is not None else None
    h = _safe_call(tl, "GetSetting", "timelineResolutionHeight") if tl is not None else None
    if not w and proj is not None:
        w = _safe_call(proj, "GetSetting", "timelineResolutionWidth")
    if not h and proj is not None:
        h = _safe_call(proj, "GetSetting", "timelineResolutionHeight")
    if w and h:
        try:
            wi, hi = int(float(w)), int(float(h))
            if wi > 0 and hi > 0:
                return f"{wi}x{hi}"
        except (TypeError, ValueError):
            return f"{w}x{h}"
    return None


def get_project_summary() -> dict[str, Any]:
    """Return rich DaVinci Resolve project/timeline summary, or graceful unavailable payload.

    Includes: available, reason, page, project, timeline, fps, resolution,
    video_tracks, audio_tracks, track_count, and timecode.
    """
    resolve, reason = _connect()
    if resolve is None:
        return {
            "available": False,
            "reason": reason,
            "note": FALLBACK_NOTE,
            "page": None,
            "project": None,
            "timeline": None,
            "fps": None,
            "resolution": None,
            "video_tracks": None,
            "audio_tracks": None,
            "track_count": None,
            "timecode": None,
        }

    page = _safe_call(resolve, "GetCurrentPage")
    pm = _safe_call(resolve, "GetProjectManager")
    proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
    project_name = _safe_call(proj, "GetName") if proj is not None else None
    tl = _safe_call(proj, "GetCurrentTimeline") if proj is not None else None
    timeline_name = _safe_call(tl, "GetName") if tl is not None else None
    timecode = _safe_call(tl, "GetCurrentTimecode") if tl is not None else None
    video_tracks = _safe_call(tl, "GetTrackCount", "video") if tl is not None else None
    audio_tracks = _safe_call(tl, "GetTrackCount", "audio") if tl is not None else None
    fps_raw = _safe_call(tl, "GetSetting", "timelineFrameRate") if tl is not None else None
    if fps_raw is None and proj is not None:
        fps_raw = _safe_call(proj, "GetSetting", "timelineFrameRate")
    fps = _parse_fps(fps_raw)
    resolution = _resolve_resolution(tl, proj)
    track_count: int | None = None
    if isinstance(video_tracks, int) or isinstance(audio_tracks, int):
        track_count = int(video_tracks or 0) + int(audio_tracks or 0)

    return {
        "available": True,
        "reason": reason,
        "page": page,
        "project": project_name,
        "timeline": timeline_name,
        "fps": fps,
        "resolution": resolution,
        "video_tracks": video_tracks,
        "audio_tracks": audio_tracks,
        "track_count": track_count,
        "timecode": timecode,
    }


def add_marker(
    color: str = "Blue",
    name: str = "Marker",
    note: str = "",
    *,
    frame: int | None = None,
    duration: int = 1,
) -> dict[str, Any]:
    """Add a timeline marker at the current playhead (or `frame`) via Resolve Scripting API."""
    kwargs: dict[str, Any] = {
        "color": color,
        "name": name,
        "note": note,
        "duration": duration,
    }
    if frame is not None:
        kwargs["frame"] = frame
    return davinci_action("add_marker", **kwargs)


def list_davinci_workflows() -> list[dict[str, Any]]:
    """Return the curated catalog of multi-step DaVinci Resolve editing workflows."""
    from ..brain.workflow_presets import WORKFLOW_PRESETS

    out: list[dict[str, Any]] = []
    for preset in WORKFLOW_PRESETS:
        if any(a in ("davinci", "resolve") for a in preset.apps):
            out.append(
                {
                    "id": preset.id,
                    "trigger": preset.trigger,
                    "title": preset.title,
                    "apps": list(preset.apps),
                    "hint": preset.hint,
                }
            )
    return out


def list_davinci_shortcuts() -> dict[str, str]:
    """Return a clean voice-phrase -> key-chord lookup map for DaVinci Resolve."""
    from .. import instant

    mod = "ctrl" if sys.platform == "win32" else "cmd"
    shortcuts: dict[str, str] = {}
    for page_name, keys in instant._DAVINCI_PAGE_KEYS.items():
        shortcuts[f"{page_name} page"] = "+".join(keys)
    for phrase, keys in instant._DAVINCI_COMMANDS.items():
        mapped = [
            mod if k == "MOD" else ("alt" if k == "option" else k)
            for k in keys
        ]
        shortcuts[phrase] = "+".join(mapped)
    shortcuts["save project"] = f"{mod}+s"
    return shortcuts


def davinci_context_hint(*, include_live_status: bool = True) -> str:
    """Return a compact planner context hint combining live Resolve status (if connected) and workflows."""
    parts: list[str] = []
    if include_live_status:
        summary = get_project_summary()
        if summary.get("available"):
            meta: list[str] = []
            if summary.get("project"):
                meta.append(f"project={summary['project']!r}")
            if summary.get("timeline"):
                meta.append(f"timeline={summary['timeline']!r}")
            if summary.get("page"):
                meta.append(f"page={summary['page']}")
            if summary.get("resolution"):
                meta.append(str(summary["resolution"]))
            if summary.get("fps"):
                meta.append(f"{summary['fps']:g}fps")
            if summary.get("track_count") is not None:
                meta.append(f"tracks={summary['track_count']} (V{summary.get('video_tracks') or 0}/A{summary.get('audio_tracks') or 0})")
            if summary.get("timecode"):
                meta.append(f"tc={summary['timecode']}")
            if meta:
                parts.append("DaVinci Resolve Live API: " + ", ".join(meta) + ".")
    triggers = [wf["trigger"] for wf in list_davinci_workflows()]
    if triggers:
        parts.append("DaVinci workflows available: " + ", ".join(triggers) + ".")
    return " ".join(parts)


def davinci_action(action: str, **kwargs: Any) -> dict[str, Any]:
    """Execute a safe DaVinci Resolve scripting action with graceful degradation.

    Supported actions:
      - `status`
      - `project_summary` (alias `summary`)
      - `open_page` (`page` in media/cut/edit/fusion/color/fairlight/deliver)
      - `add_marker` (`name`, `note`, `color`, optional `frame`, `duration`)
      - `list_timelines`
      - `create_timeline` (`name`)
    """
    act = (action or "").strip().lower()
    if act == "status":
        return davinci_status()
    if act in {"project_summary", "summary"}:
        return get_project_summary()
    if act in {"generate_captions", "auto_captions", "captions", "subtitles"}:
        return generate_subtitles_srt(
            media_path=kwargs.get("media_path"),
            language=str(kwargs.get("language") or "en"),
            model=str(kwargs.get("model") or "base.en"),
            import_to_resolve=bool(kwargs.get("import_to_resolve", True)),
            out_path=kwargs.get("out_path"),
        )
    if act in {"detect_silences", "silences", "jumpcut_markers"}:
        return mark_silences_in_resolve(
            media_path=kwargs.get("media_path"),
            threshold_db=float(kwargs.get("threshold_db", -35.0)),
            min_silence_s=float(kwargs.get("min_silence_s", 0.75)),
            color=str(kwargs.get("color") or "Red"),
            add_markers=bool(kwargs.get("add_markers", True)),
        )
    if act in {"punch_in", "zoom_clip"}:
        return punch_in_clip(zoom_percent=float(kwargs.get("zoom_percent", 15.0)))
    if act not in {"open_page", "add_marker", "list_timelines", "create_timeline"}:
        return {
            "available": False,
            "ok": False,
            "reason": f"unknown action {action!r}",
            "note": FALLBACK_NOTE,
        }

    resolve, reason = _connect()
    if resolve is None:
        return {
            "available": False,
            "ok": False,
            "action": act,
            "reason": reason,
            "note": FALLBACK_NOTE,
        }

    if act == "open_page":
        raw_page = str(kwargs.get("page") or kwargs.get("name") or "").strip().lower()
        if raw_page not in VALID_PAGES:
            return {
                "available": True,
                "ok": False,
                "action": act,
                "error": f"invalid page {raw_page!r}; expected one of {sorted(VALID_PAGES)}",
            }
        ok = bool(_safe_call(resolve, "OpenPage", raw_page))
        return {"available": True, "ok": ok, "action": act, "page": raw_page}

    pm = _safe_call(resolve, "GetProjectManager")
    proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
    if proj is None:
        return {
            "available": True,
            "ok": False,
            "action": act,
            "error": "no active DaVinci Resolve project",
        }

    if act == "list_timelines":
        count = _safe_call(proj, "GetTimelineCount") or 0
        timelines: list[str] = []
        for idx in range(1, int(count) + 1):
            tl = _safe_call(proj, "GetTimelineByIndex", idx)
            tname = _safe_call(tl, "GetName") if tl is not None else None
            if isinstance(tname, str) and tname:
                timelines.append(tname)
        cur_tl = _safe_call(proj, "GetCurrentTimeline")
        return {
            "available": True,
            "ok": True,
            "action": act,
            "project": _safe_call(proj, "GetName"),
            "current": _safe_call(cur_tl, "GetName") if cur_tl is not None else None,
            "timelines": timelines,
        }

    if act == "create_timeline":
        name = str(kwargs.get("name") or "").strip()
        if not name:
            return {
                "available": True,
                "ok": False,
                "action": act,
                "error": "timeline name is required",
            }
        media_pool = _safe_call(proj, "GetMediaPool")
        tl = _safe_call(media_pool, "CreateEmptyTimeline", name) if media_pool is not None else None
        return {
            "available": True,
            "ok": tl is not None,
            "action": act,
            "name": name,
        }

    # add_marker
    tl = _safe_call(proj, "GetCurrentTimeline")
    if tl is None:
        return {
            "available": True,
            "ok": False,
            "action": act,
            "error": "no active timeline",
        }
    raw_color = str(kwargs.get("color") or "Blue").strip().lower()
    color = VALID_MARKER_COLORS.get(raw_color, "Blue")
    name = str(kwargs.get("name") or "Marker").strip() or "Marker"
    note = str(kwargs.get("note") or "")
    duration_raw = kwargs.get("duration", 1)
    try:
        duration = max(1, int(duration_raw))
    except (TypeError, ValueError):
        duration = 1
    if kwargs.get("frame") is not None:
        try:
            frame_id = max(0, int(kwargs["frame"]))
        except (TypeError, ValueError):
            frame_id = _current_timeline_frame_offset(tl)
    else:
        frame_id = _current_timeline_frame_offset(tl)
    ok = bool(_safe_call(tl, "AddMarker", frame_id, color, name, note, duration))
    return {
        "available": True,
        "ok": ok,
        "action": act,
        "frame": frame_id,
        "color": color,
        "name": name,
        "note": note,
        "summary": f"Added {color} marker '{name}' at frame {frame_id}." if ok else "Could not add marker.",
    }


# ------------------------------------------------------------------ Local Auto-Captions, Silence Detection & Punch-In
def _format_srt_timestamp(seconds: float) -> str:
    ms_total = max(0, int(round(float(seconds) * 1000.0)))
    hours, rem = divmod(ms_total, 3600_000)
    minutes, rem = divmod(rem, 60_000)
    secs, ms = divmod(rem, 1000)
    return f"{hours:02d}:{minutes:02d}:{secs:02d},{ms:03d}"


def format_srt(segments: list[tuple[float, float, str]]) -> str:
    """Format `(start_s, end_s, text)` tuples into a standard UTF-8 SubRip (.srt) string."""
    blocks: list[str] = []
    idx = 0
    for start, end, text in segments:
        cleaned = re.sub(r"\s+", " ", (text or "").strip())
        if not cleaned:
            continue
        idx += 1
        s0 = max(0.0, float(start))
        s1 = max(s0 + 0.05, float(end))
        blocks.append(f"{idx}\n{_format_srt_timestamp(s0)} --> {_format_srt_timestamp(s1)}\n{cleaned}\n")
    return "\n".join(blocks)


def _active_clip_media_info(resolve: Any) -> tuple[str | None, float, int]:
    """Return `(file_path, fps, start_frame)` for the active clip in Resolve, or `(None, 24.0, 0)`."""
    pm = _safe_call(resolve, "GetProjectManager")
    proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
    tl = _safe_call(proj, "GetCurrentTimeline") if proj is not None else None
    if tl is None:
        return None, 24.0, 0
    fps = _parse_fps(_safe_call(tl, "GetSetting", "timelineFrameRate")) or 24.0
    item = _safe_call(tl, "GetCurrentVideoItem")
    if item is None:
        items = _safe_call(tl, "GetItemListInTrack", "video", 1) or _safe_call(tl, "GetItemListInTrack", "audio", 1)
        if isinstance(items, (list, tuple)) and items:
            item = items[0]
    if item is None:
        return None, fps, 0
    mp_item = _safe_call(item, "GetMediaPoolItem")
    fp = _safe_call(mp_item, "GetClipProperty", "File Path") if mp_item is not None else None
    start_f = _safe_call(item, "GetStart")
    return (str(fp).strip() if isinstance(fp, str) and fp.strip() else None), fps, int(start_f or 0)


def _default_export_dir() -> Path:
    base = Path.home() / ".freefall" / "exports"
    base.mkdir(parents=True, exist_ok=True)
    return base


def generate_subtitles_srt(
    media_path: str | None = None,
    *,
    language: str = "en",
    model: str = "base.en",
    import_to_resolve: bool = True,
    out_path: str | None = None,
    transcriber: Any | None = None,
) -> dict[str, Any]:
    """Generate a local SubRip (.srt) caption track via faster-whisper and optionally import into Resolve."""
    resolve = None
    if not media_path:
        resolve, reason = _connect()
        if resolve is None:
            return {
                "ok": False,
                "available": False,
                "error": f"No media_path provided and {reason}",
                "note": FALLBACK_NOTE,
            }
        media_path, _, _ = _active_clip_media_info(resolve)
        if not media_path:
            return {
                "ok": False,
                "available": True,
                "error": "Could not find a media clip on the active DaVinci Resolve timeline",
            }

    src = Path(media_path)
    if not src.is_file():
        return {"ok": False, "error": f"Media file not found: {src}"}

    try:
        if transcriber is not None:
            raw_segments = list(transcriber(str(src), language))
        else:
            from faster_whisper import WhisperModel  # type: ignore

            wm = WhisperModel(model, device="cpu", compute_type="int8")
            seg_iter, _ = wm.transcribe(str(src), language=language or None, vad_filter=True)
            raw_segments = [
                (float(s.start), float(s.end), str(s.text or "").strip())
                for s in seg_iter
            ]
    except Exception as exc:
        return {"ok": False, "error": f"Local Whisper captioning failed ({type(exc).__name__}: {exc})"}

    srt_text = format_srt(raw_segments)
    if not srt_text.strip():
        return {"ok": False, "error": "No speech segments detected for captions"}

    if out_path:
        dest = Path(out_path)
        dest.parent.mkdir(parents=True, exist_ok=True)
    else:
        candidate = src.with_suffix(".srt")
        try:
            candidate.parent.mkdir(parents=True, exist_ok=True)
            dest = candidate
        except OSError:
            dest = _default_export_dir() / (src.stem + ".srt")
    dest.write_text(srt_text, encoding="utf-8")

    imported = False
    if import_to_resolve:
        if resolve is None:
            resolve, _ = _connect()
        if resolve is not None:
            ms = _safe_call(resolve, "GetMediaStorage")
            if ms is not None:
                res = _safe_call(ms, "AddItemListToMediaPool", [str(dest)])
                imported = bool(res)

    cue_count = sum(1 for _, _, txt in raw_segments if (txt or "").strip())
    summary = (
        f"Generated {cue_count} caption cue(s) in {dest.name}"
        + (" and imported into DaVinci Media Pool." if imported else f" (saved to {dest}).")
    )
    return {
        "ok": True,
        "srt_path": str(dest),
        "cues": cue_count,
        "imported_to_resolve": imported,
        "summary": summary,
    }


def _decode_mono_audio(media_path: str, target_sr: int = 16000) -> tuple[Any, int]:
    """Decode mono float32 samples `[-1, 1]` from WAV (stdlib) or any audio/video container (PyAV)."""
    import numpy as np

    src = Path(media_path)
    if src.suffix.lower() == ".wav":
        import wave

        with wave.open(str(src), "rb") as wf:
            sr = wf.getframerate()
            n_ch = wf.getnchannels()
            sw = wf.getsampwidth()
            raw = wf.readframes(wf.getnframes())
        if sw == 2:
            arr = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
        elif sw == 1:
            arr = (np.frombuffer(raw, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
        else:
            arr = np.frombuffer(raw, dtype=np.int32).astype(np.float32) / 2147483648.0
        if n_ch > 1:
            arr = arr.reshape(-1, n_ch).mean(axis=1)
        return arr, sr

    import av  # type: ignore

    chunks: list[Any] = []
    resampler = av.AudioResampler(format="flt", layout="mono", rate=target_sr)
    with av.open(str(src)) as container:
        audio_stream = next((s for s in container.streams if s.type == "audio"), None)
        if audio_stream is None:
            raise ValueError("Media file contains no audio track")
        for frame in container.decode(audio_stream):
            for out_frame in resampler.resample(frame):
                arr = out_frame.to_ndarray()
                chunks.append(arr.reshape(-1).astype(np.float32))
    if not chunks:
        return np.zeros(0, dtype=np.float32), target_sr
    return np.concatenate(chunks), target_sr


def detect_audio_silences(
    media_path: str,
    *,
    threshold_db: float = -35.0,
    min_silence_s: float = 0.75,
    window_ms: int = 50,
) -> dict[str, Any]:
    """Detect contiguous silent/dead-air spans locally using RMS dBFS windows."""
    import numpy as np

    src = Path(media_path)
    if not src.is_file():
        return {"ok": False, "error": f"Media file not found: {src}"}
    try:
        samples, sr = _decode_mono_audio(str(src))
    except Exception as exc:
        return {"ok": False, "error": f"Audio decode failed ({type(exc).__name__}: {exc})"}

    if len(samples) == 0 or sr <= 0:
        return {"ok": True, "silences": [], "total_silence_s": 0.0, "duration_s": 0.0}

    win = max(1, int(sr * max(10, window_ms) / 1000.0))
    n_wins = len(samples) // win
    if n_wins <= 0:
        return {"ok": True, "silences": [], "total_silence_s": 0.0, "duration_s": round(len(samples) / sr, 3)}

    trimmed = samples[: n_wins * win].reshape(n_wins, win)
    rms = np.sqrt(np.mean(trimmed * trimmed, axis=1) + 1e-12)
    db = 20.0 * np.log10(rms)
    silent_mask = db < float(threshold_db)

    silences: list[dict[str, float]] = []
    win_s = win / float(sr)
    start_idx: int | None = None
    for idx, is_sil in enumerate(silent_mask):
        if is_sil and start_idx is None:
            start_idx = idx
        elif not is_sil and start_idx is not None:
            dur = (idx - start_idx) * win_s
            if dur >= float(min_silence_s):
                silences.append(
                    {
                        "start": round(start_idx * win_s, 3),
                        "end": round(idx * win_s, 3),
                        "duration": round(dur, 3),
                    }
                )
            start_idx = None
    if start_idx is not None:
        dur = (n_wins - start_idx) * win_s
        if dur >= float(min_silence_s):
            silences.append(
                {
                    "start": round(start_idx * win_s, 3),
                    "end": round(n_wins * win_s, 3),
                    "duration": round(dur, 3),
                }
            )

    total_sil = round(sum(s["duration"] for s in silences), 2)
    return {
        "ok": True,
        "media_path": str(src),
        "duration_s": round(len(samples) / float(sr), 2),
        "threshold_db": float(threshold_db),
        "min_silence_s": float(min_silence_s),
        "silences": silences,
        "total_silence_s": total_sil,
    }


def mark_silences_in_resolve(
    media_path: str | None = None,
    *,
    threshold_db: float = -35.0,
    min_silence_s: float = 0.75,
    color: str = "Red",
    add_markers: bool = True,
) -> dict[str, Any]:
    """Detect dead-air silences locally and optionally drop timeline markers in DaVinci Resolve."""
    resolve = None
    fps = 24.0
    if not media_path:
        resolve, reason = _connect()
        if resolve is None:
            return {
                "ok": False,
                "available": False,
                "error": f"No media_path provided and {reason}",
                "note": FALLBACK_NOTE,
            }
        media_path, fps, _ = _active_clip_media_info(resolve)
        if not media_path:
            return {
                "ok": False,
                "available": True,
                "error": "Could not find a media clip on the active DaVinci Resolve timeline",
            }

    det = detect_audio_silences(media_path, threshold_db=threshold_db, min_silence_s=min_silence_s)
    if not det.get("ok"):
        return det

    silences = det["silences"]
    markers_added = 0
    if add_markers and silences:
        if resolve is None:
            resolve, _ = _connect()
        if resolve is not None:
            pm = _safe_call(resolve, "GetProjectManager")
            proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
            tl = _safe_call(proj, "GetCurrentTimeline") if proj is not None else None
            if tl is not None:
                fps = _parse_fps(_safe_call(tl, "GetSetting", "timelineFrameRate")) or fps
                marker_color = VALID_MARKER_COLORS.get((color or "red").strip().lower(), "Red")
                for idx, span in enumerate(silences[:100], 1):
                    frame_off = max(0, int(round(span["start"] * fps)))
                    dur_frames = max(1, int(round(span["duration"] * fps)))
                    if _safe_call(
                        tl,
                        "AddMarker",
                        frame_off,
                        marker_color,
                        f"Silence {idx}",
                        f"Dead air {span['duration']:.2f}s ({span['start']:.2f}s–{span['end']:.2f}s)",
                        dur_frames,
                    ):
                        markers_added += 1

    summary = (
        f"Found {len(silences)} silent pause(s) totaling {det['total_silence_s']:.1f}s"
        + (f" and placed {markers_added} timeline marker(s) in DaVinci Resolve." if markers_added else ".")
    )
    return {
        **det,
        "markers_added": markers_added,
        "summary": summary,
    }


def punch_in_clip(zoom_percent: float = 15.0) -> dict[str, Any]:
    """Apply a clean zoom punch-in (e.g. +15% -> 1.15x) to the current video clip in DaVinci Resolve."""
    resolve, reason = _connect()
    if resolve is None:
        return {
            "ok": False,
            "available": False,
            "error": reason,
            "note": FALLBACK_NOTE,
        }
    pm = _safe_call(resolve, "GetProjectManager")
    proj = _safe_call(pm, "GetCurrentProject") if pm is not None else None
    tl = _safe_call(proj, "GetCurrentTimeline") if proj is not None else None
    if tl is None:
        return {"ok": False, "available": True, "error": "No active DaVinci Resolve timeline"}
    item = _safe_call(tl, "GetCurrentVideoItem")
    if item is None:
        return {"ok": False, "available": True, "error": "No video clip under the playhead"}

    try:
        pct = max(-50.0, min(150.0, float(zoom_percent)))
    except (TypeError, ValueError):
        pct = 15.0
    cur_x = _safe_call(item, "GetProperty", "ZoomX")
    cur_y = _safe_call(item, "GetProperty", "ZoomY")
    base_x = float(cur_x) if isinstance(cur_x, (int, float)) and cur_x > 0 else 1.0
    base_y = float(cur_y) if isinstance(cur_y, (int, float)) and cur_y > 0 else 1.0
    factor = 1.0 + (pct / 100.0)
    new_x = round(max(0.5, min(3.0, base_x * factor)), 3)
    new_y = round(max(0.5, min(3.0, base_y * factor)), 3)
    ok_x = bool(_safe_call(item, "SetProperty", "ZoomX", new_x))
    ok_y = bool(_safe_call(item, "SetProperty", "ZoomY", new_y))
    ok = ok_x or ok_y
    return {
        "ok": ok,
        "available": True,
        "zoom_x": new_x,
        "zoom_y": new_y,
        "summary": f"Applied {pct:+.0f}% punch-in on the current clip (Zoom {new_x:.2f}x)." if ok else "Could not update clip zoom.",
    }
