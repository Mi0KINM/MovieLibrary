"""sidecar 对 amane 的导入契约自检.

sidecar 是 amane 源码的薄封装, 只依赖少数入口符号; 上游改内部 API 时这里先红,
而不是等运行时炸. 升级 amane 版本后第一件事就是跑本脚本:

    .venv/Scripts/python.exe check_api.py            # 人类可读摘要
    .venv/Scripts/python.exe check_api.py --json      # 机器可读报告

退出码 0 = 全部硬契约通过 (软契约只告警不影响退出码).
"""
from __future__ import annotations

import inspect
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE / "amane" / "src"))

HARD: list[dict] = []
SOFT: list[dict] = []


def check(name: str, fn, *, soft: bool = False) -> None:
    """跑一项契约; fn 抛异常即视为不通过, 异常首行作为原因."""
    target = SOFT if soft else HARD
    try:
        detail = fn()
        target.append({"name": name, "ok": True, "detail": str(detail or "")})
    except Exception as exc:  # noqa: BLE001
        target.append({
            "name": name,
            "ok": False,
            "detail": f"{type(exc).__name__}: {str(exc).splitlines()[0] if str(exc) else ''}"[:200],
        })


def _params(fn, minimum: int) -> str:
    """断言可调用对象至少接受 minimum 个位置参数, 返回签名串."""
    sig = inspect.signature(fn)
    positional = [
        p for p in sig.parameters.values()
        if p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD, p.VAR_POSITIONAL)
    ]
    if len(positional) < minimum:
        raise AssertionError(f"参数不足, 期望 >={minimum} 实得 {len(positional)}: {sig}")
    return str(sig)


def _field_names(cls) -> set[str]:
    """取字段名, 兼容 pydantic 模型 / dataclass / TypedDict / 普通注解.

    amane 两种模型混用: 爬虫层 MediaMetadata 是 pydantic, 聚合层
    AggregatedMetadata 是 dataclass (0.29.0 与 0.33.0 都是), 只看 model_fields
    会把 dataclass 误判成空壳.
    """
    import dataclasses

    names: set[str] = set(getattr(cls, "model_fields", {}) or {})
    if names:
        return names
    if dataclasses.is_dataclass(cls):
        return {f.name for f in dataclasses.fields(cls)}
    return set(getattr(cls, "__annotations__", {}) or {})


def main() -> int:
    # ── 模块可导入性 ────────────────────────────────────────────────
    mods: dict[str, object] = {}

    def import_mod(path: str):
        import importlib

        m = importlib.import_module(path)
        mods[path] = m
        return path

    for path in (
        "amane.aggregate.engine",
        "amane.config.manager",
        "amane.crawlers.actor",
        "amane.crawlers.factory",
        "amane.crawlers.http",
        "amane.crawlers.models",
        "amane.net.http",
        "amane.parsing",
    ):
        check(f"import {path}", lambda p=path: import_mod(p))

    # ── 聚合入口 ───────────────────────────────────────────────────
    def _aggregate():
        from amane.aggregate.engine import aggregate

        return _params(aggregate, 3)

    def _compile_priority():
        from amane.aggregate.engine import compile_priority

        return _params(compile_priority, 2)

    check("aggregate(query, crawlers, priority)", _aggregate)
    check("compile_priority(route, overrides)", _compile_priority)

    # ── 内容路由 (私有名, 最脆弱的一项) ────────────────────────────
    def _routes():
        from amane.config.manager import _DEFAULT_CONTENT_ROUTES
        from amane.parsing import ContentType

        cen = [str(s) for s in _DEFAULT_CONTENT_ROUTES[ContentType.CENSORED]]
        fc2 = [str(s) for s in _DEFAULT_CONTENT_ROUTES[ContentType.FC2]]
        if not cen or not fc2:
            raise AssertionError("路由为空")
        return f"censored={cen} fc2={fc2}"

    check("_DEFAULT_CONTENT_ROUTES[CENSORED|FC2]", _routes)

    # ── 爬虫工厂与 HTTP 通道 ───────────────────────────────────────
    def _factory():
        from amane.crawlers.factory import CrawlerFactory

        for attr in ("get", "get_actor"):
            if not callable(getattr(CrawlerFactory, attr, None)):
                raise AssertionError(f"CrawlerFactory.{attr} 缺失")
        return "get/get_actor 齐备"

    def _http():
        from amane.crawlers.http import HttpClient

        if not callable(getattr(HttpClient, "get_bytes", None)):
            raise AssertionError("HttpClient.get_bytes 缺失")
        return _params(HttpClient.get_bytes, 2)

    def _web():
        from amane.net.http import RateLimiters, WebClient

        WebClient(proxy=None, limiters=RateLimiters(default_rate=5.0))
        for attr in ("close",):
            if not callable(getattr(WebClient, attr, None)):
                raise AssertionError(f"WebClient.{attr} 缺失")
        return "WebClient(proxy, limiters) 可构造"

    check("CrawlerFactory.get/get_actor", _factory)
    check("HttpClient.get_bytes", _http)
    check("WebClient + RateLimiters", _web)

    def _search_query():
        from amane.crawlers.models import SearchQuery

        q = SearchQuery(number="ABP-340")
        if q.number != "ABP-340":
            raise AssertionError("SearchQuery(number=) 未生效")
        return "ok"

    check("SearchQuery(number=)", _search_query)

    # ── 演员爬虫注册表 ─────────────────────────────────────────────
    def _actor_registry():
        from amane.crawlers.actor import actor_registry

        sites = list(actor_registry.sites())
        if not sites:
            raise AssertionError("演员站点注册表为空")
        return ",".join(sites)

    check("actor_registry.sites()", _actor_registry)

    # ── 演员名括号别名剥离 (薄封装层直接调用) ──────────────────────
    def _split_aliases():
        from amane.parsing import split_actor_aliases

        canonical, aliases = split_actor_aliases("小日向みゆう（清原みゆう）")
        if canonical != "小日向みゆう" or "清原みゆう" not in aliases:
            raise AssertionError(f"剥离结果异常: {canonical!r} {aliases!r}")
        plain, none_aliases = split_actor_aliases("三上悠亜")
        if plain != "三上悠亜" or none_aliases:
            raise AssertionError(f"无别名输入被改动: {plain!r} {none_aliases!r}")
        return "全角括号剥离正确"

    check("split_actor_aliases()", _split_aliases)

    # ── 元数据模型字段 (metadata_to_dict 逐字段读取) ───────────────
    # 爬虫层产出 MediaMetadata; 聚合层产出 AggregatedMetadata, 后者才带
    # extrafanart_urls / scores / external_ids / source_urls / field_sources,
    # scrape_core.metadata_to_dict 收到的是聚合结果.
    CRAWLER_FIELDS = (
        "number", "title", "studio", "publisher", "release", "runtime", "series",
        "plot", "actors", "tags", "directors", "poster_urls", "thumb_urls",
        "trailer_urls",
    )
    AGGREGATE_EXTRA = ("extrafanart_urls", "scores", "external_ids", "source_urls", "field_sources")

    def _crawler_fields():
        from amane.crawlers.models import MediaMetadata

        missing = [f for f in CRAWLER_FIELDS if f not in _field_names(MediaMetadata)]
        if missing:
            raise AssertionError("缺字段: " + ",".join(missing))
        return f"{len(CRAWLER_FIELDS)} 个字段齐备"

    def _aggregate_fields():
        import dataclasses

        from amane.aggregate.models import AggregatedMetadata

        missing = [
            f for f in CRAWLER_FIELDS + AGGREGATE_EXTRA
            if f not in _field_names(AggregatedMetadata)
        ]
        if missing:
            raise AssertionError("缺字段: " + ",".join(missing))
        kind = "dataclass" if dataclasses.is_dataclass(AggregatedMetadata) else "pydantic"
        return f"{len(CRAWLER_FIELDS) + len(AGGREGATE_EXTRA)} 个字段齐备 ({kind})"

    check("MediaMetadata 字段闭包", _crawler_fields)
    check("AggregatedMetadata 字段闭包", _aggregate_fields)

    def _actor_fields():
        from amane.crawlers.models import FilmActor

        missing = [f for f in ("name", "gender") if f not in _field_names(FilmActor)]
        if missing:
            raise AssertionError("缺字段: " + ",".join(missing))
        return "name/gender 齐备"

    check("FilmActor 字段", _actor_fields)

    # ── 日期归一化 (release / birthday 存库格式) ───────────────────
    def _normalize_date():
        from amane.utils.dates import normalize_calendar_date

        cases = {
            "2026-01-23": "2026-01-23",
            "2026/1/23": "2026-01-23",
            "2026年1月23日": "2026-01-23",
            "": None,
            "not-a-date": None,
        }
        bad = [f"{k!r}->{normalize_calendar_date(k)!r}(期望{v!r})"
               for k, v in cases.items() if normalize_calendar_date(k) != v]
        if bad:
            raise AssertionError("; ".join(bad))
        return "5 个用例通过"

    check("normalize_calendar_date()", _normalize_date)

    # ── DMM 配信日期的时区取日 (0.29.0 缺此函数, 导致 release 偏早一天) ──
    def _dmm_release_date():
        from amane.crawlers.sites.dmm import _dmm_release_date

        got = _dmm_release_date("2026-01-22T15:00:00+00:00")
        if got != "2026-01-23":
            raise AssertionError(f"UTC 瞬时值未转 JST: {got!r} 期望 '2026-01-23'")
        plain = _dmm_release_date("2026-01-23")
        if plain != "2026-01-23":
            raise AssertionError(f"纯日期被改动: {plain!r}")
        return "UTC->JST 取日正确"

    check("dmm._dmm_release_date()", _dmm_release_date, soft=True)

    # ── 演员资料模型字段 (scrape_actor 走 model_dump 后按名取) ─────
    ACTOR_FIELDS = (
        "name", "gender", "birthday", "birthplace", "height", "bust", "waist",
        "hip", "cup", "overview", "tagline", "aliases", "image_urls",
        "provider_ids", "source_url",
    )

    def _actor_profile_fields():
        import importlib

        import pydantic

        for path in ("amane.crawlers.actor.models", "amane.crawlers.actor", "amane.aggregate.actor"):
            try:
                mod = importlib.import_module(path)
            except ImportError:
                continue
            for obj in vars(mod).values():
                if not (isinstance(obj, type) and issubclass(obj, pydantic.BaseModel)):
                    continue
                fields = set(getattr(obj, "model_fields", {}))
                if {"name", "birthday", "image_urls"} <= fields:
                    missing = [f for f in ACTOR_FIELDS if f not in fields]
                    return f"{obj.__module__}.{obj.__name__} 命中" + (
                        f"; 缺 {','.join(missing)}" if missing else "; 字段齐备")
        raise AssertionError("未找到含 name/birthday/image_urls 的演员资料模型")

    check("演员资料模型字段", _actor_profile_fields, soft=True)

    # ── 版本回显 ──────────────────────────────────────────────────
    def _version():
        import amane

        v = getattr(amane, "__version__", None)
        if v:
            return v
        pj = HERE / "amane" / "pyproject.toml"
        if pj.exists():
            import tomllib

            with pj.open("rb") as fh:
                return tomllib.load(fh)["project"]["version"]
        return "unknown(见 amane-lock.json)"

    def _reason_split():
        """TimedCrawler 的死号/改版拆分依赖 amane 基类模板: Crawler.fetch 是协程且
        _search/_scrape 仍为抽象方法。基类若改了形态, _can_split 会静默退化成旧行为
        (两种 None 都记 no_usable_metadata), 真死号与站点改版重新同形 —— 那会让
        ClassifyErrorKind 把改版受害者判成死号并被"全部恢复"永久跳过。"""
        import asyncio

        from amane.crawlers.base import Crawler
        from amane.net.errors import FailureReason

        if not inspect.iscoroutinefunction(Crawler.fetch):
            raise AssertionError("Crawler.fetch 不再是协程, 拆分前提失效")
        missing = {"_search", "_scrape"} - set(Crawler.__abstractmethods__)
        if missing:
            raise AssertionError(f"基类模板缺抽象方法: {sorted(missing)}")

        import scrape_core as sc

        class _Stub(Crawler):
            @classmethod
            def profile(cls):
                return None

            def __init__(self, url):
                self.url = url

            async def _search(self, query, options=None):
                return self.url

            async def _scrape(self, url, options=None):
                return None

        class _Overrider(_Stub):
            async def fetch(self, query, options=None):
                return None

        def reason_of(inner):
            rep = {}
            tc = sc.TimedCrawler("c", inner, rep, 0, timeout=5.0)
            asyncio.run(tc.fetch("ABP-000"))
            return rep["c"]["reason"]

        if not sc.TimedCrawler("c", _Stub(None), {}, 0)._can_split():
            raise AssertionError("_can_split 对基类模板爬虫返回 False")
        if sc.TimedCrawler("c", _Overrider(None), {}, 0)._can_split():
            raise AssertionError("_can_split 误判覆写 fetch 的爬虫")
        got = reason_of(_Stub(None))
        if got != FailureReason.NOT_FOUND.value:
            raise AssertionError(f"搜索未命中应记 not_found, 实得 {got}")
        got = reason_of(_Stub("http://x/1"))
        if got != FailureReason.PARSE_ERROR.value:
            raise AssertionError(f"命中页面解析为空应记 parse_error, 实得 {got}")
        return "not_found/parse_error 拆分生效, 覆写爬虫回退 no_usable_metadata"

    check("TimedCrawler 死号/改版拆分", _reason_split)
    check("amane 版本", _version, soft=True)

    hard_fail = [c for c in HARD if not c["ok"]]
    soft_fail = [c for c in SOFT if not c["ok"]]

    if "--json" in sys.argv:
        print(json.dumps({
            "hard": HARD, "soft": SOFT,
            "hard_failed": [c["name"] for c in hard_fail],
            "soft_failed": [c["name"] for c in soft_fail],
        }, ensure_ascii=False, indent=2))
    else:
        for group, label in ((HARD, "硬契约"), (SOFT, "软契约")):
            print(f"== {label} ==")
            for c in group:
                mark = "PASS" if c["ok"] else "FAIL"
                print(f"  [{mark}] {c['name']}" + (f"  {c['detail']}" if c["detail"] else ""))
        print(f"\n硬契约 {len(HARD) - len(hard_fail)}/{len(HARD)} 通过"
              f"，软契约 {len(SOFT) - len(soft_fail)}/{len(SOFT)} 通过")

    return 1 if hard_fail else 0


if __name__ == "__main__":
    sys.exit(main())
