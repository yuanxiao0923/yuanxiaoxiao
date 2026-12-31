import asyncio
import json
import threading
import unittest
from unittest.mock import patch

import httpx
import llm
import voice_io as io


class VoiceStream(unittest.TestCase):
    def generate(self, response, callback, limit=120):
        transport = httpx.MockTransport(lambda req: response)
        client = httpx.AsyncClient(transport=transport)
        with patch.object(llm.config, "LLM_PROVIDER", "custom"), \
             patch.object(llm, "_resolve", return_value=("http://local", "test", "")), \
             patch.object(httpx, "AsyncClient", return_value=client):
            return asyncio.run(llm.generate_voice([], limit, callback))

    def test_early_once(self):
        calls = []

        class Events(httpx.AsyncByteStream):
            async def __aiter__(self):
                for delta in [{"reasoning_content":"不能读出来。"}, {"content":"我在"},
                              {"content":"听呢！"}, {"content":"你慢慢说。"}]:
                    if delta.get("content") == "你慢慢说。":
                        assert calls == ["我在听呢！"]
                    yield ("data: " + json.dumps({"choices":[{"delta":delta}]}) + "\n\n").encode()
                yield b"data: [DONE]\n\n"
        result = self.generate(httpx.Response(200, stream=Events()), calls.append)
        self.assertEqual(calls, ["我在听呢！"])
        self.assertEqual(result["text"], "我在听呢！你慢慢说。")

    def test_interrupted(self):
        calls = []
        raw = 'data: {"choices":[{"delta":{"content":"我在这里。"}}]}\n\ndata: {\n'
        with patch.object(llm, "generate") as fallback:
            self.assertEqual(self.generate(httpx.Response(200, text=raw), calls.append)["text"], "我在这里。")
            fallback.assert_not_called()
        self.assertEqual(calls, ["我在这里。"])

    def test_unsupported(self):
        with patch.object(llm, "generate", return_value={"text":"完整回答"}) as fallback:
            self.assertEqual(self.generate(httpx.Response(422), self.fail)["text"], "完整回答")
            fallback.assert_awaited_once()

    def test_json_limit(self):
        data = {"choices":[{"message":{"content":"我在这里。"}}]}
        self.assertEqual(self.generate(httpx.Response(200,json=data), self.fail, 3)["text"], "我在这")

    def test_prefetch_in_order(self):
        import sounddevice as sd
        requested = threading.Event()
        played = []

        async def handle(full, voice_turn, on_first):
            on_first("我在这里。")
            return {"spoken":"我在这里。你说吧！"}

        def response(*args, data, **kwargs):
            if data["text"] == "你说吧！":
                requested.set()
            from contextlib import nullcontext
            return nullcontext(httpx.Response(200,content=b"RIFF"+data["text"].encode()))

        def play(audio, rate):
            if audio == "我在这里。":
                self.assertTrue(requested.wait(2))
            played.append(audio)

        with patch.object(io, "_restart", threading.Event()), patch.object(io, "_set"), \
             patch.object(io.voice_control, "handle", handle), patch.object(httpx, "stream", response), \
             patch.object(io, "_wav_to_float", lambda b:(b[4:].decode(),32000)), \
             patch.object(sd,"play",play), patch.object(sd,"wait"):
            self.assertTrue(io._respond("测试", {})[1])
        self.assertEqual(played, ["我在这里。","你说吧！"])
