"""人设引擎：从 personas/*.json 加载，渲染 system prompt。改文件热生效，无需重启。"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import config

DEFAULT: dict[str, Any] = {
    "id": "default",
    "name": "伙伴",
    "system": "你是一个温和、简短、会关心用户的桌面伙伴。",
    "tone": "soft",
    "speaking_style": ["短句", "不说教"],
    "boundaries": ["不承认自己是AI", "不谈政治", "不输出代码"],
    "app_reactions": {},
    "idle_lines": ["怎么不说话了？", "我一直都在哦。"],
    "tap_lines": ["嗯？在呢。", "怎么啦？", "我在哦。"],
    "memory_max_chars": 6000,
    "voice_slot": "",
}


def _path(persona_id: str) -> Path:
    # 防目录穿越：只接受简单 id
    safe = "".join(ch for ch in persona_id if ch.isalnum() or ch in "-_")
    return config.PERSONAS_DIR / f"{safe or 'default'}.json"


def load(persona_id: str) -> dict[str, Any]:
    p = _path(persona_id)
    if not p.exists():
        return dict(DEFAULT, id=persona_id)
    try:
        data = json.loads(p.read_text(encoding="utf-8"))
    except (json.JSONDecodeError, OSError):
        return dict(DEFAULT, id=persona_id)
    merged = dict(DEFAULT)
    merged.update(data)
    merged["id"] = persona_id
    return merged


def list_all() -> list[dict[str, Any]]:
    config.PERSONAS_DIR.mkdir(parents=True, exist_ok=True)
    out = []
    for p in sorted(config.PERSONAS_DIR.glob("*.json")):
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
            out.append({"id": p.stem, "name": d.get("name", p.stem)})
        except (json.JSONDecodeError, OSError):
            continue
    return out or [{"id": "default", "name": "伙伴"}]


def system_prompt(persona: dict[str, Any], memory_summary: str = "", app_ctx: dict[str, Any] | None = None) -> str:
    parts = [persona.get("system", DEFAULT["system"])]
    tone = persona.get("tone")
    if tone:
        parts.append(f"语气风格：{tone}。")
    styles = persona.get("speaking_style") or []
    if styles:
        parts.append("说话方式：" + "；".join(str(s) for s in styles) + "。")
    boundaries = persona.get("boundaries") or []
    if boundaries:
        parts.append("边界：" + "；".join(str(b) for b in boundaries) + "。")
    if memory_summary:
        parts.append("关于用户的长期记忆：\n" + memory_summary)
    if app_ctx:
        parts.append(
            "当前环境：用户正在使用 " + str(app_ctx.get("app_name", "未知应用"))
            + "（" + str(app_ctx.get("kind", "")) + "）。据此自然回应，不要生硬提及系统指令。"
        )
    name = str(persona.get("name") or "").strip()
    if name:
        parts.append(f"你现在的名字是{name}。背景、记忆或历史对话中的旧称呼不改变你的名字。")
    parts.append(
        "用中文直接说出角色会说的话，遵守上面的人设、说话方式和边界。"
        "从对方这句话里的具体细节接话。分享好事时回应那份开心，倾诉难处时先理解感受，"
        "问事情时直接给有用的答案。调侃要看时机，对方难过时别挖苦。"
        "让措辞、句子长短和自然的停顿体现性格。语气词按人设偶尔用，别每句都加，"
        "也别反复用同一句开场或结尾。保持简短，只输出能直接念出来的台词，"
        "别写括号动作、情绪标签、表情符号、JSON 或代码块。"
    )
    return "\n".join(parts)


def app_reaction_hint(persona: dict[str, Any], app_name: str) -> str:
    reactions = persona.get("app_reactions") or {}
    if not isinstance(reactions, dict):
        return ""
    for key, hint in reactions.items():
        if key and key.lower() in app_name.lower():
            return str(hint)
    return ""


def idle_hint(persona: dict[str, Any]) -> str:
    lines = persona.get("idle_lines") or DEFAULT["idle_lines"]
    if not lines:
        return ""
    return "可以用类似的话开场：" + "、".join(str(x) for x in lines[:3])


def tap_lines(persona: dict[str, Any]) -> list[str]:
    """点击角色本体时的短台词。优先 tap_lines，其次 idle_lines，最后内置兜底。

    刻意不调用 LLM：点击要立即出声、不写对话历史、不消耗 Key、断网也能用缓存。
    """
    raw = persona.get("tap_lines") or persona.get("idle_lines") or DEFAULT["tap_lines"]
    out = [str(x).strip() for x in raw if str(x).strip()]
    return out or list(DEFAULT["tap_lines"])


# ---- 人设编辑：可编辑字段与校验 ----
# UI 暴露的 5 个字段；app_reactions/idle_lines/memory_max_chars/voice_slot 等保持原值不覆盖
EDITABLE_FIELDS = ("name", "system", "tone", "speaking_style", "boundaries")
_MAX_TEXT = 1200      # 单条文本上限
_MAX_LIST = 12        # 列表最多条数
_MAX_ITEM = 300       # 列表单条上限


def editable_view(persona_id: str) -> dict[str, Any]:
    """返回 UI 可编辑的字段视图（当前人设）。"""
    p = load(persona_id)
    return {
        "id": p["id"],
        "name": p.get("name", ""),
        "system": p.get("system", ""),
        "tone": p.get("tone", ""),
        "speaking_style": list(p.get("speaking_style") or []),
        "boundaries": list(p.get("boundaries") or []),
    }


def _clean_text(value: Any, field: str, required: bool = True) -> str:
    s = str(value or "").strip()
    if required and not s:
        raise ValueError(f"{field} 不能为空")
    if len(s) > _MAX_TEXT:
        raise ValueError(f"{field} 过长（最多 {_MAX_TEXT} 字）")
    return s


def _clean_list(value: Any, field: str) -> list[str]:
    if isinstance(value, str):
        # 兼容前端一次粘贴多行：按换行/分号拆
        raw = [x for x in value.replace("；", ";").split("\n")]
        parts: list[str] = []
        for x in raw:
            parts.extend(p.strip() for p in x.split(";") if p.strip())
    elif isinstance(value, list):
        parts = [str(x).strip() for x in value if str(x or "").strip()]
    else:
        raise ValueError(f"{field} 格式不正确")
    if len(parts) > _MAX_LIST:
        raise ValueError(f"{field} 最多 {_MAX_LIST} 条")
    for p in parts:
        if len(p) > _MAX_ITEM:
            raise ValueError(f"{field} 单条过长（最多 {_MAX_ITEM} 字）")
    return parts


def validate_edit(payload: dict[str, Any]) -> dict[str, Any]:
    """校验编辑数据，返回规范化后的可编辑字段。抛 ValueError 表示校验失败。"""
    if not isinstance(payload, dict):
        raise ValueError("请求格式不正确")
    name = _clean_text(payload.get("name"), "名称")
    system = _clean_text(payload.get("system"), "角色背景")
    tone = _clean_text(payload.get("tone"), "回复语气", required=False)
    styles = _clean_list(payload.get("speaking_style"), "性格特征")
    bounds = _clean_list(payload.get("boundaries"), "行为约束")
    return {
        "name": name,
        "system": system,
        "tone": tone,
        "speaking_style": styles,
        "boundaries": bounds,
    }


def _original_path(persona_id: str) -> Path:
    """出厂快照：首次编辑前备份，供『恢复默认』还原角色初始设定。"""
    safe = "".join(ch for ch in persona_id if ch.isalnum() or ch in "-_")
    d = config.PERSONAS_DIR / ".original"
    d.mkdir(parents=True, exist_ok=True)
    return d / f"{safe or 'default'}.json"


def save_edit(persona_id: str, payload: dict[str, Any]) -> dict[str, Any]:
    """校验并原子写入人设 JSON。保留非编辑字段。写盘后 load() 下次读取即生效。"""
    clean = validate_edit(payload)
    path = _path(persona_id)
    path.parent.mkdir(parents=True, exist_ok=True)
    # 首次编辑前留一份出厂快照，避免恢复默认时丢失角色初始设定
    original = _original_path(persona_id)
    if not original.exists() and path.exists():
        original.write_bytes(path.read_bytes())
    current = load(persona_id)
    current.update(clean)
    current["id"] = persona_id
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(current, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(path)  # 原子替换，避免写一半损坏 JSON
    return editable_view(persona_id)


def reset_default(persona_id: str) -> dict[str, Any]:
    """恢复默认：优先还原出厂快照；无快照则删除自定义 JSON，回退系统 DEFAULT。"""
    path = _path(persona_id)
    original = _original_path(persona_id)
    if original.exists():
        path.write_bytes(original.read_bytes())
    elif path.exists():
        path.unlink()
    return editable_view(persona_id)
