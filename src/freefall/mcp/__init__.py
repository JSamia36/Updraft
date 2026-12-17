"""Freefall MCP tools. The app is the only live input backend."""

import asyncio
import hmac
import json
import os
import sys
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Literal

from mcp.server.fastmcp import FastMCP
from mcp.server.fastmcp.server import Settings
from mcp.types import ImageContent, TextContent
from starlette.responses import Response
from pydantic import BaseModel, Field

from ..config import load_config
from ..server import Session, discover_port, socket_path

Mode = Literal["dry-run", "background", "drive", "guide"]


class LocalHTTP(FastMCP):
    def streamable_http_app(self):
        token = os.environ.get("FREEFALL_MCP_TOKEN", "")
        if len(token) < 32 or not token.isascii() or not token.isprintable() or " " in token:
            raise ValueError("Set FREEFALL_MCP_TOKEN to a random token (32+ printable ASCII characters, no spaces)")
        expected = ("Bearer " + token).encode()
        app = super().streamable_http_app()

        def authenticate(next_app):
            async def handle(scope, receive, send):
                if scope["type"] == "http":
                    values = [v for k, v in scope["headers"] if k.lower() == b"authorization"]
                    if len(values) != 1 or not hmac.compare_digest(values[0], expected):
                        return await Response(status_code=401, headers={"WWW-Authenticate": "Bearer"})(scope, receive, send)
                await next_app(scope, receive, send)
            return handle

        app.add_middleware(authenticate)
        return app


class Decision(BaseModel):
    name: str
    kind: Literal["predicate", "choice", "score"]
    instructions: str
    options: list[str] | None = None
    levels: int | None = Field(None, ge=2, le=10)


class Bridge:
    def __init__(self):
        self.local = None

    async def close(self):
        if self.local:
            await self.local.close()
            self.local = None

    @staticmethod
    async def _open_windows(path):
        """(reader, writer, token) for the brain's loopback control port, or
        None when no brain is running (missing, stale or malformed endpoint)."""
        try:
            endpoint = json.loads(Path(path).read_text(encoding="utf-8"))
            port, token = int(endpoint["port"]), endpoint["token"]
            if not isinstance(token, str):
                return None
            reader, writer = await asyncio.wait_for(
                asyncio.open_connection("127.0.0.1", port, limit=16 << 20), 5
            )
        except (OSError, ValueError, KeyError, TypeError, TimeoutError):
            return None
        return reader, writer, token

    async def call(self, op, **args):
        path = socket_path(discover_port())
        conn = None
        if sys.platform == "win32":
            conn = await self._open_windows(path)
        else:
            try:
                reader, writer = await asyncio.open_unix_connection(path, limit=16 << 20)
                conn = reader, writer, None
            except (FileNotFoundError, ConnectionRefusedError):
                pass
        if conn is not None:
            reader, writer, token = conn
            request = dict(op=op, **args)
            if token is not None:
                request["token"] = token
            try:
                writer.write(json.dumps(request).encode() + b"\n")
                await writer.drain()
                response = json.loads(await reader.readline())
            finally:
                writer.close()
            if token is not None and response.get("error") == "unauthorized":
                response = {}  # endpoint file from an older run: use the local session
            if "error" in response:
                raise ValueError(response["error"])
            if "value" in response:
                await self.close()
                return response["value"]
        if not self.local:
            self.local = Session(load_config())
        return await self.local.call(op, **args)


def build(bridge=None, host="127.0.0.1", port=8766, *, http=False):
    bridge = bridge or Bridge()

    @asynccontextmanager
    async def lifespan(server):
        try:
            yield {}
        finally:
            await bridge.close()

    # Resolve the SDK lifespan forward reference before settings validation.
    Settings.model_rebuild()
    server = LocalHTTP if http else FastMCP
    m = server(
        "freefall",
        host=host,
        port=port,
        stateless_http=http,
        lifespan=None if http else lifespan,
    )

    @m.tool()
    async def freefall_observe():
        """Return the latest JPEG, frame sequence, mode, label and task states."""
        data = await bridge.call("observe")
        jpeg = data.pop("jpeg")
        return [
            TextContent(type="text", text=json.dumps(data)),
            ImageContent(type="image", data=jpeg, mimeType="image/jpeg"),
        ]

    @m.tool()
    async def freefall_run_task(
        text: str,
        mode: Mode | None = None,
        provider: str | None = None,
        decider: str | None = None,
    ) -> dict:
        """Start a task in `mode`, or in the app's current mode (Background by default; dry-run
        without the app). Poll freefall_task_status with task_id. Drive needs explicit app consent."""
        return await bridge.call(
            "run_task", text=text, mode=mode, provider=provider, decider=decider
        )

    @m.tool()
    async def freefall_task_status(id: int) -> dict:
        """Look up one task by numeric ID, including notes and completion state."""
        return await bridge.call("task_status", id=id)

    @m.tool()
    async def freefall_tasks() -> list[dict]:
        """List this session's active, queued, done and stopped tasks."""
        return await bridge.call("tasks")

    @m.tool()
    async def freefall_act(lines: list[str]) -> list[str]:
        """Run validated command lines in order through safety in the current mode. Coordinates are JPEG pixels."""
        return await bridge.call("act", lines=lines)

    @m.tool()
    async def freefall_point(instruction: str) -> list[str]:
        """Hand one short mouse step, e.g. 'Click the "Apply" button', to the pointer lane (Dexter).
        Its clicks, moves and scrolls run through safety in the current mode. Needs FREEFALL_POINTER
        and a client capturing one target app."""
        quoted = instruction.replace("\\", "\\\\").replace('"', '\\"')
        return await bridge.call("act", lines=[f'point "{quoted}"'])

    @m.tool()
    async def freefall_decide(questions: list[Decision]) -> list[dict]:
        """Ask predicate, choice (options) or score (levels) questions about the screen without acting."""
        return await bridge.call(
            "decide", questions=[q.model_dump() for q in questions]
        )

    @m.tool()
    async def freefall_stop() -> dict:
        """Cancel the current task and pending commands. A fresh frame is required to resume."""
        return await bridge.call("stop")

    @m.tool()
    async def freefall_set_mode(mode: Mode) -> dict:
        """Select a supported input mode while idle. Only the app can grant drive consent."""
        return await bridge.call("set_mode", mode=mode)

    @m.tool()
    async def freefall_annotate(
        say: str | None = None,
        highlights: list[list[int]] | None = None,
        circles: list[list[int]] | None = None,
        arrows: list[list[int]] | None = None,
        points: list[dict] | None = None,
        clear: bool = False,
    ) -> list[str]:
        """Draw visual annotations on the user's screen overlay and optionally speak an explanation,
        without clicking or typing. Coordinates are JPEG pixels from freefall_observe."""
        from ..commands import quote

        lines: list[str] = []
        if clear:
            lines.append("clear")
        if say and say.strip():
            lines.append(f"say {quote(say.strip())}")
        for box in highlights or []:
            if len(box) == 4:
                lines.append(f"highlight {int(box[0])} {int(box[1])} {int(box[2])} {int(box[3])}")
        for c in circles or []:
            if len(c) == 3:
                lines.append(f"circle {int(c[0])} {int(c[1])} {int(c[2])}")
        for a in arrows or []:
            if len(a) == 4:
                lines.append(f"arrow {int(a[0])} {int(a[1])} {int(a[2])} {int(a[3])}")
        for pt in points or []:
            if isinstance(pt, dict) and "x" in pt and "y" in pt:
                lbl = str(pt.get("label") or "").strip()
                lines.append(f"point {int(pt['x'])} {int(pt['y'])}" + (f" {quote(lbl)}" if lbl else ""))
        if not lines:
            raise ValueError("provide at least one annotation, say, or clear=True")
        return await bridge.call("act", lines=lines)

    @m.tool()
    async def freefall_guide(question: str, provider: str | None = None) -> dict:
        """Ask Freefall to visually explain code, math, or UI on the user's screen in Guide mode
        (highlights, circles, arrows, callout labels, and spoken explanation; never clicks or types)."""
        return await bridge.call("run_task", text=question, mode="guide", provider=provider)

    @m.tool()
    async def freefall_davinci(
        action: Literal[
            "status",
            "project_summary",
            "open_page",
            "add_marker",
            "list_timelines",
            "create_timeline",
            "generate_captions",
            "detect_silences",
            "punch_in",
        ] = "status",
        page: str | None = None,
        name: str | None = None,
        note: str | None = None,
        color: str | None = None,
        frame: int | None = None,
        media_path: str | None = None,
        zoom_percent: float | None = None,
    ) -> dict:
        """Inspect or control DaVinci Resolve locally via its scripting API (status, project_summary,
        open_page, add_marker, list_timelines, create_timeline, generate_captions, detect_silences,
        punch_in). Degrades gracefully when Resolve scripting is unavailable."""
        from ..integrations.davinci import davinci_action

        kwargs = {}
        if page is not None:
            kwargs["page"] = page
        if name is not None:
            kwargs["name"] = name
        if note is not None:
            kwargs["note"] = note
        if color is not None:
            kwargs["color"] = color
        if frame is not None:
            kwargs["frame"] = frame
        if media_path is not None:
            kwargs["media_path"] = media_path
        if zoom_percent is not None:
            kwargs["zoom_percent"] = zoom_percent
        return await asyncio.to_thread(davinci_action, action, **kwargs)

    @m.tool()
    async def freefall_office(
        action: Literal[
            "status",
            "read_excel",
            "redesign_excel",
            "excel_add_totals",
            "excel_clean_data",
            "excel_add_chart",
            "polish_word",
            "word_insert_section",
            "word_add_toc",
            "read_ppt",
            "polish_ppt",
        ] = "status",
        theme: Literal["navy", "slate", "forest"] = "navy",
        label: str | None = None,
        chart_type: Literal["column", "bar", "line", "pie"] = "column",
        title: str | None = None,
        heading: str | None = None,
        body: str | None = None,
        position: Literal["start", "end"] = "end",
    ) -> dict:
        """Inspect or apply safe Windows COM automation to the currently open Microsoft Excel,
        Word, or PowerPoint window (never overwrites files on disk)."""
        from ..integrations import office as office_bridge

        if action == "status":
            return await asyncio.to_thread(office_bridge.probe)
        if action == "read_excel":
            return await asyncio.to_thread(office_bridge.read_excel_snapshot)
        if action == "redesign_excel":
            return await asyncio.to_thread(office_bridge.redesign_excel_sheet, theme)
        if action == "excel_add_totals":
            return await asyncio.to_thread(office_bridge.excel_add_totals, label or "Total", theme)
        if action == "excel_clean_data":
            return await asyncio.to_thread(office_bridge.excel_clean_data)
        if action == "excel_add_chart":
            return await asyncio.to_thread(office_bridge.excel_add_chart, chart_type, title or "")
        if action == "polish_word":
            return await asyncio.to_thread(office_bridge.polish_word_document, theme)
        if action == "word_insert_section":
            return await asyncio.to_thread(office_bridge.word_insert_section, heading or "", body or "", position)
        if action == "word_add_toc":
            return await asyncio.to_thread(office_bridge.word_add_toc)
        if action == "read_ppt":
            return await asyncio.to_thread(office_bridge.read_ppt_snapshot)
        if action == "polish_ppt":
            return await asyncio.to_thread(office_bridge.polish_ppt_deck, theme)
        raise ValueError("unknown office action")

    @m.tool()
    async def freefall_browser_inspect(
        query: str = "",
        port: int | None = None,
    ) -> dict:
        """Read live DOM, computed CSS flexbox/grid rules, and console errors from Chrome/Edge
        running with --remote-debugging-port on localhost (read-only)."""
        from ..integrations.browser_cdp import inspect_page_cdp_async

        return await inspect_page_cdp_async(query=query, port=port)

    @m.tool()
    async def freefall_code_patch(
        path: str,
        find: str,
        replace: str,
        apply: bool = False,
    ) -> dict:
        """Preview (default apply=False) or atomically apply (with backup) a safe workspace-scoped
        code patch. Never modifies files outside the workspace or touches .env/secrets."""
        from ..integrations.code_patch import apply_patch, preview_patch

        fn = apply_patch if apply else preview_patch
        return await asyncio.to_thread(fn, path, find, replace)

    return m


def run(http):
    if not http:
        return build().run()
    host, port = http.rsplit(":", 1)
    if host != "127.0.0.1":
        raise ValueError("MCP HTTP requires 127.0.0.1")

    async def serve_http():
        # A shared local brain must survive individual stateless HTTP requests.
        bridge = Bridge()
        try:
            await build(bridge, host, int(port), http=True).run_streamable_http_async()
        finally:
            await bridge.close()

    asyncio.run(serve_http())
