import unittest, threading, queue, tempfile, wave
from pathlib import Path
from unittest.mock import patch, MagicMock
import numpy as np
import voice_io as io

class Captions(unittest.TestCase):
    def setUp(self):
        # Exercise the real WAV reader without copying a personal voice into CI.
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.wav = Path(tmp.name) / "wake_yx1230.wav"
        data = np.random.default_rng(123).integers(-9000, 9000, 32000, dtype="<i2")
        with wave.open(str(self.wav), "wb") as stream:
            stream.setparams((1, 2, 32000, 0, "NONE", "NONE"))
            stream.writeframes(data.tobytes())
        self.enterContext(patch.object(io, "_BASE", tmp.name))

    def test_remove_echo_and_keep_command(self):
        ack = io._load_ack()
        ref = ack[:(len(ack)//2)*2].reshape(-1,2).mean(axis=1)
        command = np.random.default_rng(42).normal(0,.002,32000).astype('float32')
        mic = command.copy()
        mic[2048:2048+len(ref)] += .7*ref
        io._reduce_ack_echo(mic,ack)
        self.assertLess(np.max(abs(mic-command)), .0005)
        clean=command.copy()
        io._reduce_ack_echo(clean,ack)
        np.testing.assert_array_equal(clean,command)

    def test_one_wake_no_app_trigger(self):
        from contextlib import nullcontext
        q=queue.Queue()
        for i in range(20):
            q.put(np.full(io.BLOCK,.1 if i<5 else 0,np.float32))
        asr=MagicMock()
        asr.create_stream.return_value.result.text="小元宵，我在呢。"
        with patch.object(io,"_asr",asr),patch.object(io,"_restart",threading.Event()), \
             patch.object(io,"_voice_turn",nullcontext), patch.object(io,"_play_ack") as play, \
             patch.object(io,"_respond") as reply,patch.object(io,"_set"),patch.object(io,"_vad_config",None):
            io._on_wake("小元宵",q,dict(io.DEFAULT_CONFIG,_ack=io._load_ack()),[])
            play.assert_called_once()
            reply.assert_not_called()

    def test_cached_caption(self):
        import sounddevice as sd
        from contextlib import nullcontext
        import httpx
        wav=self.wav.read_bytes()
        seen=[]
        with patch.object(io,"_set"),patch.object(io,"_restart",threading.Event()), \
             patch.object(httpx,"stream",return_value=nullcontext(httpx.Response(200,content=wav))), \
             patch.object(sd,"play"),patch.object(sd,"wait",lambda:seen.append(io.caption())):
            for _ in range(2):
                self.assertTrue(io._speak("我在呢"))
                self.assertEqual(io.caption()["text"],"")
            self.assertEqual(seen[0]["text"],"我在呢")
            self.assertGreater(seen[1]["seq"],seen[0]["seq"])
            self.assertGreater(seen[0]["ms"],500)

    def test_stream_caption(self):
        import sounddevice as sd
        from contextlib import nullcontext
        import httpx
        wav=self.wav.read_bytes()
        seen=[]
        out=MagicMock()
        out.__enter__.return_value.write.side_effect=lambda data:seen.append(io.caption()['text'])
        response=httpx.Response(200,content=wav,headers={"X-Mate-Stream":"1"})
        with patch.object(io,"_set"),patch.object(io,"_restart",threading.Event()), \
             patch.object(httpx,"stream",return_value=nullcontext(response)), \
             patch.object(sd,"RawOutputStream",return_value=out):
            self.assertTrue(io._speak("流式回答"))
            self.assertEqual(set(seen),{"流式回答"})
            self.assertEqual(io.caption()['text'],"")
