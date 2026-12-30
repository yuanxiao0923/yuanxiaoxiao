"""上下文组装：人设 system + 长期记忆 + 最近 N 轮 + 当前事件 → messages。"""
from __future__ import annotations

from typing import Any

import config
import persona as persona_mod
import store


def build_messages(
    session_id: str,
    persona_id: str,
    user_text: str = "",
    app_ctx: dict[str, Any] | None = None,
    proactive: bool = False,
) -> tuple[list[dict[str, str]], dict[str, Any]]:
    p = persona_mod.load(persona_id)
    memory = store.get_memory(persona_id)
    system = persona_mod.system_prompt(p, memory, app_ctx)

    if app_ctx:
        hint = persona_mod.app_reaction_hint(p, str(app_ctx.get("app_name", "")))
        if hint:
            system += "\n场景提示：" + hint
    if proactive:
        system += "\n这是你主动开口的时刻：用户一段时间没互动。自然地关心一下，不要说『检测到您长时间未操作』这种机械措辞。"
        system += "\n" + persona_mod.idle_hint(p)

    messages: list[dict[str, str]] = [{"role": "system", "content": system}]
    messages.extend(store.recent_messages(session_id, config.LLM_HISTORY_LIMIT))

    if user_text:
        messages.append({"role": "user", "content": user_text})
    elif proactive:
        messages.append(
            {
                "role": "user",
                "content": "（现在主动和用户说句话，只输出你说的话本身）",
            }
        )

    return messages, p
