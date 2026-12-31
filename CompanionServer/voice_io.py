"""语音输入输出（sherpa-onnx 版）。

职责：服务端直接采集麦克风 → 关键词唤醒（KWS）→ 录后续指令 → SenseVoice 转写
→ 交给 voice_control 执行 → TTS 合成并播放。

为什么放在服务端：
- Unity 的 Microphone API 在设备选择、隐私拦截、VAD 上问题很多，挪到 Python 用
  sounddevice 可控得多；
- KWS 只认唤醒词，不需要先转写整句，噪声不会被"编"成命令；
- 唤醒词由 KWS 命中，因此转写只需要处理"唤醒词之后的指令"，唤醒词误识别不再存在。

线程模型：一个采集线程（sounddevice 回调 → 队列 → KWS），一个播放动作在采集线程内
同步执行（播放期间不喂 KWS，天然半双工）。
"""
from __future__ import annotations

import json
import logging
import os
import queue
import tempfile
import threading
import time
import wave
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, ExitStack
from io import BytesIO
from typing import Any

import httpx
import numpy as np
import sherpa_onnx

import config
import voice_control

log = logging.getLogger("companion.voiceio")

_BASE = os.path.dirname(os.path.abspath(__file__))
MODELS = os.path.join(_BASE, "models")
KWS_DIR = os.path.join(MODELS, "sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01")
SV_DIR = os.path.join(MODELS, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17")
CONFIG_PATH = os.path.join(_BASE, "voice_io.json")

SAMPLE_RATE = 16000
BLOCK = 1600            # 100ms
WAKE_BLOCK = 320        # 20 ms for keyword spotting only
PRE_ROLL = SAMPLE_RATE  # keep a full second regardless of the device block size

DEFAULT_CONFIG: dict[str, Any] = {
    "device": "",             # 空=跟随系统默认设备
    "follow_default": True,   # True：始终跟随 Windows 默认输入设备，插拔耳机自动切换
    "silence_ms": 600,        # 说完后静音多久算结束（太短会把停顿当说完）
    "max_command_seconds": 8.0,
    "capture_gain": 1.0,
    "grace_ms": 1500,         # 命中唤醒词后，等用户开始说指令的时间
}

_state: dict[str, Any] = {
    "running": False,
    "state": "idle",         # idle | listening | capturing | thinking | speaking | error
    "device": "",
    "last_wake": "",
    "last_text": "",
    "last_reply": "",
    "error": "",
    "updated": 0.0,
}
_lock = threading.Lock()
_thread: threading.Thread | None = None
_running = False
# 同一时刻只允许一个线程持有输入设备。停止或换设备时唤醒该线程。
_control = threading.RLock()
_restart = threading.Event()
_owner: int | None = None
_loaded_phrases: tuple[str, ...] = ()

_kws = None
_asr = None
_vad_config = None
_vad_checked = False


def _load_vad():
    global _vad_config, _vad_checked
    if _vad_checked:
        return
    _vad_checked = True
    path = os.path.join(MODELS, "silero_vad.onnx")
    if not os.path.isfile(path):
        return
    try:
        cfg = sherpa_onnx.VadModelConfig()
        cfg.silero_vad.model = path
        cfg.silero_vad.min_speech_duration = .096
        cfg.silero_vad.min_silence_duration = .16
        cfg.silero_vad.threshold = .38
        cfg.sample_rate = SAMPLE_RATE
        sherpa_onnx.VoiceActivityDetector(cfg, buffer_size_in_seconds=12)
        _vad_config = cfg
        log.info("Silero VAD ready")
    except Exception as exc:
        log.warning("Silero unavailable, using energy detection: %s", type(exc).__name__)


def _cfg() -> dict[str, Any]:
    cfg = dict(DEFAULT_CONFIG)
    try:
        if os.path.isfile(CONFIG_PATH):
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                user = json.load(f)
            if isinstance(user, dict):
                cfg.update({k: v for k, v in user.items() if k in DEFAULT_CONFIG})
    except Exception as e:
        log.warning("voice_io config load failed: %s", type(e).__name__)
    return cfg


def _save_cfg(patch: dict[str, Any]) -> dict[str, Any]:
    cfg = _cfg()
    for k in DEFAULT_CONFIG:
        if k in patch:
            cfg[k] = patch[k]
    tmp = CONFIG_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    os.replace(tmp, CONFIG_PATH)
    return cfg


def _set(state: str, **kw: Any) -> None:
    with _lock:
        _state["state"] = state
        _state.update(kw)
        _state["updated"] = time.time()


def _phrases() -> tuple[str, ...]:
    wake = voice_control.load_config().get("wake") or {}
    return tuple(wake.get("phrases") or ())


def _keyword_text(phrases: tuple[str, ...]) -> str:
    pairs = [(v, p) for p in phrases for v in _wake_variants(p)]
    if not pairs:
        raise ValueError("请先设置唤醒词")
    tokens = sherpa_onnx.text2token(
        [v for v, _ in pairs], os.path.join(KWS_DIR, "tokens.txt"), "ppinyin")
    if len(tokens) != len(pairs) or not all(tokens):
        raise ValueError("唤醒词中有模型无法识别的字符，请使用中文")
    return "".join(" ".join(row) + " @" + phrase + "\n"
                   for row, (_, phrase) in zip(tokens, pairs))


def _load_models():
    # 调用者持有 _control。词表改变时只重建唤醒模型，保留 SenseVoice。
    global _kws, _asr, _loaded_phrases
    _load_vad()
    phrases = _phrases()
    if _kws is None or phrases != _loaded_phrases:
        keywords = _keyword_text(phrases)
        with tempfile.TemporaryDirectory(prefix="mate_kws_") as folder:
            path = os.path.join(folder, "keywords.txt")
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                f.write(keywords)
            _kws = sherpa_onnx.KeywordSpotter(
                tokens=os.path.join(KWS_DIR, "tokens.txt"),
                encoder=os.path.join(KWS_DIR, "encoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx"),
                decoder=os.path.join(KWS_DIR, "decoder-epoch-12-avg-2-chunk-16-left-64.onnx"),
                joiner=os.path.join(KWS_DIR, "joiner-epoch-12-avg-2-chunk-16-left-64.int8.onnx"),
                keywords_file=path, num_threads=2, keywords_score=1.0,
                keywords_threshold=0.25, num_trailing_blanks=1,
            )
        _loaded_phrases = phrases
        log.info("KWS 模型已加载")
    if _asr is None:
        _asr = sherpa_onnx.OfflineRecognizer.from_sense_voice(
            model=os.path.join(SV_DIR, "model.int8.onnx"),
            tokens=os.path.join(SV_DIR, "tokens.txt"),
            num_threads=2, use_itn=True, language="zh", debug=False,
        )
        log.info("SenseVoice 模型已加载")


def _wake_variants(phrase: str) -> list[str]:
    """唤醒词的识别变体。

    KWS 对连读很敏感：实测「小元宵打开记事本」这种一口气说的音频，
    三字关键词会漏检，而「元宵」两字变体能命中。所以对 ≥3 字的中文唤醒词，
    额外加一个「后两字」变体，二者都映射到同一个 @原词。
    """
    variants = [phrase]
    if phrase == "小元宵":
        variants.append("小云霄")
    if len(phrase) >= 3:
        tail = phrase[-2:]
        if all("\u4e00" <= ch <= "\u9fff" for ch in tail):
            variants.append(tail)
    return variants


def save_settings(patch: dict[str, Any]) -> dict[str, Any]:
    with _control:
        if "phrases" in patch:
            # 写盘前验证，避免一个无效词让原来的唤醒词也失效。
            _keyword_text(tuple(voice_control._clean_phrases(patch["phrases"])))
        result = voice_control.save_settings(patch)
        if _running and _phrases() != _loaded_phrases:
            start()
        return result


def _rms(block: np.ndarray) -> float:
    if block.size == 0:
        return 0.0
    return float(np.sqrt(np.mean(block.astype(np.float32) ** 2)))


def _wav_to_float(data: bytes) -> tuple[np.ndarray, int]:
    with wave.open(BytesIO(data), "rb") as w:
        ch, rate = w.getnchannels(), w.getframerate()
        raw = w.readframes(w.getnframes())
    a = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
    if ch > 1:
        a = a.reshape(-1, ch).mean(axis=1)
    return a, rate


_caption = {"seq": 0, "text": "", "ms": 0}


def caption():
    with _lock:
        return dict(_caption)


def _show_caption(text, ms=0):
    with _lock:
        _caption.update(seq=_caption["seq"] + 1, text=text, ms=ms)


def _play_sentences(response, started: float, text="") -> bool:
    import sounddevice as sd
    from contextlib import ExitStack
    pending = bytearray()
    output = None
    with ExitStack() as stack:
        for chunk in response.iter_bytes():
            if _restart.is_set():
                return False
            pending.extend(chunk)
            if output is None:
                if len(pending) < 46:
                    continue
                with wave.open(BytesIO(pending[:44]), "rb") as header:
                    if header.getnchannels() != 1 or header.getsampwidth() != 2:
                        raise ValueError("Unsupported TTS stream")
                    rate = header.getframerate()
                del pending[:44]
                output = stack.enter_context(sd.RawOutputStream(
                    samplerate=rate, channels=1, dtype="int16"))
                _show_caption(text)
                log.info("TTS first PCM %.0f ms", (time.monotonic()-started)*1000)
            # Network boundaries do not necessarily align with PCM samples.
            count = len(pending) // 2 * 2
            for pos in range(0, count, 6400):
                if _restart.is_set():
                    return False
                output.write(bytes(pending[pos:min(pos+6400, count)]))
            del pending[:count]
    return output is not None and not pending and not _restart.is_set()


def _speak(text: str, *, ready=None, after=None, hold=False) -> bool:
    """调 8765 网关合成，然后用 sounddevice 播放（播放期间不采集）。"""
    try:
        if not text or _restart.is_set():
            return False
        started = time.monotonic()
        _set("speaking")
        with httpx.stream("POST", "http://127.0.0.1:8765/tts",
                          data={"text": text, "speaker": "lazuli_v1"},
                          headers={"X-Mate-Stream": "1"}, timeout=120, trust_env=False) as r:
            if ready is not None:
                ready.set()
            # Prefetch the tail during playback. Only one output stream may play.
            if after is not None:
                after.result()
            if _restart.is_set():
                return False
            if r.status_code == 200 and r.headers.get("X-Mate-Stream") == "1":
                return _play_sentences(r, started, text)
            data = r.read()
        if r.status_code != 200 or not data.startswith(b"RIFF"):
            log.warning("TTS 失败: %s", r.status_code)
            return False
        if _restart.is_set():
            return False
        audio, rate = _wav_to_float(data)
        import sounddevice as sd
        _set("speaking")
        sd.play(audio, rate)
        _show_caption(text, round(1000 * len(audio) / rate))
        sd.wait()
        return not _restart.is_set()
    except Exception as e:
        log.warning("播放失败: %s", type(e).__name__)
        return False
    finally:
        if ready is not None:
            ready.set()
        if after is None or after.done():
            _show_caption("")
        if not hold and not _restart.is_set():
            _set("listening")


def _respond(full, turn):
    import asyncio
    first = ""
    future = None
    ready = threading.Event()
    with ThreadPoolExecutor(max_workers=1, thread_name_prefix="voice-first") as pool:
        def start_phrase(phrase):
            nonlocal first, future
            if future is None and not _restart.is_set():
                first = phrase
                future = pool.submit(_speak, first, ready=ready, hold=True)

        result = asyncio.run(voice_control.handle(full, voice_turn=turn, on_first=start_phrase))
        if future is not None:
            spoken = result.get("spoken") or ""
            tail = spoken.removeprefix(first).strip()
            if spoken.startswith(first) and any(ch.isalnum() for ch in tail):
                ready.wait()
                if not _restart.is_set():
                    _speak(tail, after=future, hold=True)
            future.result()
    return result, future is not None


def _pick_device(cfg: dict[str, Any]) -> int | None:
    import sounddevice as sd
    want = str(cfg.get("device") or "").strip()
    follow = bool(cfg.get("follow_default", True))
    if follow or not want:
        # 跟随系统：直接问 PortAudio 当前默认输入设备，用户改系统默认会自动生效
        try:
            d = sd.default.device[0]
            if d is not None and int(d) >= 0:
                return int(d)
        except Exception:
            pass
        return None
    try:
        devices = sd.query_devices()
    except Exception as e:
        log.warning("枚举设备失败: %s", type(e).__name__)
        return None
    if want.isdigit():
        try:
            return int(want)
        except ValueError:
            pass
    for i, d in enumerate(devices):
        if d.get("max_input_channels", 0) > 0 and want.lower() in str(d.get("name", "")).lower():
            return i
    return None


def _default_input_index() -> int | None:
    try:
        import sounddevice as sd
        d = sd.default.device[0]
        return int(d) if d is not None and int(d) >= 0 else None
    except Exception:
        return None


class _SpeechGate:
    """Estimate the local noise floor from 100 ms blocks, including the pre-roll."""
    def __init__(self, pre=(), *, detect=False):
        self.levels = [_rms(b) for b in pre]
        self.vad = None
        if detect and _vad_config is not None:
            try:
                self.vad = sherpa_onnx.VoiceActivityDetector(_vad_config, buffer_size_in_seconds=12)
            except Exception:
                log.warning("Silero initialization failed, using energy detection")

    def active(self, block):
        level = _rms(block)
        self.levels.append(level)
        if self.vad is not None:
            try:
                self.vad.accept_waveform(block)
                return self.vad.is_speech_detected()
            except Exception:
                self.vad = None
                log.warning("Silero detection failed, using energy detection")
        levels = sorted(self.levels[-80:])
        if len(levels) < 5:
            return level > .006
        floor = levels[len(levels)//10]
        # A fraction of the peak alone classifies steady background as speech.
        return level > max(.004, floor * 1.30)


def _capture_block(blocks, timeout):
    """Keep the VAD and confirmation windows on their original 100 ms time base."""
    deadline = time.monotonic() + timeout
    first = blocks.get(timeout=timeout)
    if len(first) >= BLOCK:
        return first
    chunks = [first]
    count = len(first)
    while count < BLOCK and not _restart.is_set():
        try:
            chunk = blocks.get(timeout=max(0, deadline-time.monotonic()))
        except queue.Empty:
            break
        chunks.append(chunk)
        count += len(chunk)
    return np.concatenate(chunks)


def _confirm_app(turn: dict[str, Any], blocks: queue.Queue) -> None:
    """One short answer after playback. Never route unrelated speech to a command or LLM."""
    import asyncio
    try:
        # Remove audio queued before the prompt, then start a fresh, bounded listening window.
        _set("thinking")
        while not blocks.empty():
            try:
                blocks.get_nowait()
            except queue.Empty:
                break
        if _restart.is_set():
            return
        deadline = time.monotonic() + voice_control._CONFIRM_TTL
        turn["deadline"] = deadline
        log.info("voice confirmation: listening")
        _set("capturing", last_text="")
        audio = []
        gate = _SpeechGate(detect=True)
        voiced = quiet = 0
        while not _restart.is_set():
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            try:
                block = _capture_block(blocks, min(.2, remaining))
            except queue.Empty:
                continue
            captured_at = time.monotonic()
            if captured_at >= deadline:
                break
            turn["captured_at"] = captured_at
            audio.append(block.copy())
            if gate.active(block):
                voiced += len(block)
                quiet = 0
            elif voiced:
                quiet += len(block)
                # The first four frames are provisional. A flat background must
                # not end the listening window before the user starts talking.
                if gate.vad is not None and quiet >= SAMPLE_RATE * .4:
                    if voiced >= SAMPLE_RATE * .15:
                        break
                    voiced = quiet = 0
                elif gate.vad is None and quiet >= SAMPLE_RATE * .5 and max(gate.levels) > max(gate.levels[-5:]) * 1.08:
                    if voiced >= SAMPLE_RATE * .15:
                        break
                    voiced = quiet = 0
            if not voiced:
                # Keep the initial negation even when the detector starts late.
                audio = audio[-8:]
            # With persistent background audio, a quiet interval may never arrive.
            # Keep the entire utterance (including any leading negation).
            if gate.vad is None and len(audio) >= 26 and voiced >= SAMPLE_RATE * .15:
                levels = sorted(gate.levels[-26:])
                if levels[-1] > max(.006, levels[4]*1.6) and max(gate.levels[-3:]) < levels[-1]*.65:
                    break
        if _restart.is_set():
            return
        _set("thinking")
        answer = ""
        if voiced >= SAMPLE_RATE * .15 and audio:
            stream = _asr.create_stream()
            stream.accept_waveform(SAMPLE_RATE, np.concatenate(audio))
            _asr.decode_stream(stream)
            answer = (stream.result.text or "").strip()
        if _restart.is_set():
            return
        # The eight seconds limit capture, not time spent decoding the captured reply.
        result = asyncio.run(voice_control.finish_voice_turn(turn, answer))
        log.info("voice confirmation: frames=%d voiced_ms=%d result=%s",
                 len(gate.levels), voiced*1000//SAMPLE_RATE, result.get("reason") or "launched")
        spoken = result.get("spoken") or "没听清，先不打开了。"
        _set("speaking", last_text=answer, last_reply=spoken)
        if spoken and not _restart.is_set():
            _speak(spoken)
    except Exception as exc:
        log.warning("语音确认失败: %s", type(exc).__name__)
    finally:
        if turn:
            voice_control.discard_voice_turn(turn)
        if not _restart.is_set():
            _set("listening")


@contextmanager
def _voice_turn():
    """Let the local desktop pet see the entire turn, including playback and confirmation."""
    handle = None
    if os.name == "nt":
        try:
            import ctypes
            kernel = ctypes.WinDLL("kernel32", use_last_error=True)
            kernel.CreateEventW.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_wchar_p)
            kernel.CreateEventW.restype = ctypes.c_void_p
            kernel.CloseHandle.argtypes = (ctypes.c_void_p,)
            handle = kernel.CreateEventW(None, True, True, r"Local\MateEngine.Companion.VoiceTurn")
            if not handle:
                log.warning("voice signal unavailable: %s", ctypes.get_last_error())
        except OSError as exc:
            log.warning("voice signal unavailable: %s", type(exc).__name__)
    try:
        yield
    finally:
        if handle:
            kernel.CloseHandle(handle)


def _load_ack():
    try:
        with open(os.path.join(_BASE, "wake_yx1230.wav"), "rb") as f:
            audio, rate = _wav_to_float(f.read())
        if rate != 32000 or not 0 < len(audio) < 2 * rate:
            return None
        return audio * .55
    except (OSError, wave.Error, EOFError):
        log.warning("唤醒音不可用，仍可正常识别")
        return None


def _play_ack(audio):
    try:
        import sounddevice as sd
        with sd.OutputStream(samplerate=32000, channels=1, dtype="float32") as output:
            for pos in range(0, len(audio), 1600):
                if _restart.is_set():
                    break
                output.write(audio[pos:pos+1600, None])
    except Exception as exc:
        log.warning("唤醒音播放失败: %s", type(exc).__name__)


def _reduce_ack_echo(samples, ack):
    # Align the known playback to the microphone. Never mute a fixed interval:
    # speech beginning immediately after the keyword must remain available.
    ref = ack[:(len(ack)//2)*2].reshape(-1, 2).mean(axis=1)
    if len(samples) < len(ref) or not len(ref):
        return
    recording = samples[:len(ref) + SAMPLE_RATE//2]
    size = 1 << (len(recording) + len(ref) - 1).bit_length()
    corr = np.fft.irfft(np.fft.rfft(recording, size) * np.fft.rfft(ref[::-1], size), size)
    scores = corr[len(ref)-1:len(recording)]
    start = int(np.argmax(np.abs(scores)))
    segment = samples[start:start+len(ref)]
    power = float(ref @ ref)
    if power and abs(scores[start]) > .16 * np.sqrt(power * (segment @ segment)):
        segment -= ref * (scores[start] / power)


def _on_wake(keyword: str, blocks: queue.Queue, cfg: dict[str, Any], pre: list[np.ndarray]) -> None:
    with _voice_turn():
        _show_caption("")
        ack = cfg.get("_ack")
        if ack is None:
            _handle_turn(keyword, blocks, cfg, pre)
            return
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix="wake-voice") as pool:
            future = pool.submit(_play_ack, ack)
            _handle_turn(keyword, blocks, cfg, pre, future)


def _handle_turn(keyword: str, blocks: queue.Queue, cfg: dict[str, Any], pre: list[np.ndarray], ack_job=None) -> None:
    """命中唤醒词后：录一段指令 → 识别 → 执行 → 朗读。"""
    _set("capturing", last_wake=keyword, last_text="", last_reply="")
    log.info("唤醒: %s", keyword)

    collected: list[np.ndarray] = list(pre or [])
    pre_ms = int(sum(len(b) for b in collected) / SAMPLE_RATE * 1000)
    captured_ms = pre_ms
    silence_ms = 0
    max_ms = int(float(cfg["max_command_seconds"]) * 1000)
    silence_limit = int(cfg["silence_ms"])
    grace_ms = int(cfg.get("grace_ms", 1500))
    if ack_job is not None:
        grace_ms += int(len(cfg["_ack"]) / 32)
    # 关键：预滚里必然有唤醒词本身，不能拿它当"用户已经在说指令"
    heard = False
    voiced_ms = 0
    gate = _SpeechGate(collected, detect=True)
    if gate.vad is not None:
        silence_limit = max(300, silence_limit - 150)

    # 设备中途断开时不可无限等待下一帧。
    deadline = time.monotonic() + max_ms / 1000
    while not _restart.is_set() and captured_ms < max_ms and time.monotonic() < deadline:
        try:
            block = _capture_block(blocks, .5)
        except queue.Empty:
            if _restart.is_set():
                return
            continue
        collected.append(block.copy())
        captured_ms += int(len(block) / SAMPLE_RATE * 1000)
        if gate.active(block):
            heard = True
            silence_ms = 0
            voiced_ms += int(len(block) / SAMPLE_RATE * 1000)
        elif heard:
            silence_ms += int(len(block) / SAMPLE_RATE * 1000)
            if silence_ms >= silence_limit and (ack_job is None or captured_ms-pre_ms >= 100 + len(cfg["_ack"]) // 32):
                break
        else:
            # 还没开始说指令：给 grace_ms 的等待窗口，说完唤醒词停顿一下很正常
            if captured_ms - pre_ms >= grace_ms:
                break

    if _restart.is_set():
        return
    if not collected or not heard or voiced_ms < 250:
        _set("listening", last_text="")
        # 只说了唤醒词：保持安静，不要抢话
        return

    audio = np.concatenate(collected)
    if ack_job is not None:
        ack_job.result()
        if _restart.is_set():
            return
        captured = audio[sum(map(len, pre or [])):]
        _reduce_ack_echo(captured, cfg["_ack"])
        # Playback alone must not trigger an LLM query or an app command.
        if len(captured) and np.max(np.abs(captured)) < .002:
            _set("listening", last_text="")
            return
    try:
        st = _asr.create_stream()
        st.accept_waveform(SAMPLE_RATE, audio)
        _asr.decode_stream(st)
        transcript = (st.result.text or "").strip()
        command = _strip_wake(transcript, keyword)
        if ack_job is not None:
            for echo in ("我在呢儿", "我在呢", "我在呐", "火灾呢"):
                if command.startswith(echo):
                    command = command[len(echo):]
                    break
        if transcript.endswith(("?", "？")) and command:
            command += "？"
    except Exception as e:
        log.warning("SenseVoice 识别失败: %s", type(e).__name__)
        command = ""

    if _restart.is_set():
        return
    if not command:
        _set("listening", last_text="")
        return

    full = keyword + command
    _set("thinking", last_text=command, last_wake=keyword)
    log.info("识别指令: %s", full)

    turn = {}
    try:
        result, played = _respond(full, turn)
        if played:
            if not _restart.is_set():
                _set("listening", last_reply=result.get("spoken", ""))
            return
    except Exception as e:
        log.warning("指令执行异常: %s", type(e).__name__)
        result = {"ok": False, "reason": "error", "spoken": "出了点问题。"}

    if _restart.is_set():
        if turn:
            voice_control.discard_voice_turn(turn)
        return
    spoken = str(result.get("spoken") or "")
    _set("speaking", last_reply=spoken or str(result.get("reason") or ""))
    if turn:
        if _speak(spoken) and not _restart.is_set():
            _confirm_app(turn, blocks)
        else:
            voice_control.discard_voice_turn(turn)
    elif spoken:
        _speak(spoken)
    else:
        _set("listening")


def _listen(cfg: dict[str, Any], kws) -> None:
    import sounddevice as sd
    from collections import deque

    cfg = dict(cfg, _ack=_load_ack())
    # 每次打开设备都使用独立队列，旧设备的残留帧不会进入新一轮识别。
    blocks = queue.Queue(maxsize=10*SAMPLE_RATE//WAKE_BLOCK)

    def callback(indata, frames, time_info, status):
        if _restart.is_set() or _state["state"] not in ("listening", "capturing"):
            return
        try:
            blocks.put_nowait(indata[:, 0].copy())
        except queue.Full:
            pass

    device = _pick_device(cfg)
    if device is None and not cfg.get("follow_default", True) and cfg.get("device"):
        raise RuntimeError("找不到所选麦克风")
    options = dict(samplerate=SAMPLE_RATE, channels=1, dtype="float32", device=device, callback=callback)
    with ExitStack() as stack:
        step = WAKE_BLOCK
        try:
            stream = stack.enter_context(sd.InputStream(blocksize=step, latency="low", **options))
        except Exception as error:
            log.warning("低延迟采集不可用，恢复兼容模式: %s", type(error).__name__)
            step = BLOCK
            stream = stack.enter_context(sd.InputStream(blocksize=step, **options))
        name = str(sd.query_devices(stream.device, "input")["name"])
        if _restart.is_set():
            return
        _set("listening", device=name, error="", wake_block_ms=step*1000//SAMPLE_RATE,
             input_latency_ms=round(getattr(stream, "latency", 0)*1000))
        log.info("开始监听: device=%s follow_default=%s", name, cfg.get("follow_default", True))
        kws_stream = kws.create_stream()
        recent = deque(maxlen=PRE_ROLL//step)
        gain = float(cfg.get("capture_gain", 1.0))
        last_block_at = last_check = time.monotonic()
        while not _restart.is_set():
            now = time.monotonic()
            if cfg.get("follow_default", True) and now - last_check >= 1:
                last_check = now
                if _default_input_index() != device:
                    return
            try:
                block = blocks.get(timeout=0.2)
            except queue.Empty:
                if time.monotonic() - last_block_at > 3:
                    log.info("3 秒收不到音频，重连")
                    return
                continue
            last_block_at = time.monotonic()
            recent.append(block)
            kws_stream.accept_waveform(SAMPLE_RATE, block if gain == 1 else block * gain)
            while not _restart.is_set() and kws.is_ready(kws_stream):
                kws.decode_stream(kws_stream)
                keyword = kws.get_result(kws_stream)
                if keyword:
                    history = np.concatenate(recent)
                    _on_wake(keyword, blocks, cfg, [history[j:j+BLOCK] for j in range(0,len(history),BLOCK)])
                    # 清除识别和朗读期间的残留帧，避免桌宠再次唤醒自己。
                    recent.clear()
                    while True:
                        try:
                            blocks.get_nowait()
                        except queue.Empty:
                            break
                    kws_stream = kws.create_stream()
                    last_block_at = time.monotonic()
                    break


def _loop() -> None:
    global _running, _thread
    while True:
        with _control:
            if not _running:
                _thread = None
                if _state["state"] != "error":
                    _set("idle", device="")
                return
            _restart.clear()
            cfg, kws = _cfg(), _kws
        try:
            _listen(cfg, kws)
        except Exception as e:
            log.warning("监听失败: %s", e)
            with _control:
                if not _restart.is_set():
                    _running = False
                    _set("error", device="", error="麦克风监听失败：" + str(e))
        _restart.wait(0.2)


def _resample(a: np.ndarray, rate: int) -> np.ndarray:
    if rate == SAMPLE_RATE or a.size == 0:
        return a
    n = int(len(a) * SAMPLE_RATE / rate)
    return np.interp(np.linspace(0, len(a) - 1, n), np.arange(len(a)), a).astype(np.float32)


_ACTIONS = ("打开", "启动", "开启", "帮我打开", "帮我开", "帮我查", "查一下", "查询", "搜索", "告诉我")


def _strip_wake(text: str, wake: str) -> str:
    """去掉转写开头残留的唤醒词（KWS 预滚会把唤醒词带进 ASR）。

    处理三种情况：
    1. 开头就是唤醒词（含同音容错）→ 去掉；
    2. 开头是与唤醒词拼音相近的残片（如「小圆」对应「小元宵」）→ 去掉；
    3. 唤醒词残片后面紧跟动作词（打开/查询…）→ 从动作词开始。
    """
    if not text:
        return text
    t = text.strip()

    n = voice_control._norm(t)
    w = voice_control._norm(wake)
    if not n or not w:
        return n
    # KWS has already verified the wake phrase. SenseVoice sometimes substitutes 九 for 小.
    if w == "小元宵":
        for fragment in ("九元宵", "小云箱", "小冰箱", "小云宵", "云箱", "云霄", "云宵"):
            if n.startswith(fragment) and n[len(fragment):].startswith(_ACTIONS):
                return n[len(fragment):]
    # 完整词、尾部变体和纯唤醒都可能出现在预滚里。
    for variant in _wake_variants(w):
        if n.startswith(variant):
            return n[len(variant):]
    if n.startswith(_ACTIONS):
        return n
    # 同音残片只删除实际命中的字，不能吞掉「今天」「不要」等后续内容。
    for cut in range(min(len(n), len(w)), 1, -1):
        if any(voice_control._pinyin_ratio(n[:cut], part) == 1.0
               for part in (w[:cut], w[-cut:])):
            return n[cut:]
    phrase, rest = voice_control.match_wake(t)
    if phrase:
        return rest
    return n


def process_wav(data: bytes) -> dict[str, Any]:
    """把一段 WAV 走完整条链路（KWS → 录指令 → SenseVoice → 执行），不播放。

    用于面板「测试」与自动化验证：不依赖扬声器/麦克风。
    """
    with _control:
        _load_models()
        kws = _kws
    audio, rate = _wav_to_float(data)
    audio = _resample(audio, rate)
    if audio.size < SAMPLE_RATE * 0.3:
        return {"ok": False, "reason": "too_short", "wake": "", "command": ""}

    stream = kws.create_stream()
    wake = ""
    hit_offset = 0
    step = WAKE_BLOCK
    for i in range(0, len(audio), step):
        chunk = audio[i:i + step]
        stream.accept_waveform(SAMPLE_RATE, chunk)
        while kws.is_ready(stream):
            kws.decode_stream(stream)
            r = kws.get_result(stream)
            if r:
                wake = r
                hit_offset = i + len(chunk)
                kws.reset_stream(stream)
                break
        if wake:
            break

    if not wake:
        return {"ok": False, "reason": "not_triggered", "wake": "", "command": "", "text": ""}

    # KWS 有 300ms 左右的检测延迟，指令要往前多留一点，否则会吞掉「打开」
    start = max(0, hit_offset - PRE_ROLL)
    rest = audio[start:]
    command = ""
    if rest.size > SAMPLE_RATE * 0.2:
        st = _asr.create_stream()
        st.accept_waveform(SAMPLE_RATE, rest)
        _asr.decode_stream(st)
        command = (st.result.text or "").strip()
    question = command.endswith(("?", "？"))
    command = _strip_wake(command, wake)
    if question and command:
        command += "？"

    full = wake + command
    try:
        import asyncio
        result = asyncio.run(voice_control.handle(full))
    except Exception as e:
        return {"ok": False, "reason": "error", "wake": wake, "command": command,
                "error": type(e).__name__, "text": full}
    return {"ok": bool(result.get("ok")), "wake": wake, "command": command,
            "text": full, "result": result}


def start(device: str | None = None) -> dict[str, Any]:
    global _thread, _running
    with _control:
        cfg = _cfg()
        if device is not None:
            want = str(device).strip()
            if want != cfg.get("device") or bool(cfg.get("follow_default")) != (not want):
                _save_cfg({"device": want, "follow_default": not want})
                _restart.set()
        previous = _kws
        try:
            _load_models()
        except Exception as e:
            _running = False
            _restart.set()
            _set("error", error="模型加载失败：" + str(e))
            return status()
        if not _running or previous is not _kws or _restart.is_set():
            _running = True
            _restart.set()
            _set("starting", error="", device="")
            if _thread is None:
                _thread = threading.Thread(target=_loop, daemon=True)
                _thread.start()
    return status()


def _watch_client(handle: int) -> None:
    """使用进程句柄识别启动监听的客户端，退出或崩溃后释放麦克风。"""
    import _winapi
    try:
        while True:
            result = _winapi.WaitForSingleObject(handle, 500)
            with _control:
                if _owner != handle:
                    return
                if result != _winapi.WAIT_TIMEOUT or not _running:
                    if _running:
                        stop()
                    return
    finally:
        _winapi.CloseHandle(handle)


def start_for_client(device: str | None, pid: int | None) -> dict[str, Any]:
    global _owner
    with _control:
        if pid is None:
            _owner = None
            return start(device)
        import _winapi
        handle = _winapi.OpenProcess(_winapi.SYNCHRONIZE, False, pid)
        try:
            if _winapi.WaitForSingleObject(handle, 0) != _winapi.WAIT_TIMEOUT:
                raise ValueError("客户端已退出")
            result = start(device)
            _owner = handle
            threading.Thread(target=_watch_client, args=(handle,), daemon=True).start()
            return result
        except Exception:
            if _owner == handle:
                stop()
            _winapi.CloseHandle(handle)
            raise


def stop() -> dict[str, Any]:
    global _running, _owner
    with _control:
        _owner = None
        _running = False
        _restart.set()
        _set("idle", error="", device="")
    return status()


def status() -> dict[str, Any]:
    with _lock:
        out = dict(_state)
        out["running"] = _running
    cfg = _cfg()
    out["devices"] = _devices()
    out["kws_ready"] = _kws is not None
    out["asr_ready"] = _asr is not None
    out["vad"] = "silero" if _vad_config is not None else "energy"
    out["app_strategy"] = "exact-confirm-v1"
    out["follow_default"] = bool(cfg.get("follow_default", True))
    out["preferred"] = str(cfg.get("device") or "")
    try:
        import sounddevice as sd
        d = sd.default.device[0]
        out["system_default"] = str(sd.query_devices(d).get("name", d)) if d is not None and int(d) >= 0 else ""
    except Exception:
        out["system_default"] = ""
    return out


def _devices() -> list[dict[str, Any]]:
    try:
        import sounddevice as sd
        return [
            {"index": i, "name": str(d.get("name", "")),
             "input": int(d.get("max_input_channels", 0))}
            for i, d in enumerate(sd.query_devices())
            if int(d.get("max_input_channels", 0)) > 0
        ]
    except Exception:
        return []
