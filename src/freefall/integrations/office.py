"""Safe, non-destructive Windows COM bridge for live Microsoft Excel, Word & PowerPoint windows.

Connects ONLY to already-running Office instances via `GetActiveObject` (never spawns
hidden Office processes, never deletes user data unexpectedly, never saves/overwrites files on disk).
Degrades gracefully on non-Windows platforms or when Office is not running.
"""
from __future__ import annotations

import re
import sys
from typing import Any

VALID_THEMES = ("navy", "slate", "forest")


def _rgb(r: int, g: int, b: int) -> int:
    """Convert 8-bit RGB to OLE/VBA COLORREF (0x00BBGGRR)."""
    return (int(b) << 16) | (int(g) << 8) | int(r)


_THEMES: dict[str, dict[str, int]] = {
    "navy": {
        "primary": _rgb(27, 54, 93),      # #1B365D Deep Navy
        "accent": _rgb(43, 87, 154),      # #2B579A Classic Blue
        "zebra": _rgb(243, 246, 251),     # #F3F6FB Soft Ice Blue
        "banner_bg": _rgb(235, 241, 248), # #EBF1F8 Subtle Title Tint
        "border": _rgb(214, 220, 229),    # #D6DCE5 Light Slate Border
        "text": _rgb(31, 41, 55),         # #1F2937 Rich Charcoal
        "white": _rgb(255, 255, 255),
    },
    "slate": {
        "primary": _rgb(30, 41, 59),      # #1E293B Dark Slate
        "accent": _rgb(71, 85, 105),      # #475569 Slate Accent
        "zebra": _rgb(248, 250, 252),     # #F8FAFC Cool Mist
        "banner_bg": _rgb(241, 245, 249), # #F1F5F9 Banner Slate
        "border": _rgb(203, 213, 225),    # #CBD5E1 Border
        "text": _rgb(15, 23, 42),         # #0F172A Slate Text
        "white": _rgb(255, 255, 255),
    },
    "forest": {
        "primary": _rgb(22, 83, 62),      # #16533E Deep Forest
        "accent": _rgb(34, 117, 88),      # #227558 Emerald Accent
        "zebra": _rgb(242, 249, 245),     # #F2F9F5 Soft Sage
        "banner_bg": _rgb(232, 245, 238), # #E8F5EE Banner Mint
        "border": _rgb(204, 224, 214),    # #CCE0D6 Border
        "text": _rgb(31, 41, 55),         # #1F2937 Charcoal
        "white": _rgb(255, 255, 255),
    },
}


def normalize_theme(theme: str | None) -> str:
    t = (theme or "navy").strip().lower()
    return t if t in _THEMES else "navy"


def _com_modules() -> tuple[Any | None, Any | None, str]:
    if sys.platform != "win32":
        return None, None, "Windows Office COM bridge is only available on Windows"
    try:
        import pythoncom  # type: ignore
        import win32com.client  # type: ignore
    except Exception as exc:
        return None, None, f"pywin32 COM unavailable ({type(exc).__name__}: {exc})"
    return pythoncom, win32com.client, ""


def _get_active_app(prog_id: str) -> tuple[Any | None, Any | None, str]:
    """Return `(pythoncom, app_com_obj, error)` with CoInitialize called when app is returned."""
    pythoncom, client, err = _com_modules()
    if pythoncom is None or client is None:
        return None, None, err
    initialized = False
    try:
        pythoncom.CoInitialize()
        initialized = True
        app = client.GetActiveObject(prog_id)
        if app is None:
            pythoncom.CoUninitialize()
            return None, None, f"{prog_id} is not running"
        return pythoncom, app, ""
    except Exception as exc:
        if initialized:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass
        return None, None, f"{prog_id} not open or busy ({type(exc).__name__})"


def probe() -> dict[str, Any]:
    """Non-intrusive health probe for `freefall doctor --json` and MCP."""
    pythoncom, client, err = _com_modules()
    if pythoncom is None or client is None:
        return {
            "ok": False,
            "available": False,
            "excel_running": False,
            "word_running": False,
            "ppt_running": False,
            "detail": err,
        }
    excel_running = False
    word_running = False
    ppt_running = False
    try:
        pythoncom.CoInitialize()
        try:
            excel_running = client.GetActiveObject("Excel.Application") is not None
        except Exception:
            excel_running = False
        try:
            word_running = client.GetActiveObject("Word.Application") is not None
        except Exception:
            word_running = False
        try:
            ppt_running = client.GetActiveObject("PowerPoint.Application") is not None
        except Exception:
            ppt_running = False
    finally:
        try:
            pythoncom.CoUninitialize()
        except Exception:
            pass
    parts = ["pywin32 COM ready"]
    if excel_running:
        parts.append("Excel open")
    if word_running:
        parts.append("Word open")
    if ppt_running:
        parts.append("PowerPoint open")
    return {
        "ok": True,
        "available": True,
        "excel_running": excel_running,
        "word_running": word_running,
        "ppt_running": ppt_running,
        "detail": ", ".join(parts),
    }


def _cell_str(val: Any, max_len: int = 42) -> str:
    if val is None:
        return ""
    s = str(val).replace("\r", " ").replace("\n", " ").replace("\t", " ")
    s = re.sub(r"\s+", " ", s).strip()
    if len(s) > max_len:
        s = s[: max_len - 1] + "…"
    return s


def _normalize_2d_values(raw: Any) -> list[list[Any]]:
    if raw is None:
        return []
    if isinstance(raw, tuple):
        if raw and isinstance(raw[0], tuple):
            return [list(r) for r in raw]
        return [list(raw)]
    if isinstance(raw, list):
        if raw and isinstance(raw[0], (list, tuple)):
            return [list(r) for r in raw]
        return [list(raw)]
    return [[raw]]


def detect_header_row_offset(rows: list[list[Any]]) -> int:
    """Return 0-based row offset within `rows` that best represents the main table header.

    Handles sheets with a top title/network-summary block above the primary data table
    (e.g. Row 1 title, Row 2-3 summary, Row 5 table header `IP | Device | MAC | Notes`).
    """
    if not rows:
        return 0
    scan = min(len(rows), 12)
    best_idx = 0
    best_score = -1.0
    for idx in range(scan):
        row = rows[idx]
        non_empty = [c for c in row if _cell_str(c)]
        if len(non_empty) < 2:
            continue
        text_cells = sum(1 for c in non_empty if isinstance(c, str) and not re.fullmatch(r"[\d.,%$-]+", c.strip()))
        # Prefer rows with many distinct short text labels AND data below them.
        has_below = idx + 1 < len(rows) and any(_cell_str(c) for c in rows[idx + 1])
        avg_len = sum(len(_cell_str(c)) for c in non_empty) / max(1, len(non_empty))
        score = len(non_empty) * 2.0 + text_cells * 1.5 + (2.0 if has_below else 0.0) - (0.08 * max(0.0, avg_len - 20.0))
        if score > best_score:
            best_score = score
            best_idx = idx
    return best_idx


def read_excel_snapshot(
    *,
    max_rows: int = 32,
    max_cols: int = 14,
    max_chars: int = 2400,
    app: Any | None = None,
) -> dict[str, Any]:
    """Fast, strictly read-only snapshot of the active Excel worksheet."""
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Excel.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True
    try:
        wb = getattr(app, "ActiveWorkbook", None)
        ws = getattr(app, "ActiveSheet", None)
        if wb is None or ws is None:
            return {"ok": False, "error": "No active Excel workbook or worksheet"}
        wb_name = str(getattr(wb, "Name", "") or "Workbook")
        ws_name = str(getattr(ws, "Name", "") or "Sheet1")
        used = ws.UsedRange
        start_row = int(getattr(used, "Row", 1) or 1)
        start_col = int(getattr(used, "Column", 1) or 1)
        total_rows = int(getattr(used.Rows, "Count", 0) or 0)
        total_cols = int(getattr(used.Columns, "Count", 0) or 0)
        if total_rows <= 0 or total_cols <= 0:
            return {
                "ok": True,
                "workbook": wb_name,
                "sheet": ws_name,
                "rows": 0,
                "cols": 0,
                "text": f"Workbook: {wb_name} | Sheet: {ws_name} (empty)",
            }

        take_rows = min(total_rows, max(1, max_rows))
        take_cols = min(total_cols, max(1, max_cols))
        sub = ws.Range(
            ws.Cells(start_row, start_col),
            ws.Cells(start_row + take_rows - 1, start_col + take_cols - 1),
        )
        grid = _normalize_2d_values(sub.Value)
        header_off = detect_header_row_offset(grid)
        lines = [
            f"Workbook: {wb_name} | Sheet: {ws_name} | Used: {total_rows} rows x {total_cols} cols "
            f"(origin R{start_row}C{start_col}, detected header row {start_row + header_off})"
        ]
        for r_i, row in enumerate(grid):
            cells = [_cell_str(c) for c in row]
            if not any(cells):
                continue
            while cells and not cells[-1]:
                cells.pop()
            lines.append(f"R{start_row + r_i}: " + " | ".join(cells))
            if sum(len(x) + 1 for x in lines) >= max_chars:
                break
        if total_rows > take_rows:
            lines.append(f"... ({total_rows - take_rows} more rows)")
        text = "\n".join(lines)[:max_chars]
        return {
            "ok": True,
            "workbook": wb_name,
            "sheet": ws_name,
            "rows": total_rows,
            "cols": total_cols,
            "header_row": start_row + header_off,
            "text": text,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Excel read failed ({type(exc).__name__}: {exc})"}
    finally:
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def redesign_excel_sheet(theme: str = "navy", *, app: Any | None = None) -> dict[str, Any]:
    """Apply a complete, non-destructive executive visual redesign to the active Excel sheet.

    Preserves 100% of cell values and formulas; never saves/overwrites the file on disk.
    """
    theme_key = normalize_theme(theme)
    pal = _THEMES[theme_key]
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Excel.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    prev_updating = True
    try:
        wb = getattr(app, "ActiveWorkbook", None)
        ws = getattr(app, "ActiveSheet", None)
        if wb is None or ws is None:
            return {"ok": False, "error": "No active Excel workbook or worksheet"}
        wb_name = str(getattr(wb, "Name", "") or "Workbook")
        ws_name = str(getattr(ws, "Name", "") or "Sheet1")
        used = ws.UsedRange
        start_row = int(getattr(used, "Row", 1) or 1)
        start_col = int(getattr(used, "Column", 1) or 1)
        total_rows = int(getattr(used.Rows, "Count", 0) or 0)
        total_cols = int(getattr(used.Columns, "Count", 0) or 0)
        if total_rows <= 0 or total_cols <= 0:
            return {"ok": False, "error": "Active worksheet is empty"}

        # Guard against accidentally styling giant 100k-row sheets synchronously
        style_rows = min(total_rows, 500)
        style_cols = min(total_cols, 40)
        end_row = start_row + style_rows - 1
        end_col = start_col + style_cols - 1

        try:
            prev_updating = bool(app.ScreenUpdating)
            app.ScreenUpdating = False
        except Exception:
            pass

        scan_rows = min(style_rows, 14)
        sample_rng = ws.Range(
            ws.Cells(start_row, start_col),
            ws.Cells(start_row + scan_rows - 1, end_col),
        )
        grid = _normalize_2d_values(sample_rng.Value)
        header_off = detect_header_row_offset(grid)
        header_row = start_row + header_off

        full_rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(end_row, end_col))
        # Base clean typography & middle vertical alignment (-4108 = xlCenter)
        full_rng.Font.Name = "Segoe UI"
        full_rng.Font.Size = 10.5
        full_rng.Font.Color = pal["text"]
        full_rng.Font.Bold = False
        full_rng.VerticalAlignment = -4108
        full_rng.WrapText = True

        # Clean subtle thin borders (xlContinuous=1, xlThin=2)
        try:
            full_rng.Borders.LineStyle = 1
            full_rng.Borders.Weight = 2
            full_rng.Borders.Color = pal["border"]
        except Exception:
            pass

        # 1. Style any top title / summary rows above the main table header cleanly
        if header_row > start_row:
            banner_rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(header_row - 1, end_col))
            banner_rng.Interior.Color = pal["banner_bg"]
            title_row_rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(start_row, end_col))
            title_row_rng.Font.Bold = True
            title_row_rng.Font.Size = 14
            title_row_rng.Font.Color = pal["primary"]
            try:
                ws.Rows(start_row).RowHeight = 30
            except Exception:
                pass

        # 2. Style main table header row (deep theme fill + crisp bold white text)
        hdr_rng = ws.Range(ws.Cells(header_row, start_col), ws.Cells(header_row, end_col))
        hdr_rng.Interior.Color = pal["primary"]
        hdr_rng.Font.Bold = True
        hdr_rng.Font.Size = 11
        hdr_rng.Font.Color = pal["white"]
        hdr_rng.HorizontalAlignment = -4108  # xlCenter
        try:
            ws.Rows(header_row).RowHeight = 27
        except Exception:
            pass

        # 3. Alternating zebra banding on data rows
        data_start = header_row + 1
        if data_start <= end_row:
            for r in range(data_start, end_row + 1):
                row_rng = ws.Range(ws.Cells(r, start_col), ws.Cells(r, end_col))
                row_rng.Interior.Color = pal["zebra"] if ((r - data_start) % 2 == 1) else pal["white"]

        # 4. Smart AutoFit columns (with +3 char breathing room, clamped 11..46) & AutoFit rows (+5pt padding)
        try:
            full_rng.Columns.AutoFit()
            for c in range(start_col, end_col + 1):
                col_obj = ws.Columns(c)
                cur_w = float(getattr(col_obj, "ColumnWidth", 12.0) or 12.0)
                col_obj.ColumnWidth = max(11.0, min(46.0, cur_w + 3.0))
        except Exception:
            pass

        try:
            full_rng.Rows.AutoFit()
            for r in range(data_start, end_row + 1):
                row_obj = ws.Rows(r)
                cur_h = float(getattr(row_obj, "RowHeight", 18.0) or 18.0)
                row_obj.RowHeight = max(21.0, min(88.0, cur_h + 5.0))
        except Exception:
            pass

        # 5. AutoFilter on header row (toggle cleanly so dropdowns are ON)
        try:
            if getattr(ws, "AutoFilterMode", False):
                ws.AutoFilterMode = False
            table_rng = ws.Range(ws.Cells(header_row, start_col), ws.Cells(end_row, end_col))
            table_rng.AutoFilter()
        except Exception:
            pass

        # 6. Freeze Panes right below header row
        try:
            win = getattr(app, "ActiveWindow", None)
            if win is not None:
                win.FreezePanes = False
                ws.Cells(header_row + 1, start_col).Select()
                win.FreezePanes = True
        except Exception:
            pass

        summary = (
            f"Redesigned {ws_name} ({style_rows} rows x {style_cols} cols, {theme_key} theme): "
            f"styled header row {header_row}, added zebra row banding, subtle borders, "
            f"AutoFit columns/rows with Wrap Text, filter dropdowns, and frozen header."
        )
        return {
            "ok": True,
            "workbook": wb_name,
            "sheet": ws_name,
            "theme": theme_key,
            "rows": style_rows,
            "cols": style_cols,
            "header_row": header_row,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Excel redesign failed ({type(exc).__name__}: {exc})"}
    finally:
        try:
            app.ScreenUpdating = prev_updating
        except Exception:
            pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def _looks_like_heading(text: str, next_text: str) -> bool:
    """Heuristic for short standalone unstyled heading lines followed by body text."""
    s = (text or "").strip()
    if not s or len(s) < 3 or len(s) > 68:
        return False
    if s.endswith((".", "!", "?", ";", ",")):
        return False
    if "|" in s or "\t" in s:
        return False
    words = s.split()
    if len(words) > 10:
        return False
    nxt = (next_text or "").strip()
    return len(nxt) >= 24


def polish_word_document(theme: str = "navy", *, app: Any | None = None) -> dict[str, Any]:
    """Apply clean, non-destructive executive formatting to the active Word document.

    Preserves 100% of document text, wraps all formatting changes into a single Word
    UndoRecord (so one Ctrl+Z reverts the entire polish), and never overwrites files on disk.
    """
    theme_key = normalize_theme(theme)
    pal = _THEMES[theme_key]
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Word.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    undo_rec = None
    started_undo = False
    prev_updating = True
    try:
        doc = getattr(app, "ActiveDocument", None)
        if doc is None:
            return {"ok": False, "error": "No active Word document"}
        doc_name = str(getattr(doc, "Name", "") or "Document")

        try:
            undo_rec = getattr(app, "UndoRecord", None)
            if undo_rec is not None:
                undo_rec.StartCustomRecord("Updraft Document Polish")
                started_undo = True
        except Exception:
            started_undo = False

        try:
            prev_updating = bool(app.ScreenUpdating)
            app.ScreenUpdating = False
        except Exception:
            pass

        # 1. Comfortable modern page margins (0.85 in = 61.2 pt)
        try:
            ps = doc.PageSetup
            ps.TopMargin = 61.2
            ps.BottomMargin = 61.2
            ps.LeftMargin = 61.2
            ps.RightMargin = 61.2
        except Exception:
            pass

        # 2. Upgrade built-in document styles cleanly (preserves existing style assignments!)
        style_specs = (
            ("Normal", "Segoe UI", 10.5, False, pal["text"], 0.0, 6.0, 1.15, False),
            ("Title", "Segoe UI", 21.0, True, pal["primary"], 0.0, 10.0, 1.05, True),
            ("Heading 1", "Segoe UI", 16.0, True, pal["primary"], 14.0, 5.0, 1.1, True),
            ("Heading 2", "Segoe UI", 13.0, True, pal["accent"], 11.0, 4.0, 1.1, True),
            ("Heading 3", "Segoe UI", 11.5, True, pal["text"], 8.0, 3.0, 1.1, True),
        )
        for name, font_name, size, bold, color, sp_before, sp_after, line_mult, keep_next in style_specs:
            try:
                st = doc.Styles(name)
                st.Font.Name = font_name
                st.Font.Size = size
                st.Font.Bold = bold
                st.Font.Color = color
                st.ParagraphFormat.SpaceBefore = sp_before
                st.ParagraphFormat.SpaceAfter = sp_after
                st.ParagraphFormat.LineSpacingRule = 5  # wdLineSpaceMultiple
                st.ParagraphFormat.LineSpacing = 12.0 * line_mult
                st.ParagraphFormat.KeepWithNext = keep_next
            except Exception:
                pass

        # 3. Walk paragraphs: preserve existing Heading/Title styles, smartly promote plain Title & Headings
        paras_coll = doc.Paragraphs
        total_paras = int(getattr(paras_coll, "Count", 0) or 0)
        scan_limit = min(total_paras, 300)
        texts: list[str] = []
        style_names: list[str] = []
        for idx in range(1, scan_limit + 1):
            try:
                p = paras_coll(idx)
                raw = str(getattr(p.Range, "Text", "") or "").replace("\r", "").replace("\x07", "").strip()
                st_name = str(getattr(getattr(p, "Style", None), "NameLocal", "") or "")
                texts.append(raw)
                style_names.append(st_name)
            except Exception:
                texts.append("")
                style_names.append("")

        title_applied = False
        headings_styled = 0
        for idx in range(1, scan_limit + 1):
            t = texts[idx - 1]
            if not t:
                continue
            st_low = style_names[idx - 1].lower()
            try:
                p = paras_coll(idx)
                if not title_applied:
                    title_applied = True
                    if len(t) <= 95 and not t.endswith(".") and st_low in ("normal", "heading 1", "title", ""):
                        p.Style = doc.Styles("Title")
                        headings_styled += 1
                    continue
                if st_low in ("normal", "") and idx < scan_limit:
                    # Find next non-empty paragraph text
                    nxt = ""
                    for j in range(idx, min(scan_limit, idx + 3)):
                        if texts[j]:
                            nxt = texts[j]
                            break
                    if _looks_like_heading(t, nxt):
                        p.Style = doc.Styles("Heading 2")
                        headings_styled += 1
            except Exception:
                pass

        # 4. Polish all Word tables cleanly (navy header + zebra rows + subtle borders)
        tables_styled = 0
        try:
            tables = doc.Tables
            t_count = int(getattr(tables, "Count", 0) or 0)
            for ti in range(1, min(t_count, 20) + 1):
                tbl = tables(ti)
                try:
                    tbl.Borders.Enable = True
                    tbl.Range.Font.Name = "Segoe UI"
                    tbl.Range.Font.Size = 10.0
                    r_count = int(getattr(tbl.Rows, "Count", 0) or 0)
                    for ri in range(1, min(r_count, 80) + 1):
                        row = tbl.Rows(ri)
                        if ri == 1:
                            row.Shading.BackgroundPatternColor = pal["primary"]
                            row.Range.Font.Bold = True
                            row.Range.Font.Color = pal["white"]
                        else:
                            row.Shading.BackgroundPatternColor = pal["zebra"] if (ri % 2 == 0) else pal["white"]
                            row.Range.Font.Bold = False
                            row.Range.Font.Color = pal["text"]
                    tables_styled += 1
                except Exception:
                    pass
        except Exception:
            pass

        summary = (
            f"Polished {doc_name} ({theme_key} theme, single-step Ctrl+Z undo): "
            f"applied Segoe UI typography, clean 0.85in margins, styled {headings_styled} title/headings"
            + (f", and formatted {tables_styled} table(s)." if tables_styled else ".")
        )
        return {
            "ok": True,
            "document": doc_name,
            "theme": theme_key,
            "paragraphs": scan_limit,
            "headings_styled": headings_styled,
            "tables_styled": tables_styled,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Word polish failed ({type(exc).__name__}: {exc})"}
    finally:
        try:
            app.ScreenUpdating = prev_updating
        except Exception:
            pass
        if started_undo and undo_rec is not None:
            try:
                undo_rec.EndCustomRecord()
            except Exception:
                pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


# ------------------------------------------------------------------ Extended Excel COM Actions
VALID_CHART_TYPES = ("column", "bar", "line", "pie")
_EXCEL_CHART_CODES = {
    "column": 51,  # xlColumnClustered
    "bar": 57,     # xlBarClustered
    "line": 4,     # xlLine
    "pie": 5,      # xlPie
}
_NON_SUM_HEADER_RE = re.compile(
    r"\b(?:id|code|zip|postal|phone|year|port|ip|mac|vlan|asn|sku|index|no\.?|#)\b",
    re.I,
)


def _col_letter(col_idx: int) -> str:
    """Convert 1-based Excel column index (1 -> 'A', 27 -> 'AA')."""
    out = ""
    n = int(col_idx)
    while n > 0:
        n, rem = divmod(n - 1, 26)
        out = chr(65 + rem) + out
    return out or "A"


def _is_numeric_cell(val: Any) -> bool:
    if isinstance(val, bool) or val is None:
        return False
    return isinstance(val, (int, float))


def excel_add_totals(
    label: str = "Total",
    theme: str = "navy",
    *,
    app: Any | None = None,
) -> dict[str, Any]:
    """Append a bold executive Totals row with live `=SUM(...)` formulas for numeric columns."""
    theme_key = normalize_theme(theme)
    pal = _THEMES[theme_key]
    label_text = (label or "Total").strip() or "Total"
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Excel.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    prev_updating = True
    try:
        wb = getattr(app, "ActiveWorkbook", None)
        ws = getattr(app, "ActiveSheet", None)
        if wb is None or ws is None:
            return {"ok": False, "error": "No active Excel workbook or worksheet"}
        ws_name = str(getattr(ws, "Name", "") or "Sheet1")
        used = ws.UsedRange
        start_row = int(getattr(used, "Row", 1) or 1)
        start_col = int(getattr(used, "Column", 1) or 1)
        total_rows = int(getattr(used.Rows, "Count", 0) or 0)
        total_cols = int(getattr(used.Columns, "Count", 0) or 0)
        if total_rows < 2 or total_cols < 1:
            return {"ok": False, "error": "Need a header and at least one data row to add totals"}

        take_rows = min(total_rows, 500)
        take_cols = min(total_cols, 40)
        end_row = start_row + take_rows - 1
        end_col = start_col + take_cols - 1
        rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(end_row, end_col))
        grid = _normalize_2d_values(rng.Value)
        header_off = detect_header_row_offset(grid)
        data_start_idx = header_off + 1
        if data_start_idx >= len(grid):
            return {"ok": False, "error": "No data rows below the header row"}

        last_first = _cell_str(grid[-1][0]).lower()
        replacing_existing = last_first in ("total", "totals", "grand total", label_text.lower())
        data_end_idx = len(grid) - 2 if replacing_existing else len(grid) - 1
        if data_end_idx < data_start_idx:
            return {"ok": False, "error": "No data rows above existing Total row"}

        data_start_row = start_row + data_start_idx
        data_end_row = start_row + data_end_idx
        target_row = end_row if replacing_existing else end_row + 1
        header_vals = grid[header_off]

        summed_cols: list[str] = []
        try:
            prev_updating = bool(app.ScreenUpdating)
            app.ScreenUpdating = False
        except Exception:
            pass

        ws.Cells(target_row, start_col).Value = label_text
        for c_off in range(take_cols):
            if c_off == 0:
                continue
            hdr_txt = _cell_str(header_vals[c_off]) if c_off < len(header_vals) else ""
            if _NON_SUM_HEADER_RE.search(hdr_txt):
                continue
            col_vals = [grid[r][c_off] for r in range(data_start_idx, data_end_idx + 1) if c_off < len(grid[r])]
            num_count = sum(1 for v in col_vals if _is_numeric_cell(v))
            non_empty = sum(1 for v in col_vals if _cell_str(v))
            if non_empty > 0 and num_count >= max(1, int(non_empty * 0.6)):
                col_abs = start_col + c_off
                letter = _col_letter(col_abs)
                ws.Cells(target_row, col_abs).Formula = f"=SUM({letter}{data_start_row}:{letter}{data_end_row})"
                summed_cols.append(hdr_txt or letter)

        if not summed_cols:
            return {"ok": False, "error": "No numeric columns found to total"}

        tot_rng = ws.Range(ws.Cells(target_row, start_col), ws.Cells(target_row, end_col))
        tot_rng.Font.Name = "Segoe UI"
        tot_rng.Font.Bold = True
        tot_rng.Font.Color = pal["primary"]
        tot_rng.Interior.Color = pal["banner_bg"]
        try:
            tot_rng.Borders(8).LineStyle = 1      # xlEdgeTop = 8, xlContinuous = 1
            tot_rng.Borders(8).Color = pal["primary"]
            tot_rng.Borders(9).LineStyle = -4119  # xlEdgeBottom = 9, xlDouble = -4119
            tot_rng.Borders(9).Color = pal["primary"]
            ws.Rows(target_row).RowHeight = 24
        except Exception:
            pass

        summary = (
            f"Added '{label_text}' row on {ws_name} (row {target_row}) with live SUM formulas for "
            f"{len(summed_cols)} column(s): {', '.join(summed_cols[:6])}."
        )
        return {
            "ok": True,
            "sheet": ws_name,
            "target_row": target_row,
            "summed_columns": summed_cols,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Excel totals failed ({type(exc).__name__}: {exc})"}
    finally:
        try:
            app.ScreenUpdating = prev_updating
        except Exception:
            pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


_CURRENCY_STR_RE = re.compile(r"^\s*\$\s*([+-]?\d{1,3}(?:,\d{3})*(?:\.\d+)?|[+-]?\d+(?:\.\d+)?)\s*$")
_PERCENT_STR_RE = re.compile(r"^\s*([+-]?\d+(?:\.\d+)?)\s*%\s*$")


def excel_clean_data(*, app: Any | None = None) -> dict[str, Any]:
    """Trim excess whitespace, parse text currency/percentages into numeric values, and remove exact duplicate rows."""
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Excel.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    prev_updating = True
    try:
        wb = getattr(app, "ActiveWorkbook", None)
        ws = getattr(app, "ActiveSheet", None)
        if wb is None or ws is None:
            return {"ok": False, "error": "No active Excel workbook or worksheet"}
        ws_name = str(getattr(ws, "Name", "") or "Sheet1")
        used = ws.UsedRange
        start_row = int(getattr(used, "Row", 1) or 1)
        start_col = int(getattr(used, "Column", 1) or 1)
        total_rows = int(getattr(used.Rows, "Count", 0) or 0)
        total_cols = int(getattr(used.Columns, "Count", 0) or 0)
        if total_rows <= 0 or total_cols <= 0:
            return {"ok": False, "error": "Active worksheet is empty"}

        take_rows = min(total_rows, 500)
        take_cols = min(total_cols, 40)
        end_row = start_row + take_rows - 1
        end_col = start_col + take_cols - 1
        rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(end_row, end_col))
        grid = _normalize_2d_values(rng.Value)
        header_off = detect_header_row_offset(grid)

        try:
            prev_updating = bool(app.ScreenUpdating)
            app.ScreenUpdating = False
        except Exception:
            pass

        trimmed_cells = 0
        parsed_numbers = 0
        cleaned_rows: list[list[Any]] = []
        for r_i, row in enumerate(grid):
            row_out: list[Any] = []
            for c_i, val in enumerate(row):
                abs_r = start_row + r_i
                abs_c = start_col + c_i
                if isinstance(val, str):
                    stripped = re.sub(r"[ \t]{2,}", " ", val.strip())
                    m_cur = _CURRENCY_STR_RE.match(stripped) if r_i > header_off else None
                    m_pct = _PERCENT_STR_RE.match(stripped) if r_i > header_off else None
                    if m_cur:
                        num = float(m_cur.group(1).replace(",", ""))
                        cell = ws.Cells(abs_r, abs_c)
                        cell.Value = num
                        try:
                            cell.NumberFormat = "$#,##0.00"
                        except Exception:
                            pass
                        parsed_numbers += 1
                        row_out.append(num)
                    elif m_pct:
                        num = float(m_pct.group(1)) / 100.0
                        cell = ws.Cells(abs_r, abs_c)
                        cell.Value = num
                        try:
                            cell.NumberFormat = "0.0%"
                        except Exception:
                            pass
                        parsed_numbers += 1
                        row_out.append(num)
                    else:
                        if stripped != val:
                            ws.Cells(abs_r, abs_c).Value = stripped
                            trimmed_cells += 1
                        row_out.append(stripped)
                else:
                    row_out.append(val)
            cleaned_rows.append(row_out)

        seen: set[tuple[str, ...]] = set()
        dup_abs_rows: list[int] = []
        for r_i in range(header_off + 1, len(cleaned_rows)):
            sig = tuple(_cell_str(v, max_len=120).lower() for v in cleaned_rows[r_i])
            if not any(sig):
                continue
            if sig in seen:
                dup_abs_rows.append(start_row + r_i)
            else:
                seen.add(sig)

        removed_dups = 0
        for abs_r in reversed(dup_abs_rows):
            try:
                ws.Rows(abs_r).Delete()
                removed_dups += 1
            except Exception:
                pass

        summary = (
            f"Cleaned {ws_name}: trimmed {trimmed_cells} text cell(s), "
            f"converted {parsed_numbers} currency/percent value(s), "
            f"and removed {removed_dups} duplicate row(s)."
        )
        return {
            "ok": True,
            "sheet": ws_name,
            "trimmed_cells": trimmed_cells,
            "parsed_numbers": parsed_numbers,
            "removed_duplicates": removed_dups,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Excel clean failed ({type(exc).__name__}: {exc})"}
    finally:
        try:
            app.ScreenUpdating = prev_updating
        except Exception:
            pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def excel_add_chart(
    chart_type: str = "column",
    title: str = "",
    *,
    app: Any | None = None,
) -> dict[str, Any]:
    """Create a clean embedded Excel chart from the active table and place it beside the data."""
    ctype = (chart_type or "column").strip().lower()
    if ctype not in _EXCEL_CHART_CODES:
        ctype = "column"
    xl_type = _EXCEL_CHART_CODES[ctype]
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Excel.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    try:
        wb = getattr(app, "ActiveWorkbook", None)
        ws = getattr(app, "ActiveSheet", None)
        if wb is None or ws is None:
            return {"ok": False, "error": "No active Excel workbook or worksheet"}
        ws_name = str(getattr(ws, "Name", "") or "Sheet1")
        used = ws.UsedRange
        start_row = int(getattr(used, "Row", 1) or 1)
        start_col = int(getattr(used, "Column", 1) or 1)
        total_rows = int(getattr(used.Rows, "Count", 0) or 0)
        total_cols = int(getattr(used.Columns, "Count", 0) or 0)
        if total_rows < 2 or total_cols < 2:
            return {"ok": False, "error": "Need at least 2 rows and 2 columns to build a chart"}

        take_rows = min(total_rows, 60)
        take_cols = min(total_cols, 12)
        end_row = start_row + take_rows - 1
        end_col = start_col + take_cols - 1
        sample_rng = ws.Range(ws.Cells(start_row, start_col), ws.Cells(end_row, end_col))
        grid = _normalize_2d_values(sample_rng.Value)
        header_off = detect_header_row_offset(grid)
        header_row = start_row + header_off

        chart_end_row = end_row
        if grid and _cell_str(grid[-1][0]).lower() in ("total", "totals", "grand total") and chart_end_row > header_row + 1:
            chart_end_row -= 1

        src_rng = ws.Range(ws.Cells(header_row, start_col), ws.Cells(chart_end_row, end_col))
        anchor = ws.Cells(header_row, end_col + 2)
        left = float(getattr(anchor, "Left", 420.0) or 420.0)
        top = float(getattr(anchor, "Top", 20.0) or 20.0)
        chart_obj = ws.ChartObjects().Add(left, top, 460.0, 290.0)
        chart = chart_obj.Chart
        chart.ChartType = xl_type
        chart.SetSourceData(src_rng)
        chart_title = (title or "").strip() or f"{ws_name} Overview"
        try:
            chart.HasTitle = True
            chart.ChartTitle.Text = chart_title
        except Exception:
            pass
        try:
            chart.HasLegend = True
        except Exception:
            pass

        summary = (
            f"Inserted a {ctype} chart ('{chart_title}') on {ws_name} from rows {header_row}–{chart_end_row}."
        )
        return {
            "ok": True,
            "sheet": ws_name,
            "chart_type": ctype,
            "title": chart_title,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Excel chart failed ({type(exc).__name__}: {exc})"}
    finally:
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


# ------------------------------------------------------------------ Extended Word COM Actions
def word_insert_section(
    heading: str,
    body: str,
    position: str = "end",
    *,
    app: Any | None = None,
) -> dict[str, Any]:
    """Insert a styled Heading 2 + body paragraphs (with automatic bullet lists) directly into Word via COM."""
    heading_clean = (heading or "").strip()
    body_clean = (body or "").replace("\\n", "\n").strip()
    if not heading_clean and not body_clean:
        return {"ok": False, "error": "Nothing to insert (empty heading and body)"}

    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Word.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    undo_rec = None
    started_undo = False
    prev_updating = True
    try:
        doc = getattr(app, "ActiveDocument", None)
        if doc is None:
            return {"ok": False, "error": "No active Word document"}
        doc_name = str(getattr(doc, "Name", "") or "Document")

        try:
            undo_rec = getattr(app, "UndoRecord", None)
            if undo_rec is not None:
                undo_rec.StartCustomRecord("Updraft Insert Section")
                started_undo = True
        except Exception:
            started_undo = False

        try:
            prev_updating = bool(app.ScreenUpdating)
            app.ScreenUpdating = False
        except Exception:
            pass

        pos = (position or "end").strip().lower()
        if pos == "start":
            insert_rng = doc.Range(0, 0)
        else:
            end_pos = max(0, int(getattr(doc.Content, "End", 1) or 1) - 1)
            insert_rng = doc.Range(end_pos, end_pos)
            if end_pos > 0:
                insert_rng.InsertParagraphAfter()
                insert_rng.Collapse(0)

        lines_added = 0
        if heading_clean:
            insert_rng.InsertAfter(heading_clean)
            try:
                insert_rng.Style = doc.Styles("Heading 2")
            except Exception:
                pass
            insert_rng.InsertParagraphAfter()
            insert_rng.Collapse(0)
            lines_added += 1

        bullet_count = 0
        for raw_line in body_clean.splitlines():
            line = raw_line.strip()
            if not line:
                continue
            is_bullet = line.startswith(("- ", "* ", "• "))
            text = line[2:].strip() if is_bullet else line
            insert_rng.InsertAfter(text)
            try:
                insert_rng.Style = doc.Styles("Normal")
            except Exception:
                pass
            if is_bullet:
                try:
                    insert_rng.ListFormat.ApplyBulletDefault()
                    bullet_count += 1
                except Exception:
                    pass
            insert_rng.InsertParagraphAfter()
            insert_rng.Collapse(0)
            lines_added += 1

        summary = (
            f"Inserted section '{heading_clean or 'Content'}' into {doc_name} "
            f"({lines_added} paragraph(s)"
            + (f", {bullet_count} bullet(s)" if bullet_count else "")
            + ", single-step Ctrl+Z undo)."
        )
        return {
            "ok": True,
            "document": doc_name,
            "heading": heading_clean,
            "paragraphs_added": lines_added,
            "bullets_added": bullet_count,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Word insert section failed ({type(exc).__name__}: {exc})"}
    finally:
        try:
            app.ScreenUpdating = prev_updating
        except Exception:
            pass
        if started_undo and undo_rec is not None:
            try:
                undo_rec.EndCustomRecord()
            except Exception:
                pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def word_add_toc(*, app: Any | None = None) -> dict[str, Any]:
    """Insert an automatic Table of Contents near the top of the active Word document."""
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("Word.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    undo_rec = None
    started_undo = False
    try:
        doc = getattr(app, "ActiveDocument", None)
        if doc is None:
            return {"ok": False, "error": "No active Word document"}
        doc_name = str(getattr(doc, "Name", "") or "Document")

        try:
            undo_rec = getattr(app, "UndoRecord", None)
            if undo_rec is not None:
                undo_rec.StartCustomRecord("Updraft Table of Contents")
                started_undo = True
        except Exception:
            started_undo = False

        insert_pos = 0
        try:
            if int(getattr(doc.Paragraphs, "Count", 0) or 0) >= 1:
                p1 = doc.Paragraphs(1)
                st_name = str(getattr(getattr(p1, "Style", None), "NameLocal", "") or "").lower()
                if st_name == "title":
                    insert_pos = int(getattr(p1.Range, "End", 0) or 0)
        except Exception:
            insert_pos = 0

        rng = doc.Range(insert_pos, insert_pos)
        rng.InsertAfter("Table of Contents")
        try:
            rng.Style = doc.Styles("Heading 1")
        except Exception:
            pass
        rng.InsertParagraphAfter()
        rng.Collapse(0)
        doc.TablesOfContents.Add(
            Range=rng,
            RightAlignPageNumbers=True,
            UseHeadingStyles=True,
            UpperHeadingLevel=1,
            LowerHeadingLevel=3,
            UseHyperlinks=True,
        )
        summary = f"Inserted an automatic Table of Contents into {doc_name} (Headings 1–3, single-step Ctrl+Z undo)."
        return {
            "ok": True,
            "document": doc_name,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"Word Table of Contents failed ({type(exc).__name__}: {exc})"}
    finally:
        if started_undo and undo_rec is not None:
            try:
                undo_rec.EndCustomRecord()
            except Exception:
                pass
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


# ------------------------------------------------------------------ PowerPoint COM Bridge
def read_ppt_snapshot(
    *,
    max_slides: int = 20,
    max_chars: int = 2400,
    app: Any | None = None,
) -> dict[str, Any]:
    """Fast read-only snapshot of slide titles and bullet text in the active PowerPoint deck."""
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("PowerPoint.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    try:
        pres = getattr(app, "ActivePresentation", None)
        if pres is None:
            return {"ok": False, "error": "No active PowerPoint presentation"}
        pres_name = str(getattr(pres, "Name", "") or "Presentation")
        slides = pres.Slides
        total_slides = int(getattr(slides, "Count", 0) or 0)
        lines = [f"Presentation: {pres_name} | Slides: {total_slides}"]
        for si in range(1, min(total_slides, max_slides) + 1):
            slide = slides(si)
            parts: list[str] = []
            try:
                sh_count = int(getattr(slide.Shapes, "Count", 0) or 0)
                for shi in range(1, min(sh_count, 16) + 1):
                    sh = slide.Shapes(shi)
                    if getattr(sh, "HasTextFrame", False) and getattr(sh.TextFrame, "HasText", False):
                        txt = _cell_str(getattr(sh.TextFrame.TextRange, "Text", ""), max_len=140)
                        if txt:
                            parts.append(txt)
            except Exception:
                pass
            lines.append(f"Slide {si}: " + (" | ".join(parts) if parts else "(blank/visual)"))
            if sum(len(x) + 1 for x in lines) >= max_chars:
                break
        if total_slides > max_slides:
            lines.append(f"... ({total_slides - max_slides} more slides)")
        return {
            "ok": True,
            "presentation": pres_name,
            "slides": total_slides,
            "text": "\n".join(lines)[:max_chars],
        }
    except Exception as exc:
        return {"ok": False, "error": f"PowerPoint read failed ({type(exc).__name__}: {exc})"}
    finally:
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass


def polish_ppt_deck(theme: str = "navy", *, app: Any | None = None) -> dict[str, Any]:
    """Unify typography, title accents, spacing, tables, and slide numbers across the active PowerPoint deck."""
    theme_key = normalize_theme(theme)
    pal = _THEMES[theme_key]
    pythoncom = None
    owns_com = False
    if app is None:
        pythoncom, app, err = _get_active_app("PowerPoint.Application")
        if app is None:
            return {"ok": False, "error": err}
        owns_com = True

    try:
        pres = getattr(app, "ActivePresentation", None)
        if pres is None:
            return {"ok": False, "error": "No active PowerPoint presentation"}
        pres_name = str(getattr(pres, "Name", "") or "Presentation")
        slides = pres.Slides
        total_slides = int(getattr(slides, "Count", 0) or 0)
        if total_slides <= 0:
            return {"ok": False, "error": "Active PowerPoint deck has no slides"}

        scan_slides = min(total_slides, 80)
        shapes_styled = 0
        tables_styled = 0

        for si in range(1, scan_slides + 1):
            slide = slides(si)
            try:
                slide.HeadersFooters.SlideNumber.Visible = True
            except Exception:
                pass
            title_shape = None
            try:
                if getattr(slide.Shapes, "HasTitle", False):
                    title_shape = slide.Shapes.Title
            except Exception:
                title_shape = None

            sh_count = int(getattr(slide.Shapes, "Count", 0) or 0)
            for shi in range(1, min(sh_count, 40) + 1):
                sh = slide.Shapes(shi)
                is_title = title_shape is not None and sh == title_shape
                try:
                    if getattr(sh, "HasTextFrame", False) and getattr(sh.TextFrame, "HasText", False):
                        tr = sh.TextFrame.TextRange
                        tr.Font.Name = "Segoe UI"
                        if is_title:
                            tr.Font.Bold = True
                            tr.Font.Color.RGB = pal["primary"]
                            tr.Font.Size = 32.0 if si == 1 else 26.0
                        else:
                            tr.Font.Color.RGB = pal["text"]
                            cur_sz = float(getattr(tr.Font, "Size", 16.0) or 16.0)
                            if cur_sz < 14.0:
                                tr.Font.Size = 15.0
                        shapes_styled += 1
                except Exception:
                    pass
                try:
                    if getattr(sh, "HasTable", False):
                        tbl = sh.Table
                        r_count = int(getattr(tbl.Rows, "Count", 0) or 0)
                        c_count = int(getattr(tbl.Columns, "Count", 0) or 0)
                        for ri in range(1, min(r_count, 30) + 1):
                            for ci in range(1, min(c_count, 15) + 1):
                                cell = tbl.Cell(ri, ci)
                                cell.Shape.TextFrame.TextRange.Font.Name = "Segoe UI"
                                if ri == 1:
                                    cell.Shape.Fill.ForeColor.RGB = pal["primary"]
                                    cell.Shape.TextFrame.TextRange.Font.Bold = True
                                    cell.Shape.TextFrame.TextRange.Font.Color.RGB = pal["white"]
                                else:
                                    cell.Shape.Fill.ForeColor.RGB = pal["zebra"] if (ri % 2 == 0) else pal["white"]
                                    cell.Shape.TextFrame.TextRange.Font.Bold = False
                                    cell.Shape.TextFrame.TextRange.Font.Color.RGB = pal["text"]
                        tables_styled += 1
                except Exception:
                    pass

        summary = (
            f"Polished {pres_name} ({scan_slides} slide(s), {theme_key} theme): "
            f"unified Segoe UI typography across {shapes_styled} text block(s), enabled slide numbers"
            + (f", and styled {tables_styled} table(s)." if tables_styled else ".")
        )
        return {
            "ok": True,
            "presentation": pres_name,
            "theme": theme_key,
            "slides": scan_slides,
            "shapes_styled": shapes_styled,
            "tables_styled": tables_styled,
            "summary": summary,
        }
    except Exception as exc:
        return {"ok": False, "error": f"PowerPoint polish failed ({type(exc).__name__}: {exc})"}
    finally:
        if owns_com and pythoncom is not None:
            try:
                pythoncom.CoUninitialize()
            except Exception:
                pass
