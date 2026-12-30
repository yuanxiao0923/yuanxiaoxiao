@echo off
setlocal
cd /d "%~dp0"
if exist ".venv\Scripts\python.exe" (
  ".venv\Scripts\python.exe" launcher.py start
) else (
  echo [提示] 还没有安装依赖，正在运行 install.bat 的等价步骤...
  python launcher.py start
)
echo.
pause
