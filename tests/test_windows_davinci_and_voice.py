"""Tests for DaVinci Resolve profiles, 0-ms app-aware voice commands, Guide barrier,
local Resolve scripting bridge, and `freefall_davinci` MCP tool."""
from __future__ import annotations

import asyncio
import json
import sys
from io import BytesIO
from types import SimpleNamespace

import pytest
from PIL import Image

from freefall import instant
from freefall.brain.app_profiles import is_davinci_resolve, profile_for_app
from freefall.brain.prompt import build_context
from freefall.commands import Command, parse_line
from freefall.config import Config
from freefall.integrations import davinci
from freefall.mcp import build as build_mcp
from freefall.server.session import HEADER, Session
from freefall.types import Frame

MOD = "control" if sys.platform == "win32" else "cmd"


def _make_frame() -> Frame:
    buf = BytesIO()
    Image.new("RGB", (640, 360), "black").save(buf, "JPEG")
    return Frame(jpeg=buf.getvalue(), width=640, height=360, t=1.0, seq=1)


# ------------------------------------------------------------------ 0-ms DaVinci commands
@pytest.mark.parametrize(
    "phrase, expected_keys",
    [
        ("play", ("space",)),
        ("pause", ("space",)),
        ("play pause", ("space",)),
        ("play forward", ("l",)),
        ("fast forward", ("l",)),
        ("rewind", ("j",)),
        ("play backward", ("j",)),
        ("stop playback", ("k",)),
        ("split", (MOD, "b")),
        ("split clip", (MOD, "b")),
        ("cut here", (MOD, "b")),
        ("split at playhead", (MOD, "b")),
        ("razor cut", (MOD, "b")),
        ("ripple delete", ("shift", "backspace")),
        ("ripple delete clip", ("shift", "backspace")),
        ("blade tool", ("b",)),
        ("razor tool", ("b",)),
        ("selection tool", ("a",)),
        ("select tool", ("a",)),
        ("pointer tool", ("a",)),
        ("trim tool", ("t",)),
        ("add marker", ("m",)),
        ("drop marker", ("m",)),
        ("place marker", ("m",)),
        ("mark in", ("i",)),
        ("set in point", ("i",)),
        ("mark out", ("o",)),
        ("set out point", ("o",)),
        ("add transition", (MOD, "t")),
        ("cross dissolve", (MOD, "t")),
        ("add cross dissolve", (MOD, "t")),
        ("add audio transition", ("shift", "t")),
        ("crossfade", ("shift", "t")),
        ("add color node", ("option", "s")),
        ("add serial node", ("option", "s")),
        ("new node", ("option", "s")),
        ("toggle snapping", ("n",)),
        ("snapping", ("n",)),
        ("toggle clip", ("d",)),
        ("disable clip", ("d",)),
        ("enable clip", ("d",)),
        ("fit timeline", ("shift", "z")),
        ("zoom to fit", ("shift", "z")),
        ("next cut", ("down",)),
        ("previous cut", ("up",)),
        ("prev cut", ("up",)),
        ("next frame", ("right",)),
        ("frame forward", ("right",)),
        ("previous frame", ("left",)),
        ("frame back", ("left",)),
        ("media page", ("shift", "2")),
        ("cut page", ("shift", "3")),
        ("edit page", ("shift", "4")),
        ("fusion page", ("shift", "5")),
        ("color page", ("shift", "6")),
        ("fairlight page", ("shift", "7")),
        ("audio page", ("shift", "7")),
        ("deliver page", ("shift", "8")),
        ("export page", ("shift", "8")),
        ("go to color page", ("shift", "6")),
        ("switch to the deliver page", ("shift", "8")),
        ("Hey Freefall, split clip please!", (MOD, "b")),
    ],
)
def test_davinci_instant_commands_match_and_parse(phrase, expected_keys):
    intent = instant.match(phrase, frontmost_app="DaVinci Resolve")
    assert intent is not None, phrase
    assert intent.kind == "press"
    assert intent.keys == expected_keys
    lines = instant.plan(intent, 1280, 720)
    assert len(lines) == 1
    parsed = parse_line(lines[0], width=1280, height=720)
    assert isinstance(parsed, Command), f"{phrase!r} -> {lines[0]!r} failed parse: {parsed}"
    assert parsed.verb == "press"


@pytest.mark.parametrize(
    "frontmost",
    [None, "", "Google Chrome", "chrome.exe", "Code.exe", "Visual Studio Code", "Notepad", "Microsoft Excel"],
)
@pytest.mark.parametrize(
    "phrase",
    [
        "blade tool",
        "razor tool",
        "split clip",
        "cut here",
        "ripple delete",
        "color page",
        "edit page",
        "deliver page",
        "add serial node",
        "play",
        "pause",
        "mark in",
        "mark out",
        "add marker",
        "cross dissolve",
        "fit timeline",
        "next cut",
        "next frame",
    ],
)
def test_davinci_commands_strictly_scoped_to_resolve(frontmost, phrase):
    assert instant.match(phrase, frontmost_app=frontmost) is None


@pytest.mark.parametrize(
    "complex_phrase",
    [
        "cut out the silence from 0:15 to 0:22 and warm up the colors",
        "split clip and ripple delete the gap",
        "go to the color page and lift the shadows slightly",
        "add a marker named intro and export to YouTube 1080p",
        "undo that and save the project",
        "play the video from the beginning and check audio levels",
    ],
)
def test_complex_editing_requests_go_to_planner(complex_phrase):
    assert instant.match(complex_phrase, frontmost_app="DaVinci Resolve") is None
    assert instant.match(complex_phrase, frontmost_app="Resolve.exe") is None


# ------------------------------------------------------------------ universal 0-ms commands
@pytest.mark.parametrize(
    "phrase, expected_keys",
    [
        ("undo", (MOD, "z")),
        ("undo that", (MOD, "z")),
        ("save", (MOD, "s")),
        ("save file", (MOD, "s")),
        ("save project", (MOD, "s")),
        ("copy", (MOD, "c")),
        ("copy that", (MOD, "c")),
        ("paste", (MOD, "v")),
        ("paste that", (MOD, "v")),
        ("select all", (MOD, "a")),
        ("switch window", ("option", "tab") if sys.platform == "win32" else ("cmd", "tab")),
        ("switch app", ("option", "tab") if sys.platform == "win32" else ("cmd", "tab")),
        ("mute volume", ("mute",)),
        ("mute audio", ("mute",)),
        ("volume up", ("volumeup",)),
        ("volume down", ("volumedown",)),
    ],
)
def test_universal_instant_commands_match_and_parse(phrase, expected_keys):
    intent = instant.match(phrase)
    assert intent is not None and intent.kind == "press"
    assert intent.keys == expected_keys
    line = instant.plan(intent, 1280, 720)[0]
    parsed = parse_line(line, width=1280, height=720)
    assert isinstance(parsed, Command), f"{phrase!r} -> {line!r} failed parse: {parsed}"


def test_redo_adapts_to_frontmost_app():
    if sys.platform == "win32":
        for app in ("DaVinci Resolve", "Resolve.exe", "Code.exe", "Visual Studio Code", "Antigravity", "Cursor"):
            m = instant.match("redo", frontmost_app=app)
            assert m is not None and m.keys == ("control", "shift", "z"), app
            m2 = instant.match("redo that", frontmost_app=app)
            assert m2 is not None and m2.keys == ("control", "shift", "z"), app
        for app in (None, "Microsoft Excel", "Notepad", "Google Chrome"):
            m = instant.match("redo", frontmost_app=app)
            assert m is not None and m.keys == ("control", "y"), app
    else:
        m = instant.match("redo", frontmost_app="DaVinci Resolve")
        assert m is not None and m.keys == ("cmd", "shift", "z")


# ------------------------------------------------------------------ app profiles & prompt injection
def test_app_profiles_matching_and_prompt_injection():
    assert is_davinci_resolve("Resolve.exe")
    assert is_davinci_resolve("DaVinci Resolve Studio")
    assert not is_davinci_resolve("Google Chrome")

    dv = profile_for_app("Resolve.exe")
    assert dv is not None
    for needle in ("shift+2", "shift+4", "shift+6", "shift+8", "ctrl+b", "shift+backspace", "alt+s", "Render All"):
        assert needle in dv

    assert "ctrl+k" in (profile_for_app("Adobe Premiere Pro") or "")
    assert "ctrl+b" in (profile_for_app("CapCut.exe") or "")
    assert "ctrl+shift+p" in (profile_for_app("Code.exe") or "")
    assert "ctrl+shift+p" in (profile_for_app("Antigravity") or "")
    assert "ctrl+shift+p" in (profile_for_app("Cursor.exe") or "")
    assert "ctrl+l" in (profile_for_app("Google Chrome") or "")
    assert "ctrl+l" in (profile_for_app("msedge.exe") or "")
    assert "ctrl+l" in (profile_for_app("Mozilla Firefox") or "")
    assert "ctrl+j" in (profile_for_app("Adobe Photoshop") or "")
    assert "shift+a" in (profile_for_app("Blender") or "")
    assert "alt+=" in (profile_for_app("EXCEL.EXE") or "")

    assert profile_for_app(None) is None
    assert profile_for_app("") is None
    assert profile_for_app("UnknownCustomApp") is None
    assert profile_for_app("barcode scanner") is None  # must not false-match "code"

    frame = _make_frame()
    # Backwards compatible when frontmost_app is omitted
    ctx_plain = build_context(
        task="test", frame=frame, turn=1, max_turns=4, held="none", confirmed=[], feedback=[]
    )
    assert "Active app profile" not in ctx_plain

    # Injects profile cleanly when frontmost_app is passed
    ctx_dv = build_context(
        task="color grade this clip",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        frontmost_app="DaVinci Resolve",
    )
    assert "Active app profile — DaVinci Resolve" in ctx_dv
    assert "shift+6 Color" in ctx_dv

    # Deduplicates if hints already carry the profile
    ctx_dedup = build_context(
        task="color grade",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        hints=[dv],
        frontmost_app="DaVinci Resolve",
    )
    assert ctx_dedup.count("Active app profile — DaVinci Resolve") == 1


# ------------------------------------------------------------------ Session integration & Guide barrier
class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


def _make_session(mode="drive", frontmost_app=None, confirmations=True):
    ws = _FakeWS()
    cfg = Config(provider="fake:demo", decider="local", confirmations=confirmations)
    s = Session(cfg, ws=ws)
    s.modes = {"dry-run", "background", "drive", "guide"}
    s.mode = mode
    s.consent = True
    if frontmost_app is not None:
        s.state["frontmost_app"] = frontmost_app
    buf = BytesIO()
    Image.new("RGB", (640, 360), "white").save(buf, "JPEG")
    s.media(HEADER.pack(1, 0.5, 1) + buf.getvalue())
    return s, ws


def test_session_brain_injects_app_profile_from_frontmost_app():
    s, _ = _make_session(mode="drive", frontmost_app="DaVinci Resolve")
    b = s.brain()
    assert any("Active app profile — DaVinci Resolve" in h for h in b.hints)

    s2, _ = _make_session(mode="drive", frontmost_app="UnknownApp")
    b2 = s2.brain()
    assert not any("Active app profile" in h for h in b2.hints)


def test_session_davinci_instant_dispatches_without_model(monkeypatch):
    def fail_provider(*args, **kwargs):
        raise AssertionError("instant command must not invoke LLM provider")

    monkeypatch.setattr("freefall.server.session.get_provider", fail_provider)

    async def run():
        s, ws = _make_session(mode="drive", frontmost_app="Resolve.exe")
        await s.start("split clip")
        # Wait until computer.commands is emitted, then ack it
        for _ in range(50):
            cmds = [e for e in ws.sent if e["type"] == "computer.commands"]
            if cmds:
                cmd = cmds[0]["data"]["cmds"][0]
                assert cmd["line"] == f"press {MOD}+b"
                s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
                break
            await asyncio.sleep(0.01)
        else:
            pytest.fail("computer.commands was not emitted")
        await asyncio.wait_for(s.job, 2)
        assert any(verb == "press" and line == f"press {MOD}+b" for _, verb, line in s.acted)

    asyncio.run(run())


@pytest.mark.parametrize("phrase", ["split clip", "blade tool", "undo", "save project", "volume up"])
def test_guide_mode_refuses_all_acting_instant_commands(phrase, monkeypatch):
    def fail_provider(*args, **kwargs):
        raise AssertionError("instant command should be matched and refused in Guide without calling provider")

    monkeypatch.setattr("freefall.server.session.get_provider", fail_provider)

    async def run():
        s, ws = _make_session(mode="guide", frontmost_app="DaVinci Resolve", confirmations=False)
        await s.start(phrase)
        await asyncio.wait_for(s.job, 2)
        assert not [e for e in ws.sent if e["type"] == "computer.commands"]
        errors = [e for e in ws.sent if e["type"] == "error" and e["data"].get("code") == "instant"]
        assert errors, f"expected guide refusal error for {phrase!r}"
        assert "Guide mode never acts" in errors[-1]["data"]["message"]
        assert s.acted == []

    asyncio.run(run())


# ------------------------------------------------------------------ DaVinci Resolve scripting bridge
def test_davinci_status_and_action_graceful_fallback(monkeypatch):
    monkeypatch.setattr(davinci, "_load_resolve_module", lambda: (None, "not installed"))

    st = davinci.davinci_status()
    assert st["available"] is False
    assert st["note"] == davinci.FALLBACK_NOTE
    assert st["page"] is None and st["project"] is None and st["timeline"] is None

    res = davinci.davinci_action("open_page", page="color")
    assert res["available"] is False
    assert res["ok"] is False
    assert res["note"] == davinci.FALLBACK_NOTE

    # Also graceful when module loads but Resolve isn't open
    monkeypatch.setattr(
        davinci,
        "_load_resolve_module",
        lambda: (SimpleNamespace(scriptapp=lambda _name: None), ""),
    )
    st2 = davinci.davinci_status()
    assert st2["available"] is False
    assert "not running" in st2["reason"]


def test_davinci_bridge_with_mock_resolve(monkeypatch):
    markers = []
    timelines = ["Main Edit", "B-Roll"]
    current_page = ["edit"]

    class FakeTimeline:
        def __init__(self, name):
            self._name = name

        def GetName(self):
            return self._name

        def GetCurrentTimecode(self):
            return "01:00:10:00"

        def GetStartFrame(self):
            return 86400  # 01:00:00:00 at 24 fps

        def GetSetting(self, key):
            return "24" if key == "timelineFrameRate" else None

        def GetTrackCount(self, kind):
            return 3 if kind == "video" else 4

        def AddMarker(self, frame_id, color, name, note, duration):
            markers.append((frame_id, color, name, note, duration))
            return True

    class FakeMediaPool:
        def CreateEmptyTimeline(self, name):
            timelines.append(name)
            return FakeTimeline(name)

    class FakeProject:
        def GetName(self):
            return "Demo Commercial"

        def GetCurrentTimeline(self):
            return FakeTimeline(timelines[0])

        def GetTimelineCount(self):
            return len(timelines)

        def GetTimelineByIndex(self, idx):
            return FakeTimeline(timelines[idx - 1])

        def GetMediaPool(self):
            return FakeMediaPool()

    class FakePM:
        def GetCurrentProject(self):
            return FakeProject()

    class FakeResolve:
        def GetCurrentPage(self):
            return current_page[0]

        def OpenPage(self, page):
            current_page[0] = page
            return True

        def GetProjectManager(self):
            return FakePM()

    monkeypatch.setattr(
        davinci,
        "_load_resolve_module",
        lambda: (SimpleNamespace(scriptapp=lambda _name: FakeResolve()), ""),
    )

    st = davinci.davinci_status()
    assert st == {
        "available": True,
        "reason": "connected",
        "page": "edit",
        "project": "Demo Commercial",
        "timeline": "Main Edit",
        "timecode": "01:00:10:00",
        "video_tracks": 3,
        "audio_tracks": 4,
    }

    r_page = davinci.davinci_action("open_page", page="Color")
    assert r_page == {"available": True, "ok": True, "action": "open_page", "page": "color"}
    assert current_page[0] == "color"

    r_bad_page = davinci.davinci_action("open_page", page="nonexistent")
    assert r_bad_page["ok"] is False

    r_marker = davinci.davinci_action("add_marker", name="Beat", note="Cut on snare", color="red")
    assert r_marker["available"] is True and r_marker["ok"] is True
    assert r_marker["frame"] == 240  # 10s * 24fps
    assert r_marker["color"] == "Red"
    assert markers == [(240, "Red", "Beat", "Cut on snare", 1)]

    r_list = davinci.davinci_action("list_timelines")
    assert r_list["ok"] is True and r_list["timelines"] == ["Main Edit", "B-Roll"]

    r_create = davinci.davinci_action("create_timeline", name="Social Cut")
    assert r_create["ok"] is True and "Social Cut" in timelines


# ------------------------------------------------------------------ MCP tool registration
def test_freefall_davinci_mcp_tool_registered_and_runs(monkeypatch):
    monkeypatch.setattr(davinci, "_load_resolve_module", lambda: (None, "not installed"))
    server = build_mcp()

    async def run():
        tools = await server.list_tools()
        names = {t.name for t in tools}
        assert "freefall_davinci" in names
        result = await server.call_tool("freefall_davinci", {"action": "status"})
        # FastMCP returns either (content_list, structured_dict) or list[TextContent]
        if isinstance(result, tuple):
            payload = result[1]
            if isinstance(payload, dict) and "result" in payload:
                payload = payload["result"]
        else:
            payload = json.loads(result[0].text)
        assert payload["available"] is False
        assert payload["note"] == davinci.FALLBACK_NOTE

    asyncio.run(run())
