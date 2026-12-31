@echo off
setlocal
cd /d "%~dp0"
set "PYTHONUTF8=1"
set "PY=%CD%\.venv\Scripts\python.exe"
if not exist "%PY%" (
    echo Please run install.cmd first.
    exit /b 1
)
pushd CompanionServer
start "Yuanxiao Voice Gateway" "%PY%" -c "import config,voice_gateway as g; g.uvicorn.run(g.app,host='127.0.0.1',port=g.PORT)"
start "Yuanxiao Companion" "%PY%" -c "import config,main,uvicorn; uvicorn.run(main.app,host='127.0.0.1',port=config.PORT)"
popd
if exist "App\MateEngineX.exe" start "Yuanxiao" /D "App" "%CD%\App\MateEngineX.exe"
