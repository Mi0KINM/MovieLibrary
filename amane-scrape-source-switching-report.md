# amane 刮削源切换与多网站换源机制调研

> 调研日期：2026-12-09
> amane 基线：v0.33.0（commit `22a8a7f2d6539ec11dfe3f159158643843e02463`，2026-12-05）；对比版本 v0.29.0（commit `f87cf590a1ea1686b03c4dbe6a3e4888395617ad`，2026-11-23）
> MovieLibrary 基线：远端 `origin/main` commit `da68f5636f0968c1d6cb9f29f14508a1b536d1de`（2026-12-09）；本地工作副本 `c18046f`（2026-12-08，不含 v3 sidecar）
> 性质：只读调研。未修改 amane、未修改 MovieLibrary、未生成补丁。

---

## 0. 结论摘要

1. **amane 的影片刮削不是“一个站失败后串行换下一个站”的瀑布流。** 它先按内容类型取有序路由 `content_routes`，再为每个字段编译站点链，然后把链上所有站点节点**并发**请求一遍；字段取值是在全部结果返回后，沿字段链取第一个非空值。所谓“换源”发生在**取值阶段**，不是请求阶段。

2. **`content_routes` 是资格真值，`field_priority` / `field_blacklist` 只在该路由内做字段级重排/剔除。** 不在路由内的站点不会被请求，也不会因为字段优先级而额外发请求（`config/manager.py:386-417`、`aggregate/engine.py:89-124`）。

3. **amane 没有请求级 `sites` 参数。** 任务 payload `ScrapePayload` 只有 `number` / `content_type` / `media_file_id` / `use_cache`，没有站点白名单（`handlers/models.py:103-108`、`api/models/tasks.py:160-169`）。要“只用某几个源”，只能改全局 `content_routes`，影响所有任务。

4. **失败换源是“字段链回退”，不是自动重试下一个站。** 某站失败（`invoke_source` 返回 `None`）只会让该站不参与取值；同一字段链后面的站如果成功，值会顶上来。请求本身有 HTTP 级重试（默认 3 次尝试），但没有引擎级“换站重试”。没有站点级超时，慢站会拖住整个 `asyncio.gather`。

5. **“换源重刮”有三条原生路径：**
   - 改全局 `content_routes` / `field_priority` / `field_blacklist` 后重刮；`use_cache` 含 `metadata` 时复用 per-site `raw` 快照，只有缺失/失败站点会重新请求，因此“改优先级”通常可以零网络重新聚合。
   - `use_cache: []` 强制全站重爬。
   - `POST /metadata/{id}/merge` 按 `{字段: 来源}` 覆盖单字段值（但 `WriteMode.MANUAL` 会**自动锁定**写入字段）；`POST /metadata/merge-entries` 可把别的条目的 `raw` 快照并入目标，再配 `rescrape` 重新聚合。

6. **v0.29.0 → v0.33.0 在“切换/换源”主链路上没有结构性变化。** `content_routes`、`field_priority`、`field_blacklist`、`compile_priority`、`ScrapePayload` 均未改。相关变化只有：v0.30 分类剔除规则提前到聚合期并自动回退（#856）、v0.31 评分归一为十分制（#892）、v0.33 ThePornDB 重写与更多内容类型（#919）。但 v0.33 的 `aggregate/engine.py` 在模块级 import 了 `db.facet_rules` / `db.models`，这对“绕开 db 的 sidecar”是升级风险。

7. **MovieLibrary v3 sidecar 已经实现了请求级 `sites`。** `sidecar/server.py:92-93`（GET）和 `:118-119`（POST）解析 `sites`；`sidecar/scrape_core.py:136` 用 `route = sites or route_for_code(code)`，`:145` 用 `compile_priority(route, {})` 直接调用 amane 核心聚合。也就是说，“只用某几个源”在 sidecar 层已经可用，**缺口在 MovieLibrary 没传 `sites`**（`Api.Sidecar.cs:142` 只传 `code`），以及 sidecar 没有字段级优先级、没有缓存/换源重试、内容类型推断只区分 FC2 与 CENSORED。

8. **推荐落地路线（不改 amane）：** 保持 sidecar 现有的 `sites` 契约，补齐“内容类型推断、`sites` 校验、`field_priority` / `field_blacklist` 透传、每站超时、`per_site` 稳定排序、source catalog、无状态 raw 重聚合/字段覆盖”；MovieLibrary 增加“源选择 + 每字段来源展示 + 失败站点重试”。这是增量改造，MVP 约 1-1.5 周，完整字段级换源约 3-5.5 周。

---

## 1. 调研范围、版本与方法

### 1.1 代码位置

| 对象 | 路径 | 版本 |
|---|---|---|
| amane 源码 | `/data/shared/amane-scraper-analysis/amane` | v0.33.0 工作树，含 v0.29.0 tag |
| MovieLibrary 源码 | `/data/shared/amane-scraper-analysis/MovieLibrary` | 工作树 `c18046f`；只读审阅 `origin/main` `da68f56` |
| 既有可行性报告 | `amane-scraper-feasibility-report.md`、`amane-actor-scrape-feasibility-report.md` | 2026-12-08 |
| 本次临时验证脚本 | `/tmp/verify_agg.py`、`/tmp/verify_agg2.py`、`/tmp/verify_lang.py`、`/tmp/verify_reagg.py` | 2026-12-09 |

MovieLibrary 本地工作副本停留在 `c18046f`，该提交**没有** `sidecar/` 目录；远端 `origin/main` 的 `da68f56` 才包含 `sidecar/server.py`、`sidecar/scrape_core.py`、`MovieLibrary/Api.Sidecar.cs`。本报告对 MovieLibrary v3 的分析以 `origin/main` 的只读 `git show` 为准，未切换工作树、未修改文件。

### 1.2 方法

- 静态阅读：配置、建图、执行、聚合、失败观测、缓存、合并、演员刮削、REST API、DB 写入、Web UI。
- 版本对比：`git diff v0.29.0 v0.33.0` 以及 `git show v0.29.0:...`。
- 动态验证：用桩爬虫直接调用 `amane.aggregate.engine.aggregate` / `compile_priority`，验证字段链顺序、失败隔离、两段式中断、黑名单、缺失爬虫、多语言节点、raw-only 重聚合。
- 限制：沙箱对真实站点网络受限，未做真实外网抓取；结论以代码级与本地桩验证为准。v3 sidecar 的真实网络表现引用仓库内 POC README 的实测记录，并单独标注。

### 1.3 限制

- 未运行 amane 全量 pytest（依赖 `numpy` 等，沙箱安装受限）。
- 未在 Windows 实机验证 sidecar 打包、Python 3.15、curl_cffi。
- 未验证真实 JavDB 登录/无码、DMM 地域限制、Cloudflare 浏览器路径。
- MovieLibrary 远端 `da68f56` 通过 `git fetch --depth=1` 获取，`git show` 只读审阅；未执行其 C# 测试。

---

## 2. amane 刮削源选择机制

### 2.1 配置层：`content_routes` 是资格真值

`ScrapingConfig.content_routes` 的类型是 `dict[ContentType, list[str]]`，键为内容类型，值为**有序站点链**。其 docstring 明确写着：

> “该类型实际请求的站点 ⊆ 此表; field_priority 只在表内重排.”
> —— `src/amane/config/manager.py:386-395`

默认表在 `config/manager.py:73-124`：

| 内容类型 | 默认有序路由 |
|---|---|
| CENSORED | DMM → JAVDB → JAVBUS → OFFICIAL |
| UNCENSORED | JAVDB → JAVBUS → AVSOX → FREEJAVBT → ONEPONDO → CARIBBEANCOM → TENMUSUME → PACOPACOMAMA → MURAMURA → H4610 → C0930 → H0930 → HEYZO |
| FC2 | JAVDB → FC2PPVDB → FC2 → FREEJAVBT → AIRAV |
| CHINESE | IQQTV → JAVDB → AIRAV → FREEJAVBT |
| AMATEUR | MGSTAGE → DMM → JAVDB → JAVBUS |
| WESTERN | THEPORNDB → JAVDB → FREEJAVBT |
| HENTAI | GETCHU → DMM → JAVDB |

校验器要求 `content_routes` 的站名必须在 `FILM_METADATA_SITES` 内（允许外部插件 ID），空表合法但该类型刮削直接失败（`config/manager.py:430-463`；`docs/dev/config.md:79-87`）。旧配置的 `default_priority` 会被折叠进 `content_routes` 顺序（`config/manager.py:500-522`）。

**关键含义：** 路由是“能不能请求”的边界，不是“优先请求谁”的建议。站点一旦不在该类型的路由里，字段优先级、黑名单都不会让它产生请求。

### 2.2 字段级：`field_priority` 与 `field_blacklist`

`ScrapingConfig` 还有两个稀疏映射（`config/manager.py:397-417`）：

- `field_priority: dict[MetadataField, list[str]]`
  - docstring：“只写需要提前尝试的站点. 与该类型 content_routes 求交后前置; 不在路由中的站无效.”
- `field_blacklist: dict[MetadataField, list[str]]`
  - docstring：“该字段取值时跳过这些站点. 编译时从该字段链上剔除; 不在路由中的站无效.”

两者都是“稀疏例外”：没有写的字段直接使用路由顺序；同一个站同时出现在 `field_priority` 和 `field_blacklist` 时，**黑名单优先**（`compile_priority` docstring，`aggregate/engine.py:93-97`）。

Web UI 也暴露了这两项：`web/src/i18n/locales/zh-CN/settings.json:75-76`“字段优先级”、`:176`“字段排除”、`:440`“类型路由”；字段优先级描述明确说“类型路由中的其他站点仍会请求”。

### 2.3 `compile_priority` 的精确语义

`src/amane/aggregate/engine.py:89-124`：

```python
def compile_priority(
    route: Sequence[SourceName],
    prefer: Mapping[MetadataField, Sequence[SourceName]],
    exclude: Mapping[MetadataField, Sequence[SourceName]] | None = None,
) -> defaultdict[MetadataField, list[str]]:
    """content_routes[type] 是资格真值: 链上只会出现 route 内的站.

    prefer 与 route 求交后前置, 其余 route 站点保序接上. exclude 从该字段链上剔除;
    同一站同时出现在 prefer 与 exclude 时以 exclude 为准. 未覆盖字段直接使用 route.
    """
```

实现要点（`engine.py:99-124`）：

1. `banned` 先把每个字段的 `exclude` 转成冻结集合。
2. `chain_for(preferred, skip)`：
   - 先遍历 `preferred`，只保留 `site in route_set`、未出现过、未被 skip 的站；
   - 再按 `route_list` 原顺序追加剩余站；
   - 因此结果是“preferred 中合法的站前置 + 路由剩余站保序”，不会出现路由外的站。
3. 返回值是 `defaultdict(lambda: list(route_list))`：所有未显式覆盖的字段自动得到整条路由。

**实测（桩爬虫，`/tmp/verify_agg.py`）：**

```text
compile_priority(["a","b","c"], {TITLE:["c"]}, {TITLE:["b"]})
→ title 链: c -> a
→ 其他字段链: a -> b -> c
```

即 `c` 被提前到 `title` 链首，`b` 被从 `title` 链剔除；`a` 仍然是路由中的站，所以 `title` 链是 `c -> a`。其他字段完全不受影响。

**黑名单只影响取值，不影响请求：** 一个站即使被某字段拉黑，只要它还出现在其他字段链上，仍然会被请求。实测中 `title` 拉黑 `c` 后，`c` 仍被请求（用于 plot/图片等），`title` 回退到 `a`：

```text
blacklist title Title A src a
```

如果某个站被**所有字段**拉黑，`build_graph` 不会为它产生节点，自然也不会请求（`engine.py:423-431` 注释：“被全部字段排除的站点不产生节点”）。

### 2.4 建图：`site + lang` 唯一确定一个节点

`build_graph`（`engine.py:423-463`）把“每个字段的站点链”编译成 `FetchGraph`：

- `FetchNode(site, lang)`，`cache_key` 为 `site` 或 `site:lang`（`engine.py:401-410`）。
- 节点集合由所有字段链的并集推导；同一个 `cache_key` 只建一个节点，因此一个站不会因为出现在多个字段链上而被请求多次。
- 多语言展开：如果站点在**任一字段**上需要语言（`field_language[field]` 且该站支持 `MULTI_LANGUAGE`），该站统一用带语言节点，一次请求同时满足两类字段（`engine.py:432-445`）。
- `field_chains[field]` 按该字段的编译后站点顺序匹配节点；`_find_best_node` 在 `field_lang` 为空时优先无语言节点，再回退到任意语言节点（`engine.py:447-476`）。

实测多语言节点（`/tmp/verify_lang.py`）：

```text
nodes ['s:zh_cn', 's:jp']
graph: title: s:zh_cn ... plot: s:jp ...
calls ['zh_cn', 'jp']
title T-zh_cn src s:zh_cn
plot P-jp src s:jp
```

即同一个站按字段语言展开成两个节点，两个都会请求；`field_sources` 记录的是 `site:lang`，不是裸站名。

### 2.5 执行：全部并发，不是串行瀑布

`aggregate`（`engine.py:131-179`）的流程：

1. `build_graph(field_priority, field_language, multi_lang_sites=...)`。
2. `execute_graph(...)`。
3. 返回 `AggregateResult(metadata, field_sources, failed_sites, sites_queried, raw, log)`。

`execute_graph`（`engine.py:200-249`）的核心：

```python
available = [node for node in graph.nodes if node.site in crawlers]
first = [node for node in available if node.site not in deferred]
second = [node for node in available if node.site in deferred]
await _fetch_phase(state, first, ...)
...
await _fetch_phase(state, second, ...)
```

`_fetch_phase`（`engine.py:252-268`）：

```python
results = await asyncio.gather(*(_fetch_one(node, query, crawlers, snapshots, partial_result) for node in nodes))
for node, data in results:
    state.fetched[node.cache_key] = data
    state.sites_queried.append(node.cache_key)
    if data is None:
        state.failed.append(node.cache_key)
```

**结论：**

- 同一段（第一段或第二段）内的所有节点**并发**请求，`asyncio.gather` 等全部完成。
- 节点不会因为某个标量字段已经满足而跳过；即使 `title` 已由 DMM 命中，JavDB/JavBus 仍会被请求，用于 plot、图片、评分、external_id 等字段。
- `sites_queried` 按节点登记顺序（建图顺序）写入，不是完成顺序；`failed` 也是按该顺序追加。
- “换源”不是运行时把请求发给下一个站，而是所有有资格的站都问一遍，最后按字段链挑值。

这解释了为什么 `docs/dev/task-system.md:51-61` 说“节点不因标量已满足而跳过”“标量沿链取第一个非空值”。

### 2.6 两段式：`SourceTrait.NEEDS_PARTIAL`

某些来源需要“前序聚合结果”才能工作，典型是 Official：它需要先知道 `studio`，才能把厂牌别名解析成官网域名（`crawlers/sites/official.py:450-472`；`OfficialCrawler.profile()` 声明 `NEEDS_PARTIAL`，`official.py:312-320`）。

`SourceTrait` 定义在 `plugins/models.py:56-70`：

```python
class SourceTrait(StrEnum):
    NEEDS_PARTIAL = "needs_partial"
    MULTI_LANGUAGE = "multi_language"
    USES_FILE_HASH = "uses_file_hash"
```

`ScrapeHandler` 把声明了 `NEEDS_PARTIAL` 的来源集合作为 `deferred_sites` 传给 `aggregate`（`handlers/scrape.py:124-134`）。执行时：

1. 第一段并发请求所有非 deferred 节点。
2. 第一段结束后，`_resolve_scalars` 先解析标量（此时 Official 还没跑）。
3. 如果第二段存在：
   - 深拷贝当前部分结果 `partial`；
   - 只按第一段节点装配一次图片地址（第二段贡献未知，不能提前排链）；
   - 把 `partial` 作为 `partial_result` 注入第二段每个 `FetchNode` 的查询（`engine.py:238-247`、`_fetch_one` 的 `q.partial_result = partial_result`，`engine.py:622-664`）；
   - 第二段并发请求。
4. 第二段结束后重新 `_resolve_scalars`。

**关键细节：链上仍有未执行节点时，该字段会被中断，不会先取后面已返回站的值。** `_resolve_scalars`（`engine.py:356-384`）：

```python
for node in graph.field_chains[field]:
    cache_key = node.cache_key
    if cache_key not in state.fetched:
        break          # 链上还有未处理节点，中断该字段
    data = state.fetched[cache_key]
    if data is None:
        continue       # 失败/空结果，继续下一个站
    ...
```

实测（`/tmp/verify_agg.py`）：

```text
plot 链: c -> b，c 是 deferred（第二段），b 有 Plot B
第一段结束后 c 未执行 → plot 中断，不取 b
第二段 c 返回 Plot C2 → 最终 plot = Plot C2，来源 c
```

这就是“为什么不能在第一段就把 plot 定成 B”的原因：链上 c 还没执行，提前取值会破坏优先级语义。

### 2.7 失败处理：`invoke_source` 与 `failed_sites`

每个节点的 `fetch` 都经 `invoke_source` 包裹（`observability/source.py:10-35`）：

- `SourceError` → 记 `FAILED`，带 `reason` / `http_status` / `detail`，返回 `None`，**不冒泡到任务**。
- 其他 `Exception` → 记 `FAILED`，`reason=UNEXPECTED`，返回 `None`。
- `None`（无可用元数据）→ 记 `FAILED`，`reason=NO_USABLE_METADATA`，返回 `None`。
- 成功 → 记 `OK`。

`_fetch_phase` 把 `data is None` 的节点追加进 `state.failed`（`engine.py:266-268`）。`failed_sites` 因此只包含：

- 在 `crawlers` 映射中（可用）且被实际请求；
- 请求返回 `None` 或抛异常的节点。

**不包含：**

- 禁用插件 / 未安装第三方 / 构造失败 / 不在 `crawlers` 映射中的站点。`execute_graph` 在建图后先把这些节点标成 `state.fetched[node.cache_key] = None`，但不写入 `failed` / `sites_queried`，也不调用 `invoke_source`（`engine.py:213-219`）。
- 被字段黑名单剔除、且没有其他字段需要它的站点（不产生节点）。
- 因为内容类型路由为空而根本没有进入图的站点。

实测（`/tmp/verify_agg2.py`）：

```text
missing crawler: failed [] queried ['a'] raw ['a']
```

路由是 `[a,b]`，但 `crawlers` 只有 `a`；结果是 `failed=[]`、`queried=['a']`、`raw=['a']`。也就是说，**“站点没装/禁用”不会出现在失败列表里**。这一点对 UI 很重要：用户看到的 `failed_sites` 不是“所有没出结果的站”。

`SiteOutcomeRecord` 的结构（`observability/models.py:60-84`）：

```python
class SiteOutcomeKind(StrEnum):
    OK = "ok"
    FAILED = "failed"
    CACHE_HIT = "cache_hit"

class SiteOutcomeRecord(BaseModel):
    site: str
    outcome: SiteOutcomeKind
    reason: FailureReason | None
    http_status: int | None
    detail: str | None
    detail_truncated: bool = False
```

`Recorder.record_site_outcome` 同一站点多次上报时“outcome 取更差”，并保留首次写入的 `reason` / `http_status` / `detail`（`observability/recorder.py:244-292`）。`note_cache_hit` 记 `CACHE_HIT`（`:290-292`）。结果里的 `detail` 截断到 200 字符（`models.py:95`），完整文本只在任务记录文件里。

失败原因并不只是“HTTP 错误”。`FailureReason`（`net/errors.py:28-57`）包括：

- `http_error`、`not_found`、`rate_limited`、`server_error`、`timeout`、`network`
- `cloudflare_challenge`、`cloudflare_blocked`、`ip_banned`、`geo_restricted`、`age_verification`、`login_required`
- `empty_response`、`no_usable_metadata`、`parse_error`、`crawler_unavailable`、`unexpected`

HTTP 状态映射：404→`not_found`，429→`rate_limited`，5xx→`server_error`，其他→`http_error`（`net/errors.py:124-131`）。请求失败分类见 `classify_request_error`（`net/errors.py:173-191`）。

### 2.8 重试与超时

**HTTP 级重试：**

- `WebClient` 默认 `timeout=30.0`、`max_retries=2`（v0.29：`net/http.py:225-226`；v0.33 同为 `timeout` 30 / `max_retries` 2，`net/http.py:217-250`）。
- 总尝试次数 = `1 + max_retries`，默认 3 次（`net/http.py:369-370`）。
- 可重试条件：可重试状态码、`CurlError`、`TimeoutError`（`net/http.py:411-418`）。
- 退避：`retries * 3 + 2 ± 1` 秒（`net/http.py:441-452`）。

**引擎/任务级：没有 per-site 超时。** `aggregate` / `execute_graph` / `_fetch_phase` 没有 `asyncio.wait_for` 或站点级 deadline；只有每个 HTTP 请求自己的 timeout。一个站如果每次请求都慢到 30 秒并重试 3 次，最坏可以拖住整个 `gather` 约 90 秒以上。慢站会延迟整个任务，而不是被跳过。

**浏览器路径：** 浏览器后端有自己的 30 秒级超时；具体见 `net/http.py` 与浏览器实现。对于 sidecar（无浏览器池）不适用。

**sidecar 当前更宽松：** `build_http` 用 `WebClient(proxy=proxy, limiters=RateLimiters(default_rate=5.0))`，没有传 timeout / max_retries，因此走默认 30s / 2 次重试（`sidecar/scrape_core.py:85-87`）。MovieLibrary 对 sidecar 的 HTTP 超时是 200 秒（`Api.Sidecar.cs:15-19`）。多站并发下，一个慢站就可能让整次请求接近客户端上限。

### 2.9 字段合并与 `field_sources`

#### 2.9.1 标量字段：链上第一个非空

`_resolve_scalars`（`engine.py:356-384`）对 `SCALAR_FIELDS`（`engine.py:35-46`：title、actors、tags、release、runtime、directors、series、studio、publisher、plot）逐个字段遍历：

- 如果该字段已经在 `field_sources` 中，跳过（第二段不会覆盖第一段已定值）。
- 如果 `cache_key not in state.fetched`，`break`：链上有未执行节点，中断该字段。
- 如果 `data is None`，`continue`：该站失败/无结果，继续下一个站。
- 非分类字段：`getattr(data, field, None)` 为真值才写入并 `break`。
- 分类字段（directors/tags/series/studio/publisher）：先 `resolve_field_value(field, data, rules)` 按治理规则收敛；`resolved.empty` 时继续下一个站；否则写入并 `break`。

`_fill_scalar` / `_fill_resolved` 写入值的同时写 `result.field_sources[field] = source_key`（`engine.py:525-555`）。因此：

- **`field_sources` 只记录标量字段**，不记录 URL / score / extrafanart / external_id / source_url。
- 来源键可能是 `site`，也可能是 `site:lang`。
- 空值不写来源；`field_sources` 为空不代表字段一定为空（可能是没有来源返回非空值）。

#### 2.9.2 URL 字段：所有站拼接去重

`_assemble_url_fields`（`engine.py:557-581`）对 `poster_urls` / `thumb_urls` / `trailer_urls`：

- 按该字段的站点链顺序遍历；
- 跳过空值和未返回的站；
- 把每个站的 URL（字符串或列表）追加进列表；
- 最后 `list(dict.fromkeys(urls))` 保序去重。

因此 URL 字段不是“第一个非空”，而是“所有站按链顺序拼接”。例如 A 站有 thumb1，C 站有 thumb2，最终 `['thumb1','thumb2']`。实测：

```text
thumbs ['http://a/t.jpg', 'http://c/t.jpg']
posters ['http://c/p.jpg']
```

如果只想用某些站的图片，可以用 `field_priority` / `field_blacklist` 控制 URL 字段的链；但站点仍然会为其他字段被请求。

#### 2.9.3 聚合类字段

`_assemble_aggregate_fields`（`engine.py:583-609`）：

- `extrafanart_urls`：`dict[source_key, list[url]]`，按站点链顺序，只有该站有值才写入。
- `scores`：`list[SourcedScore(site=cache_key, score=...)]`；v0.33 会 `normalize_score(data.score, data.score_max)` 归一为十分制（`engine.py:597`）。
- `external_ids`：`dict[source_key, external_id]`，每个站第一次出现才写（`if data.external_id and ck not in ...`）。
- `source_urls`：`dict[source_key, source_url]`，同上。

#### 2.9.4 演员名单与性别补全

标量 `actors` 是“链上第一个非空”的整个列表；一旦某个站的 `actors` 非空，就整份采用，不会跨站拼接。`_fill_actor_genders`（`engine.py:504-516`）在最终结果装配后，用所有已抓来源的 `FilmActor` 性别信息，给结果中 `gender=unknown` 的演员补性别；只补空位，不覆盖已有性别。

`_sanitize_aggregated_lists`（`engine.py:518-523`）会清理聚合后的列表（去重/去空等）。

#### 2.9.5 锁与写入

`ScrapeHandler` 最终调用 `upsert_metadata(..., field_sources=result.field_sources, raw=result.raw, merge_raw=use_metadata_cache)`（`handlers/scrape.py:187-212`）。

- `WriteMode.AUTO`（自动刮削默认）会跳过锁定字段，并保留其既有值和既有 `field_sources`（`db/repos/metadata.py:137-162`、`:442-480`）。
- `merge_raw=True` 时，`raw` 按站点合并进既有快照，本次未取得的站点保留；否则整体替换（`db/repos/metadata.py:442-480`）。
- `WriteMode.MANUAL`（手动 PATCH / merge）无视锁，并把本次写入的可锁字段**并入锁定集**（`db/repo_types.py:467-475`、`db/repos/metadata.py:505-566`、`db/repos/metadata.py:164-168`）。

**结论：** “换源重刮”只改未锁字段；用户手动改过的字段不会被自动刮削覆盖，除非先解锁。

### 2.10 小结：换源发生在哪

| 场景 | amane 的行为 | 是否发请求 | 换源粒度 |
|---|---|---|---|
| 某站请求失败/无结果 | 该站不参与取值，字段链继续到下一个成功站 | 所有有资格站本来就会并发请求 | 字段值回退 |
| 某站字段为空 | 同字段链下一个站顶上 | 同上 | 字段值回退 |
| 某字段想优先某站 | `field_priority` 把该站前置到该字段链 | 不额外发请求 | 字段级 |
| 某字段不想用某站 | `field_blacklist` 从该字段链剔除 | 该站若在其他字段链上仍会请求 | 字段级 |
| 想只用某几个站 | 只能改该内容类型的 `content_routes` | 路由外的站不请求 | 类型级、全局 |
| 想换源重刮 | 改配置/清缓存/merge 后重刮 | 取决于 `use_cache` | 全局或字段级 |
| 想按字段覆盖 | `POST /metadata/{id}/merge` | 不重新抓取 | 字段级，会加锁 |

---

## 3. “多网站换源”在产品/API 层的形态

### 3.1 UI：只有全局设置，没有单次任务的源选择

amane Web UI 的设置页有：

- “类型路由” `content_routes`：`web/src/i18n/locales/zh-CN/settings.json:440`
- “字段优先级” `field_priority`：`:75-76`
- “字段排除” `field_blacklist`：`:176`

影片详情页的刮削菜单只有“普通刮削”和“强制刷新”两个动作：

- 普通：`{ type: "scrape", number }`（默认缓存）
- 强制：`{ type: "scrape", number, use_cache: [] }`
—— `web/src/routes/meta.$metadataId.tsx:832-853`

没有“本次只用 DMM/JavDB”这样的 UI。

### 3.2 API / 任务参数：没有 `sites`

`ScrapePayload`（`handlers/models.py:103-108`）：

```python
class ScrapePayload(BaseModel):
    number: str
    content_type: ContentType = ContentType.CENSORED
    media_file_id: int | None = None
    use_cache: set[CacheKind] = {CacheKind.metadata, CacheKind.trans}
```

`ScrapeRequest`（`api/models/tasks.py:160-169`）同样只有 `number` / `media_id` / `content_type` / `use_cache`。

`POST /api/tasks` 的 `ScrapeSubmission` 解析后也是 `ScrapePayload`（`api/models/tasks.py:237-238`、`:284-299`）。**因此 amane 的 HTTP API 无法按请求指定站点白名单。**

`POST /metadata/batch/scrape`（`api/routes/metadata.py:270-294`）也只构造 `ScrapePayload(number, content_type, use_cache)`，没有 `sites`。

### 3.3 能否指定只用某几个源

**amane 原生：只能全局改 `content_routes`。** 改完后所有同内容类型的刮削都会用新路由，包括定时任务、批量任务、其他客户端。没有“本次请求”作用域。

**MovieLibrary v3 sidecar：可以。** `sidecar/server.py:92-93`：

```python
sites = [s for s in ((q.get("sites") or [""])[0]).split(",") if s.strip()] or None
res = asyncio.run(scrape_code(code, proxy=PROXY, sites=sites))
```

`sidecar/scrape_core.py:132-145`：

```python
route = sites or route_for_code(code)
...
priority = compile_priority(route, {})
result = await aggregate(SearchQuery(number=code), crawlers, priority)
```

`sidecar/server.py:118-119` 的 POST body 也支持 `sites`。所以 sidecar 已经具备“请求级有序站点白名单”。

但当前 MovieLibrary 不传：

```csharp
// Api.Sidecar.cs:142
using var resp = await SidecarHttp.GetAsync($"{baseU}/v1/metadata?code={Uri.EscapeDataString(q)}", tok);
```

**因此“多网站换源”在 v3 里是“sidecar 有能力、MovieLibrary 没入口”。**

### 3.4 能否换源重刮

**amane：**

1. **改路由/优先级后重刮。** 如果 `use_cache` 含 `metadata`，`raw` 中已有的站点会被复用，只有缺失/失败的站点重新请求。所以“把 DMM 提到 JavDB 前面”通常不会产生网络请求，只是重新聚合。
2. **强制刷新。** `use_cache: []` 会忽略所有 `raw`，全站重爬，并整体替换 `raw`（`handlers/models.py:76-83`、`db/repos/metadata.py:442-480`）。
3. **只补失败站点。** 默认 `use_cache={metadata}` 时，`raw` 里没有的站点（通常就是之前失败/未安装的站点）会重新请求；已有站点复用。**这是 amane 原生最接近“失败换源重试”的能力。**
4. **合并其他条目的 raw。** `POST /metadata/merge-entries` 把来源条目的 `raw` 按顺序补入目标并删除来源；`rescrape=true` 时再按当前优先级对目标番号入队 SCRAPE，复用 raw 重新聚合（`api/routes/metadata.py:319-345`、`api/models/metadata.py:152-160`）。
5. **按字段覆盖。** `POST /metadata/{id}/merge` 接受 `selections: {field: source_key}`，从 `metadata.raw` 取该来源的值写入；`compute_merge_updates` 处理字段重命名、演员名单、`field_sources` 合并（`api/routes/metadata.py:477-499`、`aggregate/merge.py:34-66`）。注意：这是 `WriteMode.MANUAL`，会**自动锁定**写入字段。

**sidecar：** 当前没有缓存、没有 `use_cache`、没有 merge 端点；“换源重刮”等价于每次重新请求 `sites` 指定的站。因为 sidecar 无状态，重刮就是全量重抓（在 `sites` 范围内）。

### 3.5 能否按字段指定来源

**amane：** 有两条路径：

- **抓取前：** 全局 `field_priority` / `field_blacklist`（只影响字段链，不减少请求）。
- **抓取后：** `POST /metadata/{id}/merge` 按字段选择某个 `raw` 来源；UI 的 merge dialog 会从 `metadata.raw` 列出每个字段的候选值和来源（`web/src/components/metadata/merge-dialog.tsx:226-280`、`:615`）。文本字段按“相同值分组”，媒体字段按“整源选择，不做跨站拼接”（`merge-dialog.tsx:226-231`）。

**sidecar：** 当前没有 `field_priority` / `field_blacklist` 参数，也没有 merge 端点；只能通过 `sites` 改变整条路由，不能按字段指定。

### 3.6 演员刮削的两段式补源

演员刮削不使用影片的 `content_routes`，而是使用独立的 `actor_scraping.profile_sites` / `image_sites`（`config/manager.py:812-843`）：

- `profile_sites`：资料来源顺序（单源字段填空优先级）。
- `image_sites`：头像来源顺序（优先于资料来源附图）。
- 默认顺序来自演员爬虫注册顺序（`crawlers/actor/__init__.py:19-25`：Minnano、JavDB、Wikipedia、GFriends、ThePornDB、Avbase）。

`ActorScrapeHandler.handle`（`handlers/actor_scrape.py:75-170`）：

1. 读取 actor 的 `gender`。
2. `configured = unique(profile_sites + image_sites)`；按爬虫能力过滤；再按性别裁站：
   - `filter_sites_for_gender(configured, gender)` 返回 `(allowed, skipped)`。
   - 性别 `unknown` 时，`site_allows_actor_gender` 只允许**同时覆盖 female 和 male** 的站；女-only 站（如 minnano、gfriends）被暂缓（`crawlers/actor/site_coverage.py:9-30`）。
3. 第一段并发请求 `allowed` 站点；`asyncio.gather` 收集结果。
4. `first_known_gender(results, profile_sites=all_profile_sites)` 沿 `profile_sites` 顺序取第一个非 `unknown` 性别（`aggregate/actor.py:121-134`）。
5. 如果第一段学到了性别，对暂缓站再 `filter_sites_for_gender(deferred, learned)`，可用的进入第二段并发请求；没学到性别则不补第二段。
6. `merge_actor_metadata`：
   - 标量（name、gender、birthday、birthplace、height、bust、waist、hip、cup、overview、tagline）沿 `profile_sites` **填空**（第一个非空）。
   - `aliases` 为各站 name + aliases 并集（去重保序）。
   - `provider_ids` / `source_urls` 用 `setdefault`（先到先得）。
   - `image_urls` 先按 `image_sites`，再按 `profile_sites` 中未出现在 image_sites 的站，去重保序。
   - `field_sources` 记录标量来源；`image_urls` 记录第一个有头像的站。
   —— `aggregate/actor.py:68-118`
7. 写回时以本次聚合结果为准，空位取库内值，锁定字段保留；参与且有结果的站整段覆盖 `Actor.raw`，未参与站点的快照保留（`docs/dev/task-system.md:181`）。

**站内重试：** `_fetch_site` 对每个站按查找名**串行**尝试；只有 `NOT_FOUND` / `NO_USABLE_METADATA` 才换下一个名字；其他 `SourceError`（429、5xx、超时等）立即中止本站并记录原因（`handlers/actor_scrape.py:227-262`）。这与影片的“所有站并发”不同。

**sidecar 现状：** `scrape_actor` 没有实现上述两段式，也没有按性别裁站；它按 `ACTOR_SITE_PRIORITY` 顺序**串行**请求所有站（`sidecar/scrape_core.py:170-232`）。如果 MovieLibrary 的演员刮削要走 sidecar，这是一个需要补齐的差异。

---

## 4. v0.29.0 与 v0.33.0 的差异

### 4.1 与切换/换源相关的变化

`git diff --stat v0.29.0 v0.33.0 -- src/amane/aggregate src/amane/crawlers src/amane/handlers src/amane/config` 显示：

- `aggregate/engine.py` +154 行
- `config/manager.py` +26 行
- `handlers/scrape.py` +23 行
- `aggregate/merge.py` +15 行
- 其余主要是站点爬虫实现（ThePornDB +449、MGStage +195、D2Pass +123 等）

**没有变化的部分：**

- `content_routes` 的类型、默认表、校验逻辑没有改。
- `field_priority` / `field_blacklist` 的 schema 和 `compile_priority` 的语义没有改。
- `ScrapePayload` / `ScrapeRequest` 仍然没有 `sites`。
- `_fetch_phase` 的并发、`sites_queried` / `failed` 的写入逻辑没有改。
- `_assemble_url_fields` 的拼接顺序没有改。
- 演员 `profile_sites` / `image_sites` / 两段式编排没有改（`git diff` 只改了 minnano/javdb 等爬虫实现）。

**有变化的部分：**

| 版本 | 变化 | 对“换源”的影响 |
|---|---|---|
| v0.30.0 | 分类剔除规则在聚合期生效并自动回退（#856） | v0.29 是“先取第一个非空，再在落库期过滤”；如果第一个来源的值全被规则剔除，字段可能变空，不会回退到下一个来源。v0.33 在 `_resolve_scalars` 里先 `resolve_field_value`，被剔除视为空，继续下一个站，因此对 directors/tags/series/studio/publisher 的换源行为更符合预期。 |
| v0.31.0 | 评分统一换算为十分制（#892） | v0.33 `MediaMetadata` 增加 `score_max`，`aggregate` 用 `normalize_score` 归一（`engine.py:597`、`crawlers/models.py:72-80`）。v0.29 的 `raw` 里的 score 是原始量表；跨版本重聚合可能把 5 分制当 10 分制。 |
| v0.33.0 | ThePornDB 重写、支持电影（#919） | 只影响 WESTERN 路由的来源能力，不影响切换机制。 |

**v0.33 的导入副作用（对 sidecar 很重要）：**

v0.33 `aggregate/engine.py:22-24` 在模块级 import：

```python
from ..db.facet_rules import ResolvedField, RuleEntry, RulesByKind, resolve_field_value
from ..db.models import FacetKind
```

而 `amane/db/__init__.py` 会 import `engine`、`models`、`repository` 等一大串 SQLAlchemy/SQLModel 依赖。sidecar 当前 `scrape_core.py:18` 直接 import `amane.aggregate.engine`，在 v0.29 下可以绕开 db；如果直接把 vendored amane 升级到 v0.33，就会把 `amane.db` 拉进来，依赖和启动成本都会增加。要么保留 v0.29，要么按 `amane-scraper-feasibility-report.md` 5.1 节做一次“把 FacetKind/规则解析移到聚合层”的裁剪重构（sidecar 自己的 fork），要么安装完整 db 依赖。

### 4.2 对 MovieLibrary / sidecar 的版本建议

- **短期（保持 v0.29.0）**：与当前 `sidecar/version.json` 的 `"amane": "0.29.0"` 一致；行为稳定，但分类字段没有聚合期回退、评分没有十分制归一。
- **中期（升级 v0.33.0）**：需要处理：
  1. sidecar 是否愿意引入 `amane.db` 依赖（或做裁剪重构）。
  2. 评分归一：如果 MovieLibrary 未来使用 `scores`，统一按十分制显示。
  3. 分类规则：sidecar 的 `aggregate` 调用没有 `load_rules`，所以 v0.33 的“聚合期回退”只有在传入 `load_rules` 回调时才生效；sidecar 没有 DB，需要自己提供规则表或接受“不做规则折叠”。
  4. `raw` schema：v0.29 与 v0.33 的 `MediaMetadata` 字段有增补（`score_max` 等）；如果 sidecar 缓存/回放 raw，跨版本需要迁移或丢弃。
- **建议**：sidecar 的 `version.json` 同时记录 `amane` 版本和 `engine_commit`；`/v1/health` 返回 `features`，让 MovieLibrary 做能力探测，而不是假定所有版本行为一致。

---

## 5. MovieLibrary v3 sidecar 现状

### 5.1 代码位置与契约

MovieLibrary 远端 `origin/main`（`da68f56`）新增：

- `sidecar/server.py`：标准库 `ThreadingHTTPServer`，监听 `127.0.0.1:18999`。
- `sidecar/scrape_core.py`：直接 import amane 核心（`crawlers/aggregate/net/parsing/config`），绕开 `db/api/handlers/llm`。
- `MovieLibrary/Api.Sidecar.cs`：sidecar 后端，默认启用；不可达时回落 Amane。
- `sidecar/version.json`：

```json
{
  "version": "3.0.0-alpha.1",
  "amane": "0.29.0",
  "api": ["/v1/health", "/v1/metadata", "/v1/actor", "/v1/image"],
  "notes": "sidecar 独立版本; 后续自动更新机制以本文件 version 为准, 接口保持 /v1 稳定"
}
```

`sidecar/server.py:1-10` 的端点说明：

```text
GET  /v1/health                    探活与版本
GET|POST /v1/metadata?code=X       番号刮削 (可选 sites 覆盖路由, 逗号分隔)
GET  /v1/actor?name=X              演员资料聚合 (多站合并)
GET  /v1/image?url=...[&referer=]  图片代理 (自动注入防盗链 Referer)
```

### 5.2 已经实现的能力

| 能力 | 证据 | 说明 |
|---|---|---|
| 请求级 `sites`（GET） | `sidecar/server.py:92-93` | 逗号分隔，空则 `None` |
| 请求级 `sites`（POST） | `sidecar/server.py:118-119` | JSON body `{code, sites}` |
| 直接把 `sites` 当路由 | `sidecar/scrape_core.py:136` | `route = sites or route_for_code(code)` |
| 直接调用 amane 聚合 | `sidecar/scrape_core.py:145-147` | `compile_priority(route, {})` + `aggregate` |
| 每站结果报告 | `sidecar/scrape_core.py:61-82` | `TimedCrawler` 记录 `status`（ok/empty/error）、`ms`、`err` |
| 失败站点列表 | `sidecar/scrape_core.py:156-157` | 直接透出 `sites_queried` / `failed_sites` |
| 字段来源 | `sidecar/scrape_core.py:128` | 透出 `field_sources` |
| 图片代理与 Referer | `sidecar/scrape_core.py:27-58`、`:85-87`、`:245-262` | 按 host 注入 Referer，经 curl_cffi 取图 |
| 版本/健康 | `sidecar/server.py:66-68` | 返回 `version.json` |

**MovieLibrary 侧：**

- 默认后端 `sidecar`，可设置 `scrape_backend=amane` 切回；sidecar 不可达时自动回落 Amane（`Api.Sidecar.cs:21-63`）。
- `SidecarLookupAsync` 只发 `GET /v1/metadata?code=...`，**没有传 `sites`**（`Api.Sidecar.cs:142`）。
- `MapMetaAsync` 只从 `field_sources.title` 取单个 `Source`，没有保存完整的 `field_sources`（`Api.Sidecar.cs:88-91`）。
- `per_site` 只在 `title` 为空时拼错误信息，没有进入正常结果展示（`Api.Sidecar.cs:155-164`）。
- 数据库 `movies.source` 仍只存一个字符串；`source` 为空时回退 `"amane"`（`Api.Sidecar.cs:91`；`Db.cs` 中 `source TEXT NOT NULL DEFAULT ''`）。

### 5.3 关键缺口

按“多网站换源”的目标，当前 sidecar 的缺口按优先级排列：

1. **内容类型推断只有 FC2 vs CENSORED。**
   `route_for_code`（`sidecar/scrape_core.py:90-92`）：
   ```python
   ct = ContentType.FC2 if code.upper().startswith("FC2") else ContentType.CENSORED
   ```
   这意味着 `HEYZO-1234`（uncensored）、`300MIUM-123`（amateur）、`MD0165-1`（chinese）、`Vixen.23.01.15`（western）都会走 CENSORED 的 DMM/JavDB/JavBus/Official 路由，漏掉对应的类型专属源。amane 已有 `amane.parsing.infer_content_type`（v0.29 `parsing/file_info.py:345`），实测输出：
   ```text
   SSIS-001 → censored
   HEYZO-1234 → uncensored
   FC2-PPV-1234567 → fc2
   300MIUM-123 → amateur
   MD0165-1 → chinese
   Vixen.23.01.15 → western
   ```
   这是 sidecar 换源能力最大的正确性缺口。

2. **`sites` 没有校验，也没有和内容类型路由求交。**
   当前 `route = sites or route_for_code(code)` 直接把用户输入当整条路由。用户可以给 FC2 番号指定 `dmm`，sidecar 会真的请求 DMM；也可以传未注册的站，得到 `unregistered` 报告。需要：
   - 校验 `sites` 非空；
   - 校验站点在 source catalog 中；
   - 默认要求 `sites ⊆ 该内容类型的默认/配置路由`；
   - 提供 `allow_unrouted=true` 作为高级选项，并在响应里标 warning。

3. **没有字段级 `field_priority` / `field_blacklist`。**
   `compile_priority(route, {})` 的第二个参数是空字典（`scrape_core.py:145`），所以所有字段都按 `sites` 的同一顺序。无法表达“标题优先 JavDB，剧情优先 DMM，海报排除 JavBus”这类需求。

4. **没有读取用户的 `SiteConfig`。**
   `CrawlerFactory(http)` 没有传 `site_configs`（`scrape_core.py:135`），`CrawlerFactory.get` 会把 `site_config=None` 传给爬虫（v0.29 `crawlers/factory.py:98-125`）。因此：
   - JavDB 的 `over18` / `remember_token` cookie 不会带；
   - ThePornDB 的 `api_token` 不会带；
   - 站点代理 / `use_proxy` / `use_browser` 不会生效；
   - `rate_limit` 不会按站点配置，只有全局 `RateLimiters(default_rate=5.0)`。
   这会让“用户已经配置好的源”在 sidecar 里失败，尤其是需要登录/Token/浏览器的源。POC README 也把“JavBus 图片 Referer”列为必须补的事；元数据抓取目前不受影响，但配置类源会受影响。

5. **没有缓存 / `use_cache` / `refresh_sites`。**
   每次请求都新建 `WebClient`、重新抓所有站。好处是没有脏数据；坏处是无法“只补失败站点”，也无法“只刷新某个成功站点”。`raw` 也不会返回，无法做无网络重聚合。

6. **没有字段级 merge / 来源覆盖。**
   只能整条 `sites` 路由，不能“标题用 JavDB、剧情用 DMM”。MovieLibrary 也没有 merge UI。

7. **没有 per-site 超时。**
   `WebClient` 默认 30s + 2 次重试；`asyncio.gather` 等所有节点。一个慢站会拖住整次请求。MovieLibrary 客户端 200s 超时，批量并发 4 时可能超时。

8. **`per_site` 是完成顺序，不是路由顺序。**
   `TimedCrawler.fetch` 在完成时 `report.append`（`scrape_core.py:79-81`），所以 `per_site` 顺序取决于哪个站先返回。UI 如果直接按数组展示，会每次顺序不同。应加 `route_index` 或按 `sites` 顺序排序。

9. **`found` 只看 title。**
   `found = bool(md["title"])`（`scrape_core.py:150`），MovieLibrary 也在 title 为空时判失败（`Api.Sidecar.cs:155-164`）。如果用户只想用某站补海报/剧情、但该站没有 title，会被当成“未找到”。建议区分 `found`（有任何可用字段）和 `has_title`，由调用方决定。

10. **演员刮削没有两段式/性别裁站，且串行。**
    `scrape_actor`（`scrape_core.py:170-232`）按固定优先级串行请求所有站，不按 `Actor.gender` 裁站，也没有 `unknown` 性别先查双性别站再补女-only 站的逻辑。与 amane 原生行为不一致；如果 MovieLibrary 依赖演员刮削，需要补齐或回退到 amane 的演员路径。

11. **无取消端点。**
    MovieLibrary 取消只是断本侧 HTTP 请求；sidecar 那次 `asyncio.run` 会继续跑完（`Api.Sidecar.cs:167` 注释也承认）。批量取消会留下后台负载。

12. **图片代理的 SSRF 面。**
    `/v1/image?url=...` 接受任意 `http(s)` URL，并可选任意 `referer`（`server.py:69-83`、`scrape_core.py:245-262`）。sidecar 只监听 127.0.0.1，但本机任意进程都可以把它当 SSRF 代理访问内网/本机服务。建议：只允许 `metadata` 里出现过的 host，或至少拒绝私有 IP / localhost / 非 80/443 端口；`referer` 也做允许列表。

13. **速率限制偏激进。**
    `RateLimiters(default_rate=5.0)` 对所有 host 5 req/s（`scrape_core.py:86`），而 amane 默认站点级 2 req/s、全局默认 5 req/s（`config/manager.py:615-635`）。多站并发 + 批量 4 并发时，实际对同一站可能超过 5/s，容易触发 429/封禁。应使用 `RateLimiters.from_config` 读取站点配置，或在 sidecar 侧做全局/站点级限流。

---

## 6. sidecar API 设计建议

### 6.1 兼容原则

- **保持 `/v1/metadata` 现有必填/返回字段不变**：`found`、`code`、`total_ms`、`metadata`、`sites_queried`、`failed_sites`、`per_site` 继续保留。
- 新增参数全部可选；不传时行为与现在完全一致（`sites=None` → 默认路由）。
- 新增返回字段只增不改；老客户端忽略即可。
- 版本协商：`/v1/health` 增加 `features` 和 `amane` / `engine_commit`，MovieLibrary 按能力开关 UI。
- 复杂参数建议用 POST JSON；GET 保留 `code` / `sites` / `content_type` 三个简单参数，避免 URL 过长。

### 6.2 扩展后的 `/v1/metadata`

**请求（GET 兼容）：**

```text
GET /v1/metadata?code=SSIS-001
    &sites=dmm,javdb,javbus          # 可选，有序白名单
    &exclude_sites=official          # 可选，从路由剔除
    &content_type=censored           # 可选，覆盖推断
```

**请求（POST 推荐，支持复杂字段）：**

```json
{
  "code": "SSIS-001",
  "content_type": "censored",
  "sites": ["dmm", "javdb", "javbus"],
  "exclude_sites": ["official"],
  "field_priority": {
    "title": ["javdb"],
    "plot": ["dmm"]
  },
  "field_blacklist": {
    "thumb_urls": ["javbus"]
  },
  "refresh_sites": ["javbus"],
  "include": ["per_site", "field_sources", "raw"],
  "request_id": "ml-12345"
}
```

**语义：**

- `content_type` 为空时用 `infer_content_type(code)`；推断失败再回退 CENSORED，并在 `warnings` 里说明。
- `sites` 为空/缺省 → 使用该内容类型的默认路由（或 sidecar 自己的 `content_routes` 配置）。
- `sites` 传空数组 → 400，避免“静默变成全量”。
- `sites` 与默认路由求交；如果请求了路由外的站，默认 422 并在 `error.details` 列出 `unknown` / `ineligible`；`allow_unrouted=true` 可放行（高级）。
- `exclude_sites` 在 `sites` 之后应用，exclude 优先。
- `field_priority` / `field_blacklist` 按字段覆盖 sidecar 的默认值（无默认则为空）；`compile_priority(route, field_priority, field_blacklist)`。
- `refresh_sites` 仅对“已有 raw”的请求有意义：从 raw 中删除这些站的快照，只重新请求它们；其他站复用 raw。如果失败，默认保留旧快照（`keep_stale=true`）。
- `include` 控制返回体积；默认只返回现有字段，`raw` 需要显式请求。

**响应（新增字段）：**

```json
{
  "found": true,
  "code": "SSIS-001",
  "total_ms": 4200,
  "content_type": "censored",
  "route": ["dmm", "javdb", "javbus", "official"],
  "effective_route": ["dmm", "javdb", "javbus"],
  "metadata": { "...现有字段..." },
  "sites_queried": ["dmm", "javdb", "javbus"],
  "failed_sites": ["javbus"],
  "per_site": [
    {"site": "dmm", "route_index": 0, "status": "ok", "ms": 2627, "reason": null, "err": null},
    {"site": "javdb", "route_index": 1, "status": "ok", "ms": 1574, "reason": null, "err": null},
    {"site": "javbus", "route_index": 2, "status": "error", "ms": 9000, "reason": "timeout", "err": "..."}
  ],
  "field_sources": {"title": "dmm", "plot": "javdb", "actors": "dmm"},
  "warnings": ["javbus 不在 censored 默认路由内，已忽略"],
  "engine": {"amane": "0.29.0", "sidecar": "3.0.0-alpha.1"},
  "raw": {"dmm": {"...": "..."}, "javdb": {"...": "..."}}
}
```

注意：

- `metadata.field_sources` 已经存在；顶层 `field_sources` 是冗余的便捷字段，可选。
- `per_site` 的 `reason` 建议映射到 amane 的 `FailureReason`（`net/errors.py:28-57`），而不是只给异常字符串；这样 UI 可以按“超时/限流/未找到/解析失败”分类展示。
- `per_site` 按 `route_index` 排序返回；`route_index` 也方便 UI 还原顺序。
- `sites_queried` 保留 amane 的 `site` / `site:lang` 形式；`per_site.site` 用裸站名，便于 UI 聚合。
- `raw` 的键是 `cache_key`（`site` 或 `site:lang`），值是 `MediaMetadata.model_dump()`。v0.29 的 raw 与 v0.33 的 raw schema 不完全兼容，响应里带 `engine.amane` 版本，客户端不要跨版本混用。

### 6.3 新增端点

#### `GET /v1/sources?content_type=censored`

返回该内容类型的可用来源目录，供 MovieLibrary 的源选择器使用：

```json
{
  "content_type": "censored",
  "route": ["dmm", "javdb", "javbus", "official"],
  "sources": [
    {"id": "dmm", "label": "DMM", "available": true, "traits": [], "languages": ["ja"], "fields": ["title", "actors", "..."]},
    {"id": "official", "label": "Official", "available": true, "traits": ["needs_partial"], "languages": [], "fields": ["..."]}
  ]
}
```

实现方式：从 `_DEFAULT_CONTENT_ROUTES` / sidecar 自己的路由配置取顺序，从 `CrawlerFactory` / `registry` 取可用性，从 `CrawlerProfile` 取 `traits` / `languages` / `genders`。`available=false` 的源（未注册、构造失败、缺 token）也应该列出，让用户知道“为什么选不到”。

#### `POST /v1/metadata/reaggregate`

无网络重聚合，用于“换源预览”：

```json
{
  "code": "SSIS-001",
  "raw": {"dmm": {"...": "..."}, "javdb": {"...": "..."}},
  "sites": ["javdb", "dmm"],
  "field_priority": {"title": ["javdb"]},
  "field_blacklist": {"plot": ["javbus"]},
  "include": ["field_sources"]
}
```

实现：`aggregate(SearchQuery(code), dummy_crawlers, compile_priority(route, fp, fb), cache=raw)`。`dummy_crawlers` 只需覆盖 `raw` 中的站，`fetch` 永远不会被调用，因为 `_fetch_one` 命中缓存后直接返回。**实测 0 次爬虫调用**：

```text
calls 0 0 title B b plot PA a
```

这正是“已经在 raw 里的源之间换源”的理想实现：不联网、语义与 amane 引擎一致、不会引入第二套合并逻辑。

#### `POST /v1/metadata/merge`

按字段覆盖预览：

```json
{
  "code": "SSIS-001",
  "raw": {"dmm": {"...": "..."}, "javdb": {"...": "..."}},
  "field_sources": {"title": "dmm"},
  "selections": {"title": "javdb", "plot": "dmm"}
}
```

实现：复用 v0.29 的 `compute_merge_updates(raw, field_sources, selections)`（`aggregate/merge.py:21-51`）。它返回的是“DB 字段 updates”，sidecar 可以把它映射回响应字段；如果只是想预览，不需要持久化。注意 v0.29 的 `compute_merge_updates` 没有 `score` 的 `_scores_from_raw` 处理（v0.33 才加），所以 score 覆盖要么在 sidecar 里补，要么禁止 score 选择。

#### `POST /v1/metadata/refresh`

如果不想让客户端传 raw，也可以在 sidecar 里维护短 TTL 的 raw 缓存：

```json
{"code": "SSIS-001", "sites": ["javbus"], "keep_stale": true}
```

但无状态 raw 方案更简单、更符合当前 sidecar 的“每请求独立”架构；建议先做无状态。

### 6.4 为什么优先“无状态 raw 传递”

- sidecar 当前无数据库、无状态、每请求新建 `WebClient`；加服务端缓存会引入 TTL、并发、磁盘清理、版本迁移。
- MovieLibrary 只需要在一次“换源”会话里持有 raw；raw 体积对单条影片可接受（每站几 KB 到几十 KB）。
- `reaggregate` 用 `aggregate(..., cache=raw)` 复用 amane 引擎，避免自己写一套字段链/URL 拼接/评分逻辑。
- `merge` 复用 `compute_merge_updates`，避免自己写字段重命名/演员名单处理。
- 失败重试：客户端把旧 raw + `refresh_sites` 传回，sidecar 只抓指定站，合并后返回新 raw；失败时保留旧快照。

### 6.5 错误与可观测性

建议统一错误体：

```json
{
  "error": "ineligible_sites",
  "message": "以下站点不在 censored 路由内: dmm2",
  "details": {"unknown": ["dmm2"], "ineligible": [], "allowed": ["dmm", "javdb", "javbus", "official"]}
}
```

HTTP 状态：

- 400：缺 `code`、`sites=[]`、参数格式错误。
- 422：站点不在路由/目录、字段名非法。
- 502：图片/上游失败（现有 `/v1/image` 行为）。
- 504：整次请求超时（如果加 deadline）。
- 200：即使 `found=false` 也返回 200 + 站点报告，便于 UI 展示原因（当前 sidecar 就是这样；MovieLibrary 自己判断 title）。

`/v1/health` 建议：

```json
{
  "ok": true,
  "service": "amane-scrape-sidecar",
  "version": "3.0.0-alpha.1",
  "amane": "0.29.0",
  "engine_commit": "f87cf59",
  "features": {
    "sites": true,
    "exclude_sites": false,
    "field_priority": false,
    "field_blacklist": false,
    "refresh_sites": false,
    "reaggregate": false,
    "merge": false,
    "actor_two_phase": false
  }
}
```

MovieLibrary 的 `SidecarHealthyAsync` 目前只判断 HTTP 200（`Api.Sidecar.cs:37-50`）；可以进一步解析 `features`，在 UI 里灰掉不支持的功能，而不是等请求失败。

### 6.6 安全建议

- `/v1/image`：只允许 `http(s)`；拒绝私有 IP、loopback、link-local、非 80/443 端口；最好只允许 `metadata` 中出现过的 host；`referer` 也做 host 白名单。
- sidecar 只监听 `127.0.0.1`（当前如此，`server.py:130`），但本机任意进程可访问；如果多用户机器，考虑加一个随机 token 或命名管道。
- `sites` 只允许 source catalog 中的 ID；不要把它拼进 shell/文件路径。
- 不要在日志里打印完整 URL 的 query（可能含 token）；当前 `log_message` 只打印请求行，`/v1/image?url=...` 可能含敏感 query，建议脱敏。

---

## 7. MovieLibrary 侧改造建议

### 7.1 数据模型

当前 `movies.source TEXT NOT NULL DEFAULT ''` 只存标题来源（`Db.cs`）。建议增量迁移：

```sql
ALTER TABLE movies ADD COLUMN field_sources TEXT NOT NULL DEFAULT '{}';
ALTER TABLE movies ADD COLUMN scrape_report TEXT NOT NULL DEFAULT '{}';
```

- `field_sources`：完整的 `{field: source}` JSON，来自 sidecar 的 `metadata.field_sources`。
- `scrape_report`：可选的 `{sites_queried, failed_sites, per_site, route, content_type, engine}`，用于详情页“上次刮削”面板。
- 保留 `movies.source`：继续存 `field_sources.title` 或 `"amane"` 回退，兼容现有列表/详情展示。
- 不存 `raw`：raw 只在“换源”会话里由前端/后端临时持有；如果确实要存，单独表 + 压缩 + 版本号，避免 `movies` 行膨胀。

SQLite `ALTER TABLE ADD COLUMN` 对旧行默认值友好；MovieLibrary 已有启动迁移机制（`Db.cs` 的 `CREATE TABLE IF NOT EXISTS` / `ALTER` 逻辑），按现有模式加即可。

### 7.2 调用链

`Api.Sidecar.cs`：

1. `SidecarLookupAsync(Db db, string q, ScrapeOptions? opts, CancellationToken tok)`：
   - `opts.Sites` 非空时，用 POST `/v1/metadata`（避免 URL 过长），body `{code, sites, content_type, field_priority, field_blacklist}`；
   - 否则保持现有 GET，完全兼容。
2. `MapMetaAsync` 增加：
   - `FieldSources`（完整字典）；
   - `FailedSites` / `SitesQueried` / `PerSite` / `Route` / `ContentType`；
   - `Raw` 只在“换源”模式请求并暂存。
3. `ScrapeLookupResult` 增加可选属性（不要改 positional record 的构造签名，避免大量调用点）：
   ```csharp
   private sealed record ScrapeLookupResult(..., string SourceUrl = "") {
       public Dictionary<string,string> FieldSources { get; init; } = new();
       public string[] FailedSites { get; init; } = [];
       public string[] SitesQueried { get; init; } = [];
       public JsonElement? Raw { get; init; }
   }
   ```
   C# record 的 `init` 属性可以用 `with` 赋值，不破坏现有构造。
4. `ScrapeAutoAsync` 入库时写 `field_sources` / `scrape_report`；旧字段 `source` 保持 `lk.Source`。

`LookupAsync`（`Api.Scrape.cs:631`）目前签名只有 `(db, q, tok)`；建议增加可选的 `ScrapeOptions`，默认 `null` 时行为不变。批量任务队列（`scrape_jobs`）也按同样方式透传。

### 7.3 UI

**刮削对话框：**

- 增加“刮削源”折叠区：
  - 默认“自动（按内容类型路由）”；
  - 展开后列出 `/v1/sources` 返回的源，支持勾选 + 拖拽排序；
  - 显示每个源的 `available` / `traits`（如 `needs_partial`、`multi_language`）；
  - “全选 / 清空 / 恢复默认”按钮。
- “高级”区：
  - 字段优先级（可选，按字段给一个源排序）；
  - 字段排除（可选）；
  - 这些可以只对高级用户开放，避免普通用户被复杂度吓到。
- 请求前显示“将请求 N 个源”，让用户知道成本。

**详情页：**

- “来源”面板：表格 `字段 → 来源`，数据来自 `field_sources`；URL 字段显示“多源拼接”而不是单一来源。
- “上次刮削”面板：`sites_queried` / `failed_sites` / `per_site`（状态、耗时、原因）；失败站提供“重试这些站”按钮。
- “换源”按钮：打开 raw 来源选择器（类似 amane merge dialog），每个字段可以从不同来源选值；选择后调用 `/v1/metadata/reaggregate` 预览，再决定是否落库。
- 落库时要注意：MovieLibrary 自己的 `movies` 表没有 amane 的锁机制，直接覆盖即可；但如果同时用 amane 后端，字段锁语义不同，需要在 UI 提示。

**任务面板：**

- 批量刮削时显示每个任务的 `failed_sites` 数量；支持“只重试失败站点”（把上次 raw + `refresh_sites` 传回 sidecar）。
- 由于 sidecar 无取消端点，现有取消只是断客户端；UI 文案不要承诺“服务端已停止”。

### 7.4 兼容与回退

- `sites` / `field_priority` / `field_blacklist` 全部可选；不传时 sidecar 行为与现在一致，MovieLibrary 旧版本不受影响。
- `scrape_backend=amane` 时，MovieLibrary 不能把 sidecar 专有参数传给 amane（amane 没有 `sites`）；`ScrapeOptions` 只在 sidecar 路径生效，amane 路径忽略并提示“该后端不支持按次选源”。
- `/v1/health` 的 `features` 用于灰度：如果 sidecar 版本不支持 `field_priority`，UI 隐藏对应控件，而不是发请求后 422。

---

## 8. 可复用点

### 8.1 直接复用 amane 核心

- `compile_priority(route, prefer, exclude)` 是纯函数，输入任意有序路由即可得到每字段链。sidecar 的 `sites` 本质上就是“把请求级 route 传进去”。
- `aggregate(..., cache=raw)` 可以在 0 网络请求下重新聚合，适合“换源预览”和“字段覆盖”。
- `invoke_source` / `SiteOutcomeRecord` 提供统一的失败原因与站点明细；sidecar 的 `TimedCrawler` 可以改为调用 `invoke_source`，直接得到 `reason` / `http_status` / `detail`。
- `CacheKind.metadata` 的“仅补缺失/失败站点”语义可以指导 sidecar 的 `refresh_sites`：失败站点没有 raw，重刮自然会重试；成功站点有 raw，默认复用。
- `compute_merge_updates` 可以直接用于 per-field 选择，避免自己处理 `actors` 的 `FilmActor`/字符串差异和 `RAW_TO_DB_FIELD` 重命名。
- `materialize_images` 的候选 URL 顺序/裁切逻辑可以作为 sidecar 图片处理的参考（`media/pipeline.py:139-218`）。

### 8.2 可复用的产品语义

- amane 的 `field_sources` 只记录标量，URL 字段用数组/dict 自带来源；MovieLibrary 展示时要区分“单源字段”和“多源字段”。
- `failed_sites` 不包含未安装/禁用站点；UI 要单独显示“未参与”的源，否则用户会误以为“所有源都试过了”。
- `use_cache` 的集合语义（含 = 启用，不含 = 强制刷新）比布尔值更灵活；sidecar 如果加缓存，建议沿用 `use_cache: ["metadata"]` 而不是 `refresh: true/false`。
- 两段式 `NEEDS_PARTIAL` 是“依赖前序结果”的通用机制；sidecar 如果未来接入 Official，需要保留第二段。

### 8.3 可复用的测试方法

- 用桩爬虫直接调 `aggregate`，可以精确验证字段链顺序、失败回退、两段式中断、黑名单、缺失爬虫、多语言、raw-only 重聚合；不需要网络/DB。
- `/tmp/verify_agg.py` 等脚本可以直接改造成 sidecar 的单元测试：给 `scrape_code` 注入假 `CrawlerFactory`，断言 `sites_queried` / `failed_sites` / `field_sources`。

---

## 9. 风险清单

| 风险 | 影响 | 缓解 |
|---|---|---|
| sidecar 内容类型推断只分 FC2/CENSORED | uncensored/amateur/chinese/western/hentai 走错路由，漏源或错配 | 用 `infer_content_type`，并允许 `content_type` 覆盖；补六类回归用例 |
| `sites` 绕过路由校验 | 用户给 FC2 指定 DMM，可能抓到无关结果；未注册站浪费请求 | 默认要求 `sites ⊆ 类型路由`；422 + `details`；`allow_unrouted` 仅高级 |
| sidecar 不读 SiteConfig | 需要 cookie/token/代理/浏览器的源失败 | 增加 sidecar 配置子集（TOML），或从 amane 配置只读加载；至少支持 `site_config` 的 cookie/api_token/proxy/rate_limit |
| 无 per-site 超时 | 慢站拖住整次请求，客户端 200s 超时 | 在 `TimedCrawler` 外层加 `asyncio.wait_for(..., timeout)`，超时记 `reason=timeout` 并返回 `None`；整请求加 deadline |
| `per_site` 完成顺序 | UI 每次顺序不同，用户困惑 | 加 `route_index`，按路由顺序返回 |
| `found` 只看 title | 只补图片/剧情的源被误判失败 | 增加 `has_any` / `has_title`，由调用方决定 |
| 无缓存/refresh | 无法只补失败站点/只刷新某站；每次全量重抓 | 无状态 raw + `refresh_sites`；或加短 TTL 缓存 |
| 评分未归一（v0.29） | 5 分制/10 分制混用 | sidecar 输出 `score_max` 或升级 v0.33 的 `normalize_score` |
| v0.33 导入 db 依赖 | sidecar 升级后启动变重/缺依赖 | 保持 v0.29 或做聚合层裁剪重构；`/v1/health` 报版本 |
| 字段覆盖与锁语义不一致 | MovieLibrary 直接覆盖 vs amane 自动锁 | 在 UI 标注后端差异；sidecar 不写 amane DB，不涉及锁 |
| 图片代理 SSRF | 本机任意进程可借 sidecar 访问内网 | host 允许列表、拒绝私有 IP/非 80/443、referer 白名单 |
| 速率限制偏激进 | 429/封禁，尤其 JavDB/JavBus | `RateLimiters.from_config` + 全局并发上限；批量时降低并发 |
| 演员刮削行为不一致 | sidecar 串行、无性别裁站，可能抓错/变慢 | 复用 amane `actor_scrape` 的两段式，或演员路径回退 amane |
| 无取消端点 | 批量取消后 sidecar 仍在跑 | 增加 `request_id` + `POST /v1/cancel`，或客户端断连 + 服务端 deadline |
| GPL-3.0 | sidecar 分发需按 GPL 提供源码 | 独立进程/独立分发；保留 LICENSE 与源码；必要时咨询法律 |
| 真实网络未验证 | 站点反爬/地域/登录差异 | 在用户 Windows 网络环境做验收：CENSORED/UNCENSORED/FC2/AMATEUR/CHINESE/WESTERN 各 1-2 条 |

---

## 10. 工作量估算

以 1 名熟悉 Python + .NET 的开发者计，单位为“人日”，含自测，不含长期站点维护。基于当前 sidecar 已有 `sites` / `per_site` / 图片代理，估算的是**增量**。

| 工作项 | 估算 | 说明 |
|---|---:|---|
| S1 内容类型推断 + 路由修正 | 0.5-1 | `infer_content_type` + `content_type` 参数 + 六类回归 |
| S2 `sites` 校验 + `exclude_sites` | 1-2 | source catalog、422 错误体、`allow_unrouted` |
| S3 `field_priority` / `field_blacklist` 透传 | 0.5-1 | `compile_priority(route, fp, fb)` + 参数解析 |
| S4 `per_site` reason/route_index + health features | 1 | 复用 `FailureReason`；稳定排序 |
| S5 无状态 `reaggregate` | 1-2 | `aggregate(..., cache=raw)` + dummy crawlers + 校验 |
| S6 无状态 `merge`（字段覆盖预览） | 1-2 | `compute_merge_updates` + v0.29 score 特判 |
| S7 `refresh_sites`（raw 合并/保留旧值） | 1-2 | 删除指定 cache_key、抓取、合并、失败回退 |
| S8 per-site 超时 + 整请求 deadline | 1 | `asyncio.wait_for` + 超时状态 |
| S9 sidecar 配置子集（cookie/token/proxy/rate） | 2-3 | TOML + `RateLimiters.from_config` + `from_source` |
| S10 测试（桩 + 本地假站 + 真实网络抽测） | 2-3 | 覆盖 6 类内容、失败/超时/未注册、raw 重聚合 |
| **sidecar 小计** | **9-16** | 约 2-3 周 |
| M1 MovieLibrary API 参数 + `ScrapeLookupResult` 扩展 | 1-2 | POST/GET 兼容、`FieldSources`/`FailedSites`/`Raw` |
| M2 DB 迁移 + 入库 | 0.5-1 | `field_sources` / `scrape_report` JSON |
| M3 刮削源选择 UI | 1-2 | 多选 + 排序 + 默认路由 |
| M4 字段来源/失败站点展示 | 1-2 | 详情页来源表 + 上次刮削面板 |
| M5 换源预览/字段覆盖 UI | 2-3 | raw 选择器 + reaggregate + 应用到影片 |
| M6 测试 | 1-2 | xUnit + 手工验收 |
| **MovieLibrary 小计** | **6.5-12** | 约 1.5-2.5 周 |
| **合计（完整）** | **15.5-28** | 约 3-5.5 周 |
| **MVP（S1-S4 + M1/M2/M4）** | **4-7** | 约 1-1.5 周：能选源、能看每字段来源、能看失败站；不做 raw 重聚合 |

**置信度：** 中等。sidecar 代码量小、路径清晰；主要不确定性在真实站点反爬、SiteConfig 子集、UI 交互复杂度。

**如果只做“最小换源”**：sidecar 已经支持 `sites`；MovieLibrary 只需在 `SidecarLookupAsync` 里把用户选择的 `sites` 拼到 query，并在详情页展示 `per_site` / `field_sources`。这部分约 3-5 人日，可以立即验证产品价值，再决定是否做字段级。

---

## 11. 验证记录

### 11.1 桩爬虫验证（amane v0.33.0）

| 验证 | 输入 | 输出 | 结论 |
|---|---|---|---|
| 字段优先级 | route `[a,b,c]`，title prefer `[c]`，title exclude `[b]` | title 链 `c -> a`，其他 `a -> b -> c` | prefer 前置、exclude 剔除、route 兜底 |
| 失败隔离 | a(title A)、b(rate_limited)、c(title C, plot C, thumbs) | title A / plot C / thumbs `[a,c]` / failed `[b]` / queried `[a,b,c]` | 不是串行换源；失败站不阻断其他字段 |
| 两段式中断 | plot 链 `[c,b]`，c deferred | 第一段后 plot 未定；第二段后 plot 来自 c | 链上未执行节点会中断字段，不会提前取 b |
| 黑名单 | title 拉黑 c | title A（来自 a），c 仍被请求 | 黑名单只影响取值，不减少请求 |
| 缺失爬虫 | route `[a,b]`，crawlers 只有 a | failed `[]`，queried `[a]`，raw `[a]` | 未安装/禁用站不记失败、不请求 |
| 全部缺失 | crawlers 为空 | failed `[]`，queried `[]`，raw `[]` | 无来源时无失败明细 |
| 多语言 | 站点 s 支持 zh_cn/jp | 节点 `s:zh_cn`、`s:jp` 都请求；field_sources 分别是 `s:zh_cn` / `s:jp` | site+lang 唯一节点 |
| raw-only 重聚合 | raw a/b，dummy crawlers，title prefer b | calls 0/0，title B（b），plot PA（a） | 0 网络重聚合可行 |

### 11.2 内容类型推断（amane v0.33.0）

```text
SSIS-001 → censored
HEYZO-1234 → uncensored
FC2-PPV-1234567 → fc2
300MIUM-123 → amateur
MD0165-1 → chinese
Vixen.23.01.15 → western
```

### 11.3 sidecar 代码审阅

- `sidecar/server.py`：GET/POST `/v1/metadata` 的 `sites` 解析、`/v1/health`、`/v1/image`。
- `sidecar/scrape_core.py`：`route_for_code`、`scrape_code`、`TimedCrawler`、`metadata_to_dict`、`scrape_actor`。
- `MovieLibrary/Api.Sidecar.cs`：`SidecarLookupAsync` 只传 `code`；`MapMetaAsync` 只取 `field_sources.title`；`per_site` 只用于错误信息。
- 远端 POC README 记录的真实网络结果（ABP-340 2.6s、MISM-459 4.5s 等）仅作参考，未在本沙箱复现。

### 11.4 未验证

- 真实外网抓取（DMM/JavDB/JavBus/Official/Uncensored/FC2 等）。
- Windows 实机 sidecar 启动、Python 3.15、curl_cffi、PyInstaller。
- MovieLibrary `da68f56` 的 C# 测试与端到端 UI。
- v0.33 升级到 sidecar 的实际导入/依赖/行为。

---

## 12. 关键证据索引

### 12.1 amane 配置与路由

| 主题 | 文件:行 |
|---|---|
| 默认路由表 | `src/amane/config/manager.py:73-124` |
| `ScrapingConfig` | `src/amane/config/manager.py:369-428` |
| `content_routes` docstring | `src/amane/config/manager.py:386-395` |
| `field_priority` docstring | `src/amane/config/manager.py:397-406` |
| `field_blacklist` docstring | `src/amane/config/manager.py:408-417` |
| 路由校验 | `src/amane/config/manager.py:430-463` |
| 旧 `default_priority` 迁移 | `src/amane/config/manager.py:500-522` |
| `NetworkConfig`（timeout/retries/rate） | `src/amane/config/manager.py:615-635` |
| `ActorScrapingConfig` | `src/amane/config/manager.py:812-843` |
| 路由文档 | `docs/dev/config.md:79-87` |
| 站点特性文档 | `docs/dev/content-routes.md:5-12` |

### 12.2 amane 聚合引擎

| 主题 | 文件:行 |
|---|---|
| 引擎总说明 | `src/amane/aggregate/engine.py:1-8` |
| `SCALAR_FIELDS` / `RAW_TO_DB_FIELD` | `src/amane/aggregate/engine.py:35-53` |
| `RULE_FIELD_KINDS` | `src/amane/aggregate/engine.py:59-67` |
| `compile_priority` | `src/amane/aggregate/engine.py:89-124` |
| `aggregate` | `src/amane/aggregate/engine.py:131-179` |
| `execute_graph` | `src/amane/aggregate/engine.py:200-249` |
| 缺失/禁用站跳过 | `src/amane/aggregate/engine.py:213-219` |
| `_fetch_phase` | `src/amane/aggregate/engine.py:252-268` |
| `_load_rules` / `pending_rule_names` | `src/amane/aggregate/engine.py:271-354` |
| `_resolve_scalars` | `src/amane/aggregate/engine.py:356-384` |
| `build_graph` | `src/amane/aggregate/engine.py:423-463` |
| `_find_best_node` | `src/amane/aggregate/engine.py:465-476` |
| `_fill_actor_genders` | `src/amane/aggregate/engine.py:504-516` |
| `_fill_scalar` / `_fill_resolved` | `src/amane/aggregate/engine.py:525-555` |
| `_assemble_url_fields` | `src/amane/aggregate/engine.py:557-581` |
| `_assemble_aggregate_fields` | `src/amane/aggregate/engine.py:583-609` |
| `_fetch_one` / 缓存 | `src/amane/aggregate/engine.py:622-664` |

### 12.3 amane Handler / API / DB

| 主题 | 文件:行 |
|---|---|
| `ScrapeHandler.handle` | `src/amane/handlers/scrape.py:70-243` |
| `compile_priority` 调用 | `src/amane/handlers/scrape.py:112-117` |
| `aggregate` 调用 | `src/amane/handlers/scrape.py:124-134` |
| 失败结果 | `src/amane/handlers/scrape.py:137-151` |
| `upsert_metadata` | `src/amane/handlers/scrape.py:187-212` |
| `CacheKind` | `src/amane/handlers/models.py:76-83` |
| `ScrapePayload` | `src/amane/handlers/models.py:103-108` |
| `ScrapeResult` | `src/amane/handlers/models.py:128-135` |
| `RescrapePayload` | `src/amane/handlers/models.py:403-435` |
| `ScrapeRequest` | `src/amane/api/models/tasks.py:160-169` |
| `ScrapeSubmission` | `src/amane/api/models/tasks.py:237-238` |
| `TaskSubmission` 联合 | `src/amane/api/models/tasks.py:284-299` |
| 批量刮削 | `src/amane/api/routes/metadata.py:270-294` |
| `merge-entries` | `src/amane/api/routes/metadata.py:319-345` |
| `merge` | `src/amane/api/routes/metadata.py:477-499` |
| `MetadataResponse` | `src/amane/api/models/metadata.py:82-87` |
| `MergeRequest` / `MergeEntries` | `src/amane/api/models/metadata.py:148-160` |
| `MetadataBatchScrapeRequest` | `src/amane/api/models/metadata.py:173-181` |
| 配置 PATCH | `src/amane/api/routes/config.py:16-41` |
| 配置 update/preview/persist | `src/amane/config/manager.py:985-1012` |
| 运行时 rebuild | `src/amane/app/runtime.py:379-389`、`:424-436` |
| `upsert_metadata` / `update_metadata` | `src/amane/db/repos/metadata.py:442-480`、`:505-566` |
| 锁过滤 | `src/amane/db/repos/metadata.py:137-168` |
| `WriteMode` | `src/amane/db/repo_types.py:467-475` |
| 分类规则解析 | `src/amane/db/facet_rules.py:158-188` |
| 图片物化 | `src/amane/media/pipeline.py:139-218` |

### 12.4 失败与观测

| 主题 | 文件:行 |
|---|---|
| `invoke_source` | `src/amane/observability/source.py:10-35` |
| `record_site_outcome` | `src/amane/observability/recorder.py:244-292` |
| `SiteOutcomeKind` / `Record` | `src/amane/observability/models.py:60-84` |
| `FailureReason` | `src/amane/net/errors.py:28-57` |
| 状态码映射 | `src/amane/net/errors.py:124-131` |
| `classify_request_error` | `src/amane/net/errors.py:173-191` |
| WebClient timeout/retry | `src/amane/net/http.py:217-250`、`:369-370`、`:411-418`、`:441-452` |

### 12.5 演员

| 主题 | 文件:行 |
|---|---|
| 演员配置 | `src/amane/config/manager.py:812-843` |
| 演员注册顺序 | `src/amane/crawlers/actor/__init__.py:19-25` |
| 性别裁站 | `src/amane/crawlers/actor/site_coverage.py:9-30` |
| 两段式 handler | `src/amane/handlers/actor_scrape.py:89-170` |
| `_fetch_site` | `src/amane/handlers/actor_scrape.py:227-262` |
| `merge_actor_metadata` | `src/amane/aggregate/actor.py:68-118` |
| `first_known_gender` | `src/amane/aggregate/actor.py:121-134` |
| 演员写回 | `src/amane/aggregate/actor.py:157-166` |

### 12.6 MovieLibrary v3 sidecar

| 主题 | 文件:行 |
|---|---|
| sidecar 端点说明 | `sidecar/server.py:1-10` |
| `/v1/health` | `sidecar/server.py:66-68` |
| `/v1/image` | `sidecar/server.py:69-84` |
| `sites` GET | `sidecar/server.py:92-93` |
| `sites` POST | `sidecar/server.py:118-119` |
| `route_for_code` | `sidecar/scrape_core.py:90-92` |
| `scrape_code` | `sidecar/scrape_core.py:132-161` |
| `compile_priority(route, {})` | `sidecar/scrape_core.py:145` |
| `metadata_to_dict` | `sidecar/scrape_core.py:100-129` |
| `TimedCrawler` | `sidecar/scrape_core.py:61-82` |
| `build_http` | `sidecar/scrape_core.py:85-87` |
| `scrape_actor` | `sidecar/scrape_core.py:170-232` |
| `fetch_image` | `sidecar/scrape_core.py:247-262` |
| `version.json` | `sidecar/version.json` |
| sidecar 后端配置/健康 | `MovieLibrary/Api.Sidecar.cs:11-63` |
| `MapMetaAsync` | `MovieLibrary/Api.Sidecar.cs:78-134` |
| 单源 `field_sources.title` | `MovieLibrary/Api.Sidecar.cs:88-91` |
| `SidecarLookupAsync` | `MovieLibrary/Api.Sidecar.cs:136-169` |
| 只传 `code` | `MovieLibrary/Api.Sidecar.cs:142` |
| `per_site` 仅错误信息 | `MovieLibrary/Api.Sidecar.cs:155-164` |
| `SidecarScrapeActorAsync` | `MovieLibrary/Api.Sidecar.cs:171-202` |
| `LookupAsync` | `MovieLibrary/Api.Scrape.cs:631` |
| sidecar 配置项 | `MovieLibrary/Api.Scrape.cs:35` |

### 12.7 版本对比

| 主题 | 证据 |
|---|---|
| v0.30 分类规则聚合期生效 | `CHANGELOG.md:61-73`（#856） |
| v0.31 评分十分制 | `CHANGELOG.md:46-59`（#892） |
| v0.33 ThePornDB | `CHANGELOG.md:3-10`（#919） |
| v0.29 `compile_priority` | `git show v0.29.0:src/amane/aggregate/engine.py:71` |
| v0.29 `_resolve_scalars` | `git show v0.29.0:src/amane/aggregate/engine.py:253-267` |
| v0.29 `_fill_actor_genders` | `git show v0.29.0:src/amane/aggregate/engine.py:389` |
| v0.33 `normalize_score` | `src/amane/aggregate/engine.py:597` |
| v0.33 `score_max` | `src/amane/crawlers/models.py:72-110` |
| v0.33 db import | `src/amane/aggregate/engine.py:22-24` |

---

## 13. 一句话建议

**不要为“换源”改 amane 的路由/优先级引擎；它已经足够。** 把 sidecar 现有的 `sites` 从“隐藏参数”升级为正式契约：补内容类型推断、站点校验、字段优先级、每站超时和无状态 raw 重聚合；MovieLibrary 侧补源选择、字段来源和失败站点重试。这样既保留 amane 的“全量并发 + 字段链取值”语义，又能在不污染全局配置的前提下实现“每次请求只刮指定源、失败可重试、按字段换源”。
