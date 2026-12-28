"""amane scrape-only sidecar 核心管线 (amane 薄封装, 零修改 amane 源码).

以 sys.path 源码方式加载 sidecar/amane/src, 只用 crawlers/aggregate/net/parsing/config 默认路由;
绕开 db/api/handlers/llm. 输出 JSON 键与 MovieLibrary 现有 Amane 解析器对齐
(AmaneMapResult / ApplyAmaneActor), 便于后端切换时复用映射逻辑.

调优环境变量(都可不设):
  SIDECAR_RATE          每 host 每秒请求数上限, 默认 2.0(对齐 amane SiteConfig.rate_limit 默认值)
  SIDECAR_SITE_TIMEOUT  单站抓取上限秒, 默认 25; 超时按 reason=timeout 记账并当作该站无结果
  SIDECAR_HTTP_TIMEOUT  单次 HTTP 请求超时秒, 默认 20(amane 默认 30)
  SIDECAR_HTTP_RETRIES  单次 HTTP 重试次数, 默认 0(amane 默认 2)
                        刻意设为 0: amane 的 WebClient._attempt 只在进入重试循环前 acquire 一次
                        限流许可(net/http.py:366), 普通重试(408/429/503/504/curl/timeout)只
                        sleep 后直接重发不再 acquire(仅指纹轮换路径 :437 补取), 于是源站开始
                        限流你的那一刻请求速率恰好翻倍且绕过限流器。等 2 秒后大概率还是 429,
                        重试收益低而封禁代价高。确有需要可用本变量手动调回。
"""
from __future__ import annotations

import asyncio
import json
import os
import re
import sys
import threading
import time
from pathlib import Path
from typing import Any
from urllib.parse import quote, urlsplit

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE / "amane" / "src"))

from amane.aggregate.engine import aggregate, compile_priority  # noqa: E402
from amane.config import SiteConfig  # noqa: E402
from amane.config.manager import _DEFAULT_CONTENT_ROUTES  # noqa: E402
from amane.crawlers.actor import actor_registry  # noqa: E402
from amane.crawlers.base import Crawler, CrawlerProfile  # noqa: E402
from amane.crawlers.factory import CrawlerFactory  # noqa: E402
from amane.crawlers.http import HttpClient  # noqa: E402
from amane.crawlers.models import FetchOptions, FilmActor, MediaMetadata, SearchQuery  # noqa: E402
from amane.net.errors import FailureReason  # noqa: E402
from amane.net.http import RateLimiters, WebClient  # noqa: E402
from parsel import Selector  # noqa: E402
from amane.parsing import ContentType, infer_content_type, split_actor_aliases  # noqa: E402
from amane.plugins.models import SourceTrait  # noqa: E402
from curl_cffi import requests as cffi_requests  # noqa: E402

# 批量刮削下这两项决定"会不会被站点封": 并发请求各带一套限流器等于没限流, 慢站会拖住整批
DEFAULT_RATE = float(os.environ.get("SIDECAR_RATE", "2.0"))
SITE_TIMEOUT = float(os.environ.get("SIDECAR_SITE_TIMEOUT", "25"))
HTTP_TIMEOUT = float(os.environ.get("SIDECAR_HTTP_TIMEOUT", "20"))
HTTP_RETRIES = int(os.environ.get("SIDECAR_HTTP_RETRIES", "0"))

# 字段级来源钉死(零额外请求): compile_priority(route, prefer) 把 prefer∩route 的站前置到该字段链首,
# _resolve_scalars 取链上第一个非空值 —— 于是发行日恒取 dmm(缺则 official, 再缺 javdb), 不再随
# 各站返回快慢在 dmm/javdb 间漂移. 键用 MetadataField 的字符串值(StrEnum 与其值同哈希, 与 amane 内部
# field_priority 查找互通); 只对确有多源不一致风险的字段钉, 其余字段仍走 route 默认序.
# 可被请求级 field_priority 覆盖(逐字段替换), field_blacklist 从链上剔除站点(exclude 优先于 prefer).
FIELD_PREFER: dict[str, list[str]] = {
    "release": ["dmm", "official", "javdb"],
}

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
    "fc2db.net": "https://fc2db.net/",
    "img.fc2db.net": "https://fc2db.net/",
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


class _HostBucket:
    """按 host 的严格平滑令牌桶(桶容量 1, 无突发), 语义对齐 amane 的 AsyncLimiter(1, 1/rate).

    不用 aiolimiter: 它的等待 Future 绑事件循环, 而 sidecar 每个请求一个独立事件循环
    (ThreadingHTTPServer + asyncio.run), 跨循环共享会炸. 这里只用 threading.Lock +
    time.monotonic() 预约时间片, 再各自 await sleep, 天然跨线程跨循环.
    """

    __slots__ = ("interval", "_next_at", "_lock")

    def __init__(self, rate: float) -> None:
        self.interval = 1.0 / rate if rate > 0 else 0.0
        self._next_at = 0.0
        self._lock = threading.Lock()

    async def acquire(self, amount: float = 1) -> None:
        if self.interval <= 0:
            return
        with self._lock:
            now = time.monotonic()
            slot = self._next_at if self._next_at > now else now
            self._next_at = slot + self.interval
            delay = slot - now
        if delay > 0:
            await asyncio.sleep(delay)


class SharedRateLimiters(RateLimiters):
    """进程级共享限流器.

    原先 build_http 每次请求都新建一个 RateLimiters, 于是 MovieLibrary 批量并发 N
    就有 N 套互不知情的限流器, 对同一站点实际速率是 N × default_rate(默认还是 5.0,
    而 amane 自己的 SiteConfig.rate_limit 默认 2.0). 灌万级片库时这是封 IP 的头号原因.
    WebClient 只经 limiters.get(host).acquire() 用限流器, 所以子类化替换即可, 不动 amane.
    """

    def __init__(self, default_rate: float = DEFAULT_RATE) -> None:
        super().__init__(default_rate=default_rate)
        self._buckets: dict[str, _HostBucket] = {}
        self._buckets_lock = threading.Lock()

    def get(self, host: str, *, rate: float | None = None) -> Any:
        with self._buckets_lock:
            bucket = self._buckets.get(host)
            if bucket is None:
                bucket = _HostBucket(rate or self._default_rate)
                self._buckets[host] = bucket
            return bucket

    def set_rate(self, host: str, rate: float) -> None:
        with self._buckets_lock:
            self._buckets[host] = _HostBucket(rate)


LIMITERS = SharedRateLimiters()


def _reason_of(exc: BaseException) -> str:
    """异常 → amane 的 FailureReason 值, 让调用方能按"超时/限流/未找到/解析失败"分类重试."""
    reason = getattr(exc, "reason", None)
    if reason is not None:
        return str(getattr(reason, "value", reason))
    if isinstance(exc, TimeoutError):
        return FailureReason.TIMEOUT.value
    return FailureReason.UNEXPECTED.value


class TimedCrawler:
    """包一层爬虫: 记每源成功/空/异常、耗时与失败原因, 并给单站加上限.

    amane 引擎没有站点级 deadline(只有单次 HTTP 请求的 timeout), 而 aggregate 用
    asyncio.gather 等全部节点 —— 一个慢站能把整次刮削拖到客户端超时(200s). 这里在
    外层 wait_for, 超时按 reason=timeout 记账, 该站当作无结果, 其余站照常用于取值.
    """

    def __init__(self, name: str, inner: Any, report: dict[str, dict], route_index: int,
                 timeout: float = SITE_TIMEOUT) -> None:
        self.name = name
        self.inner = inner
        self.report = report
        self.route_index = route_index
        self.timeout = timeout

    def _record(self, status: str, ms: int, reason: str | None, err: str | None) -> None:
        self.report[self.name] = {"site": self.name, "route_index": self.route_index,
                                  "status": status, "ms": ms, "reason": reason, "err": err}

    # amane 的 Crawler.fetch 把"搜索未命中"和"搜到页面但解析不出"一律收敛成 return None,
    # 而多数爬虫还把 404 的 RequestError(reason=NOT_FOUND) 自己吞成 None(caribbeancom:84 等),
    # 于是 per_site 只剩 no_usable_metadata 一种形态: 实测不存在的 ABP-000 在 dmm/javdb/
    # caribbeancom 三站全是 empty/no_usable_metadata, 而 reason=not_found 根本不产出 ——
    # 真死号与站点改版(schema 变更导致解析为空)在 reason 上完全同形。C# 侧 ClassifyErrorKind
    # 据此判死号, "全部恢复"又永久跳过死号, 结果是一次源站改版就能让整批番号静默缺失且不再重试。
    # 走基类模板的爬虫可以自己把这两步拆开(27/33 个站点如此): _search 未命中 = 真查无此号
    # (not_found, 判死号合理), 搜到 URL 而 _scrape 返回 None = 命中页面却解析不出(parse_error,
    # 属可重试的改版信号)。覆写了 fetch 的 6 个爬虫(caribbeancom/d2pass/h4610/heyzo/r18dev/
    # theporndb)语义自定义, 绕过 fetch 直调私有方法可能漏掉它们的前置处理, 故保持原样。
    def _can_split(self) -> bool:
        return (type(self.inner).fetch is Crawler.fetch
                and callable(getattr(self.inner, "_search", None))
                and callable(getattr(self.inner, "_scrape", None)))

    async def _fetch_split(self, query, options=None):
        """按基类 fetch 的同一步骤自行推进, 但把两种 None 区分开. 返回 (结果, reason, err)."""
        url = await self.inner._search(query, options)
        if not url:
            return None, FailureReason.NOT_FOUND.value, None
        meta = await self.inner._scrape(url, options)
        if meta is None:
            return None, FailureReason.PARSE_ERROR.value, f"命中页面但未解析出元数据: {str(url)[:200]}"
        return meta, None, None

    async def fetch(self, query, options=None):
        t0 = time.perf_counter()
        split = self._can_split()
        try:
            if split:
                r, reason, err = await asyncio.wait_for(self._fetch_split(query, options), self.timeout)
                status = "ok" if r is not None else "empty"
            else:
                r = await asyncio.wait_for(self.inner.fetch(query, options), self.timeout)
                status = "ok" if r is not None else "empty"
                reason = None if r is not None else FailureReason.NO_USABLE_METADATA.value
                err = None
        except TimeoutError:
            self._record("error", round((time.perf_counter() - t0) * 1000),
                         FailureReason.TIMEOUT.value, f"单站超过 {self.timeout:.0f}s 未返回, 已放弃")
            return None
        except Exception as exc:  # noqa: BLE001
            self._record("error", round((time.perf_counter() - t0) * 1000),
                         _reason_of(exc), f"{type(exc).__name__}: {str(exc)[:200]}")
            return None
        self._record(status, round((time.perf_counter() - t0) * 1000), reason, err)
        return r


def build_http(proxy: str | None = None) -> tuple[HttpClient, WebClient]:
    """每请求新建 WebClient(各自的事件循环与会话), 但限流器全进程共享一份."""
    web = WebClient(proxy=proxy, timeout=HTTP_TIMEOUT, max_retries=HTTP_RETRIES, limiters=LIMITERS)
    return HttpClient(web), web


# ── 按站凭证/调优注入: 实例本地 site_config.json, 零改 amane、不进 git、值不入日志 ──
# 形如 {"javdb": {"cookie": "remember_user_token=...; _session_id=..."}, "freejavbt": {"rate_limit": 1}}.
# cookie 支持整条 Cookie 头字符串或 {name: value} dict; 文件缺失/损坏返回空 = 完全等同现状(零回归).
# 经 CrawlerFactory(site_configs=...) 在构造期注入 SiteConfig, 由 amane Crawler._resolve_config 并入 self.cookies.

SITE_CONFIG_FILE = HERE / "site_config.json"
_sitecfg_guard = threading.Lock()
_sitecfg_cache: tuple[int, dict[str, SiteConfig]] = (-1, {})  # (mtime_ns; -1=文件不存在)


def _parse_cookie(value: Any) -> dict[str, str]:
    """整条 Cookie 头字符串或 dict → {name: value}; 非法项跳过."""
    if isinstance(value, dict):
        return {str(k): str(v) for k, v in value.items() if str(k).strip()}
    if isinstance(value, str):
        out: dict[str, str] = {}
        for part in value.split(";"):
            part = part.strip()
            if not part or "=" not in part:
                continue
            k, _, v = part.partition("=")
            if k.strip():
                out[k.strip()] = v.strip()
        return out
    return {}


def _build_site_config(cfg: dict) -> SiteConfig | None:
    """单站配置 dict → SiteConfig; 无任何有效字段或校验失败返回 None."""
    kwargs: dict[str, Any] = {}
    cookie = _parse_cookie(cfg.get("cookie"))
    if cookie:
        kwargs["cookie"] = cookie
    rl = cfg.get("rate_limit")
    if isinstance(rl, (int, float)) and not isinstance(rl, bool) and 0.1 <= float(rl) <= 100:
        kwargs["rate_limit"] = float(rl)
    proxy = cfg.get("proxy")
    if isinstance(proxy, str) and proxy.strip():
        kwargs["proxy"] = proxy.strip()
    if not kwargs:
        return None
    try:
        return SiteConfig(**kwargs)
    except Exception:  # noqa: BLE001  pydantic 校验失败(如非法 proxy)只跳过该站, 不阻断刮削
        return None


def load_site_configs() -> dict[str, SiteConfig]:
    """按 mtime 缓存读 site_config.json → {site: SiteConfig}. 缺失/损坏返回空 dict."""
    global _sitecfg_cache
    try:
        mtime = SITE_CONFIG_FILE.stat().st_mtime_ns
    except OSError:
        mtime = -1
    with _sitecfg_guard:
        if _sitecfg_cache[0] == mtime:
            return _sitecfg_cache[1]
    built: dict[str, SiteConfig] = {}
    if mtime != -1:
        try:
            raw = json.loads(SITE_CONFIG_FILE.read_text(encoding="utf-8"))
        except Exception:  # noqa: BLE001
            raw = None
        if isinstance(raw, dict):
            for site, cfg in raw.items():
                if not isinstance(cfg, dict):
                    continue
                sc = _build_site_config(cfg)
                if sc is not None and str(site).strip():
                    built[str(site).strip()] = sc
    with _sitecfg_guard:
        _sitecfg_cache = (mtime, built)
    return built


def site_config_summary() -> dict[str, list[str]]:
    """已配置凭证/调优的站点 → 生效字段名. 只列字段(cookie/rate_limit/proxy), 绝不回显其值.

    用 pydantic 的 model_fields_set 判定"显式配置过"的字段: rate_limit 默认值是 2 而非 None,
    靠 is not None 会把每个站都误报成配了限速.
    """
    out: dict[str, list[str]] = {}
    for site, sc in load_site_configs().items():
        fields = [name for name in ("cookie", "rate_limit", "proxy") if name in sc.model_fields_set]
        if fields:
            out[site] = fields
    return out


# ── 站点凭证写入/回读/实测(设置页「站点凭证」区块的后端) ──
# 与 routes 整表替换不同: 凭证按站增量合并(今天配 javdb、明天配 airav, 不重发整表).
# cookie 值绝不出现在任何回显/日志里: 回读只给字段名与 cookie 键名(标准名, 非密值).

UNSET = object()  # 区分"字段省略=保留原值"与"字段传 null/空=删除该字段"
_CURL_COOKIE_H = re.compile(r"""-H\s+\$?(['"])\s*cookie:\s*(.*?)\1""", re.I | re.S)
_CURL_COOKIE_B = re.compile(r"""(?:--cookie|-b)\s+\$?(['"])(.*?)\1""", re.I | re.S)
_SITE_RE = re.compile(r"[a-z0-9._-]+")


def _extract_cookie(raw: Any) -> dict[str, str]:
    """容错抠 cookie: 整条 Cookie 头 / document.cookie 串 / 浏览器「Copy as cURL」整段 → {name: value}.

    cURL 整段里混着 -H 'accept: ...' 等无关头, 直接按分号拆会污染, 故先识别 cURL 形态、
    只用正则抠出 cookie 头(-H 'cookie: ...')或 -b/--cookie 参数; 识别为 cURL 却抠不到则返回空
    (不退回裸解析). 普通串再去掉可能残留的 "cookie:" 前缀后按 _parse_cookie 拆.
    """
    if isinstance(raw, dict):
        return {str(k): str(v) for k, v in raw.items() if str(k).strip()}
    if not isinstance(raw, str):
        return {}
    s = raw.strip()
    if not s:
        return {}
    looks_curl = (re.search(r"(?i)\bcurl\b", s) or "-H " in s or "--compressed" in s
                  or re.search(r"(?m)^\s*-b\s", s))
    if looks_curl:
        m = _CURL_COOKIE_H.search(s) or _CURL_COOKIE_B.search(s)
        if not m:
            return {}
        s = m.group(2).strip()
    s = re.sub(r"(?i)^\s*cookie\s*:\s*", "", s.strip())
    return _parse_cookie(s)


def _read_site_config_raw() -> dict:
    try:
        cur = json.loads(SITE_CONFIG_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001  缺失/损坏 → 当作空表(绝不阻断写入)
        return {}
    return cur if isinstance(cur, dict) else {}


def _site_config_updated_at() -> str | None:
    try:
        return time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(SITE_CONFIG_FILE.stat().st_mtime))
    except OSError:
        return None


def save_site_config(site: Any, cookie: Any = UNSET, rate_limit: Any = UNSET,
                     proxy: Any = UNSET, clear: bool = False) -> tuple[bool, str, dict]:
    """增量按站合并 → 校验 → 整文件原子写 site_config.json(temp+os.replace) → 失效读缓存.

    cookie/rate_limit/proxy 省略(UNSET)=保留原值; 传 null/空串=删除该字段; clear=True 删整站.
    cookie 入参经 _extract_cookie 容错解析后以 {name:value} 规范化落盘. 返回 (ok, 错误原因, catalog).
    """
    site = str(site or "").strip().lower()
    if not _SITE_RE.fullmatch(site):
        return False, "站点名非法(只允许小写字母/数字与 . _ -)", {}
    if site not in _all_source_ids():
        return False, f"未知站点: {site}(不在已注册源池, 检查拼写)", {}
    raw = _read_site_config_raw()
    cur_entry = raw.get(site)
    entry: dict = dict(cur_entry) if isinstance(cur_entry, dict) else {}
    if clear:
        raw.pop(site, None)
    else:
        if cookie is not UNSET:
            if cookie is None or (isinstance(cookie, str) and not cookie.strip()):
                entry.pop("cookie", None)
            else:
                parsed = _extract_cookie(cookie)
                if not parsed:
                    return False, "未能从输入解析出任何 cookie 键值(确认粘贴完整, 或改用整条 Cookie 头)", {}
                entry["cookie"] = parsed
        if rate_limit is not UNSET:
            if rate_limit is None or rate_limit == "":
                entry.pop("rate_limit", None)
            else:
                try:
                    rl = float(rate_limit)
                except (TypeError, ValueError):
                    return False, "rate_limit 必须是数字", {}
                if not 0.1 <= rl <= 100:
                    return False, "rate_limit 需在 0.1 ~ 100 之间", {}
                entry["rate_limit"] = rl
        if proxy is not UNSET:
            if proxy is None or (isinstance(proxy, str) and not proxy.strip()):
                entry.pop("proxy", None)
            else:
                entry["proxy"] = str(proxy).strip()
        if _build_site_config(entry) is None:  # 合并后无任何有效字段 → 等价删除该站
            raw.pop(site, None)
        else:
            raw[site] = entry
    tmp = SITE_CONFIG_FILE.with_name(f"site_config.json.{os.getpid()}.tmp")
    try:
        tmp.write_text(json.dumps(raw, ensure_ascii=False, indent=2), encoding="utf-8")
        os.replace(tmp, SITE_CONFIG_FILE)
    except OSError as exc:
        try:
            tmp.unlink()
        except OSError:
            pass
        return False, f"写入 site_config.json 失败: {type(exc).__name__}: {exc}", {}
    global _sitecfg_cache
    with _sitecfg_guard:
        _sitecfg_cache = (-2, {})  # 强制下次 load 重读(写后立即可用)
    return True, "", site_config_catalog()


def site_config_catalog() -> dict:
    """已配凭证站点回读(供设置页展示): 每站生效字段名 + cookie 键名清单与数量, 绝不回显 cookie 值.

    sites 为全量已注册源 id(前端站点下拉/datalist 用); cookie_names 是标准键名(cf_clearance 等),
    非密值, 展示出来便于用户确认粘对了没有.
    """
    configs: dict[str, dict] = {}
    for site, sc in load_site_configs().items():
        fields = [n for n in ("cookie", "rate_limit", "proxy") if n in sc.model_fields_set]
        item: dict = {"fields": fields}
        ck = getattr(sc, "cookie", None)
        if isinstance(ck, dict) and ck:
            item["cookie_count"] = len(ck)
            item["cookie_names"] = sorted(str(k) for k in ck)
        if "rate_limit" in sc.model_fields_set:
            item["rate_limit"] = sc.rate_limit
        if "proxy" in sc.model_fields_set:
            item["has_proxy"] = True
        configs[site] = item
    return {"ok": True, "configs": configs, "sites": sorted(_all_source_ids()),
            "updated_at": _site_config_updated_at(), "generated_at": _now_iso()}


# 各站内置探测番号: 保存 cookie 后用它实刮一次, 看是否仍 login_required. 无内置的站需用户自填番号.
SITE_PROBE_CODES: dict[str, str] = {"javdb": "ABP-340"}


async def test_site_config(site: Any, code: str | None = None, proxy: str | None = None) -> dict:
    """用已配凭证实刮一个探测番号, 判定 cookie 是否生效(关键信号: 是否仍 login_required).

    只发该站(sites=[site])一次刮削; login_required=站点整页弹登录面板(cookie 无效/过期/未配),
    其余(命中/未命中/解析失败)都说明已通过登录校验. 不记录、不回显 cookie 值.
    """
    site = str(site or "").strip().lower()
    if site not in _all_source_ids():
        return {"ok": False, "message": f"未知站点: {site}"}
    cfgs = load_site_configs()
    has_cookie = site in cfgs and "cookie" in cfgs[site].model_fields_set
    probe = (str(code).strip() if code else "") or SITE_PROBE_CODES.get(site, "")
    if not probe:
        return {"ok": False, "message": "该站无内置探测番号, 请在测试框填一个该站存在的番号再测"}
    try:
        res = await scrape_code(probe, proxy=proxy, sites=[site])
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "message": f"探测失败: {type(exc).__name__}: {str(exc)[:200]}"}
    ps = (res.get("per_site") or [{}])[0]
    reason = ps.get("reason")
    status = ps.get("status")
    found = bool(res.get("found"))
    login_required = reason == str(FailureReason.LOGIN_REQUIRED)
    if login_required:
        msg = ("仍要求登录: cookie 无效或已过期, 请重新获取后保存" if has_cookie
               else "该站要求登录, 但尚未配置 cookie")
    elif found or status == "ok":
        msg = (f"cookie 生效: 成功抓到 {probe}" if has_cookie
               else f"连通正常: 成功抓到 {probe}(该站未配 cookie 也可用)")
    elif reason in (str(FailureReason.NOT_FOUND), str(FailureReason.NO_USABLE_METADATA)):
        msg = (f"已通过登录校验(cookie 生效), 但探测番号 {probe} 在本站未命中, 可换一个番号复测"
               if has_cookie else f"连通正常, 但 {probe} 在本站未命中")
    else:
        msg = f"已连接({reason or status}), 未见登录拦截"
    return {"ok": True, "site": site, "code": probe, "status": status, "reason": reason,
            "found": found, "login_required": login_required, "has_cookie": has_cookie, "message": msg}


# ── sidecar 原生兜底源: 不经 amane registry/CrawlerFactory, 路由含其名时由 _native_crawler 直接实例化 ──
# 对上游坚持零修改, 故新源写在这里而不是塞进 amane。继承 Crawler 且不覆写 fetch →
# TimedCrawler._can_split 为真, 自动获得 not_found(搜索未命中)/parse_error(命中却解析不出) 拆分。

FC2DB_DIGITS = re.compile(r"(\d{4,})")
_FC2DB_TITLE_HEAD = re.compile(r"^\s*FC2[-_ ]?(?:PPV[-_ ]?)?\d+\s*", re.I)
_FC2DB_TITLE_TAIL = re.compile(r"\s*[\u2013\u2014-]\s*FC2DB\s*$", re.I)
_FC2DB_TAGS = re.compile(r"タグ：(.*?)(?:。|$)")
_FC2DB_ISO_DUR = re.compile(r"PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?", re.I)
_FC2DB_JP_DUR = re.compile(r"収録時間：(\d+):(\d+):(\d+)")
_FC2DB_JSONLD = re.compile(r'<script[^>]*application/ld\+json[^>]*>(.*?)</script>', re.S | re.I)
_FC2DB_TITLE_TAG = re.compile(r"<title>(.*?)</title>", re.S | re.I)


def _fc2db_video_object(text: str) -> dict | None:
    for m in _FC2DB_JSONLD.finditer(text):
        try:
            data = json.loads(m.group(1).strip())
        except Exception:  # noqa: BLE001
            continue
        for it in (data if isinstance(data, list) else [data]):
            if isinstance(it, dict) and it.get("@type") == "VideoObject":
                return it
    return None


def _fc2db_persons(value: Any) -> list[dict]:
    items = value if isinstance(value, list) else ([value] if isinstance(value, dict) else [])
    return [p for p in items if isinstance(p, dict)]


def _fc2db_minutes(iso: Any, text: str) -> int | None:
    if isinstance(iso, str):
        m = _FC2DB_ISO_DUR.search(iso)
        if m:
            h, mi, s = (int(g) if g else 0 for g in m.groups())
            total = h * 60 + mi + (1 if s >= 30 else 0)
            if total > 0:
                return total
    mm = _FC2DB_JP_DUR.search(text or "")
    if mm:
        h, mi, s = (int(x) for x in mm.groups())
        total = h * 60 + mi + (1 if s >= 30 else 0)
        if total > 0:
            return total
    return None


def _fc2db_tags(description: Any) -> list[str]:
    m = _FC2DB_TAGS.search(description or "")
    if not m:
        return []
    return [t.strip() for t in re.split(r"[、,]", m.group(1)) if t.strip()]


async def _fc2db_get(url: str, cookies: dict | None = None) -> str | None:
    """fc2db.net 专用抓取: 绕开 amane WebClient 的浏览器 TLS 指纹.

    实测该站 Cloudflare「年齢確認」门只挑战 chrome/safari 等浏览器指纹(一律回 3820 字节空门页),
    而 impersonate=None 的纯 curl_cffi 请求直通完整内容页(约 67KB, 含 VideoObject)。amane WebClient
    固定走指纹轮换、无法关闭 impersonate, 故 fc2db 自带这条抓取路径; 仍经进程级 LIMITERS 限流。
    """
    await LIMITERS.get("fc2db.net").acquire()
    proxy = os.environ.get("SIDECAR_PROXY") or None
    try:
        async with cffi_requests.AsyncSession(impersonate=None) as s:
            r = await s.get(url, timeout=int(HTTP_TIMEOUT),
                            proxies=({"http": proxy, "https": proxy} if proxy else None),
                            cookies=cookies or None)
            if r.status_code != 200:
                return None
            return r.text
    except Exception:  # noqa: BLE001  网络错/超时/非 200 一律视为搜索未命中
        return None


class Fc2DbCrawler(Crawler):
    """fc2db.net 原生兜底源(WordPress + VideoObject JSON-LD). 实测纯 HTTP 可达, 无需浏览器/CF.

    番号→ /work/<数字>/ 直达页; 标题取 <title> 去掉番号前缀与「 – FC2DB」后缀(og:title 只有番号不可用),
    其余字段从 VideoObject 的 name/uploadDate/duration/actor/publisher/thumbnailUrl/description 解析.
    """

    @classmethod
    def profile(cls) -> CrawlerProfile:
        return CrawlerProfile(name="fc2db", base_url="https://fc2db.net", same_origin_referer=True)

    async def _search(self, query: SearchQuery, options: FetchOptions | None = None) -> str | None:
        m = FC2DB_DIGITS.search(query.number or "")
        if not m:
            return None
        digits = m.group(1)
        url = f"{self.base_url}/work/{digits}/"
        text = await _fc2db_get(url, self.cookies)
        if not text or "VideoObject" not in text:
            return None
        self._html = text
        self._digits = digits
        return url

    async def _scrape(self, url: str, options: FetchOptions | None = None) -> MediaMetadata | None:
        text = getattr(self, "_html", "")
        if not text:
            return None
        vo = _fc2db_video_object(text)
        if vo is None:
            return None
        um = FC2DB_DIGITS.search(url or "")
        digits = getattr(self, "_digits", "") or (um.group(1) if um else "")
        tm = _FC2DB_TITLE_TAG.search(text)
        title = None
        if tm:
            t = html_unescape(tm.group(1).strip())
            title = _FC2DB_TITLE_TAIL.sub("", _FC2DB_TITLE_HEAD.sub("", t)).strip() or None
        actors = [a.get("name") for a in _fc2db_persons(vo.get("actor")) if a.get("name")]
        studio = None
        pub = vo.get("publisher")
        if isinstance(pub, dict) and pub.get("name"):
            studio = str(pub["name"])
        thumb = vo.get("thumbnailUrl")
        if isinstance(thumb, list):
            posters = [str(u) for u in thumb if u]
        elif isinstance(thumb, str) and thumb:
            posters = [thumb]
        else:
            posters = []
        return MediaMetadata(
            number=f"FC2-PPV-{digits}" if digits else None,
            title=title,
            actors=actors,
            studio=studio,
            release=vo.get("uploadDate") or None,
            runtime=_fc2db_minutes(vo.get("duration"), text),
            tags=_fc2db_tags(vo.get("description")),
            poster_urls=posters,
            thumb_urls=list(posters),
            source_url=url,
        )


from html import unescape as html_unescape  # noqa: E402


# 原生源名 → 爬虫类 / 支持的内容类型. 加进路由校验、源清单、支持类型表, 但排除出 amane 健康探测
# (ConnectivityChecker 内部走 amane factory.get, 原生源不在 registry 会误报 failed).
NATIVE_SOURCES: dict[str, type[Crawler]] = {"fc2db": Fc2DbCrawler}
NATIVE_TYPES: dict[str, ContentType] = {"fc2db": ContentType.FC2}


def _native_profile(name: str) -> Any:
    cls = NATIVE_SOURCES.get(name)
    return cls.profile() if cls is not None else None


def _native_crawler(name: str, http: HttpClient) -> Any:
    """路由含原生源名时直接实例化(带 site_config.json 里该站的凭证/调优). 非原生源返回 None."""
    cls = NATIVE_SOURCES.get(name)
    if cls is None:
        return None
    return cls(http, load_site_configs().get(name))


# 欧美番号的惯用形态是带日期尾(Vixen.23.01.15); 没有日期尾的"认不出"更可能是写法不规范的有码番号
_WESTERN_DATE = re.compile(r"\d{2}[-._]\d{2}[-._]\d{2}")


def content_type_for_code(code: str) -> ContentType:
    """番号 → 内容类型, 决定走哪条默认路由.

    旧实现只分 FC2 与 CENSORED, HEYZO/300MIUM/MD0165 等一律走有码路由, 漏掉类型专属源.
    改用 amane 原生 infer_content_type, 但要对它的兜底设一道闸: 认不出的形态它一律判
    WESTERN(欧美路由只有 theporndb/javdb/freejavbt, 没有 dmm), 而片库里更常见的是错字
    或不规范写法的有码番号 —— 一个错字就把最好的源丢掉不划算, 所以只在番号确实带欧美
    日期尾时才认 WESTERN, 否则退回 CENSORED(与旧行为一致).
    """
    upper = (code or "").upper()
    if upper.startswith("FC2"):
        return ContentType.FC2
    try:
        ct = infer_content_type(code or "")
    except Exception:  # noqa: BLE001
        return ContentType.CENSORED
    if ct is ContentType.WESTERN and not _WESTERN_DATE.search(code or ""):
        return ContentType.CENSORED
    return ct


def parse_content_type(raw: str | None) -> ContentType | None:
    """请求级 content_type 覆盖; 非法取值返回 None 由调用方记 warning."""
    if not raw or not raw.strip():
        return None
    try:
        return ContentType(raw.strip().lower())
    except ValueError:
        return None


def route_for_code(code: str, content_type: str | None = None) -> list[str]:
    """番号(+可选覆盖) → 生效有序路由(含 routes.json 自定义覆盖, 见"路由编辑"节)."""
    ct = parse_content_type(content_type) or content_type_for_code(code)
    return effective_routes().get(str(ct), [])


def _needs_partial(crawler: Any) -> bool:
    """该来源是否声明 NEEDS_PARTIAL(需要前序聚合结果), 要排到第二段执行.

    sidecar 原先不给 aggregate 传 deferred_sites, official 在第一段就跑, 拿不到
    partial_result.studio, 只能靠番号前缀命中, "按厂牌别名解析官网域名"那条路永久失效.
    """
    try:
        return SourceTrait.NEEDS_PARTIAL in (crawler.profile().traits or frozenset())
    except Exception:  # noqa: BLE001
        return False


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


def raw_site_dict(md: Any, number: str, site: str) -> dict:
    """单站 MediaMetadata(pydantic) → 对比来源界面 JSON; 键对齐 metadata_to_dict 供前端复用.

    MediaMetadata 没有聚合层的 extrafanart_urls/scores/field_sources 等字段: 剧照直接是平铺
    list, 评分是单值 score + score_max(5/10 量表). 这里归一成十分制, 前端按 /2 折算 0-5 星.
    """
    score = getattr(md, "score", None)
    smax = getattr(md, "score_max", None) or 10
    norm = round(float(score) / float(smax) * 10, 1) if score is not None else None
    return {
        "number": md.number or number,
        "title": md.title or "",
        "studio": md.studio or "",
        "publisher": md.publisher or "",
        "release": str(md.release or ""),
        "runtime": md.runtime,
        "series": md.series or "",
        "plot": md.plot or "",
        "actors": [_actor_dict(a) for a in md.actors],
        "tags": list(md.tags or []),
        "directors": list(md.directors or []),
        "poster_urls": list(md.poster_urls or []),
        "thumb_urls": list(md.thumb_urls or []),
        "trailer_urls": list(md.trailer_urls or []),
        "extrafanart": [u for u in (md.extrafanart or []) if u],
        "scores": [{"site": site, "score": norm}] if norm is not None else [],
        "source_url": getattr(md, "source_url", None),
    }


def _norm_field_map(raw: dict | None) -> dict[str, list[str]]:
    """把请求传来的 {字段: [站点,...]} 规范成 {str: list[str]}, 丢弃非法项(键非字符串/值非站点列表)."""
    out: dict[str, list[str]] = {}
    if not isinstance(raw, dict):
        return out
    for k, v in raw.items():
        if not isinstance(k, str) or not k:
            continue
        if isinstance(v, str):
            v = [v]
        if not isinstance(v, (list, tuple)):
            continue
        sites = [str(s).strip() for s in v if str(s).strip()]
        if sites:
            out[k] = sites
    return out


def _merge_prefer(override: dict | None) -> dict[str, list[str]]:
    """FIELD_PREFER(默认钉死) 叠加请求级 field_priority: 同字段以请求为准(逐字段整体替换)."""
    merged = {k: list(v) for k, v in FIELD_PREFER.items()}
    merged.update(_norm_field_map(override))
    return merged


async def scrape_code(code: str, proxy: str | None = None, sites: list[str] | None = None,
                      content_type: str | None = None,
                      field_priority: dict | None = None,
                      field_blacklist: dict | None = None) -> dict:
    warnings: list[str] = []
    ct = parse_content_type(content_type)
    if content_type and ct is None:
        warnings.append(f"content_type={content_type!r} 不是合法类型, 已按番号推断")
    ct = ct or content_type_for_code(code)
    default_route = [str(s) for s in _DEFAULT_CONTENT_ROUTES[ct]]
    route = ([s.strip() for s in sites if s and s.strip()] if sites
             else [s for s in effective_routes().get(str(ct), []) if s.strip()])
    if sites:
        outside = [s for s in route if s not in default_route]
        if outside:
            warnings.append(f"指定源 {','.join(outside)} 不在 {ct.value} 默认路由内")
    if not route:
        # 生效路由为空 = 该类型在设置页被清空(禁用刮削), 不发任何网络请求直接返回
        warnings.append(f"{ct.value} 的路由为空: 该类型刮削已被禁用, 可在设置-源配置恢复")
        return {
            "found": False, "has_title": False, "has_any": False,
            "code": code, "content_type": ct.value,
            "route": [], "default_route": default_route, "route_disabled": True,
            "deferred_sites": [], "field_priority": {}, "field_blacklist": {},
            "total_ms": 0, "metadata": {}, "sites_queried": [], "failed_sites": [],
            "per_site": [], "warnings": warnings,
        }

    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http, site_configs=load_site_configs())

        # report 以站名为键, 最后按 route 顺序还原 —— TimedCrawler 是完成时写入,
        # 直接用列表会让 per_site 顺序随网络快慢每次不同, UI 无法对照
        report: dict[str, dict] = {}
        crawlers: dict[str, TimedCrawler] = {}
        deferred: set[str] = set()
        for idx, name in enumerate(route):
            c = await factory.get(name) or _native_crawler(name, http)
            if c is None:
                report[name] = {"site": name, "route_index": idx, "status": "unregistered", "ms": 0,
                                "reason": FailureReason.CRAWLER_UNAVAILABLE.value, "err": None}
                continue
            crawlers[name] = TimedCrawler(name, c, report, idx)
            if _needs_partial(c):
                deferred.add(name)
        # prefer = 钉死的默认(FIELD_PREFER) 叠加请求级逐字段覆盖; exclude 从链上剔除(exclude 胜过 prefer)
        prefer = _merge_prefer(field_priority)
        exclude = _norm_field_map(field_blacklist)
        priority = compile_priority(route, prefer, exclude)
        t0 = time.perf_counter()
        result = await aggregate(SearchQuery(number=code), crawlers, priority,
                                 deferred_sites=frozenset(deferred))
        total_ms = round((time.perf_counter() - t0) * 1000)
        md = metadata_to_dict(result.metadata, code)
        has_title = bool(md["title"])
        # 只补图/剧情而没有 title 的源不该被当成"完全没刮到", 但 found 语义保持不变(C# 侧按 title 判成败)
        has_any = has_title or any((md["plot"], md["actors"], md["studio"], md["release"],
                                    md["series"], md["poster_urls"], md["thumb_urls"], md["extrafanart"]))
        return {
            "found": has_title,
            "has_title": has_title,
            "has_any": has_any,
            "code": code,
            "content_type": ct.value,
            "route": route,
            "default_route": default_route,
            "route_disabled": False,
            "deferred_sites": sorted(deferred),
            "field_priority": {k: list(v) for k, v in prefer.items()},
            "field_blacklist": {k: list(v) for k, v in exclude.items()},
            "total_ms": total_ms,
            "metadata": md,
            "sites_queried": list(result.sites_queried),
            "failed_sites": list(result.failed_sites),
            "per_site": [report[n] for n in route if n in report],
            "warnings": warnings,
        }
    finally:
        await web.close()


async def compare_code(code: str, proxy: str | None = None, sites: list[str] | None = None,
                       content_type: str | None = None) -> dict:
    """各站并行取原始元数据, 供"对比来源"合并界面逐字段挑选.

    不走 aggregate: 合并只产一份结果, 对比需要每站原值. official 等 NEEDS_PARTIAL
    来源单跑拿不到前序聚合的 partial_result(如 studio), 作为对比候选之一可接受.
    """
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http, site_configs=load_site_configs())
        ct = parse_content_type(content_type) or content_type_for_code(code)
        default_route = [str(s) for s in _DEFAULT_CONTENT_ROUTES[ct]]
        route = ([s.strip() for s in sites if s and s.strip()] if sites
                 else [s for s in effective_routes().get(str(ct), []) if s.strip()])
        if not route:
            return {"code": code, "content_type": ct.value, "route": [],
                    "default_route": default_route, "route_disabled": True,
                    "total_ms": 0, "raw": {}, "per_site": []}
        report: dict[str, dict] = {}
        crawlers: dict[str, TimedCrawler] = {}
        for idx, name in enumerate(route):
            c = await factory.get(name) or _native_crawler(name, http)
            if c is None:
                report[name] = {"site": name, "route_index": idx, "status": "unregistered", "ms": 0,
                                "reason": FailureReason.CRAWLER_UNAVAILABLE.value, "err": None}
                continue
            crawlers[name] = TimedCrawler(name, c, report, idx)
        t0 = time.perf_counter()
        query = SearchQuery(number=code)
        results = await asyncio.gather(*(c.fetch(query) for c in crawlers.values()))
        total_ms = round((time.perf_counter() - t0) * 1000)
        raw = {name: raw_site_dict(r, code, name) for name, r in zip(crawlers, results) if r is not None}
        return {
            "code": code,
            "content_type": ct.value,
            "route": route,
            "default_route": default_route,
            "route_disabled": False,
            "total_ms": total_ms,
            "raw": raw,
            "per_site": [report[n] for n in route if n in report],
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
        factory = CrawlerFactory(http, site_configs=load_site_configs())
        site_list = sites or actor_registry.sites()
        metas: dict[str, dict] = {}
        report: dict[str, dict] = {}
        ordered_sites = sorted(site_list, key=lambda x: ACTOR_SITE_PRIORITY.index(x) if x in ACTOR_SITE_PRIORITY else 99)

        # 各站并发抓取(旧实现是串行 for, N 站累加 N×单站耗时): 合并顺序只由 ACTOR_SITE_PRIORITY 决定,
        # 与完成先后无关, 故并发不改变输出; 限流走进程级 LIMITERS, 并发对同站仍受 2.0 req/s 约束.
        async def fetch_one(s: str) -> tuple[str, dict | None, dict]:
            c = await factory.get_actor(s)
            if c is None:
                return s, None, {"status": "unregistered", "ms": 0,
                                 "reason": FailureReason.CRAWLER_UNAVAILABLE.value}
            t0 = time.perf_counter()
            try:
                meta = await asyncio.wait_for(c.fetch(query_name), SITE_TIMEOUT)
                ms = round((time.perf_counter() - t0) * 1000)
                if meta is None:
                    return s, None, {"status": "empty", "ms": ms, "reason": FailureReason.NO_USABLE_METADATA.value}
                return s, meta.model_dump(mode="json"), {"status": "ok", "ms": ms, "reason": None}
            except TimeoutError:
                return s, None, {"status": "error", "ms": round((time.perf_counter() - t0) * 1000),
                                 "reason": FailureReason.TIMEOUT.value,
                                 "err": f"单站超过 {SITE_TIMEOUT:.0f}s 未返回, 已放弃"}
            except Exception as exc:  # noqa: BLE001
                return s, None, {"status": "error", "ms": round((time.perf_counter() - t0) * 1000),
                                 "reason": _reason_of(exc),
                                 "err": f"{type(exc).__name__}: {str(exc)[:200]}"}

        for s, meta, rep in await asyncio.gather(*(fetch_one(x) for x in ordered_sites)):
            report[s] = rep
            if meta is not None:
                metas[s] = meta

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


# ── 网络检测 + 路由编辑: 源能力清单 + 内容路由(读/写) + 连通性探测 ─────────────────
# 零修改 amane: 逐源探测直接复用 ConnectivityChecker._check_one(含取实例保护、异常归类、
# 计时), 本层只补并发上限、外层超时兜底与 60s 结果缓存. 默认探测集为 content_routes 并集
# ∪ 演员注册表源(阶段②起替代 _configured_ids, 与日常抓取真正用到的源对齐), scope=all 覆盖全部已注册源.

_HEALTH_TTL_S = 60.0
_PROBE_CONCURRENCY = 8
_health_guard = threading.Lock()
_health_items: dict[str, dict] = {}   # source_id -> 最近一次探测条目(序列化)
_health_ts: dict[str, float] = {}     # source_id -> monotonic 写入时刻


def _now_iso() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime())


def source_catalog() -> dict:
    """源能力清单, 取自 amane 源注册表与默认路由(不加载用户配置文件).

    content_types 由 content_routes 反推(来源本身不声明类型, 类型→站点映射在配置层);
    needs_credential 取 amane 唯一配了 api_token 的站点名单(theporndb).
    """
    from amane.config import HotSettings
    from amane.crawlers.registry import registry

    hot = HotSettings()
    routes = effective_routes()
    types_by_site: dict[str, list[str]] = {}
    for ct, sites in routes.items():
        for s in sites:
            types_by_site.setdefault(s, []).append(ct)
    profile_sites = [str(s) for s in hot.actor_scraping.profile_sites]
    image_sites = [str(s) for s in hot.actor_scraping.image_sites]

    def entry(site: str, kind: str, prof: Any) -> dict:
        return {
            "site": site,
            "kind": kind,
            "base_url": str(getattr(prof, "base_url", "") or ""),
            "capabilities": sorted(str(c) for c in (prof.effective_capabilities() if prof else [])),
            "traits": sorted(str(t) for t in (getattr(prof, "traits", None) or frozenset())),
            "content_types": types_by_site.get(site, []),
            "actor_profile": site in profile_sites,
            "actor_image": site in image_sites,
            "needs_credential": site == "theporndb",
            "use_browser": (
                str(hot.scraping.site_config[site].use_browser) if site in hot.scraping.site_config else "auto"
            ),
        }

    def profile_of(cls: Any) -> Any:
        try:
            return cls.profile() if cls is not None else None
        except Exception:  # noqa: BLE001
            return None

    film_sites = sorted({*(str(s) for s in registry.sites()), *NATIVE_SOURCES})
    actor_sites = {str(s) for s in actor_registry.sites()}
    sources = []
    for s in film_sites:
        prof = profile_of(registry.get(s)) or _native_profile(s)
        # 双注册站归 film, 与 ConnectivityChecker._identify 的取实例路径一致
        sources.append(entry(s, "film", prof))
    for s in sorted(actor_sites - set(film_sites)):
        sources.append(entry(s, "actor", profile_of(actor_registry.get(s))))
    return {
        "ok": True,
        "sources": sources,
        "routes": routes,
        "actor_profile_sites": profile_sites,
        "actor_image_sites": image_sites,
        "generated_at": _now_iso(),
    }


def _used_source_ids() -> set[str]:
    """日常抓取实际用到的源: 生效 content_routes 并集 ∪ 演员注册表全部源, 供 health 默认探测集."""
    ids = {str(s) for sites in effective_routes().values() for s in sites}
    ids |= {str(s) for s in actor_registry.sites()}
    return ids


def _all_source_ids() -> set[str]:
    from amane.crawlers.registry import registry
    return ({str(s) for s in registry.sites()} | {str(s) for s in actor_registry.sites()}
            | set(NATIVE_SOURCES))


# ── 路由编辑(阶段③): 实例本地 routes.json 覆盖层, 零改 amane、不动桌面版 config.toml ──
# 生效路由 = routes.json 里出现的类型用文件值, 缺失类型回退 amane 内置默认; 空数组=禁用该类型刮削.
# 校验通过的完整 7 类型映射才落盘(temp+os.replace 原子替换), 文件损坏时整体回退默认绝不阻断刮削.

ROUTES_FILE = HERE / "routes.json"
_routes_guard = threading.Lock()
_routes_cache: tuple[int, dict[str, list[str]] | None] = (-1, None)  # (mtime_ns, 解析结果; -1=文件不存在)


def _type_slugs() -> list[str]:
    return [str(ct) for ct in ContentType]


def _default_routes_table() -> dict[str, list[str]]:
    return {str(ct): [str(s) for s in _DEFAULT_CONTENT_ROUTES.get(ct, [])] for ct in ContentType}


def _routes_override() -> dict[str, list[str]] | None:
    """按 mtime 失效缓存读 routes.json; 无文件/不可解析返回 None(整体回退内置默认)."""
    global _routes_cache
    try:
        mtime = ROUTES_FILE.stat().st_mtime_ns
    except OSError:
        mtime = -1
    with _routes_guard:
        if _routes_cache[0] == mtime:
            return _routes_cache[1]
    parsed: dict[str, list[str]] | None = None
    if mtime != -1:
        try:
            raw = json.loads(ROUTES_FILE.read_text(encoding="utf-8"))
            routes = raw.get("routes") if isinstance(raw, dict) else None
            if isinstance(routes, dict):
                parsed = {str(k): [str(s).strip() for s in v if str(s).strip()]
                          if isinstance(v, list) else [] for k, v in routes.items()}
            else:
                parsed = None
        except Exception:  # noqa: BLE001
            parsed = None
    with _routes_guard:
        _routes_cache = (mtime if parsed is not None else -2, parsed)
    return parsed


def _routes_file_updated_at() -> str | None:
    try:
        raw = json.loads(ROUTES_FILE.read_text(encoding="utf-8"))
    except Exception:  # noqa: BLE001
        return None
    return str(raw.get("updated_at") or "") or None if isinstance(raw, dict) else None


def effective_routes() -> dict[str, list[str]]:
    """全部 7 内容类型的生效路由(有序): 覆盖文件优先, 缺失类型回退 amane 内置."""
    ov = _routes_override()
    defaults = _default_routes_table()
    if ov is None:
        return defaults
    return {t: (list(ov[t]) if t in ov else defaults[t]) for t in defaults}


def _supported_types_table() -> dict[str, set[str]]:
    """site → 支持的内容类型集合: 内置默认路由 ∪ 当前生效路由反推并集(源本身不声明类型)."""
    table: dict[str, set[str]] = {}
    for routes in (_default_routes_table(), effective_routes()):
        for t, sites in routes.items():
            for s in sites:
                table.setdefault(s, set()).add(t)
    for s, ct in NATIVE_TYPES.items():
        table.setdefault(s, set()).add(str(ct))
    return table


def validate_routes(routes: Any) -> tuple[bool, str]:
    """PUT /v1/routes 校验: 必须完整 7 类型、值为字符串数组、类型内无重复、源已注册且支持该类型.

    空数组合法(语义=禁用该类型刮削); 任何不合法项直接给出可展示给用户的中文原因.
    """
    if not isinstance(routes, dict):
        return False, "routes 必须是 {内容类型: [源]} 对象"
    slugs = _type_slugs()
    unknown = [t for t in routes if t not in slugs]
    if unknown:
        return False, "未知内容类型: " + ",".join(str(t) for t in unknown)
    missing = [t for t in slugs if t not in routes]
    if missing:
        return False, "缺少内容类型: " + ",".join(missing)
    sup = _supported_types_table()
    known = _all_source_ids()
    for t, v in routes.items():
        if not isinstance(v, list):
            return False, f"{t} 的路由必须是数组"
        seen: set[str] = set()
        for s in v:
            if not isinstance(s, str) or not s.strip():
                return False, f"{t} 的路由含空或非法源名"
            s = s.strip()
            if s in seen:
                return False, f"{t} 的路由含重复源: {s}"
            seen.add(s)
            if s not in known:
                return False, f"源不存在(未注册于爬虫/演员注册表): {s}"
            if t not in sup.get(s, set()):
                return False, f"源 {s} 不支持内容类型 {t}"
    return True, ""


def save_routes(routes: Any) -> tuple[bool, str, dict]:
    """校验 → 整表原子写 routes.json(temp+os.replace) → 失效覆盖缓存. 返回 (ok, 错误原因, 落盘路由)."""
    ok, err = validate_routes(routes)
    if not ok:
        return False, err, {}
    full = {t: [str(s).strip() for s in routes[t]] for t in _type_slugs()}
    payload = {"version": 1, "updated_at": _now_iso(), "routes": full}
    tmp = ROUTES_FILE.with_name(f"routes.json.{os.getpid()}.tmp")
    try:
        tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
        os.replace(tmp, ROUTES_FILE)
    except OSError as exc:
        try:
            tmp.unlink()
        except OSError:
            pass
        return False, f"写入 routes.json 失败: {type(exc).__name__}: {exc}", {}
    with _routes_guard:
        _routes_cache = (-2, None)
    return True, "", full


def routes_catalog() -> dict:
    """内容类型路由(可编辑回读): 每类型已选源(生效顺序) + 全量源池 + 默认路由.

    routes 为生效路由(routes.json 覆盖后), default_routes 为 amane 内置(恢复默认用);
    customized=覆盖文件存在, disabled_types=被清空的类型(该类型刮削禁用).
    源池复用 source_catalog 的 entry 形态, content_types 为「配置路由 ∪ 默认路由」反推并集,
    免得某源被移出路由后连它支持什么类型都看不出来.
    """
    types = _type_slugs()
    routes = effective_routes()
    defaults = _default_routes_table()
    supported = _supported_types_table()
    cat = source_catalog()
    order = {t: i for i, t in enumerate(types)}
    for src in cat["sources"]:
        sup = set(src["content_types"]) | supported.get(src["site"], set())
        src["content_types"] = sorted(sup, key=lambda t: order.get(t, 99))
    customized = _routes_override() is not None
    return {
        "ok": True,
        "types": types,
        "routes": routes,
        "default_routes": defaults,
        "customized": customized,
        "updated_at": _routes_file_updated_at() if customized else None,
        "disabled_types": [t for t in types if not routes.get(t)],
        "sources": cat["sources"],
        "actor_used": sorted(str(s) for s in actor_registry.sites()),
        "generated_at": _now_iso(),
    }


def _entry_from_check(sc: Any) -> dict:
    o = sc.outcome
    return {
        "site": sc.source_id,
        "name": sc.name,
        "kind": str(sc.kind),
        "status": str(o.status),
        "reason": str(o.reason) if o.reason is not None else None,
        "skip_reason": str(o.skip_reason) if o.skip_reason is not None else None,
        "http_status": o.http_status,
        "detail": o.detail,
        "elapsed_ms": sc.elapsed_ms,
    }


async def sources_health(proxy: str | None = None, refresh: bool = False,
                         only: list[str] | None = None, scope: str = "used") -> dict:
    """并发探测源连通性, 结果按源缓存 60s; refresh/only 触发重测并覆盖对应条目.

    scope=used(默认) 只探测 content_routes ∪ 演员用到的源; scope=all 探测全部已注册源(手动全量入口).
    单源重测(only)不受 scope 限制, 任何已注册源都可单独测.
    """
    from amane.config import HotSettings
    from amane.crawlers.connectivity import ConnectivityChecker

    hot = HotSettings()
    http, web = build_http(proxy)
    try:
        checker = ConnectivityChecker(CrawlerFactory(http, site_configs=load_site_configs()), hot)
        # 原生源不在 amane registry, ConnectivityChecker._check_one 会误报 failed, 故排除出探测集
        registered = _all_source_ids() - set(NATIVE_SOURCES)
        universe = sorted(registered) if scope == "all" else sorted(
            s for s in _used_source_ids() if s in registered)
        if only:
            wanted = {str(s).strip() for s in only if str(s).strip()}
            targets = sorted(s for s in wanted if s in registered)
            unknown = sorted(wanted - registered)
        else:
            targets, unknown = universe, []
        now = time.monotonic()
        if only:
            pending = list(targets)                      # 单源重测: 指定源无视缓存直接重测
        elif refresh:
            pending = list(universe)                     # 全量重测(按 scope)
        else:
            pending = [s for s in universe if now - _health_ts.get(s, 0.0) > _HEALTH_TTL_S]

        http_budget = HTTP_TIMEOUT + 5.0
        browser_budget = float(hot.network.browser.timeout) / 1000.0 + 5.0

        def budget_for(site: str) -> float:
            cfg = hot.scraping.site_config.get(site)
            return browser_budget if (cfg is not None and str(cfg.use_browser) == "always") else http_budget

        sem = asyncio.Semaphore(_PROBE_CONCURRENCY)

        async def probe(sid: str) -> None:
            async with sem:
                t0 = time.monotonic()
                try:
                    sc = await asyncio.wait_for(checker._check_one(sid), budget_for(sid))
                    item = _entry_from_check(sc)
                except asyncio.TimeoutError:
                    item = {"site": sid, "name": sid, "kind": "", "status": "failed",
                            "reason": str(FailureReason.TIMEOUT), "skip_reason": None,
                            "http_status": None, "detail": "outer probe timeout",
                            "elapsed_ms": round((time.monotonic() - t0) * 1000)}
                except Exception as exc:  # noqa: BLE001
                    item = {"site": sid, "name": sid, "kind": "", "status": "failed",
                            "reason": "unexpected", "skip_reason": None,
                            "http_status": None, "detail": type(exc).__name__,
                            "elapsed_ms": round((time.monotonic() - t0) * 1000)}
                with _health_guard:
                    _health_items[sid] = item
                    _health_ts[sid] = time.monotonic()

        await asyncio.gather(*(probe(s) for s in pending))

        with _health_guard:
            # 一律按当前 scope 清单返回(重测源已覆盖缓存), 前端整表重渲染即可
            items = [dict(_health_items[s]) for s in universe if s in _health_items]
            missing = [s for s in universe if s not in _health_items]
        counts = {k: sum(1 for i in items if i.get("status") == k) for k in ("ok", "failed", "skipped")}
        return {
            "ok": True,
            "scope": scope,
            "totals": {"total": len(universe), **counts, "missing": len(missing)},
            "rechecked": sorted(pending),
            "unknown_sources": unknown,
            "ttl_s": _HEALTH_TTL_S,
            "checked_at": _now_iso(),
            "items": items,
        }
    finally:
        await web.close()


# ---------------------------------------------------------------------------
# 新番雷达（P1-2）：扫站点「最新列表」页收番号，主程序过滤入库/入池后按需刮削。
# javbus 年龄门必须带 dv=1 + age=verified cookie（amane JavBusCrawler 同款），
# 裸 curl_cffi impersonate 会被 302 到 driver-verify 挑战页（本机实测）。
# ---------------------------------------------------------------------------
DISCOVER_SOURCES = ("javbus",)
_JAVBUS_COOKIES = {"age": "verified", "existmag": "all", "dv": "1"}
_JAVBUS_HEADERS = {"Accept-Language": "zh-CN,zh;q=0.9"}
_JAVBUS_ITEM_RE = re.compile(r'<a class="movie-box"[^>]*href="[^"]*?/([A-Za-z0-9\-]+)"')
_JAVBUS_DATE_RE = re.compile(r"<date>([\d\-]+)</date>")


async def discover_latest(source: str = "javbus", limit: int = 60, proxy: str | None = None) -> dict:
    """返回 {"ok", "source", "pages", "ms", "items":[{"code","date"}]}；code 未归一，主程序过 NormCode。"""
    src = (source or "javbus").strip().lower()
    if src not in DISCOVER_SOURCES:
        return {"ok": False, "error": f"unknown discover source: {src}", "source": src, "items": []}
    t0 = time.monotonic()
    limit = max(1, min(int(limit or 60), 300))
    http, web = build_http(proxy)
    try:
        items: list[dict] = []
        seen: set[str] = set()
        page = 1
        while len(items) < limit and page <= 5:
            url = "https://www.javbus.com/" if page == 1 else f"https://www.javbus.com/page/{page}"
            try:
                html = await http.get_html(url, cookies=_JAVBUS_COOKIES, headers=_JAVBUS_HEADERS)
            except Exception as exc:  # noqa: BLE001
                if page == 1:
                    return {"ok": False, "error": f"{type(exc).__name__}: {str(exc)[:200]}",
                            "source": src, "items": [], "ms": round((time.monotonic() - t0) * 1000)}
                break  # 首页已拿到数据，后续页失败按已收部分返回
            for block in re.split(r'(?=<a class="movie-box")', html)[1:]:
                m = _JAVBUS_ITEM_RE.match(block)
                if not m:
                    continue
                code = m.group(1).strip().upper()
                if not code or code in seen:
                    continue
                seen.add(code)
                d = _JAVBUS_DATE_RE.search(block)
                items.append({"code": code, "date": d.group(1) if d else ""})
                if len(items) >= limit:
                    break
            page += 1
        return {"ok": True, "source": src, "pages": page - 1, "items": items,
                "ms": round((time.monotonic() - t0) * 1000)}
    finally:
        await web.close()


# ---------------------------------------------------------------------------
# 演员作品补全（P1-3）：javdb 演员页作品列表免登录可见（本机实测 40 条/页 0.6s），
# 搜索复用 amane JavDBActorCrawler._search（精确匹配，不回退首条，避免子串误伤），
# 翻页 ?page=N，番号从 video-title/strong 直取；归一留给主程序 NormCode。
# ---------------------------------------------------------------------------
async def discover_actor_works(name: str, proxy: str | None = None, site: str = "javdb",
                               max_pages: int = 20, limit: int = 800) -> dict:
    nm = (name or "").strip()
    if not nm:
        return {"ok": False, "error": "missing name", "items": []}
    src = (site or "javdb").strip().lower()
    if src != "javdb":
        return {"ok": False, "error": f"unsupported actor-works source: {src}", "items": []}
    t0 = time.monotonic()
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http, site_configs=load_site_configs())
        crawler = await factory.get_actor("javdb")
        if crawler is None:
            return {"ok": False, "error": "javdb actor crawler unavailable", "items": []}
        try:
            url = await crawler._search(nm)  # noqa: SLF001 —— 精确匹配逻辑在私有方法里，对上游零修改只能这样调
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"search failed: {type(exc).__name__}: {str(exc)[:160]}", "items": []}
        if not url:
            return {"ok": False, "error": "actor not found", "actor": nm, "items": []}
        items: list[dict] = []
        seen: set[str] = set()
        page = 1
        max_pages = max(1, min(int(max_pages or 20), 50))
        limit = max(1, min(int(limit or 800), 3000))
        while page <= max_pages and len(items) < limit:
            purl = url if page == 1 else f"{url}?page={page}"
            try:
                text = await http.get_html(purl, cookies=crawler.cookies)
            except Exception as exc:  # noqa: BLE001
                if page == 1:
                    return {"ok": False, "error": f"fetch failed: {type(exc).__name__}: {str(exc)[:160]}",
                            "actor": nm, "items": [], "ms": round((time.monotonic() - t0) * 1000)}
                break  # 已有部分数据，后续页失败按已收返回
            codes = Selector(text=text).xpath('//div[contains(@class,"video-title")]/strong/text()').getall()
            new = 0
            for c in codes:
                c = (c or "").strip().upper()
                if not c or c in seen:
                    continue
                seen.add(c)
                items.append({"code": c})
                new += 1
                if len(items) >= limit:
                    break
            if new == 0:
                break  # 空页或整页全重复，翻页到头
            page += 1
        return {"ok": True, "site": src, "actor": nm, "actor_url": url, "pages": page - 1,
                "items": items, "ms": round((time.monotonic() - t0) * 1000)}
    finally:
        await web.close()


# ---------------------------------------------------------------------------
# 厂牌作品扫描（P1-5 订阅追新）：javdb maker 搜索（f=maker）精确命中厂牌页，
# 翻页从 video-title/strong 直取番号，结构与演员页完全一致（本机实测 40 条/页）。
# 同名 maker 取「含 N 部影片」计数最大者（javdb 存在 0 部的重名壳条目）。
# ---------------------------------------------------------------------------
_JAVDB_MAKER_COUNT_RE = re.compile(r"含\s*(\d+)\s*部影片")


async def discover_label_works(name: str, proxy: str | None = None,
                               max_pages: int = 20, limit: int = 800) -> dict:
    nm = (name or "").strip()
    if not nm:
        return {"ok": False, "error": "missing name", "items": []}
    t0 = time.monotonic()
    http, web = build_http(proxy)
    try:
        factory = CrawlerFactory(http, site_configs=load_site_configs())
        crawler = await factory.get_actor("javdb")
        if crawler is None:
            return {"ok": False, "error": "javdb crawler unavailable", "items": []}
        search_url = f"https://javdb.com/search?q={quote(nm)}&f=maker&locale=zh"
        try:
            text = await http.get_html(search_url, cookies=crawler.cookies)
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"search failed: {type(exc).__name__}: {str(exc)[:160]}", "items": []}
        sel = Selector(text=text)
        best_url, best_count = None, -1
        for box in sel.xpath('//div[@id="makers"]//a[contains(@class,"box")]'):
            href = (box.xpath("./@href").get() or "").split("?")[0]
            strong = (box.xpath("./strong/text()").get() or "").strip()
            if not href.startswith("/makers/") or strong.casefold() != nm.casefold():
                continue
            title = box.xpath("./@title").get() or ""
            m = _JAVDB_MAKER_COUNT_RE.search(title)
            count = int(m.group(1)) if m else 0
            if count > best_count:
                best_url, best_count = "https://javdb.com" + href, count
        if not best_url:
            return {"ok": False, "error": "label not found", "label": nm, "items": []}
        items: list[dict] = []
        seen: set[str] = set()
        page = 1
        max_pages = max(1, min(int(max_pages or 20), 50))
        limit = max(1, min(int(limit or 800), 3000))
        while page <= max_pages and len(items) < limit:
            purl = best_url if page == 1 else f"{best_url}?page={page}"
            try:
                text = await http.get_html(purl, cookies=crawler.cookies)
            except Exception as exc:  # noqa: BLE001
                if page == 1:
                    return {"ok": False, "error": f"fetch failed: {type(exc).__name__}: {str(exc)[:160]}",
                            "label": nm, "items": [], "ms": round((time.monotonic() - t0) * 1000)}
                break  # 已有部分数据，后续页失败按已收返回
            codes = Selector(text=text).xpath('//div[contains(@class,"video-title")]/strong/text()').getall()
            new = 0
            for c in codes:
                c = (c or "").strip().upper()
                if not c or c in seen:
                    continue
                seen.add(c)
                items.append({"code": c})
                new += 1
                if len(items) >= limit:
                    break
            if new == 0:
                break  # 空页或整页全重复，翻页到头
            page += 1
        return {"ok": True, "label": nm, "label_url": best_url, "work_count": best_count,
                "pages": page - 1, "items": items, "ms": round((time.monotonic() - t0) * 1000)}
    finally:
        await web.close()
