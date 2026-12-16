"""Safe AST-based math function evaluator and Updraft Board graph generator.

NEVER calls Python ``eval()`` or ``exec()``. Only parses and walks a strictly
whitelisted AST subset (numbers, ``x``, arithmetic operators, ``**`` / ``^``,
and whitelisted ``math`` functions/constants), then renders exact 1000x600
blackboard commands (axes, ticks, labels, and smooth curve polylines).
"""
from __future__ import annotations

import ast
import math
import re
from typing import Callable

from ..commands import (
    WB_COLORS,
    WB_HEIGHT,
    WB_MAX_PLOT_POINTS,
    WB_WIDTH,
    Command,
    format_command,
)

MAX_EXPR_CHARS = 160
MAX_AST_NODES = 128
MAX_AST_DEPTH = 24
MAX_EXPONENT_ABS = 1000.0
DEFAULT_SAMPLE_POINTS = 61  # <= WB_MAX_PLOT_POINTS (64) and hits 0 on symmetric ranges

SAFE_CONSTANTS: dict[str, float] = {
    "pi": math.pi,
    "e": math.e,
}

SAFE_FUNCTIONS: dict[str, tuple[Callable[..., float], tuple[int, ...]]] = {
    "sin": (math.sin, (1,)),
    "cos": (math.cos, (1,)),
    "tan": (math.tan, (1,)),
    "sqrt": (math.sqrt, (1,)),
    "abs": (abs, (1,)),
    "log": (lambda *a: math.log10(a[0]) if len(a) == 1 else math.log(a[0], a[1]), (1, 2)),
    "ln": (math.log, (1,)),
    "exp": (math.exp, (1,)),
    "floor": (lambda v: float(math.floor(v)), (1,)),
    "ceil": (lambda v: float(math.ceil(v)), (1,)),
}

_LEADING_EQ_RE = re.compile(r"^\s*(?:y|f\s*\(\s*x\s*\))\s*=\s*", re.I)
_TOKEN_RE = re.compile(
    r"\s*(?:"
    r"(?P<NUMBER>(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)"
    r"|(?P<IDENT>[A-Za-z_][A-Za-z0-9_]*)"
    r"|(?P<POW>\*\*|\^)"
    r"|(?P<LPAREN>\()"
    r"|(?P<RPAREN>\))"
    r"|(?P<OP>[+\-*/,])"
    r"|(?P<BAD>.)"
    r")"
)
_UNICODE_MATH = str.maketrans(
    {
        "−": "-",
        "–": "-",
        "—": "-",
        "×": "*",
        "·": "*",
        "÷": "/",
    }
)


class MathExprError(ValueError):
    """Raised when a math expression contains invalid or disallowed syntax."""


def preprocess_math_expr(expr: str) -> str:
    """Normalize math notation (`^`, `y = ...`, Unicode ops, implicit multiplication)."""
    if not isinstance(expr, str):
        raise MathExprError("expression must be a string")
    raw = expr.strip()
    if not raw:
        raise MathExprError("expression cannot be empty")
    if len(raw) > MAX_EXPR_CHARS:
        raise MathExprError(f"expression longer than {MAX_EXPR_CHARS} characters")

    s = _LEADING_EQ_RE.sub("", raw).translate(_UNICODE_MATH)
    s = s.replace("π", " pi ").replace("²", "^2").replace("³", "^3")

    tokens: list[tuple[str, str]] = []
    pos = 0
    n = len(s)
    while pos < n:
        m = _TOKEN_RE.match(s, pos)
        if m is None or m.end() == pos:
            raise MathExprError(f"unexpected syntax near {s[pos:pos+12]!r}")
        pos = m.end()
        kind = m.lastgroup
        if kind is None:
            continue
        val = m.group(kind)
        if kind == "BAD":
            raise MathExprError(f"disallowed character {val!r} in math expression")
        if kind == "POW":
            val = "**"
        tokens.append((kind, val))

    if not tokens:
        raise MathExprError("expression cannot be empty")

    # Insert implicit multiplication: 2x -> 2*x, 3x^2 -> 3*x**2, 2(x+1) -> 2*(x+1),
    # (x+1)(x-1) -> (x+1)*(x-1), 3sin(x) -> 3*sin(x), x(x+1) -> x*(x+1).
    out: list[str] = []
    prev_kind: str | None = None
    prev_val: str = ""
    for kind, val in tokens:
        need_mul = False
        if prev_kind == "NUMBER" and kind in ("IDENT", "LPAREN"):
            need_mul = True
        elif prev_kind == "RPAREN" and kind in ("NUMBER", "IDENT", "LPAREN"):
            need_mul = True
        elif prev_kind == "IDENT" and kind == "LPAREN" and prev_val not in SAFE_FUNCTIONS:
            need_mul = True
        elif prev_kind == "IDENT" and kind == "NUMBER":
            need_mul = True
        if need_mul:
            out.append("*")
        out.append(val)
        prev_kind = kind
        prev_val = val
    return "".join(out)


def _validate_ast(node: ast.AST, depth: int = 0, counter: list[int] | None = None) -> None:
    if counter is None:
        counter = [0]
    counter[0] += 1
    if counter[0] > MAX_AST_NODES:
        raise MathExprError("expression is too complex")
    if depth > MAX_AST_DEPTH:
        raise MathExprError("expression nesting is too deep")

    if isinstance(node, ast.Expression):
        _validate_ast(node.body, depth + 1, counter)
        return
    if isinstance(node, ast.Constant):
        if isinstance(node.value, bool) or not isinstance(node.value, (int, float)):
            raise MathExprError("only numeric constants are allowed")
        if not math.isfinite(float(node.value)):
            raise MathExprError("non-finite constant")
        return
    if isinstance(node, ast.Name):
        if not isinstance(node.ctx, ast.Load):
            raise MathExprError("disallowed name context")
        if node.id != "x" and node.id not in SAFE_CONSTANTS:
            raise MathExprError(f"unknown or disallowed identifier {node.id!r}")
        return
    if isinstance(node, ast.UnaryOp):
        if not isinstance(node.op, (ast.UAdd, ast.USub)):
            raise MathExprError("disallowed unary operator")
        _validate_ast(node.operand, depth + 1, counter)
        return
    if isinstance(node, ast.BinOp):
        if not isinstance(node.op, (ast.Add, ast.Sub, ast.Mult, ast.Div, ast.Pow)):
            raise MathExprError("disallowed binary operator")
        _validate_ast(node.left, depth + 1, counter)
        _validate_ast(node.right, depth + 1, counter)
        return
    if isinstance(node, ast.Call):
        if not isinstance(node.func, ast.Name):
            raise MathExprError("attribute or indirect calls are not allowed")
        if node.keywords:
            raise MathExprError("keyword arguments are not allowed")
        spec = SAFE_FUNCTIONS.get(node.func.id)
        if spec is None:
            raise MathExprError(f"disallowed function {node.func.id!r}")
        _, arities = spec
        if len(node.args) not in arities:
            raise MathExprError(f"function {node.func.id!r} expects {arities} argument(s)")
        for arg in node.args:
            _validate_ast(arg, depth + 1, counter)
        return
    raise MathExprError(f"disallowed syntax node {type(node).__name__}")


def _eval_node(node: ast.AST, x_val: float) -> float:
    if isinstance(node, ast.Expression):
        return _eval_node(node.body, x_val)
    if isinstance(node, ast.Constant):
        return float(node.value)
    if isinstance(node, ast.Name):
        if node.id == "x":
            return x_val
        return SAFE_CONSTANTS[node.id]
    if isinstance(node, ast.UnaryOp):
        v = _eval_node(node.operand, x_val)
        return v if isinstance(node.op, ast.UAdd) else -v
    if isinstance(node, ast.BinOp):
        lhs = _eval_node(node.left, x_val)
        rhs = _eval_node(node.right, x_val)
        if isinstance(node.op, ast.Add):
            return lhs + rhs
        if isinstance(node.op, ast.Sub):
            return lhs - rhs
        if isinstance(node.op, ast.Mult):
            return lhs * rhs
        if isinstance(node.op, ast.Div):
            return lhs / rhs
        if isinstance(node.op, ast.Pow):
            if abs(rhs) > MAX_EXPONENT_ABS:
                raise OverflowError("exponent too large")
            # Avoid Python returning complex for negative base ** fractional exponent.
            if lhs < 0.0 and not float(rhs).is_integer():
                raise ValueError("negative base with fractional exponent")
            res = lhs**rhs
            if isinstance(res, complex):
                raise ValueError("complex result")
            return float(res)
    if isinstance(node, ast.Call):
        fn, _ = SAFE_FUNCTIONS[node.func.id]  # type: ignore[union-attr]
        args = [_eval_node(a, x_val) for a in node.args]
        res = fn(*args)
        if isinstance(res, complex):
            raise ValueError("complex result")
        return float(res)
    raise MathExprError(f"unsupported AST node {type(node).__name__}")


def compile_math_expr(expr: str) -> Callable[[float], float | None]:
    """Validate and return a safe evaluator `f(x) -> float | None` (never uses eval())."""
    normalized = preprocess_math_expr(expr)
    try:
        tree = ast.parse(normalized, mode="eval")
    except SyntaxError as exc:
        raise MathExprError(f"invalid math expression syntax: {exc.msg}") from exc
    _validate_ast(tree)

    def evaluate(x_val: float) -> float | None:
        try:
            val = _eval_node(tree, float(x_val))
        except (ZeroDivisionError, ValueError, OverflowError, ArithmeticError):
            return None
        if not math.isfinite(val):
            return None
        return val

    return evaluate


def validate_math_expr(expr: str) -> None:
    """Raise `MathExprError` if `expr` is invalid or unsafe."""
    compile_math_expr(expr)


def eval_math_expr(expr: str, x: float) -> float | None:
    """Convenience single-point safe evaluation."""
    return compile_math_expr(expr)(x)


def _format_tick(val: float) -> str:
    if abs(val) < 1e-9:
        return "0"
    if abs(val - round(val)) < 1e-6 and abs(val) < 1e6:
        return str(int(round(val)))
    if abs(val) >= 1000 or abs(val) < 0.01:
        return f"{val:.2g}"
    return f"{val:.2f}".rstrip("0").rstrip(".")


def _compute_y_bounds(values: list[float]) -> tuple[float, float]:
    """Compute clean `[ymin, ymax]` with robust asymptote clipping and padding."""
    if not values:
        return (-5.0, 5.0)
    ordered = sorted(values)
    n = len(ordered)
    lo_raw, hi_raw = ordered[0], ordered[-1]
    if n >= 8:
        p10 = ordered[max(0, int(n * 0.10))]
        p90 = ordered[min(n - 1, int(n * 0.90))]
        core_span = max(abs(p90 - p10), max(abs(p10), abs(p90)) * 0.25, 1e-6)
        # Clip extreme asymptote spikes (e.g. 1/x or tan(x)) so the main curve stays readable.
        if (hi_raw - lo_raw) > 8.0 * core_span:
            p05 = ordered[max(0, int(n * 0.05))]
            p95 = ordered[min(n - 1, int(n * 0.95))]
            lo_raw = max(lo_raw, p05 - 0.5 * core_span)
            hi_raw = min(hi_raw, p95 + 0.5 * core_span)

    span = hi_raw - lo_raw
    if span < 1e-6:
        pad = max(1.0, abs(lo_raw) * 0.25)
        return (lo_raw - pad, hi_raw + pad)
    pad = span * 0.12
    return (lo_raw - pad, hi_raw + pad)


def _mk_cmd(verb: str, args: dict, *, color: str = "", size: str = "", points: tuple[tuple[int, int], ...] = ()) -> Command:
    cmd = Command(verb, args, "", color=color, size=size, points=points)
    cmd.raw = format_command(cmd)
    return cmd


def _clamp_x(px: int) -> int:
    return max(0, min(WB_WIDTH, int(px)))


def _clamp_y(py: int) -> int:
    return max(0, min(WB_HEIGHT, int(py)))


def build_graph_commands(
    x: int,
    y: int,
    w: int,
    h: int,
    expr: str,
    xmin: float,
    xmax: float,
    *,
    color: str = "cyan",
    label: str = "",
    samples: int = DEFAULT_SAMPLE_POINTS,
) -> list[Command]:
    """Generate exact 1000x600 `wb_line`/`wb_text`/`wb_plot` commands for a math function."""
    if not (math.isfinite(xmin) and math.isfinite(xmax) and xmin < xmax):
        raise MathExprError("xmin must be strictly less than xmax")
    fn = compile_math_expr(expr)
    col = color.lower() if isinstance(color, str) and color.lower() in WB_COLORS else "cyan"

    # Clamp plot box inside the 1000x600 virtual canvas with clean inner margins.
    left = max(12, min(WB_WIDTH - 40, int(x)))
    top = max(12, min(WB_HEIGHT - 40, int(y)))
    right = max(left + 24, min(WB_WIDTH - 12, int(x + w)))
    bottom = max(top + 24, min(WB_HEIGHT - 12, int(y + h)))

    n_samples = max(16, min(WB_MAX_PLOT_POINTS, int(samples)))
    xs = [xmin + (xmax - xmin) * i / (n_samples - 1) for i in range(n_samples)]
    ys = [fn(xv) for xv in xs]
    finite_ys = [yv for yv in ys if yv is not None]
    ymin, ymax = _compute_y_bounds(finite_ys)
    yrange = max(1e-9, ymax - ymin)
    xrange = xmax - xmin

    def to_px(xv: float, yv: float) -> tuple[int, int]:
        px = round(left + ((xv - xmin) / xrange) * (right - left))
        py = round(bottom - ((yv - ymin) / yrange) * (bottom - top))
        return (_clamp_x(px), _clamp_y(py))

    cmds: list[Command] = []

    # Optional title/label above the plot region.
    title = (label or "").strip() or f"y = {expr.strip()}"
    title_y = max(8, top - 24)
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": left, "y": title_y, "text": title[:120], "color": col, "size": "md"},
            color=col,
            size="md",
        )
    )

    # X-axis (at y=0 if visible inside [ymin, ymax], otherwise at bottom of box).
    has_x_zero = ymin <= 0.0 <= ymax
    has_y_zero = xmin <= 0.0 <= xmax
    x_axis_y = to_px(xmin, 0.0)[1] if has_x_zero else bottom
    y_axis_x = to_px(0.0, ymin)[0] if has_y_zero else left

    cmds.append(_mk_cmd("wb_line", {"x1": left, "y1": x_axis_y, "x2": right, "y2": x_axis_y, "color": "white"}, color="white"))
    cmds.append(_mk_cmd("wb_line", {"x1": y_axis_x, "y1": top, "x2": y_axis_x, "y2": bottom, "color": "white"}, color="white"))

    # Axis labels ("x", "y") and min/max tick labels.
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": min(WB_WIDTH - 24, right + 4), "y": max(8, x_axis_y - 10), "text": "x", "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": min(WB_WIDTH - 24, y_axis_x + 6), "y": max(8, top - 4), "text": "y", "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )

    # X min/max tick marks & labels.
    tick_y_label = min(WB_HEIGHT - 18, x_axis_y + 8)
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": left, "y": tick_y_label, "text": _format_tick(xmin), "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": max(left + 20, right - 28), "y": tick_y_label, "text": _format_tick(xmax), "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )

    # Y max/min tick labels.
    tick_x_label = max(4, y_axis_x - 36) if y_axis_x >= 42 else min(WB_WIDTH - 48, y_axis_x + 8)
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": tick_x_label, "y": top, "text": _format_tick(ymax), "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )
    cmds.append(
        _mk_cmd(
            "wb_text",
            {"x": tick_x_label, "y": max(top + 14, bottom - 16), "text": _format_tick(ymin), "color": "white", "size": "sm"},
            color="white",
            size="sm",
        )
    )

    if has_x_zero and has_y_zero:
        cmds.append(
            _mk_cmd(
                "wb_text",
                {"x": min(WB_WIDTH - 24, y_axis_x + 5), "y": min(WB_HEIGHT - 18, x_axis_y + 5), "text": "0", "color": "white", "size": "sm"},
                color="white",
                size="sm",
            )
        )

    # Split curve cleanly across discontinuities / asymptotes (e.g. 1/x, tan(x)).
    segments: list[list[tuple[int, int]]] = []
    cur: list[tuple[int, int]] = []
    prev_y: float | None = None
    jump_limit = yrange * 0.65

    for xv, yv in zip(xs, ys):
        if yv is None or yv < ymin or yv > ymax:
            if len(cur) >= 2:
                segments.append(cur)
            cur = []
            prev_y = None
            continue
        if prev_y is not None and abs(yv - prev_y) > jump_limit:
            if len(cur) >= 2:
                segments.append(cur)
            cur = []
        pt = to_px(xv, yv)
        if not cur or cur[-1] != pt:
            cur.append(pt)
        prev_y = yv

    if len(cur) >= 2:
        segments.append(cur)

    for seg in segments:
        pts = seg[:WB_MAX_PLOT_POINTS]
        if len(pts) < 2:
            continue
        cmds.append(
            _mk_cmd(
                "wb_plot",
                {"points": [[px, py] for px, py in pts], "color": col, "text": ""},
                color=col,
                points=tuple(pts),
            )
        )

    return cmds


def expand_wb_graph(cmd: Command) -> list[Command]:
    """Expand a parsed `wb_graph` `Command` into standard `wb_line`/`wb_text`/`wb_plot` commands."""
    a = cmd.args
    return build_graph_commands(
        int(a["x"]),
        int(a["y"]),
        int(a["w"]),
        int(a["h"]),
        str(a["expr"]),
        float(a["xmin"]),
        float(a["xmax"]),
        color=str(a.get("color") or cmd.color or "cyan"),
        label=str(a.get("text", "")),
    )
