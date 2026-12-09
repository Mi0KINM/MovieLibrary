rem start-v3.bat 模板：复制到 publish-v3 目录（与 MovieLibrary.exe、sidecar\ 同级）后双击运行
@echo off
rem MovieLibrary v3 (sidecar) one-click start: sidecar -> health poll -> MovieLibrary(8932, backend=sidecar)
setlocal
cd /d "%~dp0."
set ML_PORT=8932
set ML_SCRAPE_BACKEND=sidecar
set SIDECAR_PORT=18999
if not exist "sidecar\.venv\Scripts\python.exe" (
  echo [v3] sidecar venv missing, run sidecar\setup.bat first
  exit /b 1
)
start "MovieLibrary-sidecar" /min "sidecar\.venv\Scripts\python.exe" sidecar\server.py
echo [v3] waiting for sidecar health ...
set /a tries=0
:poll
curl -s --noproxy "*" -o nul -w "%%{http_code}" http://127.0.0.1:%SIDECAR_PORT%/v1/health | findstr 200 >nul
if not errorlevel 1 goto ready
set /a tries+=1
if %tries% geq 30 (
  echo [v3] sidecar not healthy in 30s, MovieLibrary will fall back to Amane
  goto launch
)
ping -n 2 127.0.0.1 >nul
goto poll
:ready
echo [v3] sidecar healthy
:launch
start "" MovieLibrary.exe
exit /b 0
