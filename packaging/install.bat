@echo off
setlocal
cd /d "%~dp0"
echo ============================================
echo  MateEngine 分享包 - 安装依赖
echo  需要 Windows 10/11 64 位 + Python 3.10-3.12
echo ============================================
where py >nul 2>nul
if %errorlevel%==0 (
  set "PY=py -3"
) else (
  set "PY=python"
)
%PY% --version
if errorlevel 1 (
  echo.
  echo [错误] 没有找到 Python。请先安装 Python 3.10-3.12 并勾选 "Add to PATH"。
  pause
  exit /b 1
)
%PY% -m venv .venv
if not exist ".venv\Scripts\python.exe" (
  echo [错误] 创建虚拟环境失败。
  pause
  exit /b 1
)
echo 正在安装依赖（首次约 200MB，国内网络慢可加镜像，见 README）...
".venv\Scripts\python.exe" -m pip install --upgrade pip
".venv\Scripts\python.exe" -m pip install -r requirements.txt
if errorlevel 1 goto fail
if not exist "CompanionServer\.env" copy /y "CompanionServer\.env.example" "CompanionServer\.env" >nul
echo.
echo [完成] 请编辑 CompanionServer\.env 填入大模型 API Key，然后双击 start.bat。
pause
exit /b 0
:fail
echo.
echo [错误] 依赖安装失败，请检查网络。可尝试：
echo   .venv\Scripts\python.exe -m pip install -r requirements.txt -i https://pypi.tuna.tsinghua.edu.cn/simple
pause
exit /b 1
