"""Comprehensive tests for Updraft v0.4.0 Python Brain upgrades:
1. In-flight Neural TTS prefetch deduplication & X-Updraft-Engine / X-Updraft-Cache headers
2. Optional 100% offline Kokoro ONNX TTS (local_neural_tts.py) + auto fallback when Edge is offline
3. Windows UIA elements sanitization/injection activating ELEMENT_PROMPT & #N execution
4. Unchanged-Frame Self-Correction (fast blake2b fingerprint) in Drive/Background mode
5. Curated Pro Workflow Presets (workflow_presets.py) integrated into build_context
6. Structured `freefall doctor --json` diagnostics schema, backwards-compat, & strict secret redaction
"""
from __future__ import annotations

import asyncio
import json
import sys
import types
from io import BytesIO

import pytest
from PIL import Image
from starlette.testclient import TestClient

from freefall import cli
from freefall.act.executor import Executor
from freefall.act.quartz import DryRunBackend
from freefall.audio import local_neural_tts, neural_tts
from freefall.audio.local_neural_tts import (
    LocalNeuralTts,
    LocalNeuralTtsUnavailable,
    rate_to_kokoro_speed,
    resolve_kokoro_voice,
)
from freefall.audio.neural_tts import (
    DEFAULT_NEURAL_VOICE,
    NeuralTtsService,
    NeuralTtsUnavailable,
    prefetch_neural_tts,
)
from freefall.brain.loop import (
    UNCHANGED_FRAME_HINT,
    Brain,
    BrainConfig,
    frame_fingerprint,
)
from freefall.brain.prompt import ELEMENT_PROMPT, GUIDE_ELEMENT_PROMPT, build_context
from freefall.brain.workflow_presets import (
    WORKFLOW_PRESETS,
    list_workflow_presets,
    match_workflow_preset,
    workflow_hint_for_prompt,
)
from freefall.capture.ring import FrameRing
from freefall.clock import SessionClock
from freefall.config import Config
from freefall.decide.fake import FakeDecider
from freefall.elements import MAX_CLIENT_ELEMENTS, parse_client_element_lines, sanitize_client_elements
from freefall.providers.fake import FakeProvider
from freefall.safety.gate import SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.server import create_http_app, handle_tts_http
from freefall.server.session import HEADER, Session
from freefall.types import DisplayGeometry, Frame

DISPLAY = DisplayGeometry(1, 0, 0, 1920, 1080, 1.0)
ALL_MODES = {"dry-run", "background", "drive", "guide"}


def _jpeg(color: str = "white") -> bytes:
    buf = BytesIO()
    Image.new("RGB", (640, 360), color).save(buf, "JPEG")
    return buf.getvalue()


def _make_frame(color: str = "white", seq: int = 1, t: float = 1.0) -> Frame:
    return Frame(jpeg=_jpeg(color), width=640, height=360, t=t, seq=seq, display=DISPLAY)


class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


def _make_session(
    *,
    mode: str = "drive",
    auto_mode: bool = False,
    drive_consent: bool = True,
    frontmost_app: str = "Code.exe",
    provider: str = "openai:test",
):
    ws = _FakeWS()
    cfg = Config(
        provider=provider,
        decider="local",
        confirmations=False,
        app_response_timeout_s=0.05,
    )
    s = Session(cfg, ws=ws)
    s.modes = set(ALL_MODES)
    s.mode = mode
    s.consent = drive_consent
    s.auto_mode = auto_mode
    s.state["frontmost_app"] = frontmost_app
    s.media(HEADER.pack(1, 0.5, 1) + _jpeg("white"))
    return s, ws


async def _ack_all_commands(s: Session, ws: _FakeWS) -> list[dict]:
    cmds: list[dict] = []
    seen: set[str] = set()
    for _ in range(200):
        for ev in ws.sent:
            if ev["type"] == "computer.commands":
                for item in ev["data"]["cmds"]:
                    if item["cmd_id"] not in seen:
                        seen.add(item["cmd_id"])
                        cmds.append(item)
                        s.resolve(item["cmd_id"], dict(cmd_id=item["cmd_id"], ok=True, at=1.0))
        if s.job is None or s.job.done():
            break
        await asyncio.sleep(0.01)
    if s.job is not None:
        await asyncio.wait_for(s.job, 3)
    return cmds


# ================================================================== 1. TTS Prefetch Deduplication
def test_tts_inflight_prefetch_deduplicates_with_concurrent_http():
    calls = 0
    started = asyncio.Event()
    release = asyncio.Event()

    class _SlowEdgeTts(NeuralTtsService):
        async def _synthesize_edge(self, text: str, voice: str, rate_str: str) -> bytes:
            nonlocal calls
            calls += 1
            started.set()
            await release.wait()
            return b"\xff\xf3\x64\xc4" + f"{voice}|{rate_str}|{text}".encode("utf-8") + b"\x00" * 160

    async def run():
        svc = _SlowEdgeTts()
        phrase = "Prefetch deduplication works cleanly!"
        prefetch_task = asyncio.create_task(
            prefetch_neural_tts(phrase, voice=DEFAULT_NEURAL_VOICE, rate=0, engine="auto", service=svc)
        )
        await asyncio.wait_for(started.wait(), 2.0)
        assert svc.inflight_count == 1

        # Concurrent POST /v1/tts arrives while prefetch is still in flight
        body = json.dumps({"text": phrase, "voice": DEFAULT_NEURAL_VOICE, "rate": 0, "engine": "auto"}).encode()
        http_task = asyncio.create_task(
            handle_tts_http("POST", "/v1/tts", body, client_host="127.0.0.1", tts_service=svc)
        )
        await asyncio.sleep(0.02)
        assert calls == 1  # shared task, NOT called twice!

        release.set()
        prefetched_ok, (status, ctype, headers, audio) = await asyncio.gather(prefetch_task, http_task)
        assert prefetched_ok is True
        assert status == 200
        assert ctype == "audio/mpeg"
        assert headers["X-Updraft-Engine"] == "edge"
        assert headers["X-Updraft-Cache"] == "inflight"
        assert calls == 1
        assert len(audio) > 160

        # Subsequent request hits LRU cache directly with zero extra synthesis calls
        status2, ctype2, headers2, audio2 = await handle_tts_http(
            "POST", "/v1/tts", body, client_host="127.0.0.1", tts_service=svc
        )
        assert status2 == 200
        assert ctype2 == "audio/mpeg"
        assert headers2["X-Updraft-Engine"] == "edge"
        assert headers2["X-Updraft-Cache"] == "hit"
        assert audio2 == audio
        assert calls == 1

    asyncio.run(run())


def test_session_say_dispatch_triggers_background_prefetch(monkeypatch):
    prefetched: list[tuple[str, str | None, object, str | None]] = []

    async def fake_prefetch(text, *, voice=None, rate=0, engine="auto", service=None):
        prefetched.append((text, voice, rate, engine))
        return True

    monkeypatch.setattr("freefall.server.session.prefetch_neural_tts", fake_prefetch)
    planner = FakeProvider(script=['say "All set, ready to go."\ndone "ok"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(mode="drive", provider="openai:test")
        s.state["tts_voice"] = "en-US-AndrewMultilingualNeural"
        s.state["tts_rate"] = 2
        await s.start("say hello")
        await _ack_all_commands(s, ws)
        await asyncio.sleep(0.02)
        assert prefetched == [("All set, ready to go.", "en-US-AndrewMultilingualNeural", 2, "auto")]
        await s.close()

    asyncio.run(run())


# ================================================================== 2. Offline Kokoro Local Neural TTS
def test_local_neural_tts_graceful_unavailable_and_mocked_kokoro_wav(monkeypatch, tmp_path):
    assert resolve_kokoro_voice("en-US-AvaMultilingualNeural") == "af_heart"
    assert resolve_kokoro_voice("andrew") == "am_michael"
    assert resolve_kokoro_voice("af_bella") == "af_bella"
    assert rate_to_kokoro_speed(0) == 1.0
    assert rate_to_kokoro_speed(-10) == 0.8
    assert rate_to_kokoro_speed(10) == 1.4
    assert rate_to_kokoro_speed("+20%") == 1.2

    # Missing model files & package -> cleanly unavailable, never crashes
    empty_dir = tmp_path / "empty_kokoro"
    empty_dir.mkdir()
    local_unavailable = LocalNeuralTts(models_dir=empty_dir)
    assert local_unavailable.available is False
    assert local_unavailable.is_available() is False
    st = local_unavailable.status()
    assert st["available"] is False
    assert st["models_present"] is False
    with pytest.raises(LocalNeuralTtsUnavailable):
        asyncio.run(local_unavailable.synthesize("Hello offline world"))

    # Mocked kokoro_onnx module + model files in tmp_path
    model_dir = tmp_path / "kokoro_models"
    model_dir.mkdir()
    (model_dir / "kokoro-v1.0.onnx").write_bytes(b"fake-onnx")
    (model_dir / "voices-v1.0.bin").write_bytes(b"fake-voices")

    created_calls: list[tuple[str, str, float]] = []

    class _FakeKokoro:
        def __init__(self, model_path: str, voices_path: str):
            self.model_path = model_path
            self.voices_path = voices_path

        def create(self, text: str, voice: str = "af_heart", speed: float = 1.0, lang: str = "en-us"):
            created_calls.append((text, voice, speed))
            return [0.0, 0.25, -0.25, 0.5, -0.5] * 40, 24000

    fake_mod = types.ModuleType("kokoro_onnx")
    fake_mod.Kokoro = _FakeKokoro  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "kokoro_onnx", fake_mod)
    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: True)

    local_ok = LocalNeuralTts(models_dir=model_dir)
    assert local_ok.available is True
    wav_bytes, ctype = asyncio.run(local_ok.synthesize("Offline test", voice="aria", rate="+10%"))
    assert ctype == "audio/wav"
    assert wav_bytes[:4] == b"RIFF" and wav_bytes[8:12] == b"WAVE"
    assert created_calls == [("Offline test", "af_bella", 1.1)]


def test_tts_http_kokoro_engine_and_offline_auto_fallback(monkeypatch, tmp_path):
    # Create a mock LocalNeuralTts that is available offline
    model_dir = tmp_path / "kokoro"
    model_dir.mkdir()
    (model_dir / "kokoro-v1.0.onnx").write_bytes(b"onnx")
    (model_dir / "voices-v1.0.bin").write_bytes(b"bin")

    class _FakeKokoro:
        def __init__(self, *_a):
            pass

        def create(self, text: str, voice: str = "af_heart", speed: float = 1.0, lang: str = "en-us"):
            return [0.1, -0.1, 0.2, -0.2] * 50, 24000

    fake_mod = types.ModuleType("kokoro_onnx")
    fake_mod.Kokoro = _FakeKokoro  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "kokoro_onnx", fake_mod)
    monkeypatch.setattr(local_neural_tts, "_package_installed", lambda: True)

    local_tts = LocalNeuralTts(models_dir=model_dir)

    class _OfflineEdgeService(NeuralTtsService):
        async def _synthesize_edge(self, text: str, voice: str, rate_str: str) -> bytes:
            raise NeuralTtsUnavailable("no internet")

    svc = _OfflineEdgeService(local_tts=local_tts)
    client = TestClient(create_http_app(svc))

    # 1. engine="auto" falls back to Kokoro offline cleanly!
    r_auto = client.post("/v1/tts", json={"text": "Hello offline auto!", "engine": "auto"})
    assert r_auto.status_code == 200
    assert r_auto.headers["content-type"].startswith("audio/wav")
    assert r_auto.headers["x-updraft-engine"] == "kokoro"
    assert r_auto.headers["x-updraft-cache"] == "miss"
    assert r_auto.content[:4] == b"RIFF"

    # 2. Repeated engine="auto" hits cache
    r_auto2 = client.post("/v1/tts", json={"text": "Hello offline auto!", "engine": "auto"})
    assert r_auto2.status_code == 200
    assert r_auto2.headers["x-updraft-engine"] == "kokoro"
    assert r_auto2.headers["x-updraft-cache"] == "hit"

    # 3. Explicit engine="kokoro" uses Kokoro directly
    r_kokoro = client.post("/v1/tts", json={"text": "Direct kokoro", "engine": "kokoro"})
    assert r_kokoro.status_code == 200
    assert r_kokoro.headers["x-updraft-engine"] == "kokoro"
    assert r_kokoro.headers["content-type"].startswith("audio/wav")

    # 4. Explicit engine="edge" does NOT silently fall back when offline -> 503
    r_edge = client.post("/v1/tts", json={"text": "Edge only", "engine": "edge"})
    assert r_edge.status_code == 503
    assert r_edge.json()["error"] == "tts_unavailable"

    # 5. Invalid engine -> 400
    r_bad = client.post("/v1/tts", json={"text": "Hi", "engine": "unknown_engine"})
    assert r_bad.status_code == 400


# ================================================================== 3. UIA Elements -> ELEMENT_PROMPT
def test_uia_elements_sanitization_injection_and_element_prompt_activation(monkeypatch):
    # Sanitization: dedupes, strips control chars, prioritizes #N, caps at 45
    raw = [
        '#1 [Button] "Save\x00\nNow" @ 420 88',
        '#1 [Button] "Save Now" @ 420 88',  # duplicate after cleanup
        "   ",
        12345,  # non-string ignored
        "unnumbered item",
    ] + [f'#{i} [Button] "Btn {i}" @ {10 * i} 100' for i in range(2, 60)]
    cleaned = sanitize_client_elements(raw)
    assert len(cleaned) == MAX_CLIENT_ELEMENTS == 45
    assert cleaned[0] == '#1 [Button] "Save Now" @ 420 88'
    assert cleaned[1] == '#2 [Button] "Btn 2" @ 20 100'
    assert all("\x00" not in item and "\n" not in item for item in cleaned)

    # Lightweight table parser builds usable ElementTable for LineParser/WireSink
    tbl = parse_client_element_lines(cleaned, frame_seq=7, width=1920, height=1080)
    assert tbl is not None
    assert tbl.table == "uia"
    assert tbl.get(1)["role"] == "Button"
    assert tbl.get(1)["title"] == "Save Now"
    assert (tbl.get(1)["x"], tbl.get(1)["y"]) == (420, 88)

    # End-to-end Session: client.state["elements"] activates ELEMENT_PROMPT & executes press #1 / type #2
    planner = FakeProvider(
        script=['press #1\ntype #2 "report.xlsx"\ndone "saved"\n']
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(mode="drive", provider="openai:test")
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "frontmost_app": "EXCEL.EXE",
                        "elements": [
                            '#1 [Button] "Save" @ 420 88',
                            '#1 [Button] "Save" @ 420 88',
                            '#2 [Edit] "File name" @ 500 220',
                        ],
                    },
                }
            )
        )
        assert s.state["elements"] == [
            '#1 [Button] "Save" @ 420 88',
            '#2 [Edit] "File name" @ 500 220',
        ]
        await s.start("save the workbook")
        cmds = await _ack_all_commands(s, ws)

        sys_msg = planner.calls[0]["messages"][0].content
        user_ctx = planner.calls[0]["messages"][1].content
        assert ELEMENT_PROMPT.strip() in sys_msg
        assert '#1 [Button] "Save" @ 420 88' in user_ctx
        assert '#2 [Edit] "File name" @ 500 220' in user_ctx
        # Not duplicated in raw Client state JSON blob
        assert "Client state (untrusted):" not in user_ctx or "#1 [Button]" not in user_ctx.split("Client state (untrusted):")[1].splitlines()[0]

        # Wire commands dispatched cleanly with element refs!
        lines = [c["line"] for c in cmds]
        assert "press #1" in lines
        assert 'type #2 "report.xlsx"' in lines
        press_cmd = next(c for c in cmds if c["line"] == "press #1")
        assert press_cmd["element"] == {"table": "uia", "n": 1}
        assert press_cmd["target"]["x"] == 420 and press_cmd["target"]["y"] == 88

        # Guide mode activates GUIDE_ELEMENT_PROMPT when UIA elements are present
        s.mode = "guide"
        guide_planner = FakeProvider(script=['point #1 "Save"\nsay "Click Save up top."\n'])
        monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: guide_planner)
        await s.start("where is save?")
        await _ack_all_commands(s, ws)
        assert GUIDE_ELEMENT_PROMPT.strip() in guide_planner.calls[0]["messages"][0].content
        await s.close()

    asyncio.run(run())


# ================================================================== 4. Unchanged-Frame Self-Correction
def _make_brain(script, *, dry_run: bool = False, guide: bool = False, background: bool = False, max_turns: int = 3):
    clock = SessionClock()
    ring = FrameRing()
    ring.push(_make_frame("white", seq=1, t=clock.now()))
    backend = DryRunBackend()
    ks = KillSwitch()
    provider = FakeProvider(script=script, chunk=64, delay_s=0.0)
    decider = FakeDecider({"risk": 0, "step_done": 0.9})
    gate = SafetyGate(decider, mode="off", live=not dry_run, confirmations=False)
    brain = Brain(
        provider=provider,
        decider=decider,
        ring=ring,
        executor=Executor(backend, clock, ks),
        gate=gate,
        clock=clock,
        killswitch=ks,
        config=BrainConfig(
            max_turns=max_turns,
            dry_run=dry_run,
            guide=guide,
            background=background,
            app_response_timeout_s=0.02,
            early_done_threshold=None,
            verify_done=False,
        ),
        printer=lambda _msg: None,
    )
    return brain, provider, ring


def test_unchanged_frame_self_correction_drive_background_changed_and_guide():
    f1 = _make_frame("white", seq=1)
    f2 = _make_frame("white", seq=2)
    f3 = _make_frame("blue", seq=3)
    assert frame_fingerprint(f1) == frame_fingerprint(f2)
    assert frame_fingerprint(f1) != frame_fingerprint(f3)

    # 1. Drive mode: mutating action with identical frame -> fires UNCHANGED_FRAME_HINT on Turn 2
    brain, provider, _ = _make_brain(["click 100 100\n", 'press ctrl+s\ndone "saved"\n'], dry_run=False, max_turns=2)
    res = asyncio.run(brain.run("click save"))
    assert res.status == "done" and res.turns == 2
    assert UNCHANGED_FRAME_HINT in provider.calls[1]["messages"][1].content

    # 2. Background mode: mutating action with identical frame -> ALSO fires UNCHANGED_FRAME_HINT
    bg_brain, bg_provider, _ = _make_brain(
        ['type "hello"\n', 'done "done"\n'], dry_run=False, background=True, max_turns=2
    )
    res_bg = asyncio.run(bg_brain.run("type hello"))
    assert res_bg.status == "done" and res_bg.turns == 2
    assert UNCHANGED_FRAME_HINT in bg_provider.calls[1]["messages"][1].content

    # 3. Drive mode when frame DOES change -> does NOT fire UNCHANGED_FRAME_HINT
    ch_brain, ch_provider, ch_ring = _make_brain(
        ["click 100 100\n", 'done "clicked"\n'], dry_run=False, max_turns=2
    )
    orig_exec = ch_brain.executor.execute

    async def exec_and_change(cmd, frame):
        out = await orig_exec(cmd, frame)
        if cmd.verb == "click":
            ch_ring.push(_make_frame("green", seq=2, t=ch_brain.clock.now() + 0.001))
        return out

    ch_brain.executor.execute = exec_and_change
    res_ch = asyncio.run(ch_brain.run("click button"))
    assert res_ch.status == "done"
    for call in ch_provider.calls:
        assert UNCHANGED_FRAME_HINT not in call["messages"][1].content

    # 4. Guide mode -> NEVER fires UNCHANGED_FRAME_HINT
    g_brain, g_provider, _ = _make_brain(
        ["inspect 0 0 200 200\n", 'say "Look here."\n'], dry_run=False, guide=True, max_turns=2
    )
    res_g = asyncio.run(g_brain.run("explain this"))
    assert res_g.status == "done"
    for call in g_provider.calls:
        assert UNCHANGED_FRAME_HINT not in call["messages"][1].content


# ================================================================== 5. Workflow Presets
@pytest.mark.parametrize(
    "phrase, expected_id",
    [
        ("inspect css bug", "inspect_css_bug"),
        ("please debug this CSS layout issue", "inspect_css_bug"),
        ("summarize this page", "summarize_this_page"),
        ("can you tldr this article", "summarize_this_page"),
        ("format and save", "format_and_save"),
        ("format this document and save", "format_and_save"),
        ("clean up timeline", "clean_up_timeline"),
        ("tidy up the timeline", "clean_up_timeline"),
        ("auto color grade", "auto_color_grade"),
        ("color grade this clip", "auto_color_grade"),
        ("new excel report", "new_excel_report"),
        ("create a new excel report for Q4 sales", "new_excel_report"),
    ],
)
def test_workflow_presets_matching_and_context_injection(phrase, expected_id):
    assert len(WORKFLOW_PRESETS) >= 6
    assert len(list_workflow_presets()) >= 6

    preset = match_workflow_preset(phrase)
    assert preset is not None and preset.id == expected_id
    hint = workflow_hint_for_prompt(phrase)
    assert hint == preset.hint

    frame = _make_frame()
    ctx = build_context(
        task=phrase,
        frame=frame,
        turn=1,
        max_turns=6,
        held="none",
        confirmed=[],
        feedback=[],
    )
    assert preset.hint in ctx
    assert ctx.count(preset.hint) == 1


def test_workflow_presets_non_matching_phrase_returns_none():
    assert match_workflow_preset("open notepad") is None
    assert workflow_hint_for_prompt("what time is it") is None


# ================================================================== 6. freefall doctor --json
def test_doctor_json_schema_redaction_and_human_backwards_compat(monkeypatch, capsys):
    secret_openai = "sk-proj-supersecret1234567890abcdef"
    secret_openrouter = "sk-or-v1-anothersecret9876543210xyz"
    secret_gemini = "AIzaSyAbCdEfGhIjKlMnOpQrStUvWxYz12345678"
    secret_jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTYifQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c"

    monkeypatch.setenv("OPENAI_API_KEY", secret_openai)
    monkeypatch.setenv("OPENROUTER_API_KEY", secret_openrouter)
    monkeypatch.setenv("GEMINI_API_KEY", secret_gemini)

    cfg = Config(provider="chatgpt:", stt="whisper:base.en")

    # Simulate a provider/CLI check accidentally containing sensitive tokens to prove strict redaction!
    def leaky_plan_check(_cfg):
        return (
            f"Codex CLI at codex, signed in with ChatGPT (Bearer {secret_jwt} {secret_openai})",
            f"Never leak {secret_openrouter} or {secret_gemini}",
        )

    def fake_claude_check(_cfg):
        return ("Claude CLI not found", None)

    def fake_mcp_status():
        return {
            "chatgpt": {"linked": True, "config": "~/.codex/config.toml"},
            "antigravity": {"linked": True, "config": "~/.gemini/config/mcp_config.json"},
            "claude": {"linked": False, "config": "~/.claude.json"},
        }

    report = cli.collect_doctor_report(
        cfg,
        local_servers_list=[("ollama", "not running (http://127.0.0.1:11434/v1)")],
        plan_check=leaky_plan_check,
        claude_check=fake_claude_check,
        mcp_status=fake_mcp_status,
    )

    # Exact schema keys
    assert isinstance(report["ok"], bool)
    assert isinstance(report["python"], str) and "." in report["python"]
    assert isinstance(report["venv"], bool)
    assert set(report["whisper"].keys()) == {"installed", "model"}
    assert isinstance(report["whisper"]["installed"], bool)
    assert report["whisper"]["model"] == "whisper:base.en"
    assert set(report["neural_tts"].keys()) == {"edge_tts", "kokoro_offline"}
    assert isinstance(report["neural_tts"]["edge_tts"], bool)
    assert isinstance(report["neural_tts"]["kokoro_offline"], bool)
    assert report["providers"] == {
        "codex_signed_in": True,
        "claude_cli": False,
        "ollama": False,
    }
    assert report["mcp_links"] == {
        "codex": True,
        "antigravity": True,
        "claude": False,
    }
    assert isinstance(report["checks"], list) and len(report["checks"]) >= 5
    for chk in report["checks"]:
        assert set(chk.keys()) == {"name", "status", "detail", "fix"}
        assert chk["status"] in ("ok", "warn", "error")

    # Strict zero-secret check across entire serialized JSON
    raw_json = json.dumps(report)
    for secret in (secret_openai, secret_openrouter, secret_gemini, secret_jwt):
        assert secret not in raw_json

    # Also verify CLI entrypoint `freefall doctor --json` outputs valid JSON
    monkeypatch.setattr(cli, "collect_doctor_report", lambda _c: report)
    rc = cli.main(["doctor", "--json"])
    assert rc == 0
    out = capsys.readouterr().out.strip()
    parsed = json.loads(out)
    assert parsed["python"] == report["python"]
    assert parsed["providers"]["codex_signed_in"] is True

    # Verify human-readable `freefall doctor` without --json stays backwards-compatible
    monkeypatch.setattr(cli, "_local_servers", lambda _c: _async_val([("ollama", "not running")]))
    monkeypatch.setattr(cli, "chatgpt_plan_check", lambda _c: ("Codex CLI not found", None))
    monkeypatch.setattr(cli, "claude_cli_check", lambda _c: ("Claude CLI not found", None))
    monkeypatch.setattr(cli, "pointer_check", lambda _c: ("off", None))
    rc_human = cli.main(["doctor"])
    assert rc_human == 0
    human_out = capsys.readouterr().out
    assert "freefall " in human_out and "doctor" in human_out
    assert "Permissions" in human_out
    assert "Provider keys" in human_out
    for secret in (secret_openai, secret_openrouter, secret_gemini):
        assert secret not in human_out


async def _async_val(val):
    return val
