"""Claude Code CLI provider: plans through the user's own signed-in `claude` CLI.

`claude-cli:` (or `claude-code:`) runs the Claude Code CLI the user already
installed and signed in with (`claude auth login`), in locked-down headless
stream-json mode (`claude -p --input-format stream-json --output-format stream-json`).
"""
from __future__ import annotations

import asyncio
import json
import os
import shutil
import subprocess
import sys
from collections import deque
from pathlib import Path
from typing import Any, AsyncIterator, Sequence

from .base import Frame, Message, ProviderError, StreamTiming, ToolSpec

INSTALL_HINT = (
    "Freefall could not find the Claude Code CLI (`claude`). Install it from "
    "https://claude.ai/code, run `claude auth login`, or set FREEFALL_CLAUDE_BIN."
)
SIGN_IN_HINT = "Run `claude auth login` in your terminal to sign in with your Claude account."

_ENV_KEEP_COMMON = {
    "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "LANG", "TERM",
    "CLAUDE_CONFIG_DIR", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS",
    "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "ALL_PROXY",
    "https_proxy", "http_proxy", "no_proxy", "all_proxy",
}
_ENV_KEEP_WINDOWS = {
    "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
    "SystemRoot", "SYSTEMROOT", "SYSTEMDRIVE", "COMSPEC", "ComSpec",
    "PATHEXT", "TEMP", "TMP", "PROGRAMFILES", "ProgramFiles",
    "PROGRAMFILES(X86)", "ProgramFiles(x86)", "PROGRAMDATA", "ProgramData",
    "WINDIR", "windir", "NUMBER_OF_PROCESSORS", "OS",
}


def _candidate_paths(home: Path, env: dict[str, str]) -> list[Path]:
    names = ["claude.exe", "claude.cmd", "claude"] if sys.platform == "win32" else ["claude"]
    dirs: list[Path] = [home / ".local" / "bin"]
    if sys.platform == "win32":
        appdata = env.get("APPDATA")
        localapp = env.get("LOCALAPPDATA")
        if appdata:
            dirs.append(Path(appdata) / "npm")
        if localapp:
            dirs.append(Path(localapp) / "Programs" / "claude")
    else:
        dirs.extend([Path("/opt/homebrew/bin"), Path("/usr/local/bin"), home / ".npm-global" / "bin"])
    out: list[Path] = []
    for d in dirs:
        for name in names:
            out.append(d / name)
    return out


def find_claude(config: Any = None, env: dict[str, str] | None = None, home: Path | None = None) -> str | None:
    """Absolute path to the user's `claude` CLI, or None."""
    env = os.environ if env is None else env
    explicit = (getattr(config, "claude_bin", "") or env.get("FREEFALL_CLAUDE_BIN") or "").strip()
    if explicit:
        p = Path(os.path.expanduser(explicit))
        return str(p) if p.is_absolute() and p.is_file() else None
    for cand in _candidate_paths(home or Path.home(), env):
        if cand.is_file():
            return str(cand)
    found = shutil.which("claude", path=env.get("PATH", ""))
    if found:
        p = Path(found).resolve()
        try:
            cwd = Path.cwd().resolve()
            if p.parent == cwd:
                return None
        except OSError:
            pass
        if p.is_file():
            return str(p)
    return None


def child_env(claude_bin: str, env: dict[str, str] | None = None) -> dict[str, str]:
    """Trimmed environment for `claude`: keeps OS/auth/proxy vars, strips API keys."""
    env = os.environ if env is None else env
    keep = _ENV_KEEP_COMMON | (_ENV_KEEP_WINDOWS if sys.platform == "win32" else set())
    out = {k: v for k, v in env.items() if k in keep or k.startswith("LC_")}
    if "PATH" in env:
        out["PATH"] = env["PATH"]
    elif claude_bin:
        out["PATH"] = os.path.dirname(claude_bin)
    return out


def auth_status(claude_bin: str) -> dict[str, Any]:
    """Return {'logged_in': bool, 'auth_method': str, 'subscription': str} without leaking secrets."""
    try:
        kwargs: dict[str, Any] = dict(
            capture_output=True, text=True, timeout=10,
            stdin=subprocess.DEVNULL, env=child_env(claude_bin), cwd=str(Path.home()),
        )
        if sys.platform == "win32":
            kwargs["creationflags"] = subprocess.CREATE_NO_WINDOW
        r = subprocess.run([claude_bin, "auth", "status"], **kwargs)
        if r.returncode != 0:
            return {"logged_in": False, "auth_method": "", "subscription": ""}
        data = json.loads(r.stdout)
        return {
            "logged_in": bool(data.get("loggedIn")),
            "auth_method": str(data.get("authMethod") or ""),
            "subscription": str(data.get("subscriptionType") or ""),
        }
    except Exception:
        return {"logged_in": False, "auth_method": "", "subscription": ""}


def build_stream_payload(messages: Sequence[Message], images: Sequence[Frame]) -> tuple[str, dict[str, Any]]:
    """Build (system_prompt, stream-json user message) with inline base64 images."""
    system = "\n\n".join(m.content for m in messages if m.role == "system" and m.content)
    convo = [m for m in messages if m.role != "system" and m.content]
    if len(convo) == 1:
        text = convo[0].content
    else:
        text = "\n\n".join(f"[{m.role}]\n{m.content}" for m in convo)

    content: list[dict[str, Any]] = [
        {"type": "image", "source": {"type": "base64", "media_type": f.mime, "data": f.b64()}}
        for f in images
    ]
    content.append({"type": "text", "text": text or "Look at the screen and choose the next commands."})
    return system, {
        "type": "user",
        "message": {
            "role": "user",
            "content": content,
        },
    }


DEFAULT_EFFORT = "low"


def launch_argv(claude_bin: str, *, model: str = "", effort: str = DEFAULT_EFFORT, system_prompt: str = "") -> list[str]:
    """Locked-down headless `claude -p` command line."""
    argv = [
        claude_bin,
        "-p",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--tools", "",
        "--strict-mcp-config",
        "--no-session-persistence",
        "--disable-slash-commands",
    ]
    if effort:
        argv += ["--effort", effort]
    if model and model != "default":
        argv += ["--model", model]
    if system_prompt:
        argv += ["--system-prompt", system_prompt]
    return argv


class ClaudeCLIProvider:
    """Plans with the user's Claude subscription through the local `claude` CLI."""

    supports_images = True
    supports_audio_in = False
    coordinate_space = "pixels"

    def __init__(
        self,
        model: str = "",
        *,
        claude_bin: str | None = None,
        workdir: str | None = None,
        effort: str = "low",
        turn_timeout_s: float = 90.0,
    ):
        self.model = "" if model in ("", "default") else model
        self.name = f"claude-cli:{self.model or 'haiku'}"
        self._cli_model = self.model or "haiku"
        self.claude_bin = claude_bin
        self.workdir = workdir
        self.effort = effort
        self.turn_timeout_s = turn_timeout_s
        self.timing = StreamTiming()

    async def stream(
        self,
        messages: list[Message],
        *,
        images: Sequence[Frame] = (),
        tools: Sequence[ToolSpec] = (),
        max_tokens: int = 800,
    ) -> AsyncIterator[str]:
        if not self.claude_bin:
            raise ProviderError(INSTALL_HINT)
        self.timing = StreamTiming()
        system, user_msg = build_stream_payload(messages, images)

        cli_system = system
        if len(system) > 12000:
            cli_system = ""
            user_msg["message"]["content"].insert(
                0, {"type": "text", "text": f"<instructions>\n{system}\n</instructions>"}
            )

        argv = launch_argv(
            self.claude_bin,
            model=self._cli_model,
            effort=self.effort,
            system_prompt=cli_system,
        )
        cwd = self.workdir
        if cwd:
            Path(cwd).mkdir(parents=True, exist_ok=True)
        else:
            cwd = str(Path.home())

        kwargs: dict[str, Any] = dict(
            cwd=cwd,
            env=child_env(self.claude_bin),
            stdin=asyncio.subprocess.PIPE,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            limit=32 * 1024 * 1024,
        )
        if sys.platform == "win32":
            kwargs["creationflags"] = subprocess.CREATE_NO_WINDOW

        try:
            proc = await asyncio.create_subprocess_exec(*argv, **kwargs)
        except OSError as exc:
            raise ProviderError(f"could not start Claude CLI ({exc.strerror or exc})") from exc

        err_tail: deque[str] = deque(maxlen=20)

        async def drain_stderr() -> None:
            assert proc.stderr is not None
            while line := await proc.stderr.readline():
                err_tail.append(line.decode("utf-8", "replace").rstrip())

        err_task = asyncio.create_task(drain_stderr())
        yielded_text = False
        got_result = False
        fallback_text: list[str] = []

        try:
            assert proc.stdin is not None and proc.stdout is not None
            payload_bytes = (json.dumps(user_msg, separators=(",", ":")) + "\n").encode("utf-8")
            proc.stdin.write(payload_bytes)
            await proc.stdin.drain()
            proc.stdin.close()

            deadline = asyncio.get_running_loop().time() + self.turn_timeout_s
            while True:
                left = deadline - asyncio.get_running_loop().time()
                if left <= 0:
                    raise ProviderError(f"Claude CLI turn took longer than {self.turn_timeout_s:.0f} s")
                try:
                    raw = await asyncio.wait_for(proc.stdout.readline(), left)
                except asyncio.TimeoutError as exc:
                    raise ProviderError(f"Claude CLI turn took longer than {self.turn_timeout_s:.0f} s") from exc
                if not raw:
                    break
                try:
                    ev = json.loads(raw)
                except ValueError:
                    continue
                if not isinstance(ev, dict):
                    continue

                ev_type = ev.get("type")
                if ev_type == "stream_event":
                    inner = ev.get("event") or {}
                    inner_type = inner.get("type")
                    if inner_type == "message_start":
                        self.timing.mark_headers()
                    elif inner_type == "content_block_delta":
                        delta = inner.get("delta") or {}
                        if delta.get("type") == "text_delta":
                            text = delta.get("text")
                            if text:
                                self.timing.mark_token()
                                yielded_text = True
                                yield text
                    elif inner_type == "message_delta":
                        usage = inner.get("usage") or {}
                        if usage.get("input_tokens") is not None:
                            self.timing.input_tokens = usage.get("input_tokens")
                        if usage.get("output_tokens") is not None:
                            self.timing.output_tokens = usage.get("output_tokens")
                elif ev_type == "assistant" and not yielded_text:
                    msg = ev.get("message") or {}
                    for block in msg.get("content") or []:
                        if isinstance(block, dict) and block.get("type") == "text" and block.get("text"):
                            fallback_text.append(block["text"])
                elif ev_type == "result":
                    got_result = True
                    usage = ev.get("usage") or {}
                    if usage.get("input_tokens") is not None:
                        self.timing.input_tokens = usage.get("input_tokens")
                    if usage.get("output_tokens") is not None:
                        self.timing.output_tokens = usage.get("output_tokens")
                    if ev.get("is_error"):
                        detail = str(ev.get("result") or "unknown error")[:200]
                        if "login" in detail.lower() or "auth" in detail.lower():
                            raise ProviderError(f"Claude CLI authentication failed. {SIGN_IN_HINT}")
                        raise ProviderError(f"Claude CLI error: {detail}")
                    if not yielded_text and not fallback_text and isinstance(ev.get("result"), str) and ev["result"]:
                        fallback_text.append(ev["result"])
                    break

            if not yielded_text and fallback_text:
                self.timing.mark_token()
                yield "".join(fallback_text)

            if got_result:
                try:
                    await asyncio.wait_for(proc.wait(), 0.2)
                except asyncio.TimeoutError:
                    pass
            else:
                rc = await asyncio.wait_for(proc.wait(), 5)
                await asyncio.gather(err_task, return_exceptions=True)
                if rc != 0 and not yielded_text and not fallback_text:
                    tail = " | ".join(list(err_tail)[-3:])[-300:]
                    if "not logged in" in tail.lower() or "auth" in tail.lower():
                        raise ProviderError(f"Claude CLI is not signed in. {SIGN_IN_HINT}")
                    raise ProviderError(f"Claude CLI exited with code {rc}" + (f": {tail}" if tail else ""))
            self.timing.mark_done()
        finally:
            if proc.returncode is None:
                try:
                    proc.kill()
                    await proc.wait()
                except OSError:
                    pass
            if not err_task.done():
                err_task.cancel()


def create(model: str, config: Any) -> ClaudeCLIProvider:
    data_dir = Path(getattr(config, "data_dir", "") or Path.home() / ".freefall").expanduser()
    env_effort = os.environ.get("FREEFALL_CLAUDE_EFFORT")
    effort = env_effort.strip() if env_effort is not None else getattr(config, "claude_effort", DEFAULT_EFFORT)
    return ClaudeCLIProvider(
        model,
        claude_bin=find_claude(config),
        workdir=str(data_dir / "claude-workdir"),
        effort=effort,
    )
