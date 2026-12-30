@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo Starting MateEngine Voice Server (dummy backend)...
set VOICE_STT_BACKEND=dummy
set VOICE_TTS_BACKEND=dummy
python voice_server.py
pause
