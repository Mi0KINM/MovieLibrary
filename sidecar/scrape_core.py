"""amane scrape-only sidecar 核心管线 (v0.29.0 薄封装, 零修改 amane 源码).

以 sys.path 源码方式加载 sidecar/amane/src, 只用 crawlers/aggregate/net/parsing/config 默认路由;
绕开 db/api/handlers/llm. 输出 JSON 键与 MovieLibrary 现有 Amane 解析器对齐
(AmaneMapResult / ApplyAmaneActor), 便于后端切换时复用映射逻辑.
"""
from __future__ import annotations

import sys
import time
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE / "amane" / "src"))

from amane.aggregate.engine import aggregate, compile_priority  # noqa: E402
from amane.config.manager import _DEFAULT_CONTENT_ROUTES  # noqa: E402
from amane.crawlers.actor import actor_registry  # noqa: E402
from amane.crawlers.factory import CrawlerFactory  # noqa: E402
from amane.crawlers.http import HttpClient  # noqa: E402
from amane.crawlers.models import SearchQuery  # noqa: E402
from amane.net.http import RateLimiters, WebClient  # noqa: E402
from amane.parsing import ContentType, split_actor_aliases  # noqa: E402

# 图片防盗链 Referer 表: sidecar /v1/image 代理按宿主注入, 客户端无感知
HOST_REFERERS: dict[str, str] = {
    "javbus.com": "https://www.javbus.com/",
    "www.javbus.com": "https://www.javbus.com/",
    "javbus.im": "https://www.javbus.im/",
    "www.javbus.im": "https://www.javbus.im/",
    "c0.jdbstatic.com": "https://javdb.com/",
    "jdbstatic.com": "https://javdb.com/",
    "javdb.com": "https://javdb.com/",
    "www.dmm.co.jp": "https://www.dmm.co.jp/",
    "pics.dmm.co.jp": "https://www.dmm.co.jp/",
    "awsgw.dmm.co.jp": "https://www.dmm.co.jp/",
    "awsimgsrc.dmm.co.jp": "https://www.dmm.co.jp/",
    "av-sox.com": "https://av-sox.com/",
    "avsox.click": "https://avsox.click/",
    "www.avsox.click": "https://avsox.click/",
    "freejavbt.com": "https://www.freejavbt.com/",
    "www.freejavbt.com": "https://www.freejavbt.com/",
    "fc2ppvdb.com": "https://fc2ppvdb.com/",
    "av-wiki.net": "https://av-wiki.net/",
    "www.av-wiki.net": "https://www.av-wiki.net/",
}


def default_referer(url: str) -> str | None:
    host = (urlsplit(url).hostname or "").lower()
    if host in HOST_REFERERS:
        return HOST_REFERERS[host]
    for suffix, ref in HOST_REFERERS.items():
        if host.endswith("." + suffix):
            return ref
    return None


class TimedCrawler:
    """包一层爬虫, 记录每源成功/空/异常与耗时."""

    def __init__(self, name: str, inner: Any, report: list[dict]) -> None:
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


def route_for_code(code: str) -> list[str]:
    ct = ContentType.FC2 if code.upper().startswith("FC2") else ContentType.CENSORED
    return [str(s) for s in _DEFAULT_CONTENT_ROUTES[ct]]


def _actor_dict(a: Any) -> dict:
    """影片演员 → dict; 名字里的括号别名剥到 aliases.

    上游只在 minnano 演员爬虫与 db 层调用 split_actor_aliases, 影片演员链路
    (javdb/javbus 等) 会把 "小日向みゆう（清原みゆう）" 整串塞进 name; sidecar
    绕过 db 层, 所以在出口统一剥一次, 否则 C# 侧存库的 cast 就带括号.
    """
    gender = getattr(a, "gender", None)
    canonical, aliases = split_actor_aliases(a.name or "")
    return {
        "name": canonical or (a.name or ""),
        "gender": getattr(gender, "value", str(gender or "unknown")),
        "aliases": list(aliases),
    }


def metadata_to_dict(md: Any, number: str) -> dict:
    """AggregatedMetadata(dataclass, 内含 pydantic FilmActor) → 干净 JSON, 键对齐 C# 解析器."""
    fanart_map = {k: [u for u in v if u] for k, v in (md.extrafanart_urls or {}).items()}
    flat: list[str] = []
    for v in fanart_map.values():
        for u in v:
            if u not in flat:
                flat.append(u)
    return {
        "number": md.number or number,
        "title": md.title or "",
        "studio": md.studio or "",
        "publisher": md.publisher or "",
        "release": md.release or "",
        "runtime": md.runtime,
        "series": md.series or "",
        "plot": md.plot or "",
        "actors": [_actor_dict(a) for a in md.actors],
        "tags": list(md.tags or []),
        "directors": list(md.directors or []),
        "poster_urls": list(md.poster_urls or []),
        "thumb_urls": list(md.thumb_urls or []),
        "trailer_urls": list(md.trailer_urls or []),
        "extrafanart": flat,
        "extrafanart_urls": fanart_map,
        "scores": [{"site": s.site, "score": s.score} for s in md.scores],
        "external_ids": dict(md.external_ids or {}),
        "source_urls": dict(md.source_urls or {}),
        "field_sources": dict(md.field_sources or {}),
    }


async def scrape_code(code: str, proxy: str | None = None, sites: list[str] | None = None) -> dict:
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http)
        route = sites or route_for_code(code)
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
        md = metadata_to_dict(result.metadata, code)
        found = bool(md["title"])
        return {
            "found": found,
            "code": code,
            "total_ms": total_ms,
            "metadata": md,
            "sites_queried": list(result.sites_queried),
            "failed_sites": list(result.failed_sites),
            "per_site": report,
        }
    finally:
        await web.close()


# 字段合并优先级: 资料站(身体数据/简介) > 番号仓库 > 头像库; 头像 URL 则 gfriends 原始图优先
ACTOR_SITE_PRIORITY = ["avbase", "javdb", "minnano", "theporndb", "wikipedia", "gfriends"]
ACTOR_IMAGE_PRIORITY = ["gfriends", "javdb", "avbase", "wikipedia", "theporndb", "minnano"]
ACTOR_SCALAR_FIELDS = ("name", "gender", "birthday", "birthplace", "height", "bust", "waist", "hip", "cup", "overview", "tagline")


async def scrape_actor(name: str, proxy: str | None = None, sites: list[str] | None = None) -> dict:
    # 入参可能整串带括号别名（前端从 cast 直接跳过来）：先剥成规范名再去各站查，
    # 否则站点按整串匹配一律落空；剥下来的别名并入结果 aliases 不丢信息
    query_name, name_aliases = split_actor_aliases(name or "")
    query_name = query_name or (name or "")
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http)
        site_list = sites or actor_registry.sites()
        metas: dict[str, dict] = {}
        report: dict[str, dict] = {}
        for s in sorted(site_list, key=lambda x: ACTOR_SITE_PRIORITY.index(x) if x in ACTOR_SITE_PRIORITY else 99):
            c = await factory.get_actor(s)
            if c is None:
                report[s] = {"status": "unregistered", "ms": 0}
                continue
            t0 = time.perf_counter()
            try:
                meta = await c.fetch(query_name)
                ms = round((time.perf_counter() - t0) * 1000)
                if meta is None:
                    report[s] = {"status": "empty", "ms": ms}
                else:
                    metas[s] = meta.model_dump(mode="json")
                    report[s] = {"status": "ok", "ms": ms}
            except Exception as exc:  # noqa: BLE001
                report[s] = {"status": "error", "ms": round((time.perf_counter() - t0) * 1000),
                             "err": f"{type(exc).__name__}: {str(exc)[:200]}"}

        merged: dict[str, Any] = {}
        order = sites and [s for s in site_list] or ACTOR_SITE_PRIORITY
        for s in order:
            m = metas.get(s)
            if not m:
                continue
            for f in ACTOR_SCALAR_FIELDS:
                v = m.get(f)
                if v in (None, "", [], {}) and merged.get(f) is not None:
                    continue
                if f not in merged or merged[f] in (None, "", [], {}):
                    merged[f] = v
        aliases: list[str] = [a for a in name_aliases if a]
        images: list[str] = []
        provider_ids: dict[str, str] = {}
        source_urls: dict[str, str] = {}
        for s in order:
            m = metas.get(s)
            if not m:
                continue
            for a in m.get("aliases") or []:
                if a and a not in aliases:
                    aliases.append(a)
            for i in ACTOR_IMAGE_PRIORITY + [x for x in order if x not in ACTOR_IMAGE_PRIORITY]:
                if i == s:
                    for u in m.get("image_urls") or []:
                        if u and u not in images:
                            images.append(u)
            for k, v in (m.get("provider_ids") or {}).items():
                provider_ids.setdefault(str(k), str(v))
            if m.get("source_url"):
                source_urls[s] = m["source_url"]
        if isinstance(merged.get("gender"), dict):
            merged["gender"] = merged["gender"].get("value")
        # 站点回传的 name 也可能自带括号别名（minnano 已在爬虫内剥过, 其余站点没有）
        if merged.get("name"):
            site_name, site_aliases = split_actor_aliases(str(merged["name"]))
            merged["name"] = site_name or merged["name"]
            for a in site_aliases:
                if a and a not in aliases:
                    aliases.append(a)
        merged.update(aliases=aliases, image_urls=images, provider_ids=provider_ids, source_urls=source_urls)
        return {"found": bool(metas), "name": merged.get("name") or query_name,
                "actor": merged, "per_site": report}
    finally:
        await web.close()


def magic_to_mime(b: bytes) -> str:
    if b[:2] == b"\xff\xd8":
        return "image/jpeg"
    if b[:8] == b"\x89PNG\r\n\x1a\n":
        return "image/png"
    if b[4:8] == b"WEBP":
        return "image/webp"
    if b[:6] in (b"GIF87a", b"GIF89a"):
        return "image/gif"
    return "application/octet-stream"


async def fetch_image(url: str, referer: str | None = None, proxy: str | None = None) -> tuple[bytes, str, str]:
    """经 amane 同源 curl_cffi 通道取图, 自动注入防盗链 Referer. 返回 (bytes, mime, err)."""
    if not url.lower().startswith(("http://", "https://")):
        return b"", "text/plain", "only http(s) urls allowed"
    ref = referer or default_referer(url)
    http, web = build_http(proxy)
    try:
        headers = {"Referer": ref} if ref else None
        b = await http.get_bytes(url, headers=headers)
        if not b:
            return b, "application/octet-stream", "empty response body"
        return b, magic_to_mime(b), ""
    except Exception as exc:  # noqa: BLE001
        return b"", "application/octet-stream", f"{type(exc).__name__}: {str(exc)[:200]}"
    finally:
        await web.close()
