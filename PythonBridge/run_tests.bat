@echo off
chcp 65001 >nul
cd /d "%~dp0.."
echo Running WorldBox AI Gods Bridge tests...
py -3 -m unittest discover -s tests -t . -v
if errorlevel 1 pause
