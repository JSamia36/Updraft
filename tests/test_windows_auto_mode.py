"""Comprehensive tests for Smart Auto Mode intent router and Session integration."""
from __future__ import annotations

import asyncio
import json
import sys
import time
from io import BytesIO

import pytest
from PIL import Image

from freefall.brain.app_profiles import profile_for_app, profiles_for_prompt
from freefall.brain.loop import Brain, BrainConfig
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import build_context, system_prompt
from freefall.act.executor import Executor
from freefall.act.quartz import DryRunBackend
from freefall.capture.ring import FrameRing
from freefall.clock import SessionClock
from freefall.commands import (
    GUIDE_VERBS,
    MUTATING,
    STRING_VERBS,
    VERBS,
    Command,
    Rejected,
    parse_line,
)
from freefall.config import Config
from freefall.decide.fake import FakeDecider
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.server.session import HEADER, Session
from freefall.types import DisplayGeometry, Frame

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


# ------------------------------------------------------------------ DevTools, polite '?' & do-it-yourself routing
@pytest.mark.parametrize(
    "prompt, frontmost_app, expected_mode",
    [
        # Active DevTools / DOM / Console / Network inspection -> drive
        ("Open DevTools with F12 and inspect the Message Center heading", "Google Chrome", "drive"),
        ("inspect the Message Center heading in DevTools", "Google Chrome", "drive"),
        ("check the browser console", "Google Chrome", "drive"),
        ("check the network tab", "Google Chrome", "drive"),
        ("inspect element on the heading", "Google Chrome", "drive"),
        ("check the CSS rules", "Google Chrome", "drive"),
        ("inspect the DOM", "Google Chrome", "drive"),
        # Polite action questions ending with '?' -> drive
        ("Can you open DevTools and inspect the Message Center heading?", "Google Chrome", "drive"),
        ("Could you press F12 and check the heading?", "Google Chrome", "drive"),
        ("Can you fix this?", "Code.exe", "drive"),
        ("Can you just do that?", "Google Chrome", "drive"),
        ("Can you just do it?", "Google Chrome", "drive"),
        ("Can you check the browser console?", "Google Chrome", "drive"),
        ("Could you inspect the Message Center heading in DevTools?", "Google Chrome", "drive"),
        ("Would you click the submit button?", "Google Chrome", "drive"),
        ("Will you save the file?", "Code.exe", "drive"),
        ("Can you find the bug and fix it?", "Code.exe", "drive"),
        ("Hey Freefall, can you open DevTools and inspect the heading?", "Google Chrome", "drive"),
        # Direct follow-up "do it yourself" phrases -> drive
        ("do it", "Google Chrome", "drive"),
        ("just do it", "Google Chrome", "drive"),
        ("go ahead", "Google Chrome", "drive"),
        ("go ahead and do it", "Google Chrome", "drive"),
        ("go ahead and check it", "Google Chrome", "drive"),
        ("can you just do it", "Google Chrome", "drive"),
        ("you check it", "Google Chrome", "drive"),
        ("inspect it yourself", "Google Chrome", "drive"),
        # Pure questions / explanations ending with '?' MUST stay guide!
        ("Can you explain this code?", "Code.exe", "guide"),
        ("Could you tell me why this failed?", "Code.exe", "guide"),
        ("Can you explain what DevTools is?", "Google Chrome", "guide"),
        ("Can you explain how to open DevTools?", "Google Chrome", "guide"),
        ("Can you show me where to click?", "Google Chrome", "guide"),
        ("Can you review this diff?", "Code.exe", "guide"),
        ("Can you summarize this pull request?", "Google Chrome", "guide"),
        ("Can you find bugs in this file?", "Code.exe", "guide"),
        ("What is DevTools?", "Google Chrome", "guide"),
        ("How do I open DevTools?", "Google Chrome", "guide"),
        ("How do I check the browser console?", "Google Chrome", "guide"),
        ("Why is the Message Center heading misaligned?", "Google Chrome", "guide"),
        ("do it?", "Google Chrome", "guide"),
        # Dry-run / preview polite questions still respect dry-run
        ("Can you preview clicking submit?", "Google Chrome", "dry-run"),
        ("Could you do a dry run of opening DevTools?", "Google Chrome", "dry-run"),
    ],
)
def test_route_mode_devtools_polite_questions_and_direct_delegation(prompt, frontmost_app, expected_mode):
    mode, reason = route_mode(
        prompt,
        frontmost_app=frontmost_app,
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == expected_mode, f"{prompt!r} (app={frontmost_app!r}) -> {(mode, reason)!r}"
    assert isinstance(reason, str) and reason.strip()


# ------------------------------------------------------------------ Browser DevTools mastery & anti-delegation prompt
def test_browser_profile_devtools_and_prompt_mentions():
    prof = profile_for_app("chrome.exe")
    assert prof is not None
    assert "ctrl+shift+c" in prof
    assert "Element Picker" in prof
    assert "f12" in prof
    assert "ctrl+shift+i" in prof
    assert "ctrl+shift+j" in prof
    assert "ctrl+shift+p" in prof
    assert "Never tell the user to open DevTools" in prof

    for phrase in (
        "open devtools and inspect the heading",
        "check dev tools styles",
        "inspect element on the button",
        "why is flexbox wrapping here",
        "confirm which css rule overrides alignment",
        "check the css grid track size",
        "inspect the DOM hierarchy",
    ):
        matched = profiles_for_prompt(phrase, exclude_app="Code.exe")
        assert any("Web Browser" in p for p in matched), f"{phrase!r} did not inject browser profile"

    # Must not false-positive on words containing "dom" as substring
    assert profiles_for_prompt("random kingdom domain freedom") == []


def test_system_prompt_anti_delegation_and_auto_escalate_gating():
    drive_prompt = system_prompt("pixels", guide=False)
    assert "Act directly" in drive_prompt
    assert "NEVER ask the user to press a key, open DevTools" in drive_prompt
    assert "escalate_drive" not in drive_prompt

    # Explicit Guide mode (auto_escalate=False): NEVER includes escalate_drive
    locked_guide_prompt = system_prompt("pixels", guide=True, auto_escalate=False)
    assert "escalate_drive" not in locked_guide_prompt

    # Auto mode Guide with Drive consent (auto_escalate=True): includes escalate_drive
    auto_guide_prompt = system_prompt("pixels", guide=True, auto_escalate=True)
    assert 'escalate_drive "short plan"' in auto_guide_prompt
    assert "DO NOT tell the user to press F12 or inspect it manually" in auto_guide_prompt

    # build_context mirrors auto_escalate gating
    buf = BytesIO()
    Image.new("RGB", (640, 360), "white").save(buf, "JPEG")
    frame = Frame(buf.getvalue(), 640, 360, 1.0, seq=1, display=DisplayGeometry(1, 0, 0, 640, 360, 1.0))
    ctx_locked = build_context(
        task="why is this misaligned?",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        guide=True,
        auto_escalate=False,
    )
    assert "escalate_drive" not in ctx_locked
    assert "The user does the steps." in ctx_locked

    ctx_auto = build_context(
        task="why is this misaligned?",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        guide=True,
        auto_escalate=True,
    )
    assert "escalate_drive" in ctx_auto
    assert "The user does the steps." not in ctx_auto


# ------------------------------------------------------------------ escalate_drive command & SafetyGate
def test_escalate_drive_command_parsing_and_safety_gate():
    assert "escalate_drive" in VERBS
    assert "escalate_drive" in STRING_VERBS
    assert "escalate_drive" not in MUTATING
    assert "escalate_drive" not in GUIDE_VERBS

    cmd = parse_line('escalate_drive "Open DevTools with F12 and inspect Message Center heading"')
    assert isinstance(cmd, Command)
    assert cmd.verb == "escalate_drive"
    assert cmd.args == {"text": "Open DevTools with F12 and inspect Message Center heading"}

    # Unterminated quote rejected cleanly
    bad = parse_line('escalate_drive "cut off')
    assert isinstance(bad, Rejected) and "unterminated" in bad.reason

    # SafetyGate NEVER requires confirmation for escalate_drive, even with worst-case risk decider
    confirm_called = []

    async def fail_confirm(c, v):
        confirm_called.append(c.raw)
        return False

    gate = SafetyGate(
        FakeDecider({"risk": 4}),
        live=True,
        confirm=fail_confirm,
        confirmations=True,
    )
    verdict = asyncio.run(gate.check(cmd, None, "Task: delete payment and inspect DevTools"))
    assert verdict.action == "allow"
    assert confirm_called == []


# ------------------------------------------------------------------ Mid-turn Auto Guide -> Drive escalation
async def _ack_all(s: Session, ws: _FakeWS) -> list[dict]:
    seen = set()
    cmds = []
    for _ in range(150):
        for ev in ws.sent:
            if ev["type"] == "computer.commands":
                for c in ev["data"]["cmds"]:
                    if c["cmd_id"] not in seen:
                        seen.add(c["cmd_id"])
                        cmds.append(c)
                        s.resolve(c["cmd_id"], dict(cmd_id=c["cmd_id"], ok=True, at=1.0))
        if s.job is not None and s.job.done():
            break
        await asyncio.sleep(0.01)
    if s.job is not None:
        await asyncio.wait_for(s.job, 2)
    return cmds


def test_session_auto_mode_mid_turn_escalate_drive_inspects_devtools_and_restores_mode(monkeypatch):
    # Turn 1 (Guide, auto_escalate=True): model emits escalate_drive instead of telling user to press F12
    # Turn 2 (Drive): model presses ctrl+shift+c and clicks the heading
    # Turn 3 (Drive): model reports the confirmed CSS rule and finishes
    planner = FakeProvider(
        script=[
            'escalate_drive "Open DevTools and inspect the Message Center heading"\n',
            "press ctrl+shift+c\nclick 320 120\n",
            'say "Confirmed in DevTools: .msg-heading has margin-left: 24px."\n'
            'done "Confirmed CSS rule in DevTools"\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        # Resting mode is "dry-run" so we verify Auto routed Guide -> escalated Drive -> restored "dry-run".
        s, ws = _make_session(
            mode="dry-run",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="Google Chrome",
            provider="openai:test",
            confirmations=True,
        )
        await s.start("Why is the Message Center heading misaligned?")
        cmds = await _ack_all(s, ws)

        # Two mode.routed events: initial Guide route, then mid-turn Drive escalation!
        routed = [e["data"] for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 2
        assert routed[0] == {"mode": "guide", "reason": "explanation / question"}
        assert routed[1]["mode"] == "drive"
        assert routed[1]["reason"].startswith("escalated: ")
        assert "Message Center heading" in routed[1]["reason"]

        # Turn 1 system prompt exposed escalate_drive; Turn 2 switched to full Drive prompt with feedback!
        assert len(planner.calls) == 3
        turn1_sys = planner.calls[0]["messages"][0].content
        turn2_sys = planner.calls[1]["messages"][0].content
        turn2_ctx = planner.calls[1]["messages"][1].content
        assert "escalate_drive" in turn1_sys
        assert "Act directly" in turn2_sys
        assert "escalate_drive" not in turn2_sys
        assert "Escalated to Drive mode to:" in turn2_ctx

        # Wire commands: escalate_drive itself was NOT sent to the client, while ctrl+shift+c & click WERE in drive mode
        assert not any(c["line"].startswith("escalate_drive") for c in cmds)
        drive_lines = [c["line"] for c in cmds if c["mode"] == "drive"]
        assert "press ctrl+shift+c" in drive_lines
        assert "click 320 120 left" in drive_lines or "click 320 120" in drive_lines
        assert any(verb == "press" for _, verb, _ in s.acted)
        assert any(verb == "click" for _, verb, _ in s.acted)
        assert not any(ev["type"] == "confirm.request" for ev in ws.sent)

        # Resting mode restored cleanly after task completes!
        assert s.mode == "dry-run"
        assert s.recent_history and s.recent_history[-1][0] == "drive"

    asyncio.run(run())


def test_escalate_drive_one_shot_cap_never_loops():
    clock = SessionClock()
    ring = FrameRing()
    buf = BytesIO()
    Image.new("RGB", (640, 360), "white").save(buf, "JPEG")
    ring.push(Frame(buf.getvalue(), 640, 360, clock.now(), seq=1, display=DisplayGeometry(1, 0, 0, 640, 360, 1.0)))
    ks = KillSwitch()
    # Turn 1 escalates; Turn 2 redundantly emits escalate_drive again + acts + finishes.
    provider = FakeProvider(
        script=[
            'escalate_drive "inspect heading"\n',
            'escalate_drive "inspect again"\npress ctrl+shift+c\ndone "checked"\n',
        ],
        chunk=64,
        delay_s=0.0,
    )
    decider = FakeDecider({"risk": 0, "step_done": 0.9})
    brain = Brain(
        provider=provider,
        decider=decider,
        ring=ring,
        executor=Executor(DryRunBackend(), clock, ks),
        gate=SafetyGate(decider, mode="mutating", live=False),
        clock=clock,
        killswitch=ks,
        config=BrainConfig(
            max_turns=4,
            dry_run=False,
            guide=True,
            auto_escalate=True,
            app_response_timeout_s=0.02,
            early_done_threshold=None,
            verify_done=False,
        ),
        printer=lambda _m: None,
    )
    res = asyncio.run(brain.run("why is heading offset?"))
    assert res.status == "done"
    assert brain._escalated is True
    assert any("escalated to Drive" in c for c in brain.confirmed)
    assert any("ignored: already in Drive mode" in c for c in brain.confirmed)
    # Even if guide were flipped back on, one-shot cap prevents a second escalation!
    brain.cfg.guide = True
    assert brain._can_escalate_drive() is False
    assert brain.refuses(parse_line('escalate_drive "second try"')) is True


@pytest.mark.parametrize(
    "auto_mode, drive_consent",
    [
        (False, True),   # Explicit locked Guide mode MUST NEVER escalate!
        (True, False),   # Auto mode without drive_consent MUST NEVER escalate!
    ],
)
def test_escalate_drive_strictly_refused_in_locked_guide_and_without_consent(
    monkeypatch, auto_mode, drive_consent
):
    # Rogue model attempts escalate_drive + press ctrl+shift+c on Turn 1; Turn 2 answers in Guide.
    planner = FakeProvider(
        script=[
            'escalate_drive "open DevTools"\npress ctrl+shift+c\n',
            'say "Check the margin rule in DevTools."\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=auto_mode,
            drive_consent=drive_consent,
            frontmost_app="Google Chrome",
            provider="openai:test",
        )
        await s.start("Why is the Message Center heading misaligned?")
        cmds = await _ack_all(s, ws)

        # Turn 1 system prompt MUST NOT expose escalate_drive
        assert "escalate_drive" not in planner.calls[0]["messages"][0].content
        # No Drive escalation occurred; zero acting commands ever reached the client
        assert s.acted == []
        assert not any(c["mode"] == "drive" for c in cmds)
        assert not any(c["line"].startswith("press ") for c in cmds)
        routed = [e["data"] for e in ws.sent if e["type"] == "mode.routed"]
        assert not any(r["mode"] == "drive" for r in routed)
        # Mode remained Guide throughout and after!
        assert s.mode == "guide"

    asyncio.run(run())


@pytest.mark.parametrize(
    "prompt, frontmost_app, expected_mode",
    [
        ("This spreadsheet is hard to read, could you fix it for me?", "EXCEL", "drive"),
        ("Ok its better but still a bit difficult. Can we improve the design more?", "EXCEL", "drive"),
        ("Could we make the headers stand out more?", "EXCEL", "drive"),
        ("This table is messy, can you clean it up?", "EXCEL", "drive"),
        ("Can you help me make this document look nicer?", "WINWORD", "drive"),
        ("The font is too small, could you format this sheet?", "EXCEL", "drive"),
        ("This spreadsheet is hard to read, can you explain it?", "EXCEL", "guide"),
        ("Can we see why this formula failed?", "EXCEL", "guide"),
        ("Can you help me understand this formula?", "EXCEL", "guide"),
    ],
)
def test_trailing_polite_action_and_help_me_routing(prompt, frontmost_app, expected_mode):
    mode, _reason = route_mode(
        prompt,
        frontmost_app=frontmost_app,
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == expected_mode
