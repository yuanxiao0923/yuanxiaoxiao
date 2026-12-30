"""App 类型 -> 角色动作 的映射引擎。

与语音侧共用同一套 App 分组（voice_interactions.json 的 apps），
避免「同一个进程名在两处被归成不同类别」。

职责：
- 读取 app_motions.json（mtime 热加载）
- 探测当前前台进程 -> app 分组 -> 动作预设（坐姿/说话/跳舞/道具）
- 标注哪些预设在当前资源条件下是占位（缺动画/缺道具）

设计约束：
- 纯本地，不调 LLM；检测只读进程名，不读窗口标题/内容。
- 任何异常都回落到 other 预设，绝不影响桌宠主链路。
"""
from __future__ import annotations

import json
import logging
import os
from typing import Any

import state_engine
import voice_interactions

log = logging.getLogger("companion.motion")

_BASE_DIR = os.environ.get("COMPANION_BASE_DIR") or os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.environ.get("COMPANION_MOTION_CONFIG") or os.path.join(_BASE_DIR, "app_motions.json")

DEFAULT_CONFIG: dict[str, Any] = {
    "version": 1,
    "poll_seconds": 3.0,
    "release_after_seconds": 20.0,
    "idle_gesture_seconds": 45.0,
    "presets": {
        "other": {
            "label": "空闲",
            "animation": {"sit": False, "talk": False, "dance": False},
            "prop": None,
            "expression": "",
            "placeholder": False,
        }
    },
}

_cache: dict[str, Any] | None = None
_cache_mtime: float = -1.0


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
                for key in ("version", "poll_seconds", "release_after_seconds",
                            "idle_gesture_seconds", "presets"):
                    if key in user:
                        cfg[key] = user[key]
    except Exception as e:
        log.warning("motion config load failed, using defaults: %s", type(e).__name__)

    _cache, _cache_mtime = cfg, mtime
    return cfg


def public_config() -> dict[str, Any]:
    """给 Unity / 面板的视图：不含任何用户内容。"""
    cfg = load_config()
    presets = {}
    for key, spec in (cfg.get("presets") or {}).items():
        if not isinstance(spec, dict):
            continue
        anim = spec.get("animation") or {}
        presets[key] = {
            "label": str(spec.get("label") or key),
            "sit": bool(anim.get("sit", False)),
            "talk": bool(anim.get("talk", False)),
            "dance": bool(anim.get("dance", False)),
            "prop": spec.get("prop"),
            "expression": str(spec.get("expression") or ""),
            "placeholder": bool(spec.get("placeholder", False)),
            "note": str(spec.get("note") or ""),
        }
    return {
        "version": cfg.get("version", 1),
        "poll_seconds": float(cfg.get("poll_seconds", 3.0)),
        "release_after_seconds": float(cfg.get("release_after_seconds", 20.0)),
        "idle_gesture_seconds": float(cfg.get("idle_gesture_seconds", 45.0)),
        "presets": presets,
    }


def _fallback_preset() -> dict[str, Any]:
    presets = load_config().get("presets") or {}
    spec = presets.get("other") or DEFAULT_CONFIG["presets"]["other"]
    anim = spec.get("animation") or {}
    return {
        "category": "other",
        "label": str(spec.get("label") or "空闲"),
        "sit": bool(anim.get("sit", False)),
        "talk": bool(anim.get("talk", False)),
        "dance": bool(anim.get("dance", False)),
        "prop": spec.get("prop"),
        "expression": str(spec.get("expression") or ""),
        "placeholder": bool(spec.get("placeholder", False)),
        "note": str(spec.get("note") or ""),
        "app": "",
        "degraded": True,
    }


_MOTION_ALIASES = {
    **dict.fromkeys("battle.net wegame tgp epicgameslauncher seer agent17 leagueclientux riotclientservices 炉石传说 永劫无间 赛尔号 白银之城".split(), "game"),
    **dict.fromkeys("workbuddy-app workbuddy trae trae-cn unity blender figma photoshop illustrator pycharm64 idea chatgpt deepseek qianwen 千问 et wpp outlook soffice.bin wpspdf".split(), "office"),
    "trae cn": "office", "unity hub": "office",
}


def current(app: str = "") -> dict[str, Any]:
    """当前 App -> 动作预设。app 为空时由服务端探测前台进程。"""
    app_name = (app or "").strip()
    idle_seconds = -1.0
    try:
        if not app_name:
            detected_app, detected_idle = state_engine.get_foreground_idle()
            app_name = detected_app or ""
            if detected_idle < 1e8:
                idle_seconds = float(detected_idle)
    except Exception:
        app_name = ""

    if not app_name:
        out = _fallback_preset()
        out["idle_seconds"] = idle_seconds
        return out

    try:
        category, _spec = voice_interactions.resolve_app_state(app_name)
        presets = load_config().get("presets") or {}
        if category == "other":
            key = os.path.basename(app_name).lower().removesuffix(".exe")
            alias = _MOTION_ALIASES.get(key)
            if alias in presets:
                category = alias
        spec = presets.get(category)
        if not isinstance(spec, dict):
            out = _fallback_preset()
            out["app"] = app_name
            return out
        anim = spec.get("animation") or {}
        return {
            "category": category,
            "label": str(spec.get("label") or category),
            "sit": bool(anim.get("sit", False)),
            "talk": bool(anim.get("talk", False)),
            "dance": bool(anim.get("dance", False)),
            "prop": spec.get("prop"),
            "expression": str(spec.get("expression") or ""),
            "placeholder": bool(spec.get("placeholder", False)),
            "note": str(spec.get("note") or ""),
            "app": app_name,
            "idle_seconds": idle_seconds,
            "degraded": False,
        }
    except Exception as e:
        log.warning("motion resolve failed: %s", type(e).__name__)
        out = _fallback_preset()
        out["app"] = app_name
        return out


def save_config(patch: dict[str, Any]) -> dict[str, Any]:
    """只允许改节奏类字段，预设请直接编辑 json（避免 UI 误写坏结构）。"""
    if not isinstance(patch, dict):
        raise ValueError("config must be an object")
    cfg = load_config()
    for key in ("poll_seconds", "release_after_seconds", "idle_gesture_seconds"):
        if key in patch:
            try:
                cfg[key] = min(max(float(patch[key]), 0.5), 3600.0)
            except (TypeError, ValueError):
                raise ValueError("invalid number for %s" % key)
    tmp = CONFIG_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    os.replace(tmp, CONFIG_PATH)
    global _cache_mtime
    try:
        _cache_mtime = os.path.getmtime(CONFIG_PATH)
    except OSError:
        _cache_mtime = -1.0
    return public_config()
