"""Run from CompanionServer: python -m unittest discover -s tests -v
Uses simulated devices and temporary config. Set YX_REAL_MODELS=1 for integration tests.
"""
import asyncio
import json
import os
import sys
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock, patch

import httpx
import numpy as np

import voice_control as vc
import voice_gateway as gw
import voice_io as io


def wait_until(condition, seconds=4):
    end = time.monotonic() + seconds
    while not condition():
        if time.monotonic() >= end:
            raise AssertionError("voice worker timeout")
        time.sleep(.02)


class VoiceTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        for target, attrs in [
            (vc, dict(CONFIG_PATH=str(root / "control.json"), _cache=None, _cache_mtime=-1)),
            (io, dict(CONFIG_PATH=str(root / "io.json"), _kws=None, _asr=None,
                      _loaded_phrases=(), _state=io._state.copy())),
        ]:
            p = patch.multiple(target, **attrs)
            p.start()
            self.addCleanup(p.stop)
        Path(vc.CONFIG_PATH).write_text(json.dumps({"wake": {"phrases": ["小元宵"]}}))
        self.opened = []
        self.active = []
        self.max_active = 0
        self.devices = [{"name": n, "max_input_channels": 1} for n in ("Mic A", "Mic B")]
        self.sd = SimpleNamespace(default=SimpleNamespace(device=[0, 0]),
                                  query_devices=lambda i=None, kind=None: self.devices if i is None else self.devices[i],
                                  InputStream=self.fake_stream)
        p = patch.dict(sys.modules, sounddevice=self.sd)
        p.start()
        self.addCleanup(p.stop)
        if os.getenv("YX_REAL_MODELS") != "1":
            # Keep the actual lifecycle and keyword invalidation logic in the test.
            def fake_spotter(**kwargs):
                spotter = MagicMock()
                spotter.is_ready.return_value = False
                return spotter
            self.enterContext(patch.object(io.sherpa_onnx, "KeywordSpotter", fake_spotter))
            self.enterContext(patch.object(io.sherpa_onnx, "OfflineRecognizer", MagicMock()))
            self.enterContext(patch.object(io.sherpa_onnx, "text2token",
                              lambda words, *_: [["a"] for word in words]))
        self.addCleanup(self.shutdown)

    def shutdown(self):
        io.stop()
        wait_until(lambda: io._thread is None)
        self.assertFalse(self.active)

    def fake_stream(self, device, callback, **kw):
        owner = self

        class Stream:
            def __enter__(self):
                self.device = device
                owner.opened.append(device)
                owner.active.append(device)
                owner.max_active = max(owner.max_active, len(owner.active))
                owner.callback = callback
                return self

            def __exit__(self, *args):
                owner.active.remove(device)
        return Stream()

    def test_wake_boundaries(self):
        for text, expected in [
            ("小元宵。", ""), ("元宵", ""), ("小圆宵", ""), ("小圆打开记事本", "打开记事本"),
            ("小圆今天星期几", "今天星期几"), ("小元宵不要打开浏览器", "不要打开浏览器"),
            ("不要打开浏览器", "不要打开浏览器"), ("元宵，打开记事本", "打开记事本"),
            ("打开记事本", "打开记事本"), ("小元宵，打开记事本。", "打开记事本"),
        ]:
            with self.subTest(text=text):
                self.assertEqual(io._strip_wake(text, "小元宵"), expected)

    def test_change_device_and_rapid_restart(self):
        io.start("")
        wait_until(lambda: io._state["device"] == "Mic A")
        io.start("Mic B")
        wait_until(lambda: io._state["device"] == "Mic B")
        self.assertEqual(self.opened, [0, 1])
        io.start("Mic B")
        time.sleep(.3)
        self.assertEqual(self.opened, [0, 1])
        for _ in range(5):
            io.stop()
            io.start("")
        wait_until(lambda: io._state["device"] == "Mic A")
        self.assertEqual(self.max_active, 1)
        self.assertTrue(io.status()["follow_default"])
        self.sd.default.device[0] = 1
        end = time.monotonic() + 3
        while time.monotonic() < end and io._state["device"] != "Mic B":
            self.callback(np.zeros((1600, 1), np.float32), 1600, None, None)
            time.sleep(.08)
        self.assertEqual(io._state["device"], "Mic B")

    def test_missing_device_does_not_record_default(self):
        io.start("missing microphone")
        wait_until(lambda: not io._running)
        self.assertEqual(io.status()["state"], "error")
        self.assertEqual(self.opened, [])

    def test_speaking_blocks_echo(self):
        with patch.object(io, "_load_models"), patch.object(io, "_kws") as kws:
            kws.is_ready.return_value = False
            io.start("")
            wait_until(lambda: io._state["state"] == "listening")
            audio = np.ones((1600, 1), np.float32)
            io._set("speaking")
            self.callback(audio, 1600, None, None)
            io._set("listening")
            self.callback(audio, 1600, None, None)
            accept = kws.create_stream.return_value.accept_waveform
            wait_until(lambda: accept.called)
            time.sleep(.25)
            self.assertEqual(accept.call_count, 1)
            io.stop()
            wait_until(lambda: io._thread is None)

    def test_keyword_change_during_listening(self):
        with patch.object(vc.app_search, "status", return_value={}):
            io.start("")
            wait_until(lambda: io._state["device"] == "Mic A")
            old, asr = io._kws, io._asr
            io.save_settings({"phrases": "小助手，小星星"})
            wait_until(lambda: len(self.opened) == 2)
            self.assertEqual(io._loaded_phrases, ("小助手", "小星星"))
            self.assertIsNot(io._kws, old)
            self.assertIs(io._asr, asr)
            with self.assertRaises(ValueError):
                io.save_settings({"phrases": ""})
            self.assertEqual(io._phrases(), ("小助手", "小星星"))


class GatewayTest(unittest.IsolatedAsyncioTestCase):
    async def test_recovery_after_fallback(self):
        from io import BytesIO
        import wave
        buf = BytesIO()
        with wave.open(buf, "wb") as wav:
            wav.setparams((1, 2, 32000, 0, "NONE", ""))
            wav.writeframes(b"\x00\x10\x00\xf0" * 8000)
        sample = buf.getvalue()
        with tempfile.TemporaryDirectory() as tmp, patch.multiple(
            gw, _CACHE_DIR=tmp, PACK_DIR="", _CACHE_ENABLED=True, API_KEY="",
            FALLBACK="windows", REF_AUDIO=__file__, _sapi_tts=lambda t: sample,
            _wait_upstream=AsyncMock(side_effect=[False, True]),
        ):
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=gw.app),
                                         base_url="http://test") as client:
                payload = {"text": "你好"}
                r = await client.post("/tts", data=payload)
                self.assertEqual(r.headers["x-tts-cache"], "sapi-fallback")
                self.assertFalse(list(Path(tmp).glob("*.wav")))
                with patch.object(gw.httpx, "AsyncClient") as model:
                    model.return_value.__aenter__.return_value.post.return_value = httpx.Response(
                        200, content=sample)
                    r = await client.post("/tts", data=payload)
                    self.assertEqual(r.content, sample)
                    self.assertEqual(r.headers["x-tts-cache"], "miss")
                    r = await client.post("/tts", data=payload)
                    self.assertEqual(r.headers["x-tts-cache"], "hit")
                    self.assertEqual(r.content, sample)

    async def test_no_implicit_fallback(self):
        with patch.multiple(gw, FALLBACK="off", API_KEY="", PACK_DIR="", REF_AUDIO="",
                            _CACHE_ENABLED=False, _sapi_tts=MagicMock()) as _:
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=gw.app),
                                         base_url="http://test") as client:
                self.assertEqual((await client.post("/tts", data={"text": "你好"})).status_code, 503)
                self.assertEqual((await client.post("/tts", data={"text": " "})).status_code, 400)
                gw._sapi_tts.assert_not_called()


if __name__ == "__main__":
    unittest.main()

