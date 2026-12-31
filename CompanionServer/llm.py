"""多厂商 LLM 网关：唯一出网口。

安全约定（硬规则）:
- 密钥只从环境变量读取，永不写进源码、配置接口、日志或返回体。
- 所有厂商统一走 OpenAI 兼容 /chat/completions，密钥放 Header，不放 URL。
- 异常与日志脱敏：不打印请求体、Header、密钥或上游原始错误体。
- Unity 只调本地 /api/chat，永不直连外部 API。

切换模型：改环境变量 LLM_PROVIDER + 对应厂商的 *_API_KEY，重启服务即可。
自定义 OpenAI 兼容端点：LLM_PROVIDER=custom + LLM_BASE_URL + LLM_API_KEY。
"""
from __future__ import annotations

import asyncio
import json
import logging
import os
import time
from typing import Any

import httpx

import config

log = logging.getLogger("companion.llm")

# provider -> (base_url, 默认模型, 密钥环境变量名)
# 全部为 OpenAI 兼容端点；密钥变量名可由环境变量 OVERRIDE。
PROVIDER_PRESETS: dict[str, tuple[str, str, str]] = {
    "mock": ("", "mock", ""),                                                    # 本地测试，不出网
    "deepseek": ("https://api.deepseek.com/v1", "deepseek-chat", "DEEPSEEK_API_KEY"),
    "dashscope": ("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", "DASHSCOPE_API_KEY"),
    "qwen": ("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", "DASHSCOPE_API_KEY"),
    "zhipu": ("https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", "ZHIPU_API_KEY"),
    "moonshot": ("https://api.moonshot.cn/v1", "moonshot-v1-8k", "MOONSHOT_API_KEY"),
    "ark": ("https://ark.cn-beijing.volces.com/api/v3", "doubao-pro-32k", "ARK_API_KEY"),
    "doubao": ("https://ark.cn-beijing.volces.com/api/v3", "doubao-pro-32k", "ARK_API_KEY"),
    "minimax": ("https://api.minimaxi.chat/v1", "MiniMax-Text-01", "MINIMAX_API_KEY"),
    "qianfan": ("https://qianfan.baidubce.com/v2", "ERNIE-Speed-128K", "QIANFAN_API_KEY"),
    "siliconflow": ("https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct", "SILICONFLOW_API_KEY"),
    "ollama": ("http://127.0.0.1:11434/v1", "qwen2.5:7b", ""),                    # 本地模型，无需密钥
    "lmstudio": ("http://127.0.0.1:1234/v1", "local-model", ""),                  # 本地模型，无需密钥
    "custom": ("", "", "LLM_API_KEY"),                                           # 用户自带 OpenAI 兼容端点
}


class LLMError(RuntimeError):
    """对外只暴露脱敏后的错误类型，不含密钥或上游原文。"""


def missing_key(provider: str | None = None) -> bool:
    pid = (provider or config.LLM_PROVIDER).strip().lower()
    if pid not in PROVIDER_PRESETS or pid in {"mock", "ollama", "lmstudio"}:
        return False
    base, _, key_env = PROVIDER_PRESETS[pid]
    if (config.LLM_BASE_URL or base).startswith("http://127.0.0.1"):
        return False
    return not (config.LLM_API_KEY if pid == "custom" else os.getenv(key_env, "")).strip()


def describe_providers() -> list[dict[str, str]]:
    """给 /api/config 用：只回传元数据，不回传任何密钥或密钥是否存在之外的信息。"""
    return [
        {
            "id": pid,
            "name": pid,
            "default_model": model,
            "key_configured": not missing_key(pid),
        }
        for pid, (_, model, key_env) in PROVIDER_PRESETS.items()
    ]


def _resolve(provider: str) -> tuple[str, str, str]:
    pid = (provider or config.LLM_PROVIDER).strip().lower()
    if pid not in PROVIDER_PRESETS:
        raise LLMError(f"unsupported provider: {pid}")
    base, default_model, key_env = PROVIDER_PRESETS[pid]
    if config.LLM_BASE_URL:
        base = config.LLM_BASE_URL.rstrip("/")
    if not base and pid != "mock":
        raise LLMError("custom provider requires LLM_BASE_URL")
    model = config.LLM_MODEL or default_model
    if not model:
        raise LLMError("custom provider requires LLM_MODEL")
    key = ""
    if pid == "custom":
        key = config.LLM_API_KEY
    elif key_env:
        key = os.getenv(key_env, "").strip()
    # 本地模型允许无密钥；云端模型缺密钥直接拒绝，且不回显任何值
    if not key and not (pid in {"mock", "ollama", "lmstudio"} or base.startswith("http://127.0.0.1")):
        raise LLMError(f"missing api key for provider {pid} (set env {key_env})")
    return base, model, key


def _mock_reply(messages: list[dict[str, str]]) -> str:
    last = ""
    for m in reversed(messages):
        if m.get("role") == "user":
            last = m.get("content", "")
            break
    return f"[mock] 收到：{last[:60]}"


async def _call_openai_compatible(
    base: str, model: str, key: str, messages: list[dict[str, str]]
) -> tuple[str, dict[str, Any]]:
    headers = {"Content-Type": "application/json"}
    if key:
        headers["Authorization"] = f"Bearer {key}"
    payload: dict[str, Any] = {
        "model": model,
        "messages": messages,
        "temperature": config.LLM_TEMPERATURE,
        "max_tokens": config.LLM_MAX_TOKENS,
        "stream": False,
    }
    timeout = httpx.Timeout(config.LLM_TIMEOUT, connect=10.0)
    last_err: Exception | None = None
    for attempt in range(2):  # 仅对超时/网络抖动重试一次；业务错误不重试
        try:
            async with httpx.AsyncClient(timeout=timeout) as client:
                resp = await client.post(f"{base}/chat/completions", headers=headers, json=payload)
            if resp.status_code >= 400:
                # 不回显上游响应体（可能含密钥片段或账户信息）
                raise LLMError(f"upstream http {resp.status_code}")
            data = resp.json()
            text = (data.get("choices") or [{}])[0].get("message", {}).get("content", "")
            if not text:
                raise LLMError("empty upstream content")
            usage = data.get("usage") or {}
            return str(text).strip(), {
                "prompt_tokens": usage.get("prompt_tokens", 0),
                "completion_tokens": usage.get("completion_tokens", 0),
            }
        except httpx.TimeoutException as e:
            last_err = e
            if attempt == 0:
                await asyncio.sleep(0.5)
                continue
            raise LLMError("upstream timeout")
        except httpx.HTTPError:
            raise LLMError("upstream network error")
        except (ValueError, KeyError, IndexError):
            raise LLMError("malformed upstream response")
    raise LLMError(f"upstream error: {type(last_err).__name__ if last_err else 'unknown'}")


async def generate(messages: list[dict[str, str]], provider: str | None = None) -> dict[str, Any]:
    """生成回复。返回 {text, provider, model, elapsed_ms, prompt_tokens, completion_tokens}。"""
    base, model, key = _resolve(provider or config.LLM_PROVIDER)
    pid = (provider or config.LLM_PROVIDER).strip().lower()
    started = time.perf_counter()
    if pid == "mock":
        text, usage = _mock_reply(messages), {"prompt_tokens": 0, "completion_tokens": 0}
    else:
        text, usage = await _call_openai_compatible(base, model, key, messages)
    elapsed = int((time.perf_counter() - started) * 1000)
    # 日志只记元数据，绝不记 messages / key / 响应体
    log.info("llm ok provider=%s model=%s elapsed=%dms pt=%s ct=%s", pid, model, elapsed,
             usage.get("prompt_tokens"), usage.get("completion_tokens"))
    return {
        "text": text,
        "provider": pid,
        "model": model,
        "elapsed_ms": elapsed,
        **usage,
    }


def _first_phrase(text):
    letters = 0
    for i, ch in enumerate(text):
        letters += ch.isalnum()
        if (letters >= 3 and ch in "。！？!?；;\n") or (letters >= 12 and ch in "，,"):
            return text[:i + 1].strip()
    return ""


async def generate_voice(messages, max_chars, on_first):
    """Only microphone chat may start playback before the full answer arrives."""
    pid = config.LLM_PROVIDER.strip().lower()
    if pid == "mock":
        return await generate(messages)
    base, model, key = _resolve(pid)
    headers = {"Authorization": f"Bearer {key}"} if key else {}
    payload = dict(model=model, messages=messages, stream=True,
                   temperature=config.LLM_TEMPERATURE, max_tokens=config.LLM_MAX_TOKENS)
    text = ""
    sent = False
    try:
        async with httpx.AsyncClient(timeout=httpx.Timeout(config.LLM_TIMEOUT, connect=10)) as client:
            async with client.stream("POST", f"{base}/chat/completions",
                                     headers=headers, json=payload) as r:
                if r.status_code not in (400, 404, 405, 422):
                    r.raise_for_status()
                    if "application/json" in r.headers.get("content-type", ""):
                        await r.aread()
                        text = r.json()["choices"][0]["message"]["content"] or ""
                    else:
                        async for line in r.aiter_lines():
                            if not line.startswith("data:"):
                                continue
                            data = line[5:].strip()
                            if data == "[DONE]":
                                break
                            if not data:
                                continue
                            choices = json.loads(data).get("choices")
                            if not choices:
                                continue
                            choice = choices[0]
                            delta = choice.get("delta") or choice.get("message") or {}
                            text = (text + (delta.get("content") or "")).lstrip()[:max_chars]
                            if len(text) >= max_chars or choice.get("finish_reason"):
                                break
                            if not sent:
                                phrase = _first_phrase(text)
                                if phrase:
                                    on_first(phrase)
                                    sent = True
    except (httpx.HTTPError, ValueError, KeyError, IndexError, TypeError) as exc:
        if not sent:
            raise
        log.warning("voice stream interrupted: %s", type(exc).__name__)
    if not text.strip():
        return await generate(messages)
    return {"text": text.strip()[:max_chars], "provider": pid}


async def test_connection(provider: str | None = None) -> dict[str, Any]:
    """连通性自检。只回传脱敏结果，不回显密钥、请求体或上游原文。"""
    if missing_key(provider):
        return {"ok": False, "message": "尚未配置 API 密钥，请填写并保存。"}
    try:
        base, model, key = _resolve(provider or config.LLM_PROVIDER)
    except LLMError as e:
        return {"ok": False, "message": str(e)}

    pid = (provider or config.LLM_PROVIDER).strip().lower()
    if pid == "mock":
        return {"ok": True, "message": "mock 模式：本地模拟，未出网", "model": model}

    probe = [{"role": "user", "content": "请只回复两个字：正常"}]
    try:
        text, _ = await _call_openai_compatible(base, model, key, probe)
        return {"ok": bool(text), "message": "连接成功，模型已响应" if text else "上游返回空内容", "model": model}
    except LLMError as e:
        return {"ok": False, "message": str(e)}
