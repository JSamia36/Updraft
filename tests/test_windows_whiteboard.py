"""Tests for Updraft Board interactive chalkboard/whiteboard commands,
safety gating, wire serialization, prompt pedagogy, and mode routing."""
from __future__ import annotations

import asyncio
import json
from io import BytesIO

import pytest
from PIL import Image

from freefall import instant
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import build_context, system_prompt
from freefall.commands import (
    COORD_VERBS,
    GUIDE_VERBS,
    MUTATING,
    NORM1000,
    SHOW_VERBS,
    VERBS,
    WB_COLORS,
    WB_MAX_PLOT_POINTS,
    WB_MAX_TITLE_CHARS,
    WB_SIZES,
    WB_VERBS,
    Command,
    LineParser,
    Rejected,
    format_command,
    grid_to_frame,
    parse_line,
    wb_wire_args,
)
from freefall.types import DisplayGeometry, Frame
from freefall.config import Config
from freefall.decide.fake import FakeDecider
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import SafetyGate
from freefall.server.session import HEADER, Session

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
    coordinate_space: str = "norm1000",
    frame_size: tuple[int, int] = (1920, 1080),
):
    ws = _FakeWS()
    cfg = Config(
        provider="fake:demo",
        decider="local",
        confirmations=True,
        coordinate_space=coordinate_space,
    )
    s = Session(cfg, ws=ws)
    s.modes = set(ALL_MODES)
    s.mode = mode
    s.consent = drive_consent
    s.auto_mode = auto_mode
    buf = BytesIO()
    Image.new("RGB", frame_size, "black").save(buf, "JPEG")
    s.media(HEADER.pack(1, 0.5, 1) + buf.getvalue())
    return s, ws


# ------------------------------------------------------------------ verb sets & Command defaults
def test_wb_verb_membership_and_command_defaults():
    expected = {
        "wb_open",
        "wb_clarify",
        "wb_clear",
        "wb_text",
        "wb_ellipse",
        "wb_box",
        "wb_arrow",
        "wb_line",
        "wb_plot",
        "wb_graph",
    }
    assert WB_VERBS == expected
    assert WB_VERBS <= VERBS
    assert WB_VERBS <= SHOW_VERBS
    assert WB_VERBS <= GUIDE_VERBS
    assert not (WB_VERBS & MUTATING)
    assert not (WB_VERBS & COORD_VERBS)

    # Optional fields on Command keep safe defaults so existing callers never break
    legacy = Command("click", {"x": 10, "y": 20, "button": "left", "count": 1}, "click 10 20")
    assert legacy.color == ""
    assert legacy.size == ""
    assert legacy.curved is False
    assert legacy.points == ()


# ------------------------------------------------------------------ parsing all 8 wb_* verbs
def test_parse_all_wb_verbs_and_optional_args():
    # 1. wb_open
    c_open = parse_line('wb_open "Sample Population"')
    assert isinstance(c_open, Command)
    assert c_open.verb == "wb_open"
    assert c_open.args == {"text": "Sample Population"}
    assert wb_wire_args(c_open) == {"text": "Sample Population"}
    # Unquoted title also accepted
    c_open_unq = parse_line("wb_open IPv4 Subnetting /26")
    assert isinstance(c_open_unq, Command) and c_open_unq.args == {"text": "IPv4 Subnetting /26"}

    # 1b. wb_clarify
    c_clarify = parse_line('wb_clarify "Why 256 - 248?"')
    assert isinstance(c_clarify, Command)
    assert c_clarify.verb == "wb_clarify"
    assert c_clarify.args == {"text": "Why 256 - 248?"}
    assert format_command(c_clarify) == 'wb_clarify "Why 256 - 248?"'
    assert wb_wire_args(c_clarify) == {"text": "Why 256 - 248?"}
    c_clarify_unq = parse_line("wb_clarify: Binary place values")
    assert isinstance(c_clarify_unq, Command)
    assert c_clarify_unq.args == {"text": "Binary place values"}
    assert c_clarify_unq.raw == 'wb_clarify "Binary place values"'

    # 2. wb_clear
    c_clear = parse_line("wb_clear")
    assert isinstance(c_clear, Command)
    assert c_clear.verb == "wb_clear"
    assert c_clear.args == {}
    assert wb_wire_args(c_clear) == {}

    # 3. wb_text (full, defaults, size-only, all colors & sizes)
    c_txt = parse_line('wb_text 60 40 "Sample Population" cyan xl')
    assert isinstance(c_txt, Command)
    assert c_txt.verb == "wb_text"
    assert c_txt.args == {"x": 60, "y": 40, "text": "Sample Population", "color": "cyan", "size": "xl"}
    assert c_txt.color == "cyan" and c_txt.size == "xl"
    assert wb_wire_args(c_txt) == c_txt.args

    c_txt_def = parse_line('wb_text 120 200 "y = 2x + 3"')
    assert isinstance(c_txt_def, Command)
    assert c_txt_def.args == {"x": 120, "y": 200, "text": "y = 2x + 3", "color": "white", "size": "md"}
    assert c_txt_def.color == "white" and c_txt_def.size == "md"

    c_txt_sz = parse_line('wb_text 120 200 "Header" lg')
    assert isinstance(c_txt_sz, Command)
    assert c_txt_sz.args["color"] == "white" and c_txt_sz.args["size"] == "lg"

    for color in WB_COLORS:
        for size in WB_SIZES:
            c = parse_line(f'wb_text 10 20 "hi" {color} {size}')
            assert isinstance(c, Command) and c.color == color and c.size == size

    # 4. wb_ellipse
    c_ell = parse_line('wb_ellipse 350 280 220 140 cyan "150m Men"')
    assert isinstance(c_ell, Command)
    assert c_ell.verb == "wb_ellipse"
    assert c_ell.args == {"x": 350, "y": 280, "rx": 220, "ry": 140, "color": "cyan", "text": "150m Men"}
    assert c_ell.color == "cyan"
    assert wb_wire_args(c_ell) == c_ell.args

    c_ell_min = parse_line("wb_ellipse 500 300 100 80")
    assert isinstance(c_ell_min, Command)
    assert c_ell_min.args == {"x": 500, "y": 300, "rx": 100, "ry": 80, "color": "white", "text": ""}

    c_ell_lbl = parse_line('wb_ellipse 500 300 100 80 "Population Set"')
    assert isinstance(c_ell_lbl, Command)
    assert c_ell_lbl.args["color"] == "white" and c_ell_lbl.args["text"] == "Population Set"

    # 5. wb_box
    c_box = parse_line('wb_box 120 440 360 90 yellow "Answer: 62 usable hosts"')
    assert isinstance(c_box, Command)
    assert c_box.verb == "wb_box"
    assert c_box.args == {
        "x": 120,
        "y": 440,
        "w": 360,
        "h": 90,
        "color": "yellow",
        "text": "Answer: 62 usable hosts",
    }
    assert c_box.color == "yellow"
    assert wb_wire_args(c_box) == c_box.args

    c_box_min = parse_line("wb_box 10 20 100 50 green")
    assert isinstance(c_box_min, Command)
    assert c_box_min.args == {"x": 10, "y": 20, "w": 100, "h": 50, "color": "green", "text": ""}

    # 6. wb_arrow (curved, straight, defaults, swapped order)
    c_arr = parse_line('wb_arrow 420 310 680 240 green curved "Random sample (n=50)"')
    assert isinstance(c_arr, Command)
    assert c_arr.verb == "wb_arrow"
    assert c_arr.args == {
        "x1": 420,
        "y1": 310,
        "x2": 680,
        "y2": 240,
        "color": "green",
        "curved": True,
        "text": "Random sample (n=50)",
    }
    assert c_arr.color == "green" and c_arr.curved is True
    assert wb_wire_args(c_arr) == c_arr.args

    c_arr_st = parse_line('wb_arrow 100 100 300 100 orange straight "Step 2"')
    assert isinstance(c_arr_st, Command)
    assert c_arr_st.args["curved"] is False and c_arr_st.curved is False and c_arr_st.args["color"] == "orange"

    c_arr_min = parse_line("wb_arrow 10 20 300 400")
    assert isinstance(c_arr_min, Command)
    assert c_arr_min.args == {
        "x1": 10,
        "y1": 20,
        "x2": 300,
        "y2": 400,
        "color": "white",
        "curved": False,
        "text": "",
    }

    c_arr_swap = parse_line('wb_arrow 10 20 300 400 curved pink "Flow"')
    assert isinstance(c_arr_swap, Command)
    assert c_arr_swap.args["color"] == "pink" and c_arr_swap.args["curved"] is True and c_arr_swap.args["text"] == "Flow"

    # 7. wb_line
    c_line = parse_line("wb_line 80 320 920 320 white")
    assert isinstance(c_line, Command)
    assert c_line.verb == "wb_line"
    assert c_line.args == {"x1": 80, "y1": 320, "x2": 920, "y2": 320, "color": "white"}
    assert c_line.color == "white"
    assert wb_wire_args(c_line) == c_line.args

    c_line_def = parse_line("wb_line 0 0 1000 600")
    assert isinstance(c_line_def, Command) and c_line_def.args["color"] == "white"

    # 8. wb_plot
    c_plot = parse_line('wb_plot "100,450; 250,320; 400,200; 550,150; 700,220" cyan "y = -x^2 + 4"')
    assert isinstance(c_plot, Command)
    assert c_plot.verb == "wb_plot"
    assert c_plot.points == ((100, 450), (250, 320), (400, 200), (550, 150), (700, 220))
    assert c_plot.color == "cyan"
    assert c_plot.args == {
        "points": [[100, 450], [250, 320], [400, 200], [550, 150], [700, 220]],
        "color": "cyan",
        "text": "y = -x^2 + 4",
    }
    assert wb_wire_args(c_plot) == c_plot.args

    c_plot_min = parse_line('wb_plot "0,600;1000,0"')
    assert isinstance(c_plot_min, Command)
    assert c_plot_min.args == {"points": [[0, 600], [1000, 0]], "color": "white", "text": ""}

    # Exactly 64 points is allowed
    pts64 = ";".join(f"{i * 15},{i * 9}" for i in range(WB_MAX_PLOT_POINTS))
    c_plot64 = parse_line(f'wb_plot "{pts64}" green')
    assert isinstance(c_plot64, Command) and len(c_plot64.points) == WB_MAX_PLOT_POINTS

    # Function-call syntax & tiny screenshot bounds do NOT reject valid 1000x600 wb_* coords
    c_fn = parse_line('wb_ellipse(850, 500, 120, 80, blue, "Small Frame OK")', width=128, height=96)
    assert isinstance(c_fn, Command)
    assert c_fn.args == {"x": 850, "y": 500, "rx": 120, "ry": 80, "color": "blue", "text": "Small Frame OK"}


@pytest.mark.parametrize(
    "bad_line",
    [
        'wb_open ""',
        'wb_open "unterminated',
        "wb_open",
        'wb_clarify ""',
        'wb_clarify "unterminated',
        "wb_clarify",
        f'wb_clarify "{"x" * (WB_MAX_TITLE_CHARS + 1)}"',
        "wb_clear extra",
        'wb_text 100 100 ""',
        "wb_text 100 100 unquoted",
        'wb_text 1001 100 "out of x"',
        'wb_text 100 601 "out of y"',
        'wb_text -1 100 "negative"',
        'wb_text 100 100 "bad color" magenta',
        'wb_text 100 100 "bad size" huge',
        'wb_text 100 100 "dup color" cyan green',
        'wb_text 100 100 "unterminated',
        "wb_ellipse 500 300 0 80",
        "wb_ellipse 500 300 80 -5",
        "wb_ellipse 1001 300 80 80",
        "wb_ellipse 500 601 80 80",
        "wb_ellipse 500 300 80",
        "wb_ellipse 500 300 80 80 purple",
        "wb_box 100 100 0 50",
        "wb_box 100 100 50 0",
        "wb_box 100 700 50 50",
        "wb_box 100 100 50 50 neon",
        "wb_arrow 100 100 100 100 cyan",
        "wb_arrow 100 100 1001 200 cyan",
        "wb_arrow 100 100 200 601 cyan",
        "wb_arrow 100 100 200 200 zigzag",
        "wb_arrow 100 100 200 200 curved straight",
        "wb_line 50 50 50 50",
        "wb_line 0 0 500 601",
        "wb_line 0 0 500 500 rainbow",
        'wb_line 0 0 500 500 "quoted"',
        'wb_plot "100,200"',
        'wb_plot "100,200;bad"',
        'wb_plot "100,200;1001,300"',
        'wb_plot "100,200;500,601"',
        "wb_plot 100,200;300,400",
        'wb_plot "' + ";".join(f"{i * 10},100" for i in range(WB_MAX_PLOT_POINTS + 1)) + '"',
    ],
)
def test_malformed_wb_commands_rejected_safely(bad_line):
    parsed = parse_line(bad_line, width=1920, height=1080)
    assert isinstance(parsed, Rejected), f"Expected Rejected for {bad_line!r}, got {parsed!r}"


def test_norm1000_does_not_mangle_wb_coordinates():
    parser = LineParser(width=1920, height=1080, space=NORM1000)
    script = (
        'wb_open "Sample Population"\n'
        'wb_clarify "Why 256 - 248?"\n'
        'wb_text 60 40 "Sample Population" cyan xl\n'
        'wb_ellipse 350 280 220 140 cyan "150m Men"\n'
        'wb_box 620 420 300 90 yellow "Mean = 5 ft 9 in"\n'
        'wb_arrow 420 310 680 240 green curved "Random sample"\n'
        "wb_line 80 560 920 560 white\n"
        'wb_plot "100,450;400,200;700,220" pink "Curve"\n'
        "wb_clear\n"
        "circle 500 500 100\n"
    )
    cmds = parser.feed(script) + parser.flush()
    assert all(isinstance(c, Command) for c in cmds)
    by_verb = {c.verb: c for c in cmds}

    # Every wb_* coordinate stays in its exact 1000x600 blackboard space!
    assert by_verb["wb_text"].args == {"x": 60, "y": 40, "text": "Sample Population", "color": "cyan", "size": "xl"}
    assert by_verb["wb_ellipse"].args == {"x": 350, "y": 280, "rx": 220, "ry": 140, "color": "cyan", "text": "150m Men"}
    assert by_verb["wb_box"].args == {"x": 620, "y": 420, "w": 300, "h": 90, "color": "yellow", "text": "Mean = 5 ft 9 in"}
    assert by_verb["wb_arrow"].args == {
        "x1": 420,
        "y1": 310,
        "x2": 680,
        "y2": 240,
        "color": "green",
        "curved": True,
        "text": "Random sample",
    }
    assert by_verb["wb_line"].args == {"x1": 80, "y1": 560, "x2": 920, "y2": 560, "color": "white"}
    assert by_verb["wb_plot"].args == {"points": [[100, 450], [400, 200], [700, 220]], "color": "pink", "text": "Curve"}
    assert by_verb["wb_clarify"].args == {"text": "Why 256 - 248?"}
    assert grid_to_frame(by_verb["wb_clarify"], 1920, 1080) is by_verb["wb_clarify"]
    assert grid_to_frame(by_verb["wb_ellipse"], 1920, 1080) is by_verb["wb_ellipse"]

    # Meanwhile normal screen overlay ink (`circle`) STILL scales to 1920x1080 as expected!
    assert by_verb["circle"].args["x"] == 960 and by_verb["circle"].args["y"] == 540


# ------------------------------------------------------------------ SafetyGate across all modes
@pytest.mark.parametrize(
    "live, mode, confirmations",
    [
        (False, "mutating", True),  # dry-run
        (True, "mutating", True),   # drive / background / guide live
        (True, "off", True),
        (True, "mutating", False),
    ],
)
def test_safety_gate_allows_all_wb_verbs_unconditionally(live, mode, confirmations):
    wb_lines = [
        'wb_open "rm -rf / sudo delete payment"',  # even scary words in a lesson title never block/confirm
        'wb_clarify "rm -rf / sudo delete payment"',
        "wb_clear",
        'wb_text 50 50 "delete password send payment" red xl',
        'wb_ellipse 350 280 200 120 cyan "Population"',
        'wb_box 100 400 300 80 yellow "Final Answer"',
        'wb_arrow 350 280 700 260 green curved "Sample"',
        "wb_line 50 300 950 300 white",
        'wb_plot "100,400;500,150;900,400" orange "Bell Curve"',
    ]
    # Worst-case decider that scores maximum risk (4/4) on anything risk-checked
    decider = FakeDecider({"risk": 4})

    async def never_confirm(cmd, verdict):
        raise AssertionError(f"SafetyGate must never ask confirmation for {cmd.verb}")

    gate = SafetyGate(
        decider,
        live=live,
        mode=mode,
        confirmations=confirmations,
        confirm=never_confirm,
    )

    async def run():
        for line in wb_lines:
            cmd = parse_line(line)
            assert isinstance(cmd, Command)
            assert gate.needs_risk_check(cmd) is False
            v = await gate.check(cmd, context="delete everything and pay now")
            assert v.action == "allow", (line, v)
        assert decider.calls == []

    asyncio.run(run())


# ------------------------------------------------------------------ End-to-end Session Khan Academy lesson
def test_session_end_to_end_khan_academy_lesson_wire_payloads_norm1000(monkeypatch):
    lesson_script = "\n".join(
        [
            'wb_open "Sample Population"',
            'say "Let us compare a whole population with a random sample."',
            'wb_text 60 35 "Sample Population" cyan xl',
            'wb_ellipse 350 290 220 140 cyan "150m Men"',
            'say "Now we draw a smaller random sample of 50 men from inside that population."',
            'wb_ellipse 420 310 55 45 green "n=50"',
            'wb_arrow 475 310 690 250 green curved "Random sample"',
            'wb_text 700 220 "Sample mean x-bar" green lg',
            'say "Finally, the sample mean estimates the population mean."',
            "wb_line 690 270 930 270 white",
            'wb_box 650 340 290 95 yellow "x-bar estimates mu"',
            'wb_plot "680,520;760,460;840,480;920,440" orange "Trend"',
            "wb_clear",
        ]
    ) + "\n"

    planner = FakeProvider(script=[lesson_script])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            coordinate_space="norm1000",
            frame_size=(1920, 1080),
        )
        await s.start("Open a whiteboard and explain sample population like Khan Academy")

        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1 and routed[0]["data"]["mode"] == "guide"

        cmds: list[dict] = []
        seen_ids: set[str] = set()
        for _ in range(200):
            for ev in ws.sent:
                if ev["type"] == "computer.commands":
                    for item in ev["data"]["cmds"]:
                        if item["cmd_id"] not in seen_ids:
                            seen_ids.add(item["cmd_id"])
                            cmds.append(item)
                            s.resolve(item["cmd_id"], dict(cmd_id=item["cmd_id"], ok=True, at=1.0))
            if s.job.done():
                break
            await asyncio.sleep(0.01)

        await asyncio.wait_for(s.job, 3)

        # Zero mutating actions recorded, zero confirmation requests
        assert s.acted == []
        assert not [e for e in ws.sent if e["type"] == "confirm.request"]

        # All say events emitted
        says = [e["data"]["text"] for e in ws.sent if e["type"] == "say"]
        assert len(says) == 3
        assert "whole population" in says[0]

        # Verify exact wire payloads for every wb_* command (unscaled 1000x600 even under norm1000!)
        wb_cmds = [c for c in cmds if c.get("verb") in WB_VERBS]
        assert [c["verb"] for c in wb_cmds] == [
            "wb_open",
            "wb_text",
            "wb_ellipse",
            "wb_ellipse",
            "wb_arrow",
            "wb_text",
            "wb_line",
            "wb_box",
            "wb_plot",
            "wb_clear",
        ]
        # No display target scaling attached to any wb_* command
        assert all("target" not in c for c in wb_cmds)
        assert all(c["mode"] == "guide" for c in wb_cmds)

        assert wb_cmds[0]["args"] == {"text": "Sample Population"}
        assert wb_cmds[1]["args"] == {
            "x": 60,
            "y": 35,
            "text": "Sample Population",
            "color": "cyan",
            "size": "xl",
        }
        assert wb_cmds[2]["args"] == {
            "x": 350,
            "y": 290,
            "rx": 220,
            "ry": 140,
            "color": "cyan",
            "text": "150m Men",
        }
        assert wb_cmds[3]["args"] == {
            "x": 420,
            "y": 310,
            "rx": 55,
            "ry": 45,
            "color": "green",
            "text": "n=50",
        }
        assert wb_cmds[4]["args"] == {
            "x1": 475,
            "y1": 310,
            "x2": 690,
            "y2": 250,
            "color": "green",
            "curved": True,
            "text": "Random sample",
        }
        assert wb_cmds[5]["args"] == {
            "x": 700,
            "y": 220,
            "text": "Sample mean x-bar",
            "color": "green",
            "size": "lg",
        }
        assert wb_cmds[6]["args"] == {
            "x1": 690,
            "y1": 270,
            "x2": 930,
            "y2": 270,
            "color": "white",
        }
        assert wb_cmds[7]["args"] == {
            "x": 650,
            "y": 340,
            "w": 290,
            "h": 95,
            "color": "yellow",
            "text": "x-bar estimates mu",
        }
        assert wb_cmds[8]["args"] == {
            "points": [[680, 520], [760, 460], [840, 480], [920, 440]],
            "color": "orange",
            "text": "Trend",
        }
        assert wb_cmds[9]["args"] == {}

    asyncio.run(run())


# ------------------------------------------------------------------ mode_router & instant safety
@pytest.mark.parametrize(
    "prompt",
    [
        "open a whiteboard and explain IPv4 subnetting",
        "open whiteboard",
        "open the blackboard",
        "Open a blackboard and explain population vs sample",
        "draw it on a blackboard",
        "sketch this on the whiteboard and label the parts",
        "solve this step by step like Khan Academy",
        "explain calculus derivatives like Khan Academy",
        "solve 2x + 5 = 13 step by step",
        "work through 192.168.10.0/26 step by step",
        "break down Bayes theorem visually",
        "Can you open a whiteboard and walk me through binary subnetting?",
        "Could you draw this on a blackboard and add labels?",
        "use the whiteboard to explain probability",
    ],
)
def test_mode_router_routes_whiteboard_and_khan_academy_prompts_to_guide(prompt):
    # Must NEVER match instant `open` app launcher
    assert instant.match(prompt) is None
    mode, reason = route_mode(
        prompt,
        frontmost_app="Google Chrome",
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == "guide", f"{prompt!r} routed to {(mode, reason)!r} instead of guide"


def test_prompts_include_blackboard_commands_and_drive_say_before_done():
    guide_p = system_prompt("norm1000", guide=True)
    for verb in (
        "wb_open",
        "wb_clarify",
        "wb_clear",
        "wb_text",
        "wb_ellipse",
        "wb_box",
        "wb_arrow",
        "wb_line",
        "wb_plot",
    ):
        assert verb in guide_p, f"{verb} missing from guide system prompt"
    assert "1000x600" in guide_p
    assert "Updraft Board" in guide_p
    assert "Interactive Chalkboard" in guide_p
    assert "Step Clarification" in guide_p
    assert "Do NOT call wb_open or restart from Step 1!" in guide_p
    assert "4 to 6" in guide_p
    assert "Khan Academy" not in guide_p

    drive_p = system_prompt("pixels", guide=False)
    assert 'Always emit say "clear concise answer" BEFORE done "summary"' in drive_p


# ------------------------------------------------------------------ Step Clarification: board_context & routing
def test_build_context_renders_board_context_and_clarification_mode():
    buf = BytesIO()
    Image.new("RGB", (640, 360), "black").save(buf, "JPEG")
    frame = Frame(
        buf.getvalue(),
        640,
        360,
        1.0,
        display=DisplayGeometry(1, 0, 0, 1920, 1080, 1.0),
    )

    # Omitted, None, or inactive -> no visual tutor block
    for inactive in (None, {}, {"active": False, "title": "Old Lesson", "step_index": 1, "step_total": 3}):
        ctx = build_context(
            task="explain this",
            frame=frame,
            turn=1,
            max_turns=4,
            held="none",
            confirmed=[],
            feedback=[],
            guide=True,
            board_context=inactive,
        )
        assert "Active visual tutor step:" not in ctx
        assert "Clarification mode:" not in ctx

    # Active non-clarifying step renders step header, narration, and board notes
    ctx_active = build_context(
        task="why 256?",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        guide=True,
        board_context={
            "active": True,
            "kind": "board",
            "title": "Subnetting 65.109.92.5/21",
            "step_index": 2,
            "step_total": 5,
            "step_narration": "The third octet is where the subnet changes. Subtract its mask value from 256 to get your block size.",
            "step_drawings": ["Block size = 256 - 248 = 8"],
            "clarifying": False,
        },
    )
    assert 'Active visual tutor step: Step 2 of 5 ("Subnetting 65.109.92.5/21")' in ctx_active
    assert (
        "Current step explanation: The third octet is where the subnet changes. "
        "Subtract its mask value from 256 to get your block size."
    ) in ctx_active
    assert "Current step board notes: Block size = 256 - 248 = 8" in ctx_active
    assert "Clarification mode:" not in ctx_active

    # Clarifying flag appends explicit clarification mode instruction
    ctx_clarify = build_context(
        task="where did 248 come from?",
        frame=frame,
        turn=1,
        max_turns=4,
        held="none",
        confirmed=[],
        feedback=[],
        guide=True,
        board_context={
            "active": True,
            "kind": "board",
            "title": "Subnetting 65.109.92.5/21",
            "step_index": 2,
            "step_total": 5,
            "step_narration": "Subtract the mask octet from 256.",
            "step_drawings": ["Mask = 255.255.248.0", "Block size = 256 - 248 = 8"],
            "clarifying": True,
        },
    )
    assert "Current step board notes: Mask = 255.255.248.0 | Block size = 256 - 248 = 8" in ctx_clarify
    assert (
        "Clarification mode: the user paused on this exact step to ask a clarifying question — "
        "explain ONLY what confused them without restarting the whole lesson."
    ) in ctx_clarify


def test_session_client_state_board_context_validation_sanitization_and_clearing():
    async def run():
        s, _ws = _make_session()
        valid_ctx = {
            "active": True,
            "kind": "board",
            "title": "  Subnetting\t65.109.92.5/21\n",
            "step_index": 2,
            "step_total": 5,
            "step_narration": "Line 1\nLine 2\x00with control char",
            "step_drawings": [f"Note {i}\ttext" for i in range(12)],
            "clarifying": True,
        }
        await s.receive(json.dumps({"type": "client.state", "data": {"held": [], "board_context": valid_ctx}}))
        stored = s.state["board_context"]
        assert stored["active"] is True
        assert stored["kind"] == "board"
        assert stored["title"] == "Subnetting 65.109.92.5/21"
        assert stored["step_index"] == 2
        assert stored["step_total"] == 5
        assert stored["step_narration"] == "Line 1 Line 2 with control char"
        assert len(stored["step_drawings"]) == 8
        assert stored["step_drawings"][0] == "Note 0 text"
        assert stored["clarifying"] is True

        # SessionBrain exposes board_context() and does NOT leak raw board_context JSON in state_hint
        b = s.brain(planning=False)
        assert b.board_context() == stored
        assert not any("board_context" in h for h in b.hints)

        # Total character budget stays <= 1200 even with huge strings
        oversized = {
            "active": True,
            "kind": "guide",
            "title": "T" * 500,
            "step_index": 1,
            "step_total": 3,
            "step_narration": "N" * 1000,
            "step_drawings": ["D" * 300 for _ in range(10)],
            "clarifying": False,
        }
        await s.receive(json.dumps({"type": "client.state", "data": {"held": [], "board_context": oversized}}))
        capped = s.state["board_context"]
        total_chars = (
            len(capped["title"])
            + len(capped["step_narration"])
            + sum(len(d) for d in capped["step_drawings"])
        )
        assert total_chars <= 1200
        assert len(capped["step_drawings"]) <= 8

        # Malformed payloads raise ValueError without corrupting existing valid board_context
        for bad in (
            "not-a-dict",
            123,
            {"active": "yes"},
            {"active": True, "kind": "unknown"},
            {"active": True, "step_index": -1},
            {"active": True, "step_index": True},
            {"active": True, "step_total": "5"},
            {"active": True, "title": 99},
            {"active": True, "step_narration": ["list"]},
            {"active": True, "step_drawings": "not-a-list"},
            {"active": True, "step_drawings": [42]},
            {"active": True, "clarifying": "true"},
        ):
            with pytest.raises(ValueError):
                await s.receive(json.dumps({"type": "client.state", "data": {"held": [], "board_context": bad}}))
        assert s.state["board_context"] == capped

        # active=False clears board_context
        await s.receive(
            json.dumps({"type": "client.state", "data": {"held": [], "board_context": {"active": False}}})
        )
        assert "board_context" not in s.state
        assert s.brain(planning=False).board_context() is None

        # Restore then clear via null
        await s.receive(json.dumps({"type": "client.state", "data": {"held": [], "board_context": valid_ctx}}))
        assert "board_context" in s.state
        await s.receive(json.dumps({"type": "client.state", "data": {"held": [], "board_context": None}}))
        assert "board_context" not in s.state

    asyncio.run(run())


def test_session_end_to_end_step_clarification_emits_wb_clarify(monkeypatch):
    clarify_script = "\n".join(
        [
            'wb_clarify "Why 256 - 248?"',
            'say "248 comes from adding the five network bits in the third octet: 128 + 64 + 32 + 16 + 8 equals 248."',
            'wb_text 80 120 "128 + 64 + 32 + 16 + 8 = 248" cyan lg',
            'wb_text 80 220 "256 total values - 248 = block size 8" yellow lg',
        ]
    ) + "\n"

    planner = FakeProvider(script=[clarify_script])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="dry-run",
            auto_mode=True,
            drive_consent=True,
            coordinate_space="norm1000",
            frame_size=(1920, 1080),
        )
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "held": [],
                        "frontmost_app": "Google Chrome",
                        "board_context": {
                            "active": True,
                            "kind": "board",
                            "title": "Subnetting 65.109.92.5/21",
                            "step_index": 2,
                            "step_total": 5,
                            "step_narration": (
                                "The third octet is where the subnet changes. "
                                "Subtract its mask value from 256 to get your block size."
                            ),
                            "step_drawings": ["Block size = 256 - 248 = 8"],
                            "clarifying": True,
                        },
                    },
                }
            )
        )

        await s.start("where did 248 come from?")

        routed = [e for e in ws.sent if e["type"] == "mode.routed"]
        assert len(routed) == 1 and routed[0]["data"]["mode"] == "guide"

        cmds: list[dict] = []
        seen_ids: set[str] = set()
        for _ in range(200):
            for ev in ws.sent:
                if ev["type"] == "computer.commands":
                    for item in ev["data"]["cmds"]:
                        if item["cmd_id"] not in seen_ids:
                            seen_ids.add(item["cmd_id"])
                            cmds.append(item)
                            s.resolve(item["cmd_id"], dict(cmd_id=item["cmd_id"], ok=True, at=1.0))
            if s.job.done():
                break
            await asyncio.sleep(0.01)

        await asyncio.wait_for(s.job, 3)

        # Planner prompt received exact Active visual tutor step + Clarification mode context
        assert len(planner.calls) == 1
        ctx_sent = planner.calls[0]["messages"][1].content
        assert 'Active visual tutor step: Step 2 of 5 ("Subnetting 65.109.92.5/21")' in ctx_sent
        assert "Current step explanation: The third octet is where the subnet changes." in ctx_sent
        assert "Current step board notes: Block size = 256 - 248 = 8" in ctx_sent
        assert "Clarification mode:" in ctx_sent

        # Zero mutating actions, zero confirmations, resting mode restored
        assert s.acted == []
        assert not [e for e in ws.sent if e["type"] == "confirm.request"]
        assert s.mode == "dry-run"

        # Wire payloads: wb_clarify + 2 unscaled wb_text commands, no target, plus say event
        says = [e["data"]["text"] for e in ws.sent if e["type"] == "say"]
        assert len(says) == 1 and "128 + 64 + 32 + 16 + 8" in says[0]

        wb_cmds = [c for c in cmds if c.get("verb") in WB_VERBS]
        assert [c["verb"] for c in wb_cmds] == ["wb_clarify", "wb_text", "wb_text"]
        assert all("target" not in c for c in wb_cmds)
        assert all(c["mode"] == "guide" for c in wb_cmds)
        assert wb_cmds[0]["args"] == {"text": "Why 256 - 248?"}
        assert wb_cmds[1]["args"] == {
            "x": 80,
            "y": 120,
            "text": "128 + 64 + 32 + 16 + 8 = 248",
            "color": "cyan",
            "size": "lg",
        }
        assert wb_cmds[2]["args"] == {
            "x": 80,
            "y": 220,
            "text": "256 total values - 248 = block size 8",
            "color": "yellow",
            "size": "lg",
        }

    asyncio.run(run())


@pytest.mark.parametrize(
    "prompt",
    [
        "clarify step 2",
        "Clarify step 2 please",
        "why 256?",
        "why 256",
        "where did 248 come from?",
        "where did 248 come from",
        "break this down slower",
        "Break down this step slower and simpler.",
        "break it down slower",
        "explain that simpler",
        "Explain why we do this step in more detail.",
        "explain step 2 slower",
        "give me an example",
        "give me a quick example",
        "show an example",
        "show me an example",
        "Show a quick concrete example of this step.",
        "make this simpler",
        "Can you make this simpler?",
        "Can you give me an example?",
        "Can you show an example?",
        "Could you break this down slower?",
        "simplify step 2",
        "slow down",
        "go slower",
        "walk through an example",
        "work through a quick example",
    ],
)
def test_mode_router_routes_step_clarification_phrases_to_guide(prompt):
    assert instant.match(prompt) is None
    assert instant.match_walkthrough(prompt) is None
    mode, reason = route_mode(
        prompt,
        frontmost_app="Google Chrome",
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == "guide", f"{prompt!r} routed to {(mode, reason)!r} instead of guide"
