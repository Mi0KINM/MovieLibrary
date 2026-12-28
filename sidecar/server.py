"""amane scrape-only sidecar HTTP 服务.

端点 (仅监听 127.0.0.1):
  GET  /v1/health                    探活、版本与能力开关(features)
  GET|POST /v1/metadata?code=X       番号刮削
                                     可选 sites=逗号分隔有序白名单(覆盖该内容类型默认路由)
                                     可选 content_type=censored|uncensored|fc2|chinese|amateur|western|hentai
  GET  /v1/actor?name=X[&sites=]     演员资料聚合 (多站合并, sites 可选限定站点)
  GET  /v1/image?url=...[&referer=]  图片代理 (自动注入防盗链 Referer)
  GET  /v1/sources                   源能力清单 (registry + content_routes 推导)
  GET  /v1/routes                    内容类型路由: 生效路由(含 routes.json 覆盖) + 默认路由 + 全量源池
  PUT  /v1/routes                    保存 7 类完整路由映射 {"routes":{type:[sites]}}; 空数组=禁用该类型刮削
                                     校验失败返回 400 {ok:false,error,message}; 成功原子写 routes.json
  GET  /v1/site-config               站点凭证回读: 已配字段名 + cookie 键名/数量(绝不回显 cookie 值) + 全量源池
  PUT  /v1/site-config               增量按站合并保存凭证 {site, cookie?, rate_limit?, proxy?, clear?}; 原子写 site_config.json
                                     cookie 容错(整条头/document.cookie/Copy as cURL); 校验失败 400 {ok:false,error,message}
  POST /v1/site-config/test          用已配凭证实刮探测番号 {site, code?}, 判定是否仍 login_required(cookie 是否生效)
  GET  /v1/sources/health            源连通性探测 (缓存60s; ?refresh=1 全量重测, ?source=x 单源重测)
                                     [?source= 支持逗号分隔多值] [?scope=all 探测全部已注册源, 默认只测路由∪演员源]

标准库 ThreadingHTTPServer, 每请求独立事件循环与会话; 无 FastAPI/uvicorn 依赖.
env: SIDECAR_PORT(默认 18999) SIDECAR_PROXY(可选上游代理) SIDECAR_LOG(可选, 日志改写入该文件)
     限流与超时: SIDECAR_RATE / SIDECAR_SITE_TIMEOUT / SIDECAR_HTTP_TIMEOUT / SIDECAR_HTTP_RETRIES
     (取值与含义见 scrape_core.py 顶部)
"""
from __future__ import annotations

import asyncio
import json
import os
import re
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

sys.path.insert(0, str(Path(__file__).resolve().parent))

from scrape_core import (  # noqa: E402
    DEFAULT_RATE,
    discover_actor_works,
    discover_label_works,
    discover_latest,
    FIELD_PREFER,
    HTTP_RETRIES,
    HTTP_TIMEOUT,
    SITE_TIMEOUT,
    UNSET,
    fetch_image,
    compare_code,
    routes_catalog,
    save_routes,
    save_site_config,
    scrape_actor,
    scrape_code,
    site_config_catalog,
    site_config_summary,
    source_catalog,
    sources_health,
    test_site_config,
)

PORT = int(os.environ.get("SIDECAR_PORT", "18999"))
PROXY = os.environ.get("SIDECAR_PROXY") or None
LOG_PATH = os.environ.get("SIDECAR_LOG") or None

if LOG_PATH:
    # 由主程序拉起时不能用管道收日志：父进程被强杀后管道读端消失，请求线程写日志即挂死，
    # 端口还被占着却不再应答（表现为“启动了但探活永远失败”）。改成自己追加写文件。
    try:
        _p = Path(LOG_PATH)
        if _p.exists() and _p.stat().st_size > 512 * 1024:
            _p.unlink()
        _logf = open(_p, "a", buffering=1, encoding="utf-8", errors="replace")
        sys.stdout = _logf
        sys.stderr = _logf
    except OSError:
        pass


def load_version() -> dict:
    try:
        return json.loads((Path(__file__).resolve().parent / "version.json").read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return {"version": "unknown"}


VERSION = load_version()

# 能力开关: 让 MovieLibrary 按 sidecar 实际支持的功能开合 UI, 而不是发请求后吃 422
FEATURES = {
    "sites": True,
    "content_type": True,
    "per_site_reason": True,
    "actor_sites": True,
    "actor_concurrent": True,
    "compare": True,
    "shared_rate_limit": True,
    "site_timeout": SITE_TIMEOUT,
    "rate_per_host": DEFAULT_RATE,
    "http_timeout": HTTP_TIMEOUT,
    "http_retries": HTTP_RETRIES,
    "discover": True,
    "discover_sources": ["javbus"],
    "actor_works": True,
    "actor_works_sources": ["javdb"],
    "label_works": True,
    "label_works_sources": ["javdb"],
    "field_priority": True,
    "field_blacklist": True,
    "field_prefer_default": {k: list(v) for k, v in FIELD_PREFER.items()},
    "sources": True,
    "sources_health": True,
    "routes": True,
    "routes_put": True,
    "site_config": True,
    "site_config_write": True,
    "site_config_test": True,
    "health_scope": True,
    # 尚未实现(见 amane-scrape-source-switching-report.md 的 S5/S6/S7)
    "reaggregate": False,
    "merge": False,
    "cancel": False,
    "actor_two_phase": False,
}


def _json_obj_param(vals) -> dict | None:
    """把 GET query 里 JSON 编码的 {字段:[站点]} 参数解析成 dict; 缺失或非法 JSON 返回 None."""
    raw = (vals or [""])[0].strip()
    if not raw:
        return None
    try:
        obj = json.loads(raw)
    except (ValueError, TypeError):
        return None
    return obj if isinstance(obj, dict) else None


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def _send_json(self, code: int, obj) -> None:
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _send_bytes(self, code: int, body: bytes, mime: str, extra: dict | None = None) -> None:
        self.send_response(code)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def _query(self):
        u = urlparse(self.path)
        return u.path, parse_qs(u.query)

    def do_GET(self) -> None:  # noqa: N802
        path, q = self._query()
        if path == "/v1/health":
            self._send_json(200, {"ok": True, "service": "amane-scrape-sidecar",
                                  "features": FEATURES, "site_config": site_config_summary(), **VERSION})
            return
        if path == "/v1/image":
            url = (q.get("url") or [""])[0].strip()
            if not url:
                self._send_json(400, {"error": "missing url"})
                return
            referer = (q.get("referer") or [""])[0].strip() or None
            try:
                b, mime, err = asyncio.run(fetch_image(url, referer=referer, proxy=PROXY))
            except Exception as exc:  # noqa: BLE001
                self._send_json(502, {"error": f"{type(exc).__name__}: {str(exc)[:200]}"})
                return
            if err:
                self._send_json(502, {"error": err})
                return
            self._send_bytes(200, b, mime, {"Cache-Control": "private, max-age=86400"})
            return
        if path == "/v1/sources":
            try:
                self._send_json(200, source_catalog())
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/routes":
            try:
                self._send_json(200, routes_catalog())
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/site-config":
            try:
                self._send_json(200, site_config_catalog())
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/sources/health":
            refresh = (q.get("refresh") or [""])[0].strip() in ("1", "true", "yes")
            src = (q.get("source") or [""])[0].strip()
            only = [s.strip() for s in src.split(",") if s.strip()] or None
            scope = "all" if (q.get("scope") or [""])[0].strip() == "all" else "used"
            try:
                self._send_json(200, asyncio.run(sources_health(proxy=PROXY, refresh=refresh,
                                                                only=only, scope=scope)))
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/compare":
            code = (q.get("code") or [""])[0].strip()
            if not code:
                self._send_json(400, {"error": "missing code"})
                return
            sites = [s for s in ((q.get("sites") or [""])[0]).split(",") if s.strip()] or None
            ctype = (q.get("content_type") or [""])[0].strip() or None
            try:
                self._send_json(200, asyncio.run(compare_code(code, proxy=PROXY, sites=sites,
                                                             content_type=ctype)))
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/label-works":
            try:
                nm = (q.get("name") or [""])[0].strip()
                if not nm:
                    self._send_json(400, {"error": "missing name"})
                    return
                try:
                    lim = int((q.get("limit") or ["800"])[0])
                except (TypeError, ValueError):
                    lim = 800
                res = asyncio.run(discover_label_works(nm, proxy=PROXY, limit=lim))
                self._send_json(200 if res.get("ok") else 502, res)
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/actor-works":
            try:
                nm = (q.get("name") or [""])[0].strip()
                if not nm:
                    self._send_json(400, {"error": "missing name"})
                    return
                try:
                    lim = int((q.get("limit") or ["800"])[0])
                except (TypeError, ValueError):
                    lim = 800
                res = asyncio.run(discover_actor_works(nm, proxy=PROXY, limit=lim))
                self._send_json(200 if res.get("ok") else 502, res)
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path == "/v1/discover":
            try:
                src = (q.get("source") or ["javbus"])[0].strip() or "javbus"
                try:
                    lim = int((q.get("limit") or ["60"])[0])
                except (TypeError, ValueError):
                    lim = 60
                res = asyncio.run(discover_latest(src, limit=lim, proxy=PROXY))
                self._send_json(200 if res.get("ok") else 502, res)
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if path in ("/v1/metadata", "/v1/actor"):
            try:
                if path == "/v1/metadata":
                    code = (q.get("code") or [""])[0].strip()
                    if not code:
                        self._send_json(400, {"error": "missing code"})
                        return
                    sites = [s for s in ((q.get("sites") or [""])[0]).split(",") if s.strip()] or None
                    ctype = (q.get("content_type") or [""])[0].strip() or None
                    fprio = _json_obj_param(q.get("field_priority"))
                    fblack = _json_obj_param(q.get("field_blacklist"))
                    res = asyncio.run(scrape_code(code, proxy=PROXY, sites=sites, content_type=ctype,
                                                  field_priority=fprio, field_blacklist=fblack))
                else:
                    name = (q.get("name") or [""])[0].strip()
                    if not name:
                        self._send_json(400, {"error": "missing name"})
                        return
                    sites = [s for s in ((q.get("sites") or [""])[0]).split(",") if s.strip()] or None
                    res = asyncio.run(scrape_actor(name, proxy=PROXY, sites=sites))
                self._send_json(200, res)
            except Exception as exc:  # noqa: BLE001
                self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        self._send_json(404, {"error": "not found"})

    def do_PUT(self) -> None:  # noqa: N802
        path, _ = self._query()
        if path == "/v1/routes":
            self._put_routes()
            return
        if path == "/v1/site-config":
            self._put_site_config()
            return
        self._send_json(404, {"error": "not found"})

    def _put_routes(self) -> None:
        try:
            n = int(self.headers.get("Content-Length") or 0)
            if n <= 0 or n > 256 * 1024:
                self._send_json(400, {"ok": False, "error": f"请求体大小非法: {n}",
                                      "message": f"请求体大小非法: {n}"})
                return
            body = json.loads(self.rfile.read(n) or b"{}")
            routes = body.get("routes") if isinstance(body, dict) else None
            ok, err, full = save_routes(routes)
            if not ok:
                self._send_json(400, {"ok": False, "error": err, "message": err})
                return
            self._send_json(200, {"ok": True, "routes": full, "disabled_types":
                                  [t for t, v in full.items() if not v]})
        except Exception as exc:  # noqa: BLE001
            msg = f"{type(exc).__name__}: {str(exc)[:300]}"
            self._send_json(400, {"ok": False, "error": msg, "message": msg})

    def _put_site_config(self) -> None:
        # 凭证按站增量合并; cookie 值原样接收(主程序已限长), 绝不落日志.
        try:
            n = int(self.headers.get("Content-Length") or 0)
            if n <= 0 or n > 64 * 1024:
                self._send_json(400, {"ok": False, "error": f"请求体大小非法: {n}",
                                      "message": f"请求体大小非法: {n}"})
                return
            body = json.loads(self.rfile.read(n) or b"{}")
            if not isinstance(body, dict):
                self._send_json(400, {"ok": False, "error": "请求体须为对象", "message": "请求体须为对象"})
                return
            ok, err, cat = save_site_config(
                body.get("site"),
                cookie=body.get("cookie", UNSET),
                rate_limit=body.get("rate_limit", UNSET),
                proxy=body.get("proxy", UNSET),
                clear=bool(body.get("clear")),
            )
            if not ok:
                self._send_json(400, {"ok": False, "error": err, "message": err})
                return
            self._send_json(200, {"ok": True, **cat})
        except Exception as exc:  # noqa: BLE001
            msg = f"{type(exc).__name__}: {str(exc)[:300]}"
            self._send_json(400, {"ok": False, "error": msg, "message": msg})

    def do_POST(self) -> None:  # noqa: N802
        path, _ = self._query()
        if path == "/v1/site-config/test":
            self._post_site_config_test()
            return
        if path != "/v1/metadata":
            self._send_json(404, {"error": "not found"})
            return
        try:
            n = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(n) or b"{}")
            code = str(body.get("code") or "").strip()
            if not code:
                self._send_json(400, {"error": "missing code"})
                return
            sites = body.get("sites") or None
            ctype = body.get("content_type") or None
            fprio = body.get("field_priority") if isinstance(body.get("field_priority"), dict) else None
            fblack = body.get("field_blacklist") if isinstance(body.get("field_blacklist"), dict) else None
            self._send_json(200, asyncio.run(scrape_code(code, proxy=PROXY, sites=sites,
                                                         content_type=ctype, field_priority=fprio,
                                                         field_blacklist=fblack)))
        except Exception as exc:  # noqa: BLE001
            self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})

    def _post_site_config_test(self) -> None:
        # 用已配凭证实刮探测番号, 判定 cookie 是否生效; 只读 body 的 site/code, 不含 cookie 值.
        try:
            n = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(n) or b"{}") if n > 0 else {}
            if not isinstance(body, dict):
                body = {}
            site = str(body.get("site") or "").strip()
            code = str(body.get("code") or "").strip() or None
            self._send_json(200, asyncio.run(test_site_config(site, code, proxy=PROXY)))
        except Exception as exc:  # noqa: BLE001
            self._send_json(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})

    def log_message(self, fmt: str, *args) -> None:
        # /v1/image?url=... 的 query 可能带签名或 token, 落盘前砍掉; 其余请求行保留原样便于排查番号
        text = fmt % args
        if "/v1/image" in text:
            text = re.sub(r"\?[^\s\"]*", "?<redacted>", text)
        sys.stderr.write("[sidecar] %s\n" % text)
        sys.stderr.flush()


def main() -> None:
    print(f"amane scrape sidecar on http://127.0.0.1:{PORT} ({VERSION.get('version')}, "
          f"amane {VERSION.get('amane')})", flush=True)
    print(f"limits: rate {DEFAULT_RATE}/s/host, site timeout {SITE_TIMEOUT:.0f}s, "
          f"http {HTTP_TIMEOUT:.0f}s x{HTTP_RETRIES + 1}", flush=True)
    ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()


if __name__ == "__main__":
    main()
