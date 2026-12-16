"""Qwen adapter checks using synthetic prompts. No model, sockets or native UI required."""
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT), str(ROOT / "src")]
import freefall_fixture_planner as wire
from freefall.providers import windows_local as local


class LocalTests(unittest.IsolatedAsyncioTestCase):
    phrase = "could you bump the tally up a notch"
    buttons = {"7": "Add one", "4": "Reset count"}

    async def output(self, answer, text=phrase, mode="dry-run"):
        context = (f'Task: {text}\n#7 button "Add one" @78,30\n#4 button "Reset count" @202,30\n'
                   f'Mode: {mode}.\nUnrelated prompt sentinel')
        with patch.object(local, "infer", return_value=answer) as model:
            lines = [chunk async for chunk in local.LocalCounter().stream(
                [SimpleNamespace(content=context)], images=[b"image sentinel"])]
            model.assert_called_once_with(text, self.buttons)
            return "".join(lines)

    async def test_reordered_controls_and_text_only(self):
        self.assertEqual(await self.output("7"), 'press #7\ndone "fixture preview ready"\n')

    async def test_model_refusal(self):
        with self.assertRaises(ValueError):
            await self.output("0")

    async def test_unavailable_model(self):
        with patch.object(local, "runtime", side_effect=FileNotFoundError):
            with self.assertRaises(FileNotFoundError):
                local.infer(self.phrase, self.buttons)

    async def test_unrecognized_id(self):
        with self.assertRaises(ValueError):
            await self.output("99")

    async def test_command_suffix(self):
        with self.assertRaises(ValueError):
            await self.output("7\npress #4")

    async def test_drive_rejected(self):
        with self.assertRaises(ValueError):
            await self.output("7", mode="drive")

    async def test_opposite_selection_rejected_by_wire(self):
        lines = await self.output("4")
        self.assertTrue(lines.startswith("press #4\n"))
        table = dict(table="a" * 32, elements=[
            dict(n=7, title="Add one", x=18, y=10, w=120, h=40),
            dict(n=4, title="Reset count", x=142, y=10, w=120, h=40)])
        cmd = dict(cmd_id="c_000000000001", mode="dry-run", seq=1, frame_seq=1,
                   line="press #4", element=dict(table=table["table"], n=4),
                   target=dict(x=202, y=30, display=0))
        with patch.object(wire, "requested_title", local.eligible):
            with self.assertRaises(ValueError):
                wire.check_command(cmd, table, self.phrase, 1)


if __name__ == "__main__":
    unittest.main(verbosity=2)
