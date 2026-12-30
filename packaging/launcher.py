"""MateEngine 分享包启动器。

用法：
    python launcher.py start    启动语音服务 + 桌宠
    python launcher.py stop     停止全部
    python launcher.py status   查看状态

不需要第三方依赖；服务本身需要 requirements.txt 里的包。
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
import urllib.request

ROOT = os.path.dirname(os.path.abspath(__file__))
SERVER = os.path.join(ROOT, "CompanionServer")
APP = os.path.join(ROOT, "App", "MateEngineX.exe")
TTS_APP = os.path.join(ROOT, "TTS", "app")
TTS_PY = os.path.join(TTS_APP, "runtime", "python.exe")
LOGS = os.path.join(ROOT, "logs")
PIDS = os.path.join(LOGS, "pids.json")

CREATIONFLAGS = 0x00000008 | 0x00000200  # DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP


def _load_env() -> None:
    path = os.path.join(SERVER, ".env")
    if not os.path.isfile(path):
        example = os.path.join(SERVER, ".env.example")
        if os.path.isfile(example):
            with open(example, "r", encoding="utf-8") as f:
                data = f.read()
            with open(path, "w", encoding="utf-8") as f:
                f.write(data)
            print("[launcher] 已从 .env.example 生成 CompanionServer/.env，记得填 API Key")
    if not os.path.isfile(path):
        return
    with open(path, "r", encoding="utf-8") as f:
        for raw in f:
            line = raw.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            key, _, value = line.partition("=")
            key, value = key.strip(), value.strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
                value = value[1:-1]
            if key and key not in os.environ:
                os.environ[key] = value
    os.environ.setdefault("COMPANION_BASE_DIR", SERVER)


def _health(url: str, timeout: float = 2.0) -> bool:
    try:
        with urllib.request.urlopen(url, timeout=timeout) as r:
            return 200 <= getattr(r, "status", 200) < 300
    except Exception:
        return False


def _wait(url: str, seconds: float) -> bool:
    deadline = time.time() + seconds
    while time.time() < deadline:
        if _health(url):
            return True
        time.sleep(0.5)
    return False


def _spawn(args, cwd, log_name):
    os.makedirs(LOGS, exist_ok=True)
    log_path = os.path.join(LOGS, log_name)
    log = open(log_path, "ab", buffering=0)
    proc = subprocess.Popen(args, cwd=cwd, stdout=log, stderr=subprocess.STDOUT,
                            creationflags=CREATIONFLAGS, close_fds=True)
    return proc


def _read_pids() -> dict:
    try:
        with open(PIDS, "r", encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return {}


def _write_pids(data: dict) -> None:
    os.makedirs(LOGS, exist_ok=True)
    with open(PIDS, "w", encoding="utf-8") as f:
        json.dump(data, f)


def _apply_preset() -> None:
    """首次启动时套用作者本机的界面/功能设置（只写一次，之后尊重用户自己的修改）。"""
    marker = os.path.join(LOGS, ".preset_applied")
    if os.path.exists(marker):
        return
    os.makedirs(LOGS, exist_ok=True)
    reg = os.path.join(ROOT, "presets", "companion_prefs.reg")
    if os.path.isfile(reg):
        try:
            subprocess.run(["reg", "import", reg], capture_output=True, check=False)
            print("[launcher] 已导入界面预设（与作者本机一致）")
        except Exception:
            pass
    settings = os.path.join(ROOT, "presets", "settings.json")
    if os.path.isfile(settings):
        local = os.path.join(os.environ.get("USERPROFILE", ""),
                             "AppData", "LocalLow", "Shinymoon", "MateEngineX")
        dst = os.path.join(local, "settings.json")
        if not os.path.isfile(dst):
            try:
                os.makedirs(local, exist_ok=True)
                shutil.copy2(settings, dst)
                print("[launcher] 已套用桌宠画面/音量设置")
            except Exception:
                pass
    try:
        with open(marker, "w", encoding="utf-8") as f:
            f.write("done\n")
    except Exception:
        pass


def _tts_url() -> str:
    return os.environ.get("GPT_SOVITS_URL", "http://127.0.0.1:9880").rstrip("/")


def _tts_autostart() -> bool:
    flag = os.environ.get("TTS_AUTOSTART", "1").strip().lower()
    return flag not in ("0", "off", "false", "no") and os.path.isfile(TTS_PY)


def _spawn_tts():
    from urllib.parse import urlparse
    port = urlparse(_tts_url()).port or 9880
    env = dict(os.environ)
    env["PYTHONUTF8"] = "1"
    os.makedirs(LOGS, exist_ok=True)
    log = open(os.path.join(LOGS, "tts.log"), "ab", buffering=0)
    return subprocess.Popen(
        [TTS_PY, "-u", "api_v2.py", "-a", "127.0.0.1", "-p", str(port),
         "-c", "GPT_SoVITS/configs/tts_infer.yaml"],
        cwd=TTS_APP, stdout=log, stderr=subprocess.STDOUT,
        creationflags=CREATIONFLAGS, env=env, close_fds=True)


def start() -> int:
    _load_env()
    _apply_preset()
    pids = _read_pids()
    py = sys.executable

    tts_up = _health(_tts_url() + "/docs")
    if tts_up:
        print("[launcher] TTS 已在运行")
    elif _tts_autostart():
        print("[launcher] 启动语音合成（首次加载 20-40 秒）…")
        pids["tts"] = _spawn_tts().pid
    else:
        print("[launcher] 跳过 TTS（未找到 TTS/app/runtime 或 TTS_AUTOSTART=0）")

    if _health("http://127.0.0.1:8765/health"):
        print("[launcher] 语音网关已在运行")
    else:
        print("[launcher] 启动语音网关 …")
        pids["gateway"] = _spawn([py, "voice_gateway.py"], SERVER, "gateway.log").pid

    if _health("http://127.0.0.1:8766/health"):
        print("[launcher] CompanionServer 已在运行")
    else:
        print("[launcher] 启动 CompanionServer …")
        pids["companion"] = _spawn([py, "main.py"], SERVER, "companion.log").pid

    ok_gw = _wait("http://127.0.0.1:8765/health", 60)
    ok_sv = _wait("http://127.0.0.1:8766/health", 90)
    print("[launcher] 网关 %s，主服务 %s" % ("OK" if ok_gw else "失败",
                                             "OK" if ok_sv else "失败"))

    if not tts_up:
        if "tts" in pids:
            print("[launcher] 等待 TTS 就绪（最多 180 秒）…")
            if _wait(_tts_url() + "/docs", 180):
                print("[launcher] TTS OK，动态语音使用原音色")
            else:
                print("[launcher] TTS 未就绪，动态语音将使用系统语音兜底")
        else:
            print("[launcher] 未启动 TTS，动态语音使用系统语音兜底")

    if not os.path.isfile(APP):
        print("[launcher] 找不到 App\\MateEngineX.exe")
        return 1
    print("[launcher] 启动桌宠 …")
    pids["app"] = subprocess.Popen([APP], cwd=os.path.dirname(APP)).pid
    _write_pids(pids)
    print("[launcher] 已启动。关闭请运行 stop.bat")
    return 0 if (ok_gw and ok_sv) else 1


def stop() -> int:
    pids = _read_pids()
    for name in ("app", "companion", "gateway", "tts"):
        pid = pids.get(name)
        if not pid:
            continue
        try:
            subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                           capture_output=True, check=False)
            print("[launcher] 已停止 %s (pid %s)" % (name, pid))
        except Exception as e:
            print("[launcher] 停止 %s 失败: %s" % (name, e))
    try:
        subprocess.run(["taskkill", "/IM", "MateEngineX.exe", "/F"],
                       capture_output=True, check=False)
    except Exception:
        pass
    _write_pids({})
    return 0


def status() -> int:
    print("gateway     :", "OK" if _health("http://127.0.0.1:8765/health") else "未运行")
    print("companion   :", "OK" if _health("http://127.0.0.1:8766/health") else "未运行")
    print("tts         :", "OK" if _health(_tts_url() + "/docs") else "未运行")
    print("pet running :", any(p.get("app") for p in [_read_pids()]))
    return 0


def main() -> int:
    cmd = sys.argv[1] if len(sys.argv) > 1 else "start"
    if cmd == "start":
        return start()
    if cmd == "stop":
        return stop()
    if cmd == "status":
        return status()
    print(__doc__)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
