"""Local two-button demo provider, registered only by the Windows fixture helper."""
from __future__ import annotations

import re

from .fake import FakeProvider

SUMMARY = "fixture preview ready"
PREFIX = r"(?:please )?(?:(?:show me where to|preview) )?(?:(?:click|press|highlight) )?(?:the )?"
REQUESTS = {
    "Add one": re.compile(PREFIX + r"(?:add one(?: button)?|(?:increase|increment) (?:the )?count(?:er)?)"),
    "Reset count": re.compile(PREFIX + r"(?:reset count(?: button)?|reset the count(?:er)?|clear (?:the )?count(?:er)?)"),
}
BUTTON = re.compile(r'#([1-9]\d{0,2}) button "(Add one|Reset count)" @\d+,\d+')


def requested_title(text: str) -> str:
    if isinstance(text, str) and text.isascii() and 0 < len(text) <= 120:
        for title, pattern in REQUESTS.items():
            if pattern.fullmatch(text):
                return title
    raise ValueError("unsupported fixture instruction")


class WindowsFixtureProvider(FakeProvider):
    """Read the planner's task and numbered controls. Never echo arbitrary text."""

    def __init__(self, model: str):
        super().__init__(model, script="", chunk=5)
        self.name = "windows-fixture:counter"

    async def stream(self, messages, *, images=(), tools=(), max_tokens=800):
        if self.calls or len(images) != 1 or tools or messages[-1].role != "user":
            raise ValueError("expected a single dry-run turn")
        lines = messages[-1].content.splitlines()
        if not lines[0].startswith("Task: ") or not any(s.startswith("Mode: dry-run.") for s in lines):
            raise ValueError("missing dry-run task")
        title = requested_title(lines[0][6:])
        buttons = [m.groups() for line in lines if (m := BUTTON.fullmatch(line))]
        if len(buttons) != 2 or {label for _, label in buttons} != set(REQUESTS):
            raise ValueError("missing or ambiguous fixture buttons")
        n, = (number for number, label in buttons if label == title)
        self.scripts = [f'press #{n}\ndone "{SUMMARY}"\n']
        async for chunk in super().stream(messages, images=images, max_tokens=max_tokens):
            yield chunk


def create(model, config):
    if model != "counter" or not config.dry_run:
        raise ValueError("fixture demo is dry-run only")
    return WindowsFixtureProvider(model)
