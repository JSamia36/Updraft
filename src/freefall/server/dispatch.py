"""Per-run bridge from the streaming planner to an acknowledging client."""

import asyncio
import uuid
from io import BytesIO

from PIL import Image
from ..act.quartz import DryRunBackend
from ..act.executor import Executor, ExecResult
from ..brain.loop import Brain
from ..brain.math_graph import expand_wb_graph
from ..clock import ActionTiming
from ..commands import (
    BROWSER_CDP_VERBS, CODE_PATCH_VERBS, COORD_VERBS, DAVINCI_VERBS, ELEMENT_REF_VERBS,
    GUIDE_VERBS, MUTATING, OFFICE_VERBS, WB_VERBS,
    Command, describe_command, parse_line, wb_wire_args,
)
from ..safety.gate import SafetyGate


def target(cmd, frame):
    if cmd.verb in ELEMENT_REF_VERBS:
        el = cmd.args["element"]
        return dict(x=el["x"] + el["w"] // 2, y=el["y"] + el["h"] // 2, display=frame.meta.get("display", 0))
    if cmd.verb not in COORD_VERBS:
        return None
    a = cmd.args
    return dict(
        x=a.get("x", a.get("x1")),
        y=a.get("y", a.get("y1")),
        display=frame.meta.get("display", 0),
    )


def stale(cmd, frame, latest, now):
    if cmd.verb in ELEMENT_REF_VERBS:
        return False  # the client re-reads the element itself before acting
    point = target(cmd, frame)
    if not point or latest is frame or now - frame.t <= 1.5:
        return False
    if (frame.width, frame.height, frame.meta.get("display")) != (
        latest.width,
        latest.height,
        latest.meta.get("display"),
    ):
        return True
    if frame.jpeg == latest.jpeg:
        return False
    x, y = point["x"], point["y"]
    u, v = cmd.args.get("x2", x), cmd.args.get("y2", y)
    box = (min(x, u) - 8, min(y, v) - 8, max(x, u) + 9, max(y, v) + 9)

    def pixels(f):
        with Image.open(BytesIO(f.jpeg)) as im:
            return im.crop(box).tobytes()

    return pixels(frame) != pixels(latest)


class WireGate(SafetyGate):
    def __init__(self, session, decider):
        self.s = session
        cfg = session.cfg
        live = session.mode != "dry-run"
        super().__init__(
            decider,
            live=live,
            confirm=self.ask,
            threshold=cfg.risk_threshold,
            timeout_s=cfg.risk_timeout_s,
            # risk_check = "off" only applies to dry runs. In background and
            # drive mode, sends, deletes, purchases, payments and credentials
            # are always risk-checked, whatever the config file says; they ask
            # first unless the user turned confirmations off in the app.
            mode=cfg.risk_check if not live else "mutating",
            confirmations=getattr(session, "confirmations", True),
        )

        self.held = session.held

    async def ask(self, cmd, verdict):
        s = self.s
        key = uuid.uuid4().hex
        summary = describe_command(cmd) + (" (held: " + ", ".join(sorted(self.held)) + ")" if self.held else "")
        if cmd.verb == "code_patch":
            from ..integrations.code_patch import preview_patch

            prev = await asyncio.to_thread(
                preview_patch,
                cmd.args["path"],
                cmd.args["find"],
                cmd.args["replace"],
            )
            if not prev.get("ok"):
                return False
            summary = (
                f"PATCH_DIFF:{prev['file_name']} (+{prev['lines_added']}/-{prev['lines_removed']} lines)\n"
                + str(prev.get("diff") or "")[:3200]
            )
        await s.label("Waiting for you")
        approved = await s.request(
            key,
            "confirm.request",
            60,
            confirm_id=key,
            cmd_id=s.cmd_id,
            summary=summary,
            countdown_s=60,
        )
        await s.label("Working")
        return approved is True

    async def finalize(self, cmd, v):
        v = self.ordered_verdict(cmd, v)
        s = self.s
        await s.emit(
            "computer.safety.finished",
            cmd_id=s.cmd_id,
            outcome="block" if v.action == "deny" else v.action,
            risk=v.risk,
            reason=v.reason,
        )
        return await super().finalize(cmd, v)


class DryRunOnly(ValueError):
    """A scripted (fake:) planner asked to act outside dry-run."""

    MESSAGE = ("The Demo model is scripted and runs in dry-run only. "
               "Switch to Dry-run, or pick a real model for Background or Drive.")

    def __init__(self, message: str = MESSAGE):
        super().__init__(message)


SCRIPTED_VENDORS = {"fake"}


def scripted(spec: str | None) -> bool:
    """True for providers that replay a fixed script instead of looking at the screen."""
    return (spec or "").partition(":")[0].strip().lower() in SCRIPTED_VENDORS


class WireSink(Executor):
    def __init__(self, session, scripted=False):
        super().__init__(DryRunBackend(), session.clock)
        self.s = session
        # Set when a scripted planner drives this sink: its lines never leave dry-run.
        self.scripted = scripted

    async def execute(self, cmd, frame):
        s = self.s
        if self.scripted and not s.scripted_ok(s.mode):
            return ExecResult(cmd, error="dry_run_only")
        if s.mode == "guide" and cmd.verb not in GUIDE_VERBS:
            # The brain refuses these first; this holds even if a caller skips it.
            return ExecResult(cmd, error="guide_mode: Guide never acts")
        if cmd.verb == "say":
            prefetch = getattr(s, "prefetch_say_tts", None)
            if callable(prefetch):
                prefetch(cmd.args["text"])
            await s.emit("say", text=cmd.args["text"])
        if cmd.verb in ("task", "note"):
            await s.publish_tasks()
        if cmd.verb in OFFICE_VERBS:
            if s.mode == "dry-run":
                return ExecResult(cmd, posted_t=s.clock.now())
            from ..integrations import office as office_bridge

            await s.label("Working")
            if cmd.verb == "excel_redesign":
                outcome = await asyncio.to_thread(office_bridge.redesign_excel_sheet, str(cmd.args.get("theme") or "navy"))
            elif cmd.verb == "excel_add_totals":
                outcome = await asyncio.to_thread(office_bridge.excel_add_totals, str(cmd.args.get("label") or "Total"))
            elif cmd.verb == "excel_clean_data":
                outcome = await asyncio.to_thread(office_bridge.excel_clean_data)
            elif cmd.verb == "excel_add_chart":
                outcome = await asyncio.to_thread(
                    office_bridge.excel_add_chart,
                    str(cmd.args.get("chart_type") or "column"),
                    str(cmd.args.get("title") or ""),
                )
            elif cmd.verb == "word_polish":
                outcome = await asyncio.to_thread(office_bridge.polish_word_document, str(cmd.args.get("theme") or "navy"))
            elif cmd.verb == "word_insert_section":
                outcome = await asyncio.to_thread(
                    office_bridge.word_insert_section,
                    str(cmd.args.get("heading") or ""),
                    str(cmd.args.get("body") or ""),
                    str(cmd.args.get("position") or "end"),
                )
            elif cmd.verb == "word_add_toc":
                outcome = await asyncio.to_thread(office_bridge.word_add_toc)
            else:  # ppt_polish
                outcome = await asyncio.to_thread(office_bridge.polish_ppt_deck, str(cmd.args.get("theme") or "navy"))
            if not isinstance(outcome, dict) or outcome.get("ok") is not True:
                err = (outcome or {}).get("error") if isinstance(outcome, dict) else None
                return ExecResult(cmd, error=str(err or f"{cmd.verb} failed"))
            s.acted.append((s.clock.now(), cmd.verb, cmd.raw))
            if outcome.get("summary"):
                s.tasks.note(str(outcome["summary"])[:240], s.current)
                await s.publish_tasks()
            try:
                await s.emit("frame.request")
            except Exception:
                pass
            return ExecResult(cmd, posted_t=s.clock.now())
        if cmd.verb in DAVINCI_VERBS:
            if s.mode == "dry-run":
                return ExecResult(cmd, posted_t=s.clock.now())
            from ..integrations import davinci as dv_bridge

            await s.label("Working")
            if cmd.verb == "davinci_captions":
                outcome = await asyncio.to_thread(
                    dv_bridge.generate_subtitles_srt,
                    cmd.args.get("media_path") or None,
                )
            elif cmd.verb == "davinci_silences":
                outcome = await asyncio.to_thread(
                    dv_bridge.mark_silences_in_resolve,
                    cmd.args.get("media_path") or None,
                )
            elif cmd.verb == "davinci_punch_in":
                outcome = await asyncio.to_thread(
                    dv_bridge.punch_in_clip,
                    float(cmd.args.get("zoom_percent", 15.0)),
                )
            else:  # davinci_marker
                outcome = await asyncio.to_thread(
                    dv_bridge.add_marker,
                    str(cmd.args.get("color") or "Blue"),
                    str(cmd.args.get("name") or "Marker"),
                    str(cmd.args.get("note") or ""),
                )
            if not isinstance(outcome, dict) or outcome.get("ok") is not True:
                err = (outcome or {}).get("error") or (outcome or {}).get("reason") if isinstance(outcome, dict) else None
                return ExecResult(cmd, error=str(err or f"{cmd.verb} failed"))
            s.acted.append((s.clock.now(), cmd.verb, cmd.raw))
            if outcome.get("summary"):
                s.tasks.note(str(outcome["summary"])[:240], s.current)
                await s.publish_tasks()
            return ExecResult(cmd, posted_t=s.clock.now())
        if cmd.verb in BROWSER_CDP_VERBS:
            from ..integrations.browser_cdp import inspect_page_cdp_async

            outcome = await inspect_page_cdp_async(str(cmd.args.get("query") or ""))
            if not isinstance(outcome, dict) or outcome.get("ok") is not True:
                err = (outcome or {}).get("error") if isinstance(outcome, dict) else None
                s.tasks.note(f"CDP inspect unavailable: {str(err or 'not enabled')[:200]}", s.current)
                await s.publish_tasks()
                return ExecResult(cmd, posted_t=s.clock.now())
            if outcome.get("summary"):
                s.tasks.note(str(outcome["summary"])[:480], s.current)
                await s.publish_tasks()
            return ExecResult(cmd, posted_t=s.clock.now())
        if cmd.verb in CODE_PATCH_VERBS:
            if s.mode == "dry-run":
                return ExecResult(cmd, posted_t=s.clock.now())
            from ..integrations.code_patch import apply_patch

            await s.label("Working")
            outcome = await asyncio.to_thread(
                apply_patch,
                cmd.args["path"],
                cmd.args["find"],
                cmd.args["replace"],
            )
            if not isinstance(outcome, dict) or outcome.get("ok") is not True:
                err = (outcome or {}).get("error") if isinstance(outcome, dict) else None
                return ExecResult(cmd, error=str(err or "code_patch failed"))
            s.acted.append((s.clock.now(), cmd.verb, cmd.raw))
            if outcome.get("summary"):
                s.tasks.note(str(outcome["summary"])[:240], s.current)
                await s.publish_tasks()
            try:
                await s.emit("frame.request")
            except Exception:
                pass
            return ExecResult(cmd, posted_t=s.clock.now())
        if s.local:
            res = await super().execute(cmd, frame)
            if cmd.verb == "scroll" and res.error is None:
                s.last_scroll = (s.clock.now(), cmd.args["dx"], cmd.args["dy"])
            return res
        s.validate_mode(s.mode)
        if stale(cmd, frame, s.ring.newest(), s.clock.now()):
            return ExecResult(cmd, error="stale_target")
        if cmd.verb == "inspect":
            await s.emit(
                "ink.draw", shape="rect", params=cmd.args, color="#4285ff", ttl_ms=1200
            )
        if cmd.verb == "wb_graph":
            expanded = expand_wb_graph(cmd)
            if not expanded:
                return ExecResult(cmd, error="wb_graph produced no drawable commands")
            items = []
            last_idx = len(expanded) - 1
            for idx, sub in enumerate(expanded):
                sub_id = s.cmd_id if idx == last_idx else f"{s.cmd_id}_g{idx}"
                items.append(
                    dict(
                        cmd_id=sub_id,
                        line=sub.raw,
                        seq=frame.seq,
                        frame_seq=frame.seq,
                        mode=s.mode,
                        verb=sub.verb,
                        args=wb_wire_args(sub),
                    )
                )
            await s.label("Working")
            reply = await s.request(s.cmd_id, "computer.commands", 30, cmds=items)
            if not reply or reply.get("ok") is not True:
                return ExecResult(
                    cmd, error=(reply or {}).get("error") or "no acknowledgement"
                )
            return ExecResult(cmd, posted_t=s.clock.now())
        item = dict(
            cmd_id=s.cmd_id,
            line=cmd.raw,
            seq=frame.seq,
            frame_seq=frame.seq,
            mode=s.mode,
        )
        if cmd.verb in WB_VERBS:
            item["verb"] = cmd.verb
            item["args"] = wb_wire_args(cmd)
        if point := target(cmd, frame):
            item["target"] = point
        if cmd.verb in ELEMENT_REF_VERBS:
            if cmd.args.get("table") is None:
                return ExecResult(cmd, error="no element table")
            # The client resolves #N in this table and re-reads the element.
            item["element"] = dict(table=cmd.args["table"], n=cmd.args["el"])
        if cmd.verb not in ("switch_display", "say", "note", "task", "done", "inspect"):
            await s.label("Working")
        reply = await s.request(s.cmd_id, "computer.commands", 30, cmds=[item])
        if not reply or reply.get("ok") is not True:
            return ExecResult(
                cmd, error=(reply or {}).get("error") or "no acknowledgement"
            )
        if cmd.verb in MUTATING:
            s.acted.append((s.clock.now(), cmd.verb, cmd.raw))
        if cmd.verb == "scroll":  # "again" / "a little more" repeat it (instant.py)
            s.last_scroll = (s.clock.now(), cmd.args["dx"], cmd.args["dy"])
        return ExecResult(cmd, posted_t=s.clock.now())


class SessionBrain(Brain):
    def frontmost_app(self):
        """The client's last report (client.state); None in Private mode when
        another app is in front, or before the first report."""
        name = self.executor.s.state.get("frontmost_app")
        return name if isinstance(name, str) else None

    def _can_escalate_drive(self) -> bool:
        if not super()._can_escalate_drive():
            return False
        s = self.executor.s
        if not (s.auto_mode and s.consent and "drive" in s.modes):
            return False
        if self.executor.scripted and not s.scripted_ok("drive"):
            return False
        return True

    async def _on_escalate_drive(self, plan: str) -> None:
        s = self.executor.s
        s.mode = "drive"
        self.cfg.dry_run = False
        self.gate.live = True
        self.gate.mode = "mutating"
        self.pointer = s.pointer()
        await s.emit("mode.routed", mode="drive", reason=f"escalated: {plan}")
        await s.publish_tasks()
        # Stay in "Thinking" until WireSink actually dispatches the first Drive command
        # so incidental mouse movement during Turn 2 planning never aborts the task.
        await s.label("Thinking")

    async def _dispatch(self, cmd, timing, frame, assessment=None):
        if cmd.verb in ("point", "escalate_drive") or self.refuses(cmd):
            # Not sent to the client: the pointer lane returns lines, and each
            # one comes back through this method (cmd id, gate, client ack).
            # escalate_drive upgrades Guide -> Drive server-side.
            # Guide mode refuses acting lines before they get a command id.
            return await Brain._dispatch(self, cmd, timing, frame, assessment)
        s = self.executor.s
        if self.interrupted.is_set() or self.killswitch.stopped:
            if assessment:
                assessment.cancel()
            return
        if not s.local:
            self.executor.held.keys = list(s.state.get("held", []))
        s.serial += 1
        s.cmd_id = f"c_{s.serial:012d}"
        await s.emit("computer.safety.started", cmd_id=s.cmd_id)
        await super()._dispatch(cmd, timing, frame, assessment)
        timing.extra["cmd_id"] = s.cmd_id
        await self.report(timing)
        error = timing.extra.get("error")
        if error or timing.extra.get("verdict") == "deny":
            self._done_summary = None
            self.interrupt("command rejected")
            if error == "stale_target":
                if not await s.ring.wait_for(lambda f: f.seq > frame.seq, 5):
                    self.killswitch.trigger("no fresh frame")
            else:
                self.killswitch.trigger("command failed or denied")

    async def report(self, timing):
        c = timing.clocks()
        await self.executor.s.emit(
            "clock.report",
            cmd_id=timing.extra["cmd_id"],
            obs=c["observation"],
            net=c["transport"],
            inf=c["inference"],
            line=c["line"],
            disp=c["dispatch"],
            app=c["app_response"],
            fb=c["feedback"],
        )

    async def report_updates(self):
        """Re-send clocks that gained app response or feedback since."""
        for t in self.timings:
            if t.app_response_t is not None and t.extra.get("reported") != (
                t.app_response_t,
                t.feedback_t,
            ):
                await self.report(t)
                t.extra["reported"] = (t.app_response_t, t.feedback_t)

    async def _turn(self, turn):
        if turn >= 2:
            await self.executor.s.label("Thinking")
        result = await super()._turn(turn)
        await self.report_updates()
        return result

    async def run(self, task):
        result = await super().run(task)
        await self.report_updates()
        return result

    async def raw(self, lines):
        frame = self.ring.newest()
        if not frame or not lines:
            raise ValueError("need a frame and at least one command")
        table = self.elements.for_frame(frame.width, frame.height) if self.elements else None
        commands = [
            parse_line(line, width=frame.width, height=frame.height, elements=table)
            for line in lines
        ]
        if any(
            not isinstance(c, Command) or "\n" in line or "\r" in line
            for c, line in zip(commands, lines)
        ):
            raise ValueError("invalid command batch")
        self.task = "Direct commands"
        for i, cmd in enumerate(commands, 1):
            t = self.clock.now()
            await self._dispatch(
                cmd, ActionTiming(1, i, cmd.raw, frame.t, t, t, t, t), frame
            )
            if self.interrupted.is_set() or self.timings[-1].extra["verdict"] == "deny":
                break
        return self.confirmed
