import asyncio
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

import app_search as apps
import voice_control as control
import voice_io


def entry(name, path=None):
    return dict(name=name, target=path or ("C:\\Example\\" + name + ".exe"), kind="exe")


class OpenStrategy(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.alias = Path(tmp.name) / "aliases.json"
        self.launch = MagicMock(return_value={"ok": True})
        self.seer = entry("赛尔号")
        self.items = [self.seer, entry("卸载微信"), entry("卸载赛尔号"), entry("计算器")]
        for p in [
            patch.multiple(apps, _built_at=time.time(), _entries=self.items, _ALIAS_FILE=self.alias, launch=self.launch),
            patch.multiple(control, _pending=None, _recent_apps={}, _recent_texts=[], _rate=[],
                           load_config=lambda: {"wake": {"phrases": ["小元宵"]}},
                           _ask_llm=AsyncMock(return_value={"ok": True, "text": "回答"})),
        ]:
            p.start()
            self.addCleanup(p.stop)

    def say(self, text):
        return asyncio.run(control.handle(text))

    def test_named_and_negative(self):
        for text in ["别打开计算器", "打开计算器算了", "打开计算器有什么用", "打开计算器然后打开微信"]:
            self.say("小元宵" + text)
        self.launch.assert_not_called()
        self.say("小元宵，请帮我打开一下计算器吧")
        self.launch.assert_called_once_with(self.items[-1])

    def test_learn_only_after_success_and_invalidate(self):
        self.assertEqual(self.say("小元宵打开赛亚号")["reason"], "confirm_required")
        self.assertFalse(self.alias.exists())
        self.say("好的。")
        self.launch.assert_called_once_with(self.seer)
        self.assertTrue(apps.search("赛亚号")["learned"])
        control._recent_apps.clear()
        self.say("小元宵打开赛亚号")
        self.assertEqual(self.launch.call_count, 2)
        self.items[0] = entry("赛尔号", "C:\\Other\\new.exe")
        self.assertFalse(apps.search("赛亚号").get("learned"))
        self.items.append(entry("赛亚号"))
        self.assertEqual(apps.search("赛亚号")["entry"], self.items[-1])

    def test_denials_and_questions_consume_turn(self):
        for answer in ["嗯", "不确定", "可以吗？", "确定？", "确定但等一下", "换一个"]:
            self.say("小元宵打开赛亚号")
            self.say(answer)
            self.say("确定")
        self.assertFalse(self.alias.exists())
        self.launch.assert_not_called()

    def test_no_learning_on_failure(self):
        self.launch.return_value = {"ok": False}
        self.say("小元宵打开塞亚号")
        self.say("确定")
        self.launch.assert_called_once()
        self.assertFalse(self.alias.exists())

    def test_tie(self):
        self.items.extend([entry("绘画工具甲"), entry("绘画工具乙")])
        self.say("小元宵打开绘画工具")
        self.say("确定")
        self.launch.assert_not_called()
        self.say("小元宵打开绘画工具")
        self.say("第二个")
        self.launch.assert_called_once_with(self.items[-1])

    def test_conflicting_executables(self):
        self.items.append(entry("赛尔号", "D:\\Other\\a.exe"))
        self.assertEqual(self.say("小元宵打开赛尔号")["reason"], "ambiguous")
        self.say("确定")
        self.launch.assert_not_called()

    def test_learned_alias_never_bypasses_duplicate(self):
        apps.learn("赛亚号", self.seer)
        self.items.append(entry("赛尔号", "C:\\New\\Seer.exe"))
        self.assertEqual(self.say("小元宵打开赛亚号")["reason"], "ambiguous")
        self.launch.assert_not_called()

    def test_silero_rejects_background(self):
        import numpy as np
        with patch.multiple(voice_io, _vad_config=None, _vad_checked=False):
            voice_io._load_vad()
            if voice_io._vad_config is None:
                self.skipTest("Silero unavailable")
            gate = voice_io._SpeechGate(detect=True)
            self.assertIsNotNone(gate.vad)
            noise = np.random.default_rng(123).normal(0, .02, (25, 1600)).astype("float32")
            self.assertFalse(any(gate.active(block) for block in noise))

    def test_maintenance_never_candidate(self):
        self.items.append(entry("微信", "C:\\Example\\unins000.exe"))
        r = apps.search("微信")
        self.assertFalse(r.get("entry") or r.get("candidate_entries"))
        self.say("小元宵打开卸载微信")
        self.launch.assert_not_called()

    def test_wake_fragments(self):
        for wake in ["小元宵", "小云箱", "云箱", "小云霄"]:
            self.assertEqual(voice_io._strip_wake(wake + "打开赛亚号", "小元宵"), "打开赛亚号")
            self.assertIn("不要", voice_io._strip_wake(wake + "不要打开赛亚号", "小元宵"))

    def test_microphone_http_separation(self):
        local = {}
        asyncio.run(control.handle("小元宵打开赛亚号", voice_turn=local))
        self.say("确定")
        self.launch.assert_not_called()
        local["deadline"] = time.monotonic() + 1
        asyncio.run(control.finish_voice_turn(local, "没错。"))
        asyncio.run(control.finish_voice_turn(local, "确定"))
        self.launch.assert_called_once_with(self.seer)
