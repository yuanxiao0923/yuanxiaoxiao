# -*- coding: utf-8 -*-
"""Lightweight always-on watchdog: runs ensure.py every 60 seconds.

Started hidden by the Startup-folder VBS. Unlike the earlier daemon.py, this
process NEVER spawns services itself - it only launches the short-lived,
idempotent ensure.py via pythonw. Each check is an independent process, so
there is no handle inheritance or stuck-child problem.

Stop it via Task Manager -> wscript.exe, or kill this pythonw process.
"""
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.abspath(__file__))
PYW = r"D:\GPT-SoVITS-Win\venv\Scripts\python.exe"  # console exe + CREATE_NO_WINDOW: has valid std handles
ENSURE = os.path.join(ROOT, "ensure.py")
CREATE_NO_WINDOW = 0x08000000
INTERVAL = 60.0


def main():
    # 登录脚本和桌面启动器共用进程级文件锁，进程退出时自动释放。
    import msvcrt
    logs = os.path.join(ROOT, "logs")
    os.makedirs(logs, exist_ok=True)
    with open(os.path.join(logs, "watchdog.instance"), "a+b") as lock:
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError:
            return
        with open(os.path.join(logs, "watchdog.lock"), "w") as f:
            f.write(str(os.getpid()))
        _run()


def _run():
    while True:
        try:
            subprocess.Popen(
                [PYW, ENSURE], cwd=ROOT,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=CREATE_NO_WINDOW, close_fds=True,
            )
        except Exception:
            pass
        time.sleep(INTERVAL)


if __name__ == "__main__":
    main()
