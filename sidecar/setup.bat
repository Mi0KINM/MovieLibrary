@echo off
rem sidecar 一次性环境准备: 在 sidecar 目录内创建独立 venv 并安装依赖
setlocal
cd /d "%~dp0"
py -3.15 -m venv .venv || goto :err
".venv\Scripts\python.exe" -m pip install --disable-pip-version-check -r requirements.txt || goto :err
echo sidecar venv ready.
exit /b 0
:err
echo sidecar setup FAILED
exit /b 1
