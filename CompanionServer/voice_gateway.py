# -*- coding: utf-8 -*-
"""MateEngine voice gateway.

Translates the desktop pet's multipart POST /tts (VoiceClient) into the
GPT-SoVITS api_v2 JSON /tts contract, using the user's fine-tuned v2Pro
weights via a fixed reference audio clip. Localhost only, no external API.

Windows speech is optional and disabled by default. Only successful
GPT-SoVITS responses belong in the model cache.

Endpoints:
    GET  /health  - gateway + upstream status (VoiceClient.Health)
    POST /tts     - multipart text/speaker -> audio/wav bytes
    POST /stt     - 501 placeholder (STT is not part of this build)
    POST /wake    - 501 placeholder (wake word is not part of this build)
"""
import asyncio
import hashlib
import io
import os
import re
import struct
import time
import wave
from urllib.parse import urlsplit

import httpx
import uvicorn
from fastapi import FastAPI, Form, Request
from fastapi.responses import JSONResponse, Response, StreamingResponse

HOST = os.getenv("VOICE_GATEWAY_HOST", "127.0.0.1")
PORT = int(os.getenv("VOICE_GATEWAY_PORT", "8765"))
UPSTREAM = os.getenv("GPT_SOVITS_URL", "http://127.0.0.1:9880").rstrip("/")
_USE_PROXY_ENV = urlsplit(UPSTREAM).hostname not in {"127.0.0.1", "localhost", "::1"}
# Default to the bundled reference clip, never a machine-specific path.
# Launchers override this with TTS_REF_AUDIO (absolute, package-local).
_DEFAULT_REF_AUDIO = "D:/GPT-SoVITS-Win/rx7800/pet_ref_plus.wav"
REF_AUDIO = os.getenv("TTS_REF_AUDIO", _DEFAULT_REF_AUDIO)
PROMPT_TEXT = os.getenv("TTS_PROMPT_TEXT", "")
TEXT_LANG = os.getenv("TTS_TEXT_LANG", "zh")
PROMPT_LANG = os.getenv("TTS_PROMPT_LANG", "zh")
API_KEY = os.getenv("VOICE_GATEWAY_API_KEY", "")
TIMEOUT = float(os.getenv("TTS_TIMEOUT", "300"))
# 可选：没有 GPT-SoVITS 时用 Windows 系统语音兜底（音色不同，但保证有声音）。
# off（默认）/ windows。分享包里的 .env.example 打开为 windows。
FALLBACK = os.getenv("TTS_FALLBACK", "off").strip().lower()
FALLBACK_VOICE = os.getenv("TTS_FALLBACK_VOICE", "").strip()
FALLBACK_RATE = int(float(os.getenv("TTS_FALLBACK_RATE", "0") or 0))
# CPU GPT-SoVITS cold start takes ~25-35s. Queue requests during that window
# instead of degrading to a different voice.
UPSTREAM_WAIT = float(os.getenv("TTS_UPSTREAM_WAIT", "60"))

# App category -> prosody. Same fine-tuned voice, different rhythm/energy.
# This is NOT a different speaker: only one fine-tuned model exists.
CATEGORY_PROFILES = {
    "game":    {"speed_factor": 1.15, "temperature": 1.05},
    "office":  {"speed_factor": 1.10, "temperature": 0.90},
    "devtool": {"speed_factor": 1.12, "temperature": 0.90},
    "chat":    {"speed_factor": 1.12, "temperature": 1.00},
    "browser": {"speed_factor": 1.12, "temperature": 1.00},
    "media":   {"speed_factor": 1.10, "temperature": 0.92},
    "tap":     {"speed_factor": 1.12, "temperature": 0.95},
    "other":   {"speed_factor": 1.10, "temperature": 1.00},
}
DEFAULT_PROFILE = {"speed_factor": 1.10, "temperature": 1.00}


def _delivery(text: str, category: str, p: dict) -> dict:
    """Keep one speaker. Pace and pauses follow the edited character and line."""
    base = CATEGORY_PROFILES.get(category, DEFAULT_PROFILE)
    if not re.search(r"[\u3400-\u9fff]", text):
        return dict(base)
    tone = str(p.get("tone") or "").lower()
    description = " ".join([str(p.get("system") or ""), *(str(s) for s in p.get("speaking_style") or [])])
    def style(s):
        s = re.sub(r"(?:不要|不许|避免|别|不是|不太|不)[^，。；、,; ]{0,8}", "", s)
        if any(k in s for k in ("沉稳", "冷静", "高冷", "冷淡", "严肃", "克制", "calm")):
            return "calm"
        if any(k in s for k in ("活泼", "元气", "欢快", "俏皮", "开朗", "lively", "cheerful")):
            return "bright"
        if any(k in s for k in ("温柔", "柔和", "温和", "轻声", "温暖", "soft", "gentle")):
            return "soft"
        return ""
    # "soft" is the legacy default. A more specific written style takes priority.
    mode = (style(description) or "soft") if tone == "soft" else style(tone) or style(description)
    speed, temp, pause = {
        "soft": (1.00, 0.98, 0.23), "calm": (1.01, 0.90, 0.26),
        "bright": (1.09, 1.04, 0.17), "": (1.05, 1.0, 0.21)
    }[mode]
    if any(w in text for w in ("辛苦", "难过", "累了", "休息", "歇一", "别急", "没关系", "不舒服", "晚安", "我在呢", "慢慢来")):
        speed, temp, pause = .95, .93, .28
    elif mode != "calm" and any(w in text for w in ("太棒", "太好", "恭喜", "好耶", "回来啦", "真厉害", "成功啦", "赢啦")):
        speed, temp, pause = 1.08, 1.05, .16
    elif mode != "calm" and text.startswith(("哼", "欸", "嘿", "诶", "咦")):
        speed, temp, pause = 1.035, 1.04, .19
    elif text.endswith(("？", "?")):
        pause = .20
    speed += (base["speed_factor"] - DEFAULT_PROFILE["speed_factor"]) * .5
    return {"speed_factor": round(speed, 3), "temperature": temp, "fragment_interval": pause}

# WAV result cache: same line + same category never pays GPT-SoVITS inference twice.
_CACHE_DIR = os.getenv("TTS_CACHE_DIR") or os.path.join(
    os.path.dirname(os.path.abspath(__file__)), "data", "tts_cache")
# Pre-rendered WAVs from the SAME fine-tuned model (inference only, no training).
# Files are named <md5(text|category)>.wav. These make fixed lines instant.
_DEFAULT_PACK_DIR = os.path.normpath(os.path.join(
    os.path.dirname(os.path.abspath(__file__)), "..", "voice_pack"))
PACK_DIR = os.getenv("TTS_VOICE_PACK_DIR", "")
_CACHE_MAX = int(os.getenv("TTS_CACHE_MAX", "300"))
_CACHE_ENABLED = os.getenv("TTS_CACHE", "1") != "0"


def _reference_id(path: str) -> str:
    try:
        with open(path, "rb") as f:
            digest = hashlib.sha256()
            for block in iter(lambda: f.read(128 * 1024), b""):
                digest.update(block)
            return digest.hexdigest()
    except OSError:
        return ""


def _cache_key(text: str, category: str, profile: dict, ref_id: str | None = None) -> str:
    # Older cache entries could be Windows fallback audio. Keep those files
    # untouched but never return them as fine-tuned speech.
    if ref_id is None:
        ref_id = _reference_id(REF_AUDIO)
    raw = "|".join(("gpt-yx1230-e30-s128", REF_AUDIO, ref_id, PROMPT_TEXT, TEXT_LANG, PROMPT_LANG, text, category,
                    str(profile["speed_factor"]), str(profile["temperature"]),
                    str(profile.get("fragment_interval", .3))))
    return hashlib.md5(raw.encode("utf-8")).hexdigest()


def _cache_path(key: str) -> str:
    return os.path.join(_CACHE_DIR, key + ".wav")


def _valid_wav(data: bytes) -> bool:
    # Both clients decode PCM16. GPT-SoVITS can return silence on failure.
    if len(data) < 46 or int.from_bytes(data[4:8], "little") != len(data) - 8:
        return False
    try:
        with wave.open(io.BytesIO(data), "rb") as wav:
            channels, width, rate, frames = wav.getparams()[:4]
            size = frames * channels * width
            if (channels not in (1, 2) or width != 2 or not 8000 <= rate <= 192000
                    or not 0 < size <= len(data) - 44):
                return False
            pcm = wav.readframes(frames)
            return len(pcm) == size and any(pcm)
    except (EOFError, wave.Error, struct.error, ValueError, OSError):
        return False


def _cache_get(key: str) -> bytes | None:
    if not _CACHE_ENABLED:
        return None
    try:
        with open(_cache_path(key), "rb") as f:
            data = f.read()
        return data if _valid_wav(data) else None
    except (OSError, ValueError):
        return None


def _pack_path(text: str, category: str) -> str:
    key = hashlib.md5(("|".join((text, category))).encode("utf-8")).hexdigest()
    return os.path.join(PACK_DIR, key + ".wav")


def _pack_get(text: str, category: str, ref_id: str) -> bytes | None:
    if not PACK_DIR:
        return None
    try:
        with open(_pack_path(text, category), "rb") as f:
            data = f.read()
        # Fixed lines in the bundled pack were rendered with this exact clip.
        if os.path.normcase(os.path.abspath(PACK_DIR)) == os.path.normcase(_DEFAULT_PACK_DIR):
            expected = "37b43828cbbd79124ec44cd6da67b7c17f4e121406cc1f7a8214d58332267cd6"
        else:
            expected = _reference_id(os.path.join(PACK_DIR, "ref.wav"))
        if expected and ref_id and ref_id != expected:
            return None
        return data if _valid_wav(data) else None
    except OSError:
        return None


def _cache_put(key: str, data: bytes):
    if not _CACHE_ENABLED:
        return
    try:
        os.makedirs(_CACHE_DIR, exist_ok=True)
        tmp = _cache_path(key) + ".tmp"
        with open(tmp, "wb") as f:
            f.write(data)
        os.replace(tmp, _cache_path(key))
        # Bound disk usage; oldest files first.
        files = [os.path.join(_CACHE_DIR, n) for n in os.listdir(_CACHE_DIR)
                 if n.endswith(".wav")]
        if len(files) > _CACHE_MAX:
            files.sort(key=lambda p: os.path.getmtime(p))
            for old in files[:len(files) - _CACHE_MAX]:
                try:
                    os.remove(old)
                except OSError:
                    pass
    except OSError:
        pass


app = FastAPI(title="MateEngine Voice Gateway", version="1.0")


def _deny_if_needed(request: Request):
    if API_KEY and request.headers.get("X-API-Key") != API_KEY:
        return JSONResponse({"error": "unauthorized"}, status_code=401)
    return None


async def _upstream_ok() -> bool:
    try:
        async with httpx.AsyncClient(trust_env=_USE_PROXY_ENV, timeout=3.0) as c:
            r = await c.get(UPSTREAM + "/openapi.json")
            return r.status_code == 200
    except Exception:
        return False


async def _wait_upstream(max_wait: float) -> bool:
    """Wait for the bundled GPT-SoVITS to finish loading its weights."""
    deadline = time.monotonic() + max_wait
    while True:
        if await _upstream_ok():
            return True
        if time.monotonic() >= deadline:
            return False
        await asyncio.sleep(1.0)


def _unavailable(reason: str, detail: str = ""):
    return JSONResponse(
        {"error": "tts unavailable",
         "reason": reason,
         "detail": detail[:300],
         "upstream": UPSTREAM,
         "hint": "start the bundled GPT-SoVITS service (%s); "
                 "or check the configured voice settings" % UPSTREAM},
        status_code=503,
    )


@app.get("/health")
async def health():
    up = await _upstream_ok()
    return {
        "status": "ok",
        "gateway": "voice",
        "upstream": "ok" if up else "offline",
        "upstream_url": UPSTREAM,
        "fallback": "windows" if _fallback_enabled() else "none",
        "voice": "fine-tuned GPT-SoVITS v2ProPlus yx1230 e30 / e8_s128",
        "voice_pack": PACK_DIR if PACK_DIR and os.path.isdir(PACK_DIR) else "off",
        "ref_audio": REF_AUDIO,
        "ref_exists": os.path.isfile(REF_AUDIO),
    }


def _sapi_tts(text: str) -> bytes | None:
    """用 Windows 内置语音合成一段 WAV（兜底用，非原音色）。"""
    if not text:
        return None
    try:
        import subprocess
        import tempfile
        with tempfile.TemporaryDirectory(prefix="mate_tts_") as tmp:
            wav = os.path.join(tmp, "out.wav")
            env = dict(os.environ, MATE_WAV=wav, MATE_SPEECH=text,
                       MATE_VOICE=FALLBACK_VOICE, MATE_RATE=str(FALLBACK_RATE))
            script = (
                "Add-Type -AssemblyName System.Speech\n"
                "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer\n"
                "try {\n"
                "  if ($env:MATE_VOICE) { $s.SelectVoice($env:MATE_VOICE) }\n"
                "  $s.Rate = [int]$env:MATE_RATE\n"
                "  $s.SetOutputToWaveFile($env:MATE_WAV)\n"
                "  $s.Speak($env:MATE_SPEECH)\n"
                "} finally { $s.Dispose() }\n"
            )
            subprocess.run(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command", script],
                env=env, capture_output=True, timeout=60, check=True,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
            with open(wav, "rb") as f:
                data = f.read()
            if _valid_wav(data):
                return data
    except Exception:
        pass
    return None


def _fallback_enabled() -> bool:
    return FALLBACK in ("1", "on", "windows", "sapi", "true", "yes")


async def _fallback_response(text: str):
    """GPT-SoVITS 不可用时，用系统语音兜底；返回 None 表示没有兜底。"""
    if not _fallback_enabled():
        return None
    data = await asyncio.to_thread(_sapi_tts, text)
    if not data:
        return None
    return Response(content=data, media_type="audio/wav",
                    headers={"X-TTS-Cache": "sapi-fallback"})


async def _sentence_audio(payload: dict, key: str):
    # GPT-SoVITS mode 1 sends a length-zero WAV header followed by 16-bit PCM.
    # Only opt-in clients consume this format. Cache a normal WAV after clean EOF.
    data = bytearray()
    async with httpx.AsyncClient(trust_env=_USE_PROXY_ENV, timeout=TIMEOUT) as client:
        async with client.stream("POST", UPSTREAM + "/tts", json=payload) as response:
            response.raise_for_status()
            sent = 0
            async for chunk in response.aiter_bytes():
                data.extend(chunk)
                if len(data) < 46:
                    continue
                end = len(data) & ~1
                if not sent:
                    rate, byte_rate = struct.unpack_from("<II", data, 24)
                    if (data[:4] != b"RIFF" or data[8:24] != b"WAVEfmt \x10\0\0\0\x01\0\x01\0"
                            or data[32:40] != b"\x02\0\x10\0data"
                            or not 8000 <= rate <= 192000 or byte_rate != 2 * rate):
                        raise ValueError("Unexpected PCM format")
                    if not any(memoryview(data)[44:end]):
                        continue
                if end > sent:
                    yield bytes(data[sent:end])
                    sent = end
    if not sent or len(data) % 2:
        raise ValueError("Incomplete speech audio")
    if (struct.unpack_from("<I", data, 4)[0] not in (36, len(data)-8)
            or struct.unpack_from("<I", data, 40)[0] not in (0, len(data)-44)):
        raise ValueError("Invalid speech audio length")
    struct.pack_into("<I", data, 4, len(data)-8)
    struct.pack_into("<I", data, 40, len(data)-44)
    _cache_put(key, bytes(data))


class _SpeechStream(StreamingResponse):
    """Keep the primed upstream open only for the lifetime of the response."""
    def __init__(self, first, source):
        self.source = source
        async def chunks():
            yield first
            async for chunk in source:
                yield chunk
        super().__init__(chunks(), media_type="audio/wav",
                         headers={"X-Mate-Stream": "1", "X-TTS-Cache": "miss"})

    async def __call__(self, scope, receive, send):
        try:
            await super().__call__(scope, receive, send)
        finally:
            await self.source.aclose()


@app.post("/tts")
async def tts(request: Request, text: str = Form(""), speaker: str = Form("")):
    denied = _deny_if_needed(request)
    if denied is not None:
        return denied

    text = (text or "").strip()
    if not text:
        return JSONResponse({"error": "empty text"}, status_code=400)
    # speaker is "<voice_slot>|<app_category>"; category drives prosody only.
    _slot, _sep, category = (speaker or "").partition("|")
    category = category.strip().lower()
    # Imported lazily because the Radeon warm-up also imports this module.
    import persona
    profile = _delivery(text, category, persona.load(persona.config.DEFAULT_PERSONA))
    ref_id = _reference_id(REF_AUDIO)
    key = _cache_key(text, category, profile, ref_id)

    # Both of these are WAVs generated by the fine-tuned model itself.
    hit = _pack_get(text, category, ref_id)
    if hit is not None:
        return Response(content=hit, media_type="audio/wav",
                        headers={"X-TTS-Cache": "pack"})
    hit = _cache_get(key)
    if hit is not None:
        return Response(content=hit, media_type="audio/wav",
                        headers={"X-TTS-Cache": "hit"})

    if not ref_id:
        fb = await _fallback_response(text)
        if fb is not None:
            return fb
        return _unavailable("reference audio missing", REF_AUDIO)

    if not await _wait_upstream(UPSTREAM_WAIT):
        fb = await _fallback_response(text)
        if fb is not None:
            return fb
        return _unavailable(
            "GPT-SoVITS not ready after %.0fs" % UPSTREAM_WAIT)

    payload = {
        "text": text,
        "text_lang": TEXT_LANG,
        "ref_audio_path": REF_AUDIO,
        "prompt_lang": PROMPT_LANG,
        "prompt_text": PROMPT_TEXT,
        "text_split_method": "cut5",
        "media_type": "wav",
        "streaming_mode": False,
        "parallel_infer": True,
        "speed_factor": profile["speed_factor"],
        "temperature": profile["temperature"],
        "fragment_interval": profile.get("fragment_interval", .3),
    }

    if request.headers.get("X-Mate-Stream") == "1":
        payload.update(streaming_mode=1, batch_size=1)
        source = _sentence_audio(payload, key)
        # Commit HTTP 200 only after an audible sample. Never replay a partial line.
        try:
            first = await anext(source)
        except Exception as e:
            fb = await _fallback_response(text)
            if fb is not None:
                return fb
            return _unavailable("upstream stream failed", str(e))
        return _SpeechStream(first, source)
    # Unity needs the complete WAV before decoding. Batch short sentences together.
    if len(text) <= 160:
        payload["batch_size"] = 3
    try:
        async with httpx.AsyncClient(trust_env=_USE_PROXY_ENV, timeout=TIMEOUT) as c:
            r = await c.post(UPSTREAM + "/tts", json=payload)
    except Exception as e:
        fb = await _fallback_response(text)
        if fb is not None:
            return fb
        return _unavailable("upstream request failed", str(e))

    if r.status_code != 200:
        fb = await _fallback_response(text)
        if fb is not None:
            return fb
        return _unavailable("upstream returned %s" % r.status_code,
                            r.text[:300])
    body = r.content
    if not _valid_wav(body):
        fb = await _fallback_response(text)
        if fb is not None:
            return fb
        return _unavailable("upstream returned invalid or silent WAV")
    _cache_put(key, body)
    return Response(content=body, media_type="audio/wav",
                    headers={"X-TTS-Cache": "miss"})


@app.post("/stt")
async def stt(request: Request):
    denied = _deny_if_needed(request)
    if denied is not None:
        return denied
    return JSONResponse(
        {"text": "", "note": "STT is not implemented in this build"}, status_code=501
    )


@app.post("/wake")
async def wake(request: Request):
    denied = _deny_if_needed(request)
    if denied is not None:
        return denied
    return JSONResponse(
        {"wake": False, "word": "", "text": "",
         "note": "wake word is not implemented in this build"},
        status_code=501,
    )


if __name__ == "__main__":
    uvicorn.run(app, host=HOST, port=PORT, log_level="info")
