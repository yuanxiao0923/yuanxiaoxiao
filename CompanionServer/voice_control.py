"""语音控制：唤醒词 + 自然语言指令。

两类指令：
    1) 打开应用：<唤醒词> + 打开 + 应用名
       —— 应用名交给 app_search 用 Windows 自带的应用索引（开始菜单/App Paths）匹配并启动，
          不需要用户填写安装路径。
    2) 查询信息：<唤醒词> + 任意问题
       —— 直接走用户已经接好的大模型（CompanionServer/llm.py），不需要位置或额外接口配置。

安全边界：
- 只启动系统应用索引里存在的条目；不接受用户文本拼路径、不传命令行参数。
- 查询只把用户那句话（+ 当前时间）发给模型，不发音频/历史/设备信息。
"""
from __future__ import annotations

import difflib
import re
import json
import logging
import os
import time
from datetime import datetime
from typing import Any

import app_search
import config
import llm
import persona

log = logging.getLogger("companion.voice_control")

_BASE_DIR = os.environ.get("COMPANION_BASE_DIR") or os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.environ.get("COMPANION_VOICE_CONTROL_CONFIG") or os.path.join(_BASE_DIR, "voice_control.json")

DEFAULT_CONFIG: dict[str, Any] = {
    "version": 2,
    "wake": {"phrases": []},
    "query": {"llm_max_chars": 240},
}

_PUNCT = " \t\r\n，。！？、,.!?;；:：\"'“”‘’（）()【】[]《》<>~～-"
_OPEN_VERBS = ("帮我打开", "帮我开", "打开", "启动", "开启", "开一下")

_cache: dict[str, Any] | None = None
_cache_mtime: float = -1.0

_LAST: dict[str, Any] = {"at": 0.0, "intent": "", "ok": False, "reason": "", "text": ""}

# 查询按文本去重，应用按实际启动的程序去重。
_recent_texts: list[tuple[str, float]] = []
_DUPLICATE_WINDOW = 30.0
_recent_apps: dict[str, float] = {}
_APP_COOLDOWN = 30.0
# 熔断：任何形式的循环（回声、误识别）最多每分钟执行 6 条
_rate: list[float] = []
_RATE_LIMIT = 6

# 低置信度匹配时先确认，避免"没说过的程序被打开"
_pending: dict[str, Any] | None = None
_CONFIRM_TTL = 8.0
_CONFIRM_YES = {"确认", "确定", "确认打开", "确定打开", "我确定", "我确认", "是的", "对", "对的", "没错",
                "好", "好的", "打开", "打开吧", "可以", "可以打开", "是", "没问题", "同意", "是的打开吧"}
_CONFIRM_NO = {"取消", "不用", "算了", "不", "不要", "别", "不确定", "不要打开", "别打开", "不打开"}
# 命中分数低于这个值就先问一句，而不是直接启动
_AUTO_OPEN_SCORE = 100.0


def load_config() -> dict[str, Any]:
    global _cache, _cache_mtime
    try:
        mtime = os.path.getmtime(CONFIG_PATH) if os.path.isfile(CONFIG_PATH) else 0.0
    except OSError:
        mtime = 0.0
    if _cache is not None and mtime == _cache_mtime:
        return _cache

    cfg = json.loads(json.dumps(DEFAULT_CONFIG))
    try:
        if os.path.isfile(CONFIG_PATH):
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                user = json.load(f)
            if isinstance(user, dict):
                for key in ("version", "wake", "query"):
                    if key in user:
                        cfg[key] = user[key]
    except Exception as e:
        log.warning("voice control config load failed: %s", type(e).__name__)
    _cache, _cache_mtime = cfg, mtime
    return cfg


def _save(cfg: dict[str, Any]) -> None:
    global _cache, _cache_mtime
    existing: dict[str, Any] = {}
    try:
        if os.path.isfile(CONFIG_PATH):
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                raw = json.load(f)
            if isinstance(raw, dict):
                existing = raw
    except Exception:
        existing = {}
    # 只保留当前需要的三段；旧的 location/apps/query.http 会在保存时被清掉
    existing["version"] = 2
    existing["wake"] = cfg.get("wake") or {"phrases": []}
    existing["query"] = cfg.get("query") or {"llm_max_chars": 240}
    existing.pop("location", None)
    existing.pop("apps", None)
    if isinstance(existing.get("query"), dict):
        existing["query"].pop("http", None)
        existing["query"].pop("mode", None)
    tmp = CONFIG_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(existing, f, ensure_ascii=False, indent=2)
    os.replace(tmp, CONFIG_PATH)
    try:
        _cache_mtime = os.path.getmtime(CONFIG_PATH)
    except OSError:
        _cache_mtime = -1.0
    _cache = existing


def public_view() -> dict[str, Any]:
    cfg = load_config()
    phrases = list((cfg.get("wake") or {}).get("phrases") or [])
    return {
        "wake": {"phrases": phrases},
        "query": {"llm_max_chars": int((cfg.get("query") or {}).get("llm_max_chars") or 240)},
        "apps": app_search.status(),
        "configured": {"wake": bool(phrases)},
    }


def _clean_phrases(v: Any) -> list[str]:
    if isinstance(v, str):
        v = v.replace("，", ";").replace("；", ";").replace(",", ";").split(";")
    out: list[str] = []
    for item in (v or []):
        s = str(item).strip()[:24]
        if s and s not in out:
            out.append(s)
    return out[:8]


def save_settings(patch: dict[str, Any]) -> dict[str, Any]:
    """只保留唤醒词；位置/应用登记/查询接口都已不再需要。"""
    if not isinstance(patch, dict):
        raise ValueError("payload must be object")
    cfg = load_config()
    if "phrases" in patch:
        phrases = _clean_phrases(patch.get("phrases"))
        if not phrases:
            raise ValueError("唤醒词不能为空（如需停用请关闭语音控制）")
        cfg.setdefault("wake", {})["phrases"] = phrases
    _save(cfg)
    log.info("voice control settings saved phrases=%d", len((cfg.get("wake") or {}).get("phrases") or []))
    return public_view()


# ---------------- 解析 ----------------

def _norm(s: str) -> str:
    return "".join(ch for ch in (s or "") if ch not in _PUNCT).lower()


def match_wake(text: str) -> tuple[str, str]:
    """返回 (命中的唤醒词, 唤醒词之后的指令)。未命中返回 ("","")。"""
    cfg = load_config()
    phrases = [p for p in ((cfg.get("wake") or {}).get("phrases") or []) if _norm(p)]
    if not phrases:
        return "", ""
    n = _norm(text)
    for phrase in sorted(phrases, key=lambda p: -len(_norm(p))):
        p = _norm(phrase)
        if n.startswith(p):
            return phrase, n[len(p):]

    # 允许开头有一两个语气词（「嗯」「那个」），真实说话时很常见；
    # 不做"唤醒词出现在任意位置"的匹配——背景视频里偶然出现会被误触发。
    filled = n
    for _ in range(2):
        for filler in ("嗯", "呃", "啊", "那个", "这个", "唉", "喂", "好的"):
            if filled.startswith(filler):
                filled = filled[len(filler):]
                break
        else:
            break
    if filled != n:
        for phrase in sorted(phrases, key=lambda p: -len(_norm(p))):
            p = _norm(phrase)
            if filled.startswith(p):
                return phrase, filled[len(p):]

    # 容错：3 字以上的唤醒词允许一个字听错（同音/近音）
    for phrase in sorted(phrases, key=lambda p: -len(_norm(p))):
        p = _norm(phrase)
        if len(p) < 3 or len(n) < len(p):
            continue
        head = n[:len(p)]
        if difflib.SequenceMatcher(None, head, p).ratio() >= 0.67:
            return phrase, n[len(p):]

    # 同音容错：「元宵」被听成「原笑」「元霄」时用拼音兜住
    for phrase in sorted(phrases, key=lambda p: -len(_norm(p))):
        p = _norm(phrase)
        if len(n) < len(p):
            continue
        head = n[:len(p)]
        if _pinyin_ratio(head, p) >= 0.9:
            return phrase, n[len(p):]
    return "", ""


def _pinyin_ratio(a: str, b: str) -> float:
    try:
        from pypinyin import lazy_pinyin
        pa = "".join(lazy_pinyin(a))
        pb = "".join(lazy_pinyin(b))
        if not pa or not pb:
            return 0.0
        return difflib.SequenceMatcher(None, pa, pb).ratio()
    except Exception:
        return 0.0


def _cancel_open(rest: str) -> bool:
    return any(rest.startswith(prefix + verb)
               for prefix in ("不", "别", "不要", "不用", "取消", "停止", "先别", "先不要")
               for verb in _OPEN_VERBS)


def _open_verb(rest: str) -> str:
    """去掉「打开/启动…」动词，返回应用名（可能是空串）。"""
    rest = re.sub(r"^(?:麻烦你|麻烦|请你|请|能不能|帮忙|给我)", "", rest, count=1)
    if rest.startswith("帮我启动"):
        rest = rest[2:]
    for verb in _OPEN_VERBS:
        v = _norm(verb)
        if rest.startswith(v):
            name = rest[len(v):].removeprefix("一下")
            return re.sub(r"(?:一下|好吗|好不好|可以吗|行吗|吧|呀|啊)$", "", name, count=1)
    return ""


# ---------------- 查询 ----------------

async def _ask_llm(question: str, max_chars: int, on_first=None) -> dict[str, Any]:
    now = datetime.now().strftime("%Y-%m-%d %H:%M")
    system = persona.system_prompt(persona.load(config.DEFAULT_PERSONA)) + (
        "\n现在正用麦克风聊天。听到的是语音转写，可能没有标点。"
        "日常闲聊通常一两句就好，回答问题最多三句、120 字。"
        "没有实时数据时如实说明，不编造信息，也别声称已执行任何电脑操作。"
        f"\n当前时间：{now}"
    )
    try:
        messages = [
            {"role": "system", "content": system},
            {"role": "user", "content": question},
        ]
        if on_first is None:
            result = await llm.generate(messages)
        else:
            result = await llm.generate_voice(messages, max_chars, on_first)
    except Exception as e:
        return {"ok": False, "reason": "api_failed", "detail": type(e).__name__}
    text = str(result.get("text") or "").strip()
    if not text:
        return {"ok": False, "reason": "api_empty", "detail": ""}
    return {"ok": True, "text": text[:max_chars], "via": "llm", "provider": result.get("provider", "")}


# ---------------- 对外入口 ----------------

async def handle(text: str, *, voice_turn: dict[str, Any] | None = None, on_first=None) -> dict[str, Any]:
    """处理一句识别文本。返回 {ok, intent, spoken, detail, reason, ...}。"""
    global _LAST, _pending
    text = (text or "").strip()
    cfg = load_config()
    if voice_turn is None and _pending and time.time() > float(_pending.get("expires", 0)):
        _clear_pending()

    phrases = [p for p in ((cfg.get("wake") or {}).get("phrases") or []) if _norm(p)]
    if not phrases:
        _LAST = {"at": time.time(), "intent": "none", "ok": False, "reason": "no_wake_word", "text": text}
        return {
            "ok": False, "intent": "none", "reason": "no_wake_word",
            "spoken": "还没设置唤醒词，先在语音设置里填一个吧。",
            "detail": "请到「语音」页填写唤醒词并保存",
        }

    phrase, rest = match_wake(text)
    if voice_turn is None and _pending:
        pending = _pending
        _clear_pending()
        result = await _answer(pending, text, phrase, rest if phrase else _norm(text), local=False)
        if result is not None:
            return result
    if not phrase:
        _LAST = {"at": time.time(), "intent": "none", "ok": False, "reason": "not_triggered", "text": text}
        return {
            "ok": False, "intent": "none", "reason": "not_triggered",
            "spoken": "", "detail": "没有以唤醒词开头，忽略", "wake": "", "text": text,
        }

    if not rest:
        _LAST = {"at": time.time(), "intent": "none", "ok": False, "reason": "empty_command", "text": text}
        # 只听到唤醒词时保持安静：背景音乐被误转成「元宵」的情况远多于用户真的只说两个字
        return {
            "ok": False, "intent": "none", "reason": "empty_command",
            "spoken": "", "detail": "只听到唤醒词", "wake": phrase, "text": text,
        }

    if _cancel_open(rest):
        _LAST = {"at": time.time(), "intent": "open_app", "ok": True, "reason": "cancelled", "text": text}
        return {**_LAST, "spoken": "好，不打开。", "wake": phrase}

    if rest in {"确认", "确定", "确认打开", "确定打开"} | _CONFIRM_NO:
        return {"ok": False, "intent": "none", "reason": "no_pending",
                "spoken": "当前没有待确认的操作。", "wake": phrase, "text": text}

    nt = _norm(text)
    def ask_first(entry, query, choices=None):
        global _pending
        target = {"entry": entry, "query": query, "choices": choices or []}
        if voice_turn is None:
            _pending = {**target, "expires": time.time() + _CONFIRM_TTL}
        else:
            # Keep this microphone turn private. An HTTP confirmation must not replace its target.
            voice_turn.update(target)
    if _is_duplicate(nt):
        _LAST = {"at": time.time(), "intent": "none", "ok": False, "reason": "duplicate", "text": text}
        log.info("重复指令已忽略: %s", text[:40])
        return {"ok": False, "intent": "none", "reason": "duplicate", "spoken": "",
                "detail": "30 秒内相同指令，已忽略", "wake": phrase, "text": text}
    now_ts = time.time()
    _rate[:] = [t for t in _rate if now_ts - t < 60]
    if len(_rate) >= _RATE_LIMIT:
        _LAST = {"at": now_ts, "intent": "none", "ok": False, "reason": "rate_limited", "text": text}
        log.warning("语音指令过于频繁，已熔断")
        return {"ok": False, "intent": "none", "reason": "rate_limited", "spoken": "",
                "detail": "一分钟内指令过多，先冷静一下", "wake": phrase, "text": text}
    _rate.append(now_ts)

    # ---- 打开应用 ----
    app_name = _open_verb(rest)
    if app_name or _norm(rest).startswith(_norm("打开")):
        if any(word in app_name for word in ("取消", "算了", "不要", "不用", "别开", "别打", "不打开", "不开了", "停止打开", "先别", "等一下", "等会", "不对", "改成")):
            _LAST = {"at": now_ts, "intent": "open_app", "ok": True, "reason": "cancelled", "text": text}
            return {**_LAST, "spoken": "好，已取消。", "wake": phrase}
        if any(word in app_name for word in ("还是", "或者", "以及", "和打开", "再打开", "然后", "并且", "顺便", "再帮我", "接着", "同时", "发消息", "发给", "并发送")):
            _LAST = {"at": now_ts, "intent": "open_app", "ok": False, "reason": "ambiguous", "text": text}
            return {**_LAST, "spoken": "请一次只说一个要打开的应用。", "wake": phrase}
        if not app_name or len(app_name) < 2:
            _LAST = {"at": time.time(), "intent": "open_app", "ok": False, "reason": "app_name_missing", "text": text}
            return {"ok": False, "intent": "open_app", "reason": "app_name_missing",
                    "spoken": "要打开哪个应用呀？", "detail": "", "wake": phrase, "text": text}

        if re.search(r"怎么|怎样|为什么|有什么|会不会|能干什么|是什么意思|教程|有什么用|了吗$|吗$|呢$", app_name):
            answer = await _ask_llm(rest, int((cfg.get("query") or {}).get("llm_max_chars") or 240), on_first)
            return {**answer, "intent": "query", "spoken": answer.get("text") or "暂时没查到。", "wake": phrase}
        if app_search._maintenance({"name": app_name}):
            return {"ok": False, "intent": "open_app", "reason": "maintenance",
                    "spoken": "卸载或维护程序需要你手动打开。", "wake": phrase}
        found = app_search.search(app_name)
        if found.get("error") == "conflict":
            return {"ok": False, "intent": "open_app", "reason": "ambiguous",
                    "spoken": "有同名程序指向不同位置，请手动选择。", "wake": phrase}
        choices = found.get("choices") or []
        if len(choices) > 1:
            ask_first(choices[0], app_name, choices)
            names = [item["name"] for item in choices]
            return {"ok": False, "intent": "open_app", "reason": "confirm_required",
                    "spoken": "要打开哪一个？" + "，".join(names) + "。请说名称或第几个。",
                    "candidates": names, "text": text, "wake": phrase}
        if not found.get("ok"):
            err = str(found.get("error") or "app_not_found")
            reason = "search_failed" if err in ("search_unavailable", "empty_query") else "app_not_found"
            candidates = found.get("candidates") or []
            entries = found.get("candidate_entries") or []
            # 没精确匹配但找到"最像的"：先问一句，确认后再开（既不失败也不误开）
            if reason == "app_not_found" and entries:
                ask_first(entries[0], app_name)
                _LAST = {"at": time.time(), "intent": "open_app", "ok": False,
                         "reason": "confirm_required", "text": text}
                return {"ok": False, "intent": "open_app", "reason": "confirm_required",
                        "spoken": "要打开「" + entries[0]["name"] + "」吗？",
                        "detail": "查询：" + app_name + "；候选：" + "、".join(candidates[:3]),
                        "app": entries[0]["name"], "candidates": candidates,
                        "wake": phrase, "text": text}
            if reason == "app_not_found" and candidates:
                spoken = "没找到「" + app_name + "」，你是说" + "、".join(candidates[:3]) + "吗？"
            elif reason == "app_not_found":
                spoken = "没找到叫「" + app_name + "」的程序。"
            else:
                spoken = "暂时读不到程序列表，等会儿再试吧。"
            _LAST = {"at": time.time(), "intent": "open_app", "ok": False, "reason": reason, "text": text}
            return {"ok": False, "intent": "open_app", "reason": reason, "spoken": spoken,
                    "detail": "查询：" + app_name + "；错误：" + err, "candidates": candidates,
                    "wake": phrase, "text": text}

        entry = found["entry"]
        score = float(found.get("score") or 0)
        if score < _AUTO_OPEN_SCORE or found.get("ambiguous") or text.endswith(("?", "？")):
            # 只匹配到"像"的名字：先问一句，绝不直接启动（防止打开用户没说的程序）
            ask_first(entry, app_name)
            _LAST = {"at": time.time(), "intent": "open_app", "ok": False, "reason": "confirm_required", "text": text}
            return {"ok": False, "intent": "open_app", "reason": "confirm_required",
                    "spoken": "要打开「" + entry["name"] + "」吗？",
                    "detail": "匹配度 %.0f" % score, "app": entry["name"],
                    "candidates": [entry["name"]], "wake": phrase, "text": text}

        return await _do_launch(entry, app_name, text, phrase, local_turn=voice_turn is not None)

    # ---- 查询（直接用已接入的大模型）----
    _remember(nt)
    max_chars = int((cfg.get("query") or {}).get("llm_max_chars") or 240)
    # Keep the user's punctuation and wording for conversation. Only commands
    # need the punctuation-free comparison form.
    start = text.lower().find(phrase.lower())
    question = text[start+len(phrase):].lstrip(" ，。！：、,.:!") if start >= 0 else rest
    out = await _ask_llm(question or rest, max_chars, on_first)
    if out.get("ok"):
        _LAST = {"at": time.time(), "intent": "query", "ok": True, "reason": "", "text": text}
        return {"ok": True, "intent": "query", "spoken": out.get("text", ""),
                "detail": "", "via": out.get("via", "llm"), "wake": phrase, "text": text}
    reason = str(out.get("reason") or "api_failed")
    spoken = "查询失败了，等下再问我吧。" if reason == "api_failed" else "没查到有用的信息。"
    _LAST = {"at": time.time(), "intent": "query", "ok": False, "reason": reason, "text": text}
    return {"ok": False, "intent": "query", "reason": reason, "spoken": spoken,
            "detail": str(out.get("detail", "")), "wake": phrase, "text": text}


def discard_voice_turn(turn: dict[str, Any]) -> None:
    turn.clear()


async def finish_voice_turn(turn: dict[str, Any], text: str) -> dict[str, Any]:
    if not turn or turn.get("captured_at", time.monotonic()) >= turn.get("deadline", 0):
        discard_voice_turn(turn)
        return {"ok": False, "reason": "expired", "spoken": ""}
    answer = _norm(text)
    phrases = (load_config().get("wake") or {}).get("phrases") or []
    phrase = next((p for p in sorted(phrases, key=len, reverse=True)
                   if _norm(p) and answer.startswith(_norm(p))), "")
    if phrase:
        answer = answer[len(_norm(phrase)):]
    pending = turn.copy()
    discard_voice_turn(turn)
    return await _answer(pending, text, phrase, answer, local=True)


async def _answer(pending, text, phrase, answer, *, local):
    """Consume exactly one complete reply, never a yes embedded in a longer sentence."""
    global _LAST
    choices = pending.get("choices") or []
    entry = None
    if not any(c in text for c in "?？"):
        if choices:
            for i, item in enumerate(choices):
                if answer in {_norm(item["name"]), f"第{'一二三'[i]}个", f"第{i+1}个"}:
                    entry = item
                    break
        elif answer in _CONFIRM_YES or answer == _norm(pending["entry"]["name"]):
            entry = pending["entry"]
    if entry:
        return await _do_launch(entry, pending["query"], text, phrase, local_turn=local, learn=not choices)
    cancel = answer in _CONFIRM_NO or _cancel_open(answer)
    if not local and phrase and not cancel and answer not in _CONFIRM_YES:
        return None
    _LAST = {"at": time.time(), "intent": "open_app", "ok": cancel,
             "reason": "cancelled" if cancel else "unconfirmed", "text": text}
    return {**_LAST, "spoken": "好，已取消。" if cancel else "没听清，先不打开了。"}


async def _do_launch(entry: dict[str, Any], query: str, text: str, phrase: str = "", *, local_turn=False, learn=False) -> dict[str, Any]:
    """真正启动程序（确认流程与直接命中都走这里）。"""
    global _LAST
    if not local_turn:
        _clear_pending()
    name = str(entry.get("name") or "")
    now = time.time()
    if name and now - _recent_apps.get(name, 0.0) < _APP_COOLDOWN:
        return {"ok": False, "intent": "open_app", "reason": "duplicate", "spoken": name + "刚刚打开过了。",
                "detail": name + " 刚刚打开过", "app": name, "wake": phrase, "text": text}
    if name:
        _recent_apps[name] = now
    try:
        res = app_search.launch(entry)
    except Exception:
        if name:
            _recent_apps.pop(name, None)
        raise
    if res.get("ok"):
        if learn:
            app_search.learn(query, entry)
        _LAST = {"at": time.time(), "intent": "open_app", "ok": True, "reason": "", "text": text}
        spoken = name + "已经打开了。" if res.get("existing") else "好，打开" + name + "。"
        return {"ok": True, "intent": "open_app", "spoken": spoken,
                "detail": entry.get("target", ""), "app": entry["name"], "wake": phrase, "text": text}

    if name:
        _recent_apps.pop(name, None)
    err = str(res.get("error") or "launch_failed")
    reason = "app_missing" if err in ("exe_missing", "lnk_missing") else "launch_failed"
    spoken = ("「" + entry["name"] + "」的文件找不到了，可能被移动或卸载了。"
              if reason == "app_missing" else
              "打开「" + entry["name"] + "」失败了。")
    _LAST = {"at": time.time(), "intent": "open_app", "ok": False, "reason": reason, "text": text}
    return {"ok": False, "intent": "open_app", "reason": reason, "spoken": spoken,
            "detail": str(res.get("detail", "")), "app": entry["name"], "wake": phrase, "text": text}


def _clear_pending() -> None:
    global _pending
    _pending = None


def _is_duplicate(n: str) -> bool:
    now = time.time()
    _recent_texts[:] = [(t, ts) for t, ts in _recent_texts if now - ts < _DUPLICATE_WINDOW]
    return any(t == n for t, _ in _recent_texts)


def _remember(n: str) -> None:
    _recent_texts.append((n, time.time()))
    if len(_recent_texts) > 30:
        del _recent_texts[:len(_recent_texts) - 30]


def asr_hint() -> tuple[str, str]:
    """给识别模型的偏置：**只给唤醒词**。

    教训：一旦提示词里带「打开X」，模型在噪声/静音上就会"编"出「元宵打开运行」这类
    完整指令并真的执行。所以提示词只保留唤醒词，应用名靠拼音容错匹配。
    """
    cfg = load_config()
    phrases = [str(p) for p in ((cfg.get("wake") or {}).get("phrases") or []) if str(p).strip()]
    hint = "。".join(phrases[:2]) + "。" if phrases else ""
    # hotwords 只放唤醒词：把「打开/启动/查询」也塞进去会被模型当成台词复述出来
    hot = " ".join(phrases[:2])
    return hint, hot


def status() -> dict[str, Any]:
    cfg = load_config()
    return {
        "wake_phrases": list((cfg.get("wake") or {}).get("phrases") or []),
        "apps": app_search.status(),
        "last": dict(_LAST),
    }
