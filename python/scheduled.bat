@echo off
rem Telegram forwarder without menu: for Windows Task Scheduler and autostart.
rem What to do is set in config.ini, section [auto] (or in menu item 16).
rem Unlike start.bat it does not wait for a key press at the end.
cd /d "%~dp0"
chcp 65001 >nul
set PYTHONIOENCODING=utf-8

if not exist ".venv\Scripts\python.exe" (
    echo Run start.bat once first: it creates the Python environment and logs in to Telegram.
    exit /b 1
)

if "%~1"=="" (
    ".venv\Scripts\python.exe" forwarder.py --auto
) else (
    ".venv\Scripts\python.exe" forwarder.py %*
)
