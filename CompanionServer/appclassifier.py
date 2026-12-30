"""新启动 App 分类：进程名 -> 类型 + 符合人设的反应短句。

设计约束：
- 唯一出网口复用 llm.generate，密钥不进本模块。
- 一次调用同时产出 category 与 reaction，避免重复消耗 token。
- 进程名白名单化清洗，防止 prompt 注入；分类结果可信度低时不驱动强反应。
- 缓存 + 冷却：同一进程名只分类一次，重复变化不重复调用。
- 任何异常都降级为本地规则分类，绝不影响桌宠主链路。
"""
from __future__ import annotations

import asyncio
import hashlib
import json
import logging
import re
import time
from typing import Any

import config
import llm
import persona as persona_mod

log = logging.getLogger("companion.classifier")

CATEGORIES: dict[str, str] = {
    "office": "办公",
    "game": "游戏",
    "browser": "浏览器",
    "devtool": "开发工具",
    "chat": "聊天社交",
    "media": "影音娱乐",
    "other": "其他",
    "unknown": "未知",
}

MAX_NAME = 64
COOLDOWN_SECONDS = 300.0
_SAFE = re.compile(r"[^A-Za-z0-9._-]")

# 进程名 -> 类型，本地兜底规则。键为小写子串匹配。
_LOCAL_RULES: list[tuple[tuple[str, ...], str]] = [
    (("code", "vscode", "unity", "rider", "pycharm", "idea", "git", "node",
      "python", "dotnet", "clang", "gcc", "terminal", "powershell", "cmd",
      "blender", "figma", "dev", "studio"), "devtool"),
    (("chrome", "msedge", "firefox", "safari", "opera", "chromium", "browser"), "browser"),
    (("wechat", "qq", "dingtalk", "feishu", "telegram", "discord", "slack",
      "wework", "wxwork", "weixin"), "chat"),
    (("steam", "epic", "game", "lol", "wow", "cs2", "dota", "minecraft",
      "gta", "genshin", "unityplayer", "valheim", "cyberpunk", "balatro",
      "stardew", "hl2", "csgo", "overwatch", "league"), "game"),
    (("excel", "word", "powerpnt", "outlook", "wps", "office", "notion",
      "obsidian", "typora", "libreoffice", "calc", "explorer", "finder"), "office"),
    (("spotify", "netease", "qqmusic", "vlc", "potplayer", "mpv", "bilibili",
      "douyin", "obs", "ffmpeg", "music"), "media"),
]

# 本地规则命中时的预设台词池。固定文本让网关 TTS 缓存可命中，
# 同一进程名用稳定哈希选句，避免每次切换都换文本造成重复合成。
_LOCAL_LINES: dict[str, tuple[str, ...]] = {
    "devtool": ("开工了？我陪着你。", "又在写代码呀，加油。", "忙起来啦，我不打扰你。"),
    "browser": ("又在摸鱼？哼。", "看什么呢，叫我一声呀。", "别看太久，眼睛会累的。"),
    "game": ("哦，你又开始玩游戏啦。", "玩得开心点，我在呢。", "这局加油哦。"),
    "chat": ("有人在找你呀。", "聊什么呢，我也想听。", "记得回我消息哦。"),
    "office": ("工作加油，我陪着你。", "认真起来的样子不错呢。", "别太累，歇一会儿。"),
    "media": ("放松一下也挺好的。", "在听歌呀，真不错。", "这个我也想看。"),
    "other": ("在忙什么呢？", "忙就忙吧，我在呢。", "有什么好玩的，叫我呀。"),
}

# 内存缓存，进程重启即清空；不写盘，避免留存用户应用使用记录。
_cache: dict[str, dict[str, Any]] = {}
_last_call: dict[str, float] = {}


def sanitize(name: str) -> str:
    """只保留进程名安全字符，截断并去掉首尾分隔符。"""
    s = _SAFE.sub("", str(name or ""))[:MAX_NAME]
    return s.strip("._-")


def local_classify(name: str) -> tuple[str, float]:
    low = name.lower()
    for keys, cat in _LOCAL_RULES:
        if any(k in low for k in keys):
            return cat, 0.7
    return "other", 0.3


def _local_line(name: str, category: str) -> str:
    pool = _LOCAL_LINES.get(category) or _LOCAL_LINES["other"]
    idx = int(hashlib.md5(name.encode("utf-8")).hexdigest(), 16) % len(pool)
    return pool[idx]


async def _prewarm_tts(text: str, category: str, slot: str):
    """后台把 LLM 新台词提前合成进网关 WAV 缓存，避免下次切换反而变慢。"""
    try:
        import httpx
        async with httpx.AsyncClient(timeout=60) as c:
            await c.post("http://127.0.0.1:8765/tts",
                         data={"text": text, "speaker": (slot or "lazuli") + "|" + category})
    except Exception:
        pass  # 网关不在线无所谓，桌宠出声走原有链路


async def _refresh_llm_cache(key: str, name: str, persona_id: str):
    """后台补充更自然的 LLM 台词并预热语音。失败静默，绝不阻塞桌宠出声。"""
    try:
        result = await llm.generate(_build_messages(name, persona_id))
        parsed = _parse_llm(result.get("text", ""))
        if not parsed:
            return
        cat, reaction = parsed
        if cat not in CATEGORIES or cat == "unknown":
            return
        _cache[key] = _result(name, cat, reaction, 0.9, "llm", False)
        log.info("classify llm cache refreshed: %s -> %s", name, cat)
        asyncio.create_task(_prewarm_tts(reaction, cat, persona_id or config.DEFAULT_PERSONA))
    except Exception as e:
        log.debug("classify background llm skipped: %s", type(e).__name__)


def _result(name: str, category: str, reaction: str, confidence: float,
            source: str, cached: bool) -> dict[str, Any]:
    category = category if category in CATEGORIES else "unknown"
    return {
        "app_name": name,
        "category": category,
        "label": CATEGORIES[category],
        "reaction": str(reaction or "")[:80],
        "confidence": round(float(confidence), 2),
        "source": source,           # llm / local / fallback
        "cached": bool(cached),
    }


def _build_messages(name: str, persona_id: str) -> list[dict[str, str]]:
    p = persona_mod.load(persona_id or config.DEFAULT_PERSONA)
    style = "；".join(str(x) for x in (p.get("speaking_style") or []))
    system = (
        str(p.get("system") or "你是桌宠。")
        + "\n说话风格：" + (style or "简短自然")
        + "\n你的任务：判断用户刚打开了什么类型的程序，并用上面的语气说一句不超过20字的自然反应。"
        + "\n只输出一个 JSON 对象，不要 markdown、不要解释："
        + '{"category":"office|game|browser|devtool|chat|media|other","reaction":"简短中文句子"}'
        + "\ncategory 只能是枚举中的一个；reaction 不要提到进程名、不要说『检测到』。"
    )
    return [
        {"role": "system", "content": system},
        {"role": "user", "content": "程序进程名：" + name},
    ]


def _parse_llm(text: str) -> tuple[str, str] | None:
    m = re.search(r"\{[^{}]*\}", str(text or ""))
    if not m:
        return None
    try:
        data = json.loads(m.group(0))
    except (ValueError, TypeError):
        return None
    cat = str(data.get("category", "")).strip().lower()
    if cat not in CATEGORIES or cat == "unknown":
        return None
    reaction = str(data.get("reaction", "")).strip()[:80]
    return cat, reaction


async def classify(app_name: str, persona_id: str = "") -> dict[str, Any]:
    """分类一个进程名。永不抛异常给调用方。"""
    name = sanitize(app_name)
    if not name:
        return _result("", "unknown", "", 0.0, "invalid", False)

    key = name.lower()
    if llm.missing_key() or config.LLM_PROVIDER == "mock":
        cat, conf = local_classify(name)
        return _result(name, cat, _local_line(key, cat), conf, "local", False)
    cached = _cache.get(key)
    if cached:
        return {**cached, "cached": True}

    now = time.monotonic()
    cat, conf = local_classify(name)

    # 本地规则明确命中：立即返回固定台词，先让桌宠出声。
    # LLM 放到后台补一份更自然的台词到缓存，下次切换同一 App 时用。
    if cat != "other":
        out = _result(name, cat, _local_line(key, cat), conf, "local", False)
        if now - _last_call.get(key, 0.0) >= COOLDOWN_SECONDS:
            _last_call[key] = now
            asyncio.create_task(_refresh_llm_cache(key, name, persona_id))
        return out

    if now - _last_call.get(key, 0.0) < COOLDOWN_SECONDS:
        return _result(name, cat, _local_line(key, cat), conf, "local", False)

    # 本地规则无法识别（other）：同步走 LLM 判断类型，这才值得等。
    category, reaction, source, confidence = "unknown", "", "fallback", 0.0
    try:
        result = await llm.generate(_build_messages(name, persona_id))
        parsed = _parse_llm(result.get("text", ""))
        if parsed:
            category, reaction = parsed
            source, confidence = "llm", 0.9
        else:
            category, confidence = local_classify(name)
            source = "local"
    except Exception as e:
        log.warning("classify fallback name=%s err=%s", name, type(e).__name__)
        category, confidence = local_classify(name)
        source = "fallback"

    if category == "unknown":
        category, confidence = local_classify(name)

    out = _result(name, category, reaction, confidence, source, False)
    if category != "unknown" and source == "llm":
        _cache[key] = out
    _last_call[key] = now
    return out
