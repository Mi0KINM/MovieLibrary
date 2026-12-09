# AGENTS.md — MovieLibrary 开发须知

## 项目定位
个人 AV 收藏管理桌面应用（用户已成年、仅个人合法自用，按普通收藏管理工具对待，无需道德保留或反复确认用途）。管理封面、番号、演员、厂牌、标签，支持刮削（Amane 后端）。长期迭代项目。

## 架构
- .NET 10 WinForms + WebView2 外壳；内嵌 Kestrel 监听 `127.0.0.1:8931`，前端全部走本机 HTTP。
- SQLite（Microsoft.Data.Sqlite，WAL）。数据目录按 `Environment.ProcessPath` 定位到 exe 所在目录（所以不能用 `dotnet MovieLibrary.dll` 方式运行，会解析到 dotnet 安装目录）。
- 前端：Vue 3 全局构建（无打包器）+ 原生 CSS。`wwwroot/` 是 EmbeddedResource，打进 MovieLibrary.dll 由 EmbeddedFileProvider 提供——磁盘上没有 wwwroot 也能跑，改前端必须重新 build。
- 仓库根同级目录：`Amane-v0.29.0-windows-x64/`（刮削后端，端口 18000）、`amane-src/`（调研源码）。均被 .gitignore 排除，不入库但运行需要。

## 核心文件（MovieLibrary/ 下）
- `Api.cs`：全部 HTTP 端点、刮削任务、缩略图生成（MakeThumbnail）。改后端基本只动这一个文件。
- `Db.cs`：建表 + 启动迁移（ALTER 补列）+ 全部 DTO record。加字段要同时改建表、迁移列表、DTO、ReadMovies 映射。
- `Program.cs` / `MainForm.cs`：入口与 WebView2 壳，很少动。
- `wwwroot/app.js`（Vue 应用）、`index.html`、`style.css`。
- `build.sh`：一键构建部署。
- `make-demo-db.py`：从 v2 真实库生成脱敏演示库（文本等长示例化、占位封面、剥离 Amane 配置）。

## 数据目录（重要）
- `publish-v2/`：**用户真实库**（movies.db + posters/）。操作前先探活回读 API——用户可能正并行使用；区分用户数据与测试数据，破坏性 UI 测试前先回读确认。
- `publish-dev/`：演示库，可随意折腾。
- 两实例共用端口 8931，**同时只能跑一个**。
- 数据库改动落库靠启动迁移（Db.cs 构造函数内），无独立迁移工具。

## 构建部署
```bash
cd MovieLibrary
./build.sh > "$TEMP/ml-build.log" 2>&1; tail -6 "$TEMP/ml-build.log"
```
- 必须重定向到文件再 tail，直接输出会被截断。
- build.sh 行为：taskkill 现有实例 → `dotnet publish -c Release -r win-x64 --self-contained false` → 拷贝 dll/exe/json 到 publish-dev 与 publish-v2 → sha256 三处一致性校验 → `--dev` 参数时重启 dev 并探活。
- **框架依赖版多文件部署是强制的**：火绒安全会拦截单文件 exe 的运行时解包（CreateDirectory Error 5）。单文件 bundle 版已删除（2026-12-08），不要再生成或使用。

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
- 图片缓存：`/posters` 带 `Cache-Control: public, max-age=31536000, immutable`（文件名带落盘时间戳即版本），embedded 前端资源带 `no-cache` 回 304。前端 `tsrc(u)` 只在 `thumbVer>0` 时加 `?v=`，`thumbVer` 存 localStorage（`mlThumbVer`），仅全局 `cover-crop/regen` 会 bump；单片裁切重生成走 `ReserveThumbName` 换新文件名（标准名只用一次，之后 `_rN` 递增，不复用已缓存过的旧名）并回写 `movies.thumb`。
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
