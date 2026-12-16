"""Comprehensive tests for Multi-Monitor Brain Awareness & Autonomous switch_display."""
from __future__ import annotations

import asyncio
import json
from io import BytesIO

import pytest
from PIL import Image

from freefall.act.events import HeldState
from freefall.act.executor import ExecResult
from freefall.brain import Brain, BrainConfig
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import GUIDE_PROMPT, SYSTEM_PROMPT, build_context, system_prompt
from freefall.capture.ring import FrameRing
from freefall.clock import SessionClock
from freefall.commands import (
    COORD_VERBS,
    GUIDE_VERBS,
    MUTATING,
    NORM1000,
    Command,
    LineParser,
    Rejected,
    parse_line,
)
from freefall.config import Config
from freefall.decide.fake import FakeDecider
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import CHECK_VERBS, SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.server.dispatch import WireSink
from freefall.server.session import HEADER, Session
from freefall.types import DisplayGeometry, Frame

ALL_MODES = {"dry-run", "background", "drive", "guide"}

TWO_DISPLAYS_WIRE = [
    {
        "id": 1,
        "label": "Monitor 1 (Right, Primary)",
        "position": "Right",
        "width": 1920,
        "height": 1080,
        "capturing": True,
        "apps": ["chrome"],
    },
    {
        "id": 2,
        "label": "Monitor 2 (Left)",
        "position": "Left",
        "width": 1920,
        "height": 1080,
        "capturing": False,
        "apps": ["Code", "WindowsTerminal"],
    },
]


def _make_jpeg(color: str, size: tuple[int, int] = (640, 360)) -> bytes:
    buf = BytesIO()
    Image.new("RGB", size, color).save(buf, "JPEG")
    return buf.getvalue()


class _RecordingProvider(FakeProvider):
    """FakeProvider that also records the exact Frame objects passed on each turn."""

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.recorded_images: list[list[Frame]] = []

    async def stream(self, messages, images=None, max_tokens=200):
        self.recorded_images.append(list(images or ()))
        async for chunk in super().stream(messages, images=images, max_tokens=max_tokens):
            yield chunk


# ------------------------------------------------------------------ 1. Command grammar & safety
def test_switch_display_valid_parsing():
    for n in (0, 1, 2, 16):
        cmd = parse_line(f"switch_display {n}")
        assert isinstance(cmd, Command), f"expected Command for {n}, got {cmd!r}"
        assert cmd.verb == "switch_display"
        assert cmd.args == {"display": n}
        assert cmd.raw == f"switch_display {n}"

    # Lenient markdown / bullet / parens formatting normalizes to canonical wire line.
    for raw, expected in [
        ("- switch_display 2", 2),
        ("1. switch_display 0", 0),
        ("`switch_display 1`", 1),
        ("switch_display(2)", 2),
        ("switch_display 02", 2),
    ]:
        cmd = parse_line(raw)
        assert isinstance(cmd, Command), (raw, cmd)
        assert cmd.verb == "switch_display"
        assert cmd.args == {"display": expected}
        assert cmd.raw == f"switch_display {expected}"


@pytest.mark.parametrize(
    "bad_line",
    [
        "switch_display",
        "switch_display -1",
        "switch_display -99",
        "switch_display 17",
        "switch_display 999999999999999999",
        "switch_display abc",
        "switch_display left",
        "switch_display 1.5",
        "switch_display 1 2",
    ],
)
def test_switch_display_invalid_args_rejected(bad_line):
    res = parse_line(bad_line)
    assert isinstance(res, Rejected), f"expected Rejected for {bad_line!r}, got {res!r}"
    assert "switch_display" in res.reason


def test_switch_display_not_scaled_in_norm1000():
    parser = LineParser(width=1920, height=1080, space=NORM1000)
    out = parser.feed("switch_display 2\nswitch_display 0\n")
    assert len(out) == 2
    assert all(isinstance(c, Command) and c.verb == "switch_display" for c in out)
    assert [c.args["display"] for c in out] == [2, 0]
    assert [c.raw for c in out] == ["switch_display 2", "switch_display 0"]


def test_switch_display_classification_and_safety():
    assert "switch_display" in GUIDE_VERBS
    assert "switch_display" not in MUTATING
    assert "switch_display" not in CHECK_VERBS
    assert "switch_display" not in COORD_VERBS

    # Even in live mode with confirmations=True and a max-risk decider,
    # switch_display is non-mutating, read-only, and NEVER prompts.
    prompted = []

    async def never_confirm(cmd, verdict):
        prompted.append(cmd.raw)
        return False

    gate = SafetyGate(
        FakeDecider({"risk": 4}),
        live=True,
        confirm=never_confirm,
        confirmations=True,
    )
    cmd = parse_line("switch_display 2")
    assert isinstance(cmd, Command)
    assert gate.needs_risk_check(cmd) is False
    verdict = asyncio.run(gate.check(cmd, Frame(_make_jpeg("white"), 640, 360, 0.1), "Task: check code"))
    assert verdict.action == "allow"
    assert prompted == []


# ------------------------------------------------------------------ 2. Prompt & context rendering
def test_prompts_document_switch_display_and_multimon_rule():
    for prompt in (
        SYSTEM_PROMPT,
        GUIDE_PROMPT,
        system_prompt(guide=False),
        system_prompt(guide=True),
        system_prompt(NORM1000, guide=True),
    ):
        assert "switch_display N" in prompt
        assert "switch_display 0" in prompt
        assert "do NOT say it isn't on screen before checking the other monitor" in prompt


def test_build_context_renders_displays_info_and_stays_backwards_compatible():
    frame = Frame(
        _make_jpeg("white"),
        1920,
        1080,
        1.0,
        display=DisplayGeometry(1, 0, 0, 1920, 1080, 1.0),
    )

    # Backwards-compatible when omitted, None, empty, or single monitor.
    ctx_default = build_context(
        task="explain this code", frame=frame, turn=1, max_turns=4, held="none", confirmed=[], feedback=[]
    )
    assert "Displays:" not in ctx_default

    for single_or_empty in (None, [], [TWO_DISPLAYS_WIRE[0]]):
        ctx = build_context(
            task="explain this code",
            frame=frame,
            turn=1,
            max_turns=4,
            held="none",
            confirmed=[],
            feedback=[],
            displays_info=single_or_empty,
        )
        assert "Displays:" not in ctx

    # Exact format for 2 side-by-side monitors (wire schema from ProtocolClient.cs).
    ctx_multi = build_context(
        task="explain this code",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        displays_info=TWO_DISPLAYS_WIRE,
        guide=True,
    )
    expected_line = (
        "Displays: Monitor 1 (Right, Primary, 1920x1080, capturing): chrome"
        " | Monitor 2 (Left, 1920x1080): Code, WindowsTerminal"
    )
    assert expected_line in ctx_multi

    # Also works cleanly with explicit primary=True and no label, and no duplicate Primary tag.
    ctx_alt = build_context(
        task="explain this code",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        displays_info=[
            {
                "id": 1,
                "position": "Right, Primary",
                "primary": True,
                "width": 1920,
                "height": 1080,
                "capturing": True,
                "apps": ["chrome"],
            },
            {
                "id": 2,
                "position": "Left",
                "primary": False,
                "width": 1920,
                "height": 1080,
                "capturing": False,
                "apps": [],
            },
        ],
    )
    assert (
        "Displays: Monitor 1 (Right, Primary, 1920x1080, capturing): chrome"
        " | Monitor 2 (Left, 1920x1080)"
    ) in ctx_alt


# ------------------------------------------------------------------ 3. WireSink + Brain Guide multi-turn
class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


def test_wire_sink_allows_switch_display_in_guide_mode():
    async def run():
        ws = _FakeWS()
        cfg = Config(provider="fake:demo", decider="local", confirmations=True)
        s = Session(cfg, ws=ws)
        s.modes = set(ALL_MODES)
        s.mode = "guide"
        s.cmd_id = "c_000000000001"
        f = Frame(_make_jpeg("blue"), 640, 360, 0.1)
        f.seq = 5
        s.ring.push(f, seq=5)

        sink = WireSink(s, scripted=False)
        cmd = parse_line("switch_display 2")
        assert isinstance(cmd, Command)

        async def ack_client():
            for _ in range(50):
                await asyncio.sleep(0.005)
                cmd_events = [m for m in ws.sent if m["type"] == "computer.commands"]
                if cmd_events:
                    cid = cmd_events[-1]["data"]["cmds"][0]["cmd_id"]
                    s.resolve(cid, {"cmd_id": cid, "ok": True})
                    return

        ack_task = asyncio.create_task(ack_client())
        res = await sink.execute(cmd, f)
        await ack_task

        assert res.error is None
        assert s.acted == []  # non-mutating: not recorded as an acting command
        cmd_events = [m for m in ws.sent if m["type"] == "computer.commands"]
        assert len(cmd_events) == 1
        item = cmd_events[0]["data"]["cmds"][0]
        assert item["line"] == "switch_display 2"
        assert item["mode"] == "guide"

    asyncio.run(run())


class _SwitchingRecorder:
    """Test CommandSink that records commands and pushes a fresh monitor frame asynchronously on switch_display."""

    def __init__(self, ring: FrameRing, clock: SessionClock, displays_ref: list[dict], delay_s: float = 0.025):
        self.held = HeldState()
        self.killswitch = KillSwitch()
        self.ring = ring
        self.clock = clock
        self.displays_ref = displays_ref
        self.delay_s = delay_s
        self.seen: list[str] = []
        self.pushed_jpegs: dict[int, bytes] = {
            0: _make_jpeg("purple", (1280, 360)),
            1: _make_jpeg("blue", (640, 360)),
            2: _make_jpeg("green", (640, 360)),
        }
        self._bg_tasks: list[asyncio.Task] = []

    async def execute(self, cmd: Command, frame: Frame | None) -> ExecResult:
        self.seen.append(cmd.raw)
        if cmd.verb == "switch_display":
            target = cmd.args["display"]

            async def push_fresh():
                await asyncio.sleep(self.delay_s)
                for d in self.displays_ref:
                    d["capturing"] = target == 0 or d["id"] == target
                jpeg = self.pushed_jpegs.get(target, _make_jpeg("yellow"))
                w, h = (1280, 360) if target == 0 else (640, 360)
                self.ring.push(
                    Frame(
                        jpeg,
                        w,
                        h,
                        self.clock.now(),
                        changed=True,
                        display=DisplayGeometry(target, -1920 if target in (0, 2) else 0, 0, w, h, 1.0),
                    )
                )

            self._bg_tasks.append(asyncio.create_task(push_fresh()))
        return ExecResult(cmd, posted_t=self.clock.now())

    def release_all(self):
        return []


def test_guide_mode_continues_after_switch_display_and_waits_for_fresh_frame():
    async def run():
        clock = SessionClock()
        ring = FrameRing(8)
        frame1_jpeg = _make_jpeg("blue")
        ring.push(
            Frame(
                frame1_jpeg,
                640,
                360,
                clock.now(),
                display=DisplayGeometry(1, 0, 0, 1920, 1080, 1.0),
            ),
            seq=10,
        )
        displays = [dict(d) for d in TWO_DISPLAYS_WIRE]
        rec = _SwitchingRecorder(ring, clock, displays, delay_s=0.03)
        provider = _RecordingProvider(
            script=[
                'say "Let me check Monitor 2 where VS Code is open."\nswitch_display 2\n',
                'say "This function sorts the items in place."\nhighlight 100 120 300 28\n',
            ]
        )
        brain = Brain(
            provider=provider,
            decider=None,
            ring=ring,
            executor=rec,
            gate=SafetyGate(None),
            clock=clock,
            printer=lambda _: None,
            config=BrainConfig(guide=True, dry_run=False, max_turns=4, app_response_timeout_s=1.0),
            displays_info=displays,
        )

        # Keep Brain.displays_info reading the live mutated list so Turn 2 sees updated capturing state.
        brain.displays_info = lambda: [dict(d) for d in displays]

        result = await brain.run("explain the code on my left monitor")
        assert result.status == "done"
        assert result.turns == 2
        assert rec.seen == [
            'say "Let me check Monitor 2 where VS Code is open."',
            "switch_display 2",
            'say "This function sorts the items in place."',
            "highlight 100 120 300 28",
        ]
        assert len(provider.calls) == 2

        # Turn 1 saw Monitor 1 (blue) and Displays line showing Monitor 1 capturing, Monitor 2 with Code.
        turn1_ctx = provider.calls[0]["messages"][1].content
        assert "Monitor 1 (Right, Primary, 1920x1080, capturing): chrome" in turn1_ctx
        assert "Monitor 2 (Left, 1920x1080): Code, WindowsTerminal" in turn1_ctx
        assert provider.recorded_images[0][0].jpeg == frame1_jpeg

        # Turn 2 waited for Monitor 2's fresh frame (green, seq=11) before planning!
        turn2_ctx = provider.calls[1]["messages"][1].content
        assert provider.recorded_images[1][0].jpeg == rec.pushed_jpegs[2]
        assert provider.recorded_images[1][0].seq == 11
        assert "Switched capture to Monitor 2" in turn2_ctx
        assert "Monitor 2 (Left, 1920x1080, capturing): Code, WindowsTerminal" in turn2_ctx

    asyncio.run(run())


def test_guide_mode_switch_display_0_all_monitors_combined():
    async def run():
        clock = SessionClock()
        ring = FrameRing(8)
        ring.push(Frame(_make_jpeg("blue"), 640, 360, clock.now()), seq=1)
        displays = [dict(d) for d in TWO_DISPLAYS_WIRE]
        rec = _SwitchingRecorder(ring, clock, displays, delay_s=0.02)
        provider = _RecordingProvider(
            script=[
                "switch_display 0\n",
                'say "Chrome is on the right monitor and VS Code is on the left monitor."\n',
            ]
        )
        brain = Brain(
            provider=provider,
            decider=None,
            ring=ring,
            executor=rec,
            gate=SafetyGate(None),
            clock=clock,
            printer=lambda _: None,
            config=BrainConfig(guide=True, dry_run=False, max_turns=3, app_response_timeout_s=1.0),
            displays_info=displays,
        )
        result = await brain.run("compare what is on both monitors")
        assert result.status == "done"
        assert result.turns == 2
        assert provider.recorded_images[1][0].jpeg == rec.pushed_jpegs[0]
        assert "all monitors combined" in provider.calls[1]["messages"][1].content

    asyncio.run(run())


def test_drive_mode_waits_for_fresh_frame_after_switch_display():
    async def run():
        clock = SessionClock()
        ring = FrameRing(8)
        ring.push(Frame(_make_jpeg("blue"), 640, 360, clock.now()), seq=3)
        displays = [dict(d) for d in TWO_DISPLAYS_WIRE]
        rec = _SwitchingRecorder(ring, clock, displays, delay_s=0.025)
        provider = _RecordingProvider(
            script=[
                "switch_display 2\n",
                'done "Switched to Monitor 2 and verified code"\n',
            ]
        )
        brain = Brain(
            provider=provider,
            decider=FakeDecider({"risk": 0, "step_done": 0.95}),
            ring=ring,
            executor=rec,
            gate=SafetyGate(FakeDecider({"risk": 0})),
            clock=clock,
            printer=lambda _: None,
            config=BrainConfig(guide=False, dry_run=False, max_turns=3, app_response_timeout_s=1.0),
            displays_info=displays,
        )
        result = await brain.run("check monitor 2 and verify")
        assert result.status == "done"
        assert result.turns == 2
        assert provider.recorded_images[1][0].jpeg == rec.pushed_jpegs[2]
        assert provider.recorded_images[1][0].seq == 4

    asyncio.run(run())


# ------------------------------------------------------------------ 4. Session client.state & end-to-end
def test_session_client_state_displays_info_validation_and_bounds():
    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local"), ws=ws)
        s.modes = set(ALL_MODES)

        # Valid 2-monitor payload.
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {"held": [], "displays_info": TWO_DISPLAYS_WIRE},
                }
            )
        )
        assert len(s.state["displays_info"]) == 2
        assert s.state["displays_info"][0]["id"] == 1
        assert s.state["displays_info"][1]["apps"] == ["Code", "WindowsTerminal"]

        # > 8 entries safely bounded to max 8.
        twelve = [
            {
                "id": i,
                "label": f"Monitor {i}",
                "position": "Right",
                "width": 1920,
                "height": 1080,
                "capturing": i == 1,
                "apps": [f"app{i}"],
            }
            for i in range(1, 13)
        ]
        await s.receive(
            json.dumps({"type": "client.state", "data": {"held": [], "displays_info": twelve}})
        )
        assert len(s.state["displays_info"]) == 8
        assert [d["id"] for d in s.state["displays_info"]] == list(range(1, 9))

        # None clears to [].
        await s.receive(
            json.dumps({"type": "client.state", "data": {"held": [], "displays_info": None}})
        )
        assert s.state["displays_info"] == []

        # Restore valid state before checking malformed payloads do not corrupt state.
        await s.receive(
            json.dumps({"type": "client.state", "data": {"held": [], "displays_info": TWO_DISPLAYS_WIRE}})
        )

        malformed_payloads = [
            "not-a-list",
            123,
            [123],
            [{"id": "1"}],
            [{"id": True}],
            [{"id": -1}],
            [{"id": 1, "label": 42}],
            [{"id": 1, "position": 99}],
            [{"id": 1, "width": -100}],
            [{"id": 1, "height": 0}],
            [{"id": 1, "capturing": "yes"}],
            [{"id": 1, "apps": "chrome"}],
        ]
        for bad in malformed_payloads:
            with pytest.raises(ValueError):
                await s.receive(
                    json.dumps({"type": "client.state", "data": {"held": [], "displays_info": bad}})
                )
        # Previous valid displays_info remains intact after rejected payloads.
        assert len(s.state["displays_info"]) == 2

    asyncio.run(run())


@pytest.mark.parametrize(
    "prompt, expected_mode",
    [
        ("explain the code on my left monitor", "guide"),
        ("what is on my right monitor?", "guide"),
        ("check monitor 2", "guide"),
        ("look at both monitors", "guide"),
        ("compare the windows on all monitors", "guide"),
        ("fix the syntax error on my left monitor", "drive"),
    ],
)
def test_mode_router_preserved_for_monitor_phrases(prompt, expected_mode):
    mode, _ = route_mode(
        prompt,
        frontmost_app="chrome",
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == expected_mode


def test_session_end_to_end_auto_mode_guide_switch_display(monkeypatch):
    """Full Session + SessionBrain + WireSink flow:
    1. client.state supplies displays_info (Chrome on Mon 1 capturing, Code on Mon 2).
    2. User asks 'explain the code on my left monitor' in auto_mode -> routes to guide.
    3. Turn 1 receives Displays line, emits switch_display 2.
    4. Simulated client acks switch_display 2 and pushes Monitor 2's fresh frame + client.state.
    5. Turn 2 sees Monitor 2's fresh frame and emits say + highlight -> task finishes done!
    """
    planner = _RecordingProvider(
        script=[
            "switch_display 2\n",
            'say "The loop on line 12 iterates over displays."\nhighlight 40 80 300 24\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        ws = _FakeWS()
        cfg = Config(provider="fake:demo", decider="local", confirmations=True, app_response_timeout_s=1.0)
        s = Session(cfg, ws=ws)
        s.modes = set(ALL_MODES)
        s.mode = "guide"
        s.consent = True
        s.auto_mode = True

        # Initial frame #1 from Monitor 1 (Chrome).
        mon1_jpeg = _make_jpeg("blue")
        mon2_jpeg = _make_jpeg("green")
        s.media(HEADER.pack(1, 0.5, 1) + mon1_jpeg)
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "held": [],
                        "frontmost_app": "chrome",
                        "displays_info": TWO_DISPLAYS_WIRE,
                    },
                }
            )
        )

        # Verify SessionBrain reads displays_info and does not leak raw displays_info JSON into state_hint.
        preview_brain = s.brain(planning=False)
        assert preview_brain.displays_info() == s.state["displays_info"]
        assert not any("displays_info" in h for h in preview_brain.hints)

        # Simulated client loop responding to computer.commands.
        received_lines: list[str] = []

        async def client_driver():
            handled = 0
            for _ in range(200):
                await asyncio.sleep(0.01)
                cmd_msgs = [m for m in ws.sent if m["type"] == "computer.commands"]
                while handled < len(cmd_msgs):
                    item = cmd_msgs[handled]["data"]["cmds"][0]
                    handled += 1
                    received_lines.append(item["line"])
                    s.resolve(item["cmd_id"], {"cmd_id": item["cmd_id"], "ok": True})
                    if item["line"] == "switch_display 2":
                        # Client switches capture to Monitor 2 and pushes fresh frame #2 + updated state.
                        await asyncio.sleep(0.02)
                        s.media(HEADER.pack(1, 1.0, 2) + mon2_jpeg)
                        updated_displays = [
                            {**TWO_DISPLAYS_WIRE[0], "capturing": False},
                            {**TWO_DISPLAYS_WIRE[1], "capturing": True},
                        ]
                        await s.receive(
                            json.dumps(
                                {
                                    "type": "client.state",
                                    "data": {
                                        "held": [],
                                        "frontmost_app": "Code",
                                        "displays_info": updated_displays,
                                    },
                                }
                            )
                        )
                if s.job is not None and s.job.done():
                    return

        driver = asyncio.create_task(client_driver())
        await s.start("explain the code on my left monitor")
        await asyncio.wait_for(s.job, 5.0)
        await asyncio.wait_for(driver, 2.0)

        # Mode router routed to guide.
        routed = [m for m in ws.sent if m["type"] == "mode.routed"]
        assert routed and routed[-1]["data"]["mode"] == "guide"

        # Client received switch_display 2, say, and highlight — all non-mutating.
        assert received_lines == [
            "switch_display 2",
            'say "The loop on line 12 iterates over displays."',
            "highlight 40 80 300 24",
        ]
        assert s.acted == []
        assert len(planner.calls) == 2

        # Turn 1 saw Monitor 1 + Displays line; Turn 2 saw Monitor 2's fresh frame!
        assert (
            "Displays: Monitor 1 (Right, Primary, 1920x1080, capturing): chrome"
            " | Monitor 2 (Left, 1920x1080): Code, WindowsTerminal"
        ) in planner.calls[0]["messages"][1].content
        assert planner.recorded_images[0][0].jpeg == mon1_jpeg
        assert planner.recorded_images[1][0].jpeg == mon2_jpeg
        assert "Switched capture to Monitor 2" in planner.calls[1]["messages"][1].content

    asyncio.run(run())


def test_drive_mode_switch_display_stays_thinking_and_resets_label_on_turn_2(monkeypatch):
    """Regression: switch_display must not arm Working/takeover, and Turn 2+ must reset label to Thinking."""
    async def run():
        ws = _FakeWS()
        cfg = Config(provider="fake:demo", decider="local", confirmations=False, app_response_timeout_s=0.5)
        s = Session(cfg, ws=ws)
        await s.create(
            {
                "modes": ["dry-run", "guide", "background", "drive"],
                "mode": "drive",
                "drive_consent": True,
                "auto_mode": False,
                "displays": [
                    {"id": 5, "origin": [-1920, 0], "size": [1920, 1080], "scale": 1.0},
                    {"id": 6, "origin": [0, 0], "size": [1920, 1080], "scale": 1.0},
                ],
            }
        )
        mon5_jpeg = _make_jpeg("navy", (640, 360))
        mon6_jpeg = _make_jpeg("darkgreen", (640, 360))
        mon6_after = _make_jpeg("olive", (640, 360))
        s.media(HEADER.pack(1, 0.1, 1) + mon5_jpeg)

        planner = _RecordingProvider(
            script=[
                "switch_display 6\n",
                'click 200 180\n',
                'say "Formatted the spreadsheet."\ndone "Formatted spreadsheet"\n',
            ]
        )
        monkeypatch.setattr("freefall.server.session.get_provider", lambda spec, c: planner)
        monkeypatch.setattr("freefall.server.session.scripted", lambda spec: False)

        # Record the session status label at the start of every planner turn.
        labels_at_turn_start: list[str] = []
        orig_stream = planner.stream

        async def tracking_stream(messages, images=(), max_tokens=200):
            labels_at_turn_start.append(s.status)
            async for chunk in orig_stream(messages, images=images, max_tokens=max_tokens):
                yield chunk

        planner.stream = tracking_stream

        async def client_driver():
            handled = 0
            seq = 1
            for _ in range(300):
                await asyncio.sleep(0.01)
                cmd_msgs = [m for m in ws.sent if m["type"] == "computer.commands"]
                while handled < len(cmd_msgs):
                    item = cmd_msgs[handled]["data"]["cmds"][0]
                    handled += 1
                    if item["line"] == "switch_display 6":
                        # Mirror the client pushing the fresh Monitor 6 frame BEFORE acking.
                        seq += 1
                        s.media(HEADER.pack(1, 1.0, seq) + mon6_jpeg)
                        s.resolve(item["cmd_id"], {"cmd_id": item["cmd_id"], "ok": True})
                    elif item["line"].startswith("click "):
                        s.resolve(item["cmd_id"], {"cmd_id": item["cmd_id"], "ok": True})
                        seq += 1
                        s.media(HEADER.pack(1, 2.0, seq) + mon6_after)
                    else:
                        s.resolve(item["cmd_id"], {"cmd_id": item["cmd_id"], "ok": True})
                if s.job is not None and s.job.done():
                    return

        driver = asyncio.create_task(client_driver())
        await s.start("Can we improve the design more?")
        await asyncio.wait_for(s.job, 5.0)
        await asyncio.wait_for(driver, 2.0)

        # Every single planner turn (Turn 1, Turn 2 after switch_display, Turn 3 after click)
        # must start in "Thinking", never stuck in "Working"!
        assert labels_at_turn_start == ["Thinking", "Thinking", "Thinking"]
        assert len(planner.calls) == 3
        assert planner.recorded_images[1][0].jpeg == mon6_jpeg

        # Verify label transitions: Thinking -> Working (on click) -> Thinking (Turn 3) -> Listening.
        labels = [m["data"]["label"] for m in ws.sent if m["type"] == "computer.label.updated"]
        assert labels[1:] == ["Thinking", "Working", "Thinking", "Listening"]

    asyncio.run(run())


def test_nack_records_stop_reason_note(monkeypatch):
    """computer.input.nack must record the stop scope in task notes so stops are never silent."""
    async def run():
        ws = _FakeWS()
        cfg = Config(provider="fake:demo", decider="local", confirmations=False)
        s = Session(cfg, ws=ws)
        await s.create(
            {
                "modes": ["dry-run", "guide", "drive"],
                "mode": "drive",
                "drive_consent": True,
                "displays": [{"id": 1, "origin": [0, 0], "size": [1920, 1080], "scale": 1.0}],
            }
        )
        s.media(HEADER.pack(1, 0.1, 1) + _make_jpeg("navy", (320, 180)))

        class _SlowProvider:
            name = "slow:test"
            coordinate_space = "pixels"
            timing = None

            async def stream(self, messages, images=(), max_tokens=200):
                await asyncio.sleep(5.0)
                yield 'done "never"\n'

        monkeypatch.setattr("freefall.server.session.get_provider", lambda spec, c: _SlowProvider())
        monkeypatch.setattr("freefall.server.session.scripted", lambda spec: False)

        await s.start("improve the design more")
        await asyncio.sleep(0.05)
        await s.receive(json.dumps({"type": "computer.input.nack", "data": {"scope": "user-input"}}))

        task_events = [m for m in ws.sent if m["type"] == "task.updated"]
        assert task_events
        last = task_events[-1]["data"]
        assert last["state"] == "stopped"
        assert "Stopped (user-input)" in last["notes"]

    asyncio.run(run())
