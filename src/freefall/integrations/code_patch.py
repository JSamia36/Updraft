"""Safe local file-level code patching with unified diff preview and automatic backup.

Never writes outside the allowed workspace root, never touches secret/credential files
(`.env`, `*.pem`, `*.key`, `keys.dpapi`), and creates a timestamped backup under
`~/.freefall/patch-backups/` before every atomic write so fixes are always reversible.
"""
from __future__ import annotations

import difflib
import os
import re
import shutil
import time
from pathlib import Path
from typing import Any

_BLOCKED_NAMES = frozenset({".env", ".env.local", ".env.production", "keys.dpapi", "id_rsa", "id_ed25519"})
_BLOCKED_SUFFIXES = frozenset({".pem", ".key", ".p12", ".pfx", ".dpapi", ".exe", ".dll", ".pyd"})
_MAX_FILE_BYTES = 2 * 1024 * 1024  # 2 MB safety cap


def _resolve_safe_path(file_path: str, workspace_root: str | Path | None = None) -> tuple[Path | None, str]:
    raw = (file_path or "").strip().strip('"').strip("'")
    if not raw:
        return None, "File path is required"
    root = Path(workspace_root or os.getcwd()).resolve()
    cand = Path(raw)
    target = (root / cand).resolve() if not cand.is_absolute() else cand.resolve()

    # Enforce workspace containment
    try:
        target.relative_to(root)
    except ValueError:
        return None, f"Refused: '{target}' is outside workspace root '{root}'"

    name_low = target.name.lower()
    if name_low in _BLOCKED_NAMES or name_low.startswith(".env.") or target.suffix.lower() in _BLOCKED_SUFFIXES:
        return None, f"Refused: patching protected or binary file '{target.name}' is blocked"
    if not target.is_file():
        return None, f"File not found: {target}"
    if target.stat().st_size > _MAX_FILE_BYTES:
        return None, f"Refused: file exceeds {_MAX_FILE_BYTES // 1024} KB safety limit"
    return target, ""


def preview_patch(
    file_path: str,
    find_text: str,
    replace_text: str,
    *,
    workspace_root: str | Path | None = None,
    replace_all: bool = False,
) -> dict[str, Any]:
    """Compute an exact unified diff preview without modifying the file on disk."""
    target, err = _resolve_safe_path(file_path, workspace_root=workspace_root)
    if target is None:
        return {"ok": False, "error": err}
    if not find_text:
        return {"ok": False, "error": "find_text cannot be empty"}

    try:
        original = target.read_text(encoding="utf-8")
    except Exception as exc:
        return {"ok": False, "error": f"Could not read file as UTF-8 ({type(exc).__name__}: {exc})"}

    count = original.count(find_text)
    if count == 0:
        return {"ok": False, "error": f"Target snippet not found in {target.name}"}
    if count > 1 and not replace_all:
        return {
            "ok": False,
            "error": f"Target snippet matched {count} times in {target.name}; include more surrounding context or set replace_all=True",
        }

    updated = original.replace(find_text, replace_text) if replace_all else original.replace(find_text, replace_text, 1)
    if updated == original:
        return {"ok": False, "error": "Replacement produces no change"}

    diff_lines = list(
        difflib.unified_diff(
            original.splitlines(keepends=True),
            updated.splitlines(keepends=True),
            fromfile=f"a/{target.name}",
            tofile=f"b/{target.name}",
            n=3,
        )
    )
    diff_text = "".join(diff_lines)
    added = sum(1 for ln in diff_lines if ln.startswith("+") and not ln.startswith("+++"))
    removed = sum(1 for ln in diff_lines if ln.startswith("-") and not ln.startswith("---"))
    return {
        "ok": True,
        "path": str(target),
        "file_name": target.name,
        "matches": count if replace_all else 1,
        "lines_added": added,
        "lines_removed": removed,
        "diff": diff_text[:6000],
        "updated_content": updated,
    }


def apply_patch(
    file_path: str,
    find_text: str,
    replace_text: str,
    *,
    workspace_root: str | Path | None = None,
    replace_all: bool = False,
    backup_dir: str | Path | None = None,
) -> dict[str, Any]:
    """Create a timestamped backup and apply an exact search/replace patch atomically."""
    prev = preview_patch(
        file_path,
        find_text,
        replace_text,
        workspace_root=workspace_root,
        replace_all=replace_all,
    )
    if not prev.get("ok"):
        return prev

    target = Path(prev["path"])
    bdir = Path(backup_dir) if backup_dir else (Path.home() / ".freefall" / "patch-backups")
    bdir.mkdir(parents=True, exist_ok=True)
    safe_stem = re.sub(r"[^A-Za-z0-9_.-]+", "_", target.name)
    stamp = time.strftime("%Y%m%d-%H%M%S")
    backup_path = bdir / f"{stamp}_{int(time.time() * 1000) % 1000:03d}_{safe_stem}.bak"

    try:
        shutil.copy2(target, backup_path)
        tmp_path = target.with_name(f".{target.name}.updraft.tmp")
        tmp_path.write_text(prev["updated_content"], encoding="utf-8")
        os.replace(tmp_path, target)
    except Exception as exc:
        return {"ok": False, "error": f"Failed to write patch ({type(exc).__name__}: {exc})"}

    summary = (
        f"Patched {target.name} (+{prev['lines_added']}/-{prev['lines_removed']} lines; "
        f"backup saved to {backup_path.name})."
    )
    return {
        "ok": True,
        "path": str(target),
        "file_name": target.name,
        "backup_path": str(backup_path),
        "lines_added": prev["lines_added"],
        "lines_removed": prev["lines_removed"],
        "diff": prev["diff"],
        "summary": summary,
    }
