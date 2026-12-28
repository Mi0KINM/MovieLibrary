# 更新日志

## 2026-12-28（路线图 P3 六件套：落选封面存附件/批量编辑/自定义合集/漫游/统计仪表盘/厂牌层级树）
- **动机**：用户指令「p3」——实施 `docs/ROADMAP.md` 已批准的体验增强六件套（含注明「可再缓」的 P3-6，按 P2 先例一次做全）。
- **P3-1 封面候选选择器**：对比弹窗封面预览复用既有 `/api/imgproxy`（无新后端代理）；「应用合并」把未选中的封面候选经 merge-media 新字段 `extraCoverUrls` 存成 `kind='backdrop'` 附件（番号目录落盘、source_url 去重、上限 20 张），返回 `extraAdded`。
- **P3-2 表格批量编辑器**：`POST /api/movies/batch-edit`（新 `Api.P3.cs::BatchEditMovies`）整批改评分/加减标签/设或清系列；尊重字段锁（tags/series 锁跳过，rating 不受锁）、标签过词典映射、系列过 MapSeries、逐片提交、changed>0 才 BumpMeta。前端批量条「批量编辑」弹窗。
- **P3-3 自定义合集**：`collections` + `collection_items`（联合主键去重，INSERT OR IGNORE 追加、reorder 重写 sort）两表 + 8 个 CRUD 端点；侧栏「合集」封面墙分区（cover=sort 序第一张非空 poster）、条目页序号/上移/下移/移出，批量条「加入合集」（prompt 输名、不存在则新建）。删合集不动影片。
- **P3-4 发现/随机漫游**：`movies.last_viewed` 列（启动迁移）+ 详情抽屉打开即打点 `POST /api/movies/{id}/viewed` + 排序 `unseen`（空串最前）；片库工具条「漫游」弹窗三 tab（随机 12/最近添加/最久没看）复用 `/api/movies`，随机 tab 带「换一批」。
- **P3-5 统计仪表盘**：`GET /api/stats/dashboard` 六块数据（制作商/发行商/演员 Top20、年份分布、按月库增长+累计、scrape_jobs 天级命中率近 30 活动日）；侧栏「统计」分区纯 CSS 条形图（无图表库），Top 行点击跳对应筛选。
- **P3-6 厂牌层级树**：`GET /api/meta/labeltree` 按 company 两级聚合发行商（total 降序，空 company 归「（未知制作商）」）；发行商分区「按制作商分组」toggle 折叠树，公司名/发行商 chip 分别点击筛选。修了一个值类型坑：字典存元组时 `g.total += n` 不写回导致 total 恒 0（E2E 抓出）。
- **前端结构**：新 `wwwroot/mixins/p3.js`（`window.MlP3Mixin`）+ index.html script 标签 + app.js mixins 挂载；data 新增 colls/discover/bedit/dash/labelTree；metaParts 对两个新分区返回空集；漫游/批量编辑弹窗各自独立 transition。
- **测试**：新增 `P3Tests.cs` 4 项（批量编辑锁口径/移除标签大小写/合集去重追加排序/unseen 排序），全套 **175/175 绿**（既有备份测试一次并行抖动，单跑与复跑均过）。
- **验证**：`build.sh --dev` 最终 sha `a35346b682ec`；python E2E 全绿（batch-edit 锁跳过、viewed+unseen 排序、合集 409 重名/去重追加/reorder/移出、dashboard 六块、labeltree 聚合）；内置浏览器实测六处 UI（统计 6 卡 29 行、合集建/开/批量加入、批量编辑弹窗应用后标签落库、漫游 7 卡、厂牌树 5 组 toggle），控制台无 JS 错误（仅演示库既有的一张缺失封面 404），测试数据全部清理（合集删除、批量标签移除、E2E 影片删除+快照目录清除）。

## 2026-12-28（路线图 P2 五件套：演员合并/日中标签词典/自动打标/phash 封面查重/死号管理）
- **动机**：用户指令「P2」——实施 `docs/ROADMAP.md` 已批准的整理主线五件套，服务万级库长期扩库目标（重复演员、日文标签、手工打标、重复封面、死号反复重刮五类积累性脏数据的收敛机制）。
- **P2-1 演员合并与别名**：`actor_aliases` 表 + 收敛点在 `ReplaceActors`（写关联表前逐个名字过 `ResolveAlias`，5 层链保护），合并后旧艺名再被刮回自动落规范名。`MergeActors`（POST /api/actors/merge）五步事务：关联表转移、movies."cast" 显示串改写、别名重链压平（永远单层）、actor_info 互补合并（目标值优先 / aliases 并集 / 目标无行才继承字段锁）、分类迁移；头像不搬文件（URL 按路径解析仍有效）。GET/DELETE /api/actor-aliases 管理规则（删除只除规则不回滚）。前端演员详情页「合并到…」行（`actorMerge`）。
- **P2-2 日中标签词典**：`Api.TagDict.cs` 内置约 450 条日→中标签，启动时 `SeedTagDict` 按版本键 `tag_dict_version` INSERT OR IGNORE 播种进 tag_rules——零新增刮削路径代码，全部写标签路径经既有 NormalizeTags 自动落中文；用户规则永远优先，播种失败不写版本下次重试。
- **P2-3 自动打标规则**：`auto_rules` 表（field tags|series × cond cast_has|label_is|company_is|code_prefix|tag_has），`ApplyAutoRules` 挂三个写入口（刮削写回 / PUT movies/{id} / 文件夹导入）+ apply-all 全库扫。tags 动作走 ReplaceTags（动作值也过标签规则映射）；series 仅补空且未锁、首条命中即停；尊重 locked_fields；幂等。前端标签管理「规则」tab 底部（`autoRules`，进 tab 拉取）。
- **P2-4 phash 封面查重**：`MakeThumbnail` 改返回 64 位 dHash（9x8 Box 灰度梯度，旋转后、裁切前计算），`movies.phash` 可空列；三个封面内容写入点落库 + `ComputePhashFile` 兜底。存量补算 POST /api/phash/backfill（Interlocked 单例后台壳）+ status 轮询。查重 `FindDuplicateCovers`：4 段×16bit 分桶（鸽笼原理汉明≤6 必有一段全同）、超 64 桶跳过防纯色退化、popcount 复核、并查集成组。体检报告新增 `phashMissing`/`dupCoverGroups`/`dupCovers`（前 50 组，成员可点开抽屉），体检栏加「补算封面指纹」按钮（`phash` 状态 2s 轮询，跑完自动重新体检）。
- **P2-5 死号管理**：`dead_codes` 账本表；`AddCodesToPool` 载入集合拦截（雷达/追新/手动落池都不再收，计入 dupPool）。GET /api/deadcodes 聚合 `status='fail' AND error_kind='not_found'`（GROUP BY code COLLATE NOCASE），逐行标 inLib/abandoned/active；retry=删账本+入队 force=0（在库番号被既有 dup 延后接住）、abandon/restore 只动账本、export 出 BOM CSV。前端刮削页「死号管理」折叠面板（`dead`）。
- **前端结构**：P2 方法集中在新 `window.MlP2Mixin`（定义在 `mixins/actors.js` 顶部，app.js mixins 数组末位挂载）；data 新增 actorMerge/autoRules/dead/phash 四块。
- **测试**：新增 `P2Tests` 7 个（词典播种幂等且不覆盖用户规则、合并改写关联表与 cast + 别名收敛 + 链式压平、资料互补目标优先、自动规则命中/幂等/字段锁、phash 分桶阈值内外、同图零距离梯度稳定、死号账本挡落池与聚合），171/171 全绿。
- **验证**：`./build.sh --dev` sha256 两轮（`0073c2a14421` → 前端修 `loadAutoRules` 取 `r.items` 后 `aaafcf855a00`）三处一致、dev api 200。curl E2E 全链路——auto-rules 建 `code_prefix→加标签` + `label_is→设系列` 两规则，apply-all 对测试片 `movies:1 changed:2`（标签与系列都命中、幂等由单测覆盖）；演员合并「测试甲→测试乙」后影片 cast 收敛为单人、`/api/actor-aliases` 带作品数；死号注入 2 条 not_found 失败任务 → 清单聚合 `attempts:2 lastAt=MAX`、abandon/restore/retry 全通、export CSV 带 BOM；体检返回 `phashMissing/dupCoverGroups/dupCovers`（演示库相同占位封面被正确判为 1 组距离 0）；phash backfill `7/7 done`。测试数据全部清理（影片/规则/别名/任务/池行/删除快照）。内置浏览器实测——页面加载与四轮驱动全程控制台零错误；演员详情页（TECH）「合并到…」行渲染；标签管理「规则」tab 出现「自动打标规则」区与添加控件；刮削页「死号管理」按钮 + 折叠面板、counts 回读完整；体检分页 phashMissing/dupCoverGroups 单元格、「补算封面指纹」按钮与疑似重复封面列表全部渲染。

## 2026-12-28（路线图 P0 四件套 + P1 全部：番号池/新番雷达/演员补全/每日例程/订阅追新）
- **动机**：五轮功能建议统合成 `docs/ROADMAP.md`（24 项、P0-P4 分级），用户指令「开始 p0 和 p1」；本批交付 P0 全部（字段优先级/自动备份/保存视图/Ctrl+K）与 P1-1 番号池——池是后续雷达/演员补全/订阅追新的共同地基。
- **P0-1 字段级源优先级**：sidecar 早已支持请求级 `field_priority`（`_merge_prefer` 逐字段整体替换 FIELD_PREFER 默认），本批打通主程序——settings `field_priority`（JSON）走 `/api/scrape/config` 的 `fieldPriority` 字段收发，`Api.NormFieldPriorityJson` 是唯一校验/规范化点（非法拒 400；键与站点名小写化、去重、≤20 字段 × ≤12 站、≤4096 字符），`BuildMetadataUrl` 第 4 参拼 `&field_priority=`（空/非法不拼）。compare 端点刻意不接——对比看的就是各站原始数据。设置页「刮削」分页新增 9 字段输入网格（`FP_FIELDS` 常量在 shared.js，仅 sidecar 后端时显示）。
- **P0-2 每日自动备份**：`BackupBeforeBatch` 抽出共享核心 `WriteOnlineBackup`（BackupDatabase + wal_checkpoint(TRUNCATE) + journal DELETE + integrity_check 不过即删）；`RunAutoBackup(db, force)` 走 settings `auto_backup`（默认开）/`auto_backup_keep`（默认 10 钳 1-90）/`auto_backup_dir2`（机外第二目录副本，失败仅 Warn）/`auto_backup_last`（yyyy-MM-dd 同日去重，force 突破）；产物 `backups/auto-<stamp>.db` 按文件名字典序裁剪；与批前备份共享 `_backupInFlight` 防并发；`StartAutoBackupLoop`（Program.cs app.Start() 后）先跑一次再 10 分钟周期。设置页新增「备份」分页（开关/保留份数/第二目录/立即备份/文件清单含大小时间）。
- **P0-3 保存视图**：`saved_views` 表（name COLLATE NOCASE + state JSON），state 只存 `{filters}`；upsert `ON CONFLICT(name) DO UPDATE` **必须有匹配的 `ux_saved_views_name` 唯一索引**——首版建表漏了它，POST 直接 500（无约束可匹配），已补。前端筛选栏胶囊：点名字应用（Object.assign filters + 回片库）、× 删除、「＋存视图」prompt 命名，同名覆盖。
- **P0-4 Ctrl+K 全局搜索面板**：`GET /api/quicksearch?q=`（≤60 字符）用 `instr(upper(...))` 规避 LIKE 转义——影片番号前缀优先再标题包含（LIMIT 8）、演员前缀 GROUP BY 计数（6）、标签子串排除 tag_hidden（6）；面板 overlay 独立包 `<transition name="fade">`（遵守每弹窗一层铁律）；影片→拉详情开抽屉、演员→filterByActor、标签→tags 筛选回片库；250ms debounce，Esc/Ctrl+K 关闭。
- **P1-1 番号池**（`Api.Pool.cs` + `mixins/pool.js`）：状态机 pending/queued/done/dropped；`ux_code_pool_active` 部分唯一索引 `WHERE status IN('pending','queued')`——终态行不占坑，add 的 upsert 用同谓词 `DO NOTHING`；`SyncPoolDone` 读侧懒同步（GET /api/pool 先跑：任何途径入库的番号自动转 done 记 movie_id，EXISTS 谓词照抄 ux_movies_code_active 的 `deleted_at IS NULL AND code <> ''`）；add 按 `\n\r,; \t` 拆分逐个 NormCode（FC2PPV1234567→FC2-PPV-1234567 收敛），已在库直接落 done；enqueue 批插 `scrape_jobs(code,'queued',force=0)`——走既有配额闸门与重复番号 dup 延后，先 BackupBeforeBatch，LIMIT 20000；drop 一条 queued 行会联动取消刮削任务（queued/hold/dup 时 MarkJobCancelled）；clear 只删终态行。侧栏「番号池」入口带 pending 数 badge，列表分页加载（500/页）、状态 tab + 搜索。
- **P1-2 新番雷达**：sidecar 新增 `GET /v1/discover?source=javbus&limit=N`（`scrape_core.discover_latest`，features `discover`/`discover_sources` 回显）——用 amane WebClient（指纹轮换+进程级限流）抓 javbus 首页起最多 5 页最新列表，**年龄门必须带 `dv=1 + age=verified + existmag=all` cookie**（裸 curl_cffi impersonate 会被 302 到 driver-verify 挑战页，本机实测；amane JavBusCrawler 同款 cookie），`movie-box` 块拆出 `{code,date}`（code 不预归一，主程序过 NormCode）。源探测结论：mgstage 需 `adc=1`、avsox 域名经 tellme.pw 跳转、fc2ppvdb SSL 拒连、javdb /new_releases 404——首期只做 javbus（24/26 站 health ok 中最稳的列表页）。主程序 `POST /api/radar/scan`（Api.Pool.cs）：RadarFetchAsync 120s 超时，失败先 `EnsureSidecarRunningAsync` 拉起再重试一次；番号 NormCode 去重后复用 `AddCodesToPool`（本批从 pool/add 抽出的共享落池核心，radar 落 source='radar'）。前端番号池页头「扫描新番」按钮 → `radarScan`（150s 超时）→ toast 四段计数。
- **P1-3 演员作品补全**：sidecar `GET /v1/actor-works?name=X&limit=N`（`scrape_core.discover_actor_works`，features `actor_works` 回显）——复用 amane `JavDBActorCrawler._search` 精确匹配（不回退首条避免子串误伤）拿到演员页 URL，翻页 `?page=N` 从 `video-title/strong` 直取番号（javdb 演员页作品列表免登录，实测 40 条/页 0.6s，5 页 200 部约 4s）；整页零新增或翻空即停。主程序 `POST /api/actor-works/scan {name}`：番号 NormCode 后落池 source='actor'、note=演员名（同名演员靠 javdb 精确匹配兜底）。前端演员详情页头部第三个 icon-btn（收件箱图标）→ `actorFillWorks`（200s 超时）→ toast 四段计数；`actorFill.busy` 独立于资料刮削的 `actorScrape.busy`。
- **P1-4 每日例程调度器**（`Api.Schedule.cs` 新文件）：每天定点把既有后台能力串成一条例程，五步白名单 radar/enqueue/samples/backup/checkup（默认 enqueue+samples+backup），每步复用共享核心——为此把 `FetchDiscoverAsync`（sidecar discover 抓取+解析+拉起重试）与 `EnqueuePool`（pending→scrape_jobs 入队+批前备份+踢 runner）从 radar/enqueue 端点抽出（端点改为薄壳，例程与手动路径同一实现）。触发判定与自动备份同款：`StartScheduleLoop`（Program.cs 自动备份循环旁）每分钟 tick，enabled 且 `sched_last`≠今日且当前时刻落在 `[设定时间, +2h]` 窗口才跑；错过窗口当天不补跑，触发前先占日+Interlocked 单例防重入。配置存 settings `sched_*` 六键，steps 保存时按白名单固定顺序排序（执行顺序不随勾选先后变）；日志 `sched_log` 最新在前保留 20 条、每步 `{step,ok,detail,ms}`、单步异常收成 fail 不炸整条。端点 GET/PUT `/api/schedule/config`（HH:mm 正则校验）+ POST `/api/schedule/run`（手动、409 挡重入）。前端设置页新增「例程」分页（开关/时间/雷达条数/五步勾选/立即运行/运行记录列表）。**测试**：新增 `ScheduleTests` 3 个（时间默认与非法回落、steps 过滤未知/清空/损坏回落默认、例程执行记账进日志且最新在前），162/162 全绿。**验证**：sha256 `060a6f0ebc91` 三处一致、dev api 200；curl E2E——config 默认值回读、PUT 全字段生效、`time=99:99` 拒 400；手动 run（backup+checkup 两步）返回逐步 detail（备份产物名 + 体检 JSON）且 `sched_log` 落账；radar 端点走共享核心复验 `found:5 dupPool:5`（首请求撞 sidecar 拉起竞态、8 秒后重试即恢复，已知现象）；enqueue 单条 `enqueued:1` 行转 queued 记 job_id（测试后已复原 pending）。内置浏览器实测——设置页「例程」tab 渲染全控件、状态回显正确（enabled/04:30/80/两步勾选/日志行）、点「新番雷达」勾选即时持久化到后端；步骤顺序按点击序落库的问题当场修掉（保存时按白名单排序，PUT `["checkup","radar","enqueue"]` 回读 `["radar","enqueue","checkup"]`，最终 sha `060a6f0ebc91`）。
- **P1-5 订阅追新**（`Api.Subscribe.cs` 新文件 + sidecar `discover_label_works`）：Whisparr 式「关注某演员/厂牌，其新作自动进池」，扩库闭环最后一段。`subscriptions` 表（kind actor|label + name NOCASE，`ux_subscriptions_kind_name` 唯一索引，重复添加 upsert 重新启用）；扫描演员走现成 `/v1/actor-works`，厂牌走 sidecar 新路由 `/v1/label-works`——**源侦察**：javbus 无 label 索引页（/label 404），改走 javdb maker：`/search?q=X&f=maker&locale=zh` 的 `#makers` 区块 `a.box` 精确命中（大小写不敏感），同名取「含 N 部影片」计数最大者（FALENO 存在 1373 部与 0 部两个重名条目，实测必须按计数挑），maker 页与演员页同构（`video-title/strong` 40 码/页 `?page=N`，S1 NO.1 STYLE→/makers/7R 8483 部验证）。番号 NormCode 后落池 source='subscribe'、note=名字——**追新不记已见集合，库与池就是账本**（AddCodesToPool 天然幂等）。端点 GET/add/toggle/DELETE/scan（单条或全部，逐条串行，last_scan/last_result 写回）；例程白名单加 `subscribe` 步（radar 后），`SchedStepsOf` 读侧也按白名单固定顺序排序（修掉执行顺序随存储顺序漂移）。前端番号池页顶部「订阅追新」区块（类型下拉+名字输入+添加/扫描全部+每行扫描/停用/删除，扫完联动刷池列表），例程分页自动多出「订阅追新」勾选。**测试**：ScheduleTests 增 2 个（subscribe 步排序、空表扫描零触网+upsert 不建重行），164/164 全绿。**验证**：sha256 `8ecc7dd653e7` 三处一致、dev api 200；curl E2E——FALENO 厂牌订阅扫到 783 全部落池、重扫幂等（774 池内重复 + 13 条两次扫描间新作，账本语义实证）；三上悠亜演员订阅 322 条；sidecar 冷启动首条撞拉起竞态报「不可达」（已知现象，单条重扫恢复）；内置浏览器实测——池页订阅区块渲染/停用↔启用切换即时生效/例程分页出现「订阅追新」步、控制台仅历史 favicon 404。测试数据已清理（2 条订阅删除、1118 条 subscribe 池行清除，dev 池恢复 59 条雷达演示行）。
- **metaParts 分区**：pool/settings/scrape 三区返回 []（不消费 tags/facets/actors 分区，进页不白拉 meta）。
- **测试**：新增 `P0PoolTests` 5 个（NormFieldPriorityJson 规范化与拒绝 7 断言组、BuildMetadataUrl 拼接与空/非法不拼、RunAutoBackup 首备成功+同日去重+force 突破+无 WAL 残留、SyncPoolDone 入库转 done 且不在库保持 pending、池活跃行唯一+终态行不占坑），159/159 全绿。
- **验证**：`./build.sh --dev` sha256 `95392943a29c` 三处一致、dev api 200。curl E2E——字段优先级 PUT→回读 `{"title":["javdb","dmm"]}`→非法 JSON 400→重置；备份 run 产出 `auto-20261228-003420.db`、config 回 last/files；quicksearch `q=abp` 命中 ABP-340；pool add `added:2 inLib:1`（FC2 归一、ZZZ-999 pending、ABP-340 经 SyncPoolDone 自动 done）；views 补索引后 POST/upsert/DELETE 全 200。内置浏览器实测——控制台零错误（仅历史 favicon 404）；番号池页 nav/tabs/空列表渲染；Ctrl+K 面板打开聚焦→搜 abp→影片组命中→点击直开 ABP-340 详情抽屉；保存视图胶囊在筛选栏；设置页备份分页（checkbox/文件清单/立即备份钮）与刮削分页字段优先级 9 行输入全部渲染。后台标签页 rAF 节流会让 transition 类滞留（自动化假象，前台真实 WebView2 无此问题，raf-throttled 实测确认）。测试数据已清理（视图 vt1、池 3 行全删）。v2 产物已由 build.sh 同步（dev 占 8931，v2 下次启动生效）。雷达批次（sha `8f8ba34c9055`）复验 159/159 全绿；dev E2E——`/v1/discover` 直连 4s 回 8 条真实新番；`POST /api/radar/scan` 扫 3 页 `found:60 added:60`（source=radar 全落 pending）；内置浏览器点「扫描新番」二次扫描 toast「扫到 60 · 新入池 0 · 池内重复 60」（活跃行唯一索引去重生效）、侧栏 badge 60、控制台零错误。已知口径：重建后首次 radar 若撞上 sidecar 拉起竞态会报「sidecar 不可达且拉起失败」，重试即恢复；dev 池保留 60 条真实雷达番号作演示。演员补全批次（sha `095f3b079013`）复验 159/159 全绿；dev E2E——三上悠亜 `found:200 added:200 pages:5`（source=actor、note 日文完好）；浏览器点演员详情页按钮实测 toast「TECH：扫到 800 部 · 新入池 0 · 已在库 1 · 池内重复 799」（重复点击被活跃行唯一索引全部挡下）、控制台零错误；测试产生的 1002 条 actor 行已从 dev 池清除。

## 2026-12-27（批量刮削：重复番号延后 + 批次结束补剧照）
- **动机**：批量队列遇到库中已有番号原先照常走完整重刮（网络 lookup + 元数据合并 + 剧照重下），既烧每小时配额又打站点；用户要求重复番号先挂起、批次排空后只检查剧照完整性，缺则补、完整则跳过。
- **后端**：worker 认领后、lookup 前本地判重 `TryDeferDupJob`（`FindActiveMovieByCode`+NormCode，纯查库）——已在库 → 任务挂新状态 `dup`（记 movie_id），**started_at 清空退掉配额槽位**。runner 尾部队列排空时跑 `ProcessDupJobs`（Interlocked 单例）：`pending_samples` 空 → done「剧照完整，跳过」；非空 → `AddSamplesAsync(conn,id,[])` 只补失败剧照（不占配额）→ done「已补 N 张剧照，仍缺 M」；影片已删 → done「影片已删除，跳过」；异常 → fail 可手动重试。暂停即中止、dup 行持久在库、幂等，重启后前端轮询踢 runner 续跑。**`scrape_jobs.force` 列**（建表 + 启动迁移）：详情页「重新刮削」入队带 `force:true` 不被延后（否则重刮会被库中自己永久挡掉），仍走完整元数据重刮并占配额；失败列「全部恢复」的任务若番号已在库同样转 dup。cancel/cancel-all/`MarkJobCancelled` 接受 dup 状态；`BuildJobsPayload` counts 增 `dup`、排序 dup 列 hold 之后。
- **前端**：dup 行进「进行中」列，消息「重复番号：批次结束后检查剧照」，hold 钮禁用、cancel 可用；`jobCounts.dup` 出「待补剧照」芯片（进度行 + 列头）；已完成行的数字区带 message tooltip（跳过/已补 N 张可辨）；粘贴区提示改为「库中同番号自动挂起，批次结束后检查剧照、缺则补全」。
- **测试**：新增 `DupDeferTests` 5 个（挂起并退配额槽、不在库/force/未认领不挂起、完整跳过、已删跳过、缺失补下仍失败保留 pending），154/154 全绿。
- **验证**：`./build.sh --dev` sha256 `65b0710851e4` 三处一致、dev api 200；dev 实测——入队库中番号 ABP-340：任务秒挂 dup → 排空后 done「剧照完整，跳过」、windowCount 保持 0（不占配额）；注入失败 pending 后再入队：done「已补 0 张剧照，仍缺 1」、pending 保留；force:true 入队：真实重刮 done「已更新同番号条目」补 15 张剧照、windowCount=1（占配额）；暂停中 UI 实测 dup 行渲染、hold 禁用、cancel → 失败列「已取消」。测试任务/pending 已全部清理复原。

## 2026-12-27（缺失剧照：失败记账 + 单片/批量补下）
- **动机**：刮削时剧照下载失败（超时/限流/源站异常）原先静默 `continue`，失败 URL 不留任何记录，想补只能整片重刮（重拉元数据、浪费且可能碰字段）。
- **记账**：`movies.pending_samples` 列（JSON URL 数组，建表 + 启动迁移 ALTER）。`AddSamplesAsync` 内部收口：开头并入存量 pending（三个调用点——主刮削/手动 scrape-samples/对比回填——零改动，重刮自动补旧缺）；结尾按「(旧 ∪ 本轮失败) − 已解决 − 已落附件」写回，全部成功清 `'[]'`。哈希重复（同图已存在）视为已解决不留账；取消时不落账、旧账保留。`savedUrls`/`downloaded` 拆成两个集合——downloaded 兼做尝试去重会收进失败 URL，共用会把失败账挤掉。`MovieDto.SamplesPending` 计数经三处 `SELECT m.*` 自动流入。
- **补下**：单片 `POST /api/movies/{id}/samples-retry`（同步，`{added, remaining}`）；批量 `POST/GET /api/scrape/samples-retry`（StartRegenThumbs 同款后台壳：Interlocked 单例、自带连接、影片间串行片内并发 6、进度 2s 轮询），只拉图不动元数据、不走 scrape_jobs 不占每小时配额。
- **前端**：抽屉剧照标题旁 `.att-pending` 徽章「缺失 N」+ 补下按钮（成功后重拉详情并同步列表行）；设置页「刮削」分页新增「缺失剧照补下」区块（按钮 + 进度行 `进度 x/y · 已补下 n 张`，进分页拉一次状态、跑起来才开 2s 轮询）。
- **测试**：新增 `SamplesPendingTests` 5 个（ParsePendingList 合法/非法/空、Merge 并集减集保序去重、全部成功为空/非 http 过滤/已落库剔除、读回与选片含已删除影片排除、损坏 JSON 不炸），149/149 全绿。
- **验证**：`./build.sh --dev` sha256 `fd297de41fec` 三处一致、dev api 200；dev 实测——注入两部影片 pending（333 两条不可达 URL、335 一条回环可达 URL）：单片补下 333 回 `{added:0, remaining:2}` 账保留；批量补下 `total=2 done=2 added=1`，335 pending 清 `'[]'`、附件 +1 且 source_url 带原始 URL 溯源，DTO samplesPending 333=2/335=0；内置浏览器实测抽屉徽章「缺失 2」+ 补下按钮 toast「未能补下，仍缺失 2 张（源站不可达或已失效）」、设置页批量按钮 → 「补下中…」+ 进度 0/1 → 完成 1/1、控制台零错误。测试附件/文件/pending 已全部清理复原。已知口径：pending 损坏 JSON 读回空（早退不炸）但批量扫描每轮空跑一次；非回环外链持续留 pending 直至代理可用。

## 2026-12-27（刮削每小时配额：滚动窗口平滑限速）
- **功能**（方案 A，用户确认）：设置「每小时上限」后队列按滚动 60 分钟窗口限速消化（300 ≈ 每 12 秒放行 1 个，全天不停即 7200/天），配合每日小批扩库到 14000+ 的长期目标。0=不限（默认），上限钳 3600；番号来源不变，仍走现有批量刮削一次入队。
- **后端**：settings `scrape_hourly_quota` 走 `/api/scrape/config` 的 `hourlyQuota` 字段；`scrape_jobs.started_at` 启动迁移补列、`ClaimJobAsync` 认领时落库（窗口计数查库，**重启不清零**）；`JobWorkerLoopAsync` 认领改走 `ClaimWithQuotaAsync` 闸门——`QuotaWaitSeconds` 满员返回等待秒数（最老一条滑出窗口的剩余时间，单轮封顶 30s 响应暂停/配额修改），配额检查与认领在同一把信号量内（多 worker 同时过闸会整体超配额）。暂停优先（闸门内 paused 即退出）、限流冷却在闸门之外、自动重试回流任务同样过闸。`BuildJobsPayload` 附带 `quota`/`windowCount`，搭现有 2s 轮询不加新轮询。
- **前端**：设置页「刮削」分页新增「每小时上限」输入（0=不限 · 最大 3600）+ 口径说明；刮削页进度行追加「本小时 x/y」（quota=0 隐藏）。PUT 各分支响应体不带 hourlyQuota，保存后本地按后端口径钳一遍。
- **测试**：新增 `QuotaTests` 5 个（解析钳制、配额 0 直通、窗口未满/满员/窗口外不计、旧行空 started_at 不计、认领写 started_at 并计入窗口），144/144 全绿。
- **验证**：`./build.sh --dev` sha256 `48148fa6655e` 三处一致、dev api 200；dev 实测——配额 1 时入队 2 个测试番号，第 1 条认领（started_at 落库、windowCount=1）、第 2 条被闸住保持 queued；改配额 0 后 30 秒内第 2 条被认领（windowCount=2）；UI 保存链路（设置页改 250 → 落库 250 → 刮削页显示「本小时 0/250」）与控制台零错误；测试任务已删、配额已复原 0。已知口径：删除/清空近 1 小时任务行会腾出配额。

## 2026-12-20（封面制作：编辑器重构 + 旋转）
- **弹窗重构**（按用户截图指令）：标题「封面裁切 — 可视化调整」→「封面制作」，详情抽屉入口按钮「调整小 cover」→「封面制作」；删除红框说明区（优先级提示段 + 样本封面下拉，前缀范围编辑固定用首个匹配样本）；删除蓝框「小 cover 产出」画布与「输出 …」文案，侧栏只留卡片呈现。
- **卡片呈现 = 片库实际显示**：产出栅格改走离屏 canvas → dataURL，喂给片库同款 `<div class="poster"><img @load="fitPoster">`——object-fit/fit-tall 完全由现有 CSS 与 load 切类决定，CSS 再改预览自动跟随；旧的 canvas 手算复刻（`renderCropPreview` 卡片分支）与 `cropOutText` computed 删除。
- **旋转功能**：新增 `movies.crop_rot`（INTEGER，启动迁移补列）与前缀规则 `rot` 字段（`{w,x,rot}`，旧格式兼容）。口径：0/90/180/270（`Api.NormRot` 归一），**旋转先于裁切**——`MakeThumbnail` 先 Rotate 再按窗口取，窗口坐标相对旋转后画面；前端舞台从 `<img>` 改为旋转栅格 canvas（`drawCropStage`），拖窗逻辑零改动。优先级同 x/w：单片 null 回落规则 rot、显式 0 覆盖规则。`EffectiveCrop` 改返回 `(X?, W?, Rot)` 结构（5 个调用点同步），`/api/movies/{id}/crop` 与 `/api/cover-crop` 收发 rot，重号合并保留 keeper/duplicate 的 crop_rot。编辑器舞台上方「左转/右转 90°」按钮 + 角度显示。
- **测试**：`CropTests` 适配新签名并新增 2 个（rot 优先级/归一；`MakeThumbnail` 旋转先于裁切的产出尺寸 496×539 vs 270×539），139/139 全绿。
- **验证**：`./build.sh --dev` sha256 `04549b196727` 三处一致、dev api 200；内置浏览器实测——弹窗标题/旋转栏/单卡片呈现齐全、说明区与产出画布已无、卡片预览 539×539 走 fit-tall+cover；MISM-459 实走全链路：右转 90° 保存后 db `crop_rot=90`、新 thumb `_r3.jpg` 尺寸 167×539 与编辑器预览逐像素同尺寸，重置（rot/x/w=null）后回落 369×539、`crop_rot=NULL`，dev 数据已复原。未提交 git（等用户指令）。

## 2026-12-20（演员头像迁出 posters：与封面同级的独立 actors/ 命名空间）
- **存储与 URL**：头像从 `posters/actors/{dirName}/` 搬到 `{数据目录}/actors/{dirName}/`（与 posters 同级），URL 前缀 `/posters/actors/` → `/actors/`；Build 里新增第三个 `UseStaticFiles` 伺服 `/actors`（同款 `max-age=31536000, immutable` 缓存头），`ActorsDirStatic` 与显式目录版 `ActorsDirOf(postersDir)` 双轨（启动迁移/体检跑在 Build 之前，不能依赖 statics）。三个写入点（手动上传、Gfriends 本地化、Amane 刮削写回）全部改走新目录 + 新 URL，旧头像删除经新的 `AvatarPathFromUrl` 双前缀解析。
- **解析器双前缀兼容**：`AvatarPathFromUrl`（运行时）与 `AvatarPathOf`（启动/体检）都认 `/actors/` 新前缀并回落 `/posters/` 旧前缀——迁移冲突跳过的残留、用户手改库的旧 URL 都能继续解析。体检 missingAvatars 与 `RepairMissingActorAvatars` 同批换用 `AvatarPathOf`：不换则迁移后全库头像被误判丢失，`fix=true` 会清空全部头像触发大规模重下。
- **启动迁移 `MigrateActorsDir`**（settings `actors_dir_migrated`）：排在 `MigratePosterFolders` 之后、后台头像修复之前同步执行。搬移与 URL 重写精确耦合——逐项只重写确实搬走的条目，失败/冲突项保持旧 URL；failed==0 且无冲突时再整段前缀重写（顺带归一手改 URL）并写标记，有失败不写标记下次重试；旧目录搬空即删。
- **导出层适配**：`RunDataExport` 增加显式 actorsDir 参数，`FileFromUrl` 识别 `/actors/`（旧前缀走 postersDir 分支天然兼容），`StartExport` 传 `ActorsDirOf(postersDir)`。孤儿扫描对 posters 下 `actors` 子目录的跳过保留。前端零改动（头像 URL 全部来自 API，无硬编码）。
- **测试**：新增 `ActorsDirMigrationTests` 4 个（搬移+重写+删旧目录+标记、幂等、同名冲突跳过且 URL 保持、无旧目录也归一手改 URL）+ `ExportTests` 新增新命名空间头像导出 1 个，137/137 全绿。
- **验证**：`./build.sh --dev` sha256 `6f1575491ccc` 三处一致、dev api 200；dev 迁移落盘（标记写入、无旧目录），`/actors/` 静态 200 + immutable 头；探针上传头像实走全链路（文件落 `actors/{名}/`、URL 回写、meta 即时出新 URL、体检 missingAvatars=0），探针数据已清理；dev 数据包重导出 134 演员无错误。v2 预检：130 条旧 URL ↔ 磁盘 130 目录一一对应、无缺失，下次启动即干净迁移。未提交 git（等用户指令）。

## 2026-12-19（导出层：nfo 影片包 + 整库数据包）
- 按此前确认的三条建议实施（内部存储不动，规范化靠导出落地）：新增 `Api.Export.cs`（`POST /api/export/start` + `GET /api/export/status`，kind=movies/data/all，dir 留空默认 `{数据目录}\export`），设置页新增第 6 个「导出」分页（目录输入 + 三个导出按钮 + 进度 + 报告面板，复用 st-net-sum/cfg-msg 既有样式）。
- **建议一（影片包）**：每部片 `{番号}/`＝`movie.nfo`＋`poster.*`＋`thumb.*`＋`still-NN.*`（剧照按 sort 重排两位数序号，建议三）＋`sources.json`（附件原始下载 URL + field_sources 溯源）。nfo 与导入侧 `TryParseNfo` 逐字段对称（plot=review、genre=tags、studio=company、label、id=code、year 缺省从 release_date 推导、poster=封面文件名），单测直接拿导出目录喂 `TryParseNfo` 验证闭环——导出的库能被本应用文件夹导入原样吃回，也能被 Jellyfin/Emby/tMM 识别。
- **建议二（数据包）**：`library.json`（schemaVersion=1 + movies 内嵌 tags/actors/attachments + tags/tagRules/seriesRules/tagComposites + actor_info 全量）、`library.csv`（番号/标题/原始标题/演员/标签/系列/制作商/发行商/评分/时长/发行日/剧照数/添加时间，UTF-8 BOM）、`actors.json` + `actors/{演员名}.jpg`（哈希式内部头像目录导出时按可读名归一，重名 `_2` 递增）。
- **建议三（校验与边界）**：无番号条目不导出、报告单列（计数 + 最多 50 条样例，提示先补刮）；无封面/缺元数据计数进报告；删除快照不参与导出；只复制/改名、零重编码；重复导出仅清自有命名模式（movie.nfo/sources.json/poster.*/thumb.*/still-*），指向既有资料夹也不会误删用户文件。后台任务壳与全局重生成同款（单例防重入、自带连接、每条目 tick），万级库 POST 立即返回、前端 1s 轮询。
- **测试**：新增 `ExportTests` 4 个（nfo 对称回读、重复导出不残留、数据包三件套 + 头像归名、既有目录只清自有模式），132/132 全绿。踩坑两个：`cast` 是 SQLite 关键字，SELECT 列表裸写报 `near ","` 语法错，须 `"cast"`；导出 JSON 需 `UnsafeRelaxedJsonEscaping`，否则中文全变 `\uXXXX`。
- **验证**：`./build.sh --dev` sha256 `1f2b59ea335b` 三处一致、dev api 200；dev 实跑 kind=all——6 部全部导出（92 剧照、134 演员、0 失败），nfo 被 ElementTree 回读字段全对，JAC-231 缺封面文件（此前 PUT 测试的沙箱残留）如实计入 noPoster:1 而非中断。未提交 git（等用户指令）。

## 2026-12-19（卡片小 cover 显示：竖向图钉高裁左右）
- 用户指出「竖向小 cover 高度以 ABP-340 为准」未在显示层落实：文件尺寸早已合规（全部钉高 539），但卡片 `object-fit: contain` 下 449×539 等竖图在 368 宽盒内被缩到 ~442 高，比 ABP-340（368×539 ≈ 盒比例 368/536）矮一截。固定盒内「完整、不变形、齐高」三者最多取二，经确认选**裁左右**。
- **实现**：卡片 img 挂 `@load="fitPoster"`（`mixins/settings.js`，index.html 片库网格与演员作品两处），naturalHeight ≥ naturalWidth（竖向/方形，与后端「正方形走高基准」口径一致）时加 `fit-tall` 类 → `object-fit: cover`：显示高度撑满盒子与 ABP-340 齐平、超宽左右居中裁掉；横宽图维持 contain 完整显示。CSS 无法按 naturalWidth/Height 分支，只能 load 时切类；src 变化（重刮/换封面）再触发 load 自动更新，naturalWidth=0（加载失败）不加类。裁切编辑器卡片预览 canvas（`renderCropPreview`）同步为同一规则（竖/方 `Math.max` 缩放、横图 `Math.min`）。
- **不动的部分**：封面文件零改动（纯显示层）；抽屉大 cover（`.drawer-poster`，未挂处理器）维持 contain 整图；盒子尺寸、无底色、无遮罩均维持上一轮形态。
- **验证**：`./build.sh --dev` sha256 `9e37a2f34ef5` 三处一致、dev api 200；内置浏览器实测 dev 片库 5 张卡（FC2 539×539、259LUXU 441×539、MISM/JQJ 369×539、ABP-340 368×539）全部 `fit-tall` + computed `object-fit: cover`，卡片无 console 错误（仅一条 JAC-231 poster 404，系此前 PUT 测试序列中旧 URL 被当作换封面合法删除文件的 dev 沙箱残留，与本次无关，v2 不受影响）。未提交 git（等用户指令）。

## 2026-12-19（封面目录按番号命名）
- **存储目录从 `posters/{id}` 改为 `posters/{番号}`**（无番号回落 id）：文件系统直接可读可手动浏览，与番号查重口径一致。目录名唯一收敛点 `PosterFolderOf(code,id)`（非法字符清洗 + 截断 + 回落），全后端约 15 处写入/搬迁点收编——封面上传、附件上传、文件夹导入、刮削封面落盘（`SaveCoverFromDataUrlAsync` 改为先查番号再定目录）、剧照下载（`AddSamplesAsync` 补查番号）、对比应用、裁切与全局缩略图重生成（后两者改为沿用旧 thumb 的 URL 目录前缀，与命名规则解耦）。
- **番号变更 → 目录跟随改名**：PUT /api/movies/{id} 里 code 变化（含后补/清空）时经 `TryRenamePosterFolder` 改目录并三处 URL 前缀重写（movies.poster/thumb + attachments.path）；Move 成功才改 URL，失败或目标被占保持现状、不阻塞编辑。删除/恢复/重号合并全部按「URL 反推实际目录」搬迁（`FolderFromUrls`），改名失败的历史分裂目录也不漏：删除前收齐规范目录 + id 目录 + URL 目录全部候选逐一挪进快照；老快照恢复出来是 id 目录时顺手升级到番号目录。
- **存量一次性迁移** `MigratePosterFolders`：启动时把 active 且有番号的影片目录改名 + URL 重写，settings `poster_folders_migrated` 标记；排在重号合并之后（避免两行抢同一番号目录），每片独立 try/catch 不包大事务，失败不写标记下次重试，幂等。孤儿扫描从「只认数字 id 目录」放宽为「除 actors 外全部目录」，否则番号目录会被整体误报。
- **验证**：单测新增 8 个（清洗/回落/截断/URL 反推/迁移重写/幂等/目标被占维持原状），128/128 全绿；dev 实机——6 目录全部改名为番号、三处 URL 重写、marker 落库，静态图片 200，体检 0 孤儿误报，删除→快照（快照内目录即番号名）→恢复往返完好（17 附件齐全），PUT 番号 JAC-231→JAC-231X→改回，目录与全部 URL 两次跟随改名。产物 sha256 `7ed85b7f648e` 三处一致；v2 已部署新 dll，下次启动自动迁移。

## 2026-12-19（cover 归一：ABP-340 基准、只缩放不裁切不补白）
- **基准**：ABP-340 实测大 cover 800×539、小 cover 368×539，取**宽 800 / 高 539** 为归一基准（代码原先用的「卡片标准高 536」与真实值差 3px，基准片自己都不是不动点）。规则统一为 2×2 矩阵：横向大/小 cover 钉宽 800、竖向大/小 cover 钉高 539，ABP-340 在两条规则下均一个像素不动；正方形窗口走高基准（小源图放大倍率更低）。
- **小 cover 不再补白**：`Api.Data.cs::MakeThumbnail` 删掉 `ResizeMode.Pad`/`PadColor.White`/`canvasH`，裁切窗口（单片 > 前缀规则 > 默认右 0.46 启发式，全部保留）之后按方向钉基准纯缩放。旧法在真实库 6 部里 3 部带烤进 JPEG 的上下白条（JAC-231/259LUXU-1826 各 ~43px、FC2 方图 ~84px 占全图 31%），像素级验过首末行纯白；重生成后 6 部首末行全部是内容像素。
- **大 cover 纯 CSS contain、不动文件**：`.drawer-poster` 盒子比例 800/539 不变，`img` 从 `height:100%;width:auto`（横向溢出裁切：840×472 被裁掉 17% 宽）改 `width:100%;height:100%;object-fit:contain`，整图呈现、缝隙留空。Amane 下载的封面是唯一副本，重编码归一会永久丢分辨率（2184×1468→800×538），浏览器缩放无损，故文件一个字节不改。
- **卡片/详情页盒子尺寸完全不变，cover contain 整图、留空透页面背景**：用户三轮纠正（「卡片大小不变」→「如果有空就留空，不强制补白边」→「不必展示画框，与背景色统一」）。最终形态：`.poster`（aspect 368/536）与 `.drawer-poster`（aspect 800/539）保留原盒，`object-fit` 由 `cover` 改 `contain`；盒子 `background: var(--surface)` 删除、`.poster::after` 整盒渐变遮罩删除（不删会在下留空处留下一条有色带，浅色主题下尤其明显），留空处直接透页面背景、无任何画框；裁切编辑器预览 canvas 同步改 contain + `clearRect` 透明底。contain 对宽于盒比例的图自然贴宽、窄的贴高，恰即「横向基准宽 800 / 竖向基准高 539」。无封面占位符底色来自 `phColor` 内联渐变，不受影响。中间试行的方案 1（盒子跟随图片、卡片底边参差 200–293px）按用户反馈回滚。
- **前端同算法三处同步**：裁切编辑器的 canvas 复刻 `mixins/settings.js::renderCropPreview`（原先也画白底补白 + 368×536 卡片盒）、`app.js::cropOutText` 文案、`index.html` 标题，全部改成横向钉宽 800 / 竖向钉高 539；`.crop-card` 预览盒改跟随产出比例。
- **测试**：`ThumbnailTests` 三个断言旧补白行为的用例改写（竖版 500×600 → 449×539 全蓝无白边、400 宽窗口 → 400×539、cropW=1 全宽 → 800×539 钉宽不补白），120/120 全绿。
- **验证与迁移**：`./build.sh --dev` sha256 `de87b402c1f6` 三处一致、dev api 200。dev 与 v2 各跑一次全局重生成（6/6 done、0 failed），落盘尺寸与预测逐一对上：368/369/441/369/441/539 ×539（dev）；v2 的 JAC-231 是 378×539 而非 441——v2 有前缀规则 `JAC:{w:0.3935}`（窗口 331×472），规则路径完整保留，dev 演示库无规则故走默认 0.46。文件名经 `ReserveThumbName` 推进到 `_r2`/`_r3` 绕开 `/posters` immutable 长缓存。**操作前已备份** `backups/2026-12-19-cover-baseline-v2/`（movies.db 经 sqlite backup API + 全量 posters，37MB）。v2 短时拉起做完重生成即 taskkill，端口已释放、dev 已恢复运行。
- 未提交 git（等用户指令）。

## 2026-12-17（P2 收尾：前端拆文件 + 统一 fetch 封装）
- **`app.js` 从 2544 行拆到 922 行**：新增 `wwwroot/shared.js`（56 行，共享常量 + `StarDisplay`/`StarInput`）、`wwwroot/api.js`（45 行，fetch 封装 + `AMANE_BASE`）、`wwwroot/mixins/{actors,tags,import,settings,scrape}.js`（157/500/97/531/341 行）。根组件 `methods` 里 **154 个按功能域搬进 5 个 Vue mixin**，只留 61 个核心方法（导航/列表/影片弹窗/批量/附件/toast）；`data`/`computed`/`watch`/生命周期全部留在 `app.js`——Vue 把 mixin 方法合并进同一实例，`this` 与跨域互调语义不变，而搬响应式状态收益最低风险最高。
- **63 处 fetch 调用收成 `apiPost/apiPut/apiDel`**：原先各自手写 `{ method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify(x) }`（漏 headers 就是静默 415），现在源码里这类裸 headers 字面量 0 处；3 处硬编码 `http://127.0.0.1:18000` 换成 `AMANE_BASE` 常量。`apiJson` 在 `body === undefined` 时不带 Content-Type，保持无 body POST 的请求形状与改写前一致。
- **四套标签管理器的重复收敛**：`toggleTagSel`/`toggleSeriesSel`/`toggleCompSel`/`toggleDeletedSel` 与 `onTagDragStart`/`onSeriesDragStart`/`onCompDragStart`/`onDeletedDragStart` 与三套 `commitXxxRename` 原先逐字重复，现收进 `selToggle`/`mgrDragStart`/`mgrRename` 三个共享实现（`mixins/tags.js` 533 → 500 行）。**对外保留具名薄壳**：模板按名字调用、且具名才好 grep，工厂生成方法名会让模板里的名字在源码里搜不到。`deleteTags`/`deleteSeries`/`deleteComps` 与 `onRuleDragStart` 故意没合并（返回值约定、payload 键名 `tags`/`names`、`deleteComps` 额外清 `compCreate.members`、rule 拖拽 payload 与 effectAllowed 都不同）。
- 顺手修掉拆分脚本自身的一个 bug：无 body 但带超时的 POST 被错写成 `apiPost(url, timeout)`，超时落进 body 槽（既塞了个数字进请求体又丢了超时）；现已改为 `apiPost(url, undefined, timeout)`，仅 `/api/maintenance/checkup` 一处受影响，未流入任何已发布版本。
- 验证：`./build.sh --dev` sha256 `3aebcbdb2f23` 三处一致、dev api 200；`/mixins/*.js` 经 EmbeddedFileProvider 直接 200（`wwwroot\**\*` 递归嵌入，子目录无需改 csproj）。浏览器实测：5 个 mixin 全局到位、`$options.mixins` 长度 5、**`methodCount` 215 与拆分前逐名一致**、mixin 方法在实例上 0 缺失；library/actors/tags/scrape/settings 五个 section 正常，设置页 checkup/net/routes/scrape/cover 五个分页的懒加载全部跨 mixin 边界成功（体检报告 `movieCount:6 noMeta:1`、网络诊断 37 行、路由 7 类）。写路径全绿：`POST /api/movies/43/locks` ×2 → 200（服务端先存 `["title"]` 再清空，列表行回写同步）、`PUT /api/scrape/routes` → 200（幂等重写 draft 不变）、`PUT /api/plugin/sidecar/autostart` ×2 → 200（改回原值）、`POST /api/maintenance/checkup`（body 传 `undefined`）→ 200、`apiDel` 探测不存在 id → 404 且抛标准错误文案（证明 DELETE 路由形状正确）。真实改名往返 `ハイビジョン → ハイビジョンZZTEST → 改回`：count 2 保留、标签总数 107 前后一致、`sel` 重映射到新名、toast 文案正确、演示库复原。每一轮零控制台错误/警告。单元测试 120/120 全绿。
- **P2 八项至此全部完成。** 未做：publish-v2（用户真实库）未重启，仍在跑旧版本。

## 2026-12-17（P2 续：轮询合并、静默失败补提示、库体检入口）
- **`/api/scrape/jobs` 只保留一条 2s 轮询**：详情抽屉重刮进度改挂到 `loadJobs` 的同一次结果上（`detailWatch` + `tickDetailScrape`），`detailScrapeTimer` 删除；终态时的 `flushMeta` 与 `loadJobs` 自己那次互斥，不会双份重拉 meta。
- **启动不再白拉一次全量 meta**：`jobsPrimed` 挡住首轮把历史 done 计数当成「刚刮完」；配合分区拆分，片库页现在只拉 tags+facets（实测 `metaLoaded.actors=false`）。
- **轮询/刷新失败补提示**：`loadJobs` 与导入 tick 的静默 catch 改走 `pollErr`（同类 30 秒一次）；详情刷新失败、合并后刷新失败各自出 toast。
- **库体检入口**：设置页新增「库体检」分页 + `POST /api/maintenance/checkup?fix=`，只读报告含孤儿封面文件 / 重号组 / 坏头像 / 无封面 / 缺元数据 / 无番号 / 悬挂关联行 / 删除快照数，`fix=true` 才动手；`PurgeOrphanFiles` 拆成 `ScanOrphanFiles` + `DeleteOrphans` 复用扫描逻辑。
- 验证：`./build.sh --dev` sha256 `667531a5c4ce` 三处一致、dev api 200；`POST /api/maintenance/checkup` → 200 `{movieCount:6,noMeta:1,orphanFiles:0,dupGroups:0,missingAvatars:0,trashSnapshots:7,applied:null}`；浏览器进「库体检」分页 8 个统计格与 API 一致、`cuClean` 时「修复」按钮禁用、零控制台错误；片库页筛选弹窗实测 noMeta 6→1 部、年份区间 6→5 部、胶囊可点清除、sort=release/duration 顺序正确。单元测试 120/120 全绿。
- 剩余 P2：前端拆文件 + 统一 fetch 封装（app.js 仍是 2600+ 行单根组件）。

## 2026-12-17（P2：刮削自动重试、列表筛选表达力、/api/meta 分区）
- **error_kind 驱动自动重试**：`FinishJobAsync` 失败写回后 `ScheduleAutoRetry` 登记，`KickJobsRunner` 在 paused 早退后挂 `AutoRetryDuePass`（借前端 2s 轮询驱动、30s 节流）；手动「全部恢复」清零计数，`ClearJobsByStatus` 同步摘除登记。新增 settings `auto_retry_transient`（默认开）/`auto_retry_max`（默认 2）/`auto_retry_counts`/`auto_retry_rl_until`，均不加列。
- **sidecar 超时**：`SidecarLookupAsync` metadata 调用 per-request 90s CTS，超时归类 `timeout`；全局 200s 保留作硬顶（`/api/compare` 用 150s CTS）。
- **排序/筛选表达力**：`year` 单值 → `yearFrom/yearTo` 区间，新增 `maxRate/minDur/maxDur/noPoster/noMeta` 与 `release/duration/random` 排序，默认改 `created_at DESC` 并补 `idx_movies_created_at`；前端收成单个「筛选」弹窗 + `advChips` 胶囊。
- **/api/meta 拆三分区**（tags/facets/actors，各自缓存、共用 `_metaVersion`），旧整包端点直接删除（前端是唯一消费者，无测试引用）。
- 验证：`./build.sh --dev` sha256 `f45f9a35861e` 三处一致、dev api 200；`/api/meta` → 404，三新分区 → 200 且键集正确；`sort=release/duration/random/code` 均 200；`noMeta=true` 命中 1 部（duration=0）、`minDur=1` 5 部、`yearFrom=2020&yearTo=2030` 5 部、`noPoster=true` 0 部、`maxRate=0.1` 6 部（demo 库评分全 0，符合预期）；`/api/movies/ids?noPoster=true` → `{ids:[],total:0}`。单元测试全绿（MovieLibrary.Tests）。
- 未做：publish-v2（用户真实库）未重启，仍在跑旧版本。

## 2026-12-16（片库检索口径与数据安全加固 P0+P1）

- **演员关联表 `movie_actors`（P0，口径统一 + 走索引）**：此前演员 facet 计数在 C# 里按 5 种分隔符 split `movies.cast`，筛选却用 `cast LIKE '%name%'`——两套口径会出现「演员墙显示 12 部、点进去 13 部」，短名还会被长名子串误命中，且 LIKE 用不上索引。现在 `/api/meta` 演员聚合、`BuildMovieFilter` 的 cast 条件、演员详情页作品查询三处统一走关联表精确匹配（新增 `idx_movie_actors_name`）。写入 chokepoint 是 `Api.ReplaceActors`，InsertMovie / PUT /api/movies/{id} / 刮削写回都调它；刮削路径传的是**实际落库的 cast**（`cmd.Parameters["$cast"]`）而非刮削结果，锁了 cast 才不会把站点值写进关联表。存量库由 `Program.cs` 的 `Api.BackfillMovieActors(db)` 一次性回填（settings `movie_actors_backfilled` 标记）。
- **回填曾把应用挡在启动之外（已修）**：首版把逐行回填包在 `conn.BeginTransaction()` 里，而 `ReplaceActors` 自建的命令没绑这个事务，`./build.sh --dev` 直接 exit=7、`dev api: 000`、`movie-library.log` 一条新日志都没有。用 node:sqlite 只读排查：`movie_actors` 表与 `locked_fields` 列都建好了（说明 `new Db(...)` 成功）但表里 0 行、标记也没写，据此定位崩在回填内部。修法：去掉显式事务改逐行自动提交，整体包 try/catch 只 Warn「演员关联表回填失败，将在下次启动重试」且**故意不写标记**——万级库包大事务会让首启卡数秒且失败即全丢，而回填失败绝不能阻止应用启动。
- **影片字段锁 `movies.locked_fields`（P0）**：13 个可锁字段（白名单 `Api.MovieLockableFields`），刮削写回时按锁保留 `old.*`。此前任何一次重刮（单片重刮、retry-all、死号复查窗口）都会把手工改对的标题/演员/发行日无条件冲掉，而批前备份只能整库回滚救不了单条；演员侧早有同机制，影片侧没有。rating/review/comment 不入白名单——刮削本来就保留它们，锁了是空操作。新端点 `POST /api/movies/{id}/locks`，编辑弹窗底部「字段锁」胶囊行（仅 `modal.mode==='edit'` 渲染，手动输入/刮削弹窗不出现）。
- **删除快照与恢复（P0）**：单条 DELETE 与 batch-delete 现在把行数据 + tags/actors/attachments 落成 `backups/delete-<时间戳>/movie-<id>.json`，`posters/{id}` 目录整体 `Directory.Move` 进快照而不是删掉（只恢复 db 行的话封面已经没了，等于恢复出一堆没封面的条目）。批前在线备份是整库级且不含 posters，救不了单条误删。保留最新 30 份（`TrashKeep`）。新端点 `POST /api/movies/restore` 按 `{dir, ids}` 精确还原：dir 必须是单段 `delete-*`（挡路径穿越，实测 `../../publish-v2` → 400），列名按 `PRAGMA table_info(movies)` 白名单，影片用**原 id** 重插（movies 是 AUTOINCREMENT 故 id 不复用，且 path 里嵌着 `/posters/{id}/`），attachments 不指定 id（自增 id 可能已被占用）。删除接口回传 `restoreDir/restoreIds`，前端 toast 给 12 秒「恢复」按钮，确认文案不再宣称不可恢复。
- **制作商维度接通（P1）**：`movies.company`（amane `studio`）此前有列、有 `idx_movies_company`、刮削也在写，但没有 facet、没有筛选参数、没有任何浏览入口，只能靠搜索框 LIKE 命中；「发行商」分区实际读的是 `labelFacets`（amane `publisher`）。现在 `/api/meta` 出 `companyFacets`、`/api/movies` 与 `/api/movies/ids` 收 `company=`，发行商分区顶部加「发行商 / 制作商」胶囊 tab 复用同一套 actor-grid（按用户选定方案，不新增第 7 个侧栏项、也不降级删索引）。
- **批次报告接入前端 + 时间窗 + 按站聚合（P1）**：`/api/scrape/report` 此前**没有任何前端调用方**。刮削页新增 `.sj-report` 面板：时间窗（全部 / 近 1 / 7 / 30 天，`?days=`）+ 摘要行 + 按站表（查询/命中/空/错/命中率/P50/主要失败原因）。按站数据解析自 `movies.scrape_report.perSite`，`status=='unregistered'` 的站不计入分母（根本没被查过，算进去会稀释命中率）。报告按需拉取，不跟 `/api/scrape/jobs` 的 2 秒轮询一起跑。
- **封面与剧照并行（P1）**：封面落盘（base64 解码 + 缩略图生成，全程用自己的连接）与剧照下载（网络，内部并发 6）互不依赖，改为并行；`AddSamplesAsync` 仍留在原线程独占 conn——`SqliteConnection` 不是线程安全的，两个任务共用一个连接会炸。
- UI 实测中发现并修掉两处自己引入的缺口：①`.active-filters` 只给 cast/label 加了胶囊，按制作商筛选后列表被筛到 1 部却看不出被筛了、也没法一键清除，补 `filters.company` 胶囊；②`toggleMovieLock` 只 POST 不回写内存列表行，而列表是加锁前抓的，同一会话内重开编辑弹窗会显示旧锁态（实测 API 已返回 `["cast"]` 而弹窗胶囊全暗），用户以为没存上再点一次就等于解锁，改为成功后同步 `this.movies` 对应行。
- 验证：API 层（company facet 5 / label facet 4 与 `?company=` 计数一致；locks 白名单过滤掉 `bogus`；删除→`restoreDir`→恢复回原 id 72 且标题可读；穿越 → 400；`report?days=7` 窗口与 9 站数据）+ DOM 层（胶囊 tab 切换时 `facetTitle`、卡片 title、计数、卡片集合四处联动，点制作商卡片跳片库并筛出 1 部；字段锁 13 个胶囊、点击 → `POST /api/movies/39/locks 200`、ON 态琥珀渐变 + `--accent-ink` + 600 字重、手动输入与刮削弹窗确认无 `.lockchips`；批次报告 4 个时间窗胶囊 + 摘要 + 10 行表格，javdb 9/7/2/0 · 77.8% · P50 1826ms 与接口逐字一致，0% 命中率吃到 `td.bad`；单条与批量删除的 toast「恢复」点击后分别还原 1 部 / 2 部且 id 与 cast/company 无损）。测试用的 3 部临时片已删除、39 号锁已清空，演示库回到 6 部。
- 环境限制：内置浏览器面板未显示（`visibilityState=hidden`），截图不可用，故全部走 DOM 与 `getComputedStyle` 数值断言而非视觉确认。两个隐藏页特有现象需注意——rAF 与 setTimeout 被节流使 Vue `<transition>` 收尾极慢（`waitForStableDom` 会因此超时丢返回值，改分步短脚本）；`.chip` 的 `transition: .15s` 让 color/border/font-weight 冻结在旧值而不可动画的 `background-image` 立即生效，一度看似「ON 态与 OFF 态样式完全相同」，注入 `transition:none` 复测即证实是环境假象、非代码缺陷。
- 遗留（P2，本轮未动）：排序/筛选表达力（`added` 实际映射 `m.id DESC`、缺 release_date/duration/随机排序与评分年份区间）、`/api/meta` 按分区拆分、前端文件拆分与统一 fetch 包装（约 30 处重复 JSON POST、9 处静默 catch）、两个 2 秒 `/api/scrape/jobs` 轮询合并、基于 `error_kind` 的指数退避自动重试、sidecar HTTP 超时收紧（当前 200s vs sidecar 自身 25s/20s）、`PurgeOrphanFiles`/`MergeDuplicateMovieCodes` 的库体检入口。
- 说明：publish-v2（真实库）本轮未重启——两实例共用 8931 端口互斥，dev 占着；新 dll 已随 build.sh 拷入 v2（sha256 三处一致），其 48 部片的演员关联表回填将在下次启动时同步执行一次。

## 2026-12-10（修复：嵌套 transition 吞掉影片弹窗）

- 用户实测顶栏「刮削」点了没反应。根因：对比来源弹窗被包进了影片弹窗外层 `<transition name="fade">` 的**内层**（66f8379 引入的嵌套），Vue 的 Transition 只渲染单个子节点，于是 `modal.open=true` 时影片弹窗（刮削 / 手动输入 / 编辑三用）整块不渲染，`#app` 下只剩 sidebar 与 main-wrap。修法：删掉内层那行 `<transition>`，在影片弹窗前另起一个，两个弹窗各自独立包一层（transition 总数 8 不变，配平校验通过）。
- 排查教训：先前把「弹窗不渲染」归因于隐藏标签页 rAF 冻结，打了 rAF polyfill 复测仍不渲染才排除环境因素；再用 `git blame` 定位到内层 transition 是当天 66f8379 加的、外层自 1bcfa47 就在。transition 类问题先做两件事：polyfill rAF 复测 + blame 结构行。
- 验证（v2 真实库，只读、零写入）：build.sh sha256 三处一致 `03939f61e6b0`，v2 重启后 DOM 级实测——刮削弹窗正常渲染（h3「刮削作品」+ 番号输入框 + 齿轮）、齿轮点击后弹窗关闭并跳到设置页「刮削」分页（侧栏高亮、三块内容齐）、手动输入弹窗正常、对比来源 overlay 独立渲染与关闭正常、全部关闭后 `#app` 无残留 overlay。

## 2026-12-10（设置改为整页 + 顶部胶囊分页）

- 设置从弹窗改整页：侧栏「设置」不再调 `openScrapeConfig` 弹 `.cfg-modal`，改为一级 section（`section==='settings'`，带选中高亮）；`openScrapeConfig` 更名 `loadSettings`（进入 section 自动拉 `/api/scrape/config` + `/api/plugin/sidecar` + `/api/cover-crop`），新增 `gotoSettings(tab)`（刮削弹窗里的齿轮改为关弹窗 + 跳设置页对应分页）与 `setSettingsTab(tab)`（切分页清掉上一页的行内提示）。删除 `scrapeCfg.open` 与「保存成功 700ms 自动关弹窗」逻辑，提示改为行内 `.cfg-msg` 常驻。
- 顶部横向胶囊分页两页：**刮削**（后端分段 sidecar/Amane、Amane 服务地址/Token/程序路径仅在该分支出现、批量并发数、sidecar 插件区块：状态/启停/重启/刷新/跟随主程序/日志尾）与**封面**（裁切前缀规则增删改 + 可视化入口 + 空态提示 + 保存并重生成小 cover）。可视化裁切编辑器仍是弹窗（需大图拖拽），覆盖在设置页之上。
- 样式：新增 `.st-page/.st-top/.st-tabs/.st-body/.st-sec/.st-fields/.st-num/.st-actions/.st-empty/.st-sub/.st-spacer`（白卡 `--panel`、860px 居中、12px 圆角、胶囊沿用琥珀渐变），删除废弃的 `.cfg-modal/.cfg-crop/.cfg-plugin`；裁切规则输入框原先吃浏览器默认样式，补成与 `.field input` 一致（`--surface` 底 + 9px 圆角 + focus 琥珀描边）。后端 API 与数据结构未动。
- 验证：build.sh sha256 三处一致（`ad1a436a0736`），publish-dev 与 publish-v2 均已部署。dev 实例跑通全链路——分页切换、Amane 分支三字段出现且插件区块隐藏、「保存并测试」回 `sidecar 连接成功` 且页面不再自动关闭、插件区块实时显示运行中 + pid、非法宽度比例触发行内红字校验、可视化弹窗进出、切分页清提示，全程无控制台报错。v2（真实库）只做只读校验：设置页 860×640 在 1068px 内容区居中（左右各 104px）、刮削分页回显 backend=sidecar / 并发 4 / sidecar 1.0.0·amane 0.33.0·端口 18999（未运行，符合按需拉起）、封面分页回显 FC2-PPV w=1，未做任何写入。
- 环境限制与遗留隐患：内置浏览器后台标签页 rAF 冻结、指针通道不可用，故验证走 DOM 事件驱动且无法截图；该环境下影片（刮削/编辑）弹窗渲染不出来——当时判断与本次改动无关，事后证明是真回归（嵌套 `<transition>` 吞掉兄弟弹窗），见上方「修复：嵌套 transition 吞掉影片弹窗」一条。

## 2026-12-10（sidecar 批量刮削加固 P4：批前在线备份 + 批次度量报告）

- 批前在线备份（新增 `Api.Backup.cs`）：POST `/api/scrape/jobs` 在插入任务前同步调 `BackupBeforeBatch`，用 SQLite online backup API（`SqliteConnection.BackupDatabase`，服务不停）把 `movies.db` 快照到 `<实例>/backups/batch-<时间戳>/movies.db`；产物经 `wal_checkpoint(TRUNCATE)` + `journal_mode=DELETE` + 末道删 `-wal/-shm/-journal` 收敛成**独立单文件库**（可直接 sqlite 直读，不残留半日志文件），随后 `PRAGMA integrity_check` 非 ok 即丢弃，随行 `manifest.txt` 记 backup_at/source/movies/batch_codes 便于对账。阈值与开关走 settings（`prebatch_backup` 默认开、`prebatch_backup_min` 默认 20），`_backupInFlight` 防并发，失败只 Warn 绝不阻断刮削。`Db` 暴露 `DbPath` 供定位实例目录。
- 批次度量报告：新增 GET `/api/scrape/report`（`BuildScrapeReport`），聚合 scrape_jobs 与 `movies.scrape_report`，返回 `{totals,finished,hitRate,errorKinds,wallMs,scrapeMs,covers,stills,retryable,retryableCodes,failedItems(≤500)}`。`wallMs` 为入队→终态墙钟（含排队等待），`scrapeMs` 为单片纯刮削延迟（取 `scrape_report.totalMs`），两组都给 `{sample,avg,p50,p95,max}` 分位；`errorKinds` 按 P2 的 `scrape_jobs.error_kind` 分组；`retryable`/`retryableCodes` 排除 `not_found`，与「全部恢复」跳过死号同口径。Api.cs 注册 `MapBatchEndpoints`。
- dev 实例验证：40 番号样本（含大量故意无效号）触发备份并核对——备份 integrity ok、journal_mode=delete、单文件、新列齐备、批前 7 片数保留；报告 `errorKinds {not_found:*}` 全部死号正确归类、`retryable 0`（not_found 不参与回灌）、`scrapeMs` P50≈4.2s / P95≈4.3s（真实单片刮削延迟，与历史 sidecar 计时一致）、`wallMs` 因 4 并发排队而偏大（符合预期）。清理验证期的临时备份。构建部署 sha256 三处一致（`a68547adfafd`）。
- 说明：本轮验证用样本番号跑通"备份→刮削→分类→报告→回灌清单"整条流水线并确认指标口径，未对用户真实片库做 200-300 番号实跑（无当日清单、且属重活）；安全网与度量已就绪，可直接对接用户的每日真实批次。

## 2026-12-10（sidecar 批量刮削加固 P3：演员多站并发 + 补刮退避）

- 演员多站并发抓取：`scrape_actor` 各站由串行 for 改为 `asyncio.gather`（N 站不再累加 N×单站耗时），合并顺序只由 `ACTOR_SITE_PRIORITY` 决定、与完成先后无关，故输出不变；限流仍走进程级 `LIMITERS`，并发对同站仍受 2.0 req/s 约束。实测三上悠亜：wall 6.2s vs 各站耗时之和 ~19s（约 3×），连跑两次 `actor` 合并结果 sha256 一致（`2343d910cf192518`），六站 avbase/javdb/minnano/wikipedia/gfriends ok、theporndb empty。`/v1/health` 的 `features.actor_concurrent` 回显。
- 演员补刮退避：`actor_info` 加 `scraped_at`/`fail_count`（建表 + 启动迁移）。新增 `RecordActorAutoScrapeAttempt`，仅在自动补刮路径记账（成功清零、失败 +1，异常不计以免后端抖动误伤死号判定）；`ActorNeedsAutoScrape` 见 `fail_count >= 3` 即跳过。万级片库批量刮削时查无此人的演员不再被反复入队白打后端；手动刮削不受退避拦截且成功会重置计数。dev 实例迁移确认两列已建。

## 2026-12-10（sidecar 批量刮削加固 P2：字段来源钉死 + 溯源落库 + 失败分类重试）

- 发行日按 `FIELD_PREFER` 钉死来源：`scrape_core.FIELD_PREFER`（默认 `{"release": ["dmm","official","javdb"]}`）经 `compile_priority(route, prefer, exclude)` 前置到字段链首，`_resolve_scalars` 取第一个非空值，发行日恒取 dmm，消除各站返回快慢导致的 dmm/official/javdb 间漂移（零额外请求）。请求级 `field_priority`（逐字段替换）/`field_blacklist`（剔除，胜过 prefer）经 GET query（JSON）或 POST body 传入；`/v1/health` 的 `features.field_priority`/`field_blacklist` 翻为 True 并回显 `field_prefer_default`；响应加 `field_priority`/`field_blacklist` 实际生效链。单元验证：release 链恒为 `[dmm, official, javdb, ...]`，title 等未钉字段保持 route 默认序，override/blacklist/非法输入均正确。
- 刮削溯源落库：`movies` 加 `field_sources`/`scrape_report` 两列（`TEXT DEFAULT '{}'`，建表 + 启动迁移），成功入库时写入各字段来源映射与紧凑抓取报告（content_type/route/sites_queried/failed_sites/total_ms/per_site 摘要）；两列**不进 MovieDto/列表 API**，避免万级片库列表膨胀。回读实测 SNOS-063：release=2026-01-09、field_sources 全字段来自 dmm、scrape_report 含四站 ok 与各自耗时。
- 失败分类重试：`scrape_jobs` 加 `error_kind`（建表 + 迁移），`Api.Sidecar.cs::ClassifyErrorKind` 按 `per_site.reason` 归类为 `not_found`/`timeout`/`rate_limited`/`parse`/`network`/`unknown`（各站全 not_found/no_usable_metadata 才算死号 not_found，否则取最可重试的瞬时类）；`ScrapeLookupResult` 以 `init` 属性携带 FieldSources/ScrapeReport/ErrorKind（不动既有位置构造器），`ScrapeAutoResult`/`FinishJobAsync` 透传写库。**「全部恢复」跳过 `error_kind='not_found'`**，只重排瞬时故障。实测 ZZZZBOGUS-999 四站全 empty → ek=not_found，retry-all 仅重排 unknown 的旧失败行、not_found 行原地保留。
- 契约自检 21 硬 + 3 软全绿；构建部署 sha256 三处一致。已知限制：钉的是来源顺序不是可用性——dmm 当次恰好没返回 release 时 official 的值仍会兜进来（SNOS-063 实测 dmm 健康=01-09、dmm 偶发空=official 01-13），属源可用性问题，重刮即恢复。

## 2026-12-10（sidecar 批量刮削加固 P1）

- 限流改进程级共享：新增 `SharedRateLimiters`/`_HostBucket`（`threading.Lock` + `time.monotonic()` 预约时间片，跨线程跨事件循环安全），默认 2.0 req/s/host 对齐 amane `SiteConfig.rate_limit`；原先每请求新建 `RateLimiters(default_rate=5.0)`，批量并发 N 等于对同站 N×5 req/s。实测 4 线程各自事件循环共 8 次 acquire 耗时 3.50s（=7×0.5s），符合预期。
- 路由改按内容类型：`route_for_code` 用 amane 原生 `infer_content_type`，HEYZO/1pon/300MIUM/MD0165/Vixen 等不再一律走有码路由；对 `infer_content_type` 的 WESTERN 兜底加闸（只在番号带 YY.MM.DD 日期尾时才认欧美），认不出的形态退回 CENSORED 保住 dmm。15 个番号形态实测分类正确。
- 单站超时：`TimedCrawler` 外层 `asyncio.wait_for(25s)`，`WebClient` 收 `timeout=20 / max_retries=1`，慢站不再拖住整次 `asyncio.gather`（原先最坏 30s×3 次重试）。
- `aggregate` 传 `deferred_sites`：按 crawler profile 的 `SourceTrait.NEEDS_PARTIAL` 算出第二段站点，official 终于能拿到 `partial_result.studio` 走厂牌别名解析（SNOS-063 实测 official 由 empty 转 ok）。
- 可观测性：`per_site` 加 `route_index`/`reason`（取 amane `FailureReason`）并按路由顺序稳定返回；响应加 `content_type`/`route`/`default_route`/`deferred_sites`/`has_title`/`has_any`/`warnings`；`/v1/health` 加 `features` 能力开关；`/v1/actor` 支持 `sites=`；`/v1/image` 的日志 query 脱敏。
- 版本收口：sidecar `3.0.0-alpha.1` → `1.0.0`，启动日志回显限流与超时配置。契约自检 21 硬 + 3 软全绿；真实网络冒烟 ABP-340（4.1s，release 2017-11-02 来自 dmm）、SNOS-063（4.4s，release 2026-01-09 来自 dmm）、不存在番号四站全 `empty/no_usable_metadata` 且 `found=false has_any=false`。

## 2026-12-09（sidecar 转正）
- sidecar 内置插件化：主程序按需自动拉起/回收 sidecar（`Api.Plugin.cs`，`/api/plugin/sidecar` 状态/启停/跟随主程序），免 bat 直接运行 exe；只回收自己拉起的进程。
- 设置面板新增“刮削后端”分段切换（sidecar / Amane）与 sidecar 插件区块（状态、版本、端口、pid、启停/重启、日志尾、版本漂移提示）。
- publish-v2 转正为 sidecar 正式版（重建 venv + amane 0.33.0，21 硬 3 软契约全通过）；publish-v3 验证完毕退役，其库已存进当日备份快照；publish-dev 仍为脱敏开发板。
- amane 内核升级流程规范化：`sidecar/update-amane.sh <version>`（sha256 校验、精简树、依赖差异报告、整目录替换、契约冒烟、失败自动回滚、写 amane-lock.json/version.json）+ `sidecar/check_api.py` 导入契约自检。
- 修复刮削日期少一天：升级 amane 0.29.0 → 0.33.0（DMM `deliveryStartDate` 由 UTC 瞬时值改按 JST 取日），SNOS-054/059/063 与 Amane 应用库逐一对齐。
- 修复影片演员名带括号别名：`scrape_core` 出口用上游 `split_actor_aliases` 剥离，规范名入 cast，别名保留在 `aliases`。
- 端口解析改为 `ML_PORT` > 设置 `listen_port` > 8931，占用时依次试 +1…+5 再退随机口；build.sh 收窄到 dev/v2 并同步 sidecar 源码。
- 修复 sidecar 变僵尸：主程序被强杀后遗留的 python 仍占着 18999 却不再应答（venv 的 python.exe 只是转发 stub，真实解释器是其子进程；父进程没了以后写日志的管道断掉，请求线程卡死，Windows 的 SO_REUSEADDR 又让新进程“绑上”同一端口收不到连接）。现在子进程入 Job Object 随主程序一起回收，日志改由 sidecar 自己写文件（SIDECAR_LOG），启动前按归属回收占端口的遗留进程。
## 2026-12-09

### 新增
- **系列改名规则**：新建 `series_rules(source,target)`（启动迁移建表），`/api/series/rename` 改走 `ApplySeriesRules`——事务内更新存量、写入规则、并把原先指向旧名的规则重链到新名；写入路径（`BindInput` 与文件夹导入的兜底系列）统一经 `MapSeries` 按大小写不敏感映射，今后导入/刮削遇到旧系列名自动落到新名。新增 `/api/series/rule/delete` 撤销单条规则（只停后续映射，不还原已改过的存量），系列删除仍只清存量、不记规则。`/api/meta` 增出 `seriesRules`，规则页拆「标签规则 / 系列规则」两段各带解除；`make-demo-db.py` 清空 `series_rules` 与 `tag_hidden` 防真名泄进演示库；补 2 项用例（共 39 全绿）
- **已删除标签管理页**：标签管理在「分组」之后新增独立的「已删除」页，列出隐藏标签名与实时关联影片数；点击勾选后可批量操作，另给「彻底清除所选」出口（新增 `/api/tags/purge`，仅接受已隐藏的名字，真删 `movie_tags` / `tags` / `tag_group` / `tag_rules` / `tag_hidden` 并同步剪枝复合成员）；顶部统计随页签切换显示已删除量与关联总量
- **片库批量删除**：筛选栏新增单个图标按钮切换「批量选择」模式——模式内卡片右上角的删除按钮换成勾选框，点卡片即勾选/取消（不再打开详情），选中卡片描边高亮；上方工具条给已选数量、全选、清空、删除所选、退出五个动作，其中全选按当前筛选条件取全部匹配项（含未翻页部分，无筛选即全库），切换列表视图或退出模式自动清空勾选。后端新增 `GET /api/movies/ids`（复用 `BuildMovieFilter`，不分页返 id 列表）与 `POST /api/movies/batch-delete`（逐条独立提交，重复 id 与不存在/已删的计入 `skipped`），并把单片删除与批量删除共用的软删除抽成 `SoftDeleteMovie`（标记 `deleted_at` + 封面目录移入回收站）；删除前一次确认，完成后刷新列表与 meta 并提示可去回收站恢复
- **刮削完影片自动补刮演员资料**：直接刮削与批量任务队列两条路径入库成功后，若主演缺演员资料（无记录，或 `amane_id` 为空且生日/身高/三围/罩杯/性别/出生地/简介全空），后台静默补刮；抽取 `ScrapeActorByNameAsync` 共用手动端点与自动补刮逻辑（`autoMode` 区分：手动遇同名多命中仍返候选列表让用户选，自动模式一律静默跳过不猜测），去重字典防并发重复触发，`Task.Run` 后台执行不阻塞刮削响应，已锁字段不受影响
- **批量刮削暂停与取消**：全局闸门 + 单条控制两层。全局暂停存 settings `scrape_paused`（启动经 `LoadJobsPaused` 恢复，进程内 `Volatile` 读写），只停止认领新任务、不打断在途，`KickJobsRunner` 入口与 worker 循环双重让路，演员补刮 drainer 同步停手；新增 `/api/scrape/jobs/pause` 与 `/resume`（resume 后补踢 runner 与 drainer）。单条取消用进程内 `ConcurrentDictionary<int, CancellationTokenSource>` 注册表，令牌贯穿 `ScrapeAutoAsync → LookupAsync → AmaneLookup / SidecarLookupAsync → MapMetaAsync 下载 → AddSamplesAsync`，Amane 路径额外 best-effort 调 `POST /api/tasks/batch {action:"cancel", task_ids:[…]}` 释放远端 worker 槽（sidecar 是同步接口、无取消端点，只能断本侧请求）；拿不到令牌的任务与排队/暂缓行直接 `MarkJobCancelled` 落 `cancelled` + 「已取消」。单条暂停定为 `hold` 态：`/jobs/{id}/hold` 只在 `queued ↔ hold` 之间切换，认领 SQL 只看 `queued` 故天然被跳过，`running` 行返 409 提示改走取消。`FinishJobAsync` 的写回 UPDATE 加 `AND status='running'` 闭合「取消与写回」竞态；`/jobs/cancel-all` 批量取消 `queued/hold/running`；`jobs/clear`、入队去重与删除提示同步认 `cancelled`/`hold`；载荷加 `paused` 与 `counts.hold/cancelled`，排序优先级 进行中 → 排队 → 暂缓 → 失败 → 已取消 → 完成。补 7 项用例（共 59 全绿）
- **失败任务一键全部恢复**：失败列头新增 `.icon-btn.retry` 图标按钮，走新端点 `POST /api/scrape/jobs/retry-all` → `RequeueFailedJobs`，把 `fail` 与 `cancelled` 一次性按单条 retry 的同一套字段重置（`status='queued'`、`covers/stills=0`、`message/finished_at` 清空）排回队列并 `KickJobsRunner`；前端 `retryAllJobs()` 先报数确认再刷新。SQL 从端点里抽成 `Api.Scrape.cs` 的 internal static（与 `MarkJobCancelled`/`ToggleJobHold` 同一层次）以便直接测；补 2 项用例（共 61 全绿）

### 修复
- **卡片与抽屉的系列/标签小胶囊点了没反应**：`index.html` 里卡片（网格 + 列表两个视图）的 `@click.stop="setSeries(m.series)"`、`setTag(t)` 和详情抽屉里的同名调用，指向的是 app.js 中从未定义的方法，Vue 生产版只留一条警告，表现就是小胶囊看着能点、实际什么都不做。改成直接复用已有的 `pickSeriesView`（系列选中/再点取消）与 `pickTagView`（标签进 `filters.tags` 多选），不新增重复方法。dev 实测：点卡片系列胶囊列表按该系列收窄且系列下拉同步选中、再点恢复全量；点标签胶囊出现「标签 ×」芯片、点芯片清除；抽屉里点系列/标签同样生效并收起抽屉，控制台无报错
- **详情页大 cover 存成了裁切小图**：Amane 的字段命名与直觉相反——`thumb` 是未裁切的全幅封套（约 800x538），`poster` 是右侧正面裁切图（开启 `crop_poster` 时更是 Amane 现裁的内部图，约 379x539）。旧逻辑 `poster_url` 优先、`thumb_urls` 只在最后兜底，于是大 cover 存进来就是小 cover，裁切启发式再也不会触发。封面选取从 `AmaneMapResult` 抽成 `AmaneCoverCandidates` + `PickCoverBytesAsync`：候选顺序改 thumb_url → thumb_urls → poster_url → poster_urls（去重保序），逐个下载并用 `IsFullCover`（横竖判定与 `MakeThumbnail` 同阈值 w*5>=h*6）取第一张横版全幅，最多试 6 张，全无横版时才拿第一张竖版兜底；物化资源（"/" 开头）直连、外链仍走 `/api/resources/proxy`。dev 实测 ABF-384 刮削封面由旧版 1032x1477 竖版正面变 2184x1477 全幅封套，入库后小 cover 正常裁出 368x541 右侧窗口；补 3 项候选顺序用例（共 42 全绿）
- **片库删除改为直接删除**：不再写 `deleted_at` 软标记、不再把封面目录搬进 `recycle/`。单片 `DELETE /api/movies/{id}` 与批量 `POST /api/movies/batch-delete` 统一走新的 `HardDeleteMovie`（删 `movies` 行 + 显式清 `movie_tags`/`attachments` + 整目录删 `posters/{id}`，目录删除失败只记日志不阻断）。回收站那套 `SoftDeleteMovie`/`MoveMovieFolderToRecycle`/`RestoreMovieFolder`/`RestoreMovie`/`RecycleRoot`/`CleanupRecycleBin` 与两个 restore 端点、启动与每 6h 的定时清理一并移除；前端删除前加一次「不可恢复」确认、去掉删除后的「撤销」toast，批量删除文案同步改为彻底删除。`deleted_at` 列与各处读出口过滤保留（存量恒为空）。v2 真实库回收站里的 213 部存量（含 1611 条标签关联、2331 条剧照）经用户确认后一次性清空，dev 库同步清掉空的 `recycle/`

### 优化
- **演员详情页右栏与长内容收容**：`.ad-body` 从「左字段 + 右点评」两列改判为「左演员信息 / 右曾用名 + 点评」——别名原先挤在左列字段行里（`、` 拼接加 nowrap 省略号，长名单根本看不到），现移到右栏独立块 `.ad-alias`，沿用 `.minitag` 紧凑型胶囊；`.ad-right` 取 `flex: 1 1 320px; max-width: 560px` 纵向排曾用名与点评，窄窗口（≤720px）随 `.ad-body` 改纵向并解除 `max-width`。收容按用户选项定为两处不同形态：曾用名胶囊流折叠时限两行（`.ad-chips.clamp{max-height:50px;overflow:hidden}`）并在下方给「还有 N 个」虚线胶囊，点评框折叠时 `-webkit-line-clamp: 3` 配「展开全文」，两者都能再点回收起。N 与「是否溢出」不靠字数阈值猜，改成实测：`measureClamps()` 在 `$nextTick` 后取 `.ad-chips` 的 rect，数出 `bottom` 超出容器的胶囊个数，点评则比 `scrollHeight` 与 `clientHeight`；只在折叠态重算（展开态若照算会把刚出现的「收起」按钮自己算没了），触发点是 `openActor`、`toggleAlias` 收起、`saveInfo` 保存后（`resetAdClamps` 一并清状态）。编辑资料与刮削资料两个文字按钮改为图标按钮（复用 `.icon-btn`，`.ad-actions .icon-btn` 取抽屉同款 30x30：铅笔=编辑、云下载=刮削与顶栏刮削同一图形，新增 `.icon-btn.pull` 紫色变体，busy 时置灰且 `title` 显「刮削中…」），进度文字仍走 `.ad-scrape-msg`。首版那颗图标叫 `.icon-btn.scrape`，结果撞上刮削面板的裸类 `.scrape{margin:-4px 0 18px;padding:12px 14px;background…;border…;border-radius:11px}`——按钮白吃了面板的内边距与外边距：svg 被挤到 0 宽（看着就是空按钮），两颗按钮顶边还差 11px。变体改名 `pull` 避开裸类冲突，另补 `.ad-actions .icon-btn{flex:0 0 auto}` 与 `.ad-actions .icon-btn svg{flex:0 0 auto}` 兜住 flex 子项收缩（`.icon-btn` 是 `display:flex`，svg 默认 `flex-shrink:1` 且 min-width 解析为 0）。再按 `getBBox()` 实测做视觉等高：24 格里云下载墨迹高 18 单位、铅笔只有 15.1，同尺寸下铅笔显小一圈，故 `.ad-actions .icon-btn.edit svg` 放大到 18px，最终两枚按钮 30x30 同 top，墨迹高 11.34 对 11.26。dev 实测：10 枚曾用名下窄视口裁出「还有 8 个」、点开全部后按钮转「收起」、把面板撑到 1000px 宽后 10 枚一行放得下则按钮自动消失（溢出判定准确），点评 133px 展开 / 89px 收起双向生效，控制台无报错
- **详情页大 cover 去掉裁切徽标**：大 cover 左上角那块琥珀色「自定义裁切」角标（`crop-badge`，判据 `detail.cropW != null`）连同其样式一并移除，只留悬停才出现的「调整小 cover」按钮；`movies.crop_x/crop_w` 字段与裁切编辑器、清除回落逻辑不受影响
- **片库点演员名跳演员页**：详情抽屉「主演」后的名字由「按此演员筛选片库」改为直接进演员详情页——`goCast` 不再写 `filters.cast`，改成先 `openActor(name)`，取到资料才切 `section='actors'` 并收起抽屉（查无此人时保留抽屉只弹提示，不会把人甩到空页）。新增 `actorReturn` 记来源影片，演员页左上返回按钮随之改提示「返回该片详情」并回到片库重新打开同一部片的抽屉；从演员页作品网格进抽屉再点演员名则不设返回锚点，仍按原样回演员墙。按演员筛选的入口挪到演员页「共 N 部作品」上（新的 `filterByActor`，悬停下划线），行为相同但从未被模板引用的死代码 `pickFacet` 一并移除。dev 实测片库 → 演员页 → 返回 → 抽屉复原、演员页 → 筛选片库只剩该演员作品，控制台无报错
- **刮削批量期前端刷新预算**：`loadJobs` 原先每检测到一条 `done` 就 `loadMeta() + reload()`，14000 规模下 meta 聚合要 700ms 以上、单批 200 条就是 200 次全量重建与重渲染。改为「标脏 + 去抖」：有新增完成只置 `metaDirty`，10 秒内的多次完成合并成一次刷新，队列排空或用户主动翻页/切页/开标签管理时立即落地（`flushMeta`），`reload`/`setSection`/`openTagMgr` 都先补一次挂账的刷新，不丢更新。dev 实测 3 条批量任务期间 `/api/meta` 从 3 次降到 2 次（一次去抖触发 + 一次排空触发），列表只重拉 1 次；轮询本身加闲置退避（连续 5 轮无活动后每 10 秒一次）
- **任务列表载荷与队列长度解耦**：`GET /api/scrape/jobs` 从整表数组改 `{items, counts, total}`——`counts` 走一次 `GROUP BY status`，`items` 按「进行中 → 排队 → 失败 → 已完成」优先级 `LIMIT 300`，批量跑时不再把整张 `scrape_jobs` 搬给浏览器。前端列头、侧栏徽标、统计行改用 `jobCounts`/`jobTotal`，被截断时在列头标注「最近 N 条」，清空按钮判据同步改计数；刮削面板 `v-show` 改 `v-if`，不在该页时不再持续 patch 这 300 行
- **刮削任务面板定高 + 图标按钮**：三列 `.sj-list` 从「随任务数增长」改为固定高度内部滚动（`height: clamp(280px, calc(100vh - 320px), 620px)`，`.sj-grid` 去掉 `min-height`，≤900px 单列时降为 `clamp(220px, calc(100vh - 260px), 380px)`），配 `overscroll-behavior: contain` 防滚动穿透到页面、`scrollbar-gutter: stable` 防滚动条出现/消失挤动列宽，批量跑上千条时面板总高不再变。面板内所有文字按钮统一换成既有 `.icon-btn` + 内联 SVG：全局暂停/继续（pause 双竖线 ↔ play 三角，暂停态吃 `.icon-btn.on` 高亮并配「暂停中」胶囊）、取消全部（圆角方块 + 内部 ×，`.icon-btn.del`）、行内单条暂停/恢复（`running` 行 `disabled`）与单条取消（×）、重试（refresh 环）、删除与清空（trash）。尺寸按区域分档 `.sj-top` 30x30/svg 15px、`.sj-head` 与 `.sj-row` 26x26/svg 14px，trash 与 refresh 墨迹占 15-16 格比 pause/× 的 14 格大，故单独压到 12.5px 做视觉等高（靠 `.trash`/`.retry` 图形类定位，不用颜色类 `.del` 承担尺寸，避免同一变体两种图形被一刀切）；`.sj-head .icon-btn{margin-left:auto}` 补位（原规则只覆盖 `.btn`），行内按钮一律 `flex:0 0 auto` 且 svg 同加，防 `display:flex` 容器把 svg 压到 0 宽。`.icon-btn:disabled` 补全局 `opacity:.35; cursor:not-allowed`
- **任务列表再减两行高度**：实测一行 `.sj-row` 高 44px（内容 26px 按钮 + 上下 9px 内边距），故 `.sj-list` 定高整体减 88px——宽屏 `clamp(280px, calc(100vh - 320px), 620px)` 改 `clamp(190px, calc(100vh - 410px), 530px)`，≤900px 单列档 `clamp(220px, calc(100vh - 260px), 380px)` 改 `clamp(130px, calc(100vh - 350px), 290px)`；641px 高视口实测由 380 降到 290。列头与行内的清空/重试图标同批补 `.sj-head .icon-btn.retry svg` 到 12.5px 档，避免列头重试比行内大一圈
- **已取消不再单列计数**：`BuildJobsPayload` 把 `cancelled` 并进 `fail` 返给前端（`counts` 不再带 `cancelled` 字段，`total` 仍按全表求和不受影响），顶部统计去掉「已取消 N」段，失败列头去掉「取消 N」小胶囊、两个清空按钮合成一个（`jobs/clear` 收 `status="fail"` 时一次删 `fail` 与 `cancelled` 两类，走新抽的 `ClearJobsByStatus`）。行内不再挂「已取消」小胶囊——`MarkJobCancelled` 写的 message 本就是「已取消」，胶囊与文字重复，只保留 `.sj-msg.cancelled` 的灰色与红失败区分。前端 `jobCounts` 默认值与 `jobsFinished` 同步去掉 cancelled 项，防双计
- **静态资源缓存分档**：`/posters` 加 `Cache-Control: public, max-age=31536000, immutable`（图片文件名本身带落盘时间戳，URL 即版本），embedded 前端资源改 `no-cache`（仍带 ETag 回 304），部署后旧 `app.js` 不会被 WebView2 继续复用。翻页与来回切页时封面不再重复传图：dev 实测第二次请求 `transferSize` 为 0
- **单片裁切重生成换新文件名**：长缓存下原地覆盖 `thumb_*` 前端看不见，`POST /api/movies/{id}/crop` 改走 `ReserveThumbName`——标准名只用一次，之后 `_rN` 单调递增且不复用浏览器可能缓存过的旧名，落新名后回写 `movies.thumb` 并删旧文件（每片仍只有一张 thumb）。接口响应带回 `thumb`，前端就地替换该卡片与详情数据，不再需要动全局 `thumbVer`；`thumbVer` 只保留在全局前缀规则重生成两处，且从「启动时间戳」改存 localStorage——平时封面 URL 干净无查询串，跨重启也能命中缓存，只有真的全局重生成过才换版本。dev 连续三次改裁验证为 `r3 → r4 → r5`；补 4 项修订号用例与 6 项任务载荷用例（共 52 全绿）
- **详情页动作按钮并入番号行**：抽屉底部的编辑/删除按钮移到番号后面（`.drawer-rows h2` 改 flex 行 + `.dacts` 内联按钮组，30x30 与标题垂直居中对齐），底部 `.drawer-actions` 区块与其样式一并删除，长标题（无番号时显示片名）靠 `flex-wrap` 自动换行不挤压按钮
- **片库每页满 6 列 5 行**：`pageSize` 25 → 30，片库网格从随宽度浮动的 `auto-fill minmax(190px)` 改固定 6 列（`.grid.cols6`，≤1240px 降 4 列、≤760px 降 3 列），30 部正好铺满 6×5；此前 25 部配自动列数会出现每页不满、末行残缺。演员详情页「作品」网格仍用原 `auto-fill` 不受影响
- **一键导出片库番号**：顶栏「N 部」右侧新增单个图标按钮，走 `GET /api/export/codes` 输出纯文本（每行一个番号、CRLF 换行、按番号自然排序、过滤软删除与空番号），前端取文本转 Blob 下载 `codes-YYYYMMDD.txt` 并 toast 导出条数；空库只提示不下载；窄窗（≤760px）部数隐藏时按钮仍常驻
- **管理页工作台随页签收敛**：工作台不再固定 5 个落区——「标签」页保留改名/合并/删除/分组/复合全套，「复合」页只留解除复合（拖入或勾选后批量移除定义）、「规则」页只留解除规则（标签规则与系列规则行都可拖，一次批量解除）、「分组」页只留解除分组（清空组内标签归属，「未分组」拒绝解除）、「已删除」页只留恢复与彻底删除两个落区（带关联条数提示）；系列管理面板进一步从规则页移除，只在「标签」页出现，右侧工作台各页常驻；页签「分组排序」改名「分组」，小标题与统计行随页签切换（标签管理/复合标签管理/规则管理/分组管理/已删除标签管理），各页备注统一加分隔线，已删除页标签改用与「标签」页同款的紧凑胶囊（只显示名称与关联量，不带删除时间），恢复与彻底删除都只走工作台；撤销用语统一为「解除」，分组行拖拽载荷改带组名的 JSON（组内排序仍可用）
- **删除标签改为隐藏语义**：不再删 `movie_tags` / `tags` / `tag_group`，也不再写 `tag_rules(target='')` 丢弃规则（规则页只留改名/合并映射），改为 `tag_hidden(name, hidden_at)` 标记 + 读出口过滤（`/api/meta` 标签列表、`ReadMovies` 每片标签）；同名标签今后导入照常入库并保持不可见，恢复即连同新旧关联一起显现。`ReplaceTags` 删旧行时跳过隐藏标签，防止前端提交不含隐藏标签时保存影片抹掉历史关联；启动迁移把历史 `target=''` 规则转成隐藏标记；复合标签不再因成员被删而剪枝
- **批量刮削队列并行化**：`scrape_jobs` 拆 `queued`/`running` 两态，提交即入队；`KickJobsRunner` 从单条串行循环改为多 worker 协程，每个 worker 用 `UPDATE ... WHERE id = (SELECT ... LIMIT 1) RETURNING` 单语句原子认领，并发数存 settings `scrape_concurrency`（默认 4，钳制 1-8，设置弹窗可调）。此前串行只用到 Amane worker 池（默认并发 10）的一个槽
- **单条任务固定开销削减**：Amane 任务轮询从固定 1.2s 改 300ms 起步指数退避到 1.5s；健康探测结果缓存 30s 并加闸串行化，避免并发 worker 与演员补刮重复探测、重复拉起 Amane.exe；剧照去掉「先探测再下载」的第一轮请求（`AddSamplesAsync` 本就按空字节跳过失败图），下载并发 5 → 6
- **build.sh 部署面扩到三实例**：产物拷贝与 sha256 一致性校验从 dev/v2 扩为 `publish-dev publish-v2 publish-v3`，目标列表按目录是否存在动态拼装（`[ -d ] || continue`），避免 `set -e` 下缺目录直接中断；探活 curl 补 `--noproxy '*'`，头注释同步
- SQLite 连接串加 `DefaultTimeout=30`，并发写库时由 Microsoft.Data.Sqlite 自动重试 `SQLITE_BUSY`；重启中断的进行中任务仍转 `fail` 可重试，排队行保留并自动续跑
- dev 库同等条件实测：同一批 10 个番号，旧版串行 30.2s → 并发 4 为 13.8s、并发 8 为 11.3s，封面与剧照产出完全一致（10 封面 / 115 剧照 / 0 失败）
- 演员自动补刮改为让路影片队列：`KickActorAutoScrape` 从每人一个无上限 `Task.Run` 改成先进待处理队列，`scrape_jobs` 无 `queued`/`running` 后才由限流 drainer 每轮取 2 个处理（排队超 10 分钟仍未排空则照跑，避免 Amane 异常时演员无限期不补）；演员任务与影片任务共用 Amane worker 槽，批量期间并发补刮会把影片任务挤到后面。`AmaneActorScrapeAndWait` 轮询同样改 300ms 起指数退避
- **高级标签配色分级**：二级复合标签、三级复合标签、系列从原先与筛选选中态同色的琥珀 `--accent` 中拆分，各用一套渐变（未选中/悬停/选中三态分别调边框、底色、文字）：二级青绿、三级靛紫、系列玫瑰洋红；卡片/详情页的系列小标签同步改玫瑰洋红与筛选面板一致；标签芯片按 `level` 分绑 `comp2`/`comp3` 类名，普通标签选中态保持原琥珀色作对照

## 2026-12-08

### 新增
- **演员档案与字段锁**：`actor_info` 扩展性别/出生地/简介/`provider_ids`/`source_urls`/`amane_id`/`locked_fields` 列（启动迁移补列）；手动编辑的字段自动加锁，Amane 刮削只写未锁字段，`POST /api/actors/{name}/locks` 显式解锁；同名多命中返回候选列表由用户选择，不自动猜测；头像支持上传（multipart，锁 `avatar`，删旧文件）
- **演员头像自动本地化**：移除手动下载按钮，详情页/列表加载时后台静默下载到 `posters/actors/{name}/`，去抖批量 + 常驻 6h 循环补齐存量；`avatar` 非空即视为已本地标记，`ON CONFLICT` 不覆盖已上传/已本地化头像
- **软删除与回收站**：影片删除改为软删除（写 `deleted_at`）+ 回收站（时间戳目录存文件，可撤销恢复，7 天保留，启动与每 6h 定时清理），全部读路径过滤 `deleted_at`
- **番号唯一约束**：合并存量重复番号（保留最早、补空字段、迁移标签与附件文件）后建活动记录唯一索引；新增/导入/刮削冲突返 409 或转为更新
- **文件日志**：新增 `movie-library.log`（5MB 轮转）
- **厂牌占位封面**：首字母占位改为演员同款竖排全名渐变占位；长名按长度分档（短名竖排大字／单长词竖排小字／多单词拆列竖排从左到右、偶数列下移错落）；背景按厂牌名哈希取深色渐变，演员占位不受影响

### 修复
- 重启后演员头像破图：孤儿清理引用集纳入 `actor_info.avatar` 防启动误删；启动时清空指向缺失文件的行触发重下；读取时做存在性校验，缺失回退热链
- 详情页移除性别/出生地/简介的展示与编辑表单及保存逻辑（后端列与刮削映射保留，不影响数据存储）
- 标签大小写归一迁移补强：`movie_tags`/`tags`/`tag_group`/`tag_rules` 四表与复合标签先去重再统一大写，加 `NOCASE` 唯一索引，重命名/合并/查询全链路大小写归一
- 孤儿清理加保护：空库/少于 5 部/首次运行/刚迁移时跳过，仅处理 `posters` 下数字目录的 `poster_`/`thumb_`/`hl_` 前缀图片并先记清单日志

### 文档
- AGENTS.md 删除废弃的单文件 bundle 版说明，更新为不再生成或使用 `bundle.exe`

## 2026-12-07

### 新增
- **演员详情页**：新增 `actor_info` 表（生日/身高/三围/罩杯/点评）与 `GET /api/actors/{name}`（资料 + 分类 + gfriends 头像 + 按 cast 聚合作品）、`POST /api/actors/{name}/info` 保存资料；演员页卡片点击进入详情视图（头像 + 分类徽标 + 作品数、资料字段自动算年龄与身高单位、点评区块、行内编辑表单保存/取消），返回列表清空详情态，作品网格复用卡片样式
- **Gfriends 演员头像集成**：新增 `GfriendsIndex` 下载并缓存 `Filetree.json`，按演员名匹配 CDN 图片 URL；`/api/meta` 演员 `cover` 字段填充头像地址；`POST /api/actors/refresh-avatars` 手动刷新索引；前端演员页增加刷新头像按钮
- **文件夹导入后台化**：新增 `import_jobs` 表（重启中断自动重置）；`/api/import/run` 改为落任务立即返回 `jobId`，独立 worker 逐文件夹处理（单夹失败不中断、可取消、完成后失效 meta 缓存）；新增任务查询/取消/删除端点；前端导入弹窗进度视图（进度条 + 当前文件夹 + 错误列表 + 取消按钮），重开面板或刷新页面自动恢复进行中任务的轮询；刮削任务轮询空闲时自动退避至 10s

### 优化
- 演员无封面占位多轮调整：最终定为淡紫粉渐变 + 竖排文字（`writing-mode: vertical-rl`），深色文字去 `text-shadow` 保证浅底可读

### 文档
- AGENTS.md 新增「方案先行」纪律：开放性改动先出方案经确认再执行，实施中列步骤清单逐项同步进度

## 2026-12-06

### 新增
- **复合标签**：`tag_composites` 建表，支持多标签创建、改名/删除、成员与级别管理，与标签改名/合并互斥守卫
- **cover 裁切体系**：小 cover 默认裁右 0.46（ABP-340 标准）；番号前缀自定义比例（`settings.cover_crop` 存 `{prefix:{w,x}}`，兼容旧数字格式，最长前缀匹配）；单片覆盖（`movies.crop_x/crop_w`，优先级单片 > 前缀 > 默认）；可视化裁切编辑器（横向拖拽窗口 + 双把手，设置弹窗与详情页双入口，保存范围可选单片/前缀，可清除单片自定义）；全量重生成端点 `/api/cover-crop/regen`；小 cover 宽度统一 368，高度不足 536 时画布补白垂直居中（修复横版封面不裁时被卡片 cover 错误放大）；详情页大 cover 高度统一；`thumbVer` 改为启动时间戳防浏览器旧缓存
- **测试工程**：新增 `MovieLibrary.Tests` xUnit 工程（35 用例全绿），覆盖番号解析、标签规则、复合标签展开/级联/循环防护、NFO 解析、裁切规则优先级、`MakeThumbnail` 五路径像素级验证

### 优化
- `MakeThumbnail` 迁移 ImageSharp 2.1.3（修复 webp 封面 GDI+ 解码失败静默 fallback 用原图的问题）；`/api/meta` 版本化缓存（写请求中间件统一失效 + 后台刮削成功后失效）
- 删影片立即清理对应封面目录；标签改名/合并/删除端点包事务；`ReadMovies` 逐项 N+1 改批量查询；`sort=code` 按长度优先自然排序；回环白名单中间件（防 CSRF/DNS 重绑定）；前端 `api()` 加超时；插入改 `INSERT ... RETURNING id`
- 演员封面放弃取最新作 cover，无封面时改为显示演员全名占位
- `build.sh` 改框架依赖多文件部署（绕开火绒对单文件解包的拦截）；新增 `make-demo-db.py`（从 v2 真实库生成 dev 演示库：文本等长示例化、占位封面、剥离 Amane 配置）

### 修复
- 移除 OpenAver 备用刮削后端（端点/前端 backend 选择/配置页仅留 Amane）

### 文档
- 新增 AGENTS.md：项目定位、架构与核心文件导览、数据目录、构建部署、环境坑、cover 裁切机制要点、授权与工作纪律、快速上手路径
- AGENTS.md 新增纪律：每次修改完自动部署 v2

## 2026-11-26

### 新增
- **批量刮削**：刮削弹窗新增批量模式，粘贴多个番号（换行/逗号分隔，自动大写去重）一键顺序刮削入库；后端新增原子端点 `POST /api/scrape/auto`（刮削 + 查重 + 合并 + 封面 + 剧照一次完成），同番号合并时保留评分/简介/评论/旧封面、标签取并集；逐行显示成功/更新/失败，可随时中断
- **片库翻页**：无限滚动改为分页，每页 25 部；底部翻页条（首页/上一页/页码信息/下一页/末页），翻页后自动回到顶部，筛选与搜索自动重置回第 1 页
- **演员页分类与翻页**：新增「活跃 / 引退 / 人妖」页签（各带人数统计）；卡片网格固定 5 行 6 列（每页 30 人，翻页条常驻，窄窗口自动降为 3 列）；悬停卡片点左上角角标循环切换分类，标记持久化到新表 `actor_category`
- **标签规则管理**：标签管理弹窗改为「标签 / 规则」双页签，规则页列出全部改名/合并/丢弃规则并支持单条撤销（撤销只停止今后的自动替换，不还原存量）；新端点 `POST /api/tags/rule/delete`
- **Amane 自动拉起**：刮削时探测 Amane 服务，未运行则自动查找并启动本机 Amane.exe，轮询等待就绪（最长 30 秒）后继续本次刮削；exe 路径可在刮削设置中指定，留空则自动探测 Downloads / LocalAppData\Programs / Program Files 下的 `Amane*` 目录（多份取最新）

### 优化
- **管理页重构**：标签/系列芯片双区块左栏 + 单一合并工作台（改名/删除按 kind 通用、合并/分组仅标签、切换 kind 清空异类队列）；新增系列改名/删除接口；管理页本地搜索统一过滤标签/系列，顶栏搜索改为片库/演员/厂牌三页通用且关键词跨页携带；标签芯片紧凑化、加号跟随添加芯片
- **一键构建脚本**：新增 `build.sh`（publish + 双拷贝到 dev/v2 + sha256 校验 + `--dev` 重启探活）
- **标签大小写归一**：英文标签入库统一大写（与番号同规则），启动时迁移合并存量大小写重复标签（`movie_tags`/`tags`/`tag_group`/`tag_rules` 四表同步）
- **标签输入联想**：编辑影片时标签输入框实时大写，联想列表按输入内容过滤（无输入时显示热门前 8）

### 修复
- 管理页搜索在途时清空被 loading 守卫丢弃的竞态（`pendingLoad` 补跑）
- `PUT /api/scrape/config` 不带 backend 字段时会把刮削后端重置为 OpenAver，现与其他字段一致：未提交 = 保留原值

## 2026-11-25（ac8c398 / 75290e1）
- 番号统一大写落到数据层：写入归一 + 启动迁移存量，卡片与详情标题自然一致
- 分类页「标签/系列」页签、标签分组、tags 登记表闭环
- OpenAver 刮削提速：裁源、重试、剧照并行、封面多候选（46s → 5.4s）
- Amane 双后端集成：任务轮询刮削、物化资源直出、proxy 剧照、设置弹窗切换
- 演员多主演分隔修复、详情页逐演员链接、刮削按钮文案匹配后端

## 更早（b34ebf8 及之前）
- 演员卡片视图、标签多重筛选、标签管理（改名/合并/删除/批量）、厂牌维度、详情抽屉主演/厂牌导向、卡片布局多轮调整
