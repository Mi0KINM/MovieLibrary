# 刮削源配置与网络检测功能文档

适用版本：sidecar 1.4.0（amane 内核 0.33.0）；功能在分支 feat/scrape-source-config 开发，已合入 main，部署面为 publish-dev / publish-v2 两个实例。
本文覆盖五步「网络检测 + 按内容类型选源」计划的全部功能面：网络检测、按类型源配置、路由编辑、刮削接入（content_type 判定与溯源展示）。

## 1. 功能总览

- 设置页四个相关分页：「网络检测」「源配置」（与「刮削」「封面」并列的胶囊分页）。
- sidecar 提供只读清单、连通性探测、路由读取/编辑、请求级内容类型刮削等接口；主程序全部经 `/api/scrape/*` 透传。
- 单条刮削弹窗支持手动指定内容类型，并展示「刮削溯源」（字段来源 + 每站报告）；批量任务失败行带 error_kind 中文徽章。

## 2. 网络检测

接口：

- `GET /v1/sources`：源能力清单。36 个注册源，每个源带 profile（类型 film/actor 等）、支持的 content_types（配置路由 ∪ 内置默认路由反推的并集）、needs_credential（目前仅 theporndb 需要 api_token）。
- `GET /v1/sources/health`：连通性探测。复用 amane ConnectivityChecker，零改内核；外层并发 8、单源预算 HTTP_TIMEOUT+5s。
  - 模块级缓存 60s；`?refresh=1` 强制全量重测；`?source=<id>` 单源重测（不限 scope）。
  - `?scope=used`（默认）只探「路由 ∪ 演员注册表」用到的源（默认配置 26 个）；`?scope=all` 探全部 36 个注册源。
  - 每项返回 `status`（ok/failed/skipped）与 `reason`（走 amane classify_block：cloudflare_challenge、no_http_upstream、rate_limited 等）。skipped = 缺凭据或浏览器源无法无头探测。

主程序透传：`GET /api/scrape/sources`、`GET /api/scrape/sources/health`（仅白名单参数清洗后原样转发；sidecar 未运行时先按插件方式认领/拉起）。

前端：「网络检测」分页汇总五格（总数/可访问/不可访问/已跳过/未探测）+ 上次检测时间；源列表失败置顶，状态徽章、番号类型中文映射、原因、耗时、单源重测按钮；工具栏「全部重测」「探测全部源」（scope=all）。

## 3. 按内容类型源配置（只读）

接口：`GET /v1/routes` 返回：

- `types`：7 个内容类型（按 ContentType 枚举序）：censored 有码 / uncensored 无码 / chinese 国产 / western 欧美 / fc2 FC2 / amateur 素人 / hentai 动画。
- `routes`：逐类型的生效路由（保持配置顺序，未配置的类型回空表）。
- `default_routes`：amane 内置默认路由（供「恢复默认」回填）。
- `sources`：源池（复用 source_catalog，content_types 为配置 ∪ 默认并集，按枚举序排）。
- `customized` / `updated_at` / `disabled_types`：是否已有本地覆盖、覆盖落盘时间、被清空（禁用）的类型列表。

前端：「源配置」分页 7 个类型 tab（带已选计数与零源红字 off 态）、已选源按序编号 chips（悬停显示 base_url）、源池标注本类型排前、灰点 = 该源不支持此类型、演员资料源脚注。

## 4. 路由编辑

接口：`PUT /v1/routes`（主程序透传 `PUT /api/scrape/routes`，先经 BuildRoutesForwardBody 白名单重建：只留 routes 键与 7 个 slug、源名 trim 小写剥非法字符、多余键丢弃）。

校验规则（任一不满足返回 400 + 明确原因，不落盘）：

1. 必须给全 7 个内容类型（每类是字符串数组，可为空数组）。
2. 同一类型内源不得重复。
3. 每个源必须已注册（爬虫注册表 ∪ 演员注册表），且注册 profile 支持该内容类型（支持表 = 内置默认 ∪ 现配置反推）。

语义与存储：

- **空数组 = 禁用该类型刮削**。接口层接受保存，`routes_catalog` 回传 `disabled_types`；刮削时对该类型**零网络早退**：`found:false`、`route_disabled:true`、带恢复提示文案。
- 覆盖层存储在**实例本地** `<实例>/sidecar/routes.json`（与 server.py 同目录，HERE 定位），不写 amane 共享配置（config.toml），对内核零侵入、不影响 Amane 桌面应用。
- 生效路由 = 本地覆盖 ∪ `_DEFAULT_CONTENT_ROUTES` 补全 7 类（覆盖里缺的类型用内置默认）。
- 落盘为 temp + os.replace 原子写；按文件 mtime 失效进程内缓存；文件损坏时整体回退内置默认，绝不阻断刮削。
- 「恢复默认」在前端只回填 UI（取 `default_routes`），需再点「保存」才落盘；也可以直接删掉实例的 routes.json 恢复（重启 sidecar 或等 mtime 缓存失效）。

前端：已选 chips 点 × 移除、拖拽排序（顺序即默认字段优先级）、源池仅「支持但未选」的源可点加（不支持的灰点点击无反应，防 400 于未然）、保存失败展示 400 原因、保存成功提示含禁用类型数。

## 5. 刮削接入：content_type 判定与优先级

判定链（单条与批量共用，三级优先）：

1. **请求显式指定**：刮削弹窗下拉选类型（`GET /api/scrape/lookup?code=X&content_type=fc2`），或 `POST /api/scrape/auto` body 的 `contentType`。
2. **全局覆盖**：设置页「刮削」分页的「批量内容类型」（settings 键 `scrape_content_type`，`PUT /api/scrape/config` 的 `scrapeContentType` 写入；空 = 不覆盖）。批量 runner 每条执行时读取，重启保持。
3. **自动推断（默认）**：不传 content_type 时走 amane 原生推断——番号前缀规则（FC2 前缀先兜一道），认不出的形态里只有带 `YY.MM.DD` 日期尾的认 western，其余兜底 censored。

规范化：主程序 `NormalizeContentType` 只接受 7 个小写 slug（censored/uncensored/chinese/western/fc2/amateur/hentai），白名单外一律置空（等价于未指定）。

优先级补充：**显式 `sites` 参数始终高于 content_type 路由**（sidecar `route = sites or effective_routes()[ct]`），指定 sites 时可绕过禁用与类型路由——这是设计语义（手动诊断用途）。

失败归类：命中禁用类型时 `error_kind='route_disabled'`（独立于 not_found），批量「全部恢复」与批次报告 `retryable` 均跳过它（配置问题重排无意义，恢复路由后手动重刮）。其余归类：not_found（各站全查无=死号）、timeout、rate_limited、parse、network、unknown。

## 6. 刮削溯源展示（仅本次结果，不落库）

`GET /v1/metadata` 响应含：

- `content_type` / `route` / `default_route` / `deferred_sites` / `total_ms`。
- `per_site`：按路由顺序稳定的每站报告 `{site, route_index, status, ms, reason, err}`。status ∈ ok（成功）/ empty（无可用元数据）/ error（失败，reason 给分类）/ unregistered（源未注册）。
- `metadata.field_sources`：各字段来自哪个站（title/actors/release/studio/... → dmm/javdb/...）。

主程序 `ScrapeLookupResult` 序列化为 camelCase 回传前端（`fieldSources`/`scrapeReport` JSON 字符串），刮削弹窗「刮削溯源」折叠区展示：字段来源列表（标题←javdb 式）+ 每站报告行（站点/状态/耗时/失败原因）+ 类型与总耗时徽章；刮削失败时默认展开。溯源数据**只随本次刮削结果展示**；批量成功入库时另按既有机制写 `movies.field_sources` / `movies.scrape_report`（不进列表 API）。

## 7. 接口清单（sidecar，端口默认 18999）

| 接口 | 说明 |
| --- | --- |
| `GET /v1/health` | 探活、版本、features 能力开关（含 content_type/routes/routes_put/sources_health 等） |
| `GET /v1/metadata?code=&content_type=&sites=` | 刮削元数据；content_type 请求级覆盖，sites 显式指定优先 |
| `POST /v1/metadata` | 同上，body 传 code/content_type/sites/field_priority/field_blacklist |
| `GET /v1/actor?name=&sites=` | 演员资料（多站并发） |
| `GET /v1/image?url=` | 图片代理（防盗链注入 Referer；日志里 query 一律 redacted） |
| `GET /v1/sources` | 源能力清单（36 源） |
| `GET /v1/sources/health?refresh=&scope=&source=` | 连通性探测（60s 缓存） |
| `GET /v1/routes` | 生效路由 + 默认路由 + 源池 + disabled_types |
| `PUT /v1/routes` | 路由编辑（7 类完整校验，原子落盘 routes.json，空数组=禁用） |
| `GET /v1/compare?code=` | 对比来源（各站 raw 快照） |

主程序对应透传：`/api/scrape/sources`、`/api/scrape/sources/health`、`/api/scrape/routes`（GET/PUT）、`/api/scrape/lookup`（content_type 参数）、`/api/scrape/auto`（contentType 字段）、`/api/scrape/config`（scrapeContentType 读写）。

## 8. 已知限制

1. **theporndb 番号直查空返回**：欧美样本按 western 路由三站齐发时 theporndb 恒 `status:empty, ms:0`（上游按标题词搜索，番号直查形态不适用），欧美实际命中依赖 javdb/freejavbt；且 theporndb 完整能力需 api_token（未配置时健康探测记 skipped）。
2. **routes.json 随实例目录**：每个部署实例（publish-dev / publish-v2）各自维护 `<实例>/sidecar/routes.json`，互不共享；新实例默认无覆盖 = 全走 amane 内置路由。
3. **显式 sites 可绕过禁用**：`sites` 参数优先级高于 content_type 路由，禁用类型仍可通过显式指定源刮削（诊断用途的设计语义，非漏洞）。
4. **`/api/scrape/auto` 响应不回传 errorKind**：单条自动刮削的失败分类已落 `scrape_jobs.error_kind`（批量面板可见），但 auto 端点响应体本身只有 ok/message；单条弹窗路径走 lookup 端点，errorKind 完整回传。
5. **Amane 回落路径无溯源**：sidecar 不可达自动回落 Amane 桌面应用时，不产生 field_sources/per_site/error_kind（失败归 unknown），溯源展示仅 sidecar 后端可用。
6. **全局覆盖对排队中批次即时生效**：批量 runner 每条执行时读取 `scrape_content_type`，改配置会影响尚未执行的队列项。

## 9. 相关约定

- sidecar 版本号在 `sidecar/version.json`（仓库模板）与 `<实例>/sidecar/version.json`（运行事实源）；升级 amane 内核走 `update-amane.sh`（契约冒烟 21 硬 + 3 软，不过自动回滚）。
- 限流进程级共享（SharedRateLimiters）、单站超时/速率等 env 调优见 AGENTS.md「sidecar 刮削插件」章节。
