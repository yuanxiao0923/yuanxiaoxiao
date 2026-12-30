import unittest
from unittest.mock import patch, AsyncMock
import config, voice_control as vc, voice_gateway as gw


class Expression(unittest.IsolatedAsyncioTestCase):
    async def test_voice_uses_current_persona(self):
        call = AsyncMock(return_value={"text":"我在呢。"})
        with patch.object(vc.llm, "generate", call), patch.object(vc.persona, "load") as load:
            for name, tone in [("甲", "温柔"), ("乙", "活泼")]:
                load.return_value = {"name":name, "system":"我是桌面伙伴。", "tone":tone,
                                     "speaking_style":["偶尔吐槽"], "boundaries":["不挖苦人"]}
                await vc._ask_llm("你在吗？", 120)
                load.assert_called_with(config.DEFAULT_PERSONA)
                args = call.call_args.args[0]
                for word in (name, tone, "偶尔吐槽", "不挖苦人"):
                    self.assertIn(word, args[0]["content"])
                self.assertEqual(args[-1]["content"], "你在吗？")

    def test_pacing(self):
        soft = {"tone":"soft","system":"温和但略带傲娇"}
        delivery = lambda text: gw._delivery(text, "", soft)
        self.assertLess(delivery("累了吧？")["speed_factor"], delivery("你回来啦！")["speed_factor"])
        self.assertLess(delivery("恭喜你！")["fragment_interval"], delivery("我在呢。")["fragment_interval"])
        self.assertEqual(delivery("别急，慢慢来！"), delivery("我在呢。"))

    def test_edit_updates_cache(self):
        line = "你今天过得怎么样？"
        profiles = [gw._delivery(line, "", {"tone":t}) for t in ("温柔", "活泼", "沉稳")]
        self.assertEqual(len({gw._cache_key(line, "", p, "ref") for p in profiles}),3)
        self.assertEqual(profiles[0],gw._delivery(line,"",{"tone":"温柔，不要冷淡"}))
