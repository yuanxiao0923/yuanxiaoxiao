import unittest, asyncio, queue, time
from unittest.mock import patch, MagicMock
from types import SimpleNamespace
import numpy as np
import voice_control as vc
import voice_io as io

class Confirm(unittest.TestCase):
    def setUp(self):
        self.entry = {"name":"赛尔号","target":"simulation"}
        self.search = MagicMock(return_value={"ok":False,"candidate_entries":[self.entry]})
        self.launch = MagicMock(return_value={"ok":True})
        for m in (patch.multiple(vc,_pending=None,_recent_texts=[],_recent_apps={},_rate=[],
                                 load_config=lambda:{"wake":{"phrases":["小元宵"]}}),
                  patch.multiple(vc.app_search,search=self.search,launch=self.launch),
                  patch.multiple(io,_state=dict(io._state),_asr=MagicMock())):
            m.start()
            self.addCleanup(m.stop)
        from contextlib import nullcontext
        self.enterContext(patch.object(io, "_voice_turn", nullcontext))
        io._restart.clear()

    def run_turn(self, answer, playback=True):
        blocks=queue.Queue()
        def feed(n):
            for _ in range(n): blocks.put(np.full(io.BLOCK,.1,np.float32))
            for _ in range(10): blocks.put(np.zeros(io.BLOCK,np.float32))
        feed(4)
        def speak(prompt):
            if prompt.startswith("要打开"):
                self.assertIn("赛尔号",prompt)
                self.launch.assert_not_called()
                feed(3)
            return playback
        real=io._set
        def setstate(state,**kw):
            real(state,**kw)
            if state=="capturing" and "last_wake" not in kw:
                self.assertTrue(blocks.empty())
                feed(2)
        def stream(text):
            obj=MagicMock()
            obj.result=SimpleNamespace(text=text)
            return obj
        io._asr.create_stream.side_effect=[stream("打开，赛亚号。"),stream(answer)]
        with patch.object(io,"_set",setstate),patch.object(io,"_speak",speak):
            io._on_wake("小元宵",blocks,io.DEFAULT_CONFIG,[])
        self.assertIsNone(vc._pending)

    def test_confirm(self):
        self.run_turn("确定。")
        self.launch.assert_called_once_with(self.entry)
        asyncio.run(vc.handle("确定"))
        self.launch.assert_called_once_with(self.entry)

    def test_wake_misheard(self):
        self.assertEqual(io._strip_wake("九元宵，打开赛尔号","小元宵"),"打开赛尔号")
        self.assertNotEqual(io._strip_wake("九元宵不要打开赛尔号","小元宵"),"打开赛尔号")

    def test_noisy_room(self):
        gate=io._SpeechGate()
        levels=[.02]*6+[.075]*3+[.021]*6
        flags=[gate.active(np.full(io.BLOCK,x,np.float32)) for x in levels]
        self.assertTrue(all(flags[6:9]))
        self.assertFalse(any(flags[-5:]))

    def test_no_silence_at_deadline(self):
        blocks=queue.Queue()
        real=io._set
        def capture(state,**kw):
            real(state,**kw)
            if state=="capturing":
                for _ in range(7):blocks.put(np.full(io.BLOCK,.05,np.float32))
        turn={"entry":self.entry,"query":"赛亚号","command":"打开赛亚号"}
        io._asr.create_stream.return_value.result.text="确定。"
        with patch.object(io,"_set",capture),patch.object(io,"_speak"),patch.object(vc,"_CONFIRM_TTL",.1):
            io._confirm_app(turn,blocks)
        self.launch.assert_called_once_with(self.entry)
        self.assertFalse(turn)

    def test_silence_feedback(self):
        turn={"entry":self.entry,"query":"赛亚号","command":"打开赛亚号"}
        with patch.object(io,"_speak") as say,patch.object(vc,"_CONFIRM_TTL",.1):
            io._confirm_app(turn,queue.Queue())
        self.launch.assert_not_called()
        say.assert_called_once_with("没听清，先不打开了。")
        self.assertFalse(turn)
    def test_other_branch(self):
        self.search.return_value={"ok":True,"entry":self.entry,"score":48}
        self.run_turn("小元宵，确认")
        self.launch.assert_called_once_with(self.entry)
    def test_cancel_retry(self):
        for answer in ["取消","不确定","打开别的","嗯",""]:
            self.run_turn(answer)
            self.launch.assert_not_called()
        self.run_turn("确定")
        self.launch.assert_called_once_with(self.entry)
    def test_expired(self):
        turn={"entry":self.entry,"deadline":time.monotonic()-1}
        self.assertEqual(asyncio.run(vc.finish_voice_turn(turn,"确定"))["reason"],"expired")
        self.launch.assert_not_called()
    def test_no_prompt(self):
        self.run_turn("确定",False)
        self.launch.assert_not_called()
    def test_http(self):
        asyncio.run(vc.handle("小元宵打开赛亚号"))
        asyncio.run(vc.handle("确定"))
        self.launch.assert_called_once_with(self.entry)
