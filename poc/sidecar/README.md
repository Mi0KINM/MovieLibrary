# amane scrape-only sidecar POC 结论

分支 `poc/scrape-sidecar`，目录 `poc/sidecar/`。目标：验证「把 amane 刮削裁成独立 sidecar、Windows 本机真实网络跑通」是否成立。**结论：成立。**

## 环境

- Python 3.15.0（amane v0.29.0 要求 >=3.14；默认 python 3.13 不可用，用 `py -3.15` 建 venv）
- 独立 venv：`poc/sidecar/.venv`
- 上游 clone：`poc/sidecar/amane`（tag v0.29.0，与当前安装版一致；上游最新 v0.33.0，未选以保行为基线）
- 已安装第三方依赖（15 个，无 fastapi/uvicorn/pydantic-ai/onnxruntime/tokenizers/alembic）：
  aiofiles aiolimiter curl-cffi parsel pillow pydantic pydantic-settings structlog
  packaging "sqlalchemy[asyncio]" feedparser "httpx2[socks]" tomli_w sqlmodel greenlet

## 裁剪方式（零修改 amane 源码）

保留并直接使用：`crawlers/`（33 影片源 + 6 演员源）、`aggregate/`、`net/`、`parsing/`、`utils/`、
`config/manager` 的 `_DEFAULT_CONTENT_ROUTES`、`plugins/models`（仅 descriptor 类型）。
绕开：`db/`、`api/`（FastAPI）、`handlers/`、`llm/`、`agent/`、`scheduler/`、`semantic/`、`sr/`、`web/`。

POC 入口自组管线（`poc_core.py`）：`WebClient(proxy?, RateLimiters)` → `HttpClient` →
`CrawlerFactory.get(site)` → `aggregate(SearchQuery(number=code), crawlers, compile_priority(route, {}))`。
唯一踩坑：`AggregatedMetadata` 是 dataclass 不是 pydantic（已适配）。

## 运行方式

```bash
cd poc/sidecar
.venv/Scripts/python.exe scrape_cli.py --code ABP-340 --verify-images --out out.json
.venv/Scripts/python.exe scrape_cli.py --actor 冬月かえで --sites gfriends javdb avbase
.venv/Scripts/python.exe server.py            # 127.0.0.1:18999
curl --noproxy '*' "http://127.0.0.1:18999/v1/metadata?code=MISM-459"
```

## 实测结果（本机网络，无代理，2026-12-09）

| 番号 | 总耗时 | dmm | javdb | javbus | official | 其他 |
|---|---|---|---|---|---|---|
| ABP-340 | 2.6s | ok 2627ms | ok 1574ms | ok 921ms | empty | — |
| MISM-459 | 4.5s | ok 3509ms | ok 4505ms | ok 966ms | ok 1048ms | — |
| 259LUXU-1826 | 1.7s | empty | ok 1690ms | ok 945ms | empty | — |
| FC2-PPV-4777627 | 8.9s | — | empty | empty | — | avsox error(JSON), fc2ppvdb error(SSL 断连), fc2club/freejavbt empty |
| HTTP 端点 MISM-459 | 4.1s | ok 1344 | ok 1458 | ok 4071 | ok 3871 | — |

字段完整度（ABP-340 例）：标题/演员(含性别)/厂牌/发行商/发行日/时长/标签/系列/导演/封面+海报 URL 全有。
未观测到反爬拦截（无 403/429/验证码），聚合并发下 2-4s/部。

图片 URL 实下载：DMM 封面+大图 ok（jpeg, 11.7KB/137KB）；javdb CDN jdbstatic ok（80KB/6KB）；
gfriends raw.githubusercontent ok（74KB jpeg）；**javbus 图直连 403（防盗链）**。

演员「冬月かえで」：gfriends 1255ms ok（头像 URL）、javdb 1370ms ok、avbase 2197ms ok（含生日）。

## 已知边界 / 正式集成要补的事

1. **javbus 图片下载需带 Referer/站点头**：元数据抓取不受影响；amane 完整版由 `media/materialize_images`
   处理，sidecar 需保留 media 的 header 逻辑或自写。
2. FC2 番号未能验证正身（演示库该号已脱敏）；fc2ppvdb 出现 SSL 断连、avsox search 返回非 JSON，
   FC2 路由可用性待用真实号复测。
3. `source_url`/`extrafanart` 在 CENSORED 路由实测为空，剧照能力需走 media pipeline 确认。
4. server.py 为 stdlib 单文件、每请求独立事件循环（无跨 loop 共享会话），POC 够用；
   正式版应常驻 loop + 并发队列 + 站点限流配置（RateLimiters.from_config）。
5. 依赖里 sqlmodel/greenlet/feedparser 是被 crawlers/r18dev 与 utils/model 间接拖入的，
   正式裁剪可考虑剔除 r18dev 源进一步减重。

## 回退

```bash
git checkout main && git branch -D poc/scrape-sidecar
Remove-Item -Recurse -Force poc
```

main 未动；`Amane/`、`amane-src/`、`publish-v2/` 均未触碰。
