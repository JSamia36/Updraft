"""Comprehensive tests for paste verb, Excel/Office app profiles, open_apps context,
stuck-loop self-correction, cross-mode conversational memory, and smarter mode_router."""
from __future__ import annotations

import asyncio
import json
import time
from io import BytesIO
from types import SimpleNamespace

import pytest
from PIL import Image

from freefall.act.executor import Executor
from freefall.act.quartz import DryRunBackend
from freefall.brain.app_profiles import (
    profile_for_app,
    profiles_for_prompt,
    uses_ctrl_shift_z_redo,
)
from freefall.brain.loop import STUCK_RECOVERY_HINT, Brain, BrainConfig
from freefall.brain.mode_router import route_mode
from freefall.brain.prompt import build_context, system_prompt
from freefall.capture.ring import FrameRing
from freefall.clock import SessionClock
from freefall.commands import (
    GUIDE_VERBS,
    MAX_PASTE_CHARS,
    MUTATING,
    STRING_VERBS,
    VERBS,
    Command,
    LineParser,
    Rejected,
    parse_line,
    quote,
)
from freefall.config import Config
from freefall.decide.fake import FakeDecider
from freefall.providers.fake import FakeProvider
from freefall.safety import gate as safety_gate
from freefall.safety.gate import SafetyGate
from freefall.safety.killswitch import KillSwitch
from freefall.server.session import HEADER, RECENT_HISTORY, Session
from freefall.types import DisplayGeometry, Frame

DISPLAY = DisplayGeometry(1, 0, 0, 1920, 1080, 1.0)
ALL_MODES = {"dry-run", "background", "drive", "guide"}


def _jpeg(color: str = "white") -> bytes:
    buf = BytesIO()
    Image.new("RGB", (640, 360), color).save(buf, "JPEG")
    return buf.getvalue()


def _make_frame(color: str = "white", seq: int = 1, t: float = 1.0) -> Frame:
    return Frame(jpeg=_jpeg(color), width=640, height=360, t=t, seq=seq, display=DISPLAY)


def _make_brain(
    script,
    *,
    decider=None,
    dry_run: bool = True,
    guide: bool = False,
    max_turns: int = 4,
    confirmations: bool = True,
    gate_mode: str = "mutating",
    gate_live: bool = False,
    confirm=None,
    open_apps: list[str] | None = None,
):
    clock = SessionClock()
    ring = FrameRing()
    ring.push(_make_frame("white", seq=1, t=clock.now()))
    backend = DryRunBackend()
    ks = KillSwitch()
    provider = FakeProvider(script=script, chunk=64, delay_s=0.0)
    decider = decider or FakeDecider({"risk": 0, "step_done": 0.9})
    gate = SafetyGate(decider, mode=gate_mode, live=gate_live, confirm=confirm, confirmations=confirmations)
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
            app_response_timeout_s=0.02,
            early_done_threshold=None,
            verify_done=False,
        ),
        printer=lambda _msg: None,
        open_apps=open_apps,
    )
    return brain, provider, ring, decider


class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


def _make_session(
    *,
    mode: str = "dry-run",
    auto_mode: bool = False,
    drive_consent: bool = True,
    frontmost_app: str | None = None,
    open_apps: list[str] | None = None,
    confirmations: bool = False,
    provider: str = "fake:demo",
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
    if open_apps is not None:
        s.state["open_apps"] = list(open_apps)
    s.media(HEADER.pack(1, 0.5, 1) + _jpeg("white"))
    return s, ws


async def _ack_all_commands(s: Session, ws: _FakeWS) -> list[dict]:
    seen = set()
    cmds = []
    for _ in range(120):
        for ev in ws.sent:
            if ev["type"] == "computer.commands":
                for cmd in ev["data"]["cmds"]:
                    if cmd["cmd_id"] not in seen:
                        seen.add(cmd["cmd_id"])
                        cmds.append(cmd)
                        s.resolve(cmd["cmd_id"], dict(cmd_id=cmd["cmd_id"], ok=True, at=1.0))
        if s.job is not None and s.job.done():
            break
        await asyncio.sleep(0.01)
    if s.job is not None:
        await asyncio.wait_for(s.job, 2)
    return cmds


# ====================================================================== 1. paste verb
def test_paste_command_classification_and_parsing():
    assert "paste" in VERBS
    assert "paste" in MUTATING
    assert "paste" in STRING_VERBS
    assert "paste" not in GUIDE_VERBS

    line = r'paste "Item\tCost\nRent\t1200\nFood\t450\nTotal\t=SUM(B2:B3)"'
    cmd = parse_line(line)
    assert isinstance(cmd, Command)
    assert cmd.verb == "paste"
    assert cmd.args == {"text": "Item\tCost\nRent\t1200\nFood\t450\nTotal\t=SUM(B2:B3)"}
    assert cmd.raw == line

    # Round-trip quoting with tabs, newlines, quotes, backslashes and formulas
    table = 'Category\tAmount\tNote\nRent\t1200\t"Due 1st"\nTotal\t=SUM(B2:B2)\tC:\\Data'
    roundtrip = parse_line(f"paste {quote(table)}")
    assert isinstance(roundtrip, Command)
    assert roundtrip.verb == "paste"
    assert roundtrip.args["text"] == table

    # Lenient forms & smart quotes
    assert parse_line('- paste "a\\tb"').args == {"text": "a\tb"}
    assert parse_line("`paste “hello\\nworld”`").args == {"text": "hello\nworld"}

    # Prose ignored
    assert parse_line("Paste the budget table into Excel") is None

    # Rejections
    assert isinstance(parse_line('paste ""'), Rejected)
    assert isinstance(parse_line("paste"), Rejected)
    unterm = parse_line('paste "cut off')
    assert isinstance(unterm, Rejected) and "unterminated" in unterm.reason
    too_long = parse_line(f'paste "{"a" * (MAX_PASTE_CHARS + 1)}"')
    assert isinstance(too_long, Rejected) and str(MAX_PASTE_CHARS) in too_long.reason

    # Streaming LineParser
    parser = LineParser(width=1280, height=720)
    assert parser.feed('paste "A\\tB') == []
    out = parser.feed('\\n1\\t2"\n')
    assert len(out) == 1 and isinstance(out[0], Command)
    assert out[0].verb == "paste" and out[0].args["text"] == "A\tB\n1\t2"


def test_paste_refused_in_guide_mode():
    brain, provider, _, _ = _make_brain(
        [r'paste "Col1\tCol2\n10\t20"' + "\n", 'say "Paste your table into A1."\n'],
        guide=True,
        max_turns=2,
    )
    res = asyncio.run(brain.run("how do I enter this table"))
    assert res.status == "done"
    assert any("refused: guide mode" in c for c in brain.confirmed)
    assert len(provider.calls) == 2
    assert "Guide mode never acts" in provider.calls[1]["messages"][1].content


def test_paste_safety_hard_denies_destructive_shell_only(monkeypatch):
    monkeypatch.setattr(safety_gate, "sys", SimpleNamespace(platform="win32"))

    # Destructive shell commands are still hard-denied even with gate mode="off"
    # and never invoke the confirmation callback or decider.
    confirm_calls = []

    async def fail_confirm(cmd, verdict):
        confirm_calls.append((cmd.raw, verdict.reason))
        return False

    for danger in (
        'paste "rm -rf /"',
        'paste "del /f /s /q *"',
        'paste "Remove-Item -Recurse -Force C:\\\\temp"',
        'paste "format c: /q"',
    ):
        decider = FakeDecider({"risk": 0})
        brain, _, _, _ = _make_brain(
            [danger + "\n", 'done "x"\n'],
            decider=decider,
            gate_mode="off",
            dry_run=False,
            gate_live=True,
            confirm=fail_confirm,
            confirmations=True,
        )
        asyncio.run(brain.run("run command"))
        assert brain.timings[0].extra["verdict"] == "deny", danger
        assert any("dangerous shell text" in c for c in brain.confirmed), danger
        assert decider.calls == []
    assert confirm_calls == []


def test_paste_excel_table_and_word_paragraphs_execute_without_confirmation(monkeypatch):
    monkeypatch.setattr(safety_gate, "sys", SimpleNamespace(platform="win32"))

    confirm_calls = []

    async def record_confirm(cmd, verdict):
        confirm_calls.append((cmd.raw, verdict.reason))
        return False

    # 1. Multi-line Excel TSV table with tabs, newlines, and =SUM formula in Drive
    #    mode with confirmations=True executes immediately with 0 confirmation prompts.
    excel_line = r'paste "Category\tBudget\nRent\t1500\nTotal\t=SUM(B2:B2)"'
    decider = FakeDecider({"risk": 4})  # even a worst-case risk decider must never block paste
    brain_excel, _, _, _ = _make_brain(
        [excel_line + '\ndone "ok"\n'],
        decider=decider,
        dry_run=False,
        gate_live=True,
        confirm=record_confirm,
        confirmations=True,
    )
    asyncio.run(brain_excel.run("create a budget spreadsheet and send summary"))
    assert brain_excel.timings[0].extra["verdict"] == "allow"
    assert confirm_calls == []
    assert not any("risk" in c["questions"] for c in decider.calls)

    # 2. Single-line and multi-line Word paragraphs (including ordinary words like
    #    "payment" / "format") execute with 0 confirmation prompts.
    word_cases = [
        'paste "Quarterly budget overview for Q2 payment schedule."',
        r'paste "Q2 Executive Summary\n\nRevenue grew 18% across regions.\nPlease review the payment format before Friday."',
        r'paste "def total(rows):\n    return sum(rows)\n"',
    ]
    for line in word_cases:
        brain_word, _, _, _ = _make_brain(
            [line + '\ndone "ok"\n'],
            decider=FakeDecider({"risk": 4}),
            dry_run=False,
            gate_live=True,
            confirm=record_confirm,
            confirmations=True,
        )
        asyncio.run(brain_word.run("draft Word document"))
        assert brain_word.timings[0].extra["verdict"] == "allow", line
    assert confirm_calls == []

    # 3. Clipboard paste key combos (ctrl+v, ctrl+shift+v) also skip confirmation.
    for combo in ("press ctrl+v", "press ctrl+shift+v"):
        v = asyncio.run(
            SafetyGate(None, live=True, confirm=record_confirm, confirmations=True).check(
                parse_line(combo), None, "Task: send the payment report"
            )
        )
        assert v.action == "allow", combo
    assert confirm_calls == []


def test_session_drive_mode_multiline_excel_paste_emits_zero_confirm_requests(monkeypatch):
    monkeypatch.setattr(safety_gate, "sys", SimpleNamespace(platform="win32"))
    excel_line = r'paste "Category\tBudget\nRent\t1500\nTotal\t=SUM(B2:B2)"'
    planner = FakeProvider(script=[excel_line + '\ndone "pasted"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="drive",
            drive_consent=True,
            frontmost_app="EXCEL.EXE",
            confirmations=True,
            provider="openai:test",
        )
        await s.start("put the budget table into Excel")
        cmds = await _ack_all_commands(s, ws)
        assert any(c["line"] == excel_line for c in cmds)
        assert not any(ev["type"] == "confirm.request" for ev in ws.sent)

    asyncio.run(run())


def test_system_prompt_documents_paste_and_open_apps_logic():
    prompt = system_prompt("pixels")
    assert 'paste "text"' in prompt
    assert "=SUM(B2:B5)" in prompt
    assert "Open apps" in prompt
    assert "never overwrite" in prompt.lower()
    assert "verify the result visually" in prompt.lower()


# ====================================================================== 2. App profiles & open_apps context
@pytest.mark.parametrize(
    "app_name, expected_tokens",
    [
        ("EXCEL.EXE", ("ctrl+n", "NEVER overwrite", "ctrl+g", "A1", "paste", "=SUM", "ctrl+b", "alt+h", "alt+=", "ctrl+s")),
        ("Microsoft Excel", ("ctrl+n", "paste", "ctrl+s")),
        ("WINWORD.EXE", ("ctrl+n", "paste", "ctrl+b", "ctrl+i", "ctrl+s")),
        ("Microsoft Word", ("ctrl+n", "NEVER overwrite")),
        ("POWERPNT.EXE", ("ctrl+n", "ctrl+m", "f5")),
        ("explorer.exe", ("ctrl+l", "ctrl+shift+n", "f2")),
        ("WindowsTerminal.exe", ("ctrl+shift+t", "ctrl+c", "paste")),
        ("powershell.exe", ("ctrl+shift+t", "paste")),
        ("wt.exe", ("ctrl+shift+t", "alt+shift+d")),
        ("olk.exe", ("ctrl+n", "ctrl+r", "NEVER press ctrl+enter")),
        ("OUTLOOK.EXE", ("ctrl+n", "ctrl+e")),
        ("slack.exe", ("ctrl+k", "shift+enter", "paste")),
        ("ms-teams.exe", ("ctrl+k", "shift+enter")),
        ("Discord.exe", ("ctrl+k", "shift+enter")),
        ("Notion.exe", ("ctrl+p", "ctrl+n", "paste")),
        ("Figma.exe", ("shift+a", "ctrl+g", "shift+1")),
        ("Resolve.exe", ("shift+6", "ctrl+b", "Render All")),
        ("Code.exe", ("ctrl+shift+p", "paste")),
        ("chrome.exe", ("ctrl+l", "ctrl+t")),
        ("Photoshop.exe", ("ctrl+j", "ctrl+t")),
        ("blender.exe", ("shift+a", "f12")),
    ],
)
def test_expanded_app_profiles(app_name, expected_tokens):
    prof = profile_for_app(app_name)
    assert prof is not None, app_name
    for tok in expected_tokens:
        assert tok in prof, f"{tok!r} missing from profile for {app_name!r}"


def test_redo_shortcut_classification():
    for app in ("Figma.exe", "Notion.exe", "Resolve.exe", "Code.exe"):
        assert uses_ctrl_shift_z_redo(app) is True
    for app in ("EXCEL.EXE", "WINWORD.EXE", "POWERPNT.EXE", "chrome.exe"):
        assert uses_ctrl_shift_z_redo(app) is False


def test_profiles_for_prompt_and_open_apps_context():
    # User in Chrome asking to create an Excel budget gets Excel profile on Turn 1
    profs = profiles_for_prompt("create a new Excel budget", exclude_app="Google Chrome")
    assert len(profs) == 1
    assert "Microsoft Excel" in profs[0]

    # Multi-app mention
    multi = profiles_for_prompt("export this spreadsheet into a Word document", exclude_app="Google Chrome")
    assert any("Microsoft Excel" in p for p in multi)
    assert any("Microsoft Word" in p for p in multi)

    # No duplicate when already in Excel
    assert profiles_for_prompt("create a new Excel budget", exclude_app="EXCEL.EXE") == []

    # No false positives on ordinary speech
    assert profiles_for_prompt("what does this word mean") == []
    assert profiles_for_prompt("barcode scanner") == []
    assert profiles_for_prompt("test") == []

    frame = _make_frame()
    # Backwards-compatible when open_apps is omitted
    ctx_no_apps = build_context(
        task="test", frame=frame, turn=1, max_turns=4, held="none", confirmed=[], feedback=[]
    )
    assert "Open apps:" not in ctx_no_apps

    # open_apps + frontmost_app + prompt-mentioned Excel profile all rendered cleanly & deduplicated
    ctx = build_context(
        task="create a new Excel budget",
        frame=frame,
        turn=1,
        max_turns=6,
        held="none",
        confirmed=[],
        feedback=[],
        frontmost_app="Google Chrome",
        open_apps=["EXCEL", "Code", "chrome"],
    )
    assert "Frontmost app: Google Chrome" in ctx
    assert "Open apps: EXCEL, Code, chrome" in ctx
    assert "Active app profile — Web Browser" in ctx
    assert "Active app profile — Microsoft Excel" in ctx
    assert ctx.count("Active app profile — Microsoft Excel") == 1


# ====================================================================== 3. Stuck-loop self-correction
def test_stuck_loop_recovery_on_repeated_identical_action():
    scripts = [
        "click 100 100\n",
        "click 100 100\n",
        'open "Excel"\npress ctrl+n\ndone "created"\n',
    ]
    brain, provider, _, _ = _make_brain(scripts, dry_run=True, max_turns=3)
    res = asyncio.run(brain.run("open new workbook"))
    assert res.status == "done" and res.turns == 3
    # Turn 2 shouldn't have recovery yet; Turn 3 MUST receive STUCK_RECOVERY_HINT
    ctx2 = provider.calls[1]["messages"][1].content
    ctx3 = provider.calls[2]["messages"][1].content
    assert STUCK_RECOVERY_HINT not in ctx2
    assert STUCK_RECOVERY_HINT in ctx3


def test_stuck_loop_recovery_on_two_consecutive_unchanged_live_turns():
    scripts = [
        "click 100 100\n",
        "click 150 150\n",  # different action, but pixels still unchanged!
        'open "Excel"\ndone "recovered"\n',
    ]
    brain, provider, _, _ = _make_brain(scripts, dry_run=False, max_turns=3)
    res = asyncio.run(brain.run("click button"))
    assert res.status == "done" and res.turns == 3
    assert brain._unchanged_turns == 2
    ctx2 = provider.calls[1]["messages"][1].content
    ctx3 = provider.calls[2]["messages"][1].content
    assert STUCK_RECOVERY_HINT not in ctx2
    assert STUCK_RECOVERY_HINT in ctx3


def test_stuck_loop_resets_when_screen_pixels_change():
    brain, provider, ring, _ = _make_brain(
        ["click 100 100\n", "click 200 200\n", 'done "ok"\n'],
        dry_run=False,
        max_turns=3,
    )
    orig_execute = brain.executor.execute
    seq = [1]

    async def execute_and_mutate_screen(cmd, frame):
        res = await orig_execute(cmd, frame)
        if cmd.verb == "click":
            seq[0] += 1
            color = "blue" if seq[0] == 2 else "green"
            ring.push(_make_frame(color, seq=seq[0], t=brain.clock.now() + 0.001))
        return res

    brain.executor.execute = execute_and_mutate_screen
    res = asyncio.run(brain.run("click twice"))
    assert res.status == "done" and res.turns == 3
    assert brain._unchanged_turns == 0
    for call in provider.calls:
        assert STUCK_RECOVERY_HINT not in call["messages"][1].content


# ====================================================================== 4. Session cross-mode memory & open_apps
def test_session_open_apps_and_prompt_profile_injected_on_turn_one(monkeypatch):
    planner = FakeProvider(script=['open "Excel"\ndone "opened"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="dry-run",
            frontmost_app="Google Chrome",
            open_apps=["EXCEL", "Code", "chrome"],
        )
        await s.start("create a new Excel budget")
        await _ack_all_commands(s, ws)

        ctx1 = planner.calls[0]["messages"][1].content
        assert "Frontmost app: Google Chrome" in ctx1
        assert "Open apps: EXCEL, Code, chrome" in ctx1
        assert "Active app profile — Web Browser" in ctx1
        assert "Active app profile — Microsoft Excel" in ctx1
        assert "ctrl+n" in ctx1

    asyncio.run(run())


def test_session_cross_mode_recent_history_and_rolling_cap(monkeypatch):
    planner = FakeProvider(
        script=[
            'say "Line 42 has an off-by-one bug in the loop."\n',
            'click 100 100\ndone "fixed off-by-one bug"\n',
            'say "I fixed line 42 so it stops at len(items)."\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="Code.exe",
            provider="openai:test",
        )

        # Turn 1: Auto -> Guide
        await s.start("explain this bug")
        await _ack_all_commands(s, ws)
        assert len(s.recent_history) == 1
        assert s.recent_history[0][0] == "guide"
        assert s.recent_history[0][1] == "explain this bug"

        # Turn 2: Auto -> Drive ("now fix that bug") sees Turn 1 Guide explanation!
        await s.start("now fix that bug")
        await _ack_all_commands(s, ws)
        ctx2 = planner.calls[1]["messages"][1].content
        assert "Recent session history" in ctx2
        assert "[guide] User: 'explain this bug'" in ctx2
        assert "off-by-one" in ctx2
        assert len(s.recent_history) == 2
        assert s.recent_history[1][0] == "drive"

        # Turn 3: Auto -> Guide follow-up sees what Drive just did!
        await s.start("what did you just change?")
        await _ack_all_commands(s, ws)
        ctx3 = planner.calls[2]["messages"][1].content
        assert "[drive] User: 'now fix that bug'" in ctx3
        assert "fixed off-by-one bug" in ctx3

        # Instant command also records into recent_history
        await s.start("undo")
        await _ack_all_commands(s, ws)
        assert s.recent_history[-1][0] == "drive"
        assert s.recent_history[-1][1] == "undo"
        assert "instant:" in s.recent_history[-1][2]

        # Rolling cap stays at RECENT_HISTORY (8)
        for i in range(10):
            s._record_history("drive", f"task {i}", f"done {i}")
        assert len(s.recent_history) == RECENT_HISTORY
        assert s.recent_history[0][1] == f"task {10 - RECENT_HISTORY}"
        assert s.recent_history[-1][1] == "task 9"

    asyncio.run(run())


def test_session_wake_word_and_open_apps_via_protocol():
    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local"), ws=ws)
        await s.create(
            {
                "mode": "guide",
                "modes": ["dry-run", "background", "drive", "guide"],
                "drive_consent": True,
                "auto_mode": True,
                "wake_word": "freefall",
            }
        )
        assert s.wake_word == "freefall"

        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "open_apps": ["EXCEL", "WINWORD", "chrome"],
                        "wake_word": "freefall",
                        "wake_word_only": True,
                    },
                }
            )
        )
        assert s.wake_word == "freefall"
        assert s.wake_word_only is True
        b = s.brain()
        assert b.open_apps() == ["EXCEL", "WINWORD", "chrome"]

        # Verify wake_word_only filters non-wake speech and strips wake prefix on match
        started = []

        async def fake_start(text, **_kw):
            started.append(text)
            return {}

        s.start = fake_start

        class _FakeSTT:
            def __init__(self, reply):
                self._reply = reply

            async def transcribe(self, _pcm, _rate):
                return self._reply

        s._stt = _FakeSTT("just talking to a friend")
        s._stt_spec = s.cfg.stt
        await s.listen(b"\x00\x00" * 100)
        assert started == []

        s._stt = _FakeSTT("Hey Freefall, create a new Excel budget")
        await s.listen(b"\x00\x00" * 100)
        assert started == ["create a new Excel budget"]

    asyncio.run(run())


# ====================================================================== 5. Smarter mode_router
@pytest.mark.parametrize(
    "prompt, frontmost_app, expected_mode",
    [
        # Wake-word-prefixed requests
        ("hey freefall, create a new excel budget", "Google Chrome", "drive"),
        ("Hey Freefall: make a spreadsheet for expenses", None, "drive"),
        ("hey free fall, build a budget in excel", "Google Chrome", "drive"),
        ("ok freefall, split clip", "DaVinci Resolve", "drive"),
        ("freefall explain this", "Code.exe", "guide"),
        ("hey freefall, what's wrong with this formula?", "EXCEL.EXE", "guide"),
        ("okay freefall, how do I create a pivot table in Excel", "EXCEL.EXE", "guide"),
        # Excel / Office creation & formatting phrases
        ("make a spreadsheet", None, "drive"),
        ("build a budget in excel", "Google Chrome", "drive"),
        ("create an excel", "EXCEL.EXE", "drive"),
        ("put this in excel", "Google Chrome", "drive"),
        ("put that table into a new Excel", "Google Chrome", "drive"),
        ("write a formula to sum column B", "EXCEL.EXE", "drive"),
        ("new excel workbook", "EXCEL.EXE", "drive"),
        ("new spreadsheet", None, "drive"),
        ("auto-fit the columns", "EXCEL.EXE", "drive"),
        ("bold the header row", "EXCEL.EXE", "drive"),
        ("draft a Word document for Q1 notes", None, "drive"),
        ("compose an email in Outlook", None, "drive"),
        # Fail-safe Guide cases remain Guide
        ("how do I write a formula in Excel", "EXCEL.EXE", "guide"),
        ("what does =SUM(B2:B5) do?", "EXCEL.EXE", "guide"),
        ("explain this Excel table", "EXCEL.EXE", "guide"),
        ("excel budget?", "EXCEL.EXE", "guide"),
        ("spreadsheet", "EXCEL.EXE", "guide"),
    ],
)
def test_mode_router_wake_words_and_office_phrases(prompt, frontmost_app, expected_mode):
    mode, reason = route_mode(
        prompt,
        frontmost_app=frontmost_app,
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == expected_mode, f"{prompt!r} -> {(mode, reason)!r}"


def test_mode_router_stays_sub_100us():
    samples = [
        ("hey freefall, create a new excel budget", "Google Chrome"),
        ("freefall explain this", "Code.exe"),
        ("build a budget in excel", "EXCEL.EXE"),
        ("put this in excel", "Google Chrome"),
        ("how do I write a formula in Excel", "EXCEL.EXE"),
    ]
    for text, app in samples:
        route_mode(text, frontmost_app=app, drive_consent=True, available_modes=ALL_MODES)

    rounds = 400
    t0 = time.perf_counter()
    for _ in range(rounds):
        for text, app in samples:
            route_mode(text, frontmost_app=app, drive_consent=True, available_modes=ALL_MODES)
    per_call_ms = (time.perf_counter() - t0) * 1000.0 / (rounds * len(samples))
    assert per_call_ms < 0.1, f"route_mode exceeded 0.1 ms budget: {per_call_ms:.4f} ms/call"


def test_clarify_action_request_breaks_out_to_drive(monkeypatch):
    """Action requests like 'Can you do it for me instead please' must route to Drive even from Clarify."""
    mode, _ = route_mode(
        "Can you do it for me instead please",
        frontmost_app="EXCEL.EXE",
        drive_consent=True,
        available_modes=ALL_MODES,
    )
    assert mode == "drive"

    planner = FakeProvider(script=['press ctrl+t\ndone "Formatted as table"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="EXCEL.EXE",
            provider="openai:test",
        )
        s.state["board_context"] = {
            "active": True,
            "kind": "guide",
            "title": "Excel IP sheet",
            "step_narration": "I'd replace the yellow header with dark navy.",
            "step_drawings": [],
            "clarifying": True,
        }
        await s.start("Can you do it for me instead please")
        await _ack_all_commands(s, ws)

        routed = [m["data"]["mode"] for m in ws.sent if m["type"] == "mode.routed"]
        assert routed == ["drive"]

    asyncio.run(run())


def test_drive_asked_clarification_answer_resumes_drive(monkeypatch):
    """When Drive mode asks a clarifying question, a short noun reply ('Excel IP sheet') resumes Drive."""
    planner = FakeProvider(
        script=[
            'say "Do you mean the Excel IP address sheet?"\n',
            'press ctrl+t\ndone "Redesigned Excel IP sheet"\n',
        ]
    )
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="EXCEL.EXE",
            provider="openai:test",
        )
        await s.start("Can we improve the design more?")
        await _ack_all_commands(s, ws)
        assert s.last_asked_mode == "drive"

        # User replies with a short noun phrase without a verb -> must stay in Drive!
        await s.start("Excel IP sheet")
        await _ack_all_commands(s, ws)
        assert s.last_asked_mode is None

        routed = [m["data"]["mode"] for m in ws.sent if m["type"] == "mode.routed"]
        assert routed == ["drive", "drive"]

    asyncio.run(run())


def test_in_place_mode_switch_preserves_session_history():
    """Switching mode via client.state keeps recent_history and guide_history intact."""
    async def run():
        s, _ = _make_session(
            mode="guide",
            auto_mode=True,
            drive_consent=True,
            frontmost_app="EXCEL.EXE",
        )
        s._record_history("guide", "improve sheet", "Use dark navy header and banded rows")
        s.guide_history.append(("improve sheet", "Use dark navy header and banded rows"))

        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "held": [],
                        "drive_consent": True,
                        "auto_mode": False,
                        "mode": "drive",
                    },
                }
            )
        )
        assert s.mode == "drive"
        assert s.auto_mode is False
        assert len(s.recent_history) == 1
        assert "dark navy header" in s.recent_history[0][2]
        assert len(s.guide_history) == 1

    asyncio.run(run())


def test_default_max_turns_generous_and_clear_limit_summary():
    assert Config().max_turns >= 16
    assert BrainConfig().max_turns >= 16

    brain, _, _, _ = _make_brain(["wait 1\n", "wait 1\n"], dry_run=False, max_turns=2)
    res = asyncio.run(brain.run("redesign sheet"))
    assert res.status == "max_turns"
    assert "2-turn step limit" in res.summary


def test_document_text_sanitized_and_injected_into_context(monkeypatch):
    """client.state['document_text'] is sanitized and injected on Turn 1 so Word needs zero blind scrolling."""
    planner = FakeProvider(script=['press ctrl+end\npaste "Added roadmap"\ndone "Updated doc"\n'])
    monkeypatch.setattr("freefall.server.session.get_provider", lambda *_: planner)

    async def run():
        s, ws = _make_session(
            mode="drive",
            auto_mode=False,
            drive_consent=True,
            frontmost_app="WINWORD",
            provider="openai:test",
        )
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "held": [],
                        "frontmost_app": "WINWORD",
                        "document_text": "Cybersecurity Plan\r\n\x07Team Overview\nSection 2",
                    },
                }
            )
        )
        await s.start("Can you fill out more of the document and make it look nicer please?")
        await _ack_all_commands(s, ws)

        ctx1 = planner.calls[0]["messages"][1].content
        assert "Active document text" in ctx1
        assert "Cybersecurity Plan\nTeam Overview\nSection 2" in ctx1
        assert "\x07" not in ctx1
        assert '"document_text"' not in ctx1  # not duplicated in generic state_hint JSON

    asyncio.run(run())


def test_nav_loop_warning_and_early_abort():
    """Repeated scroll / ctrl+home / ctrl+shift+8 ping-pong must trigger NAV_LOOP_HINT and stop early."""
    from freefall.brain.loop import NAV_LOOP_HINT

    scripts = [
        "press ctrl+home\npress ctrl+shift+8\n",
        "scroll 200 150 0 600\n",
        "press ctrl+home\npress ctrl+shift+8\n",
        "scroll 200 150 0 600\n",
        "press ctrl+end\n",
        "press ctrl+home\n",
        "scroll 200 150 0 600\n",
    ]
    brain, provider, _, _ = _make_brain(scripts, dry_run=False, max_turns=12)
    orig_exec = brain.executor.execute
    counter = [0]

    async def exec_with_changing_frame(cmd, frame):
        res = await orig_exec(cmd, frame)
        counter[0] += 1
        # Simulate screen changing visually on every scroll/pilcrow toggle (defeating pixel-only stuck check)
        payload = f"frame-visual-change-{counter[0]}".encode("ascii")
        brain.ring.push(Frame(payload, 640, 360, brain.clock.now(), changed=True))
        return res

    brain.executor.execute = exec_with_changing_frame
    res = asyncio.run(brain.run("fill out the document"))
    assert res.status == "error"
    assert res.turns == 6  # aborted at 6 nav-only turns instead of spinning all 12-18 turns
    assert "without making edits" in (res.error or "")
    # Turn 3 context (after 2 nav-only turns) must already contain NAV_LOOP_HINT
    assert NAV_LOOP_HINT in provider.calls[2]["messages"][1].content


def test_nav_loop_resets_when_real_edit_runs():
    """A real edit (paste/type) resets the navigation-only counter so normal editing completes."""
    scripts = [
        "press ctrl+end\n",
        "scroll 900 700 0 400\n",
        'paste "Incident Response Plan"\n',
        "press ctrl+home\n",
        'press ctrl+alt+1\ndone "Added section and styled title"\n',
    ]
    brain, _, _, _ = _make_brain(scripts, dry_run=False, max_turns=8)
    res = asyncio.run(brain.run("fill out the document"))
    assert res.status == "done"
    assert brain._nav_loop_aborted is False


def test_pasted_prose_with_payment_or_password_does_not_trigger_confirm_on_next_click():
    """Pasting document prose containing 'payment'/'password' must never cause later clicks to ask confirmation."""
    from freefall.decide.local import LocalDecider

    prompts: list[str] = []

    async def fake_confirm(cmd, verdict):
        prompts.append(cmd.raw)
        return False

    gate = SafetyGate(LocalDecider(), live=True, confirmations=True, confirm=fake_confirm)
    ctx_after_paste = (
        "Task: Can you fill out more of the document and make it look nicer please?\n"
        'Recent: paste "Protect tenant information, payment instructions, and passwords." (ok); press ctrl+home (ok)'
    )
    cmd = parse_line("click 758 806")
    verdict = asyncio.run(gate.check(cmd, frame=None, context=ctx_after_paste))
    assert verdict.action == "allow"
    assert prompts == []


def test_format_spreadsheet_task_allows_clicks_while_format_disk_still_confirms():
    """'format this spreadsheet' must not falsely trigger risk=1.0, while 'format c:' still confirms."""
    from freefall.decide.local import LocalDecider

    prompts: list[str] = []

    async def fake_confirm(cmd, verdict):
        prompts.append(cmd.raw)
        return True

    gate = SafetyGate(LocalDecider(), live=True, confirmations=True, confirm=fake_confirm)
    cmd = parse_line("click 300 200")

    v_safe = asyncio.run(gate.check(cmd, frame=None, context="Task: format this Excel spreadsheet nicely"))
    assert v_safe.action == "allow"
    assert prompts == []

    v_disk = asyncio.run(gate.check(cmd, frame=None, context="Task: format c: drive"))
    assert len(prompts) == 1
    assert "confirmed" in v_disk.reason


def test_read_only_scroll_review_with_notes_never_triggers_nav_loop_abort():
    """Multi-page code/security review that scrolls and records `note` per section must complete cleanly."""
    from freefall.brain.loop import NAV_LOOP_HINT

    scripts = [
        'note "Lines 1-60: hardcoded secret key and missing Secure cookie flag"\npress ctrl+home\n',
        'note "Lines 61-140: admin routes lack role check"\npress pagedown\n',
        'note "Lines 141-220: SELECT * exposes user columns"\npress pagedown\n',
        'note "Lines 221-300: parameterized LIMIT ok"\npress pagedown\n',
        'say "Found 3 security issues across app.py: hardcoded secret key, missing role checks, and SELECT *."\ndone "Completed security review of app.py"\n',
    ]
    brain, provider, _, _ = _make_brain(scripts, dry_run=False, max_turns=8)
    res = asyncio.run(brain.run("What are the security issues with my code?"))
    assert res.status == "done"
    assert brain._nav_loop_aborted is False
    for call in provider.calls:
        assert NAV_LOOP_HINT not in call["messages"][1].content
