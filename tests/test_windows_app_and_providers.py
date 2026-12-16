"""Tests for Windows Freefall features:
- Claude CLI provider (claude-cli: / claude-code:)
- Windows Codex Desktop / CLI discovery & Win32 ownership check
- Local faster-whisper (whisper:base.en) & Windows offline SAPI STT
- Windows Guide prompts & instant commands
- MCP freefall_annotate / freefall_guide & active-port discovery
- `freefall link` for Claude, ChatGPT (Codex App), and Antigravity App
"""
from __future__ import annotations

import asyncio
import json
import sys
from types import SimpleNamespace

import pytest

from freefall import instant, link
from freefall.audio.stt import WhisperTranscription, WindowsSAPITranscription, make_stt
from freefall.brain.prompt import system_prompt
from freefall.cli import _key_vendor
from freefall.config import Config
from freefall.mcp import build as build_mcp
from freefall.providers import chatgpt, claude_cli, get_provider
from freefall.providers.base import Frame, Message


def test_claude_cli_provider_registration_and_lockdown():
    assert _key_vendor("claude-cli:") is None
    assert _key_vendor("claude-code:sonnet") is None
    p = get_provider("claude-cli:sonnet", Config(claude_bin="/nonexistent/claude"))
    assert p.name == "claude-cli:sonnet"
    assert p.supports_images is True

    argv = claude_cli.launch_argv("C:/bin/claude.exe", model="haiku", effort="low", system_prompt="SYS")
    assert argv[0] == "C:/bin/claude.exe"
    assert "-p" in argv
    assert "--tools" in argv and argv[argv.index("--tools") + 1] == ""
    assert "--strict-mcp-config" in argv
    assert "--no-session-persistence" in argv
    assert "--input-format" in argv and argv[argv.index("--input-format") + 1] == "stream-json"
    assert "--output-format" in argv and argv[argv.index("--output-format") + 1] == "stream-json"
    assert "--system-prompt" in argv and argv[argv.index("--system-prompt") + 1] == "SYS"


def test_claude_cli_payload_embeds_inline_images_and_strips_api_keys():
    frame = Frame(b"\xff\xd8\xff\xe0testjpeg", 1280, 720, 0.0)
    system, msg = claude_cli.build_stream_payload(
        [Message("system", "GUIDE RULES"), Message("user", "Explain this equation")],
        [frame],
    )
    assert system == "GUIDE RULES"
    assert msg["type"] == "user"
    content = msg["message"]["content"]
    assert content[0]["type"] == "image"
    assert content[0]["source"]["type"] == "base64"
    assert content[1] == {"type": "text", "text": "Explain this equation"}

    env = claude_cli.child_env(
        "C:/bin/claude.exe",
        env={
            "PATH": "C:/bin",
            "USERPROFILE": "C:/Users/demo",
            "OPENAI_API_KEY": "sk-secret",
            "ANTHROPIC_API_KEY": "sk-ant-secret",
            "OPENROUTER_API_KEY": "sk-or-secret",
        },
    )
    assert "OPENAI_API_KEY" not in env
    assert "ANTHROPIC_API_KEY" not in env
    assert "OPENROUTER_API_KEY" not in env
    if sys.platform == "win32":
        assert env["USERPROFILE"] == "C:/Users/demo"


@pytest.mark.skipif(sys.platform != "win32", reason="Windows-only Win32 ownership check")
def test_windows_codex_ownership_and_discovery(tmp_path):
    assert chatgpt.ownership_issue() is None
    bin_dir = tmp_path / ".local" / "bin"
    bin_dir.mkdir(parents=True)
    fake_exe = bin_dir / "codex.exe"
    fake_exe.write_bytes(b"MZfake")
    assert chatgpt._safe_owner(fake_exe) is True
    assert chatgpt.trusted_executable(fake_exe) == str(fake_exe)
    assert chatgpt.find_codex(None, env={"PATH": ""}, home=tmp_path) == str(fake_exe)
    assert chatgpt.find_codex(SimpleNamespace(codex_bin=str(fake_exe)), env={}, home=tmp_path) == str(fake_exe)


def test_windows_stt_factory():
    stt = make_stt("windows:sapi", Config())
    assert isinstance(stt, WindowsSAPITranscription)
    assert stt.name == "windows:sapi"
    assert _key_vendor("windows:sapi") is None

    wstt = make_stt("whisper:base.en", Config())
    assert isinstance(wstt, WhisperTranscription)
    assert wstt.name == "whisper:base.en"
    assert _key_vendor("whisper:base.en") is None


def test_guide_prompt_and_windows_instant_shortcuts():
    gp = system_prompt("pixels", guide=True)
    assert "highlight X Y W H" in gp
    assert "circle X Y R" in gp
    assert "arrow X1 Y1 X2 Y2" in gp
    assert "step by step" in gp.lower()
    assert "tight" in gp.lower()
    assert "data flow" in gp.lower()
    if sys.platform == "win32":
        assert "Windows" in gp
        z_in = instant.match("zoom in")
        assert z_in is not None and z_in.keys == ("control", "=")
        z_out = instant.match("zoom out")
        assert z_out is not None and z_out.keys == ("control", "-")


@pytest.mark.parametrize(
    "phrase, expected",
    [
        ("next", "next"),
        ("next step", "next"),
        ("Next Step!", "next"),
        ("Okay, next step please.", "next"),
        ("continue", "next"),
        ("keep going", "next"),
        ("go on", "next"),
        ("next one", "next"),
        ("back", "prev"),
        ("go back", "prev"),
        ("Please go back.", "prev"),
        ("previous", "prev"),
        ("previous step", "prev"),
        ("last step", "prev"),
        ("repeat", "repeat"),
        ("replay", "repeat"),
        ("say that again", "repeat"),
        ("Can you say that again?", "repeat"),
        ("repeat that", "repeat"),
        ("got it", "dismiss"),
        ("got it!", "dismiss"),
        ("okay got it", "dismiss"),
        ("Okay, got it!", "dismiss"),
        ("I got it.", "dismiss"),
        ("got it, thanks!", "dismiss"),
        ("dismiss", "dismiss"),
        ("done", "dismiss"),
        ("all done", "dismiss"),
        ("clear", "dismiss"),
        ("thanks", "dismiss"),
        ("thank you", "dismiss"),
        ("close", "dismiss"),
        ("hide", "dismiss"),
    ],
)
def test_walkthrough_match_hands_free_commands(phrase, expected):
    assert instant.match_walkthrough(phrase) == expected


@pytest.mark.parametrize(
    "phrase",
    [
        "",
        "   ",
        "okay",
        "please",
        "next tab",
        "previous tab",
        "what does the next line do",
        "what does the next line do?",
        "clear the cache",
        "close chrome",
        "close Chrome",
        "got it, now explain line 5",
        "got it, now explain line 12",
        "okay, got it, now explain line 12",
        "go back to the main function and check the return value",
        "repeat the loop explanation slowly",
        "next\nstep",
    ],
)
def test_walkthrough_match_rejects_normal_questions_and_commands(phrase):
    assert instant.match_walkthrough(phrase) is None


def test_session_walkthrough_control_zero_llm_and_fallback(monkeypatch):
    from freefall.server.session import HEADER, Session

    class DummyWS:
        def __init__(self):
            self.sent = []

        async def send(self, payload):
            if isinstance(payload, str):
                self.sent.append(json.loads(payload))

    provider_calls = []

    class RecordingProvider:
        name = "fake:guide-test"
        timing = None

        async def stream(self, *args, **kwargs):
            provider_calls.append((args, kwargs))
            yield 'say "Here is the answer."\n'

    def fake_get_provider(*args, **kwargs):
        provider_calls.append(("build", args[0]))
        return RecordingProvider()

    monkeypatch.setattr("freefall.server.session.get_provider", fake_get_provider)

    async def run():
        ws = DummyWS()
        s = Session(Config(provider="fake:guide-test", decider="local", stt="fake:go back"), ws=ws)
        await s.create({"mode": "guide", "modes": ["dry-run", "guide"], "displays": []})

        # Enable walkthrough_active via client.state (exact wire path from Windows app)
        await s.receive(json.dumps({"type": "client.state", "data": {"walkthrough_active": True}}))
        assert s.state["walkthrough_active"] is True

        # 1. Text input while walkthrough_active=True: emits walkthrough.control, 0 provider calls
        res = await s.start("Next step!")
        assert res == {
            "task_id": 0,
            "title": "Next step!",
            "state": "done",
            "notes": ["walkthrough:next"],
        }
        assert provider_calls == []
        controls = [e for e in ws.sent if e["type"] == "walkthrough.control"]
        assert len(controls) == 1 and controls[0]["data"] == {"action": "next"}
        assert s.status == "Listening"

        # 2. input.text.append wire path for "got it!"
        await s.receive(json.dumps({"type": "input.text.append", "data": {"text": "got it!"}}))
        assert provider_calls == []
        controls = [e for e in ws.sent if e["type"] == "walkthrough.control"]
        assert [c["data"]["action"] for c in controls] == ["next", "dismiss"]
        assert s.status == "Listening"

        # 3. Voice PTT listen() path ("go back" from fake STT): emits walkthrough.control, returns to Listening
        #    Send 1.0 s of 24 kHz PCM16 so FakeSTT returns both words ("go back").
        await s.receive(HEADER.pack(2, 0.0, 1) + bytes(48000))
        await s.receive(json.dumps({"type": "input.audio.end", "data": {}}))
        await asyncio.wait_for(s.transcription, 2)
        assert provider_calls == []
        controls = [e for e in ws.sent if e["type"] == "walkthrough.control"]
        assert [c["data"]["action"] for c in controls] == ["next", "dismiss", "prev"]
        assert s.status == "Listening"

        # 4. Follow-up question while walkthrough_active=True must NOT trigger walkthrough.control
        #    and instead calls the provider normally.
        from io import BytesIO
        from PIL import Image

        buf = BytesIO()
        Image.new("RGB", (64, 48), "white").save(buf, "JPEG")
        s.media(HEADER.pack(1, 0.1, 1) + buf.getvalue())

        # Resolve any computer.commands emitted by the brain so plan() completes quickly
        orig_emit = s.emit

        async def auto_ack_emit(kind, **data):
            await orig_emit(kind, **data)
            if kind == "computer.commands":
                for c in data.get("cmds", []):
                    s.resolve(c["cmd_id"], {"cmd_id": c["cmd_id"], "at": 1, "ok": True})

        s.emit = auto_ack_emit

        await s.start("got it, now explain line 5")
        await asyncio.wait_for(s.job, 2)
        assert len(provider_calls) >= 1
        assert len([e for e in ws.sent if e["type"] == "walkthrough.control"]) == 3

        # 5. Disable walkthrough_active: "next step" MUST go to the provider normally!
        provider_calls.clear()
        await s.receive(json.dumps({"type": "client.state", "data": {"walkthrough_active": False}}))
        assert s.state["walkthrough_active"] is False
        await s.start("next step")
        await asyncio.wait_for(s.job, 2)
        assert len(provider_calls) >= 1
        assert len([e for e in ws.sent if e["type"] == "walkthrough.control"]) == 3

        await s.close()

    asyncio.run(run())


def test_link_claude_chatgpt_antigravity_in_isolated_home(tmp_path, monkeypatch):
    monkeypatch.setattr(claude_cli, "find_claude", lambda **kw: None)

    st0 = link.status(home=tmp_path)
    assert not st0["claude"]["linked"]
    assert not st0["chatgpt"]["linked"]
    assert not st0["antigravity"]["linked"]

    res = link.link_target("all", home=tmp_path)
    assert set(res) == {"claude", "chatgpt", "antigravity"}

    st1 = link.status(home=tmp_path)
    assert st1["claude"]["linked"] is True
    assert st1["chatgpt"]["linked"] is True
    assert st1["antigravity"]["linked"] is True

    ag = json.loads((tmp_path / ".gemini" / "config" / "mcp_config.json").read_text(encoding="utf-8"))
    assert "freefall" in ag["mcpServers"]
    cl = json.loads((tmp_path / ".claude.json").read_text(encoding="utf-8"))
    assert "freefall" in cl["mcpServers"]
    cx = (tmp_path / ".codex" / "config.toml").read_text(encoding="utf-8")
    assert "[mcp_servers.freefall]" in cx

    link.link_target("all", unlink=True, home=tmp_path)
    st2 = link.status(home=tmp_path)
    assert not st2["claude"]["linked"]
    assert not st2["chatgpt"]["linked"]
    assert not st2["antigravity"]["linked"]


def test_mcp_annotate_and_guide_tools():
    calls = []

    class FakeBridge:
        async def call(self, op, **args):
            calls.append((op, args))
            if op == "act":
                return args["lines"]
            return {"task_id": 1, "state": "active", "title": args.get("text", "")}

        async def close(self):
            pass

    server = build_mcp(bridge=FakeBridge())
    tools = {t.name: t for t in asyncio.run(server.list_tools())}
    assert "freefall_annotate" in tools
    assert "freefall_guide" in tools

    asyncio.run(
        server.call_tool(
            "freefall_annotate",
            {
                "clear": True,
                "say": "Look at the minus sign here.",
                "highlights": [[100, 200, 300, 40]],
                "circles": [[150, 220, 25]],
                "arrows": [[50, 50, 150, 220]],
                "points": [{"x": 150, "y": 220, "label": "Distribute -2"}],
            },
        )
    )
    op, args = calls[-1]
    assert op == "act"
    assert args["lines"] == [
        "clear",
        'say "Look at the minus sign here."',
        "highlight 100 200 300 40",
        "circle 150 220 25",
        "arrow 50 50 150 220",
        'point 150 220 "Distribute -2"',
    ]

    asyncio.run(server.call_tool("freefall_guide", {"question": "Explain line 12"}))
    op2, args2 = calls[-1]
    assert op2 == "run_task"
    assert args2["mode"] == "guide"
    assert args2["text"] == "Explain line 12"


@pytest.mark.skipif(sys.platform != "win32", reason="Windows-only parent PID lifecycle check")
def test_windows_exit_with_app_exits_on_parent_termination():
    import os
    import subprocess
    import time

    parent = subprocess.Popen(
        [sys.executable, "-c", "import time; time.sleep(30)"],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    env = dict(os.environ)
    env["FREEFALL_PARENT_PID"] = str(parent.pid)
    child = subprocess.Popen(
        [
            sys.executable,
            "-c",
            "import time; from freefall.cli import exit_with_app; exit_with_app(); print('READY', flush=True); time.sleep(30)",
        ],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env=env,
    )
    try:
        line = child.stdout.readline().strip()
        assert line == "READY"
        assert child.poll() is None
        t0 = time.perf_counter()
        parent.terminate()
        parent.wait(timeout=5)
        rc = child.wait(timeout=5)
        assert rc == 0
        assert (time.perf_counter() - t0) < 3.0
    finally:
        for p in (parent, child):
            try:
                p.kill()
            except Exception:
                pass


@pytest.mark.parametrize(
    "provider_spec, expected_env",
    [
        ("gemini-live:gemini-4-live", "GEMINI_API_KEY"),
        ("openai-realtime:gpt-realtime-2.1", "OPENAI_API_KEY"),
        ("qwen:qwen3.8-omni-flash-realtime", "DASHSCOPE_API_KEY"),
    ],
)
def test_live_start_missing_api_key_emits_actionable_live_state(monkeypatch, provider_spec, expected_env):
    from freefall.server.session import Session

    for var in ("GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENAI_API_KEY", "DASHSCOPE_API_KEY"):
        monkeypatch.delenv(var, raising=False)

    class DummyWS:
        def __init__(self):
            self.sent = []

        async def send(self, payload):
            if isinstance(payload, str):
                self.sent.append(json.loads(payload))

    async def run():
        ws = DummyWS()
        cfg = Config(provider="fake:demo", decider="local", live_provider=provider_spec)
        s = Session(cfg, ws=ws)
        await s.create({"mode": "guide", "modes": ["dry-run", "guide"], "displays": []})

        # Should NOT crash or raise; should emit actionable live.state error
        await s.receive(json.dumps({"type": "live.start", "data": {"provider": provider_spec}}))
        assert s.live is None
        states = [e["data"] for e in ws.sent if e["type"] == "live.state"]
        assert len(states) == 1
        assert states[0]["on"] is False
        assert states[0]["provider"] == provider_spec
        assert states[0]["error"] == f"Missing {expected_env} \u2014 add it in Settings > Models"
        await s.close()

    asyncio.run(run())


def test_observe_emits_frame_request_when_frame_is_stale():
    from io import BytesIO
    from PIL import Image
    from freefall.server.session import HEADER, Session

    def make_jpeg(color):
        buf = BytesIO()
        Image.new("RGB", (32, 24), color).save(buf, "JPEG")
        return buf.getvalue()

    stale_jpg = make_jpeg("black")
    fresh_jpg = make_jpeg("white")

    async def run():
        requests = []

        class RespondingWS:
            async def send(self, payload):
                if isinstance(payload, str):
                    ev = json.loads(payload)
                    if ev["type"] == "frame.request":
                        requests.append(ev)
                        # Simulate Windows client responding with a fresh frame
                        s.media(HEADER.pack(1, s.clock.now(), 2) + fresh_jpg)

        ws = RespondingWS()
        s = Session(Config(provider="fake:demo", decider="local"), ws=ws)
        await s.create({"mode": "guide", "modes": ["dry-run", "guide"], "displays": []})

        # Push an initial frame and age it past the 1.5s staleness threshold
        s.media(HEADER.pack(1, 0.0, 1) + stale_jpg)
        oldest = s.ring.newest()
        oldest.t = s.clock.now() - 5.0

        obs = await s.call("observe")
        assert len(requests) == 1
        assert obs["seq"] == 2

        # Immediate second observe sees a fresh frame (<1.5s old) -> no extra frame.request
        obs2 = await s.call("observe")
        assert len(requests) == 1
        assert obs2["seq"] == 2
        await s.close()

    asyncio.run(run())


def test_chatgpt_and_claude_fast_effort_defaults_and_env_overrides(monkeypatch):
    monkeypatch.delenv("FREEFALL_CODEX_EFFORT", raising=False)
    monkeypatch.delenv("FREEFALL_CODEX_SERVICE_TIER", raising=False)
    monkeypatch.delenv("FREEFALL_CLAUDE_EFFORT", raising=False)

    assert chatgpt.DEFAULT_EFFORT == "low"
    assert chatgpt.DEFAULT_SERVICE_TIER == "fast"
    p = get_provider("chatgpt:", Config(codex_bin="/nonexistent/codex"))
    assert p.effort == "low"
    assert p.service_tier == "fast"

    monkeypatch.setenv("FREEFALL_CODEX_EFFORT", "medium")
    monkeypatch.setenv("FREEFALL_CODEX_SERVICE_TIER", "off")
    p2 = get_provider("chatgpt:", Config(codex_bin="/nonexistent/codex"))
    assert p2.effort == "medium"
    assert p2.service_tier == ""

    monkeypatch.setenv("FREEFALL_CODEX_EFFORT", "")
    p3 = get_provider("chatgpt:", Config(codex_bin="/nonexistent/codex"))
    assert p3.effort == ""

    cp = get_provider("claude-cli:", Config(claude_bin="/nonexistent/claude"))
    assert cp.effort == "low"
    argv = claude_cli.launch_argv("C:/bin/claude.exe", model="haiku", effort=cp.effort, system_prompt="SYS")
    assert "--effort" in argv and argv[argv.index("--effort") + 1] == "low"
    assert "--disable-slash-commands" in argv

    monkeypatch.setenv("FREEFALL_CLAUDE_EFFORT", "medium")
    cp2 = get_provider("claude-cli:", Config(claude_bin="/nonexistent/claude"))
    assert cp2.effort == "medium"


def test_chatgpt_streams_agent_message_deltas_live_before_turn_completed():
    class MemoryTransport(chatgpt.Transport):
        def __init__(self):
            self.to_codex: asyncio.Queue = asyncio.Queue()
            self.from_codex: asyncio.Queue = asyncio.Queue()
            self.sent: list[dict] = []

        async def send(self, msg):
            self.sent.append(msg)
            await self.to_codex.put(msg)

        async def recv(self):
            return await self.from_codex.get()

        async def close(self):
            await self.from_codex.put(None)

    def note(method, **params):
        return {"method": method, "params": {"threadId": "T1", "turnId": "U1", **params}}

    async def run():
        t = MemoryTransport()
        allow_second = asyncio.Event()

        async def peer():
            while True:
                msg = await t.to_codex.get()
                m, rid = msg.get("method"), msg.get("id")
                if m == "initialize":
                    await t.from_codex.put({"id": rid, "result": {}})
                elif m == "account/read":
                    await t.from_codex.put({"id": rid, "result": {"account": {"type": "chatgpt", "planType": "team"}}})
                elif m == "mcpServerStatus/list":
                    await t.from_codex.put({"id": rid, "result": {"data": [], "nextCursor": None}})
                elif m == "thread/start":
                    await t.from_codex.put({"id": rid, "result": {"thread": {"id": "T1"}}})
                elif m == "turn/start":
                    await t.from_codex.put({"id": rid, "result": {"turn": {"id": "U1", "status": "inProgress"}}})
                    # Emit first complete line, then block before emitting line 2 + turn/completed
                    await t.from_codex.put(note("item/agentMessage/delta", itemId="a1", delta='say "Step 1"'))
                    await t.from_codex.put(note("item/agentMessage/delta", itemId="a1", delta="\nhighlight "))
                    await allow_second.wait()
                    await t.from_codex.put(note("item/agentMessage/delta", itemId="a1", delta="10 20 30 40"))
                    await t.from_codex.put(note("turn/completed", turn={"id": "U1", "status": "completed"}))

        peer_task = asyncio.create_task(peer())
        p = chatgpt.ChatGPTProvider(
            "",
            argv=["codex-live-delta-test", "app-server"],
            transport_factory=lambda argv, cwd: t,
        )
        try:
            gen = p.stream([Message("system", "SYS"), Message("user", "explain")])
            # Must yield line 1 IMMEDIATELY while turn is still in progress!
            first = await asyncio.wait_for(gen.__anext__(), timeout=2.0)
            assert first == 'say "Step 1"\n'
            assert not allow_second.is_set()
            allow_second.set()
            rest = [c async for c in gen]
            assert rest == ["highlight 10 20 30 40\n"]
            turn_req = next(m for m in t.sent if m.get("method") == "turn/start")["params"]
            assert turn_req["effort"] == "low"
            assert turn_req["serviceTier"] == "fast"
        finally:
            peer_task.cancel()
            await chatgpt.close_all()

    asyncio.run(run())


def test_chatgpt_falls_back_cleanly_when_service_tier_is_unsupported():
    class MemoryTransport(chatgpt.Transport):
        def __init__(self):
            self.to_codex: asyncio.Queue = asyncio.Queue()
            self.from_codex: asyncio.Queue = asyncio.Queue()
            self.sent: list[dict] = []

        async def send(self, msg):
            self.sent.append(msg)
            await self.to_codex.put(msg)

        async def recv(self):
            return await self.from_codex.get()

        async def close(self):
            await self.from_codex.put(None)

    async def run():
        t = MemoryTransport()
        turns_seen = []

        async def peer():
            while True:
                msg = await t.to_codex.get()
                m, rid, params = msg.get("method"), msg.get("id"), msg.get("params") or {}
                if m == "initialize":
                    await t.from_codex.put({"id": rid, "result": {}})
                elif m == "account/read":
                    await t.from_codex.put({"id": rid, "result": {"account": {"type": "chatgpt"}}})
                elif m == "mcpServerStatus/list":
                    await t.from_codex.put({"id": rid, "result": {"data": [], "nextCursor": None}})
                elif m == "thread/start":
                    await t.from_codex.put({"id": rid, "result": {"thread": {"id": f"T{len(turns_seen)+1}"}}})
                elif m == "turn/start":
                    turns_seen.append(params)
                    if params.get("serviceTier"):
                        await t.from_codex.put({"id": rid, "error": {"code": -32602, "message": "Unsupported serviceTier"}})
                    else:
                        tid = params["threadId"]
                        await t.from_codex.put({"id": rid, "result": {"turn": {"id": "U2", "status": "inProgress"}}})
                        await t.from_codex.put({"method": "item/agentMessage/delta", "params": {"threadId": tid, "turnId": "U2", "delta": 'done "ok"\n'}})
                        await t.from_codex.put({"method": "turn/completed", "params": {"threadId": tid, "turn": {"id": "U2", "status": "completed"}}})

        peer_task = asyncio.create_task(peer())
        p = chatgpt.ChatGPTProvider(
            "",
            argv=["codex-tier-fallback-test", "app-server"],
            transport_factory=lambda argv, cwd: t,
        )
        try:
            chunks = [c async for c in p.stream([Message("user", "hi")])]
            assert chunks == ['done "ok"\n']
            assert len(turns_seen) == 2
            assert turns_seen[0].get("serviceTier") == "fast"
            assert "serviceTier" not in turns_seen[1]
        finally:
            peer_task.cancel()
            await chatgpt.close_all()

    asyncio.run(run())


def test_doctor_ping_spec_and_serve_pointer_behavior(monkeypatch, capsys):
    from freefall.cli import _resolve_ping_spec, build_parser

    for var in ("OPENAI_API_KEY", "ANTHROPIC_API_KEY", "CLAUDE_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENROUTER_API_KEY"):
        monkeypatch.delenv(var, raising=False)
    monkeypatch.delenv("FREEFALL_DEXTER_URL", raising=False)

    # 1. Targeted fast ping for fake: works both with and without --ping, returns exit 0 with "ok (N ms)"
    for argv in (["doctor", "--ping-spec", "fake:"], ["doctor", "--ping", "--ping-spec", "fake:"]):
        args = build_parser().parse_args(argv)
        rc = args.func(args)
        out = capsys.readouterr().out
        assert rc == 0
        assert "fake:" in out and "ok (" in out and "ms)" in out
        assert "Local OpenAI-compatible servers" not in out

    # 2. Missing API key returns exit 1 with actionable FAIL message
    for spec in ("openai:", "anthropic:", "gemini:", "openrouter:"):
        args = build_parser().parse_args(["doctor", "--ping-spec", spec])
        rc = args.func(args)
        out = capsys.readouterr().out
        assert rc == 1
        assert "FAIL" in out

    # 3. Bare vendor specs resolve to default ping models
    cfg = Config()
    assert asyncio.run(_resolve_ping_spec("openai:", cfg)).startswith("openai:")
    assert asyncio.run(_resolve_ping_spec("anthropic:", cfg)).startswith("anthropic:")
    assert asyncio.run(_resolve_ping_spec("gemini:", cfg)).startswith("gemini:")
    assert asyncio.run(_resolve_ping_spec("openrouter:", cfg)).startswith("openrouter:")
    assert asyncio.run(_resolve_ping_spec("chatgpt:", cfg)) == "chatgpt:"
    assert asyncio.run(_resolve_ping_spec("claude-cli:", cfg)) == "claude-cli:"
    assert asyncio.run(_resolve_ping_spec("fake:", cfg)) == "fake:"

    # 4. `freefall serve --pointer off` and `--pointer dexter` both start cleanly
    seen_cfgs = []

    async def fake_serve(host, port, c):
        seen_cfgs.append(c)

    monkeypatch.setattr("freefall.server.serve", fake_serve)
    for ptr in ("off", "dexter"):
        sargs = build_parser().parse_args(["serve", "--provider", "fake:demo", "--decider", "local", "--pointer", ptr])
        assert sargs.func(sargs) in (None, 0)
    assert len(seen_cfgs) == 2
    assert seen_cfgs[0].pointer == "off"
    assert seen_cfgs[1].pointer == "dexter"
    assert seen_cfgs[1].dexter_url == "ws://127.0.0.1:8770/ws"


def test_brain_local_decider_does_not_stall_on_done_settle():
    import time
    from freefall.act.executor import Executor
    from freefall.act.quartz import DryRunBackend
    from freefall.brain import Brain, BrainConfig
    from freefall.capture.ring import FrameRing
    from freefall.clock import SessionClock
    from freefall.decide.local import LocalDecider
    from freefall.providers.fake import FakeProvider
    from freefall.safety.gate import SafetyGate
    from freefall.safety.killswitch import KillSwitch

    clock = SessionClock()
    ring = FrameRing()
    ring.push(Frame(b"\xff\xd8jpeg", 640, 480, clock.now()), seq=1)
    ks = KillSwitch()
    decider = LocalDecider()
    brain = Brain(
        provider=FakeProvider(script='click 100 100\ndone "clicked"\n'),
        decider=decider,
        ring=ring,
        executor=Executor(DryRunBackend(), clock, ks),
        gate=SafetyGate(decider),
        clock=clock,
        killswitch=ks,
        config=BrainConfig(dry_run=False, app_response_timeout_s=2.0),
        printer=lambda _: None,
    )
    t0 = time.perf_counter()
    res = asyncio.run(brain.run("click button"))
    elapsed = time.perf_counter() - t0
    assert res.status == "done"
    assert elapsed < 0.5  # must NOT block for app_response_timeout_s (2.0s) when using LocalDecider



