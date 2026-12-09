"""amane scrape-only sidecar POC 共用管线.

直接把 poc/sidecar/amane/src 挂进 sys.path 以源码方式运行 amane v0.29.0,
绕开其 db/api/handlers/llm 层: 只使用 crawlers + aggregate + net + parsing + config 默认路由.
不修改 amane 任何源文件.
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE / "amane" / "src"))

from amane.aggregate.engine import aggregate, compile_priority  # noqa: E402
from amane.config.manager import _DEFAULT_CONTENT_ROUTES  # noqa: E402
from amane.crawlers.actor import actor_registry  # noqa: E402
from amane.crawlers.factory import CrawlerFactory  # noqa: E402
from amane.crawlers.http import HttpClient  # noqa: E402
from amane.crawlers.models import SearchQuery  # noqa: E402
from amane.net.http import RateLimiters, WebClient  # noqa: E402
from amane.parsing import ContentType  # noqa: E402


def censored_route() -> list[str]:
    return [str(s) for s in _DEFAULT_CONTENT_ROUTES[ContentType.CENSORED]]


class TimedCrawler:
    """包一层爬虫, 记录每个源的成功/空/异常与耗时, 供实测表使用."""

    def __init__(self, name: str, inner, report: list[dict]) -> None:
        self.name = name
        self.inner = inner
        self.report = report

    async def fetch(self, query, options=None):
        t0 = time.perf_counter()
        status, err = "ok", None
        try:
            r = await self.inner.fetch(query, options)
            if r is None:
                status = "empty"
        except Exception as exc:  # noqa: BLE001
            status, err = "error", f"{type(exc).__name__}: {str(exc)[:200]}"
            r = None
        self.report.append(
            {"site": self.name, "status": status, "ms": round((time.perf_counter() - t0) * 1000), "err": err}
        )
        return r


def build_http(proxy: str | None = None) -> tuple[HttpClient, WebClient]:
    web = WebClient(proxy=proxy, limiters=RateLimiters(default_rate=5.0))
    return HttpClient(web), web


async def scrape_code(code: str, proxy: str | None = None, sites: list[str] | None = None) -> dict:
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http)
        route = sites or censored_route()
        report: list[dict] = []
        crawlers: dict[str, TimedCrawler] = {}
        for name in route:
            c = await factory.get(name)
            if c is None:
                report.append({"site": name, "status": "unregistered", "ms": 0, "err": None})
                continue
            crawlers[name] = TimedCrawler(name, c, report)
        priority = compile_priority(route, {})
        t0 = time.perf_counter()
        result = await aggregate(SearchQuery(number=code), crawlers, priority)
        total_ms = round((time.perf_counter() - t0) * 1000)
        from dataclasses import asdict, is_dataclass

        if is_dataclass(md_obj := result.metadata):
            md = json.loads(json.dumps(asdict(md_obj), ensure_ascii=False, default=str))
        else:
            md = md_obj.model_dump(mode="json")
        return {
            "code": code,
            "total_ms": total_ms,
            "metadata": md,
            "sites_queried": list(result.sites_queried),
            "failed_sites": list(result.failed_sites),
            "per_site": report,
        }
    finally:
        await web.close()


async def scrape_actor(name: str, proxy: str | None = None, sites: list[str] | None = None) -> dict:
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http)
        site_list = sites or actor_registry.sites()
        out: dict[str, dict] = {}
        for s in site_list:
            c = await factory.get_actor(s)
            if c is None:
                out[s] = {"status": "unregistered", "ms": 0}
                continue
            t0 = time.perf_counter()
            try:
                meta = await c.fetch(name)
                out[s] = {
                    "status": "ok" if meta else "empty",
                    "ms": round((time.perf_counter() - t0) * 1000),
                    "meta": meta.model_dump(mode="json") if meta else None,
                }
            except Exception as exc:  # noqa: BLE001
                out[s] = {
                    "status": "error",
                    "ms": round((time.perf_counter() - t0) * 1000),
                    "err": f"{type(exc).__name__}: {str(exc)[:200]}",
                }
        return {"actor": name, "sites": out}
    finally:
        await web.close()


def magic_of(b: bytes) -> str:
    if b[:2] == b"\xff\xd8":
        return "jpeg"
    if b[:8] == b"\x89PNG\r\n\x1a\n":
        return "png"
    if b[4:8] == b"WEBP":
        return "webp"
    if b[:3] == b"GIF":
        return "gif"
    return "unknown"


async def verify_images(urls: list[str], referer: str | None = None, proxy: str | None = None) -> list[dict]:
    http, web = build_http(proxy)
    try:
        res = []
        for u in urls:
            t0 = time.perf_counter()
            headers = {"Referer": referer} if referer else None
            try:
                b = await http.get_bytes(u, headers=headers)
                res.append({
                    "url": u[:160],
                    "ok": len(b) > 1000 and magic_of(b) != "unknown",
                    "bytes": len(b),
                    "magic": magic_of(b),
                    "ms": round((time.perf_counter() - t0) * 1000),
                })
            except Exception as exc:  # noqa: BLE001
                res.append({"url": u[:160], "ok": False, "err": f"{type(exc).__name__}: {str(exc)[:160]}"})
        return res
    finally:
        await web.close()
