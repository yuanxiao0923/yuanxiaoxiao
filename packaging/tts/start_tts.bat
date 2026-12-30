@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

echo ============================================================
echo  MateEngine 语音模块 - GPT-SoVITS 本地服务（自带运行环境）
echo  首次加载约 20-40 秒，CPU 推理
echo ============================================================

if not exist "%~dp0app\api_v2.py" (
  echo [错误] 缺少 TTS\app，请重新解压完整分享包。
  pause
  exit /b 1
)

set "PY=%~dp0app\runtime\python.exe"
if not exist "%PY%" (
  echo [提示] 没找到自带运行环境，尝试使用系统 python
  set "PY=python"
)

netstat -ano | findstr ":9880" | findstr "LISTENING" >nul 2>&1
if %errorlevel%==0 (
  echo [OK] 9880 已在监听，TTS 服务已经启动。
  echo      测试：http://127.0.0.1:9880/docs
  pause
  exit /b 0
)

cd /d "%~dp0app"
set "PYTHONUTF8=1"
echo 启动中… 保持此窗口打开，关闭即停止服务。
echo ------------------------------------------------------------
"%PY%" -u api_v2.py -a 127.0.0.1 -p 9880 -c GPT_SoVITS/configs/tts_infer.yaml
echo ------------------------------------------------------------
echo [退出] 服务已停止。
pause
