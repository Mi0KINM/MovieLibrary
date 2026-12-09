"""POC 最小 sidecar HTTP 服务: 127.0.0.1:18999.

  GET /v1/health              -> {ok, service}
  GET /v1/metadata?code=XXX   -> 刮削 JSON (每个请求独立 asyncio.run, 无跨事件循环共享)
  GET /v1/actor?name=XXX      -> 演员刮削 JSON

仅用标准库 http.server, 不引入 FastAPI/uvicorn; 每请求新建爬虫会话, POC 够用.
"""
from __future__ import annotations

import asyncio
import json
import os
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

from poc_core import scrape_actor, scrape_code

PROXY = os.environ.get("POC_PROXY") or None
HOST, PORT = "127.0.0.1", int(os.environ.get("POC_PORT", "18999"))


class Handler(BaseHTTPRequestHandler):
    def _send(self, code: int, obj) -> None:
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:  # noqa: N802
        u = urlparse(self.path)
        q = parse_qs(u.query)
        if u.path == "/v1/health":
            self._send(200, {"ok": True, "service": "amane-scrape-sidecar-poc", "version": "0.29.0"})
            return
        if u.path == "/v1/metadata":
            code = (q.get("code") or [""])[0].strip()
            if not code:
                self._send(400, {"error": "missing code"})
                return
            try:
                res = asyncio.run(scrape_code(code, proxy=PROXY))
                self._send(200 if res["metadata"].get("title") else 404, res)
            except Exception as exc:  # noqa: BLE001
                self._send(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        if u.path == "/v1/actor":
            name = (q.get("name") or [""])[0].strip()
            if not name:
                self._send(400, {"error": "missing name"})
                return
            try:
                self._send(200, asyncio.run(scrape_actor(name, proxy=PROXY)))
            except Exception as exc:  # noqa: BLE001
                self._send(500, {"error": f"{type(exc).__name__}: {str(exc)[:300]}"})
            return
        self._send(404, {"error": "not found"})

    def log_message(self, fmt: str, *args) -> None:
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


if __name__ == "__main__":
    print(f"poc sidecar listening on http://{HOST}:{PORT}", flush=True)
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
