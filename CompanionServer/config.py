"""CompanionServer 配置。

安全约定:
- 所有密钥只从环境变量或同目录 .env 读取，绝不写进源码。
- .env 已在 .gitignore 中排除，禁止提交。
- 环境变量优先级高于 .env。
"""
from __future__ import annotations

import os
from pathlib import Path

def _raw_env(name: str, default: str = "") -> str:
    return os.environ.get(name, default).strip()


# Packaged builds set COMPANION_BASE_DIR so that .env / data / personas live
# next to the exe and stay writable. Source checkouts keep the old behaviour.
BASE_DIR = Path(_raw_env("COMPANION_BASE_DIR") or Path(__file__).resolve().parent)
BASE_DIR = BASE_DIR.expanduser().resolve()


def _load_dotenv(path: Path) -> None:
    if not path.exists():
        return
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, _, value = line.partition("=")
        key, value = key.strip(), value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        if key and key not in os.environ:
            os.environ[key] = value


_load_dotenv(BASE_DIR / ".env")


def env(name: str, default: str = "") -> str:
    return os.environ.get(name, default).strip()


# ---- 本地服务（只监听回环地址）----
HOST = env("COMPANION_HOST", "127.0.0.1")
PORT = int(env("COMPANION_PORT", "8766"))
API_KEY = env("COMPANION_API_KEY", "")  # 本地调用鉴权，可选但建议设置

# ---- LLM 网关 ----
LLM_PROVIDER = env("LLM_PROVIDER", "mock").lower()  # 默认 mock，配好密钥再切
LLM_MODEL = env("LLM_MODEL", "")                    # 空则用 provider 默认模型
LLM_BASE_URL = env("LLM_BASE_URL", "")              # 覆盖 provider 默认地址
LLM_API_KEY = env("LLM_API_KEY", "")                # 通用覆盖，通常不用
LLM_TIMEOUT = float(env("LLM_TIMEOUT", "30"))
LLM_MAX_TOKENS = int(env("LLM_MAX_TOKENS", "512"))
LLM_TEMPERATURE = float(env("LLM_TEMPERATURE", "0.8"))
LLM_HISTORY_LIMIT = int(env("LLM_HISTORY_LIMIT", "20"))

# ---- 存储与人设 ----
DB_PATH = Path(env("COMPANION_DB_PATH", str(BASE_DIR / "data" / "companion.db")))
PERSONAS_DIR = Path(env("COMPANION_PERSONAS_DIR", str(BASE_DIR / "personas")))
DEFAULT_PERSONA = env("COMPANION_PERSONA_ID", "lazuli")

# ---- 触发策略 ----
IDLE_MINUTES = float(env("COMPANION_IDLE_MINUTES", "10"))
COOLDOWN_MINUTES = float(env("COMPANION_COOLDOWN_MINUTES", "30"))
QUIET_HOURS = env("COMPANION_QUIET_HOURS", "23:00-08:00")
DAILY_MAX_PROACTIVE = int(env("COMPANION_DAILY_MAX_PROACTIVE", "4"))
ALLOWED_APPS = [a for a in (x.strip() for x in env("COMPANION_ALLOWED_APPS").split(",")) if a]

# ---- 记忆压缩 ----
MEMORY_COMPACT_THRESHOLD = int(env("COMPANION_MEMORY_THRESHOLD", "40"))
MEMORY_KEEP_RECENT = int(env("COMPANION_MEMORY_KEEP_RECENT", "20"))
MEMORY_MAX_CHARS = int(env("COMPANION_MEMORY_MAX_CHARS", "2000"))


def runtime_snapshot() -> dict:
    return {
        "idle_minutes": IDLE_MINUTES,
        "cooldown_minutes": COOLDOWN_MINUTES,
        "quiet_hours": QUIET_HOURS,
        "daily_max_proactive": DAILY_MAX_PROACTIVE,
        "allowed_apps": list(ALLOWED_APPS),
        "memory_threshold": MEMORY_COMPACT_THRESHOLD,
        "memory_keep_recent": MEMORY_KEEP_RECENT,
        "persona_id": DEFAULT_PERSONA,
    }


def apply_runtime(d: dict) -> dict:
    """运行时覆盖触发/记忆参数（仅内存生效，重启回到 .env 值）。做类型与范围校验。"""
    global IDLE_MINUTES, COOLDOWN_MINUTES, QUIET_HOURS, DAILY_MAX_PROACTIVE
    global ALLOWED_APPS, MEMORY_COMPACT_THRESHOLD, MEMORY_KEEP_RECENT, DEFAULT_PERSONA
    if "idle_minutes" in d:
        IDLE_MINUTES = min(max(float(d["idle_minutes"]), 1.0), 1440.0)
    if "cooldown_minutes" in d:
        COOLDOWN_MINUTES = min(max(float(d["cooldown_minutes"]), 1.0), 1440.0)
    if "quiet_hours" in d:
        q = str(d["quiet_hours"]).strip()
        if q and "-" in q:
            QUIET_HOURS = q[:32]
    if "daily_max_proactive" in d:
        DAILY_MAX_PROACTIVE = min(max(int(d["daily_max_proactive"]), 0), 100)
    if "allowed_apps" in d:
        v = d["allowed_apps"]
        if isinstance(v, str):
            v = v.split(",")
        ALLOWED_APPS = [str(x).strip() for x in v if str(x).strip()][:50]
    if "memory_threshold" in d:
        MEMORY_COMPACT_THRESHOLD = min(max(int(d["memory_threshold"]), 10), 1000)
    if "memory_keep_recent" in d:
        MEMORY_KEEP_RECENT = min(max(int(d["memory_keep_recent"]), 4), 500)
    if "persona_id" in d:
        DEFAULT_PERSONA = str(d["persona_id"])[:64] or "lazuli"
    return runtime_snapshot()


# ---- LLM 密钥配置（仅本地写入 .env，绝不回显）----

ENV_PATH = BASE_DIR / ".env"


def llm_config_snapshot() -> dict:
    """给 UI 的非敏感快照：没有任何密钥值，只有是否已配置。"""
    return {
        "provider": LLM_PROVIDER,
        "model": LLM_MODEL,
        "base_url": LLM_BASE_URL,
        "base_url_configured": bool(LLM_BASE_URL),
    }


def _write_env_pairs(updates: dict[str, str]) -> None:
    """原子更新 .env 中指定键；注释与其他键原样保留。"""
    lines = ENV_PATH.read_text(encoding="utf-8").splitlines() if ENV_PATH.exists() else []
    seen: set[str] = set()
    out: list[str] = []
    for line in lines:
        stripped = line.strip()
        if stripped and not stripped.startswith("#") and "=" in stripped:
            k = stripped.split("=", 1)[0].strip()
            if k in updates:
                out.append(f"{k}={updates[k]}")
                seen.add(k)
                continue
        out.append(line)
    for k, v in updates.items():
        if k not in seen:
            out.append(f"{k}={v}")
    tmp = BASE_DIR / ".env.tmp"
    tmp.write_text("\n".join(out) + "\n", encoding="utf-8")
    tmp.replace(ENV_PATH)


def apply_llm_config(
    provider: str,
    model: str,
    api_key: str,
    base_url: str,
    key_env: str,
) -> dict:
    """运行时热生效 + 持久化到 .env。api_key 留空表示保持原密钥不变。"""
    global LLM_PROVIDER, LLM_MODEL, LLM_BASE_URL, LLM_API_KEY

    provider = provider.strip().lower()[:64]
    model = model.strip()[:128]
    base_url = base_url.strip()[:256]
    api_key = api_key.strip()

    LLM_PROVIDER = provider
    LLM_MODEL = model
    LLM_BASE_URL = base_url

    updates: dict[str, str] = {
        "LLM_PROVIDER": provider,
        "LLM_MODEL": model,
        "LLM_BASE_URL": base_url,
    }

    if key_env:
        # 云端厂商：密钥写到它专属的环境变量，llm._resolve 从 os.getenv 读，立即生效
        if api_key:
            os.environ[key_env] = api_key
        updates[key_env] = api_key or os.environ.get(key_env, "").strip()
    else:
        # custom / 本地模型：custom 走 LLM_API_KEY 通用变量
        if api_key:
            LLM_API_KEY = api_key
            os.environ["LLM_API_KEY"] = api_key
        updates["LLM_API_KEY"] = api_key or LLM_API_KEY

    _write_env_pairs(updates)
    return llm_config_snapshot()
