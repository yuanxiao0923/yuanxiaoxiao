"""长期记忆压缩。

对话超过阈值时，把较早的消息交给 LLM 压成摘要存入 memories 表，
然后裁剪 messages 只留最近 N 条。摘要随人设走，同一人设跨会话共用。
"""
from __future__ import annotations

import logging

import config
import llm
import store

log = logging.getLogger("companion.memory")

SYSTEM = """把下面的对话压缩成一段第三人称中文摘要，供另一个 AI 继续陪同一位用户时参考。
保留：用户提到的事实、偏好、正在做的事、情绪状态、你们之间的约定。
丢弃：寒暄、重复、无信息量的闲聊。不要输出 JSON 或标题，只输出一段连续文字，控制在 800 字内。"""


async def compact(session_id: str, persona_id: str, force: bool = False) -> dict:
    count = store.message_count(session_id)
    if not force and count < config.MEMORY_COMPACT_THRESHOLD:
        return {"compacted": False, "count": count, "threshold": config.MEMORY_COMPACT_THRESHOLD}

    # 取较早的消息做摘要（排除最近要保留的部分），避免把刚说的话压掉
    keep = config.MEMORY_KEEP_RECENT
    history = store.history(session_id, limit=max(count, 1))
    older = history[: max(0, len(history) - keep)]
    if not older:
        return {"compacted": False, "count": count, "reason": "nothing_to_compact"}

    old_summary = store.get_memory(persona_id)
    merge_hint = f"已有摘要（请与新内容合并）：\n{old_summary}\n" if old_summary else ""
    remaining = 12000 - len(merge_hint)
    lines, ids = [], []
    for m in older:
        role = "用户" if m["role"] == "user" else "角色"
        line = f"{role}: {m['content']}\n"
        if len(line) > remaining:
            break
        lines.append(line)
        ids.append(m["id"])
        remaining -= len(line)
    if not ids:
        return {"compacted": False, "count": count, "reason": "message_too_long"}
    source = merge_hint + "".join(lines)

    messages = [
        {"role": "system", "content": SYSTEM},
        {"role": "user", "content": source},
    ]
    try:
        result = await llm.generate(messages)
        summary = result["text"]
    except llm.LLMError as e:
        # 压缩失败不阻断对话：保留原摘要，只记日志（错误已脱敏）
        log.warning("compact skipped: %s", e)
        return {"compacted": False, "count": count, "reason": "llm_error"}

    if result.get("provider") == "mock" or not isinstance(summary, str) or not summary.strip():
        return {"compacted": False, "count": count, "reason": "no_summary"}
    summary = summary.strip()[:config.MEMORY_MAX_CHARS]
    removed = store.commit_compaction(session_id, persona_id, old_summary, summary, ids)
    if not removed:
        return {"compacted": False, "count": count, "reason": "history_changed"}
    log.info("compacted session=%s persona=%s removed=%d summary_chars=%d",
             session_id[:8], persona_id, removed, len(summary))
    return {
        "compacted": True,
        "count_before": count,
        "removed": removed,
        "summary_chars": len(summary),
        "provider": result["provider"],
    }
