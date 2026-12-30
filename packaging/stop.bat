@echo off
setlocal
cd /d "%~dp0"
if exist ".venv\Scripts\python.exe" (
  ".venv\Scripts\python.exe" launcher.py stop
) else (
  python launcher.py stop
)
timeout /t 2 >nul
