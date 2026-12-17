"""v0.6.0 upgrade tests: Office COM Excel/Word redesign bridge, commands, safety,
workflow presets, MCP tool, Whisper STT/Updraft wake word, and doctor checks."""
from __future__ import annotations

import asyncio
import sys
from types import SimpleNamespace

import pytest

from freefall.audio.stt import DEFAULT_INITIAL_PROMPT, normalize_transcript, strip_wake_word
from freefall.brain.workflow_presets import match_workflow_preset
from freefall.cli import collect_doctor_report
from freefall.commands import Command, OFFICE_VERBS, Rejected, format_command, parse_line
from freefall.config import Config
from freefall.decide.local import LocalDecider
from freefall.integrations import office
from freefall.safety.gate import SafetyGate
from freefall.server.dispatch import WireSink
from freefall.server.session import Session
from freefall.types import Frame


# ------------------------------------------------------------------ Mock Office COM objects
class _FakeFont:
    def __init__(self):
        self.Name = ""
        self.Size = 11.0
        self.Bold = False
        self.Color = 0


class _FakeInterior:
    def __init__(self):
        self.Color = 0


class _FakeBorders:
    def __init__(self):
        self.LineStyle = 0
        self.Weight = 0
        self.Color = 0
        self.Enable = False


class _FakeRange:
    def __init__(self, value=None):
        self.Value = value
        self.Font = _FakeFont()
        self.Interior = _FakeInterior()
        self.Borders = _FakeBorders()
        self.VerticalAlignment = 0
        self.HorizontalAlignment = 0
        self.WrapText = False
        self.Row = 1
        self.Column = 1
        self.Rows = SimpleNamespace(Count=0, AutoFit=lambda: None)
        self.Columns = SimpleNamespace(Count=0, AutoFit=lambda: None)
        self.autofit_called = False
        self.autofilter_called = False
        self.selected = False

    def AutoFilter(self):
        self.autofilter_called = True

    def Select(self):
        self.selected = True


class _FakeExcelApp:
    def __init__(self, grid: list[list]):
        self.ScreenUpdating = True
        self.grid = grid
        self.ranges: dict[tuple[int, int, int, int], _FakeRange] = {}
        self.col_objs: dict[int, SimpleNamespace] = {}
        self.row_objs: dict[int, SimpleNamespace] = {}
        self.ActiveWindow = SimpleNamespace(FreezePanes=False)
        used = _FakeRange(tuple(tuple(r) for r in grid))
        used.Row = 1
        used.Column = 1
        used.Rows = SimpleNamespace(Count=len(grid), AutoFit=lambda: None)
        used.Columns = SimpleNamespace(Count=max((len(r) for r in grid), default=0), AutoFit=lambda: None)
        self.ws = SimpleNamespace(
            Name="IP Addresses",
            UsedRange=used,
            AutoFilterMode=False,
            Cells=self._cells,
            Range=self._range,
            Columns=self._col,
            Rows=self._row,
        )
        self.ActiveWorkbook = SimpleNamespace(Name="Network-Inventory.xlsx")
        self.ActiveSheet = self.ws

    def _cells(self, r: int, c: int):
        return SimpleNamespace(_r=r, _c=c, Select=lambda: None)

    def _range(self, c1, c2):
        key = (c1._r, c1._c, c2._r, c2._c)
        if key not in self.ranges:
            sub = [
                tuple(self.grid[r - 1][c1._c - 1 : c2._c])
                for r in range(c1._r, min(c2._r, len(self.grid)) + 1)
            ]
            self.ranges[key] = _FakeRange(tuple(sub))
        return self.ranges[key]

    def _col(self, idx: int):
        if idx not in self.col_objs:
            self.col_objs[idx] = SimpleNamespace(ColumnWidth=10.0)
        return self.col_objs[idx]

    def _row(self, idx: int):
        if idx not in self.row_objs:
            self.row_objs[idx] = SimpleNamespace(RowHeight=15.0)
        return self.row_objs[idx]


class _FakeWordParagraph:
    def __init__(self, text: str, style_name: str = "Normal"):
        self.Range = SimpleNamespace(Text=text + "\r")
        self.Style = SimpleNamespace(NameLocal=style_name)


class _FakeWordRow:
    def __init__(self):
        self.Shading = SimpleNamespace(BackgroundPatternColor=0)
        self.Range = SimpleNamespace(Font=_FakeFont())


class _FakeWordTable:
    def __init__(self, n_rows: int = 3):
        self.Borders = _FakeBorders()
        self.Range = SimpleNamespace(Font=_FakeFont())
        self._rows = [_FakeWordRow() for _ in range(n_rows)]
        self.Rows = self._rows_accessor()

    def _rows_accessor(self):
        rows = self._rows

        class _Coll:
            Count = len(rows)

            def __call__(self, i: int):
                return rows[i - 1]

        return _Coll()


class _FakeWordApp:
    def __init__(self, paras: list[tuple[str, str]], n_tables: int = 1):
        self.ScreenUpdating = True
        self.undo_events: list[str] = []
        self.UndoRecord = SimpleNamespace(
            StartCustomRecord=lambda name: self.undo_events.append(f"start:{name}"),
            EndCustomRecord=lambda: self.undo_events.append("end"),
        )
        self._styles: dict[str, SimpleNamespace] = {}
        for name in ("Normal", "Title", "Heading 1", "Heading 2", "Heading 3"):
            self._styles[name] = SimpleNamespace(
                NameLocal=name,
                Font=_FakeFont(),
                ParagraphFormat=SimpleNamespace(
                    SpaceBefore=0.0,
                    SpaceAfter=0.0,
                    LineSpacingRule=0,
                    LineSpacing=12.0,
                    KeepWithNext=False,
                ),
            )
        self._paras = [_FakeWordParagraph(t, s) for t, s in paras]
        self._tables = [_FakeWordTable(3) for _ in range(n_tables)]

        paras_list = self._paras
        tables_list = self._tables
        styles_map = self._styles

        class _Paras:
            Count = len(paras_list)

            def __call__(self, i: int):
                return paras_list[i - 1]

        class _Tables:
            Count = len(tables_list)

            def __call__(self, i: int):
                return tables_list[i - 1]

        self.ActiveDocument = SimpleNamespace(
            Name="Cybersecurity Plan.docx",
            PageSetup=SimpleNamespace(TopMargin=72.0, BottomMargin=72.0, LeftMargin=72.0, RightMargin=72.0),
            Styles=lambda name: styles_map[name],
            Paragraphs=_Paras(),
            Tables=_Tables(),
        )


# ------------------------------------------------------------------ 1. Office COM Bridge tests
def test_detect_header_row_offset_with_banner_rows():
    rows = [
        ["Clise Properties Network Plan", None, None, None],
        ["Subnet: 10.0.1.0/24", "Gateway: 10.0.1.1", None, None],
        [None, None, None, None],
        ["IP Address", "Device Name", "MAC Address", "Switch Port"],
        ["10.0.1.10", "Core Switch", "AA:BB:CC:DD:EE:01", "Port 1"],
        ["10.0.1.11", "File Server", "AA:BB:CC:DD:EE:02", "Port 2"],
    ]
    assert office.detect_header_row_offset(rows) == 3


def test_read_excel_snapshot_and_redesign_excel_sheet():
    grid = [
        ["Clise Properties IP Sheet", None, None, None],
        ["IP Address", "Device", "MAC Address", "Notes"],
        ["10.0.1.10", "Firewall", "00:11:22:33:44:55", "Main edge router"],
        ["10.0.1.11", "Fileserver", "00:11:22:33:44:66", "Primary SMB share"],
        ["10.0.1.12", "Backup NAS", "00:11:22:33:44:77", "Nightly offsite sync"],
    ]
    app = _FakeExcelApp(grid)
    snap = office.read_excel_snapshot(app=app)
    assert snap["ok"] is True
    assert snap["workbook"] == "Network-Inventory.xlsx"
    assert snap["sheet"] == "IP Addresses"
    assert snap["header_row"] == 2
    assert "Firewall" in snap["text"]

    res = office.redesign_excel_sheet("navy", app=app)
    assert res["ok"] is True
    assert res["theme"] == "navy"
    assert res["header_row"] == 2
    assert app.ScreenUpdating is True  # restored cleanly
    assert app.ActiveWindow.FreezePanes is True
    # Header row 2 got deep navy background + white bold text
    hdr = app.ranges[(2, 1, 2, 4)]
    assert hdr.Font.Bold is True
    assert hdr.Interior.Color == office._THEMES["navy"]["primary"]
    assert hdr.Font.Color == office._THEMES["navy"]["white"]
    # Alternating data row shading (row 3 white, row 4 zebra, row 5 white)
    assert app.ranges[(3, 1, 3, 4)].Interior.Color == office._THEMES["navy"]["white"]
    assert app.ranges[(4, 1, 4, 4)].Interior.Color == office._THEMES["navy"]["zebra"]
    assert app.ranges[(5, 1, 5, 4)].Interior.Color == office._THEMES["navy"]["white"]
    # Columns got +3 padding (10 + 3 = 13)
    assert app.col_objs[1].ColumnWidth == 13.0


def test_polish_word_document_preserves_text_and_uses_single_undo():
    app = _FakeWordApp(
        [
            ("Clise Properties Cybersecurity Plan", "Normal"),
            ("Executive Summary", "Normal"),
            ("This plan establishes a 90-day security baseline across all critical property systems.", "Normal"),
            ("Team Overview", "Heading 1"),
            ("IT consists of two full-time engineers and one part-time systems administrator.", "Normal"),
        ],
        n_tables=1,
    )
    res = office.polish_word_document("forest", app=app)
    assert res["ok"] is True
    assert res["theme"] == "forest"
    assert res["headings_styled"] == 2  # Title + Executive Summary promoted; Team Overview kept as Heading 1
    assert res["tables_styled"] == 1
    assert app.ScreenUpdating is True
    assert app.undo_events == ["start:Updraft Document Polish", "end"]
    assert app.ActiveDocument.PageSetup.TopMargin == 61.2
    assert app._paras[0].Style.NameLocal == "Title"
    assert app._paras[1].Style.NameLocal == "Heading 2"
    assert app._paras[2].Style.NameLocal == "Normal"
    assert app._paras[3].Style.NameLocal == "Heading 1"
    # Table header shaded with forest primary
    assert app._tables[0]._rows[0].Shading.BackgroundPatternColor == office._THEMES["forest"]["primary"]


# ------------------------------------------------------------------ 2. Commands, Gate, WireSink & Workflow Presets
def test_office_commands_parse_format_and_safety_gate():
    c1 = parse_line("excel_redesign")
    assert isinstance(c1, Command) and c1.verb == "excel_redesign" and c1.args["theme"] == "navy"
    assert format_command(c1) == "excel_redesign navy"

    c2 = parse_line("word_polish slate")
    assert isinstance(c2, Command) and c2.verb == "word_polish" and c2.args["theme"] == "slate"
    assert format_command(c2) == "word_polish slate"

    bad = parse_line("excel_redesign neonpink")
    assert isinstance(bad, Rejected)

    # Non-destructive Office polish commands never pop up a confirmation prompt
    prompts: list[str] = []

    async def fake_confirm(cmd, verdict):
        prompts.append(cmd.raw)
        return False

    gate = SafetyGate(LocalDecider(), live=True, confirmations=True, confirm=fake_confirm)
    for cmd in (c1, c2):
        verdict = asyncio.run(gate.check(cmd, frame=None, context="Task: redesign this spreadsheet"))
        assert verdict.action == "allow"
    assert prompts == []


def test_wire_sink_executes_office_commands_and_respects_modes(monkeypatch):
    class _FakeWS:
        def __init__(self):
            self.sent: list[dict] = []

        async def send(self, msg):
            import json
            if isinstance(msg, str):
                self.sent.append(json.loads(msg))

    called: list[tuple[str, str]] = []
    monkeypatch.setattr(
        office,
        "redesign_excel_sheet",
        lambda theme="navy": (called.append(("excel", theme)), {"ok": True, "summary": f"Redesigned ({theme})"})[1],
    )

    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local", confirmations=False), ws=ws)
        s.modes = {"dry-run", "guide", "background", "drive"}
        s.consent = True
        frame = Frame(b"jpg", 640, 360, 0.1)
        sink = WireSink(s)
        cmd = parse_line("excel_redesign slate")

        # Guide mode refuses
        s.mode = "guide"
        r_guide = await sink.execute(cmd, frame)
        assert r_guide.error and "guide_mode" in r_guide.error
        assert called == []

        # Dry-run simulates without touching COM
        s.mode = "dry-run"
        r_dry = await sink.execute(cmd, frame)
        assert r_dry.error is None
        assert called == []

        # Drive mode executes bridge and requests a fresh screenshot
        s.mode = "drive"
        r_drive = await sink.execute(cmd, frame)
        assert r_drive.error is None
        assert called == [("excel", "slate")]
        assert any(m["type"] == "frame.request" for m in ws.sent)

    asyncio.run(run())


def test_office_workflow_presets_match():
    p_xl = match_workflow_preset("This spreadsheet is hard to read, can you redesign it?", frontmost_app="EXCEL")
    assert p_xl is not None and p_xl.id == "redesign_excel_sheet"

    p_wd = match_workflow_preset("Can you fill out more of the document and make it look nicer?", frontmost_app="WINWORD")
    assert p_wd is not None and p_wd.id == "polish_word_document"


# ------------------------------------------------------------------ 3. Whisper STT, Wake Word & Doctor
def test_stt_updraft_vocabulary_and_wake_word():
    assert "Updraft" in DEFAULT_INITIAL_PROMPT
    assert "DevTools" in DEFAULT_INITIAL_PROMPT
    assert "subnetting" in DEFAULT_INITIAL_PROMPT

    assert normalize_transcript("hey up draft open dev tools and check flex box") == "hey Updraft open DevTools and check flexbox"
    assert normalize_transcript("explain sub netting on the white board in c sharp") == "explain subnetting on the whiteboard in C#"

    matched, rem = strip_wake_word("Hey Updraft, redesign this spreadsheet")
    assert matched is True and rem == "redesign this spreadsheet"
    matched2, rem2 = strip_wake_word("Hey Freefall, explain this code")
    assert matched2 is True and rem2 == "explain this code"


def test_doctor_report_includes_microphone_and_office_bridge():
    report = collect_doctor_report(Config(provider="fake:demo", decider="local"))
    names = {c["name"] for c in report["checks"]}
    assert "microphone" in names
    assert "microphone_count" in report
    if sys.platform == "win32":
        assert "office_bridge" in names
        assert "office" in report
        assert report["office"]["available"] is True


# ------------------------------------------------------------------ 4. v0.6.1 Instant Office Voice Shortcuts & Mode Routing
def test_instant_office_shortcuts_strict_matching():
    from freefall import instant
    from freefall.brain.mode_router import route_mode

    if sys.platform != "win32":
        return

    # Pure Excel formatting -> 0-ms excel_redesign
    i1 = instant.match("Redesign this spreadsheet", frontmost_app="Chrome")
    assert i1 is not None and i1.kind == "excel_redesign" and i1.text == "navy"
    assert instant.plan(i1, 1280, 720) == ["excel_redesign navy"]

    i2 = instant.match("Hey Updraft, format this sheet in forest theme", frontmost_app="EXCEL")
    assert i2 is not None and i2.kind == "excel_redesign" and i2.text == "forest"
    assert instant.plan(i2, 1280, 720) == ["excel_redesign forest"]

    i3 = instant.match("This spreadsheet is hard to read, could you fix it for me?", frontmost_app="EXCEL")
    assert i3 is not None and i3.kind == "excel_redesign" and i3.text == "navy"

    i4 = instant.match("Make this excel sheet look cleaner in slate", frontmost_app="FreefallWindows")
    assert i4 is not None and i4.kind == "excel_redesign" and i4.text == "slate"

    # Pure Word formatting -> 0-ms word_polish
    w1 = instant.match("Polish this Word document in slate", frontmost_app="Chrome")
    assert w1 is not None and w1.kind == "word_polish" and w1.text == "slate"
    assert instant.plan(w1, 1280, 720) == ["word_polish slate"]

    w2 = instant.match("Format document", frontmost_app="WINWORD")
    assert w2 is not None and w2.kind == "word_polish" and w2.text == "navy"

    # VS Code "format document" MUST still map to Shift+Alt+F, NOT word_polish!
    code_fmt = instant.match("Format document", frontmost_app="Code")
    assert code_fmt is not None and code_fmt.kind == "press" and code_fmt.keys == ("shift", "option", "f")

    # Content/data/explanation requests MUST NEVER be intercepted by 0-ms formatting shortcut!
    assert instant.match("Can you fill out more of the document and make it look nicer please?", frontmost_app="WINWORD") is None
    assert instant.match("Add a SUM formula and format this sheet", frontmost_app="EXCEL") is None
    assert instant.match("Explain why this spreadsheet has errors", frontmost_app="EXCEL") is None
    assert instant.match("Sort this spreadsheet by revenue", frontmost_app="EXCEL") is None
    assert instant.match("Redesign this sheet and add a chart", frontmost_app="EXCEL") is None

    # Mode router routes both pure and mixed redesign requests to Drive
    mode1, _ = route_mode("This spreadsheet is hard to read, could you fix it for me?", frontmost_app="EXCEL", drive_consent=True)
    assert mode1 == "drive"
    mode2, _ = route_mode("Redesign this sheet and add a chart", frontmost_app="EXCEL", drive_consent=True)
    assert mode2 == "drive"

    # Walkthrough commands accept "Hey Updraft"
    assert instant.match_walkthrough("Hey Updraft, next step") == "next"
    assert instant.match_walkthrough("Updraft, got it") == "dismiss"


def test_session_run_instant_office_speaks_rich_summary(monkeypatch):
    if sys.platform != "win32":
        return

    import json

    class _FakeWS:
        def __init__(self):
            self.sent: list[dict] = []

        async def send(self, msg):
            if isinstance(msg, str):
                self.sent.append(json.loads(msg))

    monkeypatch.setattr(
        office,
        "redesign_excel_sheet",
        lambda theme="navy": {
            "ok": True,
            "summary": f"Redesigned Excel sheet 'Budget' with the {theme} executive theme (24 rows, 5 columns).",
        },
    )

    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local", confirmations=False), ws=ws)
        s.modes = {"dry-run", "guide", "background", "drive"}
        s.mode = "guide"
        s.auto_mode = True
        s.consent = True
        s.state["frontmost_app"] = "EXCEL"
        s.ring.push(Frame(b"jpg", 1280, 720, 0.1), seq=1)

        info = await s.start("Redesign this spreadsheet in forest theme")
        assert info["title"] == "Redesign this spreadsheet in forest theme"
        assert s.job is not None
        await s.job

        says = [m["data"]["text"] for m in ws.sent if m["type"] == "say"]
        assert any("Redesigned Excel sheet 'Budget'" in txt and "forest" in txt for txt in says)
        assert any(m["type"] == "frame.request" for m in ws.sent)
        assert s.stopped == set()

    asyncio.run(run())
