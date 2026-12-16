"""Link Freefall MCP with Claude Code, ChatGPT (Codex App), and Antigravity App."""
from __future__ import annotations

import json
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any


def freefall_executable() -> str:
    """Best absolute path to the `freefall` command for MCP server configs."""
    exe_name = "freefall.exe" if sys.platform == "win32" else "freefall"
    scripts = Path(sys.executable).resolve().parent
    cand = scripts / exe_name
    if cand.is_file():
        return str(cand)
    found = shutil.which("freefall")
    if found:
        return str(Path(found).resolve())
    return str(Path(sys.executable).resolve())


def mcp_command_and_args() -> tuple[str, list[str]]:
    exe = freefall_executable()
    if Path(exe).stem.lower().startswith("python"):
        return exe, ["-m", "freefall.cli", "mcp"]
    return exe, ["mcp"]


def _antigravity_config_path(home: Path) -> Path:
    """Official global Antigravity MCP config path (~/.gemini/config/mcp_config.json)."""
    return home / ".gemini" / "config" / "mcp_config.json"


def _codex_config_path(home: Path) -> Path:
    return home / ".codex" / "config.toml"


def _claude_config_path(home: Path) -> Path:
    return home / ".claude.json"


def _read_json(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _write_json(path: Path, data: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def _link_json_mcp(path: Path, command: str, args: list[str]) -> str:
    data = _read_json(path)
    servers = data.get("mcpServers")
    if not isinstance(servers, dict):
        servers = {}
        data["mcpServers"] = servers
    servers["freefall"] = {"command": command, "args": args}
    _write_json(path, data)
    return f"Linked in {path}"


def _unlink_json_mcp(path: Path) -> str:
    if not path.is_file():
        return f"Not configured ({path} does not exist)"
    data = _read_json(path)
    servers = data.get("mcpServers")
    if isinstance(servers, dict) and "freefall" in servers:
        del servers["freefall"]
        _write_json(path, data)
        return f"Unlinked from {path}"
    return f"Not configured in {path}"


_CODEX_SECTION = re.compile(
    r"(?ms)^\[mcp_servers\.freefall\]\r?\n.*?(?=^\[|\Z)"
)


def _toml_quote(s: str) -> str:
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


def _link_codex(home: Path, command: str, args: list[str]) -> str:
    path = _codex_config_path(home)
    path.parent.mkdir(parents=True, exist_ok=True)
    existing = path.read_text(encoding="utf-8") if path.is_file() else ""
    args_toml = ", ".join(_toml_quote(a) for a in args)
    block = (
        "[mcp_servers.freefall]\n"
        f"command = {_toml_quote(command)}\n"
        f"args = [{args_toml}]\n"
    )
    if _CODEX_SECTION.search(existing):
        updated = _CODEX_SECTION.sub(block + "\n", existing, count=1)
    else:
        sep = "\n" if existing and not existing.endswith("\n") else ""
        blank = "\n" if existing.strip() else ""
        updated = existing + sep + blank + block
    path.write_text(updated, encoding="utf-8")
    return f"Linked in {path}"


def _unlink_codex(home: Path) -> str:
    path = _codex_config_path(home)
    if not path.is_file():
        return f"Not configured ({path} does not exist)"
    existing = path.read_text(encoding="utf-8")
    if not _CODEX_SECTION.search(existing):
        return f"Not configured in {path}"
    updated = _CODEX_SECTION.sub("", existing)
    path.write_text(updated, encoding="utf-8")
    return f"Unlinked from {path}"


def _link_claude(home: Path, command: str, args: list[str]) -> str:
    from .providers.claude_cli import find_claude

    claude_bin = find_claude(home=home)
    if claude_bin:
        try:
            kwargs: dict[str, Any] = dict(capture_output=True, text=True, timeout=15, stdin=subprocess.DEVNULL)
            if sys.platform == "win32":
                kwargs["creationflags"] = subprocess.CREATE_NO_WINDOW
            subprocess.run([claude_bin, "mcp", "remove", "--scope", "user", "freefall"], **kwargs)
            r = subprocess.run(
                [claude_bin, "mcp", "add", "--scope", "user", "freefall", "--", command, *args],
                **kwargs,
            )
            if r.returncode == 0:
                return "Linked via `claude mcp add` (user scope)"
        except Exception:
            pass
    return _link_json_mcp(_claude_config_path(home), command, args)


def _unlink_claude(home: Path) -> str:
    from .providers.claude_cli import find_claude

    claude_bin = find_claude(home=home)
    if claude_bin:
        try:
            kwargs: dict[str, Any] = dict(capture_output=True, text=True, timeout=15, stdin=subprocess.DEVNULL)
            if sys.platform == "win32":
                kwargs["creationflags"] = subprocess.CREATE_NO_WINDOW
            r = subprocess.run([claude_bin, "mcp", "remove", "--scope", "user", "freefall"], **kwargs)
            if r.returncode == 0:
                return "Unlinked via `claude mcp remove`"
        except Exception:
            pass
    return _unlink_json_mcp(_claude_config_path(home))


def status(home: Path | None = None) -> dict[str, dict[str, Any]]:
    home = home or Path.home()
    claude_data = _read_json(_claude_config_path(home))
    ag_data = _read_json(_antigravity_config_path(home))
    codex_path = _codex_config_path(home)
    codex_text = codex_path.read_text(encoding="utf-8") if codex_path.is_file() else ""

    claude_linked = isinstance(claude_data.get("mcpServers"), dict) and "freefall" in claude_data["mcpServers"]
    ag_linked = isinstance(ag_data.get("mcpServers"), dict) and "freefall" in ag_data["mcpServers"]
    codex_linked = bool(_CODEX_SECTION.search(codex_text))

    return {
        "claude": {"linked": claude_linked, "config": str(_claude_config_path(home))},
        "chatgpt": {"linked": codex_linked, "config": str(codex_path)},
        "antigravity": {"linked": ag_linked, "config": str(_antigravity_config_path(home))},
    }


def link_target(target: str, *, unlink: bool = False, home: Path | None = None) -> dict[str, str]:
    home = home or Path.home()
    norm = target.strip().lower()
    if norm in ("codex", "codex-app", "openai"):
        norm = "chatgpt"
    if norm in ("agy", "gemini"):
        norm = "antigravity"
    targets = ["claude", "chatgpt", "antigravity"] if norm == "all" else [norm]
    command, args = mcp_command_and_args()
    results: dict[str, str] = {}
    for t in targets:
        if t == "claude":
            results[t] = _unlink_claude(home) if unlink else _link_claude(home, command, args)
        elif t == "chatgpt":
            results[t] = _unlink_codex(home) if unlink else _link_codex(home, command, args)
        elif t == "antigravity":
            results[t] = (
                _unlink_json_mcp(_antigravity_config_path(home))
                if unlink
                else _link_json_mcp(_antigravity_config_path(home), command, args)
            )
        else:
            raise ValueError(f"unknown integration target {t!r}; choose claude, chatgpt, antigravity, or all")
    return results
