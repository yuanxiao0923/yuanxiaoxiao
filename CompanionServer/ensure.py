# -*- coding: utf-8 -*-
"""Idempotent one-shot starter for the three MateEngineX companion services.

Checks each port; if nothing is listening, spawns that service with
CREATE_NO_WINDOW (no console) and exits immediately. Safe to call repeatedly:
an already-running service is never duplicated. Intended to be invoked by
Task Scheduler every minute and by the Startup-folder VBS on login.

  8766  CompanionServer  (chat / persona / LLM gateway)
  9880  GPT-SoVITS       (fine-tuned TTS, Radeon / CPU)
  8765  Voice Gateway    (multipart /tts -> JSON /tts)
"""
import os
import socket
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.abspath(__file__))
PY = r"D:\GPT-SoVITS-Win\venv\Scripts\python.exe"
GPT_DIR = r"D:\GPT-SoVITS"
LOG_DIR = os.path.join(ROOT, "logs")
CREATE_NO_WINDOW = 0x08000000

RADEON_START = r"D:\GPT-SoVITS-Win\rx7800\start.py"
TTS_ENTRY = RADEON_START if os.path.isfile(RADEON_START) else "api_v2.py"
SERVICES = [
    dict(name="companion", port=8766, args=["main.py"], cwd=ROOT, log="companion.log"),
    dict(name="tts", port=9880, args=[
        TTS_ENTRY, "-a", "127.0.0.1", "-p", "9880",
        "-c", "D:/GPT-SoVITS-Win/rx7800/pet.yaml"], cwd=GPT_DIR, log="tts.log"),
    dict(name="gateway", port=8765, args=["voice_gateway.py"], cwd=ROOT, log="gateway.log"),
]


def log(msg):
    try:
        os.makedirs(LOG_DIR, exist_ok=True)
        with open(os.path.join(LOG_DIR, "ensure.log"), "a", encoding="utf-8") as f:
            f.write("%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), msg))
    except Exception:
        pass


def listening(port):
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.settimeout(0.4)
        return s.connect_ex(("127.0.0.1", port)) == 0


def recently_spawned(name, window=120.0):
    """Avoid spawning twice while a just-started service is still loading
    (GPT-SoVITS takes ~1min to bind). Uses a per-service timestamp file."""
    p = os.path.join(LOG_DIR, name + ".starting")
    try:
        return time.time() - os.path.getmtime(p) < window
    except OSError:
        return False


def mark_spawned(name):
    try:
        with open(os.path.join(LOG_DIR, name + ".starting"), "w") as f:
            f.write("1")
    except OSError:
        pass


def main():
    os.makedirs(LOG_DIR, exist_ok=True)
    for svc in SERVICES:
        if listening(svc["port"]):
            continue
        if recently_spawned(svc["name"]):
            continue
        if not os.path.isfile(PY) or not os.path.isdir(svc["cwd"]):
            log("[ERROR] missing python or cwd for %s" % svc["name"])
            continue
        try:
            with open(os.path.join(LOG_DIR, svc["log"]), "a", encoding="utf-8") as out:
                p = subprocess.Popen(
                    [PY] + svc["args"], cwd=svc["cwd"],
                    stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT,
                    creationflags=CREATE_NO_WINDOW, close_fds=True,
                )
            mark_spawned(svc["name"])
            log("[START] %s port %s pid %s" % (svc["name"], svc["port"], p.pid))
        except Exception as e:
            log("[ERROR] %s: %s" % (svc["name"], e))
    sys.exit(0)


if __name__ == "__main__":
    main()
