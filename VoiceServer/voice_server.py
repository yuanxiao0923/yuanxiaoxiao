"""
MateEngine 本地语音服务
======================
为 Unity 桌宠提供 STT / TTS / 唤醒词 三个 HTTP 接口。
后端可插拔：默认 dummy(静音占位)，配置好后切到 gpt-sovits / fish-speech。

启动:
    python voice_server.py

环境变量(可选):
    VOICE_STT_BACKEND   faster_whisper | dummy        (默认 faster_whisper)
    VOICE_TTS_BACKEND   dummy | gpt_sovits | fish_speech (默认 dummy)
    VOICE_STT_MODEL     base / small / medium          (默认 base)
    VOICE_DEVICE        cpu | cuda                     (默认 cpu, AMD 卡只能 cpu)
    VOICE_GPTSOVITS_URL GPT-SoVITS API 地址            (默认 http://127.0.0.1:9880)
    VOICE_FISHSPEECH_URL Fish-Speech API 地址          (默认 http://127.0.0.1:8080)
    VOICE_HOST / VOICE_PORT                            (默认 127.0.0.1:8765)
    VOICE_API_KEY       可选，设置后请求头需带 X-API-Key
"""

import io
import os
import wave
import struct
import asyncio
import logging
from typing import Optional

# HuggingFace 在国内常被墙：默认走 hf-mirror 镜像，可用 HF_ENDPOINT 覆盖
os.environ.setdefault("HF_ENDPOINT", "https://hf-mirror.com")

import numpy as np
from fastapi import FastAPI, UploadFile, File, Form, Header, HTTPException
from fastapi.responses import Response, JSONResponse
import uvicorn

logging.basicConfig(level=logging.INFO, format="%(asctime)s [%(levelname)s] %(message)s")
log = logging.getLogger("voice")

# ---------------- 配置 ----------------
STT_BACKEND = os.getenv("VOICE_STT_BACKEND", "faster_whisper").lower()
TTS_BACKEND = os.getenv("VOICE_TTS_BACKEND", "dummy").lower()
STT_MODEL = os.getenv("VOICE_STT_MODEL", "base")
# 本地模型目录（推荐）：设置后直接用本地路径加载，完全绕过 HuggingFace 网络请求
STT_MODEL_DIR = os.getenv("VOICE_STT_MODEL_DIR", "").strip()
DEVICE = os.getenv("VOICE_DEVICE", "cpu")
GPTSOVITS_URL = os.getenv("VOICE_GPTSOVITS_URL", "http://127.0.0.1:9880").rstrip("/")
FISHSPEECH_URL = os.getenv("VOICE_FISHSPEECH_URL", "http://127.0.0.1:8080").rstrip("/")
HOST = os.getenv("VOICE_HOST", "127.0.0.1")
PORT = int(os.getenv("VOICE_PORT", "8765"))
API_KEY = os.getenv("VOICE_API_KEY", "")

# 唤醒词(逗号分隔)，命中任意一个即视为唤醒
WAKE_WORDS = [w.strip() for w in os.getenv("VOICE_WAKE_WORDS", "小伴,桌宠,你好呀").split(",") if w.strip()]

app = FastAPI(title="MateEngine Voice Bridge", version="1.0")


# ---------------- 鉴权 ----------------
def check_auth(x_api_key: Optional[str]):
    if API_KEY and x_api_key != API_KEY:
        raise HTTPException(status_code=401, detail="invalid api key")


# ---------------- 音频工具 ----------------
def wav_bytes_to_float32(data: bytes) -> np.ndarray:
    """把 WAV/RIFf 字节流转成 16kHz float32 单声道数组。"""
    with wave.open(io.BytesIO(data), "rb") as wf:
        channels = wf.getnchannels()
        rate = wf.getframerate()
        width = wf.getsampwidth()
        raw = wf.readframes(wf.getnframes())

    if width == 2:
        arr = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
    elif width == 4:
        arr = np.frombuffer(raw, dtype="<i4").astype(np.float32) / 2147483648.0
    else:
        arr = np.frombuffer(raw, dtype=np.uint8).astype(np.float32) / 128.0 - 1.0

    if channels > 1:
        arr = arr.reshape(-1, channels).mean(axis=1)

    # 重采样到 16k（faster-whisper 要求）
    if rate != 16000:
        n = int(len(arr) * 16000 / rate)
        idx = np.linspace(0, len(arr) - 1, n).astype(int)
        arr = arr[idx]
    return arr


def float32_to_wav_bytes(arr: np.ndarray, rate: int = 24000) -> bytes:
    """float32 数组转 16bit PCM WAV 字节流。"""
    arr = np.clip(arr, -1.0, 1.0)
    pcm = (arr * 32767).astype("<i2")
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(rate)
        wf.writeframes(pcm.tobytes())
    return buf.getvalue()


def silence_wav(seconds: float = 0.4, rate: int = 24000) -> bytes:
    return float32_to_wav_bytes(np.zeros(int(rate * seconds), dtype=np.float32), rate)


# ---------------- STT 后端 ----------------
_stt_model = None


def get_stt_model():
    global _stt_model
    if _stt_model is None:
        from faster_whisper import WhisperModel
        model_ref = STT_MODEL_DIR if STT_MODEL_DIR else STT_MODEL
        log.info(f"加载 STT 模型: {model_ref} device={DEVICE}")
        _stt_model = WhisperModel(model_ref, device=DEVICE, compute_type="int8")
    return _stt_model


async def transcribe(audio: bytes) -> str:
    if STT_BACKEND == "dummy":
        await asyncio.sleep(0.05)
        return ""
    pcm = wav_bytes_to_float32(audio)
    model = get_stt_model()
    # 同步推理放线程池，避免阻塞事件循环
    def _run():
        segments, _ = model.transcribe(pcm, beam_size=5, language="zh")
        return "".join(seg.text for seg in segments).strip()
    return await asyncio.to_thread(_run)


# ---------------- TTS 后端 ----------------
async def tts_gpt_sovits(text: str, speaker: str) -> bytes:
    """GPT-SoVITS API: POST /tts_json 或 /tts。"""
    import httpx
    payload = {
        "text": text,
        "text_lang": "zh",
        "ref_audio_path": speaker if speaker else "",
        "prompt_lang": "zh",
        "speed_factor": 1.0,
    }
    async with httpx.AsyncClient(timeout=60) as client:
        r = await client.post(f"{GPTSOVITS_URL}/tts_json", json=payload)
        r.raise_for_status()
        return r.content


async def tts_fish_speech(text: str, speaker: str) -> bytes:
    """Fish-Speech API: POST /v1/tts。"""
    import httpx
    payload = {"text": text, "reference_id": speaker or None}
    async with httpx.AsyncClient(timeout=60) as client:
        r = await client.post(f"{FISHSPEECH_URL}/v1/tts", json=payload)
        r.raise_for_status()
        return r.content


async def synthesize(text: str, speaker: str = "") -> bytes:
    if not text or not text.strip():
        return silence_wav()
    if TTS_BACKEND == "gpt_sovits":
        return await tts_gpt_sovits(text, speaker)
    if TTS_BACKEND == "fish_speech":
        return await tts_fish_speech(text, speaker)
    # dummy：返回静音，用于先跑通链路
    log.warning("TTS 使用 dummy 后端，返回静音。配置 VOICE_TTS_BACKEND 切换真实模型。")
    return silence_wav(min(2.0, 0.2 + len(text) * 0.08))


# ---------------- 接口 ----------------
@app.get("/health")
async def health():
    return {
        "status": "ok",
        "stt_backend": STT_BACKEND,
        "tts_backend": TTS_BACKEND,
        "device": DEVICE,
        "wake_words": WAKE_WORDS,
    }


@app.post("/stt")
async def stt(file: UploadFile = File(...), x_api_key: Optional[str] = Header(None)):
    check_auth(x_api_key)
    audio = await file.read()
    if not audio:
        raise HTTPException(status_code=400, detail="empty audio")
    text = await transcribe(audio)
    return JSONResponse({"text": text})


@app.post("/tts")
async def tts(
    text: str = Form(...),
    speaker: str = Form(""),
    x_api_key: Optional[str] = Header(None),
):
    check_auth(x_api_key)
    try:
        audio = await synthesize(text, speaker)
    except Exception as e:
        log.exception("TTS 失败")
        raise HTTPException(status_code=502, detail=f"tts backend error: {e}")
    return Response(content=audio, media_type="audio/wav")


@app.post("/wake")
async def wake(file: UploadFile = File(...), x_api_key: Optional[str] = Header(None)):
    check_auth(x_api_key)
    audio = await file.read()
    text = await transcribe(audio)
    hit = None
    for w in WAKE_WORDS:
        if w and w in text:
            hit = w
            break
    return JSONResponse({"wake": hit is not None, "word": hit, "text": text})


if __name__ == "__main__":
    log.info(f"语音服务启动 {HOST}:{PORT}  STT={STT_BACKEND} TTS={TTS_BACKEND}")
    uvicorn.run(app, host=HOST, port=PORT)
