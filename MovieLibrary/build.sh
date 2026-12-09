#!/usr/bin/env bash
# 一键构建部署：发布框架依赖版并同步到 publish-dev / publish-v2（含 sidecar 源码）
# 用法: ./build.sh [--dev] [--dry-run]
#   --dev      部署后重启开发版并检查 API
#   --dry-run  只打印将执行的命令，不实际执行
set -euo pipefail
cd "$(dirname "$0")"

DRY=0
RESTART_DEV=0
for arg in "$@"; do
  case "$arg" in
    --dev) RESTART_DEV=1 ;;
    --dry-run) DRY=1 ;;
    *) echo "未知参数: $arg（支持 --dev / --dry-run）" >&2; exit 2 ;;
  esac
done

OUT="${TEMP//\\//}/ml-publish"

# sidecar 源码同步：只带薄封装脚本与依赖清单，实例自己的 .venv / amane / amane-lock.json
# （由 sidecar/update-amane.sh 生成）一律不碰；version.json 仅在实例还没有时铺一份模板，
# 否则会把实例已升到的 amane 版本号盖回去。
SIDECAR_SRC="$(cd .. && pwd)/sidecar"
SIDECAR_FILES=(scrape_core.py server.py setup.bat start.bat requirements.txt check_api.py update-amane.sh)
sync_sidecar() {
  local d="$1"
  [ -d "$SIDECAR_SRC" ] || return 0
  run mkdir -p "$d/sidecar"
  local f
  for f in "${SIDECAR_FILES[@]}"; do
    [ -f "$SIDECAR_SRC/$f" ] && run cp "$SIDECAR_SRC/$f" "$d/sidecar/"
  done
  if [ ! -f "$d/sidecar/version.json" ]; then
    run cp "$SIDECAR_SRC/version.json" "$d/sidecar/"
  fi
}

run() {
  if [ "$DRY" = 1 ]; then echo "[dry-run] $*"; else "$@"; fi
}

if [ "$DRY" = 1 ]; then
  echo "[dry-run] taskkill //IM MovieLibrary.exe //F"
else
  taskkill //IM MovieLibrary.exe //F >/dev/null 2>&1 || true
fi

# 火绒会拦截单文件 exe 的运行时解包（Error 5），改用框架依赖版多文件部署
run dotnet publish MovieLibrary.csproj -c Release -r win-x64 --self-contained false -o "$OUT"
for d in publish-dev publish-v2; do
  [ -d "$d" ] || continue
  run cp "$OUT"/*.dll "$OUT"/*.exe "$OUT"/*.json "$d/"
  sync_sidecar "$d"
done

if [ "$DRY" = 0 ]; then
  echo "--- sha256 (前12位) ---"
  targets=("$OUT/MovieLibrary.dll")
  for d in publish-dev publish-v2; do
    [ -f "$d/MovieLibrary.dll" ] && targets+=("$d/MovieLibrary.dll")
  done
  sha256sum "${targets[@]}" | cut -c1-12
  if [ "$RESTART_DEV" = 1 ]; then
    (cd publish-dev && cmd //c start "" MovieLibrary.exe)
    sleep 6
    curl -s --noproxy '*' -o /dev/null -w "dev api: %{http_code}\n" "http://127.0.0.1:8931/api/movies?page=1&pageSize=1"
  fi
fi
