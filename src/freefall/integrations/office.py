"""Safe, non-destructive Windows COM bridge for live Microsoft Excel & Word windows.

Connects ONLY to already-running Excel/Word instances via `GetActiveObject` (never spawns
hidden Office processes, never deletes user data, never saves/overwrites files on disk).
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
            "detail": err,
        }
    excel_running = False
    word_running = False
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
    return {
        "ok": True,
        "available": True,
        "excel_running": excel_running,
        "word_running": word_running,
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
