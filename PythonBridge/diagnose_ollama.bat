@echo off
chcp 65001 >nul
cd /d "%~dp0"
where py >nul 2>nul
if not errorlevel 1 (
  py -3 diagnose_ollama.py
) else (
  python diagnose_ollama.py
)
