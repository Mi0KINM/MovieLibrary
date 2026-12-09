@echo off
rem 启动 sidecar (前台窗口; 生产由 start-v3.bat 编排)
setlocal
cd /d "%~dp0"
if not exist ".venv\Scripts\python.exe" (
  echo [sidecar] venv missing, run setup.bat first
  exit /b 1
)
".venv\Scripts\python.exe" server.py
