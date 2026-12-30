@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo Starting MateEngine Voice Server (faster-whisper STT + dummy TTS)...
set VOICE_STT_BACKEND=faster_whisper
set VOICE_DEVICE=cpu
REM 使用本地模型目录，绕过 HuggingFace 网络下载
set VOICE_STT_MODEL_DIR=%~dp0models\faster-whisper-base
set VOICE_TTS_BACKEND=dummy
python voice_server.py
pause
