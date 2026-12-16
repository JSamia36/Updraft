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
    }
