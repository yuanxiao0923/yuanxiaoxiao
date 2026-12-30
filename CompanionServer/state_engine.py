"""User-state awareness + configurable state->action mapping.

Detects coarse user states on Windows using ONLY the foreground process name
and idle time (last input via GetLastInputInfo). No window titles, no screen
capture, no keystroke content, no clipboard.

Public API (consumed by main.py):
    snapshot(persona_id, foreground_app, idle_seconds, enabled) -> dict
    load_config() / save_config(d) -> dict

The engine is side-effect free: it never calls the LLM, never writes chat
history, never spends an API key. Actions are templates from config, so
state reactions are instant and offline-safe.
"""
from __future__ import annotations

import ctypes
import json
import logging
import os
import random
import time
from typing import Any

import config

log = logging.getLogger("companion.state")

_STATE_DIR = os.environ.get("COMPANION_STATE_DIR") or os.path.dirname(os.path.abspath(__file__))
CONFIG_PATH = os.environ.get("COMPANION_STATE_CONFIG") or os.path.join(_STATE_DIR, "state_actions.json")

# ---- Built-in defaults. Everything is user-editable via state_actions.json ----
DEFAULT_CONFIG: dict[str, Any] = {
    "enabled": False,                 # privacy first: opt-in
    "idle_seconds": 180,              # no input for 3 min -> idle
    "active_idle_seconds": 45,        # any input within 45s -> active
    "poll_hint_seconds": 5,           # suggested Unity poll interval
    "states": {
        "idle": {
            "match": {"kind": "idle"},
            "actions": [
                {"type": "voice", "category": "idle", "lines": ["今天怎么样？", "要不要聊会儿？", "我一直都在哦。"]},
                {"type": "expression", "expression": "Joy"},
            ],
        },
        "typing": {
            "match": {"kind": "app", "apps": ["Code", "vscode", "Typora", "WINWORD", "notepad", "Obsidian"]},
            "actions": [
                {"type": "voice", "category": "devtool", "lines": ["写什么呢，这么认真？", "加油，我陪着你。"]},
                {"type": "expression", "expression": "Fun"},
            ],
        },
        "browsing": {
            "match": {"kind": "app", "apps": ["chrome", "msedge", "firefox"]},
            "actions": [
                {"type": "voice", "category": "browser", "lines": ["看到什么好玩的啦？", "别刷太久哦。"]},
            ],
        },
        "gaming": {
            "match": {"kind": "app", "apps": ["steam", "League of Legends", "GenshinImpact", "cs2", "minecraft"]},
            "actions": [
                {"type": "voice", "category": "game", "lines": ["打得怎么样？", "需要我加油吗？"]},
                {"type": "expression", "expression": "Fun"},
            ],
        },
        "chatting": {
            "match": {"kind": "app", "apps": ["WeChat", "QQ", "DingTalk", "WeChat.exe"]},
            "actions": [
                {"type": "voice", "category": "chat", "lines": ["在跟谁聊天呀？", "记得想我哦。"]},
            ],
        },
    },
    "default_state": "idle",
    "fallback": {
        "enabled": True,
        "lines": ["嗯，我在。", "一直都在哦。"],
        "category": "idle",
    },
    "cooldown_seconds": 90,           # same state won't emit an action within this window
}

_action_cooldown: dict[str, float] = {}
_config_cache: dict[str, Any] | None = None
_config_mtime: float = 0.0


def _safe_str(v: Any, limit: int = 80) -> str:
    return str(v or "").strip()[:limit]


def load_config() -> dict[str, Any]:
    """Load state_actions.json; hot-reload on mtime change; fall back to defaults."""
    global _config_cache, _config_mtime
    try:
        mtime = os.path.getmtime(CONFIG_PATH) if os.path.exists(CONFIG_PATH) else 0.0
    except OSError:
        mtime = 0.0
    if _config_cache is not None and mtime == _config_mtime:
        return _config_cache
    cfg = json.loads(json.dumps(DEFAULT_CONFIG))  # deep copy
    try:
        if os.path.isfile(CONFIG_PATH):
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                user = json.load(f)
            if isinstance(user, dict):
                # shallow merge with defaults so partial config is safe
                for k, v in user.items():
                    if k == "states" and isinstance(v, dict):
                        cfg["states"].update(v)
                    elif k == "fallback" and isinstance(v, dict):
                        cfg["fallback"].update(v)
                    else:
                        cfg[k] = v
    except Exception as e:
        log.warning("state config load failed, using defaults: %s", type(e).__name__)
    _config_cache = cfg
    _config_mtime = mtime
    return cfg


def save_config(d: dict[str, Any]) -> dict[str, Any]:
    """Persist mapping config atomically. Only whitelisted top-level keys."""
    global _config_cache, _config_mtime
    if not isinstance(d, dict):
        raise ValueError("config must be an object")
    out: dict[str, Any] = {}
    for key in ("enabled", "idle_seconds", "active_idle_seconds", "poll_hint_seconds",
                "states", "default_state", "fallback", "cooldown_seconds"):
        if key in d:
            out[key] = d[key]
    tmp = CONFIG_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(out, f, ensure_ascii=False, indent=2)
    os.replace(tmp, CONFIG_PATH)
    try:
        _config_mtime = os.path.getmtime(CONFIG_PATH)
    except OSError:
        _config_mtime = 0.0
    _config_cache = out
    return load_config()


def get_foreground_idle() -> tuple[str, float]:
    """Best-effort foreground process name + OS-level idle seconds.

    Returns ("", large) when unavailable (non-Windows or API failure).
    Only the process NAME is read; no title/content.
    """
    try:
        if os.name != "nt":
            return "", 1e9
        user32 = ctypes.windll.user32
        kernel32 = ctypes.windll.kernel32

        class LASTINPUTINFO(ctypes.Structure):
            _fields_ = [("cbSize", ctypes.c_uint), ("dwTime", ctypes.c_ulong)]

        lii = LASTINPUTINFO()
        lii.cbSize = ctypes.sizeof(LASTINPUTINFO)
        if not user32.GetLastInputInfo(ctypes.byref(lii)):
            idle = 1e9
        else:
            idle = max(0.0, (kernel32.GetTickCount() - lii.dwTime) / 1000.0)

        hwnd = user32.GetForegroundWindow()
        pid = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value == 0:
            return "", idle

        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        hproc = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid.value)
        if not hproc:
            return "", idle
        try:
            buf = ctypes.create_unicode_buffer(260)
            size = ctypes.c_ulong(len(buf))
            ok = kernel32.QueryFullProcessImageNameW(hproc, 0, buf, ctypes.byref(size))
            name = os.path.basename(buf.value) if ok else ""
            return name, idle
        finally:
            kernel32.CloseHandle(hproc)
    except Exception:
        return "", 1e9


def _match_state(cfg: dict[str, Any], app: str, idle: float) -> str:
    """Return matched state name. idle wins over app. Unknown -> default_state."""
    try:
        if idle >= float(cfg.get("idle_seconds", 180)):
            return "idle"
        low = (app or "").lower()
        for state_name, spec in (cfg.get("states") or {}).items():
            if not isinstance(spec, dict):
                continue
            match = spec.get("match") or {}
            if match.get("kind") != "app":
                continue
            apps = match.get("apps") or []
            if not isinstance(apps, list):
                continue
            for a in apps:
                token = _safe_str(a, 64).lower()
                if token and token in low:
                    return state_name
    except Exception as e:
        log.warning("state match error: %s", type(e).__name__)
    return str(cfg.get("default_state") or "idle")


def _pick_line(lines: Any) -> str:
    if isinstance(lines, list) and lines:
        return _safe_str(random.choice(lines), 120)
    return ""


def snapshot(persona_id: str = "", foreground_app: str | None = None,
             idle_seconds: float | None = None, enabled: bool | None = None) -> dict[str, Any]:
    """Compute current state + action. Never raises. No LLM/DB side effects."""
    cfg = load_config()
    on = bool(cfg.get("enabled", False)) if enabled is None else bool(enabled)

    if foreground_app is None or idle_seconds is None:
        detected_app, detected_idle = get_foreground_idle()
        foreground_app = detected_app if foreground_app is None else foreground_app
        idle_seconds = detected_idle if idle_seconds is None else idle_seconds

    app = _safe_str(foreground_app, 64)
    try:
        idle = float(idle_seconds)
    except (TypeError, ValueError):
        idle = 1e9

    state = _match_state(cfg, app, idle)
    states = cfg.get("states") or {}
    spec = states.get(state) if isinstance(states, dict) else None
    actions_raw = spec.get("actions") if isinstance(spec, dict) else None
    actions = actions_raw if isinstance(actions_raw, list) else []

    # Error fallback: config broken / no actions / detection failed
    degraded = (not isinstance(spec, dict)) or (not actions) or (idle >= 1e8)
    if degraded:
        fb = cfg.get("fallback") or {}
        if fb.get("enabled", True):
            line = _pick_line(fb.get("lines")) or "嗯，我在。"
            actions = [{"type": "voice", "category": _safe_str(fb.get("category")) or "idle",
                        "lines": [line]}]
            state = "fallback"
        else:
            actions = []

    # Cooldown: suppress repeated actions for the same state
    emit = bool(actions) and on
    now = time.monotonic()
    if emit:
        last = _action_cooldown.get(state, 0.0)
        if now - last < float(cfg.get("cooldown_seconds", 90)):
            emit = False
    elif on:
        # record state entry even when suppressed so cooldown starts from entry time
        _action_cooldown.setdefault(state, now)
    if emit:
        _action_cooldown[state] = now

    # Build a simple, typed action payload. Pick exactly one line per voice action.
    out_actions: list[dict[str, Any]] = []
    for a in actions:
        if not isinstance(a, dict):
            continue
        kind = _safe_str(a.get("type"), 32)
        if kind == "voice":
            line = _pick_line(a.get("lines"))
            if line:
                out_actions.append({"type": "voice", "text": line,
                                    "category": _safe_str(a.get("category")) or "idle"})
        elif kind == "expression":
            expr = _safe_str(a.get("expression"), 32)
            if expr:
                out_actions.append({"type": "expression", "expression": expr})
        elif kind == "bubble":
            line = _pick_line(a.get("lines"))
            if line:
                out_actions.append({"type": "bubble", "text": line})

    return {
        "enabled": on,
        "state": state,
        "app": app,               # process name only; empty when unavailable
        "idle_seconds": round(idle, 1) if idle < 1e8 else -1,
        "degraded": degraded,
        "emit": emit,
        "actions": out_actions if emit else [],
        "config_version": os.path.getmtime(CONFIG_PATH) if os.path.exists(CONFIG_PATH) else 0,
        "persona_id": _safe_str(persona_id, 64) or config.DEFAULT_PERSONA,
    }
