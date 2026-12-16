"""Comprehensive tests for Smart Auto Mode intent router and Session integration."""
from __future__ import annotations

import asyncio
import json
import sys
import time
from io import BytesIO

import pytest
from PIL import Image

from freefall.brain.mode_router import route_mode
from freefall.config import Config
from freefall.providers.fake import FakeProvider
from freefall.server.session import HEADER, Session

MOD = "control" if sys.platform == "win32" else "cmd"
ALL_MODES = {"dry-run", "background", "drive", "guide"}


class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


def _make_session(
    *,
    mode: str = "guide",
    auto_mode: bool = True,
    drive_consent: bool = True,
    frontmost_app: str | None = None,
    provider: str = "fake:demo",
    confirmations: bool = False,
):
    ws = _FakeWS()
    cfg = Config(provider=provider, decider="local", confirmations=confirmations)
    s = Session(cfg, ws=ws)
    s.modes = set(ALL_MODES)
    s.mode = mode
    s.consent = drive_consent
    s.auto_mode = auto_mode
    if frontmost_app is not None:
        s.state["frontmost_app"] = frontmost_app
    buf = BytesIO()
    Image.new("RGB", (640, 360), "white").save(buf, "JPEG")
    s.media(HEADER.pack(1, 0.5, 1) + buf.getvalue())
    return s, ws


# ------------------------------------------------------------------ 35+ realistic routing prompts
@pytest.mark.parametrize(
    "prompt, frontmost_app, expected_mode",
    [
        # DaVinci Resolve 0-ms instant commands -> drive
        ("split clip", "DaVinci Resolve", "drive"),
        ("blade tool", "Resolve.exe", "drive"),
        ("ripple delete", "DaVinci Resolve", "drive"),
        ("color page", "DaVinci Resolve", "drive"),
        ("add serial node", "DaVinci Resolve", "drive"),
        ("play", "DaVinci Resolve", "drive"),
        ("cross dissolve", "DaVinci Resolve", "drive"),
        ("fit timeline", "DaVinci Resolve", "drive"),
        # DaVinci multi-step editing prompts -> drive
        ("go to the color page and lift the shadows", "DaVinci Resolve", "drive"),
        ("cut out the silence from 0:15 to 0:22 and warm up the colors", "DaVinci Resolve", "drive"),
        ("color grade this clip to look warmer", "DaVinci Resolve", "drive"),
        ("trim the intro by two seconds", "DaVinci Resolve", "drive"),
        ("export the timeline to YouTube 1080p", "DaVinci Resolve", "drive"),
        ("boost the highlights by 10 percent", "DaVinci Resolve", "drive"),
        ("decrease the audio gain on track 2", "DaVinci Resolve", "drive"),
        # VS Code / coding: actions & mixed requests -> drive
        ("rename handleClick to onSubmit", "Code.exe", "drive"),
        ("run pytest on the router tests", "Code.exe", "drive"),
        ("refactor this helper to avoid mutation", "Visual Studio Code", "drive"),
        ("find the bug and fix it", "Code.exe", "drive"),
        ("explain this error and fix it", "Code.exe", "drive"),
        ("check this file and update the imports", "Code.exe", "drive"),
        ("review this function and refactor it", "Code.exe", "drive"),
        ("what's wrong here? fix it", "Code.exe", "drive"),
        ("in VS Code, replace var with const", "Code.exe", "drive"),
        ("find and replace foo with bar", "Code.exe", "drive"),
        ("save the file", "Code.exe", "drive"),
        ("undo", "Code.exe", "drive"),
        # Chrome / general desktop actions -> drive
        ("open Chrome", None, "drive"),
        ("open Chrome and search for DaVinci tutorials", "Google Chrome", "drive"),
        ("search Google for Python asyncio", "Google Chrome", "drive"),
        ("scroll down", "Google Chrome", "drive"),
        ("click the login button", "Google Chrome", "drive"),
        ("double click the file icon", None, "drive"),
        ("right click the selected clip", "DaVinci Resolve", "drive"),
        ("fill out the signup form and submit", "Google Chrome", "drive"),
        ("switch to the next tab", "Google Chrome", "drive"),
        ("navigate to github.com", "Google Chrome", "drive"),
        ("mute volume", None, "drive"),
        ("volume up", None, "drive"),
        ("toggle dark mode", None, "drive"),
        # Dry-run / preview phrases -> dry-run
        ("dry run click submit", "Google Chrome", "dry-run"),
        ("do a dry-run of exporting this project", "DaVinci Resolve", "dry-run"),
        ("dry run split clip", "DaVinci Resolve", "dry-run"),
        ("preview clicking the delete button", "Google Chrome", "dry-run"),
        ("simulate renaming all these files", "Code.exe", "dry-run"),
        ("open settings without clicking save", None, "dry-run"),
        ("don't click anything, just show the steps", None, "dry-run"),
        # Guide / explanation / question / fail-safe -> guide
        ("explain this code", "Code.exe", "guide"),
        ("what is this error?", "Code.exe", "guide"),
        ("what does this regex do?", "Code.exe", "guide"),
        ("what's wrong with line 42?", "Code.exe", "guide"),
        ("why did the build fail?", "Code.exe", "guide"),
        ("how do I split a clip in DaVinci Resolve?", "DaVinci Resolve", "guide"),
        ("how does ripple delete work?", "DaVinci Resolve", "guide"),
        ("how do I split a clip and export it", "DaVinci Resolve", "guide"),
        ("explain how to cut and ripple delete", "DaVinci Resolve", "guide"),
        ("where is the export button?", "DaVinci Resolve", "guide"),
        ("where's the audio mixer", "DaVinci Resolve", "guide"),
        ("where is the preview button?", "DaVinci Resolve", "guide"),
        ("show me where to click", "Google Chrome", "guide"),
        ("point to the render button", "DaVinci Resolve", "guide"),
        ("highlight the bug on line 12", "Code.exe", "guide"),
        ("circle the total in red", "Microsoft Excel", "guide"),
        ("walk me through how to color grade this clip", "DaVinci Resolve", "guide"),
        ("tell me about the cut and edit pages", "DaVinci Resolve", "guide"),
        ("explain the undo and redo stack", "Code.exe", "guide"),
        ("describe what is on screen", None, "guide"),
        ("summarize this pull request", "Google Chrome", "guide"),
        ("read this error message", "Code.exe", "guide"),
        ("check this function for edge cases", "Code.exe", "guide"),
        ("review this diff", "Code.exe", "guide"),
        ("find bugs in this file", "Code.exe", "guide"),
        ("find the bug in session.py", "Code.exe", "guide"),
        ("explain why it crashes when you open settings and toggle dark mode", "Code.exe", "guide"),
        # Ambiguous / trailing '?' fail-safe -> guide (NEVER clicks!)
        ("delete this?", None, "guide"),
        ("save?", "Code.exe", "guide"),
        ("click here?", None, "guide"),
        ("line 42", "Code.exe", "guide"),
        ("NullReferenceException", "Code.exe", "guide"),
        ("my audio is out of sync", "DaVinci Resolve", "guide"),
        ("color page", "Google Chrome", "guide"),
        ("", None, "guide"),
        ("   ", None, "guide"),
    ],
)
def test_route_mode_realistic_prompts(prompt, frontmost_app, expected_mode):
    mode, reason = route_mode(
        prompt,
        frontmost_app=frontmost_app,
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == expected_mode, f"{prompt!r} (app={frontmost_app!r}) -> {(mode, reason)!r}"
    assert isinstance(reason, str) and reason.strip()
    if expected_mode == "dry-run":
        assert reason == "preview requested"
    elif expected_mode == "guide":
        assert reason == "explanation / question"


# ------------------------------------------------------------------ consent & available_modes fallbacks
def test_route_mode_consent_and_available_modes_fallback():
    # Action with drive consent & drive available -> drive
    mode, _ = route_mode("click submit", drive_consent=True, available_modes=ALL_MODES)
    assert mode == "drive"

    # Action WITHOUT drive consent, background available -> background
    mode, _ = route_mode("click submit", drive_consent=False, available_modes=ALL_MODES)
    assert mode == "background"

    # Instant command WITHOUT drive consent, background available -> background
    mode, _ = route_mode(
        "split clip",
        frontmost_app="DaVinci Resolve",
        drive_consent=False,
        available_modes=ALL_MODES,
    )
    assert mode == "background"

    # Action WITH drive consent, but drive not in available_modes -> background
    mode, _ = route_mode(
        "open Chrome",
        drive_consent=True,
        available_modes={"dry-run", "background", "guide"},
    )
    assert mode == "background"

    # Action WITHOUT drive consent and WITHOUT background -> dry-run
    mode, _ = route_mode(
        "click submit",
        drive_consent=False,
        available_modes={"dry-run", "drive", "guide"},
    )
    assert mode == "dry-run"

    # Action with only dry-run available -> dry-run
    mode, _ = route_mode("fix this bug", drive_consent=True, available_modes={"dry-run"})
    assert mode == "dry-run"

    # Guide question when guide is not in available_modes -> dry-run fallback
    mode, _ = route_mode("explain this error", drive_consent=True, available_modes={"dry-run"})
    assert mode == "dry-run"


def test_route_mode_zero_latency_performance():
    samples = [
        ("explain this code", "Code.exe"),
        ("split clip", "DaVinci Resolve"),
        ("find the bug and fix it", "Code.exe"),
        ("preview clicking delete", "Google Chrome"),
        ("how do I export to mp4?", "DaVinci Resolve"),
    ]
    # Warm up regex caches
    for text, app in samples:
        route_mode(text, frontmost_app=app, drive_consent=True, available_modes=ALL_MODES)

    rounds = 200
    t0 = time.perf_counter()
    for _ in range(rounds):
        for text, app in samples:
            route_mode(text, frontmost_app=app, drive_consent=True, available_modes=ALL_MODES)
    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    per_call_ms = elapsed_ms / (rounds * len(samples))
    # Target is < 0.1 ms per call; allow generous 0.5 ms ceiling for loaded CI machines.
    assert per_call_ms < 0.5, f"route_mode too slow: {per_call_ms:.4f} ms/call"


# ------------------------------------------------------------------ Session async integration
def test_session_create_and_client_state_auto_mode():
    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local"), ws=ws)
        assert s.auto_mode is False

        await s.create(
            {
                "mode": "guide",
                "modes": ["dry-run", "background", "drive", "guide"],
                "drive_consent": True,
                "auto_mode": True,
            }
        )
        assert s.auto_mode is True
        assert s.mode == "guide"
        assert s.consent is True

        await s.receive(json.dumps({"type": "client.state", "data": {"auto_mode": False}}))
        assert s.auto_mode is False

        await s.receive(json.dumps({"type": "client.state", "data": {"auto_mode": True}}))
        assert s.auto_mode is True

    asyncio.run(run())


def test_session_auto_mode_routes_guide_without_clicks_and_restores_mode(monkeypatch):
    # FakeProvider attempts an acting click + a showing say/highlight: Guide MUST refuse click.
    planner = FakeProvider(
        script=['click 100 100\nsay "Line 12 divides by zero."\nhighlight 10 20 80 16\n']
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        # Resting mode is "dry-run" so we can prove Auto switched to "guide" and restored "dry-run".
        s, ws = _make_session(mode="dry-run", auto_mode=True, drive_consent=True, frontmost_app="Code.exe")
        await s.start("explain this error")

        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1
        assert routed[0]["data"] == {"mode": "guide", "reason": "explanation / question"}

        # Acknowledge showing commands emitted by Guide
        seen_cmds = set()
        for _ in range(100):
            for ev in ws.sent:
                if ev["type"] == "computer.commands":
                    for cmd in ev["data"]["cmds"]:
                        if cmd["cmd_id"] not in seen_cmds:
                            seen_cmds.add(cmd["cmd_id"])
                            assert cmd["mode"] == "guide"
                            assert not cmd["line"].startswith("click ")
                            s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
            if s.job.done():
                break
            await asyncio.sleep(0.01)

        await asyncio.wait_for(s.job, 2)
        assert s.acted == []
        assert any(e["type"] == "say" and "divides by zero" in e["data"]["text"] for e in ws.sent)
        # Resting mode restored cleanly after turn finishes!
        assert s.mode == "dry-run"

    asyncio.run(run())


def test_session_auto_mode_routes_drive_instant_command_and_restores_guide(monkeypatch):
    def fail_provider(*args, **kwargs):
        raise AssertionError("instant command must not invoke LLM provider")

    monkeypatch.setattr("freefall.server.session.get_provider", fail_provider)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="DaVinci Resolve",
        )
        await s.start("split clip")

        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1
        assert routed[0]["data"]["mode"] == "drive"

        for _ in range(50):
            cmds = [e for e in ws.sent if e["type"] == "computer.commands"]
            if cmds:
                cmd = cmds[0]["data"]["cmds"][0]
                assert cmd["mode"] == "drive"
                assert cmd["line"] == f"press {MOD}+b"
                s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
                break
            await asyncio.sleep(0.01)
        else:
            pytest.fail("computer.commands was not emitted for Auto -> Drive instant command")

        await asyncio.wait_for(s.job, 2)
        assert any(verb == "press" and line == f"press {MOD}+b" for _, verb, line in s.acted)
        # Auto mode must NEVER stay stuck in Drive after the turn completes!
        assert s.mode == "guide"

    asyncio.run(run())


def test_session_auto_mode_routes_dry_run_preview_and_restores_mode(monkeypatch):
    planner = FakeProvider(script=['click 100 100\nsay "Would click Submit."\ndone "previewed"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(mode="guide", auto_mode=True, drive_consent=True, frontmost_app="Google Chrome")
        await s.start("preview clicking submit")

        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1
        assert routed[0]["data"] == {"mode": "dry-run", "reason": "preview requested"}

        seen_cmds = set()
        for _ in range(100):
            for ev in ws.sent:
                if ev["type"] == "computer.commands":
                    for cmd in ev["data"]["cmds"]:
                        if cmd["cmd_id"] not in seen_cmds:
                            seen_cmds.add(cmd["cmd_id"])
                            assert cmd["mode"] == "dry-run"
                            s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
            if s.job.done():
                break
            await asyncio.sleep(0.01)

        await asyncio.wait_for(s.job, 2)
        assert s.mode == "guide"

    asyncio.run(run())


def test_session_auto_mode_restores_resting_mode_on_cancel():
    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="DaVinci Resolve",
        )
        # Start an instant Drive command, wait until it is waiting for ack, then stop/cancel it.
        await s.start("split clip")
        for _ in range(50):
            if any(e["type"] == "computer.commands" for e in ws.sent):
                break
            await asyncio.sleep(0.01)
        assert s.mode == "drive"
        await s.stop()
        assert s.mode == "guide"

    asyncio.run(run())


def test_session_auto_mode_walkthrough_controls_zero_ms(monkeypatch):
    calls = []

    def make_planner(*args, **kwargs):
        calls.append(True)
        return FakeProvider(script=['say "Line 12 creates a router."\n'])

    monkeypatch.setattr("freefall.server.session.get_provider", make_planner)

    async def run():
        # Resting mode is "dry-run", auto_mode is True, walkthrough_active is True.
        s, ws = _make_session(mode="dry-run", auto_mode=True, drive_consent=True)
        await s.receive(json.dumps({"type": "client.state", "data": {"walkthrough_active": True}}))

        res_next = await s.start("next")
        assert res_next["notes"] == ["walkthrough:next"]

        res_done = await s.start("got it")
        assert res_done["notes"] == ["walkthrough:dismiss"]

        controls = [e["data"]["action"] for e in ws.sent if e["type"] == "walkthrough.control"]
        assert controls == ["next", "dismiss"]
        # Zero LLM calls and zero mode.routed emissions for walkthrough shortcuts
        assert calls == []
        assert not [e for e in ws.sent if e["type"] == "mode.routed"]

        # A real follow-up question while walkthrough_active=True routes to Guide and runs normally
        await s.start("what does line 12 do?")
        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1 and routed[0]["data"]["mode"] == "guide"

        seen_cmds = set()
        for _ in range(100):
            for ev in ws.sent:
                if ev["type"] == "computer.commands":
                    for cmd in ev["data"]["cmds"]:
                        if cmd["cmd_id"] not in seen_cmds:
                            seen_cmds.add(cmd["cmd_id"])
                            s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
            if s.job.done():
                break
            await asyncio.sleep(0.01)
        await asyncio.wait_for(s.job, 2)
        assert len(calls) == 1
        assert s.mode == "dry-run"

    asyncio.run(run())


def test_pinned_mode_backwards_compatibility(monkeypatch):
    def fail_provider(*args, **kwargs):
        raise AssertionError("instant command should be refused in pinned Guide without calling provider")

    monkeypatch.setattr("freefall.server.session.get_provider", fail_provider)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=False,
            drive_consent=True,
            frontmost_app="DaVinci Resolve",
        )
        await s.start("split clip")
        await asyncio.wait_for(s.job, 2)
        # No mode.routed emitted when auto_mode is False
        assert not [e for e in ws.sent if e["type"] == "mode.routed"]
        assert s.acted == []
        errors = [e for e in ws.sent if e["type"] == "error" and e["data"].get("code") == "instant"]
        assert errors and "Guide mode never acts" in errors[-1]["data"]["message"]
        assert s.mode == "guide"

    asyncio.run(run())
