"""Opt-in, strictly localhost Chrome/Edge DevTools Protocol (CDP) read-only bridge.

Connects ONLY to `127.0.0.1:<port>` (default 9222, or `FREEFALL_CDP_PORT`) with a fast
timeout so normal runs without `--remote-debugging-port` incur <15 ms overhead.
Reads live DOM structure, computed CSS flexbox/grid layout rules, and page diagnostics
without clicking or opening DevTools manually.
"""
from __future__ import annotations

import asyncio
import json
import os
import urllib.request
from typing import Any

DEFAULT_CDP_PORT = 9222


def cdp_port(port: int | None = None) -> int:
    if port is not None and 1 <= int(port) <= 65535:
        return int(port)
    raw = os.environ.get("FREEFALL_CDP_PORT", "").strip()
    if raw.isdigit() and 1 <= int(raw) <= 65535:
        return int(raw)
    return DEFAULT_CDP_PORT


def probe_cdp(port: int | None = None, *, timeout_s: float = 0.25) -> dict[str, Any]:
    """Fast check for open Chrome/Edge remote-debugging tabs on localhost."""
    p = cdp_port(port)
    url = f"http://127.0.0.1:{p}/json/list"
    try:
        with urllib.request.urlopen(url, timeout=timeout_s) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
        targets = json.loads(raw)
        if not isinstance(targets, list):
            return {"ok": False, "available": False, "port": p, "tabs": [], "detail": "Invalid CDP target list"}
        pages = [
            {
                "id": str(t.get("id") or ""),
                "title": str(t.get("title") or ""),
                "url": str(t.get("url") or ""),
                "ws_url": str(t.get("webSocketDebuggerUrl") or ""),
            }
            for t in targets
            if isinstance(t, dict)
            and t.get("type") == "page"
            and t.get("webSocketDebuggerUrl")
            and not str(t.get("url") or "").startswith(("devtools://", "chrome-extension://"))
        ]
        return {
            "ok": True,
            "available": bool(pages),
            "port": p,
            "tabs": pages,
            "detail": f"CDP active on 127.0.0.1:{p} ({len(pages)} tab(s))" if pages else f"CDP listening on {p} (no page tabs)",
        }
    except Exception as exc:
        return {
            "ok": False,
            "available": False,
            "port": p,
            "tabs": [],
            "detail": f"Browser CDP not enabled on 127.0.0.1:{p} ({type(exc).__name__})",
        }


def _build_inspect_js(query: str) -> str:
    q_json = json.dumps((query or "").strip())
    return f"""(() => {{
  const query = ({q_json} || "").trim();
  const qLow = query.toLowerCase();
  const pickStyles = (el) => {{
    if (!el || el.nodeType !== 1) return null;
    const cs = window.getComputedStyle(el);
    const r = el.getBoundingClientRect();
    return {{
      tag: el.tagName.toLowerCase(),
      id: el.id || "",
      classes: typeof el.className === "string" ? el.className.trim().slice(0, 120) : "",
      text: (el.innerText || el.textContent || "").replace(/\\s+/g, " ").trim().slice(0, 100),
      rect: {{ x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height) }},
      display: cs.display,
      position: cs.position,
      flexDirection: cs.flexDirection,
      justifyContent: cs.justifyContent,
      alignItems: cs.alignItems,
      gap: cs.gap,
      gridTemplateColumns: cs.gridTemplateColumns,
      gridTemplateRows: cs.gridTemplateRows,
      width: cs.width,
      height: cs.height,
      margin: cs.margin,
      padding: cs.padding,
      overflow: cs.overflow,
      zIndex: cs.zIndex
    }};
  }};
  let matches = [];
  if (query) {{
    try {{
      const sel = document.querySelectorAll(query);
      for (const el of Array.from(sel).slice(0, 6)) matches.push(el);
    }} catch (_e) {{}}
    if (matches.length === 0) {{
      const all = Array.from(document.querySelectorAll("h1,h2,h3,h4,h5,h6,button,a,label,nav,header,main,section,div,span,p"));
      for (const el of all) {{
        const txt = (el.innerText || "").replace(/\\s+/g, " ").trim();
        if (!txt || txt.length > 200) continue;
        if (txt.toLowerCase().includes(qLow)) {{
          matches.push(el);
          if (matches.length >= 6) break;
        }}
      }}
    }}
  }} else {{
    const top = Array.from(document.querySelectorAll("header,nav,main,h1,h2,[class*='grid'],[class*='flex']")).slice(0, 6);
    matches = top;
  }}
  const inspected = matches.map((el) => ({{
    element: pickStyles(el),
    parent: pickStyles(el.parentElement)
  }}));
  return {{
    title: document.title || "",
    url: location.href || "",
    viewport: {{ w: window.innerWidth, h: window.innerHeight }},
    match_count: inspected.length,
    matches: inspected
  }};
}})()"""


async def inspect_page_cdp_async(
    query: str = "",
    *,
    port: int | None = None,
    timeout_s: float = 2.5,
) -> dict[str, Any]:
    """Inspect live DOM, computed CSS flexbox/grid layout, and parent containers via local CDP."""
    info = probe_cdp(port, timeout_s=min(0.4, timeout_s))
    if not info.get("available") or not info.get("tabs"):
        return {
            "ok": False,
            "available": False,
            "port": info.get("port", DEFAULT_CDP_PORT),
            "error": (
                f"Chrome/Edge remote debugging is not active on 127.0.0.1:{info.get('port', DEFAULT_CDP_PORT)}. "
                f"Launch Chrome/Edge with --remote-debugging-port={info.get('port', DEFAULT_CDP_PORT)} to enable live DOM/CSS inspection."
            ),
        }

    tab = info["tabs"][0]
    ws_url = tab["ws_url"]
    try:
        import websockets  # type: ignore

        async with asyncio.timeout(timeout_s):
            async with websockets.connect(ws_url, max_size=4 * 1024 * 1024) as ws:
                await ws.send(json.dumps({"id": 1, "method": "Runtime.enable"}))
                expr = _build_inspect_js(query)
                await ws.send(
                    json.dumps(
                        {
                            "id": 2,
                            "method": "Runtime.evaluate",
                            "params": {
                                "expression": expr,
                                "returnByValue": True,
                                "awaitPromise": False,
                            },
                        }
                    )
                )
                console_errors: list[str] = []
                eval_val: dict[str, Any] | None = None
                for _ in range(30):
                    raw = await ws.recv()
                    msg = json.loads(raw)
                    if msg.get("method") == "Runtime.exceptionThrown":
                        det = msg.get("params", {}).get("exceptionDetails", {})
                        txt = det.get("text") or det.get("exception", {}).get("description") or "JS exception"
                        console_errors.append(str(txt)[:200])
                    elif msg.get("id") == 2:
                        res = msg.get("result", {}).get("result", {})
                        if isinstance(res.get("value"), dict):
                            eval_val = res["value"]
                        break
                if eval_val is None:
                    return {"ok": False, "available": True, "error": "CDP evaluation returned no data"}
                eval_val["console_errors"] = console_errors[:8]
                eval_val["ok"] = True
                eval_val["available"] = True
                eval_val["summary"] = format_cdp_summary(eval_val, query=query)
                return eval_val
    except Exception as exc:
        return {
            "ok": False,
            "available": True,
            "error": f"CDP inspect failed ({type(exc).__name__}: {exc})",
        }


def inspect_page_cdp(query: str = "", *, port: int | None = None, timeout_s: float = 2.5) -> dict[str, Any]:
    """Synchronous wrapper around `inspect_page_cdp_async`."""
    try:
        return asyncio.run(inspect_page_cdp_async(query, port=port, timeout_s=timeout_s))
    except RuntimeError:
        # Already inside an event loop — callers in async context should await inspect_page_cdp_async
        return {"ok": False, "available": False, "error": "Use inspect_page_cdp_async inside an active event loop"}


def format_cdp_summary(data: dict[str, Any], *, query: str = "", max_chars: int = 1800) -> str:
    """Format a compact, planner-friendly DOM + computed CSS summary from CDP inspection data."""
    title = data.get("title") or "(untitled)"
    url = data.get("url") or ""
    vp = data.get("viewport") or {}
    lines = [f"Live Browser DOM/CSS ({title} | {url} | {vp.get('w', 0)}x{vp.get('h', 0)}):"]
    if query:
        lines[0] += f" query={query!r}"
    matches = data.get("matches") or []
    for idx, item in enumerate(matches[:5], 1):
        el = item.get("element") or {}
        par = item.get("parent") or {}
        el_tag = f"<{el.get('tag', '?')}" + (f"#{el['id']}" if el.get("id") else "") + (f".{el['classes'].replace(' ', '.')[:40]}" if el.get("classes") else "") + ">"
        r = el.get("rect") or {}
        lines.append(
            f"  {idx}. {el_tag} text={el.get('text', '')!r} rect=({r.get('x')},{r.get('y')} {r.get('w')}x{r.get('h')}) "
            f"display={el.get('display')} pos={el.get('position')} margin={el.get('margin')} padding={el.get('padding')}"
        )
        if par:
            par_tag = f"<{par.get('tag', '?')}" + (f"#{par['id']}" if par.get("id") else "") + ">"
            lines.append(
                f"     parent {par_tag}: display={par.get('display')} flexDir={par.get('flexDirection')} "
                f"justify={par.get('justifyContent')} align={par.get('alignItems')} gap={par.get('gap')} "
                f"gridCols={par.get('gridTemplateColumns')} overflow={par.get('overflow')}"
            )
    errs = data.get("console_errors") or []
    if errs:
        lines.append("  Console errors: " + "; ".join(errs[:4]))
    if not matches:
        lines.append("  (no matching elements found)")
    return "\n".join(lines)[:max_chars]
