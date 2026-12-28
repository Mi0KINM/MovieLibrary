# MovieLibrary UI 美化方案

> 2026-12-17 · 基于 `wwwroot/style.css`(1171 行) / `index.html` 全量审计 + 对运行中 dev 实例的实时 DOM 度量（viewport 1320×810，演示库 6 条）
> 配套可视化对比稿：[ui-mockup.html](./ui-mockup.html)（浏览器直接打开；dev 实例在跑时会加载真实封面，否则退化成占位块）

## 一、结论先行

现在的界面**不是"不好看"，是"没有系统"**。琥珀金强调色 + 白面板 + 圆角 + hover 抬升 + 毛玻璃顶栏，方向是对的、也挺精致；问题在于同一语义在不同地方取了不同的值，眼睛能感知到但说不出来。美化的最高收益不在"换个风格"，而在**把已有的隐性规范显性化成设计令牌**，然后顺手修掉几个实测到的缺陷。

分三档，可独立执行、独立验收：

| 档 | 内容 | 改动面 | 风险 | 视觉收益 |
|---|---|---|---|---|
| **P0** | 令牌收敛 + 缺陷修复 + 日文字体 | 纯 CSS，不动 HTML 结构 | 低 | 中高（全屏生效） |
| **P1** | 主题系统（暗色 + 外观设置页） | CSS 变量层 + `<html data-theme>` + localStorage | 中 | 高 |
| **P2** | 布局与浏览效率（密度/折叠侧栏/骨架屏/卡片信息层重构） | CSS + `index.html` 卡片模板 + `app.js` 少量 | 中高 | 高（配合 14000 条目标） |

P1 依赖 P0（否则暗色要逐个改 150 处硬编码色）。P2 可与 P0 并行，但卡片信息层重构建议放在 P1 之后，避免同一块模板改两遍。

---

## 二、审计发现（每条都有实测依据）

### A. 设计令牌不统一 —— 最高优先级

实测统计 `style.css`：

- **21 种 `font-size`**：9 / 10 / 10.5 / 11 / 11.5 / 12 / 12.5 / 13 / 13.5 / 14 / 14.5 / 15 / 16 / 17 / 18 / 19 / 24 / 25 / 40 / 44 / 72px。其中 9px（`.gif-tag`）、10px、10.5px（`.minitag`、`.tm-lvl`、`.st-net-flag`）**低于可读下限**，且 0.5px 步进在人眼上无差别、在渲染上却会造成亚像素抖动。
- **15 种 `border-radius`**：2 / 4 / 5 / 6 / 7 / 8 / 9 / 10 / 11 / 12 / 14 / 16 / 20 / 50% / 999px。8px 用了 31 次、9px 用了 13 次、10px 用了 15 次 —— 这三档几乎是同一个东西。
- **约 150 处硬编码 hex 未走 token**。按语义分组：

  | 语义 | 硬编码值 | 出现处 |
  |---|---|---|
  | 番号胶囊 | `#f3e7c9` / `#8a6d1f` | `.card-code`、`.imp-code`、`.sj-paused` |
  | 系列标签 | `#fbeaf3` / `#91215f` / `#e0a0c4` / `#d177a8` / `#f7dcea` / `#f3d5e6` | `.minitag.series`、`.tag-chip.series` |
  | 复合标签 | `#8fc9c9`/`#eaf6f6`/`#14686b`/`#35b0b0`（comp2）、`#a998e0`/`#efecfa`/`#4a3a86`/`#7d64d4`（comp3） | `.tag-chip.comp2/comp3` |
  | 来源对比 | `#6fa0dc` / `#3f74b8` | `.icon-btn.source`、`.cmp-badge` |
  | 云拉取 | `#9a7bc8` / `#6a4f9d` | `.icon-btn.pull` |
  | 重刮 | `#4fbf95` / `#2e8b6a` | `.icon-btn.rescrape` |
  | 演员占位 | `#c3aed6` / `#b490c4` | `.actor-ph`、`.ad-cand-ph` |
  | 危险 hover | `#ff8080` | `.card-del:hover`、`.drawer-close:hover`、`.lb-close:hover`、`.btn.danger` |
  | 状态文字 | `#c0564f`（失败）、`#2e7d5b`（成功）、`#1a7f37`（live）、`#b45309`（warn） | `.sj-*`、`.plugin-state`、`.cfg-message` |
  | 刮削三列头 | `#e5f4ec` / `#f9e9e7` | `.sj-head.done/fail i` |

- **`.imp-*` 是一整套遗留独立配色**（`#d9d9d9` 边框、`#b8860b` 进度条、`#f0ead9`、`#fdf6f1`、`#9a4a2a`、`font-size: 14px`），与全站 13px/9px 圆角/token 化面板完全脱节 —— 导入弹窗看起来像另一个软件。

### B. 字体栈缺日文字形（实测）

```css
font-family: "Segoe UI", "Microsoft YaHei", sans-serif;
```

canvas 实测对平假名「らんたい」的 20px 测宽：

| 字体 | 测宽 | 含义 |
|---|---|---|
| Segoe UI | 80px | 无日文字形，落兜底 |
| Microsoft YaHei | 80px | 同上（雅黑的假名走的是兜底路径） |
| Meiryo | 80px | 本机未安装 |
| Noto Sans JP | 80px | 本机未安装 |
| **Yu Gothic UI** | **62.56px** | **真有日文字形** |

而库里 系列 / 演员 / 标签 大量是日文：`せフレの品格`、`ラグジュTV`、`交換夫婦NTR`、`絶頂ランジェリーナ`、`ゆり`、`双葉れぇな`、`アナルメイドコレクション`。这些字现在由系统兜底字体渲染，与中文标题混排时**字重、基线、字面框都不一致**，是"看着有点乱"的直接来源之一。

Windows 10/11 自带 `Yu Gothic UI`，加进栈里零成本、全屏生效。

### C. sticky 偏移错位（实测缺陷）

- `.topbar` 实测高度 **63px**
- `.filterbar { position: sticky; top: 55px }`

滚动后筛选栏顶部 **8px 被顶栏压住**（`.topbar` z-index 40 > `.filterbar` 39），筛选栏的上内边距和分隔线被吃掉一截。

### D. 同行卡片底部死白深浅不一（实测缺陷）

回真机复测（`cardDisplay: block`、`gridAlign: normal` 即 stretch）：

| 度量 | 实测值 |
|---|---|
| `.card` 高度 | 432 / 432 / 432 · 460 / 460 / 460（两行，行内等高） |
| `.poster` 高度 | **189 ×6（全等）** |
| `.card-info` 高度 | 197 / 241 / 205 · 241 / 241 / 269 |
| `.card-tags` 高度 | 62 / 122 / 86 · 122 / 122 / 150（1~3 行不等） |
| **卡片内死白**（card − poster − info） | **46 / 2 / 38 · 30 / 30 / 2** |

机理：`.poster` 是 `.card`（block 容器）的普通块级子元素，`aspect-ratio: 368/536` **不会被拉伸**，封面比例其实是正确的；但 `.card` 作为 grid item 被 `align-items: stretch` 拉到行高，差值无处可去，**全部沉淀成信息块下方的空白**。

同一行里死白最多相差 **44px** —— 表现是卡片底部留白深浅不一、`.card-tags` 的垂直位置在同行里对不齐，看着"没排整齐"。根源是 `.card-tags` 的 `flex-wrap: wrap`（标签 1~3 行不等）。

> 更正记录：初版方案曾判断为「封面被拉伸、各行裁切比例不一」，回真机复测证伪 —— poster 高度全等。结论改为死白问题，修复手段也随之不同（见 P0 §4）。

### E. 无暗色主题 / 无密度控制 / 无动效降级

全前端 grep：

| 检查项 | 命中 |
|---|---|
| `theme` / `density` / `dark` | **0** |
| `prefers-color-scheme` | **0** |
| `prefers-reduced-motion` | **0** |
| `:focus-visible` | **0** |

对一个"看图为主"的收藏库，暗色是最直接的观感升级：封面在深底上对比更强、夜间不刺眼。而且**灯箱已经是深色**（`.overlay.lb` 用 `rgba(12,13,18,.84)`），主体是纯白 —— 从详情页点开剧照时会有一次明显的明暗割裂。

### F. 空间利用

- `.sidebar` 固定 **168px 不可折叠**，只有 6 个入口（片库/演员/发行商/分类/刮削/设置）。窄屏 media query 里**已经有 54px 图标态的完整样式**，宽屏却没暴露开关。折叠可多出 114px 给网格。
- `.body { max-width: 1500px }` + `.grid.cols6` 固定 6 列：1320px 窗口下列宽 173px；2560px 显示器上两侧留白约 500px，每屏仍只看得到 6 列。
- `pageSize: 30` 与 6×5 是刻意配平的（AGENTS.md 有记），改列数必须同步改每页数，否则破坏"整页"语义。

### G. 加载与空态

- 有 `.empty` 空态（96px 图标 + 标题 + 副标题），做得不错。
- **但没有骨架屏**：缩略图 `loading="lazy"`，`.poster` 只有 `background: var(--surface)` 一个纯色块。翻页 / 滚动时封面逐张弹出，万级库体感差。
- `.card` 每次渲染都跑 `animation: card-in .4s backwards` + `--delay: (i%pageSize)*30ms` 逐张 stagger。30 张时最长延迟 870ms，翻页时**每次都重播一遍**，频繁翻页会觉得拖。

### H. 层次与质感

- 顶栏与筛选栏都用 `color-mix + backdrop-filter: blur(12px)`，两层半透明白叠在同一背景上，**区分度弱**（实测 topbar `srgb(1 1 1 / 0.88)`、filterbar `srgb(1 1 1 / 0.82)`，几乎一样）。
- `.card` 静止时 `box-shadow: none`（实测），只靠 1px `--border-soft` 与 `--bg: #f2f3f6` 分隔 —— 在浅色背景上略显"平"，hover 才突然有 `--shadow`（`0 12px 32px`），落差偏大。
- **渐变用得太广**：`linear-gradient(135deg, var(--amber-hi), var(--accent))` 出现在 12+ 处 —— `.side-item.on`、`.btn.primary`、`.chip.on`、`.viewtoggle button.on`、`.icon-btn.on`、`.icon-btn.top.primary`、`.card-cbx.on`、`.st-tabs button.on`、`.st-rt-tabs button.on`、`.facet-tabs button.on`、`.tm-tabs button.on`、`.gif-tag`、`.hl-head h4 i`、`.lb-count i`、`.tag-chip.comp2/comp3/series.on`。渐变本该是"主操作"的专属信号，到处用之后**主 CTA 不再突出**。

---

## 三、P0：令牌收敛与缺陷修复（纯 CSS，一次构建）

### 1. 建立三级令牌

在 `:root` 里加"原子层 → 语义层"两级，业务规则只引用语义层。

```css
:root {
  /* ── 原子层：尺度 ── */
  --fs-2xs: 11px;  --fs-xs: 12px;  --fs-sm: 13px;  --fs-md: 14px;
  --fs-lg: 16px;   --fs-xl: 20px;  --fs-2xl: 24px;
  --r-xs: 4px; --r-sm: 8px; --r-md: 12px; --r-lg: 16px; --r-pill: 999px;
  --sp-1: 4px; --sp-2: 8px; --sp-3: 12px; --sp-4: 16px; --sp-5: 22px; --sp-6: 28px;
  --sh-1: 0 1px 2px rgba(16,24,40,.05);
  --sh-2: 0 4px 12px rgba(16,24,40,.08);
  --sh-3: 0 12px 32px rgba(16,24,40,.16);
  --topbar-h: 56px;   /* 统一 sticky 偏移，见 §3 */

  /* ── 语义层：把 150 处硬编码收进来 ── */
  --code-bg: #f3e7c9;      --code-ink: #8a6d1f;
  --series-bg: #fbeaf3;    --series-ink: #91215f;   --series-bd: #e0a0c4;
  --comp2-bg: #eaf6f6;     --comp2-ink: #14686b;    --comp2-bd: #8fc9c9;
  --comp3-bg: #efecfa;     --comp3-ink: #4a3a86;    --comp3-bd: #a998e0;
  --source: #3f74b8;       --source-soft: #6fa0dc;
  --pull: #6a4f9d;         --pull-soft: #9a7bc8;
  --rescrape: #2e8b6a;     --rescrape-soft: #4fbf95;
  --actor-ph-a: #c3aed6;   --actor-ph-b: #b490c4;
  --danger-hover: #ff8080;
  --ok-ink: #2e7d5b;       --ok-bg: #e5f4ec;
  --bad-ink: #c0564f;      --bad-bg: #f9e9e7;
  --warn-ink: #b45309;
}
```

字号 21 → **7 档**，圆角 15 → **5 档**。映射规则：9/10/10.5px → `--fs-2xs`(11px)；11/11.5px → `--fs-2xs`；12/12.5px → `--fs-xs`；13/13.5px → `--fs-sm`；14/14.5px → `--fs-md`；15/16px → `--fs-lg`；17/18/19px → `--fs-xl`；24/25px → `--fs-2xl`。40/44/72px 是 `.poster-ph` 占位大字，保留原值。

> 注意 AGENTS.md 里的既有规范：**style.css 变体类名不得与区块裸类同名**。新增 token 时不要顺手改类名。

### 2. 字体栈补日文字形

```css
body {
  font-family: "Segoe UI Variable Text", "Segoe UI", "Yu Gothic UI",
               "Noto Sans JP", "Microsoft YaHei", sans-serif;
  font-feature-settings: "palt" 1;   /* 日文比例字距，混排更紧 */
}
```

`Yu Gothic UI` 必须在 `Microsoft YaHei` **之前**（雅黑对日文汉字会给中国字形变体）。`Segoe UI Variable Text` 仅 Win11 有，缺失时自动跳过，无副作用。

### 3. 修 sticky 错位

```css
.topbar    { height: var(--topbar-h); padding-block: 0; }
.filterbar { top: var(--topbar-h); }
```

把 63px 收成 56px（`--sp-4` 上下 + 36px 控件），同时消除 8px 重叠。**改完要回读实测 topbar 高度 == filterbar top**，别只看代码。

### 4. 消除同行卡片底部死白

首选**把标签区钳到一行**，让 `.card-info` 高度天然一致 —— 卡片仍等高，但死白归零，不需要动 grid 对齐：

```css
.card-tags { margin-top: auto; max-height: 20px; overflow: hidden;
             -webkit-mask-image: linear-gradient(90deg, #000 82%, transparent); }
.card-info { flex: 1 1 auto; display: flex; flex-direction: column; }
.card      { display: flex; flex-direction: column; }
```

`margin-top: auto` 把标签推到信息块底部，右侧用 mask 渐隐表示"还有更多"（hover 浮层里能看全，见 P2-a）。实测 `.card-tags` 高度 62/122/150px（1~3 行）钳到 20px 后，`.card-info` 差值消失，死白 46/2/38 → 0/0/0。

若偏好卡片按内容自然高（底部参差但无死白），改成 `.grid { align-items: start }` 即可，二选一。**不要两个都做**：`align-items: start` 之后钳行高就失去意义了。

> 注意：`.poster` 是 block 子元素，`aspect-ratio` 本来就生效，**封面比例不需要修**。别照着"修封面比例"的思路去给 `.poster` 加 `flex: 1`，那才会真把封面拉变形。

### 5. 静止卡片补一级微阴影 + 渐变收敛

```css
.card      { box-shadow: var(--sh-1); }
.card:hover{ box-shadow: var(--sh-3); }     /* 有中间档，落差不再突兀 */
.topbar    { background: color-mix(in srgb, var(--panel) 92%, transparent); }
.filterbar { background: color-mix(in srgb, var(--panel) 80%, transparent);
             box-shadow: var(--sh-1); }      /* 两层拉开区分度 */
```

渐变只保留给 `.btn.primary` 与 `.icon-btn.top.primary`（真正的主 CTA）。其余 12+ 处选中态改**纯色底 + 深墨字**：

```css
--on-bg: var(--accent);  --on-ink: var(--accent-ink);
.side-item.on, .chip.on, .viewtoggle button.on, .icon-btn.on,
.st-tabs button.on, .st-rt-tabs button.on, .facet-tabs button.on,
.tm-tabs button.on, .card-cbx.on { background: var(--on-bg); color: var(--on-ink); }
```

`.side-item.on` 建议**不用实心琥珀**（左侧导航实心色块太重），改 `color-mix(in srgb, var(--accent) 12%, transparent)` 浅底 + `--accent-deep` 字 + 左侧 3px 实心指示条 —— 这是导航选中态更通行的做法，也把琥珀渐变彻底留给按钮。

### 6. `.imp-*` 遗留配色并入 token

把 `#d9d9d9`→`--border`、`#b8860b`→`--accent`、`#f0ead9`→`--surface2`、`#fdf6f1`/`#f0dcd0`/`#9a4a2a`→`--bad-bg`/`--bad-bd`/`--bad-ink`、`font-size:14px`→`--fs-sm`、`radius 8/10px`→`--r-sm/--r-md`。导入弹窗改完应与编辑弹窗同源。

### 7. 可访问性与动效降级

```css
:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
@media (prefers-reduced-motion: reduce) {
  *, *::before, *::after { animation-duration: .01ms !important;
                           animation-iteration-count: 1 !important;
                           transition-duration: .01ms !important; }
}
```

现有 `.btn:focus` / `.side-item:focus` 完全没有可见焦点环，纯键盘操作时看不到焦点在哪。

### P0 验收

- `grep -oE '#[0-9a-fA-F]{3,8}\b' style.css | wc -l` 从 ~150 降到 < 20（只剩 token 定义本身与占位大字）
- `font-size` 取值 ≤ 8 种，`border-radius` ≤ 6 种
- 实测 `.topbar` 高度 == `.filterbar` 的 `top`
- 实测同一行卡片内死白（`card − poster − info`）从 46/2/38px 降到 ≤ 2px；`.poster` 高度仍全等（本来就全等，别改坏）
- 日文系列名（`せフレの品格`）与中文标题的 `fontFamily` 计算值里出现 `Yu Gothic UI`
- `./build.sh` 后 tail 出的 sha256 与上一次不同（AGENTS.md 有踩坑记录）

---

## 四、P1：主题系统（暗色 + 外观设置）

### 1. 覆盖层

```css
:root[data-theme="dark"] {
  --bg: #14161b;      --bg-glow: rgba(217,154,43,.06);
  --panel: #1b1e25;   --surface: #22262e;   --surface2: #2b303a;
  --border: #333944;  --border-soft: #282d36;
  --text: #e7e9ee;    --muted: #a8afbd;     --faint: #838b9b;
  --accent: #d99a2b;  --accent-deep: #e8b04a; --accent-ink: #1c1405;
  --amber-hi: #e8b04a;
  --shadow: 0 12px 32px rgba(0,0,0,.5);
  --scrim: rgba(8,9,13,.62);
  /* 语义色必须各自配暗色版，不能只反转背景 */
  --code-bg: #3a3220;    --code-ink: #e3c377;
  --series-bg: #3a2431;  --series-ink: #eda4cd;  --series-bd: #6b3a55;
  --comp2-bg: #1d3335;   --comp2-ink: #8fd8d8;   --comp2-bd: #2f5b5e;
  --comp3-bg: #2a2540;   --comp3-ink: #b6a6ec;   --comp3-bd: #4a3f78;
  --ok-bg: #16301f; --ok-ink: #63c78a;  --bad-bg: #3a1f1c; --bad-ink: #f08a80;
}
```

暗色要点（都不是反色能解决的）：

- `--accent` 要**提亮一档**（`#b97a2a` → `#d99a2b`）。琥珀在 `#14161b` 上用原值对比度不足 WCAG AA 4.5:1。
- `--panel` 不用纯黑（`#000` 会让封面高光过曝、且 OLED 滚动有拖影感），用 `#1b1e25` 类中性深灰。
- 边框从实色 hex 改低透明度白更自然：`--border-soft: rgba(255,255,255,.07)`。
- 阴影改更深更散（暗底上浅阴影不可见），同时给卡片补 `inset 0 0 0 1px rgba(255,255,255,.03)` 做边缘高光，否则卡片"糊"进背景。
- `.poster-ph`、`.actor-ph`（`#c3aed6→#b490c4` 渐变）在暗底要降饱和度。
- 灯箱本来就是深色，暗色主题下 `.overlay.lb` 的背景要与 `--bg` 拉近，消除明暗割裂。

### 2. 切换与持久化

**走 localStorage，零后端改动** —— `app.js` 已有先例：`view: localStorage.getItem('mv-view') || 'grid'`。

```js
// app.js data
theme: localStorage.getItem('ml-theme') || 'auto',   // auto | light | dark
// mounted
applyTheme() {
  const t = this.theme === 'auto'
    ? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')
    : this.theme;
  document.documentElement.dataset.theme = t;
}
// watch theme → localStorage.setItem('ml-theme', v) + applyTheme()
```

`auto` 模式下要监听 `matchMedia('(prefers-color-scheme: dark)')` 的 `change` 事件。**首屏防闪**：在 `index.html` 的 `<head>` 里、所有 `<script>` 之前插一段内联脚本直接读 localStorage 打 `data-theme`，否则暗色用户每次启动会看到一次白闪。

### 3. 设置页新增「外观」分页

`.st-tabs` 现有 5 个分页（AGENTS.md：库体检是第 5 个）。新增第 6 个「外观」，复用 `.st-sec` / `.seg` / `.seg-btn` 既有组件：

- **主题**：`.seg` 分段按钮 → 跟随系统 / 浅色 / 深色
- **强调色**：4~5 个预设色板（琥珀金 / 靛蓝 / 品红 / 石墨），点击即改 `--accent` 一族。琥珀金设为默认与"恢复"项。
- **密度**：舒适 / 紧凑（影响 `--sp-*` 与网格 gap）
- 全部即时生效、即时落 localStorage，不需要"保存"按钮

> 强调色换肤要求 P0 §1 的语义 token 已经就位，否则每个强调色都要手工配一套 150 个衍生色 —— 用 `color-mix(in srgb, var(--accent) N%, ...)` 派生才能一处改全站跟。

### P1 验收

- 三种主题下逐一目视：片库网格 / 详情抽屉 / 剧照灯箱 / 刮削三列面板 / 设置页 / 标签管理整页 / 导入弹窗 / 对比来源弹窗
- 暗色下正文 `--text` 对 `--panel` 对比度 ≥ 4.5:1，`--muted` ≥ 4.5:1，`--accent` 对 `--panel` ≥ 4.5:1
- 暗色启动无白闪
- 系列 / 复合标签（粉·青·紫）在暗色下仍可互相区分且不与强调色混淆

---

## 五、P2：布局与浏览效率（配合 14000 条目标）

按用户既定目标（每日小批纯刮削扩到 14000+ 条、优先启动速度与运行期流畅性），这一档的美化本身就是性能体验。

### 1. 卡片信息层重构（视觉收益最大的一项）

现状：海报下方一整块 `.card-info`（番号胶囊 + 单行标题 + 单行 meta + 星级 + 标签），dev 实例实测占 **159~227px**，比海报本身（249px）几乎等量；卡片总高实测 **478px**。

改成**海报底部渐变遮罩内叠字**：

```
┌──────────────┐
│              │
│    封面      │
│              │
│▓▓▓▓▓▓▓▓▓▓▓▓▓▓│ ← linear-gradient(transparent, rgba(0,0,0,.78))
│ FC2-PPV-477… │   番号胶囊 + ★4.5 + 2025-10-09
└──────────────┘
  标题（2 行，遮罩外）
```

- **实测增益**（对比稿 `ui-mockup.html` 在固定 173px 卡宽下现场测得，数字由页面自校验脚本实时写回）：形态 A **467px**（海报 249 + 信息块最高 216）→ 形态 B **306px**（海报 249 + 信息块 55），同屏 **+53%**。真实软件里现状卡片实测 478px，改完约 306px，增益 **约 +56%**。
- 番号 / 评分 / 日期本来就已经是海报上的浮层（`.card-rate` 左下、`.card-date` 右下），把它们统一进遮罩带，删掉 info 块里的重复。
- 标题移到遮罩外两行，`.card-meta`（演员）与 `.card-tags` 移到 **hover 浮层**（`.card:hover .chover { opacity: 1 }`），保持用户偏好的紧凑形态又不丢信息。
- 与 P0 §4 天然互斥且更优：info 块没了，同行卡片底部死白（发现 D）自动消失，**P0 §4 的钳行高可以跳过**。

### 2. 密度与列数可调

保持"整页 = 列数 × 5"的既有语义（AGENTS.md：6 列 × 5 行 = 每页 30）：

```js
cols: Number(localStorage.getItem('ml-cols')) || 6,
get pageSize() { return this.cols * 5; }
```

```css
.grid.cols-dyn { grid-template-columns: repeat(var(--cols, 6), minmax(0, 1fr)); }
.body { max-width: calc(var(--cols, 6) * (var(--card-w, 190px) + var(--sp-3)) + var(--sp-5) * 2); }
```

预设三档：**紧凑 8 列**（卡宽 ~150px，一屏 40 部）/ **标准 6 列**（现状）/ **大图 4 列**（卡宽 ~260px）。改列数时 `pageSize` 同步，翻页语义不变。宽屏留白问题解决。

> 后端 `/api/movies` 已接 `pageSize` 参数（`app.js:494`），无需改动。

### 3. 侧边栏可折叠

复用 `@media (max-width: 760px)` 里已有的 54px 图标态样式，提成 `.sidebar.collapsed` 类，顶栏加一个折叠按钮，状态存 localStorage。折叠后网格多 114px。

### 4. 骨架屏与入场动效

```css
.poster.loading::after {
  content: ""; position: absolute; inset: 0;
  background: linear-gradient(100deg, transparent 30%,
              color-mix(in srgb, var(--panel) 55%, transparent) 50%, transparent 70%);
  background-size: 220% 100%; animation: shimmer 1.3s infinite;
}
@keyframes shimmer { to { background-position: -220% 0; } }
.poster img { opacity: 0; transition: opacity .22s; }
.poster img.loaded { opacity: 1; }
```

`<img>` 上加 `@load` / `@error` 打 `loaded` 类。**入场 stagger 只在首次挂载跑**：`app.js` 加一个 `firstPaint` 标志，翻页时 `--delay` 一律给 0，避免每次翻页重播 870ms 动画。

### 5. 顶栏统计改成可点指标块

现状 `.stats` 是一行纯文本 + 3px 圆点分隔。改成 3 个微型指标块，点一下直接套用后端**已支持**的筛选参数：

| 指标 | 点击行为 |
|---|---|
| 总数 6 | 清空筛选 |
| 无封面 N | `noPoster=1` |
| 缺元数据 N | `noMeta=1` |

（`noPoster` / `noMeta` 是 2026-12-17 刚加的 `/api/movies` 参数，AGENTS.md 有记）。这让"哪些还没刮全"从设置页体检前移到顶栏一眼可见 —— 正是每日小批扩库最需要的入口。**注意 `.active-filters` 必须同步出胶囊**（AGENTS.md 明确警告过漏胶囊的后果）。

### 6. 列表视图补齐

`.table` 目前 `th` 无 sticky、无斑马纹、行高偏松（`td` padding 11px 13px）。加 `position: sticky; top: calc(var(--topbar-h) + 筛选栏高)`、`tbody tr:nth-child(even)` 淡底、紧凑档 padding。

### P2 验收

- 8 列紧凑档下 1320px 窗口一屏可见卡片数 ≥ 现状 1.5 倍
- 翻页时无 stagger 重播、无封面逐张弹出（骨架屏 → 淡入）
- 折叠侧栏后网格列宽自动吃掉多出的空间，不产生横向滚动
- 顶栏三个指标块点击后 `.active-filters` 出现对应胶囊，再点一次可清除

---

## 六、执行建议

1. **P0 先做，一次构建验收**。纯 CSS、不动 HTML 结构、不动 JS，回滚成本等于 `git checkout style.css`。视觉收益覆盖全屏。
2. **P1 紧跟**。P0 的 token 化是硬前置。暗色是用户最能直接感知"变好看了"的一项。
3. **P2 拆成三个独立小步**，各自可单独验收：
   - P2-a 卡片信息层重构（改 `index.html` 卡片模板 + CSS）
   - P2-b 密度/列数/折叠侧栏（改 `app.js` + CSS）
   - P2-c 骨架屏 + 顶栏指标块 + 列表视图（改 `app.js` + CSS）
4. 每步都走 `./build.sh`（重定向到文件再 tail，**认 sha256 变没变**），并且改弹窗结构后数一遍 `<transition name="fade">` 开合是否配平（AGENTS.md 记过 66f8379 的踩坑）。
5. **P2-a 与 P0 §4 二选一**：如果确定要做卡片信息层重构，P0 §4 的 `.card-info` 等高修复可以跳过（重构后 info 块不存在了），避免同一块模板改两遍。

## 七、明确不建议做的

- **不引入 CSS 框架 / 组件库**（Tailwind、Element Plus 等）。项目是 Vue 3 全局构建 + 无打包器 + 原生 CSS，`wwwroot` 是 EmbeddedResource。引入框架要改构建链，且 1171 行手写 CSS 已覆盖全部组件，重写成本远高于收益。
- **不换强调色基调**。琥珀金 + 深墨字（`--accent-ink: #201605`）是这个库的识别度来源，暗色下提亮一档即可，不要改成蓝紫系"通用 SaaS 配色"。
- **不做卡片圆角/阴影的"拟物化"加强**。当前 12px 圆角 + 微阴影已合适，加重会显得臃肿，且与紧凑浏览目标冲突。
- **不做虚拟滚动**。每页 30~40 条 + 分页，DOM 数量本来就可控；虚拟滚动会破坏 `card-in` 入场、hover 浮层与键盘导航，性价比低。

## 八、预览层（已撤回，仅留文档；需要时用 DevTools 临时挂载）

> **撤回记录（2026-12-17）**：曾把这一层做成 `wwwroot/preview-theme.js` + `index.html` 一行 script 内置进 dev 构建（sha256 `7ad40e631c52`），实测面板自动加载、「按住看原始」A/B 切换均正常；用户判断这种方式仍看不出差别，要求全部撤回。已删除该 js、还原 `index.html`、重新构建部署（sha256 `a0e67be24179`，三处一致）。撤回后实测：`/preview-theme.js` 返回 404、首页 HTML 零引用、页面无 `#mlp-panel` 与 `#ml-preview-css`、`window.__mlPreview` undefined、`data-mlp` 不存在、body 背景回到 `rgb(242,243,246)`、`.filterbar` top 回到 `55px`、字体栈回到 `"Segoe UI","Microsoft YaHei",sans-serif`、`localStorage['ml-preview-state']` 已清、`git status` 无被修改的跟踪文件（只剩 docs 下三个未跟踪文档）。**产品代码与撤回前完全一致；下面的实测数字是撤回前在真实库上量到的，作为方案依据仍然有效。**

`docs/preview/ml-preview.js` 是那一层的源稿，保留作参考：自包含 IIFE，注入 `<style id="ml-preview-css">` 覆盖样式 + 右下角浮动面板，把 P0/P1 效果套在正在运行的真实界面上（真数据、真布局、真封面）。所有规则都带 `html[data-mlp]` 前缀，不挂载即零影响。

### 需要时怎么看

1. 双击 `MovieLibrary/publish-dev/MovieLibrary.exe`，浏览器开 `http://127.0.0.1:8931`。
2. F12 → Console，把 `docs/preview/ml-preview.js` 整个文件粘进去回车（刷新后需重粘）。
3. 右下角面板：方案（原始 / 提案·浅 / 提案·暗）· 强调色（琥珀 / 靛蓝 / 品红 / 石墨）· 密度（舒适 / 紧凑），底部实时显示度量数字。
4. 脚本控制：`__mlPreview.set('dark','amber','compact')`、`.set('off')` 还原、`.destroy()` 卸载；状态存 `localStorage['ml-preview-state']`。

若日后要重新内置：把该文件拷成 `wwwroot/preview-theme.js`，在 `index.html` 的 `<script src="app.js">` 之后加一行 `<script src="preview-theme.js" defer></script>`。注意它是 EmbeddedResource，会随 dll 一起进 publish-v2（用户真实库），所以默认必须是 `mode:'off'`，靠面板或 `?preview=1` 显式开启。

### 覆盖层内容（14 段）

语义 token 补齐 → 提案·浅 → 提案·暗 → 强调色预设 → 密度 → 字体栈（补 `Yu Gothic UI`/`Noto Sans JP`）→ sticky 错位修复 → 卡片死白修复 → 静止微阴影 → 选中态渐变收敛 → 硬编码 hex 换 token → 字号/圆角收敛 → `:focus-visible` + `prefers-reduced-motion` → 面板自身样式。

### 已实测结论（2026-12-17，publish-dev 真实库，构建后页面内度量）

构建 sha256 三处一致（`7ad40e631c52`），`/preview-theme.js` 200（32613 字节），面板随页面自动加载。

| 项 | 原始 | 覆盖后 |
| --- | --- | --- |
| sticky 错位 | 顶栏 63 / 筛选 top 55（吃掉 8px） | 56 / 56 ✓ |
| 卡底死白极差（同行卡片） | 最大 44px | 0px ✓ |
| 海报高度 | 全等（初版方案误判为「被拉伸」，已更正） | 全等 ✓ |
| 日文字体 | 全部走 fallback（20px「らんたい」量宽 80） | `Yu Gothic UI` 入栈（量宽 62.56）✓ |
| 卡片静止阴影 | `none` | `0 1px 2px rgba(16,24,40,.05)` ✓ |
| body 背景 | `rgb(242,243,246)` | 浅 `rgb(244,245,248)` / 暗 `rgb(20,22,27)` |

「按住看原始」实测：pointerdown 后 `data-mlp` 变 `light`、body 背景与 `.filterbar` top 同步切到提案值；pointerup 后回到 `(off)` / `rgb(242,243,246)` / `55px`，且 localStorage 里存的仍是 `mode:"off"`（按住不污染持久状态）。

暗色模式逐页对比度扫描（自写 WCAG 比值扫描器，逐元素合成有效背景色）：片库 / 演员 / 发行商 / 分类 / 刮削 / 设置 六页 + 详情抽屉，**实际缺陷 1 处**——`.seg-btn.sel` 原样式是 `background:var(--accent); color:#fff`，琥珀底白字暗色 2.4:1、浅色也只有 2.9:1，覆盖层改成 `color:var(--accent-ink)` 后 ≥ 7:1（已并入 P0 §5 的硬编码 hex 清单）。`.btn.primary` 曾被扫描器报为 1.2:1，是**误报**：扫描器只合成 `background-color`，没算 `background-image` 的渐变，实测渐变完好（暗色 `#e8b04a → #d99a2b`）、墨字对比充足。

### 三个测量陷阱（复现时注意）

- **隐藏标签页 `requestAnimationFrame` 被冻结**：面板度量最初用 rAF 触发，在后台/隐藏页上永远空白。已改 `setTimeout` 双次（80ms + 700ms）。
- **隐藏页 CSS transition 不推进**：`.btn` 带 `transition: background .15s`，切主题后 `getComputedStyle` 会一直返回切换前的旧背景色（实测 `.btn.ghost` 停在浅色 `rgb(244,245,248)`，而同一元素的 `--surface` 已是 `#22262e`）。自动化度量前先注入 `*{transition:none!important}`，否则会误判成「暗色漏了浅色底」。
- **密度档目前只改间距**（grid gap 14→10px 等），不改字号——`body` 仍是 14px。若要连字号一起收，属于 P2-b 的范围，需要动 `app.js` 的列数/`pageSize` 联动，覆盖层做不了。


