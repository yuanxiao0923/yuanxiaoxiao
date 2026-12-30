@echo off
chcp 65001 >nul 2>&1
title MateEngine Voice Gateway (port 8765)
cd /d "%~dp0"

set "PY=D:\GPT-SoVITS-Win\venv\Scripts\python.exe"
set "PORT=8765"
set PYTHONUTF8=1

echo ==========================================================
echo  MateEngine Voice Gateway  -  http://127.0.0.1:%PORT%
echo  Upstream: GPT-SoVITS api_v2 on http://127.0.0.1:9880
echo  DO NOT CLOSE THIS WINDOW (closing it stops the voice service)
echo ==========================================================
echo.

if not exist "%PY%" (
  echo [ERROR] Python not found: %PY%
  echo         Rebuild the CPU env first, or edit PY in this file.
  pause
  exit /b 1
)

netstat -ano | findstr /c:":%PORT% " | findstr /c:"LISTENING" >nul 2>&1
if not errorlevel 1 (
  echo [INFO] Port %PORT% is already listening - gateway is already running.
  echo        Do NOT start a second instance. This window will exit.
  echo.
  pause
  exit /b 0
)

netstat -ano | findstr /c:":9880 " | findstr /c:"LISTENING" >nul 2>&1
if errorlevel 1 (
  echo [WARN] GPT-SoVITS (port 9880) is NOT running yet.
  echo        Start  run-tts.bat  in the GPT-SoVITS folder first,
  echo        otherwise /tts will return 502.
  echo.
)

echo [INFO] Checking deps...
"%PY%" -c "import fastapi,uvicorn,httpx,multipart; print('deps OK')" >nul 2>&1
if errorlevel 1 (
  echo [ERROR] Missing python deps in %PY%
  pause
  exit /b 1
)

echo [INFO] Starting gateway. Wait for: Uvicorn running on http://127.0.0.1:%PORT%
echo.
"%PY%" -u voice_gateway.py
set RC=%ERRORLEVEL%

echo.
echo [ERROR] Gateway exited with code %RC%.
echo   - If it says 'address already in use', another instance is running.
echo   - If 9880 is offline, start run-tts.bat first.
echo   - See the traceback above for the real cause.
echo.
pause
