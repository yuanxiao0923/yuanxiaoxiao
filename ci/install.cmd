@echo off
setlocal
cd /d "%~dp0"
where py >nul 2>&1
if errorlevel 1 (
    python -m venv .venv
) else (
    py -3.12 -m venv .venv
)
if errorlevel 1 exit /b 1
".venv\Scripts\python.exe" -c "import sys; assert sys.version_info[:2]==(3,12) and sys.maxsize>2**32, 'Requires Python 3.12 x64'"
if errorlevel 1 exit /b 1
".venv\Scripts\python.exe" -m pip install --no-index --find-links wheels --require-hashes -r windows-py312.lock
if errorlevel 1 exit /b 1
".venv\Scripts\python.exe" -m pip check
if errorlevel 1 exit /b 1
if not exist "CompanionServer\.env" copy /Y "CompanionServer\.env.example" "CompanionServer\.env" >nul
echo Ready. See WINDOWS.md and run start.cmd.
