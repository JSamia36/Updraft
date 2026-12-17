"""Comprehensive tests for Updraft for Windows v0.7.0 upgrades:
1. Extended Office COM suite (Excel totals/clean/chart, Word insert_section/TOC, PowerPoint snapshot/polish)
2. DaVinci Resolve local auto-captions (.srt), WAV silence detector + markers, punch-in zoom
3. Chrome/Edge live CDP inspector & workspace-safe Code Patcher with diff preview + backups
4. Commands, SafetyGate, WireGate diff preview, 0-ms instant voice commands, and MCP tools
"""
from __future__ import annotations

import asyncio
import json
import math
import struct
import sys
import wave
from pathlib import Path
from types import SimpleNamespace

import pytest

from freefall import instant
from freefall.commands import Command, Rejected, parse_line
from freefall.config import Config
from freefall.decide.local import LocalDecider
from freefall.integrations import browser_cdp, code_patch, davinci, office
from freefall.safety.gate import SafetyGate
from freefall.server.dispatch import WireGate, WireSink
from freefall.server.session import Session
from freefall.types import Frame


# ------------------------------------------------------------------ Helpers: Mock Excel / Word / PowerPoint COM
class _FakeFont:
    def __init__(self):
        self.Name = None
        self.Size = 14.0
        self.Bold = False
        self.Color = SimpleNamespace(RGB=None)


class _FakeBorder:
    def __init__(self):
        self.LineStyle = None
        self.Weight = None
        self.Color = None


class _FakeBorders:
    def __init__(self):
        self.LineStyle = None
        self.Weight = None
        self.Color = None
        self.items: dict[int, _FakeBorder] = {}

    def __call__(self, edge_id: int):
        return self.items.setdefault(edge_id, _FakeBorder())


class _FakeCell:
    def __init__(self, row: int, col: int, val=None):
        self.row = row
        self.col = col
        self.Value = val
        self.Formula = None
        self.NumberFormat = None
        self.Left = col * 60.0
        self.Top = row * 20.0


class _FakeRange:
    def __init__(self, grid_ref, r1, c1, r2, c2):
        self.grid_ref = grid_ref
        self.r1, self.c1, self.r2, self.c2 = r1, c1, r2, c2
        self.Font = _FakeFont()
        self.Interior = SimpleNamespace(Color=None)
        self.Borders = _FakeBorders()

    @property
    def Value(self):
        out = []
        for r in range(self.r1, self.r2 + 1):
            row = []
            for c in range(self.c1, self.c2 + 1):
                cell = self.grid_ref.get((r, c))
                row.append(cell.Value if cell else None)
            out.append(tuple(row))
        return tuple(out)


class _FakeChartObjects:
    def __init__(self):
        self.charts: list[dict] = []

    def Add(self, left, top, width, height):
        chart = SimpleNamespace(
            ChartType=None,
            HasTitle=False,
            ChartTitle=SimpleNamespace(Text=""),
            HasLegend=False,
            source_range=None,
        )
        chart.SetSourceData = lambda rng: setattr(chart, "source_range", rng)
        rec = {"left": left, "top": top, "width": width, "height": height, "chart": chart}
        self.charts.append(rec)
        return SimpleNamespace(Chart=chart)


class _FakeExcelApp:
    def __init__(self, rows: list[list]):
        self.ScreenUpdating = True
        self.cells: dict[tuple[int, int], _FakeCell] = {}
        self.deleted_rows: list[int] = []
        self.row_heights: dict[int, float] = {}
        self.chart_objects = _FakeChartObjects()
        self._nrows = len(rows)
        self._ncols = max((len(r) for r in rows), default=0)
        for ri, row in enumerate(rows, 1):
            for ci, val in enumerate(row, 1):
                self.cells[(ri, ci)] = _FakeCell(ri, ci, val)
        self.ActiveWorkbook = SimpleNamespace(Name="Q1.xlsx")
        self.ActiveSheet = self._build_sheet()

    def _build_sheet(self):
        app = self

        class _RowProxy:
            def __init__(self, r):
                self.r = r

            @property
            def RowHeight(self):
                return app.row_heights.get(self.r, 18.0)

            @RowHeight.setter
            def RowHeight(self, v):
                app.row_heights[self.r] = v

            def Delete(self):
                app.deleted_rows.append(self.r)

        class _Sheet:
            Name = "Budget"

            @property
            def UsedRange(self):
                return SimpleNamespace(
                    Row=1,
                    Column=1,
                    Rows=SimpleNamespace(Count=app._nrows),
                    Columns=SimpleNamespace(Count=app._ncols),
                )

            def Cells(self, r, c):
                return app.cells.setdefault((r, c), _FakeCell(r, c, None))

            def Range(self, c1, c2):
                return _FakeRange(app.cells, c1.row, c1.col, c2.row, c2.col)

            def Rows(self, r):
                return _RowProxy(r)

            def ChartObjects(self):
                return app.chart_objects

        return _Sheet()


class _FakeWordApp:
    def __init__(self, first_style="Title"):
        self.ScreenUpdating = True
        self.undo_events: list[str] = []
        self.inserted: list[dict] = []
        self.tocs: list[dict] = []
        self.UndoRecord = SimpleNamespace(
            StartCustomRecord=lambda name: self.undo_events.append(f"start:{name}"),
            EndCustomRecord=lambda: self.undo_events.append("end"),
        )
        p1 = SimpleNamespace(
            Style=SimpleNamespace(NameLocal=first_style),
            Range=SimpleNamespace(End=24),
        )

        class _Paras:
            Count = 1

            def __call__(self, idx):
                return p1

        class _Rng:
            def __init__(self, start, end):
                self.start = start
                self.end = end
                self._style = None
                self._bullet = False
                self.ListFormat = SimpleNamespace(ApplyBulletDefault=self._mark_bullet)

            def _mark_bullet(self):
                self._bullet = True
                if app_ref.inserted:
                    app_ref.inserted[-1]["bullet"] = True

            @property
            def Style(self):
                return self._style

            @Style.setter
            def Style(self, s):
                self._style = s
                if app_ref.inserted:
                    app_ref.inserted[-1]["style"] = getattr(s, "NameLocal", str(s))

            def InsertAfter(self, txt):
                app_ref.inserted.append({"text": txt, "style": None, "bullet": False})

            def InsertParagraphAfter(self):
                pass

            def Collapse(self, direction):
                pass

        app_ref = self
        self.ActiveDocument = SimpleNamespace(
            Name="Plan.docx",
            Content=SimpleNamespace(End=100),
            Paragraphs=_Paras(),
            Styles=lambda name: SimpleNamespace(NameLocal=name),
            Range=lambda a, b: _Rng(a, b),
            TablesOfContents=SimpleNamespace(Add=lambda **kw: self.tocs.append(kw)),
        )


class _FakePptApp:
    def __init__(self):
        title_sh = SimpleNamespace(
            HasTextFrame=True,
            TextFrame=SimpleNamespace(HasText=True, TextRange=SimpleNamespace(Text="Q4 Security Review", Font=_FakeFont())),
            HasTable=False,
        )
        body_sh = SimpleNamespace(
            HasTextFrame=True,
            TextFrame=SimpleNamespace(HasText=True, TextRange=SimpleNamespace(Text="Zero-trust rollout complete", Font=_FakeFont())),
            HasTable=False,
        )
        body_sh.TextFrame.TextRange.Font.Size = 11.0
        cell_hdr = SimpleNamespace(
            Shape=SimpleNamespace(
                Fill=SimpleNamespace(ForeColor=SimpleNamespace(RGB=None)),
                TextFrame=SimpleNamespace(TextRange=SimpleNamespace(Font=_FakeFont())),
            )
        )
        cell_row = SimpleNamespace(
            Shape=SimpleNamespace(
                Fill=SimpleNamespace(ForeColor=SimpleNamespace(RGB=None)),
                TextFrame=SimpleNamespace(TextRange=SimpleNamespace(Font=_FakeFont())),
            )
        )
        tbl_sh = SimpleNamespace(
            HasTextFrame=False,
            HasTable=True,
            Table=SimpleNamespace(
                Rows=SimpleNamespace(Count=2),
                Columns=SimpleNamespace(Count=1),
                Cell=lambda r, c: cell_hdr if r == 1 else cell_row,
            ),
        )
        shapes_list = [title_sh, body_sh, tbl_sh]

        class _Shapes:
            Count = len(shapes_list)
            HasTitle = True
            Title = title_sh

            def __call__(self, idx):
                return shapes_list[idx - 1]

        slide = SimpleNamespace(
            Shapes=_Shapes(),
            HeadersFooters=SimpleNamespace(SlideNumber=SimpleNamespace(Visible=False)),
        )

        class _Slides:
            Count = 1

            def __call__(self, idx):
                return slide

        self._title_sh = title_sh
        self._body_sh = body_sh
        self._cell_hdr = cell_hdr
        self._slide = slide
        self.ActivePresentation = SimpleNamespace(Name="Deck.pptx", Slides=_Slides())


# ------------------------------------------------------------------ 1. Extended Office COM Suite Tests
def test_excel_totals_clean_and_chart():
    # Totals row skips ID column, sums Revenue & Cost with real =SUM formulas
    app = _FakeExcelApp([
        ["Item", "ID", "Revenue", "Cost"],
        ["Alpha", 101, 1200, 400],
        ["Beta", 102, 1800, 600],
    ])
    res = office.excel_add_totals("Grand Total", "forest", app=app)
    assert res["ok"] is True
    assert res["target_row"] == 4
    assert res["summed_columns"] == ["Revenue", "Cost"]
    assert app.cells[(4, 1)].Value == "Grand Total"
    assert app.cells[(4, 3)].Formula == "=SUM(C2:C3)"
    assert app.cells[(4, 4)].Formula == "=SUM(D2:D3)"
    assert app.cells.get((4, 2)) is None or app.cells[(4, 2)].Formula is None

    # Clean data trims spaces, parses $ / %, and deletes duplicate rows
    dirty = _FakeExcelApp([
        ["Name", "Amount", "Growth"],
        ["  Widget   A ", "$1,250.50", "12.5%"],
        ["Widget A", "$1,250.50", "12.5%"],
        ["Widget B", "$500", "5%"],
    ])
    clean_res = office.excel_clean_data(app=dirty)
    assert clean_res["ok"] is True
    assert clean_res["trimmed_cells"] == 1
    assert clean_res["parsed_numbers"] == 6
    assert clean_res["removed_duplicates"] == 1
    assert dirty.cells[(2, 2)].Value == 1250.5
    assert dirty.cells[(2, 2)].NumberFormat == "$#,##0.00"
    assert dirty.cells[(2, 3)].Value == pytest.approx(0.125)
    assert dirty.cells[(2, 3)].NumberFormat == "0.0%"
    assert dirty.deleted_rows == [3]

    # Chart creation excludes trailing Total row
    chart_app = _FakeExcelApp([
        ["Region", "Sales"],
        ["North", 500],
        ["South", 800],
        ["Total", 1300],
    ])
    ch_res = office.excel_add_chart("bar", "Regional Sales", app=chart_app)
    assert ch_res["ok"] is True
    assert ch_res["chart_type"] == "bar"
    assert len(chart_app.chart_objects.charts) == 1
    chart = chart_app.chart_objects.charts[0]["chart"]
    assert chart.ChartType == 57  # xlBarClustered
    assert chart.ChartTitle.Text == "Regional Sales"
    assert chart.source_range.r2 == 3  # excluded Total row 4!


def test_word_insert_section_toc_and_ppt_polish():
    wapp = _FakeWordApp(first_style="Title")
    res = office.word_insert_section(
        "Incident Response Plan",
        "All incidents must be triaged within 15 minutes.\n- Isolate affected host\n- Notify IT leadership",
        app=wapp,
    )
    assert res["ok"] is True
    assert res["paragraphs_added"] == 4
    assert res["bullets_added"] == 2
    assert wapp.undo_events == ["start:Updraft Insert Section", "end"]
    assert wapp.inserted[0]["style"] == "Heading 2"
    assert wapp.inserted[2]["bullet"] is True
    assert wapp.inserted[3]["bullet"] is True

    toc_res = office.word_add_toc(app=wapp)
    assert toc_res["ok"] is True
    assert len(wapp.tocs) == 1
    assert wapp.tocs[0]["UseHeadingStyles"] is True

    papp = _FakePptApp()
    snap = office.read_ppt_snapshot(app=papp)
    assert snap["ok"] is True
    assert "Q4 Security Review" in snap["text"]

    pol = office.polish_ppt_deck("slate", app=papp)
    assert pol["ok"] is True
    assert pol["slides"] == 1
    assert pol["tables_styled"] == 1
    assert papp._slide.HeadersFooters.SlideNumber.Visible is True
    assert papp._title_sh.TextFrame.TextRange.Font.Color.RGB == office._THEMES["slate"]["primary"]
    assert papp._body_sh.TextFrame.TextRange.Font.Size == 15.0  # bumped from 11pt
    assert papp._cell_hdr.Shape.Fill.ForeColor.RGB == office._THEMES["slate"]["primary"]


# ------------------------------------------------------------------ 2. DaVinci Auto-Captions, Silence Detector & Punch-In
def _write_test_wav(path: Path, sr: int = 16000) -> None:
    """Create a 3.0s WAV: 0.8s tone -> 1.2s silence -> 1.0s tone."""
    samples: list[int] = []
    # 0.8s 440Hz tone
    for i in range(int(sr * 0.8)):
        samples.append(int(12000 * math.sin(2 * math.pi * 440 * i / sr)))
    # 1.2s dead air
    samples.extend([0] * int(sr * 1.2))
    # 1.0s 440Hz tone
    for i in range(int(sr * 1.0)):
        samples.append(int(12000 * math.sin(2 * math.pi * 440 * i / sr)))
    with wave.open(str(path), "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(struct.pack(f"<{len(samples)}h", *samples))


def test_davinci_srt_captions_silence_detection_and_punch_in(tmp_path, monkeypatch):
    wav_path = tmp_path / "talking_head.wav"
    _write_test_wav(wav_path)

    # 1. Silence detection finds the exact ~1.2s dead-air gap
    det = davinci.detect_audio_silences(str(wav_path), threshold_db=-35.0, min_silence_s=0.75)
    assert det["ok"] is True
    assert len(det["silences"]) == 1
    gap = det["silences"][0]
    assert 0.7 <= gap["start"] <= 0.9
    assert 1.9 <= gap["end"] <= 2.1
    assert 1.05 <= gap["duration"] <= 1.3

    # 2. Auto-captions writes valid UTF-8 .srt and imports into Resolve Media Pool
    imported_files: list[list[str]] = []
    markers_added: list[tuple] = []
    props = {"ZoomX": 1.0, "ZoomY": 1.0}

    fake_item = SimpleNamespace(
        GetProperty=lambda k: props.get(k, 1.0),
        SetProperty=lambda k, v: (props.__setitem__(k, v), True)[1],
    )
    fake_tl = SimpleNamespace(
        GetSetting=lambda k: "24" if k == "timelineFrameRate" else None,
        AddMarker=lambda fr, col, name, note, dur: (markers_added.append((fr, col, name, dur)), True)[1],
        GetCurrentVideoItem=lambda: fake_item,
    )
    fake_proj = SimpleNamespace(GetCurrentTimeline=lambda: fake_tl)
    fake_resolve = SimpleNamespace(
        GetProjectManager=lambda: SimpleNamespace(GetCurrentProject=lambda: fake_proj),
        GetMediaStorage=lambda: SimpleNamespace(
            AddItemListToMediaPool=lambda lst: (imported_files.append(lst), True)[1]
        ),
    )
    monkeypatch.setattr(davinci, "_connect", lambda: (fake_resolve, "connected"))

    cap = davinci.generate_subtitles_srt(
        str(wav_path),
        transcriber=lambda p, lang: [(0.0, 0.8, "Welcome to Updraft."), (2.0, 3.0, "Let's edit faster.")],
    )
    assert cap["ok"] is True
    assert cap["cues"] == 2
    assert cap["imported_to_resolve"] is True
    srt_text = Path(cap["srt_path"]).read_text(encoding="utf-8")
    assert "00:00:00,000 --> 00:00:00,800" in srt_text
    assert "Welcome to Updraft." in srt_text
    assert imported_files == [[cap["srt_path"]]]

    # 3. Mark silences drops a Red marker at the dead-air frame
    mk = davinci.mark_silences_in_resolve(str(wav_path), threshold_db=-35.0, min_silence_s=0.75)
    assert mk["ok"] is True
    assert mk["markers_added"] == 1
    assert markers_added[0][1] == "Red"

    # 4. Punch-in zoom +20% -> 1.2x
    pi = davinci.punch_in_clip(20.0)
    assert pi["ok"] is True
    assert pi["zoom_x"] == 1.2 and pi["zoom_y"] == 1.2


# ------------------------------------------------------------------ 3. Browser CDP & Safe Code Patcher
def test_browser_cdp_summary_and_offline_probe():
    # Unused port degrades gracefully with zero crash
    probe = browser_cdp.probe_cdp(port=59997, timeout_s=0.05)
    assert probe["available"] is False

    summary = browser_cdp.format_cdp_summary(
        {
            "title": "Dashboard",
            "url": "http://localhost:3000",
            "viewport": {"w": 1440, "h": 900},
            "matches": [
                {
                    "element": {
                        "tag": "h2",
                        "id": "msg-hdr",
                        "classes": "title-row",
                        "text": "Message Center",
                        "rect": {"x": 20, "y": 40, "w": 300, "h": 36},
                        "display": "block",
                        "position": "static",
                        "margin": "0px",
                        "padding": "0px",
                    },
                    "parent": {
                        "tag": "div",
                        "id": "hdr-wrap",
                        "display": "flex",
                        "flexDirection": "row",
                        "justifyContent": "space-between",
                        "alignItems": "center",
                        "gap": "12px",
                        "gridTemplateColumns": "none",
                        "overflow": "hidden",
                    },
                }
            ],
            "console_errors": ["TypeError: undefined is not a function"],
        },
        query="Message Center",
    )
    assert "Message Center" in summary
    assert "display=flex" in summary
    assert "justify=space-between" in summary
    assert "TypeError" in summary


def test_code_patch_diff_backup_and_security_guards(tmp_path):
    target = tmp_path / "app.py"
    target.write_text("DEBUG = True\nPORT = 8080\n", encoding="utf-8")
    env_file = tmp_path / ".env"
    env_file.write_text("SECRET=123\n", encoding="utf-8")

    # Security: block .env and outside-workspace paths
    assert code_patch.preview_patch(".env", "SECRET=123", "SECRET=456", workspace_root=tmp_path)["ok"] is False
    assert code_patch.preview_patch("../outside.py", "a", "b", workspace_root=tmp_path)["ok"] is False

    # Preview generates clean unified diff without modifying file
    prev = code_patch.preview_patch("app.py", "DEBUG = True", "DEBUG = False", workspace_root=tmp_path)
    assert prev["ok"] is True
    assert prev["lines_added"] == 1 and prev["lines_removed"] == 1
    assert "-DEBUG = True" in prev["diff"] and "+DEBUG = False" in prev["diff"]
    assert "DEBUG = True" in target.read_text(encoding="utf-8")

    # Apply writes atomically and creates timestamped backup
    bdir = tmp_path / "backups"
    res = code_patch.apply_patch(
        "app.py", "DEBUG = True", "DEBUG = False", workspace_root=tmp_path, backup_dir=bdir
    )
    assert res["ok"] is True
    assert "DEBUG = False" in target.read_text(encoding="utf-8")
    bak = Path(res["backup_path"])
    assert bak.is_file()
    assert "DEBUG = True" in bak.read_text(encoding="utf-8")


# ------------------------------------------------------------------ 4. Commands, SafetyGate, Instant & MCP
def test_v070_commands_safety_gate_and_instant_shortcuts(tmp_path, monkeypatch):
    # Parse new verbs
    c_tot = parse_line('excel_add_totals "Grand Total"')
    assert isinstance(c_tot, Command) and c_tot.verb == "excel_add_totals" and c_tot.args["label"] == "Grand Total"
    assert isinstance(parse_line("excel_clean_data"), Command)
    c_ch = parse_line('excel_add_chart line "Trend"')
    assert isinstance(c_ch, Command) and c_ch.args["chart_type"] == "line" and c_ch.args["title"] == "Trend"
    c_sec = parse_line('word_insert_section "Summary" "Line 1\\n- Bullet"')
    assert isinstance(c_sec, Command) and c_sec.verb == "word_insert_section"
    assert isinstance(parse_line("word_add_toc"), Command)
    assert isinstance(parse_line("ppt_polish forest"), Command)
    assert isinstance(parse_line("davinci_captions"), Command)
    assert isinstance(parse_line("davinci_silences"), Command)
    c_pi = parse_line("davinci_punch_in 20")
    assert isinstance(c_pi, Command) and c_pi.args["zoom_percent"] == 20.0
    c_mk = parse_line('davinci_marker green "B-roll"')
    assert isinstance(c_mk, Command) and c_mk.args["color"] == "green" and c_mk.args["name"] == "B-roll"
    c_cdp = parse_line('browser_inspect "Message Center"')
    assert isinstance(c_cdp, Command) and c_cdp.args["query"] == "Message Center"
    c_patch = parse_line('code_patch "app.py" "old" "new"')
    assert isinstance(c_patch, Command) and c_patch.args["path"] == "app.py"
    assert isinstance(parse_line('code_patch "app.py"'), Rejected)

    # SafetyGate: allows Office/DaVinci/CDP, ALWAYS confirms code_patch!
    gate = SafetyGate(LocalDecider(), live=True, confirmations=True)
    assert gate.rule_check(c_tot).action == "allow"
    assert gate.rule_check(c_pi).action == "allow"
    assert gate.rule_check(c_cdp).action == "allow"
    assert gate.rule_check(c_patch).action == "confirm"

    # Instant shortcuts
    if sys.platform == "win32":
        i_tot = instant.match("Add a totals row", frontmost_app="EXCEL")
        assert i_tot is not None and i_tot.kind == "excel_add_totals"
        i_cln = instant.match("Remove duplicates from this spreadsheet", frontmost_app="EXCEL")
        assert i_cln is not None and i_cln.kind == "excel_clean_data"
        i_ch = instant.match("Add a bar chart to this spreadsheet", frontmost_app="EXCEL")
        assert i_ch is not None and i_ch.kind == "excel_add_chart" and i_ch.text == "bar"
        i_toc = instant.match("Insert a table of contents", frontmost_app="WINWORD")
        assert i_toc is not None and i_toc.kind == "word_add_toc"
        i_ppt = instant.match("Polish this PowerPoint in forest", frontmost_app="POWERPNT")
        assert i_ppt is not None and i_ppt.kind == "ppt_polish" and i_ppt.text == "forest"

    i_cap = instant.match("Generate auto captions", frontmost_app="Resolve")
    assert i_cap is not None and i_cap.kind == "davinci_captions"
    i_sil = instant.match("Detect silences", frontmost_app="Resolve")
    assert i_sil is not None and i_sil.kind == "davinci_silences"
    i_pi = instant.match("Punch in 20%", frontmost_app="Resolve")
    assert i_pi is not None and i_pi.kind == "davinci_punch_in" and i_pi.text == "20"
    i_mk = instant.match("Drop a blue marker called Intro", frontmost_app="Resolve")
    assert i_mk is not None and i_mk.kind == "davinci_marker" and i_mk.text == "Blue|Intro"

    # WireGate.ask sends PATCH_DIFF: unified diff summary for code_patch
    f = tmp_path / "demo.py"
    f.write_text("x = 1\n", encoding="utf-8")
    monkeypatch.chdir(tmp_path)

    async def verify_diff_confirm():
        captured: list[dict] = []

        class _FakeSession:
            cfg = Config(provider="fake:demo", decider="local")
            mode = "drive"
            confirmations = True
            held: set[str] = set()
            cmd_id = "c_1"

            async def label(self, text):
                pass

            async def request(self, key, ev_type, timeout, **kw):
                captured.append({"type": ev_type, **kw})
                return True

        wg = WireGate(_FakeSession(), LocalDecider())
        cmd = parse_line('code_patch "demo.py" "x = 1" "x = 2"')
        ok = await wg.ask(cmd, gate.rule_check(cmd))
        assert ok is True
        assert captured and captured[0]["summary"].startswith("PATCH_DIFF:demo.py")
        assert "-x = 1" in captured[0]["summary"] and "+x = 2" in captured[0]["summary"]

    asyncio.run(verify_diff_confirm())


def test_mcp_exposes_all_v070_tools():
    from freefall.mcp import build

    srv = build()
    tools = asyncio.run(srv.list_tools())
    names = {t.name for t in tools}
    assert {
        "freefall_office",
        "freefall_davinci",
        "freefall_browser_inspect",
        "freefall_code_patch",
    }.issubset(names)
    assert len(names) >= 15
