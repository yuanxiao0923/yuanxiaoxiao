@echo off
chcp 65001 >nul
title MateEngine Companion Server - DO NOT CLOSE
cd /d "%~dp0"

echo ==========================================================
echo   MateEngine Companion Server
echo   URL: http://127.0.0.1:8766
echo   *** DO NOT CLOSE THIS WINDOW ***
echo   Closing it stops the service.
echo ==========================================================
echo.

REM ---- 0. Python check ----
where python >nul 2>&1
if errorlevel 1 (
  echo [ERROR] python not found. Install Python 3.10+ with "Add to PATH".
  echo.
  pause
  exit /b 1
)

REM ---- 1. Dependency check ----
python -c "import fastapi, uvicorn, httpx" >nul 2>&1
if errorlevel 1 (
  echo [INFO] Installing missing dependencies...
  python -m pip install -r requirements.txt
  if errorlevel 1 (
    echo [ERROR] pip install failed. Screenshot the red text above.
    echo.
    pause
    exit /b 1
  )
)

REM ---- 2. Already running? Do not start a second instance ----
netstat -ano | findstr ":8766" | findstr "LISTENING" >nul 2>&1
if not errorlevel 1 (
  echo [INFO] Port 8766 is already listening - service is already running.
  echo        Go back to the pet: switch away from the Persona tab,
  echo        then switch back to refresh it. Do not open a second window.
  echo.
  pause
  exit /b 0
)

REM ---- 3. Key status ----
if not exist .env (
  echo [INFO] No .env found - running in MOCK mode (local fake replies).
  echo        For a real model: open the Key tab in the pet,
  echo        paste your API key and save. It takes effect immediately.
  echo.
)

echo [STARTING] Success line is: Uvicorn running on http://127.0.0.1:8766
echo             Then go back to the pet and re-open the Persona tab.
echo.

python main.py
set EXITCODE=%errorlevel%

echo.
echo ==========================================================
echo [STOPPED] exit code=%EXITCODE%
if not "%EXITCODE%"=="0" (
  echo   python failed. Screenshot the error above. Common causes:
  echo   1) port 8766 taken  2) missing deps  3) antivirus blocked it
) else (
  echo   Service ended normally (Ctrl+C or window closed).
)
echo ==========================================================
echo.
pause
