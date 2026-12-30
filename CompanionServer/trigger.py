"""触发调度 gate：决定要不要主动开口，以及 App 事件是否需要回应。

任何一步不通过都直接丢弃，不消耗 API 额度。
"""
from __future__ import annotations

from datetime import datetime
from typing import Any

import config
import store


def _quiet_now() -> bool:
    """静默时段判断，支持跨零点，例如 23:00-08:00。"""
    spec = config.QUIET_HOURS.strip()
    if not spec or "-" not in spec:
        return False
    try:
        start_s, end_s = [x.strip() for x in spec.split("-", 1)]
        sh, sm = (int(x) for x in start_s.split(":"))
        eh, em = (int(x) for x in end_s.split(":"))
    except (ValueError, AttributeError):
        return False
    now = datetime.now()
    cur = now.hour * 60 + now.minute
    a, b = sh * 60 + sm, eh * 60 + em
    if a <= b:
        return a <= cur < b
    return cur >= a or cur < b  # 跨零点


def _allowed_app(app_name: str) -> bool:
    if not config.ALLOWED_APPS:
        return True
    low = (app_name or "").lower()
    return any(a.lower() in low for a in config.ALLOWED_APPS)


def check_idle(session_id: str) -> tuple[bool, str]:
    """长时间未互动：冷却 + 每日上限 + 静默时段。"""
    if _quiet_now():
        return False, "quiet_hours"
    if store.proactive_count_today() >= config.DAILY_MAX_PROACTIVE:
        return False, "daily_limit"
    last = store.last_interaction_at(session_id)
    if last is None:
        return False, "no_history"
    if not store.is_stale(last, config.IDLE_MINUTES):
        return False, "not_idle"
    last_fire = store.last_trigger_at("idle", session_id)
    if last_fire and not store.is_stale(last_fire, config.COOLDOWN_MINUTES):
        return False, "cooldown"
    return True, "ok"


def check_app_event(app_name: str, kind: str, session_id: str) -> tuple[bool, str]:
    """App 状态事件：白名单 + 冷却 + 静默时段。"""
    if not _allowed_app(app_name):
        return False, "app_not_allowed"
    if _quiet_now():
        return False, "quiet_hours"
    key = f"{kind}:{app_name}"
    last = store.last_trigger_at("app_event", key)
    if last and not store.is_stale(last, config.COOLDOWN_MINUTES):
        return False, "cooldown"
    return True, "ok"


def fire(kind: str, key: str = "") -> None:
    store.record_trigger(kind, key)
