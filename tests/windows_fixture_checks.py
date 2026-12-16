"""Offline protocol regression checks for freefall_fixture_planner.py."""
import asyncio
import base64
import json
import os
import sys
import unittest
from io import BytesIO
from pathlib import Path
from unittest.mock import AsyncMock

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT), str(ROOT / "src")]
if __name__ == "__main__":
    for key in tuple(os.environ):
        if key.startswith("FREEFALL_") or key.endswith(("_API_KEY", "_PROXY")):
            del os.environ[key]

from PIL import Image
import freefall_fixture_planner as bridge


def data():
    buf = BytesIO()
    Image.new("RGB", (402, 202), "teal").save(buf, "JPEG")
    return dict(
        request="a" * 32, text="click add one", jpeg=base64.b64encode(buf.getvalue()).decode(),
        elements=[
            dict(n=15, role="button", title="Reset count", x=155, y=82, w=115, h=39),
            dict(n=4, role="button", title="Add one", x=18, y=82, w=115, h=39),
        ],
    )


def parse(request):
    return bridge.parse_request((json.dumps(request) + "\n").encode())


def event(session, identity, kind="session.created"):
    return json.dumps(dict(session="s_" + session * 32, id="evt_" + identity * 32, type=kind, ts=0, data={}))


class ProtocolTests(unittest.TestCase):
    def setUp(self):
        self.body = data()
        self.text, self.jpeg, self.table = parse(self.body)
        self.cmd = dict(cmd_id="c_000000000001", mode="dry-run", seq=1, frame_seq=1,
                        line="press #4", element=dict(table=self.table["table"], n=4),
                        target=dict(x=75, y=101, display=0))

    def refuse(self, **changes):
        bridge.check_command(self.cmd, self.table, self.text, 1)
        with self.assertRaises(ValueError):
            bridge.check_command({**self.cmd, **changes}, self.table, self.text, 1)

    def test_wrong_table(self):
        self.refuse(element=dict(table="b" * 32, n=4))

    def test_wrong_frame(self):
        self.refuse(frame_seq=2)

    def test_wrong_verb(self):
        self.refuse(line="click 75 101")

    def test_unexpected_suffix(self):
        self.refuse(line="press #4\npress #15")

    def test_wrong_target(self):
        self.refuse(line="press #15", element=dict(table=self.table["table"], n=15),
                    target=dict(x=212, y=101, display=0))

    def test_wrong_center(self):
        self.refuse(target=dict(x=76, y=101, display=0))

    def test_wrong_mode(self):
        self.refuse(mode="drive")

    def test_boolean_is_not_an_id(self):
        self.refuse(seq=True)

    def test_duplicate_json_keys(self):
        raw = json.dumps(self.body).replace('{"request":', '{"request":"other","request":')
        with self.assertRaises(ValueError):
            bridge.parse_request((raw + "\n").encode())

    def test_controller_field(self):
        with self.assertRaises(ValueError):
            parse(dict(self.body, transcript="CONTROLLER_CANARY"))

    def test_unexpected_button_field(self):
        self.body["elements"][0]["value"] = "CONTROLLER_CANARY"
        with self.assertRaises(ValueError):
            parse(self.body)

    def test_duplicate_element_number(self):
        self.body["elements"][0]["n"] = 4
        with self.assertRaises(ValueError):
            parse(self.body)

    def test_unsupported_task(self):
        with self.assertRaises(ValueError):
            parse(dict(self.body, text="add one and reset count"))

    def test_remote_addresses_rejected_before_network(self):
        with self.assertRaises(PermissionError):
            bridge.loopback_only("socket.connect", (None, ("192.0.2.1", 80)))
        with self.assertRaises(PermissionError):
            bridge.loopback_only("socket.getaddrinfo", ("example.invalid", 80))

    def refuse_second_event(self, raw):
        async def run():
            ws = AsyncMock()
            ws.recv.side_effect = [event("a", "1"), raw]
            receiver = bridge.Receiver(ws)
            await receiver.event()
            with self.assertRaises(ValueError):
                await receiver.event()
        asyncio.run(run())

    def test_duplicate_event(self):
        self.refuse_second_event(event("a", "1", "computer.commands"))

    def test_cross_session(self):
        self.refuse_second_event(event("b", "2", "computer.commands"))

    def test_malformed_json_event(self):
        self.refuse_second_event("{")

    def test_both_real_sessions_use_prompt_element_ids(self):
        replies = []
        for task, command in (("click add one", "4 75 101 press #4"), ("reset the count", "15 212 101 press #15")):
            reply = asyncio.run(bridge.plan(*parse(dict(self.body, text=task))))
            self.assertTrue(reply.endswith(" dry-run " + self.body["request"] + " 1 " + command))
            replies.append(reply.split()[1])
        self.assertNotEqual(*replies)


if __name__ == "__main__":
    sys.addaudithook(bridge.loopback_only)
    unittest.main(verbosity=2)
