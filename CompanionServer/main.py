"""CompanionServer 入口。

启动: python main.py
默认只监听 127.0.0.1，Unity 只连本地，所有外部模型调用经本服务单一出口。
"""
from __future__ import annotations

import asyncio
import logging
import threading
import uuid
from typing import Any

from fastapi import FastAPI, File, Header, HTTPException, Query, UploadFile
from fastapi.responses import JSONResponse

import app_search
import appclassifier
import app_motions
import asr
import config
import context as context_mod
import idle_llm
import llm
import memory as memory_mod
import persona as persona_mod
import state_engine
import store
import trigger
import voice_control
import voice_interactions
import voice_io

logging.basicConfig(level=logging.INFO, format="%(asctime)s [%(levelname)s] %(message)s")
log = logging.getLogger("companion")

app = FastAPI(title="MateEngine Companion Server", version="1.0")


@app.on_event("startup")
async def _startup() -> None:
    store.init_db()
    # 后台预热应用索引（Get-StartApps 约 0.6-2 秒），避免第一条语音指令等太久
    threading.Thread(target=app_search.refresh, kwargs={"force": True}, daemon=True).start()
    # 后台预热语音模型（small 首次加载 4-5 秒）
    threading.Thread(target=asr.warmup, daemon=True).start()
    log.info("CompanionServer ready host=%s port=%s provider=%s", config.HOST, config.PORT, config.LLM_PROVIDER)


def _auth(x_api_key: str | None) -> None:
    if config.API_KEY and x_api_key != config.API_KEY:
        raise HTTPException(status_code=401, detail="invalid api key")


def _ensure_session(session_id: str, persona_id: str) -> None:
    if not store.session_exists(session_id):
        store.create_session(session_id, persona_id)


async def _generate_and_store(
    session_id: str,
    persona_id: str,
    user_text: str,
    app_ctx: dict[str, Any] | None,
    proactive: bool,
    source: str,
) -> dict[str, Any]:
    messages, _ = context_mod.build_messages(session_id, persona_id, user_text, app_ctx, proactive)
    try:
        result = await llm.generate(messages)
    except llm.LLMError as e:
        # 错误已脱敏，不含密钥；给本地兜底，不把异常细节抛给客户端
        log.warning("llm fallback: %s", e)
        p = persona_mod.load(persona_id)
        fallback = (p.get("idle_lines") or ["我在哦。"])[0] if proactive else "抱歉，我这边暂时没能想好怎么回答，稍后再说可以吗？"
        if not proactive and llm.missing_key():
            fallback = f"还没有配置 {config.LLM_PROVIDER} 的 API 密钥，请在「密钥」页填写并保存。"
        result = {"text": fallback, "provider": "fallback", "model": "-", "elapsed_ms": 0,
                  "prompt_tokens": 0, "completion_tokens": 0}
    reply = result["text"]
    if user_text:
        store.append_message(session_id, "user", user_text, "user", app_ctx)
    store.append_message(session_id, "assistant", reply, source, app_ctx)

    # 达到阈值自动压缩长期记忆；失败不影响本轮回复
    compact_info = await memory_mod.compact(session_id, persona_id)
    return {
        "reply": reply,
        "session_id": session_id,
        "persona_id": persona_id,
        "source": source,
        "provider": result["provider"],
        "model": result["model"],
        "elapsed_ms": result["elapsed_ms"],
        "memory_compacted": compact_info.get("compacted", False),
    }


@app.get("/health")
async def health():
    return {"status": "ok", "provider": config.LLM_PROVIDER, "db": str(config.DB_PATH.name)}


@app.get("/api/config")
async def api_config(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    # 只回传非敏感元数据，绝不回传密钥本身
    return {
        "provider": config.LLM_PROVIDER,
        "model": config.LLM_MODEL or llm.PROVIDER_PRESETS.get(config.LLM_PROVIDER, ("", "", ""))[1],
        "providers": llm.describe_providers(),
        "persona": config.DEFAULT_PERSONA,
        "idle_minutes": config.IDLE_MINUTES,
        "cooldown_minutes": config.COOLDOWN_MINUTES,
        "quiet_hours": config.QUIET_HOURS,
    }


@app.get("/api/llm")
async def api_llm_get(x_api_key: str | None = Header(None)):
    """模型配置状态。只回传元数据与 key_configured，绝不回传密钥值。"""
    _auth(x_api_key)
    providers = llm.describe_providers()
    snap = config.llm_config_snapshot()
    snap["key_configured"] = next(
        (p["key_configured"] for p in providers if p["id"] == snap["provider"]), True
    )
    snap["providers"] = providers
    return snap


@app.post("/api/llm")
async def api_llm_update(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """保存模型配置。密钥经本地回环传入，由服务端写入 .env 后热生效。"""
    _auth(x_api_key)
    provider = str(payload.get("provider") or "").strip().lower()
    if provider not in llm.PROVIDER_PRESETS:
        raise HTTPException(status_code=400, detail="unsupported provider")
    _, _, key_env = llm.PROVIDER_PRESETS[provider]
    result = config.apply_llm_config(
        provider=provider,
        model=str(payload.get("model") or ""),
        api_key=str(payload.get("api_key") or ""),
        base_url=str(payload.get("base_url") or ""),
        key_env=key_env,
    )
    log.info("llm config updated provider=%s model=%s", provider, result.get("model") or "-")
    return result


@app.post("/api/llm/test")
async def api_llm_test(payload: dict[str, Any] | None = None, x_api_key: str | None = Header(None)):
    """连通性自检，结果已脱敏。"""
    _auth(x_api_key)
    provider = str((payload or {}).get("provider") or "").strip().lower() or None
    return await llm.test_connection(provider)


@app.post("/api/app/classify")
async def api_app_classify(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """新启动 App 分类。只接收进程名，不接收窗口标题或任何屏幕内容。

    返回 category + 符合人设的反应短句。异常已在 appclassifier 内降级，不改变桌宠主链路。
    """
    _auth(x_api_key)
    name = appclassifier.sanitize(payload.get("app_name", ""))
    if not name:
        raise HTTPException(status_code=400, detail="app_name required")
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    result = await appclassifier.classify(name, persona_id)
    log.info("app classified name=%s category=%s source=%s cached=%s",
             result["app_name"], result["category"], result["source"], result["cached"])
    return result


@app.get("/api/app/classify/cache")
async def api_app_classify_cache(x_api_key: str | None = Header(None)):
    """分类缓存状态（只回数量与类型名，不回传用户应用名）。"""
    _auth(x_api_key)
    cats: dict[str, int] = {}
    for item in appclassifier._cache.values():
        cats[item["category"]] = cats.get(item["category"], 0) + 1
    return {"entries": len(appclassifier._cache), "by_category": cats}


@app.get("/api/settings")
async def api_settings(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return config.runtime_snapshot()


@app.post("/api/settings")
async def api_settings_update(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return config.apply_runtime(payload)


@app.post("/api/memory/compact")
async def api_memory_compact(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    sid = str(payload.get("session_id") or "")
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    if not sid:
        raise HTTPException(status_code=400, detail="session_id required")
    return await memory_mod.compact(sid, persona_id, force=bool(payload.get("force")))


@app.get("/api/memory")
async def api_memory(persona_id: str = Query(...), x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return {"persona_id": persona_id, "summary": store.get_memory(persona_id)}


@app.get("/api/personas")
async def api_personas(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return {"personas": persona_mod.list_all()}


@app.get("/api/persona/detail")
async def api_persona_detail(persona_id: str = Query(...), x_api_key: str | None = Header(None)):
    """读取人设可编辑字段。"""
    _auth(x_api_key)
    return persona_mod.editable_view(persona_id)


@app.post("/api/persona/save")
async def api_persona_save(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """保存人设编辑，写盘后立即生效（load 每次读文件，无需重启）。"""
    _auth(x_api_key)
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    try:
        view = persona_mod.save_edit(persona_id, payload)
    except ValueError as e:
        raise HTTPException(status_code=400, detail=str(e))
    log.info("persona saved id=%s name=%s", persona_id, view["name"])
    return {"ok": True, "persona": view, "effective": True}


@app.post("/api/persona/reset")
async def api_persona_reset(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """恢复默认人设。"""
    _auth(x_api_key)
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    view = persona_mod.reset_default(persona_id)
    log.info("persona reset id=%s", persona_id)
    return {"ok": True, "persona": view, "effective": True}


@app.post("/api/session")
async def api_session(persona_id: str = Query(...), x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    sid = str(uuid.uuid4())
    store.create_session(sid, persona_id)
    return {"session_id": sid, "persona_id": persona_id}


@app.post("/api/chat")
async def api_chat(
    payload: dict[str, Any],
    x_api_key: str | None = Header(None),
):
    _auth(x_api_key)
    sid = str(payload.get("session_id") or "")
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    text = str(payload.get("text") or "").strip()
    app_ctx = payload.get("app_ctx") or {}
    if not sid:
        raise HTTPException(status_code=400, detail="session_id required")
    if not text:
        raise HTTPException(status_code=400, detail="text required")
    _ensure_session(sid, persona_id)
    return await _generate_and_store(sid, persona_id, text, app_ctx, False, "reply")


@app.post("/api/proactive")
async def api_proactive(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """主动触发。由 Unity 定时调用，服务端 gate 决定是否真的开口。"""
    _auth(x_api_key)
    sid = str(payload.get("session_id") or "")
    persona_id = str(payload.get("persona_id") or config.DEFAULT_PERSONA)
    reason = str(payload.get("reason") or "idle")
    app_ctx = payload.get("app_ctx") or {}
    if not sid:
        raise HTTPException(status_code=400, detail="session_id required")
    _ensure_session(sid, persona_id)

    if reason == "idle":
        ok, why = trigger.check_idle(sid)
    elif reason == "app_event":
        ok, why = trigger.check_app_event(
            str(app_ctx.get("app_name", "")), str(app_ctx.get("kind", "")), sid
        )
    else:
        ok, why = False, "unknown_reason"

    if not ok:
        return JSONResponse({"fired": False, "reason": why})
    result = await _generate_and_store(sid, persona_id, "", app_ctx, True, "proactive")
    key = sid if reason == "idle" else f"{app_ctx.get('kind','')}:{app_ctx.get('app_name','')}"
    trigger.fire(reason, key)
    return JSONResponse({"fired": True, "reason": "ok", **result})


@app.get("/api/state")
async def api_state(
    persona_id: str = Query(config.DEFAULT_PERSONA),
    x_api_key: str | None = Header(None),
):
    """当前用户状态 + 应执行的动作。纯本地检测，不调 LLM、不写历史、不消耗 Key。"""
    _auth(x_api_key)
    return state_engine.snapshot(persona_id)


@app.get("/api/state/config")
async def api_state_config_get(x_api_key: str | None = Header(None)):
    """读取状态-动作映射配置（不含任何密钥或用户隐私数据）。"""
    _auth(x_api_key)
    return state_engine.load_config()


@app.post("/api/state/config")
async def api_state_config_set(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """热更新映射配置，写盘后立即生效，无需重启服务。"""
    _auth(x_api_key)
    try:
        return state_engine.save_config(payload)
    except Exception as e:
        raise HTTPException(status_code=400, detail="invalid config: %s" % type(e).__name__)


@app.post("/api/state/report")
async def api_state_report(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """接收客户端上报的状态采样（app / idle_seconds），返回动作。便于在非 Windows 上复用。"""
    _auth(x_api_key)
    return state_engine.snapshot(
        persona_id=str(payload.get("persona_id") or config.DEFAULT_PERSONA),
        foreground_app=str(payload.get("app") or ""),
        idle_seconds=float(payload.get("idle_seconds") or 0),
        enabled=bool(payload.get("enabled", True)) if "enabled" in payload else None,
    )


@app.get("/api/tap/lines")
async def api_tap_lines(
    persona_id: str = Query(config.DEFAULT_PERSONA),
    x_api_key: str | None = Header(None),
):
    """点击角色本体时的短台词列表。纯本地随机取句，不调用 LLM、不写历史、不消耗 Key。"""
    _auth(x_api_key)
    p = persona_mod.load(persona_id)
    return {"persona_id": persona_id, "lines": persona_mod.tap_lines(p)}


@app.get("/api/voice/map")
async def api_voice_map(x_api_key: str | None = Header(None)):
    """部位几何 + App 分组 + 待机节奏。Unity 启动时取一次，用于命中判定。"""
    _auth(x_api_key)
    return voice_interactions.map_view()


@app.get("/api/touch/line")
async def api_touch_line(
    persona_id: str = Query(config.DEFAULT_PERSONA),
    part: str = Query("body"),
    app: str = Query(""),
    x_api_key: str | None = Header(None),
):
    """点击某个部位的台词。纯本地随机取句，不调 LLM、不写历史、不消耗 Key。"""
    _auth(x_api_key)
    return voice_interactions.pick_touch(persona_id, part, app)


@app.get("/api/idle/line")
async def api_idle_line(
    persona_id: str = Query(config.DEFAULT_PERSONA),
    app: str = Query(""),
    category: str = Query(""),
    idle_seconds: float | None = Query(None),
    generate: bool = Query(False),
    x_api_key: str | None = Header(None),
):
    """待机语音。app 留空时服务端自行探测前台进程名（仅进程名，不读标题/内容）。

    generate=true 时优先用大模型按人设现场生成一句（有预算守卫），
    生成失败或超预算自动回落到台词池——接口永远有话说。
    节奏守卫（最短间隔 / 每小时上限 / 静默时段）不通过时返回 fired=false。
    """
    _auth(x_api_key)
    app_name = app
    if not app_name:
        try:
            app_name, detected_idle = state_engine.get_foreground_idle()
            if idle_seconds is None and detected_idle < 1e8:
                idle_seconds = detected_idle
        except Exception:
            app_name = ""
    result = voice_interactions.pick_idle(persona_id, app_name, category, idle_seconds)
    if generate and result.get("fired"):
        text = await idle_llm.generate(persona_id, str(result.get("app_state") or ""), "idle")
        if text:
            result["text"] = text
            result["source"] = "llm"
    return result


@app.get("/api/motion/current")
async def api_motion_current(
    app: str = Query(""),
    x_api_key: str | None = Header(None),
):
    """当前 App -> 角色动作预设。只读进程名，返回坐姿/说话/跳舞/道具与占位标记。"""
    _auth(x_api_key)
    return app_motions.current(app)


@app.get("/api/motion/config")
async def api_motion_config_get(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return app_motions.public_config()


@app.post("/api/motion/config")
async def api_motion_config_set(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """热更新轮询/保持时长（预设请直接改 app_motions.json，避免结构被写坏）。"""
    _auth(x_api_key)
    try:
        return app_motions.save_config(payload)
    except ValueError as e:
        raise HTTPException(status_code=400, detail=str(e))


@app.get("/api/idle/config")
async def api_idle_config_get(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return voice_interactions.idle_config()


@app.post("/api/idle/config")
async def api_idle_config_set(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """热更新待机语音节奏，写盘后当前进程立即生效。"""
    _auth(x_api_key)
    try:
        return voice_interactions.save_idle_config(payload)
    except ValueError as e:
        raise HTTPException(status_code=400, detail=str(e))


@app.get("/api/voice/control/settings")
async def api_voice_control_settings(x_api_key: str | None = Header(None)):
    """语音控制配置视图：唤醒词 / 位置 / 应用登记。不含任何密钥。"""
    _auth(x_api_key)
    return voice_control.public_view()


@app.post("/api/voice/control/settings")
async def api_voice_control_settings_set(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """保存唤醒词 / 位置 / 应用登记 / 查询方式（写盘后立即生效）。"""
    _auth(x_api_key)
    try:
        return await asyncio.to_thread(voice_io.save_settings, payload)
    except ValueError as e:
        raise HTTPException(status_code=400, detail=str(e))


@app.get("/api/voice/control/status")
async def api_voice_control_status(x_api_key: str | None = Header(None)):
    """语音控制状态：识别是否可用、唤醒词/位置是否已配置、上一次指令结果。"""
    _auth(x_api_key)
    return {"asr": asr.status(), "control": voice_control.status()}


@app.get("/api/voice/control/apps")
async def api_voice_control_apps(x_api_key: str | None = Header(None)):
    """系统应用索引状态（数量 / 上次刷新 / 少量示例名）。"""
    _auth(x_api_key)
    return app_search.status()


@app.post("/api/voice/control/apps/refresh")
async def api_voice_control_apps_refresh(x_api_key: str | None = Header(None)):
    """强制重建应用索引（装了新软件后可以调一次）。"""
    _auth(x_api_key)
    count = await asyncio.to_thread(app_search.refresh, True)
    return {"count": count, **app_search.status()}


@app.post("/api/voice/io/test")
async def api_voice_io_test(file: UploadFile = File(...), x_api_key: str | None = Header(None)):
    """上传一段 WAV 走完整链路（KWS→SenseVoice→执行），用于无麦克风验证。"""
    _auth(x_api_key)
    data = await file.read()
    if not data:
        raise HTTPException(status_code=400, detail="empty audio")
    return await asyncio.to_thread(voice_io.process_wav, data)


@app.post("/api/voice/io/start")
async def api_voice_io_start(payload: dict[str, Any] | None = None, x_api_key: str | None = Header(None)):
    """开始服务端语音监听（KWS + SenseVoice）。可在 body 里指定 device。"""
    _auth(x_api_key)
    device = None
    if isinstance(payload, dict) and payload.get("device") is not None:
        device = str(payload.get("device"))
    pid = (payload or {}).get("client_pid")
    if pid is not None and (type(pid) is not int or not 0 < pid <= 0xffffffff):
        raise HTTPException(status_code=400, detail="无效的客户端进程号")
    try:
        return await asyncio.to_thread(voice_io.start_for_client, device, pid)
    except (OSError, ValueError) as exc:
        raise HTTPException(status_code=400, detail="无法启动监听，请检查客户端及设备") from exc


@app.post("/api/voice/io/stop")
async def api_voice_io_stop(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return voice_io.stop()


@app.get("/api/voice/io/caption")
async def api_voice_caption(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return voice_io.caption()


@app.get("/api/voice/io/status")
async def api_voice_io_status(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return voice_io.status()


@app.post("/api/voice/control/command")
async def api_voice_control_command(payload: dict[str, Any], x_api_key: str | None = Header(None)):
    """把一句识别文本变成动作：打开应用（系统应用索引匹配）/ 查询信息（大模型）。"""
    _auth(x_api_key)
    text = str(payload.get("text") or "").strip()
    if not text:
        raise HTTPException(status_code=400, detail="text required")
    return await voice_control.handle(text)


@app.post("/api/voice/control/stt")
async def api_voice_control_stt(file: UploadFile = File(...), x_api_key: str | None = Header(None)):
    """WAV -> 文本（本地 faster-whisper）。识别不可用时返回 503 与安装提示。"""
    _auth(x_api_key)
    data = await file.read()
    if not data:
        raise HTTPException(status_code=400, detail="empty audio")
    if len(data) > 12 * 1024 * 1024:
        raise HTTPException(status_code=413, detail="audio too large")
    # 静音/极短音频直接拒识：whisper 在静音上会凭提示词"编"出一句完整指令，
    # 这也是「没说话却一直执行」的根因之一。
    duration, rms = asr.audio_stats(data)
    if duration >= 0 and (duration < 0.45 or rms < 0.004):
        return {"text": "", "reason": "too_quiet", "duration": round(duration, 2)}
    try:
        hint, hot = voice_control.asr_hint()
        text = await asyncio.to_thread(asr.transcribe, data, hint, hot)
    except asr.AsrUnavailable as e:
        return JSONResponse(
            {"error": "asr_unavailable", "detail": str(e),
             "hint": "在 CompanionServer 用的 Python 里执行 pip install faster-whisper"},
            status_code=503,
        )
    return {"text": text}


@app.get("/api/voice/stats")
async def api_voice_stats(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return voice_interactions.stats()


@app.get("/api/history")
async def api_history(
    session_id: str = Query(...),
    limit: int = Query(100),
    x_api_key: str | None = Header(None),
):
    _auth(x_api_key)
    return {"messages": store.history(session_id, min(max(limit, 1), 500))}


@app.delete("/api/history")
async def api_clear_history(
    session_id: str = Query(...),
    x_api_key: str | None = Header(None),
):
    _auth(x_api_key)
    n = store.clear_messages(session_id)
    return {"deleted": n}


@app.get("/api/sessions")
async def api_sessions(x_api_key: str | None = Header(None)):
    _auth(x_api_key)
    return {"sessions": store.list_sessions()}


if __name__ == "__main__":
    import uvicorn

    uvicorn.run(app, host=config.HOST, port=config.PORT, log_level="info")
