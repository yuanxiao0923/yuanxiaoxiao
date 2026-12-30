"""部位 / App 状态 / 人设 -> 语音 的映射引擎。

职责：
- 读取 voice_interactions.json（mtime 热加载，改完立即生效，无需重启）
- 提供「点哪里说什么」「在用什么 App 时说什么」的选取逻辑
- 维护待机语音的节奏守卫（最短间隔 / 每小时上限 / 静默时段）

设计约束：
- 纯本地、无 LLM 调用、不写对话历史、不消耗 Key。
- 任何异常都降级为一句兜底台词，绝不抛给调用方。
- 台词优先级：人设文件覆盖 > 本文件默认 > 内置兜底。
"""
from __future__ import annotations

import json
import logging
import os
import random
import time
from datetime import datetime
from typing import Any

import config
import persona as persona_mod

log = logging.getLogger("companion.voice")

# 配置目录与路径（可用环境变量覆盖，便于整合包把配置放到 exe 旁边）
_BASE_DIR = os.environ.get("COMPANION_BASE_DIR") or os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.environ.get("COMPANION_VOICE_CONFIG") or os.path.join(_BASE_DIR, "voice_interactions.json")

_MAX_TEXT = 120

# 内置默认：文件缺失/损坏时仍然能用
DEFAULT_CONFIG: dict[str, Any] = {
    "version": 1,
    "idle": {
        "enabled": True,
        "interval_seconds": 180,
        "jitter_seconds": 45,
        "min_gap_seconds": 45,
        "require_idle_seconds": 60,
        "quiet_hours": "23:00-08:00",
        "max_per_hour": 6,
    },
    "parts": {
        "head": {"label": "头顶", "bones": ["Head"], "radius": 0.15, "priority": 95,
                 "category": "chat", "expression": "Joy",
                 "lines": ["摸头会长不高的哦。", "嗯……再摸一下也行。"]},
        "body": {"label": "身体", "bones": [], "radius": 1.0, "priority": 1,
                 "category": "tap", "expression": "Joy",
                 "lines": ["嗯？在呢。", "怎么啦，想我啦？"]},
    },
    "apps": {
        "other": {"label": "其他", "category": "other", "expression": "Joy", "match": [],
                  "lines": ["在看什么呢？", "我一直都在哦。"]},
    },
}

_cache: dict[str, Any] | None = None
_cache_mtime: float = -1.0

# ---- 待机节奏守卫（进程内状态，重启清零；不影响正确性，只影响节奏） ----
_last_idle_at: float = 0.0
_idle_history: list[float] = []


def _safe_text(v: Any, limit: int = _MAX_TEXT) -> str:
    return str(v or "").strip().replace("\n", " ")[:limit]


def _as_list(v: Any) -> list:
    return v if isinstance(v, list) else []


def load_config() -> dict[str, Any]:
    """读取配置；mtime 变了才重读，失败回落到内置默认（不缓存坏配置）。"""
    global _cache, _cache_mtime
    try:
        mtime = os.path.getmtime(CONFIG_PATH) if os.path.isfile(CONFIG_PATH) else 0.0
    except OSError:
        mtime = 0.0
    if _cache is not None and mtime == _cache_mtime:
        return _cache

    cfg = json.loads(json.dumps(DEFAULT_CONFIG))  # deep copy
    try:
        if os.path.isfile(CONFIG_PATH):
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                user = json.load(f)
            if isinstance(user, dict):
                for key in ("version", "idle", "parts", "apps"):
                    val = user.get(key)
                    if key == "idle" and isinstance(val, dict):
                        cfg["idle"].update(val)
                    elif key in ("parts", "apps") and isinstance(val, dict) and val:
                        cfg[key] = val
                    elif key == "version" and val is not None:
                        cfg["version"] = val
    except Exception as e:  # 坏 JSON 不能把服务打挂
        log.warning("voice config load failed, using defaults: %s", type(e).__name__)

    _cache, _cache_mtime = cfg, mtime
    return cfg


def _save(cfg: dict[str, Any]) -> None:
    """原子写盘。只写回本模块拥有的顶层键，避免覆盖用户手写的其他字段。"""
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
    for key in ("version", "idle", "parts", "apps"):
        if key in cfg:
            existing[key] = cfg[key]
    tmp = CONFIG_PATH + ".tmp"
    try:
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(existing, f, ensure_ascii=False, indent=2)
        os.replace(tmp, CONFIG_PATH)
    except OSError as e:
        raise ValueError("config write failed: %s" % type(e).__name__)
    try:
        _cache_mtime = os.path.getmtime(CONFIG_PATH)
    except OSError:
        _cache_mtime = -1.0
    _cache = existing if existing else cfg


# ---------------- 视图（给 Unity 取部位几何 / 给 UI 展示） ----------------

def parts_view() -> list[dict[str, Any]]:
    """只回传命中判定需要的信息，不含台词（台词走 /api/touch/line 单独取）。"""
    out = []
    for key, spec in (load_config().get("parts") or {}).items():
        if not isinstance(spec, dict):
            continue
        out.append({
            "key": key,
            "label": _safe_text(spec.get("label")) or key,
            "bones": [str(b) for b in _as_list(spec.get("bones"))],
            "radius": float(spec.get("radius") or 0.1),
            "priority": int(spec.get("priority") or 0),
        })
    out.sort(key=lambda p: -p["priority"])
    return out


def apps_view() -> list[dict[str, Any]]:
    out = []
    for key, spec in (load_config().get("apps") or {}).items():
        if not isinstance(spec, dict):
            continue
        out.append({
            "key": key,
            "label": _safe_text(spec.get("label")) or key,
            "category": _safe_text(spec.get("category")) or "other",
            "match": [str(m).lower() for m in _as_list(spec.get("match"))],
        })
    return out


def map_view() -> dict[str, Any]:
    cfg = load_config()
    return {
        "version": cfg.get("version", 1),
        "parts": parts_view(),
        "apps": apps_view(),
        "idle": idle_config(),
    }


# ---------------- 待机节奏配置 ----------------

_IDLE_KEYS = ("enabled", "interval_seconds", "jitter_seconds", "min_gap_seconds",
              "require_idle_seconds", "quiet_hours", "max_per_hour")


def idle_config() -> dict[str, Any]:
    raw = load_config().get("idle") or {}
    d = DEFAULT_CONFIG["idle"]
    return {
        "enabled": bool(raw.get("enabled", d["enabled"])),
        "interval_seconds": float(raw.get("interval_seconds", d["interval_seconds"])),
        "jitter_seconds": float(raw.get("jitter_seconds", d["jitter_seconds"])),
        "min_gap_seconds": float(raw.get("min_gap_seconds", d["min_gap_seconds"])),
        "require_idle_seconds": float(raw.get("require_idle_seconds", d["require_idle_seconds"])),
        "quiet_hours": _safe_text(raw.get("quiet_hours", d["quiet_hours"]), 32),
        "max_per_hour": int(raw.get("max_per_hour", d["max_per_hour"])),
    }


def save_idle_config(patch: dict[str, Any]) -> dict[str, Any]:
    """只接受 idle 段的合法键，做范围校验后写回文件。"""
    if not isinstance(patch, dict):
        raise ValueError("config must be an object")
    cfg = load_config()
    idle = dict(cfg.get("idle") or {})
    if "enabled" in patch:
        idle["enabled"] = bool(patch["enabled"])
    if "interval_seconds" in patch:
        idle["interval_seconds"] = min(max(float(patch["interval_seconds"]), 10.0), 7200.0)
    if "jitter_seconds" in patch:
        idle["jitter_seconds"] = min(max(float(patch["jitter_seconds"]), 0.0), 1800.0)
    if "min_gap_seconds" in patch:
        idle["min_gap_seconds"] = min(max(float(patch["min_gap_seconds"]), 5.0), 3600.0)
    if "require_idle_seconds" in patch:
        idle["require_idle_seconds"] = min(max(float(patch["require_idle_seconds"]), 0.0), 3600.0)
    if "quiet_hours" in patch:
        idle["quiet_hours"] = _safe_text(patch["quiet_hours"], 32)
    if "max_per_hour" in patch:
        idle["max_per_hour"] = int(min(max(int(patch["max_per_hour"]), 0), 60))
    cfg["idle"] = idle
    _save(cfg)
    log.info("idle voice config updated interval=%.0fs enabled=%s",
             idle.get("interval_seconds", 0), idle.get("enabled"))
    return idle_config()


# ---------------- 选取逻辑 ----------------

def _persona(persona_id: str) -> dict[str, Any]:
    try:
        return persona_mod.load(persona_id or config.DEFAULT_PERSONA)
    except Exception:
        return dict(persona_mod.DEFAULT)


def _pick(lines: Any) -> str:
    items = [_safe_text(x) for x in _as_list(lines) if _safe_text(x)]
    return random.choice(items) if items else ""


def _part_spec(part: str) -> tuple[str, dict[str, Any]]:
    parts = load_config().get("parts") or {}
    if part and part in parts and isinstance(parts[part], dict):
        return part, parts[part]
    body = parts.get("body")
    if isinstance(body, dict):
        return "body", body
    return "body", DEFAULT_CONFIG["parts"]["body"]


def pick_touch(persona_id: str, part: str, app: str = "") -> dict[str, Any]:
    """点击某个部位时的台词。人设覆盖 > 配置默认 > 人设 tap_lines > 内置兜底。"""
    p = _persona(persona_id)
    key, spec = _part_spec(_safe_text(part, 32))

    override = _as_list((p.get("touch_lines") or {}).get(key)) if isinstance(p.get("touch_lines"), dict) else []
    text = _pick(override)
    source = "persona"
    if not text:
        text = _pick(spec.get("lines"))
        source = "config"
    if not text and key != "body":
        _, body_spec = _part_spec("body")
        text, source = _pick(body_spec.get("lines")), "config:body"
    if not text:
        text = _pick(p.get("tap_lines")) or _pick(persona_mod.DEFAULT["tap_lines"])
        source = "persona:tap_lines"

    return {
        "persona_id": _safe_text(p.get("id") or persona_id, 64),
        "part": key,
        "part_label": _safe_text(spec.get("label")) or key,
        "text": text,
        "category": _safe_text(spec.get("category")) or "tap",
        "expression": _safe_text(spec.get("expression")) or "Joy",
        "app": _safe_text(app, 64),
        "source": source,
    }


def resolve_app_state(app: str = "", category: str = "") -> tuple[str, dict[str, Any]]:
    """进程名/分类 -> 配置里的 app 分组。空 match 的分组是兜底（other）。"""
    apps = load_config().get("apps") or {}
    low = (app or "").lower()
    cat = (category or "").strip().lower()

    if cat:
        for key, spec in apps.items():
            if isinstance(spec, dict) and _safe_text(spec.get("category")).lower() == cat:
                return key, spec

    fallback_key, fallback_spec = "other", apps.get("other") if isinstance(apps.get("other"), dict) else {}
    best: tuple[int, str, dict[str, Any]] | None = None
    for key, spec in apps.items():
        if not isinstance(spec, dict):
            continue
        for token in _as_list(spec.get("match")):
            t = str(token).strip().lower()
            if t and t in low:
                if best is None or len(t) > best[0]:
                    best = (len(t), key, spec)
    if best is not None:
        return best[1], best[2]
    return fallback_key, fallback_spec or DEFAULT_CONFIG["apps"]["other"]


def _quiet_now(quiet_hours: str) -> bool:
    """解析 "23:00-08:00"，支持跨零点；格式坏掉时不静默（避免永久静音）。"""
    try:
        text = (quiet_hours or "").strip()
        if "-" not in text:
            return False
        a, b = text.split("-", 1)
        sh, sm = (int(x) for x in a.strip().split(":"))
        eh, em = (int(x) for x in b.strip().split(":"))
        now = datetime.now()
        start = now.replace(hour=sh, minute=sm, second=0, microsecond=0)
        end = now.replace(hour=eh, minute=em, second=0, microsecond=0)
        if start <= end:
            return start <= now <= end
        return now >= start or now <= end   # 跨零点
    except Exception:
        return False


def pick_idle(persona_id: str, app: str = "", category: str = "",
              idle_seconds: float | None = None) -> dict[str, Any]:
    """待机语音。节奏守卫不通过时返回 fired=False 并说明原因。"""
    global _last_idle_at

    cfg_idle = idle_config()
    if not cfg_idle["enabled"]:
        return {"fired": False, "reason": "disabled"}

    now = time.monotonic()
    if _last_idle_at and now - _last_idle_at < cfg_idle["min_gap_seconds"]:
        return {"fired": False, "reason": "min_gap",
                "retry_in_seconds": round(cfg_idle["min_gap_seconds"] - (now - _last_idle_at), 1)}

    if cfg_idle["max_per_hour"] >= 0:
        cutoff = time.time() - 3600
        while _idle_history and _idle_history[0] < cutoff:
            _idle_history.pop(0)
        if len(_idle_history) >= cfg_idle["max_per_hour"]:
            return {"fired": False, "reason": "hourly_limit"}

    if _quiet_now(cfg_idle["quiet_hours"]):
        return {"fired": False, "reason": "quiet_hours"}

    if idle_seconds is not None:
        try:
            if float(idle_seconds) < cfg_idle["require_idle_seconds"]:
                return {"fired": False, "reason": "user_active"}
        except (TypeError, ValueError):
            pass

    p = _persona(persona_id)
    state_key, spec = resolve_app_state(app, category)

    override = _as_list((p.get("idle_app_lines") or {}).get(state_key)) if isinstance(p.get("idle_app_lines"), dict) else []
    text = _pick(override)
    source = "persona"
    if not text:
        text = _pick(spec.get("lines"))
        source = "config"
    if not text:
        text = _pick(p.get("idle_lines")) or _pick(persona_mod.DEFAULT["idle_lines"])
        source = "persona:idle_lines"

    _last_idle_at = now
    _idle_history.append(time.time())
    log.info("idle line app=%s state=%s source=%s", _safe_text(app, 64) or "-", state_key, source)

    return {
        "fired": True,
        "reason": "ok",
        "persona_id": _safe_text(p.get("id") or persona_id, 64),
        "text": text,
        "app": _safe_text(app, 64),
        "app_state": state_key,
        "app_label": _safe_text(spec.get("label")) or state_key,
        "category": _safe_text(spec.get("category")) or "other",
        "expression": _safe_text(spec.get("expression")) or "Joy",
        "source": source,
    }


def stats() -> dict[str, Any]:
    """诊断用：不暴露任何用户内容，只回数量与节奏。"""
    return {
        "last_idle_ago_seconds": round(time.monotonic() - _last_idle_at, 1) if _last_idle_at else -1,
        "lines_last_hour": len(_idle_history),
        "config_path": os.path.basename(CONFIG_PATH),
        "parts": len(load_config().get("parts") or {}),
        "apps": len(load_config().get("apps") or {}),
    }
