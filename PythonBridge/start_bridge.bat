@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo Starting WorldBox AI Gods Bridge v1.1.0...
where py >nul 2>nul
if not errorlevel 1 (
  py -3 bridge_server.py
) else (
  python bridge_server.py
)
if errorlevel 1 echo Bridge exited with an error.
pause
