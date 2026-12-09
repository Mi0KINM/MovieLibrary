#!/usr/bin/env bash
# amane 内嵌源码的版本更新流程.
#
# sidecar 对上游坚持"零修改源码": 升级 = 整目录替换, 绝不打局部补丁.
# 上游行为差异 (如 DMM 配信日期的 UTC->JST 取日) 一律靠换版本解决, 不靠猴子补丁.
#
# 用法: ./update-amane.sh <version> [--dry-run] [--keep-prev] [--fresh-venv] [--skip-smoke]
#   version      目标版本, 0.33.0 或 v0.33.0 均可
#   --dry-run    只下载校验并打印计划与依赖差异, 不动现有目录
#   --keep-prev  成功后保留 amane.prev (默认删除)
#   --fresh-venv 删掉 .venv 重建 (默认在现有 venv 上增量安装)
#   --skip-smoke 跳过 check_api.py 冒烟 (不建议)
#
# 流程: 下载 tag tarball -> sha256 -> 抽取精简树 (src/ + pyproject.toml) ->
#       旧目录改名 amane.prev -> 依赖差异报告 -> venv 安装 -> 契约冒烟 ->
#       通过则写 amane-lock.json 与 version.json 的 amane 字段, 失败自动回滚.
set -euo pipefail
cd "$(dirname "$0")"
HERE="$(pwd)"
# Windows 原生 python 解析不了 git-bash 的 /c/... 与 /tmp/... 形式, 凡传给 python 的路径都先转 Windows 形式
HEREW="$(cygpath -w "$HERE" 2>/dev/null || echo "$HERE")"

UPSTREAM="sqzw-x/amane"
PY="${PYTHON:-python}"
VENV_PY=".venv/Scripts/python.exe"
export PYTHONIOENCODING=utf-8   # 否则中文报告在 cp936 控制台上变乱码

DRY=0; KEEP_PREV=0; FRESH_VENV=0; SKIP_SMOKE=0; VER=""
for arg in "$@"; do
  case "$arg" in
    --dry-run)    DRY=1 ;;
    --keep-prev)  KEEP_PREV=1 ;;
    --fresh-venv) FRESH_VENV=1 ;;
    --skip-smoke) SKIP_SMOKE=1 ;;
    -*) echo "未知参数: $arg" >&2; exit 2 ;;
    *)  VER="${arg#v}" ;;
  esac
done
[ -n "$VER" ] || { echo "用法: ./update-amane.sh <version> [--dry-run]" >&2; exit 2; }

CUR="(无)"
[ -f amane-lock.json ] && CUR="$($PY -c "import json;print(json.load(open('amane-lock.json',encoding='utf-8')).get('version','?'))" 2>/dev/null || echo '(锁文件损坏)')"
echo "amane 内嵌版本: $CUR -> $VER"

URL="https://github.com/${UPSTREAM}/archive/refs/tags/v${VER}.tar.gz"
TMP="$(mktemp -d)"
TMPW="$(cygpath -w "$TMP" 2>/dev/null || echo "$TMP")"
cleanup() { rm -rf "$TMP"; }
trap cleanup EXIT

echo "[1/6] 下载 $URL"
curl -fsSL --noproxy '*' --max-time 600 -o "$TMP/amane.tar.gz" "$URL"
SHA="$(sha256sum "$TMP/amane.tar.gz" | cut -d' ' -f1)"
SIZE="$(stat -c%s "$TMP/amane.tar.gz" 2>/dev/null || echo '?')"
echo "      sha256=$SHA size=${SIZE}B"

echo "[2/6] 抽取精简树"
tar -xzf "$TMP/amane.tar.gz" -C "$TMP"
SRC="$TMP/amane-$VER"
[ -d "$SRC/src/amane" ] || { echo "      tarball 内缺 src/amane, 版本 tag 可能不对" >&2; exit 3; }
[ -f "$SRC/pyproject.toml" ] || { echo "      tarball 内缺 pyproject.toml" >&2; exit 3; }
rm -rf "$TMP/lean"; mkdir -p "$TMP/lean/amane"
cp -r "$SRC/src" "$TMP/lean/amane/src"
cp "$SRC/pyproject.toml" "$TMP/lean/amane/"
[ -f "$SRC/CHANGELOG.md" ] && cp "$SRC/CHANGELOG.md" "$TMP/lean/amane/"
TREE_VER="$($PY -c "import tomllib;print(tomllib.load(open(r'$TMPW/lean/amane/pyproject.toml','rb'))['project']['version'])")"
[ "$TREE_VER" = "$VER" ] || { echo "      pyproject 版本 $TREE_VER 与请求的 $VER 不一致" >&2; exit 3; }
echo "      精简树就绪 (只含 src/ + pyproject.toml + CHANGELOG.md), 版本自证 $TREE_VER"

echo "[3/6] 依赖差异报告 (requirements.txt 为人工维护的最小闭包, 本脚本不自动改写)"
$PY - "$TMPW/lean/amane/pyproject.toml" "$HEREW/requirements.txt" <<'PYEOF'
import re, sys, tomllib
pj = tomllib.load(open(sys.argv[1], "rb"))
upstream = {}
for spec in pj["project"]["dependencies"]:
    m = re.match(r"\s*([A-Za-z0-9_.\-\[\]]+)", spec)
    if m:
        upstream[m.group(1).split("[")[0].lower().replace("_", "-")] = spec.strip()
cur = {}
try:
    for line in open(sys.argv[2], encoding="utf-8"):
        line = line.split("#")[0].strip()
        if not line:
            continue
        m = re.match(r"([A-Za-z0-9_.\-]+)", line)
        if m:
            cur[m.group(1).lower().replace("_", "-")] = line
except FileNotFoundError:
    pass
only_cur = sorted(set(cur) - set(upstream))
print("  我们额外锁定 (上游未直接依赖, 保留):", ", ".join(cur[k] for k in only_cur) or "无")
drift = [(k, cur[k], upstream[k]) for k in sorted(set(cur) & set(upstream)) if cur[k].strip() != upstream[k].strip()]
for k, ours, theirs in drift:
    print(f"  版本约束不同 {k}: 我们 [{ours}] 上游 [{theirs}]")
missing = sorted(set(upstream) - set(cur))
print("  上游新增依赖 (需人工判断是否进最小闭包):")
for k in missing:
    print(f"    {upstream[k]}")
PYEOF

if [ "$DRY" = 1 ]; then
  echo "[dry-run] 到此为止, 未改动任何文件"
  exit 0
fi

echo "[4/6] 替换源码目录 (旧版留 amane.prev)"
rollback() {
  echo "!! 回滚: 恢复 amane.prev" >&2
  rm -rf amane
  [ -d amane.prev ] && mv amane.prev amane
}
rm -rf amane.prev
[ -d amane ] && mv amane amane.prev
mv "$TMP/lean/amane" ./amane

echo "[5/6] venv 依赖安装"
if [ ! -d .venv ] && [ "$FRESH_VENV" = 0 ]; then
  echo "      无 .venv: 跳过依赖安装与冒烟 (先跑 setup.bat, 或加 --fresh-venv)"
  SKIP_SMOKE=1
else
  if [ "$FRESH_VENV" = 1 ]; then
    rm -rf .venv
    py -3.15 -m venv .venv || { rollback; echo "      venv 创建失败" >&2; exit 4; }
  fi
  "$VENV_PY" -m pip install --disable-pip-version-check -q -r requirements.txt \
    || { rollback; echo "      依赖安装失败" >&2; exit 4; }
  echo "      依赖安装完成"
fi

# 预编译 .pyc: 首次冷启动要现编译整棵 amane 树, 会让主程序的就绪轮询超时
"${VENV_PY}" -m compileall -q amane/src scrape_core.py server.py >/dev/null 2>&1 || true

echo "[6/6] 契约冒烟 check_api.py"
if [ "$SKIP_SMOKE" = 1 ]; then
  echo "      已跳过 (--skip-smoke 或无 venv)"
else
  cp -f "$HERE/check_api.py" ./check_api.py 2>/dev/null || true
  if ! "$VENV_PY" check_api.py; then
    rollback
    echo "      硬契约未通过, 已回滚到 $CUR" >&2
    exit 5
  fi
fi

$PY - "$VER" "$URL" "$SHA" <<'PYEOF'
import datetime, json, os, sys
ver, url, sha = sys.argv[1:4]
lock = {
    "version": ver,
    "source": url,
    "sha256": sha,
    "layout": "amane/src/amane + amane/pyproject.toml (精简树, 不含 tests/web/docs)",
    "updated_at": datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
    "note": "由 update-amane.sh 写入; sidecar 对上游零修改, 升级只换整目录",
}
with open("amane-lock.json", "w", encoding="utf-8") as fh:
    json.dump(lock, fh, ensure_ascii=False, indent=2)
    fh.write("\n")
if os.path.exists("version.json"):
    with open("version.json", encoding="utf-8") as fh:
        vj = json.load(fh)
    vj["amane"] = ver
    with open("version.json", "w", encoding="utf-8") as fh:
        json.dump(vj, fh, ensure_ascii=False, indent=2)
        fh.write("\n")
print(f"      已写 amane-lock.json 与 version.json (amane={ver})")
PYEOF

if [ "$KEEP_PREV" = 1 ]; then
  echo "      保留 amane.prev (旧版 $CUR)"
else
  rm -rf amane.prev
fi
echo "完成: amane $CUR -> $VER"
