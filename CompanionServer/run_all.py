# -*- coding: utf-8 -*-
"""One-click launcher for the three local services used by MateEngineX.

Starts each service in its own console window so you can see logs and close
them individually. Existing listeners are detected and skipped.

  8766  CompanionServer  (chat / persona / LLM gateway)
  9880  GPT-SoVITS       (fine-tuned v2Pro TTS, Radeon / CPU)
  8765  voice_gateway    (multipart /tts -> GPT-SoVITS JSON /tts)
"""
import os
import socket
import subprocess
import sys

ROOT = os.path.dirname(os.path.abspath(__file__))
VOICE_ENV = r"D:\GPT-SoVITS-Win\venv\Scripts\python.exe"
GPTSOVITS_DIR = r"D:\GPT-SoVITS"

RADEON_START = r"D:\GPT-SoVITS-Win\rx7800\start.py"
TTS_ENTRY = RADEON_START if os.path.isfile(RADEON_START) else "api_v2.py"
SERVICES = [
    (8766, "CompanionServer (8766)", sys.executable,
     ["-u", "main.py"], ROOT),
    (9880, "GPT-SoVITS TTS (9880)", VOICE_ENV,
     ["-u", TTS_ENTRY, "-a", "127.0.0.1", "-p", "9880",
      "-c", "GPT_SoVITS/configs/tts_infer.yaml"], GPTSOVITS_DIR),
    (8765, "Voice Gateway (8765)", VOICE_ENV,
     ["-u", "voice_gateway.py"], ROOT),
]


def listening(port):
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.settimeout(0.4)
        return s.connect_ex(("127.0.0.1", port)) == 0


def main():
    print("MateEngine voice stack launcher")
    print("=" * 56)
    for port, name, py, args, cwd in SERVICES:
        if listening(port):
            print("[SKIP ] %-26s port %s already listening" % (name, port))
            continue
        if not os.path.isfile(py):
            print("[ERROR] %-26s python not found: %s" % (name, py))
            continue
        if not os.path.isdir(cwd):
            print("[ERROR] %-26s dir not found: %s" % (name, cwd))
            continue
        env = dict(os.environ, PYTHONUTF8="1")
        try:
            subprocess.Popen([py] + args, cwd=cwd, env=env,
                             creationflags=subprocess.CREATE_NEW_CONSOLE)
            print("[START] %-26s port %s" % (name, port))
        except Exception as e:
            print("[ERROR] %-26s %s" % (name, e))
    print("=" * 56)
    print("Three console windows will appear. DO NOT CLOSE THEM.")
    print("GPT-SoVITS (9880) needs a moment to warm up.")
    print("Then start MateEngineX.exe and enable [voice] in Settings.")
    print("=" * 56)
    input("Press Enter to close this launcher (services keep running)... ")


if __name__ == "__main__":
    main()
