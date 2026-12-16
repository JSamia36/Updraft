"""Comprehensive tests for Updraft v0.5.0 Python Brain upgrades:
1. 45+ DaVinci Resolve 0-ms voice editing commands & strict app scoping
2. SafetyGate zero-confirmation allowance for all safe DaVinci editing combos
3. DaVinci Resolve Scripting API bridge (get_project_summary, add_marker, workflows, context hint) & MCP
4. Upgraded _DAVINCI_PROFILE + 8 DaVinci Multi-Step Workflow Presets
5. Smart Auto mode_router.py routing for all DaVinci editing phrases
6. 1-Click Offline Kokoro Neural Voice Installer (int8 + fp32 discovery, kokoro_status, mocked install_kokoro, CLI)
"""
from __future__ import annotations

import asyncio
import json
import sys
from io import BytesIO
from pathlib import Path
from types import SimpleNamespace

import pytest
from PIL import Image

from freefall import cli, instant
from freefall.audio import local_neural_tts
from freefall.audio.local_neural_tts import (
    KOKORO_MODEL_FILENAME,
    KOKORO_MODEL_URL,
    KOKORO_VOICES_FILENAME,
    KOKORO_VOICES_URL,
    LocalNeuralTts,
    install_kokoro,
    kokoro_status,
)
from freefall.brain.app_profiles import profile_for_app
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import build_context
from freefall.brain.workflow_presets import (
    WORKFLOW_PRESETS,
    match_workflow_preset,
    workflow_hint_for_prompt,
)
from freefall.commands import Command, parse_line
from freefall.decide.fake import FakeDecider
from freefall.integrations import davinci
from freefall.mcp import build as build_mcp
from freefall.safety.gate import SafetyGate
from freefall.types import Frame

MOD = "control" if sys.platform == "win32" else "cmd"
ALL_MODES = {"dry-run", "background", "drive", "guide"}


def _make_frame() -> Frame:
    buf = BytesIO()
    Image.new("RGB", (640, 360), "black").save(buf, "JPEG")
    return Frame(jpeg=buf.getvalue(), width=640, height=360, t=1.0, seq=1)


# ================================================================== 1. 45+ DaVinci 0-ms commands
DAVINCI_V050_COMMANDS: list[tuple[str, tuple[str, ...]]] = [
    # Playback & Navigation (14 distinct actions)
    ("play", ("space",)),
    ("pause", ("space",)),
    ("reverse", ("j",)),
    ("rewind", ("j",)),
    ("stop playback", ("k",)),
    ("fast forward", ("l",)),
    ("next frame", ("right",)),
    ("step forward", ("right",)),
    ("previous frame", ("left",)),
    ("step back", ("left",)),
    ("jump forward", ("shift", "right")),
    ("skip forward one second", ("shift", "right")),
    ("jump back", ("shift", "left")),
    ("skip back one second", ("shift", "left")),
    ("next cut", ("down",)),
    ("next edit", ("down",)),
    ("previous cut", ("up",)),
    ("previous edit", ("up",)),
    ("start of timeline", ("home",)),
    ("go to start", ("home",)),
    ("end of timeline", ("end",)),
    ("go to end", ("end",)),
    ("loop playback", (MOD, "/")),
    ("cinema viewer", (MOD, "f")),
    ("fullscreen preview", (MOD, "f")),
    # Cutting, Trimming & Timeline (18 distinct actions)
    ("split clip", (MOD, "b")),
    ("cut here", (MOD, "b")),
    ("razor cut", (MOD, "b")),
    ("ripple delete", ("shift", "backspace")),
    ("lift delete", ("backspace",)),
    ("trim start", (MOD, "shift", "[")),
    ("trim to playhead", (MOD, "shift", "[")),
    ("trim end", (MOD, "shift", "]")),
    ("trim out", (MOD, "shift", "]")),
    ("mark in", ("i",)),
    ("mark out", ("o",)),
    ("clear in and out", ("option", "x")),
    ("selection tool", ("a",)),
    ("blade tool", ("b",)),
    ("trim tool", ("t",)),
    ("dynamic trim", ("w",)),
    ("toggle snapping", ("n",)),
    ("disable clip", ("d",)),
    ("enable clip", ("d",)),
    ("link clips", (MOD, "option", "l")),
    ("unlink clips", (MOD, "option", "l")),
    ("fit timeline", ("shift", "z")),
    ("zoom in timeline", (MOD, "=")),
    ("zoom out timeline", (MOD, "-")),
    # Transitions, Speed & Markers (6 distinct actions)
    ("cross dissolve", (MOD, "t")),
    ("add transition", (MOD, "t")),
    ("audio transition", ("shift", "t")),
    ("audio fade", ("shift", "t")),
    ("add marker", ("m",)),
    ("retime controls", (MOD, "r")),
    ("speed controls", (MOD, "r")),
    ("freeze frame", ("shift", "r")),
    ("save project", (MOD, "s")),
    # Pages & Color Grading (14 distinct actions)
    ("media page", ("shift", "2")),
    ("cut page", ("shift", "3")),
    ("edit page", ("shift", "4")),
    ("fusion page", ("shift", "5")),
    ("color page", ("shift", "6")),
    ("fairlight page", ("shift", "7")),
    ("audio page", ("shift", "7")),
    ("deliver page", ("shift", "8")),
    ("export page", ("shift", "8")),
    ("add serial node", ("option", "s")),
    ("add parallel node", ("option", "p")),
    ("bypass grade", (MOD, "d")),
    ("bypass all grades", ("shift", "d")),
    ("reset grade", (MOD, "home")),
    ("grab still", (MOD, "option", "g")),
    ("split screen", (MOD, "option", "w")),
]


def test_davinci_has_over_45_distinct_zero_ms_commands():
    # Count unique key chords across our DaVinci voice catalog
    unique_chords = {keys for _, keys in DAVINCI_V050_COMMANDS}
    assert len(unique_chords) >= 45, f"Expected >= 45 distinct DaVinci commands, got {len(unique_chords)}"
    assert len(DAVINCI_V050_COMMANDS) >= 70


@pytest.mark.parametrize("phrase, expected_keys", DAVINCI_V050_COMMANDS)
def test_davinci_v050_instant_commands_match_and_parse(phrase, expected_keys):
    intent = instant.match(phrase, frontmost_app="DaVinci Resolve")
    assert intent is not None, f"Did not match in DaVinci Resolve: {phrase!r}"
    assert intent.kind == "press"
    assert intent.keys == expected_keys, f"{phrase!r}: expected {expected_keys}, got {intent.keys}"
    lines = instant.plan(intent, 1920, 1080)
    assert len(lines) == 1
    parsed = parse_line(lines[0], width=1920, height=1080)
    assert isinstance(parsed, Command), f"{phrase!r} -> {lines[0]!r} rejected: {parsed}"
    assert parsed.verb == "press"


@pytest.mark.parametrize(
    "phrase",
    [
        "trim start",
        "trim end",
        "lift delete",
        "clear in and out",
        "dynamic trim",
        "link clips",
        "unlink clips",
        "zoom in timeline",
        "zoom out timeline",
        "audio fade",
        "retime controls",
        "freeze frame",
        "add parallel node",
        "bypass grade",
        "bypass all grades",
        "reset grade",
        "grab still",
        "split screen",
        "loop playback",
        "cinema viewer",
        "fullscreen preview",
        "jump forward",
        "jump back",
        "start of timeline",
        "end of timeline",
    ],
)
def test_new_davinci_commands_strictly_scoped_to_resolve(phrase):
    for non_resolve in (None, "", "Google Chrome", "Code.exe", "Notepad"):
        assert instant.match(phrase, frontmost_app=non_resolve) is None


# ================================================================== 2. SafetyGate zero-confirmation allowance
@pytest.mark.skipif(sys.platform != "win32", reason="Windows SafetyGate whitelist check")
def test_safety_gate_allows_all_davinci_commands_without_confirmation():
    confirm_called: list[str] = []

    async def fail_confirm(cmd, _verdict):
        confirm_called.append(cmd.raw)
        return False

    # Worst-case decider that ALWAYS scores maximum risk if consulted!
    high_risk_decider = FakeDecider({"risk": 4})
    gate_strict = SafetyGate(high_risk_decider, live=True, confirm=fail_confirm, confirmations=True)
    # Offline local heuristic decider with risky task text ("delete", "forward", "remove")
    gate_local = SafetyGate(None, live=True, confirm=fail_confirm, confirmations=True)

    for phrase, _expected in DAVINCI_V050_COMMANDS:
        intent = instant.match(phrase, frontmost_app="DaVinci Resolve")
        assert intent is not None
        line = instant.plan(intent, 1920, 1080)[0]
        cmd = parse_line(line, width=1920, height=1080)
        assert isinstance(cmd, Command)

        assert gate_strict.needs_risk_check(cmd) is False, f"Unexpected risk check for {phrase!r} ({line!r})"
        v1 = asyncio.run(gate_strict.check(cmd, None, f"Task: {phrase} delete remove forward"))
        assert v1.action == "allow", f"Strict gate blocked {phrase!r} ({line!r}): {v1}"

        v2 = asyncio.run(gate_local.check(cmd, None, f"Task: {phrase} delete remove forward"))
        assert v2.action == "allow", f"Local gate blocked {phrase!r} ({line!r}): {v2}"

    assert high_risk_decider.calls == []
    assert confirm_called == []

    # Permanent file delete (Shift+Delete -> shift+forwarddelete) MUST still require confirmation!
    perm_del = parse_line("press shift+delete")
    assert isinstance(perm_del, Command)
    v_del = asyncio.run(SafetyGate(FakeDecider({"risk": 0}), live=False, confirmations=True).check(perm_del))
    assert v_del.action == "confirm"


# ================================================================== 3. 8 DaVinci Multi-Step Workflows & Profile
DAVINCI_WORKFLOW_CASES: list[tuple[str, str, tuple[str, ...]]] = [
    ("cut out silence", "davinci_cut_silence", ("ctrl+b", "shift+backspace")),
    ("remove dead air from this video", "davinci_cut_silence", ("ctrl+b", "shift+backspace")),
    ("add auto captions", "davinci_auto_captions", ("Create Subtitles from Audio",)),
    ("generate subtitles for this timeline", "davinci_auto_captions", ("Create Subtitles from Audio",)),
    ("cinematic color grade", "davinci_cinematic_grade", ("shift+6", "alt+s", "Lift")),
    ("warm up the colors", "davinci_cinematic_grade", ("shift+6", "alt+s")),
    ("clean up audio", "davinci_clean_audio", ("shift+7", "Voice Isolation", "-14 LUFS")),
    ("voice isolation", "davinci_clean_audio", ("Voice Isolation", "-14 LUFS")),
    ("export for youtube", "davinci_export_youtube", ("shift+8", "Add to Render Queue", "Render All")),
    ("render mp4", "davinci_export_youtube", ("shift+8", "Render All")),
    ("zoom punch in", "davinci_zoom_punch_in", ("Transform", "1.15")),
    ("add punch in zoom", "davinci_zoom_punch_in", ("Transform", "1.15")),
    ("add b-roll", "davinci_add_broll", ("V2", "Transform")),
    ("picture in picture", "davinci_add_broll", ("V2", "Zoom")),
    ("sync audio", "davinci_sync_audio", ("Auto Sync Audio", "Waveform")),
]


@pytest.mark.parametrize("phrase, expected_id, must_contain", DAVINCI_WORKFLOW_CASES)
def test_eight_davinci_workflow_presets_and_context_injection(phrase, expected_id, must_contain):
    preset = match_workflow_preset(phrase, frontmost_app="DaVinci Resolve")
    assert preset is not None, f"No workflow preset matched {phrase!r}"
    assert preset.id == expected_id
    hint = workflow_hint_for_prompt(phrase, frontmost_app="DaVinci Resolve")
    assert hint == preset.hint
    for token in must_contain:
        assert token in hint, f"Expected {token!r} in hint for {expected_id}"

    ctx = build_context(
        task=phrase,
        frame=_make_frame(),
        turn=1,
        max_turns=6,
        held="none",
        confirmed=[],
        feedback=[],
        frontmost_app="DaVinci Resolve",
    )
    assert preset.hint in ctx
    assert "Active app profile — DaVinci Resolve" in ctx


def test_davinci_profile_upgraded_with_v050_shortcuts_and_workflows():
    prof = profile_for_app("DaVinci Resolve")
    assert prof is not None
    for needle in (
        "shift+2",
        "shift+4",
        "shift+6",
        "shift+7",
        "shift+8",
        "ctrl+shift+[",
        "ctrl+shift+]",
        "alt+x",
        "ctrl+alt+l",
        "shift+r",
        "alt+p",
        "ctrl+alt+g",
        "ctrl+alt+w",
        "Create Subtitles from Audio",
        "Voice Isolation",
        "-14 LUFS",
        "Render All",
    ):
        assert needle in prof, f"Missing {needle!r} in _DAVINCI_PROFILE"
    assert len(WORKFLOW_PRESETS) >= 14


# ================================================================== 4. mode_router.py DaVinci routing
@pytest.mark.parametrize(
    "phrase",
    [
        "cut out the silence",
        "remove dead air",
        "add auto captions",
        "generate subtitles",
        "cinematic color grade",
        "warm up the colors",
        "clean up audio",
        "voice isolation",
        "export for youtube",
        "render mp4",
        "zoom punch in",
        "add punch in zoom",
        "add b-roll",
        "picture in picture",
        "sync audio",
        "trim start",
        "trim end",
        "freeze frame",
        "grab still",
        "bypass grade",
        "bypass all grades",
        "reset grade",
        "fullscreen preview",
        "cinema viewer",
        "loop playback",
        "jump forward",
        "jump back",
        "link clips",
        "unlink clips",
        "split screen",
    ],
)
def test_mode_router_routes_davinci_editing_phrases_to_drive(phrase):
    mode, reason = route_mode(
        phrase,
        frontmost_app="DaVinci Resolve",
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == "drive", f"{phrase!r} routed to {(mode, reason)!r} instead of 'drive'"


def test_mode_router_preserves_guide_and_dry_run_failsafes():
    # Questions and ambiguous statements stay Guide
    for phrase in (
        "my audio is out of sync",
        "how do I sync audio?",
        "how do I add auto captions in DaVinci Resolve?",
        "what does voice isolation do?",
        "where is the preview button?",
    ):
        mode, _ = route_mode(phrase, frontmost_app="DaVinci Resolve", drive_consent=True, available_modes=ALL_MODES)
        assert mode == "guide", phrase

    # Explicit preview/dry-run stays dry-run
    for phrase in ("preview clicking delete", "dry run export for youtube"):
        mode, _ = route_mode(phrase, frontmost_app="DaVinci Resolve", drive_consent=True, available_modes=ALL_MODES)
        assert mode == "dry-run", phrase


# ================================================================== 5. DaVinci Scripting API Bridge & Helpers
def test_davinci_bridge_summary_marker_workflows_and_context_hint(monkeypatch):
    # 1) Graceful unavailable reporting
    monkeypatch.setattr(davinci, "_load_resolve_module", lambda: (None, "Resolve not installed"))
    summary_off = davinci.get_project_summary()
    assert summary_off["available"] is False
    assert summary_off["project"] is None
    assert summary_off["timeline"] is None
    assert summary_off["fps"] is None
    assert summary_off["resolution"] is None
    assert summary_off["track_count"] is None
    assert summary_off["timecode"] is None
    assert summary_off["note"] == davinci.FALLBACK_NOTE

    marker_off = davinci.add_marker("Red", "Cut", "Remove pause")
    assert marker_off["available"] is False and marker_off["ok"] is False

    # Workflows & shortcuts helpers always work offline
    wfs = davinci.list_davinci_workflows()
    wf_ids = {w["id"] for w in wfs}
    for expected_id in (
        "davinci_cut_silence",
        "davinci_auto_captions",
        "davinci_cinematic_grade",
        "davinci_clean_audio",
        "davinci_export_youtube",
        "davinci_zoom_punch_in",
        "davinci_add_broll",
        "davinci_sync_audio",
    ):
        assert expected_id in wf_ids

    shortcuts = davinci.list_davinci_shortcuts()
    assert len(shortcuts) >= 60
    assert shortcuts["split clip"].endswith("+b")
    assert shortcuts["color page"] == "shift+6"
    assert shortcuts["grab still"].endswith("+alt+g")

    hint_off = davinci.davinci_context_hint()
    assert "DaVinci workflows available:" in hint_off
    assert "cut out silence" in hint_off
    assert "DaVinci Resolve Live API" not in hint_off

    # 2) Connected mock Resolve Scripting API
    added_markers: list[tuple[int, str, str, str, int]] = []

    class FakeTimeline:
        def GetName(self):
            return "YouTube Episode 12"

        def GetCurrentTimecode(self):
            return "01:02:05:12"

        def GetStartFrame(self):
            return 108000  # 01:00:00:00 at 30 fps

        def GetSetting(self, key):
            return {
                "timelineFrameRate": "30",
                "timelineResolutionWidth": "3840",
                "timelineResolutionHeight": "2160",
            }.get(key)

        def GetTrackCount(self, kind):
            return 2 if kind == "video" else 5

        def AddMarker(self, frame_id, color, name, note, duration):
            added_markers.append((frame_id, color, name, note, duration))
            return True

    class FakeProject:
        def GetName(self):
            return "Updraft Launch Video"

        def GetCurrentTimeline(self):
            return FakeTimeline()

    class FakePM:
        def GetCurrentProject(self):
            return FakeProject()

    class FakeResolve:
        def GetCurrentPage(self):
            return "edit"

        def GetProjectManager(self):
            return FakePM()

    monkeypatch.setattr(
        davinci,
        "_load_resolve_module",
        lambda: (SimpleNamespace(scriptapp=lambda _name: FakeResolve()), ""),
    )

    summary = davinci.get_project_summary()
    assert summary["available"] is True
    assert summary["project"] == "Updraft Launch Video"
    assert summary["timeline"] == "YouTube Episode 12"
    assert summary["fps"] == 30.0
    assert summary["resolution"] == "3840x2160"
    assert summary["video_tracks"] == 2
    assert summary["audio_tracks"] == 5
    assert summary["track_count"] == 7
    assert summary["timecode"] == "01:02:05:12"
    assert summary["page"] == "edit"

    assert davinci.davinci_action("project_summary") == summary

    m_res = davinci.add_marker("cyan", "Intro Hook", "Zoom punch in here")
    assert m_res["available"] is True and m_res["ok"] is True
    assert m_res["color"] == "Cyan"
    assert m_res["name"] == "Intro Hook"
    assert m_res["note"] == "Zoom punch in here"
    assert m_res["frame"] == (2 * 60 + 5) * 30 + 12  # 3762
    assert added_markers == [(3762, "Cyan", "Intro Hook", "Zoom punch in here", 1)]

    hint_live = davinci.davinci_context_hint()
    assert "DaVinci Resolve Live API:" in hint_live
    assert "Updraft Launch Video" in hint_live
    assert "3840x2160" in hint_live
    assert "30fps" in hint_live
    assert "tracks=7" in hint_live

    # MCP tool accepts project_summary cleanly
    server = build_mcp()

    async def call_mcp():
        result = await server.call_tool("freefall_davinci", {"action": "project_summary"})
        if isinstance(result, tuple):
            payload = result[1]
            if isinstance(payload, dict) and "result" in payload:
                payload = payload["result"]
        else:
            payload = json.loads(result[0].text)
        assert payload["available"] is True
        assert payload["resolution"] == "3840x2160"

    asyncio.run(call_mcp())


# ================================================================== 6. Offline Kokoro Installer & CLI
def test_kokoro_status_and_int8_vs_fp32_model_discovery(monkeypatch, tmp_path):
    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: False)
    empty = tmp_path / "kokoro_empty"
    st_empty = kokoro_status(models_dir=empty)
    assert st_empty == {
        "installed": False,
        "package_installed": False,
        "models_present": False,
        "model_dir": str(empty),
        "model_file": "",
    }

    # Place int8 model + voices -> discovered and preferred
    d_int8 = tmp_path / "kokoro_int8"
    d_int8.mkdir()
    int8_path = d_int8 / KOKORO_MODEL_FILENAME
    voices_path = d_int8 / KOKORO_VOICES_FILENAME
    int8_path.write_bytes(b"int8-onnx-bytes")
    voices_path.write_bytes(b"voices-bin-bytes")

    st_no_pkg = kokoro_status(models_dir=d_int8)
    assert st_no_pkg["installed"] is False
    assert st_no_pkg["package_installed"] is False
    assert st_no_pkg["models_present"] is True
    assert st_no_pkg["model_file"] == str(int8_path)

    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: True)
    st_ready = kokoro_status(models_dir=d_int8)
    assert st_ready == {
        "installed": True,
        "package_installed": True,
        "models_present": True,
        "model_dir": str(d_int8),
        "model_file": str(int8_path),
    }

    # Also supports standard fp32 kokoro-v1.0.onnx when int8 isn't present
    d_fp32 = tmp_path / "kokoro_fp32"
    d_fp32.mkdir()
    fp32_path = d_fp32 / "kokoro-v1.0.onnx"
    fp32_path.write_bytes(b"fp32-onnx-bytes")
    (d_fp32 / "voices-v1.0.bin").write_bytes(b"voices-bin-bytes")
    tts_fp32 = LocalNeuralTts(models_dir=d_fp32)
    assert tts_fp32.available is True
    assert tts_fp32.model_files()[0] == fp32_path
    assert kokoro_status(models_dir=d_fp32)["model_file"] == str(fp32_path)


def test_install_kokoro_mocked_atomic_download_and_progress(monkeypatch, tmp_path):
    pkg_installed = {"val": False}
    run_calls: list[list[str]] = []
    downloaded_urls: list[str] = []
    progress_lines: list[str] = []

    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: pkg_installed["val"])
    monkeypatch.setattr(local_neural_tts.shutil, "which", lambda name: "uv.exe" if name == "uv" else None)

    def fake_subprocess_run(argv, **kwargs):
        run_calls.append(list(argv))
        pkg_installed["val"] = True
        return SimpleNamespace(returncode=0, stdout="ok", stderr="")

    monkeypatch.setattr(local_neural_tts.subprocess, "run", fake_subprocess_run)

    payloads = {
        KOKORO_MODEL_URL: b"MOCK-INT8-ONNX-" * 2048,
        KOKORO_VOICES_URL: b"MOCK-VOICES-BIN-" * 1024,
    }

    class FakeResp:
        def __init__(self, data: bytes):
            self._data = data
            self.headers = {"content-length": str(len(data))}

        def __enter__(self):
            return self

        def __exit__(self, *_a):
            return False

        def raise_for_status(self):
            return None

        def iter_bytes(self, chunk_size: int = 262144):
            half = max(1, len(self._data) // 2)
            yield self._data[:half]
            yield self._data[half:]

    class FakeClient:
        def __init__(self, **_kwargs):
            pass

        def __enter__(self):
            return self

        def __exit__(self, *_a):
            return False

        def stream(self, method: str, url: str):
            assert method == "GET"
            downloaded_urls.append(url)
            return FakeResp(payloads[url])

    import httpx

    monkeypatch.setattr(httpx, "Client", FakeClient)

    target_dir = tmp_path / "kokoro_install"
    res = install_kokoro(progress_cb=progress_lines.append, models_dir=target_dir)

    assert res["ok"] is True
    assert res["installed"] is True
    assert res["package_installed"] is True
    assert res["models_present"] is True
    assert Path(res["model_file"]) == target_dir / KOKORO_MODEL_FILENAME
    assert (target_dir / KOKORO_MODEL_FILENAME).read_bytes() == payloads[KOKORO_MODEL_URL]
    assert (target_dir / KOKORO_VOICES_FILENAME).read_bytes() == payloads[KOKORO_VOICES_URL]
    # Atomic .tmp files must be cleaned/renamed away
    assert list(target_dir.glob("*.tmp")) == []
    assert run_calls and "kokoro-onnx" in run_calls[0]
    assert downloaded_urls == [KOKORO_MODEL_URL, KOKORO_VOICES_URL]
    assert any("Downloading" in line for line in progress_lines)
    assert any("ready" in line.lower() for line in progress_lines)

    # Re-running without force skips re-downloading existing files
    downloaded_urls.clear()
    progress_lines.clear()
    res2 = install_kokoro(progress_cb=progress_lines.append, models_dir=target_dir, force=False)
    assert res2["ok"] is True
    assert downloaded_urls == []
    assert any("Already present" in line for line in progress_lines)


def test_install_kokoro_cleans_tmp_on_download_failure(monkeypatch, tmp_path):
    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: True)

    class FailingResp:
        headers = {"content-length": "100"}

        def __enter__(self):
            return self

        def __exit__(self, *_a):
            return False

        def raise_for_status(self):
            return None

        def iter_bytes(self, chunk_size: int = 262144):
            yield b"partial-data"
            raise ConnectionError("network dropped mid-download")

    class FailingClient:
        def __init__(self, **_kwargs):
            pass

        def __enter__(self):
            return self

        def __exit__(self, *_a):
            return False

        def stream(self, _method: str, _url: str):
            return FailingResp()

    import httpx

    monkeypatch.setattr(httpx, "Client", FailingClient)

    target_dir = tmp_path / "kokoro_fail"
    with pytest.raises(ConnectionError, match="network dropped"):
        install_kokoro(models_dir=target_dir)

    assert list(target_dir.glob("*.tmp")) == []
    assert not (target_dir / KOKORO_MODEL_FILENAME).exists()


def test_cli_tts_install_kokoro_check_and_install(monkeypatch, tmp_path, capsys):
    # --check must NEVER call install_kokoro or download anything
    def fail_install(*_a, **_kw):
        raise AssertionError("--check must not invoke install_kokoro")

    monkeypatch.setattr(local_neural_tts, "install_kokoro", fail_install)
    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: False)

    rc = cli.main(["tts-install-kokoro", "--check", "--models-dir", str(tmp_path)])
    assert rc == 0
    payload = json.loads(capsys.readouterr().out.strip())
    assert set(payload.keys()) == {"installed", "package_installed", "models_present", "model_dir", "model_file"}
    assert payload["installed"] is False
    assert payload["model_dir"] == str(tmp_path)

    # Full install CLI streams progress and returns 0 when mocked install succeeds
    def fake_install(progress_cb=None, models_dir=None, force=False):
        if progress_cb:
            progress_cb("Installing kokoro-onnx...")
            progress_cb("Downloading kokoro-v1.0.int8.onnx: 100%")
        return {
            "ok": True,
            "installed": True,
            "package_installed": True,
            "models_present": True,
            "model_dir": str(models_dir or tmp_path),
            "model_file": str(Path(models_dir or tmp_path) / KOKORO_MODEL_FILENAME),
        }

    monkeypatch.setattr(local_neural_tts, "install_kokoro", fake_install)
    rc2 = cli.main(["tts-install-kokoro", "--models-dir", str(tmp_path)])
    assert rc2 == 0
    out2 = capsys.readouterr().out
    assert "Installing kokoro-onnx" in out2
    assert "100%" in out2

    # --json mode emits clean JSON on stdout
    rc3 = cli.main(["tts-install-kokoro", "--json", "--models-dir", str(tmp_path)])
    assert rc3 == 0
    parsed3 = json.loads(capsys.readouterr().out.strip())
    assert parsed3["ok"] is True and parsed3["installed"] is True
