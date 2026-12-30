@echo off
chcp 65001 >nul 2>&1
title MateEngine Voice Stack Launcher
cd /d "%~dp0"
set PYTHONUTF8=1
python run_all.py
if errorlevel 1 pause
