"""Comprehensive tests for Updraft v0.3.0 Python Brain & Capability upgrades:
1. Free Built-In Neural TTS (edge-tts + LRU cache + Starlette/TCP POST /v1/tts & GET /v1/tts/voices)
2. Safe AST-based Math Graphing (math_graph.py, wb_graph, dispatch.py expansion, quiz pedagogy, mode_router)
3. Zero-Latency Windows Power Commands (window mgmt + Dev/Browser shortcuts + SafetyGate)
4. 8-Turn Cross-Turn Memory carrying DevTools done/notes findings into "fix it for me" follow-ups
"""
from __future__ import annotations

import asyncio
import json
import math
import sys
import time
from contextlib import asynccontextmanager
from io import BytesIO

import httpx
import pytest
from PIL import Image
from starlette.testclient import TestClient

from freefall import instant, server
from freefall.audio.neural_tts import (
    DEFAULT_NEURAL_VOICE,
    MAX_TTS_TEXT_CHARS,
    NEURAL_VOICES,
    NeuralTtsService,
    NeuralTtsUnavailable,
    normalize_voice,
    rate_to_edge_str,
    sanitize_tts_text,
)
from freefall.brain.math_graph import (
    MathExprError,
    build_graph_commands,
    compile_math_expr,
    eval_math_expr,
    expand_wb_graph,
    preprocess_math_expr,
    validate_math_expr,
)
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import system_prompt
from freefall.commands import (
    COORD_VERBS,
    GUIDE_VERBS,
    MUTATING,
    NORM1000,
    SHOW_VERBS,
    WB_VERBS,
    Command,
    LineParser,
    Rejected,
    format_command,
    parse_line,
    wb_wire_args,
)
from freefall.config import Config
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import SafetyGate
from freefall.server import create_http_app, handle_tts_http
from freefall.server.session import HEADER, RECENT_HISTORY, Session

ALL_MODES = {"dry-run", "background", "drive", "guide"}


def _is_valid_mp3(data: bytes) -> bool:
    if len(data) < 128:
        return False
    if data.startswith(b"ID3"):
        return True
    # MPEG frame sync: 11 leading 1-bits (0xFF followed by 0xE0..0xFF, e.g. 0xFF 0xFB / 0xFF 0xF3 / 0xFF 0xF2)
    return data[0] == 0xFF and (data[1] & 0xE0) == 0xE0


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
    frontmost_app: str = "chrome.exe",
    provider: str = "openai:test",
    coordinate_space: str = "norm1000",
):
    ws = _FakeWS()
    cfg = Config(
        provider=provider,
        decider="local",
        confirmations=True,
        coordinate_space=coordinate_space,
        app_response_timeout_s=0.05,
    )
    s = Session(cfg, ws=ws)
    s.modes = set(ALL_MODES)
    s.mode = mode
    s.consent = drive_consent
    s.auto_mode = auto_mode
    s.state["frontmost_app"] = frontmost_app
    buf = BytesIO()
    Image.new("RGB", (1920, 1080), "black").save(buf, "JPEG")
    s.media(HEADER.pack(1, 0.5, 1) + buf.getvalue())
    return s, ws


async def _ack_all_commands(s: Session, ws: _FakeWS) -> list[dict]:
    cmds: list[dict] = []
    seen_ids: set[str] = set()
    for _ in range(300):
        for ev in ws.sent:
            if ev["type"] == "computer.commands":
                for item in ev["data"]["cmds"]:
                    if item["cmd_id"] not in seen_ids:
                        seen_ids.add(item["cmd_id"])
                        cmds.append(item)
                        s.resolve(item["cmd_id"], dict(cmd_id=item["cmd_id"], ok=True, at=1.0))
        if s.job is None or s.job.done():
            break
        await asyncio.sleep(0.01)
    if s.job is not None:
        await asyncio.wait_for(s.job, 3)
    return cmds


# ================================================================== 1. Safe AST Math Graphing
def test_math_graph_safe_evaluator_polynomials_trig_and_implicit_mul():
    assert preprocess_math_expr("y = 2x^2 - 3x + 1") == "2*x**2-3*x+1"
    assert preprocess_math_expr("f(x) = 2(x + 1)") == "2*(x+1)"
    assert preprocess_math_expr("(x+1)(x-1)") == "(x+1)*(x-1)"
    assert preprocess_math_expr("3sin(2x)") == "3*sin(2*x)"

    assert eval_math_expr("2x^2 - 3x + 1", 3.0) == pytest.approx(10.0)
    assert eval_math_expr("x^2 - 4", -2.0) == pytest.approx(0.0)
    assert eval_math_expr("2(x + 1)", 4.0) == pytest.approx(10.0)
    assert eval_math_expr("sin(pi / 2)", 0.0) == pytest.approx(1.0)
    assert eval_math_expr("cos(0)", 0.0) == pytest.approx(1.0)
    assert eval_math_expr("tan(0)", 0.0) == pytest.approx(0.0)
    assert eval_math_expr("sqrt(9)", 0.0) == pytest.approx(3.0)
    assert eval_math_expr("abs(-7)", 0.0) == pytest.approx(7.0)
    assert eval_math_expr("ln(e)", 0.0) == pytest.approx(1.0)
    assert eval_math_expr("log(100)", 0.0) == pytest.approx(2.0)
    assert eval_math_expr("exp(0)", 0.0) == pytest.approx(1.0)
    assert eval_math_expr("floor(3.9) + ceil(1.1)", 0.0) == pytest.approx(5.0)
    assert eval_math_expr("y = x² − 4", 3.0) == pytest.approx(5.0)

    # Domain errors return None safely instead of raising
    assert eval_math_expr("1/x", 0.0) is None
    assert eval_math_expr("sqrt(x)", -4.0) is None
    assert eval_math_expr("ln(x)", -1.0) is None


@pytest.mark.parametrize(
    "bad_expr",
    [
        "__import__('os').system('calc')",
        "eval('1+1')",
        "exec('x=1')",
        "open('C:/Windows/win.ini').read()",
        "().__class__.__base__.__subclasses__()",
        "x.__class__",
        "getattr(x, 'real')",
        "[x for x in range(5)]",
        "lambda x: x + 1",
        "os.system('dir')",
        "__builtins__",
        "x; import os",
        "foo(x)",
        "",
        "   ",
    ],
)
def test_math_graph_rejects_unsafe_expressions(bad_expr):
    with pytest.raises(MathExprError):
        validate_math_expr(bad_expr)
    with pytest.raises(MathExprError):
        compile_math_expr(bad_expr)


def test_math_graph_rejects_huge_exponents_at_eval():
    fn = compile_math_expr("10^1000000")
    assert fn(1.0) is None


def test_math_graph_asymptotes_split_segments_cleanly():
    cmds = build_graph_commands(140, 110, 720, 400, "1/x", -5, 5, color="cyan", label="y = 1/x")
    lines = [c for c in cmds if c.verb == "wb_line"]
    texts = [c for c in cmds if c.verb == "wb_text"]
    plots = [c for c in cmds if c.verb == "wb_plot"]
    # Axes present (x and y axes)
    assert len(lines) >= 2
    # Title + axis labels + ticks present
    assert any("1/x" in c.args["text"] for c in texts)
    assert any(c.args["text"] == "x" for c in texts)
    assert any(c.args["text"] == "y" for c in texts)
    # 1/x on [-5, 5] must split into at least 2 curve branches (left & right of x=0)
    assert len(plots) >= 2
    for p in plots:
        pts = p.args["points"]
        assert 2 <= len(pts) <= 64
        for px, py in pts:
            assert 0 <= px <= 1000 and 0 <= py <= 600


def test_wb_graph_parsing_safety_and_dispatch_expansion(monkeypatch):
    assert "wb_graph" in WB_VERBS
    assert "wb_graph" in GUIDE_VERBS
    assert "wb_graph" in SHOW_VERBS
    assert "wb_graph" not in MUTATING
    assert "wb_graph" not in COORD_VERBS

    cmd = parse_line('wb_graph 140 110 720 400 "x^2 - 4" -5 5 cyan "y = x^2 - 4"')
    assert isinstance(cmd, Command)
    assert cmd.verb == "wb_graph"
    assert cmd.args["expr"] == "x^2 - 4"
    assert cmd.args["xmin"] == -5.0 and cmd.args["xmax"] == 5.0
    assert cmd.args["color"] == "cyan"
    assert cmd.args["text"] == "y = x^2 - 4"
    assert wb_wire_args(cmd)["expr"] == "x^2 - 4"
    assert format_command(cmd) == 'wb_graph 140 110 720 400 "x^2 - 4" -5 5 cyan "y = x^2 - 4"'

    # Rejects unsafe expression & invalid bounds
    assert isinstance(parse_line('wb_graph 100 100 500 300 "__import__(\'os\')" -5 5'), Rejected)
    assert isinstance(parse_line('wb_graph 100 100 500 300 "x^2" 5 -5'), Rejected)
    assert isinstance(parse_line('wb_graph 100 100 500 300 x^2 -5 5'), Rejected)

    # SafetyGate allows wb_graph immediately with zero risk check
    gate = SafetyGate()
    assert not gate.needs_risk_check(cmd)
    v = asyncio.run(gate.assess(cmd))
    assert v.action == "allow"

    # Unscaled by norm1000 LineParser
    lp = LineParser(width=1920, height=1080, space=NORM1000)
    parsed = lp.feed('wb_graph 140 110 720 400 "sin(x)" -6 6 green "y = sin(x)"\n')
    assert len(parsed) == 1 and isinstance(parsed[0], Command)
    assert parsed[0].args["x"] == 140 and parsed[0].args["w"] == 720

    # expand_wb_graph produces axes + ticks + curve
    expanded = expand_wb_graph(cmd)
    verbs = [c.verb for c in expanded]
    assert "wb_line" in verbs and "wb_text" in verbs and "wb_plot" in verbs

    # End-to-end Session + WireSink expands wb_graph into standard wire wb_* commands
    planner = FakeProvider(
        script=[
            'wb_open "Parabola y = x^2 - 4"\n'
            'say "Let us graph y equals x squared minus 4 from negative 5 to 5."\n'
            'wb_graph 140 110 720 400 "x^2 - 4" -5 5 cyan "y = x^2 - 4"\n'
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(mode="guide", auto_mode=True, drive_consent=True)
        await s.start("graph y = x^2 - 4")
        cmds = await _ack_all_commands(s, ws)
        assert s.acted == []
        assert not [e for e in ws.sent if e["type"] == "confirm.request"]
        sent_verbs = [c.get("verb") for c in cmds]
        assert "wb_open" in sent_verbs
        assert "wb_line" in sent_verbs
        assert "wb_text" in sent_verbs
        assert "wb_plot" in sent_verbs
        assert "wb_graph" not in sent_verbs  # expanded cleanly for WhiteboardForm!
        assert all(c["mode"] == "guide" for c in cmds if c.get("verb") in WB_VERBS)

    asyncio.run(run())


def test_guide_prompt_and_mode_router_for_graphing_and_quiz():
    gp = system_prompt(guide=True)
    assert "wb_graph" in gp
    assert "quiz me" in gp.lower()
    assert "practice problem" in gp.lower()

    for prompt in (
        "quiz me on derivatives",
        "give me a practice problem on IPv4 subnetting",
        "test me on this",
        "practice problems for quadratic equations",
        "graph y = x^2 - 4",
        "plot sin(x) from -6 to 6",
        "graph 2x + 1",
        "plot the parabola x^2 - 3x + 2",
    ):
        mode, _ = route_mode(prompt, drive_consent=True, available_modes=ALL_MODES)
        assert mode == "guide", f"expected guide for {prompt!r}, got {mode!r}"

    # Excel chart creation still routes to drive
    mode, _ = route_mode("create a chart in Excel", drive_consent=True, available_modes=ALL_MODES)
    assert mode == "drive"


# ================================================================== 2. Neural TTS (Mocked + Live)
def test_neural_tts_helpers_cache_and_graceful_fallback():
    assert len(NEURAL_VOICES) == 5
    ids = [v["id"] for v in NEURAL_VOICES]
    assert ids[0] == DEFAULT_NEURAL_VOICE == "en-US-AvaMultilingualNeural"
    assert "en-US-AndrewMultilingualNeural" in ids
    assert "en-US-AriaNeural" in ids
    assert "en-US-BrianMultilingualNeural" in ids
    assert "en-US-EmmaMultilingualNeural" in ids

    assert normalize_voice(None) == DEFAULT_NEURAL_VOICE
    assert normalize_voice("andrew") == "en-US-AndrewMultilingualNeural"
    assert normalize_voice("en-US-AriaNeural") == "en-US-AriaNeural"
    assert normalize_voice("not-a-real-voice!") == DEFAULT_NEURAL_VOICE

    assert rate_to_edge_str(-10) == "-20%"
    assert rate_to_edge_str(-5) == "-10%"
    assert rate_to_edge_str(0) == "+0%"
    assert rate_to_edge_str(5) == "+20%"
    assert rate_to_edge_str(10) == "+40%"
    assert rate_to_edge_str(99) == "+40%"
    assert rate_to_edge_str(-99) == "-20%"
    assert rate_to_edge_str("+15%") == "+15%"

    assert len(sanitize_tts_text("a" * 2000)) == MAX_TTS_TEXT_CHARS
    with pytest.raises(ValueError):
        sanitize_tts_text("   ")

    # Test LRU cache capacity + hit latency (< 1 ms) + eviction
    calls = 0

    class _MockTts(NeuralTtsService):
        async def _synthesize_edge(self, text: str, voice: str, rate_str: str) -> bytes:
            nonlocal calls
            calls += 1
            return b"\xff\xf3\x64\xc4" + f"{voice}|{rate_str}|{text}".encode("utf-8") + b"\x00" * 160

    svc = _MockTts(max_entries=3)
    app = create_http_app(svc)
    client = TestClient(app)

    r_voices = client.get("/v1/tts/voices")
    assert r_voices.status_code == 200
    body = r_voices.json()
    assert len(body["voices"]) == 5
    assert body["voices"][0]["id"] == DEFAULT_NEURAL_VOICE

    r1 = client.post("/v1/tts", json={"text": "Hello Updraft!", "voice": "en-US-AvaMultilingualNeural", "rate": 0})
    assert r1.status_code == 200
    assert r1.headers["content-type"].startswith("audio/mpeg")
    assert r1.headers["x-updraft-voice"] == "en-US-AvaMultilingualNeural"
    assert r1.headers["x-updraft-cache"] == "miss"
    assert _is_valid_mp3(r1.content)
    assert calls == 1

    # Repeated phrase is a cache hit!
    t0 = time.perf_counter()
    r2 = client.post("/v1/tts", json={"text": "Hello Updraft!", "voice": "en-US-AvaMultilingualNeural", "rate": 0})
    assert r2.status_code == 200
    assert r2.headers["x-updraft-cache"] == "hit"
    assert r2.content == r1.content
    assert calls == 1
    assert (time.perf_counter() - t0) < 0.25

    # Eviction check when exceeding max_entries=3
    for i in range(3):
        client.post("/v1/tts", json={"text": f"Phrase {i}"})
    assert svc.cache_size == 3

    # Bad input returns 400
    assert client.post("/v1/tts", json={"text": ""}).status_code == 400
    assert client.post("/v1/tts", content=b"not json").status_code == 400

    # Non-loopback host rejected with 403
    status, _, _, _ = asyncio.run(
        handle_tts_http("POST", "/v1/tts", b'{"text":"hi"}', client_host="203.0.113.42", tts_service=svc)
    )
    assert status == 403

    # Offline / missing edge-tts returns graceful 503 JSON (never crashes)
    class _FailingTts(NeuralTtsService):
        async def _synthesize_edge(self, text: str, voice: str, rate_str: str) -> bytes:
            raise NeuralTtsUnavailable("offline test")

    fail_client = TestClient(create_http_app(_FailingTts()))
    rf = fail_client.post("/v1/tts", json={"text": "Hello"})
    assert rf.status_code == 503
    assert rf.json()["error"] == "tts_unavailable"


def test_neural_tts_live_edge_synthesis_via_testclient_and_tcp_server(monkeypatch, tmp_path):
    """Live edge-tts smoke test verifying real MP3 output on POST /v1/tts via both
    Starlette TestClient and the live local brain server port."""
    svc = NeuralTtsService(timeout_s=12.0)
    client = TestClient(create_http_app(svc))

    t0 = time.perf_counter()
    resp = client.post(
        "/v1/tts",
        json={"text": "Hello from Updraft neural voice.", "voice": "en-US-AvaMultilingualNeural", "rate": 0},
    )
    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    assert resp.status_code == 200, resp.text
    assert resp.headers["content-type"].startswith("audio/mpeg")
    assert resp.headers["x-updraft-voice"] == "en-US-AvaMultilingualNeural"
    assert resp.headers["x-updraft-cache"] == "miss"
    assert _is_valid_mp3(resp.content)
    assert len(resp.content) > 2000

    # Second call hits LRU cache in < 5 ms (pure service call < 1 ms)
    t_hit = time.perf_counter()
    cached_res = asyncio.run(svc.synthesize("Hello from Updraft neural voice.", voice="en-US-AvaMultilingualNeural", rate=0))
    assert cached_res.cache_hit is True
    assert cached_res.elapsed_ms < 5.0
    assert (time.perf_counter() - t_hit) < 0.1
    assert cached_res.audio == resp.content

    # Also verify live TCP brain server serves BOTH GET /v1/tts/voices + POST /v1/tts on its port
    async def run_tcp():
        ready = asyncio.get_running_loop().create_future()
        real_listen = server.listen

        @asynccontextmanager
        async def capture_port(*args, **kwargs):
            async with real_listen(*args, **kwargs) as listener:
                ready.set_result(listener.sockets[0].getsockname()[1])
                yield listener

        monkeypatch.setattr(server, "listen", capture_port)
        monkeypatch.setattr(server, "socket_path", lambda port: tmp_path / "control.json")
        monkeypatch.setattr(server, "default_tts_service", svc)
        task = asyncio.create_task(server.serve("127.0.0.1", 0, Config()))
        try:
            port = await asyncio.wait_for(ready, 5)
            async with httpx.AsyncClient(timeout=10.0, trust_env=False) as hc:
                vr = await hc.get(f"http://127.0.0.1:{port}/v1/tts/voices")
                assert vr.status_code == 200
                assert len(vr.json()["voices"]) == 5

                tr = await hc.post(
                    f"http://127.0.0.1:{port}/v1/tts",
                    json={"text": "Hello from Updraft neural voice.", "voice": "en-US-AvaMultilingualNeural", "rate": 0},
                )
                assert tr.status_code == 200
                assert tr.headers["content-type"].startswith("audio/mpeg")
                assert tr.headers["x-updraft-cache"] == "hit"
                assert _is_valid_mp3(tr.content)
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

    asyncio.run(run_tcp())


# ================================================================== 3. Windows 0-ms Power Commands & SafetyGate
@pytest.mark.skipif(sys.platform != "win32", reason="Windows-only 0-ms power shortcuts")
@pytest.mark.parametrize(
    "phrase, expected_keys, frontmost",
    [
        # Window management
        ("snap left", ("cmd", "left"), "chrome.exe"),
        ("snap right", ("cmd", "right"), "chrome.exe"),
        ("maximize window", ("cmd", "up"), "chrome.exe"),
        ("minimize window", ("cmd", "down"), "chrome.exe"),
        ("show desktop", ("cmd", "d"), "chrome.exe"),
        ("task view", ("cmd", "tab"), "chrome.exe"),
        ("clipboard history", ("cmd", "v"), "chrome.exe"),
        ("next desktop", ("control", "cmd", "right"), "chrome.exe"),
        ("previous desktop", ("control", "cmd", "left"), "chrome.exe"),
        ("take screenshot", ("cmd", "shift", "s"), "chrome.exe"),
        # Dev / Browser power shortcuts
        ("open devtools", ("f12",), "chrome.exe"),
        ("inspect element", ("control", "shift", "c"), "chrome.exe"),
        ("open console", ("control", "shift", "j"), "chrome.exe"),
        ("hard reload", ("control", "shift", "r"), "chrome.exe"),
        ("reopen closed tab", ("control", "shift", "t"), "chrome.exe"),
        ("open terminal", ("control", "grave"), "Code.exe"),
        ("open terminal", ("control", "grave"), "Antigravity.exe"),
        ("format document", ("shift", "option", "f"), "Code.exe"),
        ("comment line", ("control", "/"), "Code.exe"),
        ("command palette", ("control", "shift", "p"), "Code.exe"),
        ("find on page", ("control", "f"), "chrome.exe"),
    ],
)
def test_windows_power_instant_commands_and_safety_gate(phrase, expected_keys, frontmost):
    intent = instant.match(phrase, frontmost_app=frontmost)
    assert intent is not None, f"expected instant match for {phrase!r}"
    assert intent.kind == "press"
    assert intent.keys == expected_keys

    lines = instant.plan(intent, 1920, 1080)
    assert len(lines) == 1
    cmd = parse_line(lines[0], width=1920, height=1080)
    assert isinstance(cmd, Command), f"failed to parse {lines[0]!r}"

    gate = SafetyGate()
    assert not gate.needs_risk_check(cmd), f"expected safe combo without risk check for {lines[0]!r}"
    verdict = asyncio.run(gate.assess(cmd))
    assert verdict.action == "allow"


@pytest.mark.skipif(sys.platform != "win32", reason="Windows-only open terminal scoping")
def test_open_terminal_outside_code_editor_launches_app():
    intent = instant.match("open terminal", frontmost_app="chrome.exe")
    assert intent is not None
    assert intent.kind == "open"
    assert intent.text.lower() == "terminal"


# ================================================================== 4. 8-Turn Cross-Turn Memory
def test_cross_turn_memory_carries_devtools_notes_into_fix_it_followup(monkeypatch):
    assert RECENT_HISTORY == 8

    planner = FakeProvider(
        script=[
            # Turn 1 (Drive): inspect DevTools, record exact finding in note + say + done
            'press f12\n'
            'note "Found the issue: .directory-toolbar uses display: flex (home.css:582)"\n'
            'say "Found the issue: .directory-toolbar uses display: flex on home.css line 582."\n'
            'done "Found the issue: .directory-toolbar uses display: flex (home.css:582)"\n',
            # Turn 2 (Drive follow-up): "fix it for me"
            'open "Code"\n'
            'done "Updated .directory-toolbar in home.css:582"\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="chrome.exe",
            provider="openai:test",
        )

        # Turn 1: DevTools inspection -> Drive
        await s.start("inspect the CSS rules on the directory toolbar in DevTools")
        await _ack_all_commands(s, ws)
        assert len(s.recent_history) == 1
        assert "home.css:582" in s.recent_history[0][2]
        assert ".directory-toolbar" in s.recent_history[0][2]
        assert "display: flex" in s.recent_history[0][2]

        # Turn 2: Follow-up "fix it for me" routes to Drive and sees exact file/line/CSS rule!
        await s.start("fix it for me")
        await _ack_all_commands(s, ws)
        ctx2 = planner.calls[1]["messages"][1].content
        assert "Recent session history" in ctx2
        assert ".directory-toolbar" in ctx2
        assert "home.css:582" in ctx2
        assert "display: flex" in ctx2

        # Verify rolling retention keeps the last 8 turns
        for i in range(10):
            s._record_history("drive", f"turn {i}", f"summary {i}")
        assert len(s.recent_history) == 8
        assert s.recent_history[0][1] == "turn 2"
        assert s.recent_history[-1][1] == "turn 9"

    asyncio.run(run())
