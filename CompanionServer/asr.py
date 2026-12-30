"""本地语音识别（faster-whisper，CPU int8）。

为什么本地：唤醒词/指令属于持续采集场景，音频不出本机是硬边界。
依赖与模型：`pip install faster-whisper`，首次识别会自动下载模型到
`CompanionServer/data/whisper/`（默认 small，可用 VOICE_ASR_MODEL 覆盖）。

失败策略：未安装/模型下载失败时抛 AsrUnavailable，由接口层返回 503 + 明确提示，
绝不阻塞桌宠其它功能。
"""
from __future__ import annotations

import importlib.util
import io
import logging
import os
import threading

# 国内网络直连 HuggingFace 常超时：默认走镜像，可用 HF_ENDPOINT 覆盖
os.environ.setdefault("HF_ENDPOINT", "https://hf-mirror.com")

log = logging.getLogger("companion.asr")

_BASE_DIR = os.environ.get("COMPANION_BASE_DIR") or os.path.dirname(os.path.abspath(__file__))
# small 在 CPU 上约 1-3 秒/句，中文准确率明显好于 base；要更快可设 VOICE_ASR_MODEL=base
MODEL = os.getenv("VOICE_ASR_MODEL", "small").strip() or "small"
DOWNLOAD_ROOT = os.getenv("VOICE_ASR_DOWNLOAD_ROOT") or os.path.join(_BASE_DIR, "data", "whisper")
DEVICE = os.getenv("VOICE_ASR_DEVICE", "cpu")
COMPUTE = os.getenv("VOICE_ASR_COMPUTE", "int8")
# Unity 端已经做过端点检测（说完静音才发），这里默认不再切一次，避免把开头的字切掉
VAD = os.getenv("VOICE_ASR_VAD", "0") == "1"
# beam 3 比 5 快约 30%，中文短句准确率几乎无差别（实测 9/9 一致）
BEAM = int(os.getenv("VOICE_ASR_BEAM", "3"))

_model = None
_lock = threading.Lock()


class AsrUnavailable(RuntimeError):
    """识别不可用（未安装依赖 / 模型加载失败）。"""


def installed() -> bool:
    return importlib.util.find_spec("faster_whisper") is not None


def _get_model():
    global _model
    if _model is not None:
        return _model
    if not installed():
        raise AsrUnavailable("faster-whisper 未安装")
    try:
        from faster_whisper import WhisperModel
        os.makedirs(DOWNLOAD_ROOT, exist_ok=True)
        log.info("加载语音模型 %s device=%s compute=%s", MODEL, DEVICE, COMPUTE)
        _model = WhisperModel(MODEL, device=DEVICE, compute_type=COMPUTE, download_root=DOWNLOAD_ROOT)
        log.info("语音模型就绪")
        return _model
    except Exception as e:
        raise AsrUnavailable("模型加载失败: %s" % type(e).__name__)


def transcribe(wav_bytes: bytes, hint: str = "", hotwords: str = "") -> str:
    """WAV 字节流 -> 中文文本。同步阻塞，调用方请丢线程池。

    hint/hotwords 用当前唤醒词与应用名做偏置——唤醒词往往是生造词，
    不给偏置时 base 模型很容易听成同音的常用词。
    """
    if not wav_bytes:
        return ""
    model = _get_model()
    kwargs = dict(
        language="zh",
        beam_size=max(1, BEAM),
        temperature=0.0,
        vad_filter=VAD,
        condition_on_previous_text=False,
        no_speech_threshold=0.6,
        log_prob_threshold=-1.0,
    )
    if hint:
        kwargs["initial_prompt"] = hint
    if hotwords:
        kwargs["hotwords"] = hotwords
    with _lock:   # whisper 实例不是并发安全的，串行化
        segments, _info = model.transcribe(io.BytesIO(wav_bytes), **kwargs)
        text = "".join(seg.text for seg in segments)
    return _tidy(text)


_CJK = range(0x4E00, 0xA000)
_SENT_END = __import__("re").compile(r"(?<=[。！？!?])")


def audio_stats(wav_bytes: bytes) -> tuple[float, float]:
    """返回 (时长秒, RMS)。解析失败返回 (-1,-1)，由调用方决定是否放行。"""
    try:
        import wave
        import numpy as np
        with wave.open(io.BytesIO(wav_bytes), "rb") as w:
            ch = w.getnchannels()
            rate = w.getframerate()
            width = w.getsampwidth()
            frames = w.getnframes()
            raw = w.readframes(frames)
        duration = frames / float(rate) if rate else -1.0
        if width != 2:
            return duration, -1.0
        arr = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
        if arr.size == 0:
            return duration, 0.0
        return duration, float(np.sqrt(float(np.mean(arr * arr))))
    except Exception:
        return -1.0, -1.0


def _tidy(text: str) -> str:
    """清理识别结果：去中文间多余空格、去重复句（whisper 偶发的复读）。"""
    s = " ".join((text or "").split())
    if not s:
        return ""
    out = []
    for i, ch in enumerate(s):
        if ch == " " and 0 < i < len(s) - 1 and ord(s[i - 1]) in _CJK and ord(s[i + 1]) in _CJK:
            continue
        out.append(ch)
    s = "".join(out).strip()
    s = _dedupe(s)
    return s[:120].strip()


def _dedupe(s: str) -> str:
    """去掉「同一句连续重复」——base 模型在噪声下会整段复读，必须挡掉。"""
    import re
    parts = [p for p in _SENT_END.split(s) if p]
    kept = []
    for p in parts:
        if kept and p == kept[-1]:
            continue
        kept.append(p)
    s = "".join(kept)
    # 句内同片段重复 3 次以上（如「元宵打开画图元宵打开画图…」）
    s = re.sub(r"(.{2,12}?)\1{2,}", r"\1", s)
    return s


def status() -> dict:
    return {
        "installed": installed(),
        "model": MODEL,
        "device": DEVICE,
        "compute": COMPUTE,
        "beam": BEAM,
        "download_root": DOWNLOAD_ROOT,
        "loaded": _model is not None,
    }


def warmup() -> None:
    """提前把模型加载进内存，避免第一条语音等 4-5 秒。"""
    try:
        _get_model()
        log.info("ASR 预热完成")
    except Exception as e:
        log.info("ASR 预热跳过: %s", type(e).__name__)
