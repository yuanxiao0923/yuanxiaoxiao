"""用大模型按人设现场生成一句待机台词。

为什么单独一层：
- 台词池是固定句子，久了会重复；LLM 生成能贴合「当前在用什么 App」的场景。
- 但生成有成本与延迟，所以这里做预算守卫（最短间隔 / 每小时上限），
  并且任何失败都返回空串，由调用方回落到台词池——绝不阻塞或报错。

安全：只把「人设摘要 + App 分组名」发给模型，不发窗口标题、不发送对话历史原文。
"""
from __future__ import annotations

import logging
import os
import time
from typing import Any

import config
import llm
import persona as persona_mod

log = logging.getLogger("companion.idle_llm")

# ---- 预算守卫（进程内；重启清零，不影响正确性只影响花费） ----
MIN_INTERVAL = float(os.getenv("COMPANION_IDLE_LLM_MIN_INTERVAL", "90"))
MAX_PER_HOUR = int(os.getenv("COMPANION_IDLE_LLM_MAX_PER_HOUR", "10"))
MAX_CHARS = 26

_last_at: float = 0.0
_history: list[float] = []
_recent_lines: list[str] = []

_SCENE = {
    "devtool": "用户正在写代码",
    "office": "用户正在处理文档或表格",
    "media": "用户正在看视频或听歌",
    "game": "用户正在打游戏",
    "chat": "用户正在和别人聊天",
    "browser": "用户正在浏览网页",
    "other": "用户正在用电脑",
}

_PROMPT = (
    "{system}\n"
    "现在{scene}，已经有一段时间没理你了。你要主动说一句话。\n"
    "要求：\n"
    "1) 只输出一句话，不超过 {limit} 个字；\n"
    "2) 口语化、符合人设，可以关心或小小吐槽；\n"
    "3) 不要动作描写、不要引号、不要 emoji、不要解释；\n"
    "4) 不要和下面这些已经说过的话重复：{recent}\n"
)


def _guard() -> bool:
    now = time.monotonic()
    if _last_at and now - _last_at < MIN_INTERVAL:
        return False
    cutoff = time.time() - 3600
    while _history and _history[0] < cutoff:
        _history.pop(0)
    return len(_history) < MAX_PER_HOUR


async def generate(persona_id: str, app_state: str = "", event: str = "idle") -> str:
    """成功返回一句台词；失败/超预算返回空串（调用方回落到台词池）。"""
    if (config.LLM_PROVIDER or "mock").lower() == "mock" or llm.missing_key():
        return ""   # mock 模式的输出是 [mock] 前缀，不能直接播
    if not _guard():
        return ""
    try:
        p = persona_mod.load(persona_id or config.DEFAULT_PERSONA)
        recent = "；".join(_recent_lines[-6:]) or "（无）"
        prompt = _PROMPT.format(
            system=persona_mod.system_prompt(p),
            scene=_SCENE.get(app_state, _SCENE["other"]),
            limit=MAX_CHARS,
            recent=recent,
        )
        result = await llm.generate([{"role": "user", "content": prompt}])
        text = (result.get("text") or "").strip().strip('"“”「」')
        text = " ".join(text.split())
        if not text or len(text) > MAX_CHARS * 2:
            return ""
        if text in _recent_lines:
            return ""
        global _last_at
        _last_at = time.monotonic()
        _history.append(time.time())
        _recent_lines.append(text)
        while len(_recent_lines) > 12:
            _recent_lines.pop(0)
        log.info("idle llm line ok provider=%s chars=%d", result.get("provider"), len(text))
        return text
    except Exception as e:  # 任何异常都回落，不影响主链路
        log.warning("idle llm failed: %s", type(e).__name__)
        return ""


def stats() -> dict[str, Any]:
    return {
        "enabled": bool(config.LLM_PROVIDER and config.LLM_PROVIDER != "mock" and not llm.missing_key()),
        "min_interval": MIN_INTERVAL,
        "max_per_hour": MAX_PER_HOUR,
        "used_last_hour": len(_history),
        "last_ago_seconds": round(time.monotonic() - _last_at, 1) if _last_at else -1,
    }
