# -*- coding: utf-8 -*-
"""One-click launcher for the whole MateEngineX companion stack.

Starts (idempotently, all hidden):
  8766  CompanionServer
  9880  GPT-SoVITS TTS
  8765  Voice Gateway
  watchdog.py         (60s keep-alive)
  MateEngineX.exe     (the pet, only if not already running)

Invoked by the desktop .bat via pythonw (no console window).
Every component is checked before spawn: double-clicking twice never
creates duplicates. Exits immediately after spawning.
"""
import os
import socket
import subprocess
import time

ROOT = os.path.dirname(os.path.abspath(__file__))
PET_EXE = r"D:\Mate-Engine-main\Builds\Windows\MateEngineX.exe"
PY = r"D:\GPT-SoVITS-Win\venv\Scripts\python.exe"
PYW = r"D:\GPT-SoVITS-Win\venv\Scripts\pythonw.exe"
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
        with open(os.path.join(LOG_DIR, "launch_all.log"), "a", encoding="utf-8") as f:
            f.write("%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), msg))
    except Exception:
        pass


def listening(port):
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.settimeout(0.4)
        return s.connect_ex(("127.0.0.1", port)) == 0


def marked_recently(name, window=120.0):
    p = os.path.join(LOG_DIR, name + ".starting")
    try:
        return time.time() - os.path.getmtime(p) < window
    except OSError:
        return False


def mark(name):
    try:
        with open(os.path.join(LOG_DIR, name + ".starting"), "w") as f:
            f.write("1")
    except OSError:
        pass


def process_output(args):
    """Run a process listing command; decode GBK-safe. Returns text (may be '')."""
    try:
        r = subprocess.run(args, capture_output=True, timeout=8)
        raw = (r.stdout or b"")
        for enc in ("gbk", "utf-8", "latin-1"):
            try:
                return raw.decode(enc)
            except UnicodeDecodeError:
                continue
        return ""
    except Exception:
        return ""


def spawn(py, args, cwd, logfile=None):
    kw = dict(cwd=cwd, stdin=subprocess.DEVNULL,
              creationflags=CREATE_NO_WINDOW, close_fds=True)
    if logfile:
        os.makedirs(LOG_DIR, exist_ok=True)
        out = open(os.path.join(LOG_DIR, logfile), "a", encoding="utf-8")
        kw["stdout"] = out
        kw["stderr"] = subprocess.STDOUT
        try:
            p = subprocess.Popen([py] + args, **kw)
            return p
        finally:
            out.close()
    else:
        return subprocess.Popen([py] + args, **kw)


def main():
    log("=== launch_all start ===")

    # 1) services
    for svc in SERVICES:
        if listening(svc["port"]):
            log("SKIP %s (already up)" % svc["name"])
            continue
        if marked_recently(svc["name"]):
            log("SKIP %s (recently spawned)" % svc["name"])
            continue
        if not os.path.isfile(PY) or not os.path.isdir(svc["cwd"]):
            log("ERROR missing python/cwd for %s" % svc["name"])
            continue
        try:
            p = spawn(PY, svc["args"], svc["cwd"], svc["log"])
            mark(svc["name"])
            log("START %s pid=%s" % (svc["name"], p.pid))
        except Exception as e:
            log("ERROR %s: %s" % (svc["name"], e))

    # 2) watchdog (keep-alive). Single instance via a pid-alive check.
    try:
        import watchdog  # noqa: F401  (only to locate path)
        wd_path = os.path.join(ROOT, "watchdog.py")
    except Exception:
        wd_path = os.path.join(ROOT, "watchdog.py")
    if os.path.isfile(wd_path) and os.path.isfile(PYW):
        try:
            # Single-instance guard: lock stores the watchdog PID. Verify the
            # PID is actually alive before skipping; stale locks are ignored.
            lock = os.path.join(LOG_DIR, "watchdog.lock")
            alive = False
            try:
                with open(lock) as f:
                    old_pid = int(f.read().strip())
                out = process_output(["tasklist", "/FI", "PID eq %d" % old_pid, "/FO", "CSV", "/NH"])
                alive = "pythonw.exe" in out.lower()
            except (OSError, ValueError):
                pass
            if alive:
                log("SKIP watchdog (pid %d alive)" % old_pid)
            else:
                p = spawn(PYW, [wd_path], ROOT)
                log("START watchdog pid=%s" % p.pid)
        except Exception as e:
            log("ERROR watchdog: %s" % e)

    # 3) the pet itself. Check by process name, never duplicate.
    try:
        out = process_output(["tasklist", "/FI", "IMAGENAME eq MateEngineX.exe", "/FO", "CSV", "/NH"])
        if "MATEENGINEX.EXE" in out.upper():
            log("SKIP pet (already running)")
        elif os.path.isfile(PET_EXE):
            subprocess.Popen(
                [PET_EXE], cwd=os.path.dirname(PET_EXE),
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL, creationflags=CREATE_NO_WINDOW,
                close_fds=True,
            )
            log("START pet")
        else:
            log("ERROR pet exe missing: %s" % PET_EXE)
    except Exception as e:
        log("ERROR pet: %s" % e)

    log("=== launch_all done (TTS may need ~60s) ===")


if __name__ == "__main__":
    main()
