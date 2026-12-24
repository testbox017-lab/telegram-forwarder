@echo off
rem Telegram forwarder: double-click to start.
cd /d "%~dp0"
chcp 65001 >nul
set PYTHONIOENCODING=utf-8

if not exist ".venv\Scripts\python.exe" (
    echo First start: creating Python environment...
    python -m venv .venv
    if errorlevel 1 (
        echo Python not found. Install Python 3.9+ from https://www.python.org and tick "Add to PATH".
        pause
        exit /b 1
    )
)

rem Install or update packages when requirements.txt has changed since the last install.
fc /b requirements.txt ".venv\requirements.installed" >nul 2>&1
if errorlevel 1 (
    echo Installing Python packages from requirements.txt...
    ".venv\Scripts\python.exe" -m pip install -r requirements.txt
    if not errorlevel 1 copy /y requirements.txt ".venv\requirements.installed" >nul
)

rem "& call if ..." on the same line: Ctrl+C pressed in the program (it returns to the menu)
rem also reaches cmd.exe, which would ask "Terminate batch job (Y/N)?" at exit. An invalid
rem CALL right after Python clears that pending Ctrl+C, so the window exits normally.
".venv\Scripts\python.exe" forwarder.py %* & call if ClearCtrlC 2>nul
echo.
pause
