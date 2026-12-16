"""Tests for Wave 8A Track 1: anti-aliased sinc resampling, Silero VAD + beam=2,
OpenAI STT factory, spoken Voice Macros in Session, and `freefall stt-test` CLI."""
from __future__ import annotations

import asyncio
import json
import math
import sys
import time
import wave
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import pytest

from freefall import cli
from freefall.audio import stt as stt_mod
from freefall.audio.stt import (
    FasterWhisperSTT,
    OpenAITranscription,
    make_stt,
    normalize_transcript,
    resample_audio,
    strip_wake_word,
)
from freefall.config import Config
from freefall.server.session import MAX_VOICE_MACROS, Session, match_voice_macro


# ------------------------------------------------------------------ helpers
def _write_wav(path: Path, samples: np.ndarray, rate: int = 24000, channels: int = 1) -> Path:
    pcm = np.clip(np.round(samples), -32768, 32767).astype(np.int16).tobytes()
    with wave.open(str(path), "wb") as w:
        w.setnchannels(channels)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm)
    return path


def _make_speech_like_pcm(seconds: float = 1.0, rate: int = 24000, amplitude: float = 0.25) -> bytes:
    t = np.arange(int(seconds * rate), dtype=np.float32) / rate
    sig = amplitude * (0.6 * np.sin(2.0 * np.pi * 220.0 * t) + 0.4 * np.sin(2.0 * np.pi * 1200.0 * t))
    return np.clip(np.round(sig * 32767.0), -32768, 32767).astype(np.int16).tobytes()


class _FakeWS:
    def __init__(self):
        self.sent: list[dict] = []

    async def send(self, msg):
        if isinstance(msg, str):
            self.sent.append(json.loads(msg))


# ====================================================================== 1. Anti-aliased sinc resampling
@pytest.mark.parametrize(
    "src_rate, dst_rate, n_samples",
    [
        (24000, 16000, 72000),
        (48000, 16000, 48000),
        (44100, 16000, 44100),
        (22050, 16000, 22050),
        (8000, 16000, 8000),
        (16000, 16000, 16000),
        (24000, 16000, 5),
        (24000, 16000, 1),
    ],
)
def test_resample_audio_shape_dtype_and_finite(src_rate, dst_rate, n_samples):
    rng = np.random.default_rng(42)
    x = rng.uniform(-0.5, 0.5, size=n_samples).astype(np.float32)
    y = resample_audio(x, src_rate, dst_rate)
    expected_len = max(1, int(round(n_samples * dst_rate / src_rate)))
    assert y.dtype == np.float32
    assert y.shape == (expected_len,)
    assert np.all(np.isfinite(y))


def test_resample_audio_empty_input():
    y = resample_audio(np.array([], dtype=np.float32), 24000, 16000)
    assert y.dtype == np.float32
    assert y.size == 0


def test_resample_audio_preserves_consonants_and_suppresses_nyquist_alias():
    sr = 24000
    t = np.arange(sr, dtype=np.float64) / sr
    tone_1k = np.sin(2.0 * math.pi * 1000.0 * t).astype(np.float32)
    tone_6k = np.sin(2.0 * math.pi * 6000.0 * t).astype(np.float32)
    tone_10k = np.sin(2.0 * math.pi * 10000.0 * t).astype(np.float32)

    y_1k = resample_audio(tone_1k, sr, 16000)[150:-150]
    y_6k = resample_audio(tone_6k, sr, 16000)[150:-150]
    y_10k = resample_audio(tone_10k, sr, 16000)[150:-150]

    rms = lambda a: float(np.sqrt(np.mean(a.astype(np.float64) ** 2)))  # noqa: E731
    gain_1k_db = 20.0 * math.log10(rms(y_1k) / rms(tone_1k))
    gain_6k_db = 20.0 * math.log10(rms(y_6k) / rms(tone_6k))
    alias_10k_db = 20.0 * math.log10(max(rms(y_10k), 1e-12) / rms(tone_10k))

    # Passband stays crisp through 6 kHz consonants
    assert -0.5 <= gain_1k_db <= 0.5
    assert -1.0 <= gain_6k_db <= 0.5
    # 10 kHz tone (>8 kHz Nyquist for 16 kHz) is suppressed by >60 dB (np.interp only gets ~-2.7 dB!)
    assert alias_10k_db < -60.0, f"expected <-60 dB alias rejection, got {alias_10k_db:.1f} dB"

    # Also verify non-simple ratio (44.1 kHz -> 16 kHz) suppresses 10 kHz alias cleanly
    t44 = np.arange(44100, dtype=np.float64) / 44100.0
    tone_10k_44 = np.sin(2.0 * math.pi * 10000.0 * t44).astype(np.float32)
    y_10k_44 = resample_audio(tone_10k_44, 44100, 16000)[150:-150]
    alias_44_db = 20.0 * math.log10(max(rms(y_10k_44), 1e-12) / rms(tone_10k_44))
    assert alias_44_db < -50.0, f"44.1k->16k alias rejection too weak: {alias_44_db:.1f} dB"


def test_resample_audio_24k_3s_is_fast():
    x = np.random.default_rng(7).normal(0.0, 0.1, size=72000).astype(np.float32)
    # Warm kernel cache
    _ = resample_audio(x, 24000, 16000)
    t0 = time.perf_counter()
    for _ in range(10):
        y = resample_audio(x, 24000, 16000)
    per_call_ms = (time.perf_counter() - t0) * 1000.0 / 10.0
    assert y.shape == (48000,)
    assert per_call_ms < 15.0, f"24k->16k 3s resample unexpectedly slow: {per_call_ms:.2f} ms"


# ====================================================================== 2. Silero VAD, beam_size=2 & fallback
def test_faster_whisper_uses_beam2_and_silero_vad_with_clean_fallback(monkeypatch):
    calls: list[dict] = []

    class _FakeModelOk:
        def transcribe(self, audio, **kwargs):
            calls.append({"len": int(audio.size), **kwargs})
            return iter([SimpleNamespace(text="  triple delete in the vinci resolved  ")]), SimpleNamespace()

    monkeypatch.setattr(stt_mod, "_load_whisper_model", lambda _name: _FakeModelOk())
    stt = FasterWhisperSTT("base.en")
    pcm = _make_speech_like_pcm(seconds=0.8, rate=24000, amplitude=0.05)  # ~-26 dB quiet speech
    out = asyncio.run(stt.transcribe(pcm, 24000))

    assert out == "ripple delete in DaVinci Resolve"
    assert len(calls) == 1
    c = calls[0]
    assert c["beam_size"] == 2
    assert c["temperature"] == 0.0
    assert c["no_speech_threshold"] == 0.55
    assert c["condition_on_previous_text"] is False
    assert c["vad_filter"] is True
    assert c["vad_parameters"] == {"min_silence_duration_ms": 350, "speech_pad_ms": 180}
    assert c["initial_prompt"] == stt_mod.DEFAULT_INITIAL_PROMPT

    # Now simulate Silero VAD / onnxruntime failure -> must fall back cleanly to vad_filter=False
    fallback_calls: list[dict] = []

    class _FakeModelVadFails:
        def transcribe(self, audio, **kwargs):
            fallback_calls.append(dict(kwargs))
            if kwargs.get("vad_filter"):
                raise RuntimeError("onnxruntime Silero VAD unavailable")
            return iter([SimpleNamespace(text="create a new excell spread sheet")]), SimpleNamespace()

    monkeypatch.setattr(stt_mod, "_load_whisper_model", lambda _name: _FakeModelVadFails())
    out2 = asyncio.run(stt.transcribe(pcm, 24000))
    assert out2 == "create a new Excel spreadsheet"
    assert len(fallback_calls) == 2
    assert fallback_calls[0]["vad_filter"] is True
    assert fallback_calls[1]["vad_filter"] is False
    assert fallback_calls[1]["beam_size"] == 2


def test_faster_whisper_rejects_pure_silence_and_distil_omits_default_prompt(monkeypatch):
    def fail_load(_name):
        raise AssertionError("pure silence should be rejected before loading Whisper")

    monkeypatch.setattr(stt_mod, "_load_whisper_model", fail_load)
    stt = FasterWhisperSTT("base.en")
    silent_pcm = np.zeros(24000, dtype=np.int16).tobytes()
    assert asyncio.run(stt.transcribe(silent_pcm, 24000)) == ""

    # Distil-Whisper omits the long default initial_prompt to avoid repetition loops
    distil = FasterWhisperSTT("distil-small.en")
    assert distil._get_initial_prompt() is None
    distil_custom = FasterWhisperSTT("distil-small.en", initial_prompt="custom")
    assert distil_custom._get_initial_prompt() == "custom"


def test_silero_vad_live_click_rejection():
    pytest.importorskip("faster_whisper")
    pytest.importorskip("onnxruntime")
    from faster_whisper.vad import VadOptions, get_speech_timestamps

    # 1.5s of silence with a single sharp 4 ms keyboard click at 0.75s
    audio = np.zeros(24000, dtype=np.float32)
    audio[12000:12064] = 0.6
    ts = get_speech_timestamps(
        audio,
        VadOptions(min_silence_duration_ms=350, speech_pad_ms=180),
    )
    assert ts == []


# ====================================================================== 3. normalize_transcript & OpenAI STT
@pytest.mark.parametrize(
    "raw, expected",
    [
        ("triple delete the intro in the vinci resolved", "ripple delete the intro in DaVinci Resolve"),
        ("add across dissolve at the play head", "add a cross dissolve at the playhead"),
        ("create a new excell spread sheet with a v lookup", "create a new Excel spreadsheet with a VLOOKUP"),
        ("open vs code and run power shell in note pad", "open VS Code and run PowerShell in Notepad"),
        ("ask chat gpt and anti gravity about type script", "ask ChatGPT and Antigravity about TypeScript"),
        ("  hey free-fall, open pivot-tables  ", "hey Freefall, open pivot tables"),
        ("", ""),
    ],
)
def test_normalize_transcript(raw, expected):
    assert normalize_transcript(raw) == expected


def test_strip_wake_word_variants():
    assert strip_wake_word("Hey Freefall, split clip") == (True, "split clip")
    assert strip_wake_word("OK free-fall: create a budget") == (True, "create a budget")
    assert strip_wake_word("just normal speech") == (False, "just normal speech")


def test_openai_stt_factory_key_present_and_missing(monkeypatch):
    monkeypatch.delenv("OPENAI_API_KEY", raising=False)
    stt_missing = make_stt("openai:gpt-4o-mini-transcribe", Config())
    assert isinstance(stt_missing, OpenAITranscription)
    assert stt_missing.name == "openai:gpt-4o-mini-transcribe"
    with pytest.raises(RuntimeError, match=r"no API key for STT openai:gpt-4o-mini-transcribe.*OPENAI_API_KEY"):
        asyncio.run(stt_missing.transcribe(_make_speech_like_pcm(0.2), 24000))

    # Configured key posts cleanly to /audio/transcriptions
    captured: dict = {}

    class _FakeClient:
        async def post(self, url, *, headers, data, files, timeout):
            captured["url"] = url
            captured["headers"] = headers
            captured["data"] = data
            captured["filename"] = files["file"][0]
            return SimpleNamespace(status_code=200, json=lambda: {"text": "  hello from openai  "})

    monkeypatch.setenv("OPENAI_API_KEY", "sk-test-123")
    monkeypatch.setattr(stt_mod, "client", lambda _base: _FakeClient())
    stt_ok = make_stt("openai:gpt-4o-mini-transcribe", Config())
    text = asyncio.run(stt_ok.transcribe(_make_speech_like_pcm(0.2), 24000))
    assert text == "hello from openai"
    assert captured["url"].endswith("/audio/transcriptions")
    assert captured["headers"] == {"authorization": "Bearer sk-test-123"}
    assert captured["data"] == {"model": "gpt-4o-mini-transcribe", "response_format": "json"}
    assert captured["filename"] == "audio.wav"


# ====================================================================== 4. Spoken Voice Macros in Session
def test_match_voice_macro_rules_and_app_filter():
    macros = [
        {"trigger": "export", "prompt": "generic export", "mode": "drive", "app_filter": ""},
        {"trigger": "export", "prompt": "Render YouTube 1080p in Resolve", "mode": "drive", "app_filter": "DaVinci Resolve"},
        {"trigger": "morning standup", "prompt": "Open Slack and summarize unread threads", "mode": "guide", "app_filter": ""},
        {"trigger": "excel budget", "prompt": "Create a monthly budget workbook", "mode": "auto", "app_filter": "EXCEL.EXE"},
    ]

    # Case & punctuation-insensitive exact match
    m = match_voice_macro("Morning Standup!", macros, frontmost_app="Google Chrome")
    assert m is not None and m["prompt"] == "Open Slack and summarize unread threads"

    # Word-boundary prefix match works, partial-word match does NOT
    m_prefix = match_voice_macro("morning standup please", macros, frontmost_app="Google Chrome")
    assert m_prefix is not None and m_prefix["trigger"] == "morning standup"
    assert match_voice_macro("exporting video", macros, frontmost_app="Google Chrome") is None

    # App-filtered macro wins when app matches (including Resolve.exe <-> DaVinci Resolve)
    m_resolve = match_voice_macro("Export!", macros, frontmost_app="Resolve.exe")
    assert m_resolve is not None and m_resolve["prompt"] == "Render YouTube 1080p in Resolve"

    # Generic fallback when in another app
    m_chrome = match_voice_macro("Export!", macros, frontmost_app="Google Chrome")
    assert m_chrome is not None and m_chrome["prompt"] == "generic export"

    # App-filtered-only macro requires matching frontmost app
    assert match_voice_macro("excel budget", macros, frontmost_app="Google Chrome") is None
    m_excel = match_voice_macro("Excel Budget.", macros, frontmost_app="Microsoft Excel")
    assert m_excel is not None and m_excel["prompt"] == "Create a monthly budget workbook"


def test_session_client_state_macros_validation_and_listen_expansion():
    async def run():
        ws = _FakeWS()
        s = Session(Config(provider="fake:demo", decider="local"), ws=ws)
        await s.create(
            {
                "mode": "guide",
                "modes": ["dry-run", "background", "drive", "guide"],
                "drive_consent": True,
                "auto_mode": True,
                "wake_word": "freefall",
            }
        )

        # Reject invalid macros payload cleanly
        with pytest.raises(ValueError, match="invalid macros"):
            await s.receive(json.dumps({"type": "client.state", "data": {"macros": "bad"}}))
        with pytest.raises(ValueError, match="invalid macro entry"):
            await s.receive(json.dumps({"type": "client.state", "data": {"macros": ["not-a-dict"]}}))

        # Cap to MAX_VOICE_MACROS (50) safely and exclude macros from LLM state_hint
        many = [{"trigger": f"cmd {i}", "prompt": f"do {i}", "mode": "drive", "app_filter": ""} for i in range(60)]
        await s.receive(json.dumps({"type": "client.state", "data": {"macros": many}}))
        assert len(s.state["macros"]) == MAX_VOICE_MACROS
        b = s.brain()
        assert not any("cmd 0" in h for h in b.hints)

        # Install real macros + frontmost app
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {
                        "frontmost_app": "Resolve.exe",
                        "macros": [
                            {
                                "trigger": "youtube export",
                                "prompt": "Open Deliver page and queue YouTube 1080p render",
                                "mode": "drive",
                                "app_filter": "DaVinci Resolve",
                            },
                            {
                                "trigger": "explain screen",
                                "prompt": "Walk me through the current screen step by step",
                                "mode": "auto",
                                "app_filter": "",
                            },
                        ],
                    },
                }
            )
        )

        started: list[tuple[str, str | None]] = []

        async def fake_start(text, mode=None, **_kw):
            started.append((text, mode))
            return {}

        s.start = fake_start

        class _StaticSTT:
            def __init__(self, reply: str):
                self._reply = reply

            async def transcribe(self, _pcm, _rate):
                return self._reply

        # 1) Wake-word-prefixed macro expands cleanly (even with wake_word_only=False)
        ws.sent.clear()
        s._stt = _StaticSTT("Hey Freefall, YouTube export!")
        s._stt_spec = s.cfg.stt
        await s.listen(b"\x00\x00" * 100)
        assert started[-1] == ("Open Deliver page and queue YouTube 1080p render", "drive")
        types = [e["type"] for e in ws.sent]
        assert "live.transcript" in types
        assert "macro.matched" in types
        matched_ev = next(e for e in ws.sent if e["type"] == "macro.matched")
        assert matched_ev["data"] == {
            "trigger": "youtube export",
            "prompt": "Open Deliver page and queue YouTube 1080p render",
            "mode": "drive",
        }
        transcript_ev = next(e for e in ws.sent if e["type"] == "live.transcript")
        assert transcript_ev["data"]["text"] == "Hey Freefall, YouTube export!"

        # 2) Macro with mode="auto" passes mode=None so auto_mode / session mode decides
        ws.sent.clear()
        s._stt = _StaticSTT("explain screen please")
        await s.listen(b"\x00\x00" * 100)
        assert started[-1] == ("Walk me through the current screen step by step", None)

        # 3) Switching frontmost_app away from Resolve prevents Resolve-only macro from firing
        ws.sent.clear()
        await s.receive(json.dumps({"type": "client.state", "data": {"frontmost_app": "Google Chrome"}}))
        s._stt = _StaticSTT("YouTube export")
        await s.listen(b"\x00\x00" * 100)
        assert started[-1] == ("YouTube export", None)
        assert not any(e["type"] == "macro.matched" for e in ws.sent)

        # 4) Macro with mode="drive" respects drive_consent=False (falls back to mode=None)
        ws.sent.clear()
        await s.receive(
            json.dumps(
                {
                    "type": "client.state",
                    "data": {"frontmost_app": "Resolve.exe", "drive_consent": False},
                }
            )
        )
        s._stt = _StaticSTT("youtube export")
        await s.listen(b"\x00\x00" * 100)
        assert started[-1] == ("Open Deliver page and queue YouTube 1080p render", None)

    asyncio.run(run())


# ====================================================================== 5. `freefall stt-test` CLI & serve_notes
def test_cli_stt_test_json_output_and_errors(tmp_path, capsys, monkeypatch):
    # Mono 24kHz WAV with fake STT -> single JSON line with ok=True
    wav_mono = _write_wav(tmp_path / "mono.wav", np.zeros(24000, dtype=np.float32), rate=24000, channels=1)
    rc = cli.main(["stt-test", "--wav", str(wav_mono), "--stt", "fake:hello from mic test"])
    assert rc == 0
    lines = [ln for ln in capsys.readouterr().out.splitlines() if ln.strip()]
    assert len(lines) == 1
    payload = json.loads(lines[0])
    assert payload["ok"] is True
    assert payload["model"] == "fake"
    assert "hello" in payload["text"]
    assert isinstance(payload["ms"], int) and payload["ms"] >= 0

    # Stereo WAV downmixes cleanly to mono
    stereo = np.zeros(48000, dtype=np.float32)  # 24000 stereo frames
    wav_stereo = _write_wav(tmp_path / "stereo.wav", stereo, rate=24000, channels=2)
    rc_st = cli.main(["stt-test", "--wav", str(wav_stereo), "--stt", "fake:stereo ok"])
    assert rc_st == 0
    payload_st = json.loads(capsys.readouterr().out.strip())
    assert payload_st["ok"] is True and "stereo" in payload_st["text"]

    # Missing WAV file -> exit 1 + JSON error
    rc_missing = cli.main(["stt-test", "--wav", str(tmp_path / "nope.wav"), "--stt", "fake:x"])
    assert rc_missing == 1
    err_payload = json.loads(capsys.readouterr().out.strip())
    assert err_payload["ok"] is False
    assert "not found" in err_payload["error"].lower()

    # Missing API key -> exit 1 + clear JSON error
    monkeypatch.delenv("OPENAI_API_KEY", raising=False)
    rc_key = cli.main(["stt-test", "--wav", str(wav_mono), "--stt", "openai:gpt-4o-mini-transcribe"])
    assert rc_key == 1
    key_payload = json.loads(capsys.readouterr().out.strip())
    assert key_payload["ok"] is False
    assert "OPENAI_API_KEY" in key_payload["error"]


def test_serve_notes_windows_keyless_stt_defaults_to_whisper_base(monkeypatch):
    if sys.platform != "win32":
        pytest.skip("Windows-specific keyless STT default")
    pytest.importorskip("faster_whisper")
    monkeypatch.delenv("OPENAI_API_KEY", raising=False)
    cfg = Config(provider="fake:demo", decider="local", stt="openai:gpt-4o-mini-transcribe")
    notes = cli.serve_notes(cfg)
    assert cfg.stt == "whisper:base.en"
    assert any("whisper:base.en" in n for n in notes)


def test_default_initial_prompt_does_not_suppress_leading_wake_phrase():
    prompt = stt_mod.DEFAULT_INITIAL_PROMPT
    assert "Freefall" in prompt
    assert not prompt.rstrip(" .!?,:;").lower().endswith("hey freefall")


def test_whisper_last_ms_excludes_cold_model_load_and_stt_test_warms_up(tmp_path, capsys, monkeypatch):
    class _FastModel:
        def transcribe(self, _audio, **_kwargs):
            return iter([SimpleNamespace(text="Hey Freefall, create a budget")]), SimpleNamespace()

    def slow_load(_name):
        time.sleep(0.15)
        return _FastModel()

    monkeypatch.setattr(stt_mod, "_load_whisper_model", slow_load)
    stt = FasterWhisperSTT("base.en")
    out = asyncio.run(stt.transcribe(_make_speech_like_pcm(0.5), 24000))
    assert out == "Hey Freefall, create a budget"
    # Cold 150ms model load must NOT inflate last_ms
    assert stt.last_ms < 100.0, f"last_ms unexpectedly included cold load: {stt.last_ms:.1f} ms"

    # Also verify `freefall stt-test` calls warmup() before timing transcribe()
    events: list[str] = []

    class _WarmupSTT:
        name = "whisper:base.en"
        last_ms = 0.0

        def warmup(self):
            events.append("warmup")
            time.sleep(0.05)

        async def transcribe(self, _pcm, _rate):
            events.append("transcribe")
            self.last_ms = 12.0
            return "Hey Freefall, create a new Excel budget spreadsheet."

    monkeypatch.setattr(stt_mod, "make_stt", lambda _spec, _cfg: _WarmupSTT())
    wav = _write_wav(tmp_path / "warm.wav", np.zeros(24000, dtype=np.float32), rate=24000, channels=1)
    rc = cli.main(["stt-test", "--wav", str(wav), "--stt", "whisper:base.en"])
    assert rc == 0
    assert events == ["warmup", "transcribe"]
    payload = json.loads(capsys.readouterr().out.strip())
    assert payload == {
        "ok": True,
        "text": "Hey Freefall, create a new Excel budget spreadsheet.",
        "ms": 12,
        "model": "whisper:base.en",
    }
