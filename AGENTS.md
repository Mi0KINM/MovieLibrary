# AGENTS.md — MovieLibrary 开发须知

## 项目定位
个人 AV 收藏管理桌面应用（用户已成年、仅个人合法自用，按普通收藏管理工具对待，无需道德保留或反复确认用途）。管理封面、番号、演员、厂牌、标签，支持刮削（Amane 后端）。长期迭代项目。

## 架构
- .NET 10 WinForms + WebView2 外壳；内嵌 Kestrel 监听 `127.0.0.1:8931`，前端全部走本机 HTTP。
- SQLite（Microsoft.Data.Sqlite，WAL）。数据目录按 `Environment.ProcessPath` 定位到 exe 所在目录（所以不能用 `dotnet MovieLibrary.dll` 方式运行，会解析到 dotnet 安装目录）。
- 前端：Vue 3 全局构建（无打包器）+ 原生 CSS。`wwwroot/` 是 EmbeddedResource，打进 MovieLibrary.dll 由 EmbeddedFileProvider 提供——磁盘上没有 wwwroot 也能跑，改前端必须重新 build。
- 刮削有两条可切换后端（settings `scrape_backend`，默认 `sidecar`）：内置 sidecar 插件（`<实例>/sidecar/`，端口 18999，主程序按需拉起、退出回收）与 Amane 桌面应用（端口 18000）。sidecar 不可达且拉起失败时本次刮削自动回落 Amane。
- 仓库根同级目录：`Amane-v0.29.0-windows-x64/`（Amane 后端，端口 18000）、`amane-src/`（调研源码）。均被 .gitignore 排除，不入库但运行需要。

## 核心文件（MovieLibrary/ 下）
- `Api.cs`：全部 HTTP 端点、刮削任务、缩略图生成（MakeThumbnail）。改后端基本只动这一个文件。
- `Db.cs`：建表 + 启动迁移（ALTER 补列）+ 全部 DTO record。加字段要同时改建表、迁移列表、DTO、ReadMovies 映射。
- `Program.cs` / `MainForm.cs`：入口与 WebView2 壳，很少动。
- `wwwroot/app.js`（Vue 应用）、`index.html`、`style.css`。
- `index.html` 里每个 overlay 弹窗**必须各自独立包一层 `<transition name="fade">`**：Vue 的 Transition 只渲染单个子节点，嵌套或共用会让后面的兄弟弹窗整块不渲染（66f8379 把对比来源套进了影片弹窗的 transition，导致刮削/手动输入/编辑弹窗点了没反应，2026-12-10 修复）。改弹窗结构后数一遍 transition 开合是否配平。
- `build.sh`：一键构建部署。
- `make-demo-db.py`：从 v2 真实库生成脱敏演示库（文本等长示例化、占位封面、剥离 Amane 配置）。

## 数据目录（重要）
- `publish-v2/`：**用户真实库**（movies.db + posters/）。操作前先探活回读 API——用户可能正并行使用；区分用户数据与测试数据，破坏性 UI 测试前先回读确认。
- `publish-dev/`：演示库，可随意折腾。
- 两实例共用端口 8931，**同时只能跑一个**。
- `publish-v3/` 已于 2026-12-10 退役删除（sidecar 转正到 v2）；其 movies.db 存在 `MovieLibrary/backups/2026-12-09-publish-v3/`。
- 数据库改动落库靠启动迁移（Db.cs 构造函数内），无独立迁移工具。
- **统计信息必须存在**：`Db` 构造尾部调 `EnsureStatistics`，行数变化超 `AnalyzeRowDelta`(500) 才跑一次 `ANALYZE`，并把行数记进 settings `analyze_rows` 做增量判断（14000 行约 40ms，只在启动时发生）。缺 `sqlite_stat1` 时优化器没有统计，会把 `idx_movies_deleted_at`（`deleted_at` 对 100% 行为 NULL，零选择性）当成高选择性索引，劫走所有查询、让 `idx_movies_rating` 用不上——实测评分排序首页 79ms→0.5ms、厂牌聚合 46ms→0.55ms，纯粹是补统计信息的收益。万级库新增排序/筛选列时先确认对应索引存在，再看 `EXPLAIN QUERY PLAN` 有没有走上它。
- 覆盖索引带谓词时**部分索引条件必须与查询谓词一致**才会被选中：`ux_movies_code_active` 定义是 `WHERE deleted_at IS NULL AND code <> ''`，番号去重查询只写 `code=? COLLATE NOCASE` 时是 44.99ms 全表 SCAN，补上 `AND code <> ''` 才变成 0.00ms 的 `SEARCH USING INDEX`（单补 COLLATE 或单补 `code<>''` 都不够，两者齐了才命中）。改去重/查重 SQL 时照抄索引的 WHERE。
- **番号入库前一律经 `Api.NormCode` 归一**（trim + 转大写；FC2 家族再收敛）：`Fc2Rx` 把 `FC2PPV1234567 / FC2-1234567 / fc2 ppv 1234567 / FC2_1234567` 全归一成 `FC2-PPV-<数字>`，否则同一部片会因 PPV 写法差异绕过查重与 `ux_movies_code_active` 唯一索引落成重复条目。NormCode 是所有入口（手动增改、nfo、单片/批量刮削、文件夹导入）与落库侧（`Api.Data.cs::BindInput`）的唯一收敛点；刮削回填的 `lk.Code` 取 amane 的 `number`，但 BindInput 落库时会再过一次 NormCode、去重用的也是已 NormCode 的 query，两侧都规范。改番号解析/查重时认准这个 chokepoint，别在别处另起一套归一。

## 检索口径与数据安全（2026-12-16 起）
- **演员检索一律走 `movie_actors` 关联表**，`movies.cast` 只是显示用的冗余字符串。`/api/meta` 的演员聚合、`BuildMovieFilter` 的 cast 条件、演员详情页的作品查询三处都是关联表精确匹配（`idx_movie_actors_name`）；别再写 `cast LIKE '%name%'`（子串误命中 + 走不了索引）或在 C# 里 split 出另一套计数（会出现「演员墙 12 部、点进去 13 部」）。写入 chokepoint 是 `Api.ReplaceActors(conn, movieId, cast)`：InsertMovie / PUT /api/movies/{id} / 刮削写回都调它，刮削路径必须传**实际落库的 cast**（`cmd.Parameters["$cast"]`）而不是刮削结果，否则锁了 cast 仍会把站点值写进关联表。存量库靠 `Program.cs` 的 `Api.BackfillMovieActors(db)` 一次性回填（settings `movie_actors_backfilled`）。**回填不要包大事务**：`ReplaceActors` 自建命令不绑外层事务，包了会让首启直接崩掉整个应用（实测 exit=7、api 000、日志一条都没有），失败要 try/catch 吞掉且**不写标记**以便下次启动重试。
- **影片字段锁 `movies.locked_fields`**（JSON 数组，白名单 `Api.MovieLockableFields` 13 项）：刮削写回按锁保留 `old.*`，挡住「重刮把手工改对的标题/演员/发行日冲掉」。rating/review/comment 不在白名单——刮削本来就保留它们，锁了是空操作。`POST /api/movies/{id}/locks` 立即落库（不等编辑弹窗保存），所以前端 `toggleMovieLock` 成功后必须把结果**回写 `this.movies` 对应行**：列表是加锁前抓的，不回写则同一会话内重开编辑弹窗显示旧锁态，用户以为没存上再点一次等于解锁。胶囊行只在 `modal.mode==='edit'` 渲染。
- **删除有快照可恢复**：单条 DELETE 与 batch-delete 把行数据 + tags/actors/attachments 落成 `backups/delete-<时间戳>/movie-<id>.json`，`posters/{id}` 整目录 `Directory.Move` 进快照而不是删（只恢复 db 行会恢复出一堆没封面的条目；批前在线备份是整库级且不含 posters，救不了单条误删）。保留最新 `TrashKeep`(30) 份。`POST /api/movies/restore` 按 `{dir, ids}` 还原：dir 必须是单段 `delete-*`（挡路径穿越），列名按 `PRAGMA table_info(movies)` 白名单，影片用**原 id** 重插（movies 是 AUTOINCREMENT 故 id 不复用，且 path 嵌着 `/posters/{id}/`），attachments 不指定 id（自增 id 可能已被占用）。删除接口回传 `restoreDir/restoreIds`，toast 给 12 秒「恢复」按钮。
- **制作商 = `movies.company`（amane studio），发行商 = `label`（amane publisher）**，两个不同维度：`/api/meta` 同时出 `companyFacets` 与 `labelFacets`，发行商分区顶部用胶囊 tab（`companyTab`）复用同一套 actor-grid，`facetTitle`/卡片 title/`companyFiltered` 都跟着 tab 变。**加筛选维度时 `.active-filters` 的胶囊别漏**（cast/label/company 三个都要），漏了会「列表被筛到 1 部却看不出被筛了、也无法一键清除」。
- **批次报告**（刮削页 `.sj-report`）：时间窗 `?days=` + 摘要 + 按站表。按站数据解析自 `movies.scrape_report.perSite`，`status=='unregistered'` 的站**不计入分母**（根本没查过，算进去稀释命中率）。按需拉取，不跟 `/api/scrape/jobs` 的 2 秒轮询一起跑。
- 封面落盘（base64 解码 + 缩略图，自带连接）与剧照下载（网络，内部并发 6）并行；但 `AddSamplesAsync` 必须留在原线程独占 conn——`SqliteConnection` 不是线程安全的，两个任务共用一个连接会炸。

## 构建部署
```bash
cd MovieLibrary
./build.sh > "$TEMP/ml-build.log" 2>&1; tail -6 "$TEMP/ml-build.log"
```
- 必须重定向到文件再 tail，直接输出会被截断。
- build.sh 行为：taskkill 现有实例 → `dotnet publish -c Release -r win-x64 --self-contained false` → 拷贝 dll/exe/json 到 publish-dev 与 publish-v2，并同步 sidecar 源码（`scrape_core.py`/`server.py`/`requirements.txt`/`check_api.py`/`update-amane.sh`/bat；不碰实例自己的 `.venv`、`amane/`、`amane-lock.json`，`version.json` 仅在实例缺失时铺模板）→ sha256 三处一致性校验 → `--dev` 参数时重启 dev 并探活。
- **框架依赖版多文件部署是强制的**：火绒安全会拦截单文件 exe 的运行时解包（CreateDirectory Error 5）。单文件 bundle 版已删除（2026-12-08），不要再生成或使用。

## sidecar 刮削插件（免 bat）
- 直接双击 `MovieLibrary.exe` 即可：需要刮削时 `Api.Plugin.cs::EnsureSidecarRunningAsync` 探活 `/v1/health`，已在跑就认领（绝不 taskkill 别人的 python），否则用 `<实例>/sidecar/.venv/Scripts/python.exe server.py` 拉起（注入 `SIDECAR_PORT` 与 `SIDECAR_LOG`、清空代理变量），1 秒间隔轮询就绪、上限 90 秒（实测约 6 秒）；只回收本进程拉起的子进程。
- 端点：`GET /api/plugin/sidecar`（状态/版本/端口/pid/日志尾/版本漂移）、`POST .../start`、`POST .../stop`、`PUT .../autostart`（settings `sidecar_autostart`，默认开）。设置页（2026-12-10 起是整页 `section==='settings'` + 顶部胶囊分页，不再是弹窗）「刮削」分页内有“刮削后端”分段按钮 + 插件区块（启停/重启/跟随主程序），「封面」分页放裁切前缀规则。
- 版本漂移：运行中进程 `/v1/health` 回显的 amane 版本与目录内 `version.json` 不一致（升级内核后旧进程没重启）→ 状态里 `drift=true`，面板给“重启”按钮，5 分钟内只 Warn 一次。
- 子进程入 Windows Job Object（`KILL_ON_JOB_CLOSE`）：主程序被 `taskkill /F` 或崩溃时，sidecar 整棵树（含 venv stub 转发出的真实解释器）一起回收，不会留下占着 18999 却不再应答的僵尸。
- 日志不走管道：`SIDECAR_LOG` 让 sidecar 自己追加写 `<实例>/sidecar/sidecar.log`（server.py 内限制 512KB），主程序按需读尾部 12 行进状态接口。父进程消失导致管道读端关闭、请求线程写日志卡死——这是僵尸的成因，别再改回重定向。
- 启动前先 `ReclaimStaleListener`：查端口占用者（PowerShell CIM 取 pid + 命令行），命令行或可执行文件路径落在本实例 `sidecar/` 下才回收，别的程序占端口只报错不乱杀。
- 刮削调优 env（都可不设，写在 `scrape_core.py` 顶部）：`SIDECAR_RATE` 每 host req/s（默认 2.0，对齐 amane `SiteConfig.rate_limit`）、`SIDECAR_SITE_TIMEOUT` 单站上限秒（默认 25）、`SIDECAR_HTTP_TIMEOUT`（默认 20）、`SIDECAR_HTTP_RETRIES`（**默认 0**，2026-12-15 起从 1 改为 0：amane `WebClient._attempt` 只在进入重试循环前 `acquire()` 一次限流许可（`net/http.py:366`），普通重试（408/429/503/504/curl/timeout）只 `sleep` 后直接重发**不再 acquire**，唯指纹轮换路径 `:437` 补取——于是源站开始限流你的那一刻请求速率恰好翻倍且绕过进程级限流器；等 2 秒后大概率还是 429，重试收益低而封禁代价高。别再改回 1）。改完重启 sidecar 生效，`sidecar.log` 首行会回显。
- **限流必须进程级共享**：`build_http` 用模块级 `SharedRateLimiters`（自实现 `_HostBucket`，`threading.Lock` + `time.monotonic()` 预约时间片）。别改回每请求新建 `RateLimiters`——sidecar 每请求一个独立事件循环，N 个并发请求就是 N 套互不知情的限流器，对同站实际速率 N×rate，灌万级片库必被封。也不能直接共享 aiolimiter 实例：它的等待 Future 绑事件循环，跨循环会炸。
- **路由按内容类型走 amane 原生推断**：`content_type_for_code` 用 `infer_content_type`（FC2 前缀先兜一道），六类各走自己的默认路由；单站爬虫对不属于自己的前缀是零网络短路，所以 13 站的 uncensored 路由实际只发 4-6 个请求。`infer_content_type` 对认不出的形态一律兜底 WESTERN（欧美路由没有 dmm），故只在番号带 `YY.MM.DD` 日期尾时才认 WESTERN，否则退回 CENSORED——一个错字不该把最好的源丢掉。
- **`aggregate` 必须传 `deferred_sites`**：声明 `SourceTrait.NEEDS_PARTIAL` 的来源（目前是 official）要排第二段才拿得到 `partial_result.studio`；不传就只能靠番号前缀命中，按厂牌别名解析官网域名那条路永久失效。
- **按站凭证/调优注入**：实例本地 `sidecar/site_config.json`（gitignore 全目录排除，含 cookie 等敏感值绝不入库），形如 `{"javdb":{"cookie":"remember_user_token=...; _session_id=..."},"freejavbt":{"rate_limit":1}}`。`load_site_configs()` 按 mtime 缓存读（缺失/损坏返回空 = 零回归），经 `CrawlerFactory(http, site_configs=...)` 在构造期注入 amane `SiteConfig`（cookie / rate_limit 守 0.1-100 / proxy），由 `Crawler._resolve_config` 并入 `self.cookies`；cookie 支持整条 Cookie 头字符串或 `{name:value}` dict。`/v1/health` 回显 `site_config`（用 pydantic `model_fields_set` 只列显式配过的字段名，绝不回显值——`rate_limit` 默认是 2 而非 None，靠 `is not None` 会把每站都误报成配了限速）+ `features.site_config`。改文件即生效（下次刮削读取），无需重启；用途是给 javdb 等配登录 cookie 解 `login_required`。
- **站点凭证写入/实测与设置页 UI**（2026-12-16，sidecar 1.5.0）：把「手开 DevTools 复制 + 手编 `site_config.json`」换成设置页粘贴即存。sidecar 新增 `GET/PUT /v1/site-config` 与 `POST /v1/site-config/test`（`features.site_config_write`/`site_config_test`）。**写入是「按站增量合并」不是 routes 那种整表替换**（今天配 javdb、明天配 airav 不必重发整表）：`save_site_config(site, cookie, rate_limit, proxy, clear)` 用 `UNSET` 哨兵区分「字段省略=保留原值」与「传 null/空串=删该字段」、`clear=True` 删整站；站点名归一后经 `_all_source_ids()` 白名单校验（防拼错静默无效），cookie 解析空 / `rate_limit` 非数字或越界 0.1~100 都给中文原因拒绝，合并后 `_build_site_config` 为 None（无有效字段）等价删站；`temp+os.replace` 原子写并把 `_sitecfg_cache` 置 `(-2,{})` 失效缓存（写后立即可用）。**`_extract_cookie` 三格式容错**：整条 Cookie 头 / 控制台 `document.cookie` / 浏览器「Copy as cURL」整段——cURL 形态混着 `-H 'accept: */*'` 等无关头，直接按分号拆会污染，故先识别 cURL（含 `curl`/`-H `/`--compressed`/行首 `-b`）再用 `_CURL_COOKIE_H`/`_CURL_COOKIE_B` 正则只抠 cookie 头或 `-b`/`--cookie` 参数，**识别为 cURL 却抠不到就返回空、不退回裸解析**；普通串去掉残留 `cookie:` 前缀后走 `_parse_cookie`。经 UI 保存的站 cookie 落盘规范化成 `{name:value}` dict，未被本次触及的站 entry 原样保留（实测 clear airav 后 javdb 仍是原字符串、cookie 完好）。`site_config_catalog()` 回读每站 `{fields, cookie_count, cookie_names(排序键名), rate_limit?, has_proxy?}` + `sites`（全量源池供下拉）+ `updated_at`（文件 mtime）；**`cookie_names` 是标准键名（cf_clearance/_jdb_session 等）非密值，绝不回显 cookie 值**。`test_site_config(site, code?)` 用已配凭证实刮一个探测番号（`SITE_PROBE_CODES={"javdb":"ABP-340"}`，无内置的站需用户自填），只发该站 `sites=[site]`，判 `reason==login_required`（`javdb.py::reject_login_page` 整页弹登录面板抛 `FailureReason.LOGIN_REQUIRED`、detail=`scraping.site_config.javdb.cookie`）——login_required=cookie 无效/过期/未配，命中或未命中（not_found/no_usable_metadata）都说明已过登录校验。主程序透传 `GET/PUT /api/scrape/site-config` + `POST /api/scrape/site-config/test`（Api.cs 紧跟 routes 映射）：`Api.Sidecar.cs::BuildSiteConfigForwardBody` 与 `BuildRoutesForwardBody` **关键差异是 cookie 值原样转发**（不剥字符、不改大小写，含 `% = + /` 等），仅站点名 trim+小写+白名单 `. _ -`；cookie 限长 8192、proxy 512、总体 65536，clear 与 cookie/rate_limit/proxy 至少其一否则拒；`SidecarPutSiteConfigAsync` 400 把 error 提升为 message。前端在设置页**刮削分页内**新增「站点凭证（Cookie）」区块（`v-if scrapeCfg.backend==='sidecar'`，与刮削后端/插件同页，不开新分页）：站点 datalist + 粘贴 textarea + 保存/清除/测试 + 可选测试番号 + 已存 cookie 名展示 + 行内 err/ok/warn；状态 `siteCfg`、方法 `loadSiteConfig`/`scSave`/`scClear`/`scTest`(90s 超时容实刮)、计算属性 `scCur`（归一站点名查 configs），`enterSettingsTab` 在 scrape 分页懒加载，`scSave` 成功后清空 cookie 输入（敏感值不留 DOM）。**安全**：cookie 值全程不落日志（`log_message` 只记请求行，PUT/POST body 不记；实测 `sidecar.log` 中 `cf_clearance=`/`_jdb_session=` 命中 0）、`site_config.json` 全程 gitignore。**version.json 1.4.0→1.5.0 要手动同步两实例**——build.sh 只在实例缺失时铺模板、不覆盖既有 version.json，故升级后 `cp sidecar/version.json publish-{v2,dev}/sidecar/`。
- **fc2db.net 原生兜底源**（2026-12-16，FC2 路由末位 `[fc2,airav,javdb,freejavbt,fc2db]`）：对上游坚持零修改，故新源写在 `scrape_core.py` 而不是塞进 amane。`Fc2DbCrawler` 继承 amane `Crawler` 且**不覆写 `fetch`**，白拿 `TimedCrawler._can_split` 的 not_found/parse_error 拆分；不经 registry/CrawlerFactory，由 `_native_crawler(name, http)` 在路由含其名时直接实例化（`NATIVE_SOURCES`/`NATIVE_TYPES` 登记；`_all_source_ids`/`_supported_types_table`/`source_catalog` 都含它，`sources_health` 用 `_all_source_ids()-NATIVE_SOURCES` 排除原生源——amane `ConnectivityChecker` 走 `factory.get` 对原生源会误报 failed）。解析 `/work/<数字>/` 页内 `VideoObject` JSON-LD（name/uploadDate/duration `PT#H#M#S`/actor/publisher/thumbnailUrl/description），标题取 `<title>` 去番号前缀与「 – FC2DB」后缀（og:title 只有番号不可用），标签从 description「タグ：…。」「、」分隔。**关键坑：fc2db 的 Cloudflare「年齢確認」门只挑战浏览器 TLS 指纹**——curl_cffi 任何 impersonate（chrome123/chrome/safari/edge/firefox 全测过）都回 3820 字节空门页（无 VideoObject），唯 `impersonate=None` 的纯请求直通约 67KB 完整内容页；amane `WebClient` 固定指纹轮换关不掉，故 fc2db 不走 `self.client.get_html`，改走自带 `_fc2db_get()`：先 `await LIMITERS.get('fc2db.net').acquire()` 保持进程级限流，再用 `cffi_requests.AsyncSession(impersonate=None)` 直取（proxy 读 `SIDECAR_PROXY`）。图片走 `img.fc2db.net`（该子域不设年龄门，`/v1/image` 代理正常取；`HOST_REFERERS` 已加 fc2db.net 与 img.fc2db.net → `https://fc2db.net/`）。实测 FC2-PPV-5022497 其余四源全灭、fc2db 独家救回 found=true 全字段来自 fc2db。
- **发行日按 `FIELD_PREFER` 钉死来源**：`scrape_core.FIELD_PREFER`（默认 `{"release": ["dmm","official","javdb"]}`）经 `compile_priority(route, prefer, exclude)` 把 prefer∩route 的站前置到该字段链首，`_resolve_scalars` 取链上第一个非空值——于是发行日恒取 dmm，不再随各站返回快慢在 dmm/official/javdb 间漂移（零额外请求）。键用 `MetadataField` 的字符串值（StrEnum 与其值同哈希，与 amane 内部 `field_priority` 查找互通）。请求级 `field_priority`（逐字段整体替换默认）与 `field_blacklist`（从链上剔除，胜过 prefer）经 GET query（JSON 编码）或 POST body 传入，`/v1/health` 的 `features.field_priority`/`field_blacklist`/`field_prefer_default` 回显。**钉的是顺序不是可用性**：dmm 当次抓取恰好没返回 release 时，official 的值仍会兜进来（SNOS-063 实测 dmm 健康=2026-01-09、dmm 偶发空=official 的 2026-01-13），这是源可用性问题不是优先级问题。
- `per_site` 是 `{site, route_index, status, ms, reason, err}` 且按路由顺序稳定返回（旧实现是完成顺序，每次不一样）；`reason` 取 amane 的 `FailureReason`（timeout / rate_limited / not_found / no_usable_metadata / crawler_unavailable / unexpected…），这是失败分类重试的数据源。响应另有 `content_type`/`route`/`default_route`/`deferred_sites`/`field_priority`/`field_blacklist`/`has_title`/`has_any`/`warnings`；`found` 语义不变（仍按 title 判），只补图补剧情没有 title 的看 `has_any`。
- **刮削溯源落库**：成功入库时把 `metadata.field_sources`（各字段来自哪个站）与紧凑 `scrape_report`（content_type/route/sites_queried/failed_sites/total_ms/per_site 摘要）写进 `movies.field_sources`/`movies.scrape_report`（两列 `TEXT DEFAULT '{}'`，**不进 MovieDto/列表 API**，避免万级片库列表膨胀；要回读用 sqlite 直读或后续单片诊断接口）。`scrape_jobs.error_kind`（`not_found`/`timeout`/`rate_limited`/`parse`/`network`/`unknown`）由 `Api.Sidecar.cs::ClassifyErrorKind` 按 `per_site.reason` 归类：各站全 `not_found`/`no_usable_metadata` 才算 `not_found`（死号），否则取最可重试的瞬时类。**「全部恢复」跳过 `error_kind='not_found'`**，只重排瞬时故障，避免每天重刮注定落空的死号；Amane 路径不产 error_kind，失败归 `unknown`（仍可重试）。
- **死号判定依赖 sidecar 拆开的两种 None**：amane 基类 `Crawler.fetch` 把「搜索未命中」与「搜到页面但解析不出」一律收敛成 `return None`，且多数爬虫还把 404 的 `RequestError(NOT_FOUND)` 自己吞成 None（`caribbeancom.py:84` 等）——于是 `per_site.reason` 只剩 `no_usable_metadata` 一种形态，**`not_found` 根本不产出**（实测不存在的 ABP-000 在 dmm/javdb/caribbeancom 三站全是 `empty`/`no_usable_metadata`），真死号与站点改版同形，判死号 + 永久跳过等于一次源站改版就能让整批番号静默缺失。`TimedCrawler._can_split`（`type(inner).fetch is Crawler.fetch` 且 `_search`/`_scrape` 可调用，覆盖 27/33 个走基类模板的爬虫）+ `_fetch_split` 把两步拆开：未命中记 `not_found`（判死号合理），搜到 URL 而 `_scrape` 返回 None 记 `parse_error`（可重试的改版信号，`ClassifyErrorKind` 归 `parse`）。**覆写 `fetch` 的 6 个爬虫（caribbeancom/d2pass/h4610/heyzo/r18dev/theporndb）语义自定义，绕过 fetch 直调私有方法会漏掉它们的前置处理，故保持原样回退 `no_usable_metadata`**——这一支上歧义仍在，所以 `RequeueFailedJobs` 另有死号复查窗口兜底：settings `dead_retry_days`（默认 7，0 = 永不复查即旧行为），`finished_at` 早于 N 天的 `not_found` 也会被「全部恢复」重排，`route_disabled` 恒不重排。
- `/v1/health` 回显 `features` 能力开关，前端按它开合 UI 而不是发请求吃 422；`/v1/actor` 也支持 `sites=`。日志行里 `/v1/image` 的 query 一律砍成 `?<redacted>`（可能带签名/token），其余请求行保留番号便于排查。
- 首次部署实例需 `sidecar/setup.bat`（`py -3.15 -m venv .venv` + `pip install -r requirements.txt`），再 `bash update-amane.sh <version>` 装内核。
- amane 内核升级流程（规范化，勿手改）：`cd <实例>/sidecar && bash update-amane.sh 0.33.0`——下载 tag 包校验 sha256 → 只留 `src/`+`pyproject.toml`+`CHANGELOG.md` 的精简树（约 7M，完整上游 21M）→ 打印依赖差异（不自动改 requirements.txt）→ 整目录替换 → venv 安装 → `check_api.py` 契约冒烟（22 硬 + 3 软）→ 写 `amane-lock.json` 与 `version.json`；硬契约不过自动回滚。对上游坚持零修改源码，升级只换整目录。
- 契约自检 `check_api.py`：字段闭包用 `_field_names()` 兼容 pydantic / dataclass（`AggregatedMetadata` 两个版本都是 dataclass）。新增依赖只加进 `requirements.txt` 并写清导入链原因（如 0.33.0 起 `aggregate/engine.py` → `db.facet_rules` → `db/__init__` → `db.engine` → `sqlite_migrate` → `alembic`）。**硬契约 22 项**（2026-12-15 起含「TimedCrawler 死号/改版拆分」：断言 `Crawler.fetch` 仍是协程、`_search`/`_scrape` 仍在 `__abstractmethods__`、`_can_split` 对基类模板爬虫 True 对覆写爬虫 False、两种 None 分别记 `not_found` 与 `parse_error`）——这条耦合的是 amane 内部形态，内核升级若改了基类模板必须硬契约不过自动回滚，而不是让 `_can_split` 静默退化成旧的歧义分类。
- 已知上游行为：0.29.0 的 DMM 爬虫把 `deliveryStartDate`（UTC 瞬时值）当日历日直取，JST 午夜会少一天；0.33.0 用 `_dmm_release_date()` 转 JST 修复。影片演员的括号别名上游只在 minnano 与 db 层剥离，sidecar 绕过 db 层，故在 `scrape_core._actor_dict` / `scrape_actor` 出口用 `amane.parsing.split_actor_aliases` 自行剥离（规范名进 `name`，别名进 `aliases`）。
- **演员多站并发抓取**：`scrape_actor` 各站走 `asyncio.gather`（旧实现串行 for，N 站累加 N×单站耗时）；合并顺序只由 `ACTOR_SITE_PRIORITY` 决定、与完成先后无关，故并发不改变输出（实测同一演员两次 `actor` 哈希一致），限流仍走进程级 `LIMITERS`。实测三上悠亜 wall 6.2s vs 各站耗时之和 ~19s。`/v1/health` 的 `features.actor_concurrent` 回显。
- **演员补刮退避**：`actor_info` 加 `scraped_at`/`fail_count`（建表+迁移）。`RecordActorAutoScrapeAttempt` 只在**自动补刮**路径记账（成功清零、失败 +1，异常不计以免后端抖动误伤），`ActorNeedsAutoScrape` 见 `fail_count >= 3` 即跳过——万级片库批量刮削时查无此人的死号演员不再被反复入队白打后端；手动刮削不受退避拦截且成功会重置。
- **批前在线备份**（`Api.Backup.cs`，面向"每日 200-300 番号小批扩库"）：POST `/api/scrape/jobs` 在插入任务**之前**同步调 `BackupBeforeBatch`，把 `movies.db` 在线快照到 `<实例>/backups/batch-<yyyyMMdd-HHmmss>/movies.db`。走 SQLite online backup API（`SqliteConnection.BackupDatabase`，服务不停）；产物用 `wal_checkpoint(TRUNCATE)`+`journal_mode=DELETE`+末道删 `-wal/-shm/-journal`，落成**独立单文件库**（不残留半日志文件，可直接 sqlite 直读）。随后 `PRAGMA integrity_check` 非 ok 即删备份并回 null。随行 `manifest.txt`（backup_at/source/movies/batch_codes）对账。仅当本批番号数 ≥ 阈值才触发，开关与阈值走 settings：`prebatch_backup`（默认开，="0" 关）、`prebatch_backup_min`（默认 20）；`_backupInFlight` 防并发；失败只 Warn 绝不阻断刮削。只备份 `movies.db`（元数据才是批量刮削真正风险面），posters 逐文件新写破坏性低不入快照。
- **批次度量报告**：GET `/api/scrape/report`（`BuildScrapeReport`）聚合 scrape_jobs 与 movies.scrape_report，给 `{totals,finished,hitRate,errorKinds,wallMs,scrapeMs,covers,stills,retryable,retryableCodes,failedItems}`。`errorKinds` 按 P2 落库的 `scrape_jobs.error_kind` 分组；`wallMs` 是"入队→终态"的墙钟（含排队等待，4 并发下会偏大），`scrapeMs` 才是**单片纯刮削延迟**（取 `movies.scrape_report.totalMs`，实测 P50≈4.2s）——看性能认 scrapeMs，看吞吐体感看 wallMs；两组都是 `{sample,avg,p50,p95,max}` 分位。`retryable`/`retryableCodes` 刻意**排除 `not_found`**（死号），与「全部恢复」跳过死号同口径，`failedItems` 上限 500 便于回灌失败清单。

## 环境坑（本机实测）
- curl 必须 `--noproxy '*'`，否则被环境代理拦截报 exit 7。
- node 脚本 fetch 必须清空代理：`HTTP_PROXY= HTTPS_PROXY= http_proxy= https_proxy= NO_PROXY='*' node x.mjs`。
- git-bash 里 `./app.exe &` 启动的 GUI 会在该次 Bash 调用结束时被杀；跨调用保活必须 `cmd //c start "" MovieLibrary.exe` 脱离启动。启动后 sleep 8 再探活。
- dev GUI exe 闲置会自死（环境特性），探活 000 先想到这个，别急着当代码 bug。
- 验证手段：node:sqlite（readOnly）直读 movies.db；Python Pillow 验图片尺寸/像素级比对裁切窗口。

## 关键机制：cover 裁切
- 优先级：单片覆盖（movies.crop_x/crop_w）> 番号前缀规则（settings `cover_crop`，`{prefix:{w,x}}`，兼容旧数字格式，最长前缀匹配）> 默认启发式（宽高比 w*5>=h*6 取右 0.46 = ABP-340 标准，竖版不裁）。裁切只做横向。
- thumb 输出：宽固定 368；内容等比高不足 536 时画布补足 368x536、垂直居中、上下填白（防卡片 object-fit cover 错误放大，FC2 横版封面场景）。
- x=窗口左缘占比，w=窗口宽占比，x 默认 1-w（右对齐）。
- cover_crop 规则序列化**必须带 CamelCase**（`PropertyNamingPolicy = JsonNamingPolicy.CamelCase`），LoadCropRules 按小写属性名解析。
- 图片缓存：`/posters` 带 `Cache-Control: public, max-age=31536000, immutable`（文件名带落盘时间戳即版本），embedded 前端资源带 `no-cache` 回 304。前端 `tsrc(u)` 只在 `thumbVer>0` 时加 `?v=`，`thumbVer` 存 localStorage（`mlThumbVer`），仅全局 `cover-crop/regen` 会 bump；**单片裁切与全局 regen 都必须走 `ReserveThumbName` 换新文件名**（标准名只用一次，之后 `_rN` 递增，不复用已缓存过的旧名）并回写 `movies.thumb`。全局 regen 原先是 `dest = 现有 thumb 路径` 原地覆盖，配 immutable 缓存头等于白做（浏览器永不刷新）、并发读还会拿到半截 JPEG，2026-12-15 已改成与单片同一套机制。
- **全局 regen 是后台任务**：万级库要串行重算约 14000 张缩略图，同步做会让 POST 阻塞数分钟（前端把超时放到 600s 只是把阻塞转嫁给用户）。`Api.Data.cs::StartRegenThumbs` 用 `Interlocked.CompareExchange` 抢占单例（重复 POST 返回 `started=false` 与在跑的 `total`，不叠加第二个任务）、自带连接（请求作用域连接在 POST 返回后即失效）、每 32 张 `Thread.Sleep(1)` 让出磁盘与 CPU、逐张计 `done`/`failed`。POST 立即返回 `{ok,started,running,total}`，进度走 GET `/api/cover-crop/regen/status` → `{running,total,done,failed,lastCount,startedAt,finishedAt}`。前端 `regenThumbs(onProgress)` 统一轮询（1 秒一次直到 `running=false`，完成后 bump `thumbVer` 并返回 `lastCount`），设置页封面分页与可视化裁切编辑器两处调用点都走它、进度写进行内提示。
- 卡片容器 aspect 368/536；详情页大 cover 盒 aspect 800/539 + img height:100%。
- **大 cover 必须是未裁切原图**：Amane 元数据用词反直觉——`thumb_url`/`thumb_urls` 是全幅封套（约 800x538），`poster_url`/`poster_urls` 才是右侧正面裁切图。`AmaneCoverCandidates` 按 thumb 优先排候选，`PickCoverBytesAsync` 逐个下载取第一张横版（最多 6 次，横竖阈值同 `MakeThumbnail`），竖版只兜底。存进来的若是裁切图，裁切启发式永不触发，详情页大 cover 就等于小 cover。
- **片库删除 = 直接删除**：`HardDeleteMovie` 删 `movies` 行 + 清 `movie_tags`/`attachments` + 整目录删 `posters/{id}`，无回收站、无撤销（2026-12-09 起，旧的软删除与 `recycle/` 那套已移除）。`deleted_at` 列与各读出口的过滤保留，但不再写入。

## 授权与工作纪律
- **方案先行**：新功能、架构调整等开放性改动，先给出实施方案（改动点、影响面、验证方式），经用户确认后再动手；执行时列出步骤清单，逐项完成逐项同步进度。指令本身已明确具体的（如附截图的修改清单、既定授权操作）无需再出方案，直接执行。
- **MovieLibrary 重启永久授权**：可自行 taskkill、republish、重启，无需逐次询问。关闭其他应用仍需确认。
- **每次修改完自动部署 v2**：每批修改完成并验证后，产物必须同步到 publish-v2（build.sh 默认已拷贝并做 sha256 校验）；若 v2 实例正在运行则 taskkill 后重启使新版本立即生效，若 dev 实例占着 8931 端口则不动它（v2 下次启动自动生效，两实例互斥）。无需逐次询问。
- UI 审美类改动（字体/颜色/框形）先出可视化对比板让用户选；用户附截图的明确清单 = 已定指令，直接实施。
- 文件内容不写 emoji。
- 全程中文交流。
- 提交风格：单行密集中文描述，分号分隔多个改动点，见 `git log`。变更史另见 CHANGELOG.md。
- git push 已获准（用户说"同步git"即提交+推送）。

## 快速上手路径
1. 读 `MovieLibrary/Api.cs` 的端点注册部分（MapGet/MapPost），了解全部功能面。
2. 读 `Db.cs` 构造函数看完整表结构。
3. `wwwroot/app.js` 按 data → computed → methods 顺序看，页面结构对照 `index.html`。
4. 起 dev 实例体验：`cd publish-dev && cmd //c start "" MovieLibrary.exe`，浏览器开 `http://127.0.0.1:8931`（curl 记得 --noproxy）。
