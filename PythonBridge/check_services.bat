@echo off
chcp 65001 >nul
echo WorldBox AI Gods v1.0.2 — service health
echo.
curl.exe -s http://127.0.0.1:8765/api/health | py -m json.tool
echo.
echo Current status:
curl.exe -s http://127.0.0.1:8765/api/status | py -m json.tool
echo.
echo Action queue (pending / inflight / results):
curl.exe -s http://127.0.0.1:8765/api/actions | py -m json.tool
echo.
pause
