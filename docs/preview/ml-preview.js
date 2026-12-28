/* ═══════════════════════════════════════════════════════════════
   MovieLibrary · UI 美化预览层（P0 + P1）
   ───────────────────────────────────────────────────────────────
   这是**只读预览**，不修改产品任何代码：一层 CSS 覆盖 + 一个浮动控制面板。
   套在真实运行的界面上，看的是真数据、真布局、真封面。

   用法（三选一）：
   1) 先双击 MovieLibrary/publish-dev/MovieLibrary.exe 启动，
      然后用 Edge/Chrome 打开 http://127.0.0.1:8931 ，
      F12 → Console → 把本文件全文粘进去回车。
   2) 装 Tampermonkey，新建脚本，正文写：
        // @match http://127.0.0.1:8931/*
        // @run-at document-end
        然后把本文件全文贴在下面。
   3) 书签栏新建书签，网址填：
        javascript:fetch('file:///C:/D/AI_test/MovieLibrary/docs/preview/ml-preview.js').then(r=>r.text()).then(eval)
      （浏览器一般禁止 file:// fetch，此法多半不通，优先用 1 或 2）

   右下角面板可切：关闭 / 提案·浅 / 提案·暗 × 4 种强调色 × 2 档密度。
   选择存 localStorage('ml-preview-state')，刷新后保持。

   覆盖范围：P0 §1-§7 全部 + P1 暗色主题。
   **不含 P2-a 卡片叠字形态**（那需要改 DOM 结构，见 docs/ui-mockup.html 的真实尺寸演示）。
   ═══════════════════════════════════════════════════════════════ */
(function () {
  'use strict';
  if (window.__mlPreview) { try { window.__mlPreview.destroy(); } catch (e) {} }

  /* ─────────────────────────────────────────────
     CSS 覆盖层
     全部规则都以 html[data-mlp] 起头，未激活时零影响。
     ───────────────────────────────────────────── */
  const CSS = `
/* ═══ 0. 语义 token（把 ~150 处硬编码 hex 收进来，两套主题各自赋值）═══ */
html[data-mlp] {
  /* 尺度档位：21 种字号 → 7 档，15 种圆角 → 5 档 */
  --fs-2xs: 11px; --fs-xs: 12px; --fs-sm: 13px; --fs-md: 14px;
  --fs-lg: 16px;  --fs-xl: 20px; --fs-2xl: 24px;
  --r-xs: 4px; --r-sm: 8px; --r-md: 12px; --r-lg: 16px; --r-pill: 999px;
  --sh-1: 0 1px 2px rgba(16,24,40,.05);
  --sh-2: 0 4px 12px rgba(16,24,40,.08);
  --topbar-h: 56px;
  /* 语义色（下面两个主题块各自覆盖） */
  --code-bg:#f3e7c9;   --code-ink:#8a6d1f;
  --series-bg:#fbeaf3; --series-ink:#91215f; --series-bd:#e0a0c4; --series-hi:#e0559f; --series-hi2:#a02770;
  --comp2-bg:#eaf6f6;  --comp2-ink:#14686b;  --comp2-bd:#8fc9c9;  --comp2-hi:#35b0b0; --comp2-hi2:#1c7272;
  --comp3-bg:#efecfa;  --comp3-ink:#4a3a86;  --comp3-bd:#a998e0;  --comp3-hi:#7d64d4; --comp3-hi2:#4c3a94;
  --source:#3f74b8;    --source-soft:#6fa0dc;
  --pull:#6a4f9d;      --pull-soft:#9a7bc8;
  --rescrape:#2e8b6a;  --rescrape-soft:#4fbf95;
  --actor-ph-a:#c3aed6;--actor-ph-b:#b490c4;
  --danger-hover:#ff8080;
  --ok-ink:#2e7d5b;    --ok-bg:#e5f4ec;
  --bad-ink:#c0564f;   --bad-bg:#f9e9e7;   --bad-bd:#e8b4ae;
  --warn-ink:#b45309;
  --live-ink:#1a7f37;  --live-bg:rgba(46,160,67,.14);
  --zone-bg:#fff;      --zone-bd:#c9cfd9;  --zone-hi:#fffaf0; --zone-bd-hi:var(--accent);
  --work-bg:#fbfcfd;   --row2-hi:#f6f8fa;  --row2-sel-bg:#fdf6e8; --row2-sel-bd:#ecd3a0;
  --qchip-bg:#eef1f5;  --grip:#c3c9d4;     --cbx-bd:#b9c0cc;   --zempty:#b6bdc9;
  --log-bg:rgba(0,0,0,.04);
  --hl-up-bg:#fbf7ee;  --hl-up-bd:#cfc4a8; --hl-up-hi:#f7ecd6;
  --imp-bd:#d9d9d9;    --imp-list-bd:#eee; --imp-item-bd:#f2f2f2; --imp-hover:#faf7f0;
  --imp-ink:#2b2b2b;   --imp-mute:#8a8a8a; --imp-hint:#6b6b6b;
  --imp-bar-bg:#f0ead9;--imp-bar-in:#b8860b;
  --imp-err-bg:#fdf6f1;--imp-err-bd:#f0dcd0;--imp-err-ink:#9a4a2a;
  --nfo-bg:#e6efe6;    --nfo-ink:#3f7a3f;
}

/* ═══ 1. 提案·浅 ═══ */
html[data-mlp="light"] {
  --bg:#f4f5f8; --bg-glow:rgba(185,122,42,.06);
  --panel:#fff; --surface:#f5f6f9; --surface2:#eaecf1;
  --border:#dfe2e8; --border-soft:#eaecef;
  --text:#1f232b; --muted:#5a6170; --faint:#767d8e;
  --accent:#b97a2a; --accent-deep:#8a5a1c; --accent-ink:#201605; --amber-hi:#d99a2b;
  --star:#b97a2a; --star-empty:#98a0b1;
  --shadow:0 12px 32px rgba(16,24,40,.16);
  --scrim:rgba(30,33,44,.4);
}
/* ═══ 2. 提案·暗 ═══ */
html[data-mlp="dark"] {
  --bg:#14161b; --bg-glow:rgba(217,154,43,.07);
  --panel:#1b1e25; --surface:#22262e; --surface2:#2b303a;
  --border:#333944; --border-soft:rgba(255,255,255,.07);
  --text:#e7e9ee; --muted:#a8afbd; --faint:#838b9b;
  /* 强调色提亮一档，否则深底上对比度不足 WCAG AA 4.5:1 */
  --accent:#d99a2b; --accent-deep:#e8b04a; --accent-ink:#1c1405; --amber-hi:#e8b04a;
  --blue:#6f97ee; --danger:#e5685f; --success:#4fb37f;
  --star:#e8b04a; --star-empty:#4d5563;
  --shadow:0 14px 36px rgba(0,0,0,.55);
  --scrim:rgba(8,9,13,.62);
  --sh-1:0 1px 2px rgba(0,0,0,.4);
  --sh-2:0 4px 12px rgba(0,0,0,.45);
  /* 语义色暗色版：不能只反转背景 */
  --code-bg:#3a3220;   --code-ink:#e3c377;
  --series-bg:#3a2431; --series-ink:#eda4cd; --series-bd:#6b3a55; --series-hi:#e0559f; --series-hi2:#a02770;
  --comp2-bg:#1d3335;  --comp2-ink:#8fd8d8;  --comp2-bd:#2f5b5e;  --comp2-hi:#35b0b0; --comp2-hi2:#1c7272;
  --comp3-bg:#2a2540;  --comp3-ink:#b6a6ec;  --comp3-bd:#4a3f78;  --comp3-hi:#7d64d4; --comp3-hi2:#4c3a94;
  --source:#7fa8e0;    --source-soft:#3f5f8c;
  --pull:#b39ad8;      --pull-soft:#5d4a86;
  --rescrape:#63c79a;  --rescrape-soft:#2c5c48;
  --actor-ph-a:#6b5a80;--actor-ph-b:#57486a;
  --danger-hover:#ff9b93;
  --ok-ink:#63c78a;    --ok-bg:#16301f;
  --bad-ink:#f08a80;   --bad-bg:#3a1f1c;     --bad-bd:#6b3a35;
  --warn-ink:#e0a44a;
  --live-ink:#63c78a;  --live-bg:rgba(79,179,127,.16);
  --zone-bg:#1b1e25;   --zone-bd:#3d4450;    --zone-hi:#2a2418;
  --work-bg:#191c22;   --row2-hi:#262b34;    --row2-sel-bg:#2f2a1c; --row2-sel-bd:#6b5a30;
  --qchip-bg:#2b303a;  --grip:#4a515e;       --cbx-bd:#4d5563;      --zempty:#5b6371;
  --log-bg:rgba(255,255,255,.05);
  --hl-up-bg:#241f16;  --hl-up-bd:#5a4c30;   --hl-up-hi:#33291a;
  --imp-bd:#3d4450;    --imp-list-bd:#333944;--imp-item-bd:#282d36; --imp-hover:#22262e;
  --imp-ink:#e7e9ee;   --imp-mute:#838b9b;   --imp-hint:#a8afbd;
  --imp-bar-bg:#2b303a;--imp-bar-in:#d99a2b;
  --imp-err-bg:#2a1d1a;--imp-err-bd:#5a3a34; --imp-err-ink:#eda9a0;
  --nfo-bg:#1d2b1f;    --nfo-ink:#8fd0a0;
}

/* ═══ 3. 强调色预设（覆盖 accent 一族）═══ */
html[data-mlp][data-mlp-accent="indigo"]   { --accent:#4a5fc0; --accent-deep:#33418f; --accent-ink:#f2f4ff; --amber-hi:#6f83e0; --star:#4a5fc0; }
html[data-mlp="dark"][data-mlp-accent="indigo"] { --accent:#7d90ee; --accent-deep:#9dabf5; --accent-ink:#0e1230; --amber-hi:#9dabf5; --star:#7d90ee; }
html[data-mlp][data-mlp-accent="magenta"]  { --accent:#b03a72; --accent-deep:#85275a; --accent-ink:#fff0f6; --amber-hi:#d95a92; --star:#b03a72; }
html[data-mlp="dark"][data-mlp-accent="magenta"]{ --accent:#e0699f; --accent-deep:#eda0c4; --accent-ink:#2e0c1c; --amber-hi:#eda0c4; --star:#e0699f; }
html[data-mlp][data-mlp-accent="graphite"] { --accent:#4d5566; --accent-deep:#333a48; --accent-ink:#f4f6fa; --amber-hi:#6d7688; --star:#4d5566; }
html[data-mlp="dark"][data-mlp-accent="graphite"]{ --accent:#98a1b3; --accent-deep:#c2c9d6; --accent-ink:#14161b; --amber-hi:#c2c9d6; --star:#98a1b3; }

/* ═══ 4. 密度 ═══ */
html[data-mlp][data-mlp-density="compact"] { --mlp-gap:10px; --mlp-body-pad:14px; --mlp-info-pad:8px 10px 10px; }
html[data-mlp][data-mlp-density="cozy"]    { --mlp-gap:14px; --mlp-body-pad:22px; --mlp-info-pad:11px 13px 13px; }

/* ═══ 5. P0 §2 字体栈：补日文字形（Yu Gothic UI 必须在雅黑之前）═══ */
html[data-mlp] body,
html[data-mlp] input, html[data-mlp] select, html[data-mlp] textarea, html[data-mlp] button {
  font-family: "Segoe UI Variable Text","Segoe UI","Yu Gothic UI","Noto Sans JP","Microsoft YaHei",sans-serif;
}
html[data-mlp] body { font-feature-settings: "palt" 1; }
html[data-mlp] .sc-cookie { font-family: ui-monospace, Consolas, "Yu Gothic UI", monospace; }

/* ═══ 6. P0 §3 sticky 错位：顶栏实测 63px，筛选栏却 top:55px → 上沿被吃掉 8px ═══ */
html[data-mlp] .topbar { height: var(--topbar-h); padding-top: 0; padding-bottom: 0; }
html[data-mlp] .filterbar { top: var(--topbar-h); }

/* ═══ 7. P0 §4 卡片底部死白：真机实测同行 46/2/38px，最多差 44px ═══
   机理：.poster 是 block 子元素、aspect-ratio 不会被拉伸（真机实测六张全等），
   差值全沉淀成 .card-info 下方空白。修法是把标签钳到一行让信息块等高。
   ⚠ 别给 .poster 加 flex:1 —— 那才会真把封面拉变形。 */
html[data-mlp] .card { display: flex; flex-direction: column; }
html[data-mlp] .card-info { flex: 1 1 auto; display: flex; flex-direction: column; padding: var(--mlp-info-pad); }
html[data-mlp] .card-tags {
  margin-top: auto; max-height: 20px; overflow: hidden;
  -webkit-mask-image: linear-gradient(90deg, #000 84%, transparent);
          mask-image: linear-gradient(90deg, #000 84%, transparent);
}

/* ═══ 8. P0 §5 静止卡片补一级微阴影（现状 box-shadow:none，hover 才有 --shadow，落差突兀）═══ */
html[data-mlp] .card { box-shadow: var(--sh-1); }
html[data-mlp] .card:hover { box-shadow: var(--shadow); }
html[data-mlp="dark"] .card { box-shadow: var(--sh-1), inset 0 0 0 1px rgba(255,255,255,.035); }
html[data-mlp] .topbar { background: color-mix(in srgb, var(--panel) 92%, transparent); }
html[data-mlp] .filterbar { background: color-mix(in srgb, var(--panel) 80%, transparent); box-shadow: var(--sh-1); }

/* ═══ 9. P0 §5 渐变收敛：只留 .btn.primary / .icon-btn.top.primary ═══ */
html[data-mlp] .side-item.on {
  background: color-mix(in srgb, var(--accent) 13%, transparent);
  color: var(--accent-deep); font-weight: 600;
  border-radius: 0 9px 9px 0; position: relative;
}
html[data-mlp] .side-item.on::before {
  content:""; position:absolute; left:-10px; top:6px; bottom:6px; width:3px;
  border-radius:0 3px 3px 0; background:var(--accent);
}
html[data-mlp] .side-item.on .side-badge { background: var(--accent); color: var(--accent-ink); }
html[data-mlp] .chip.on,
html[data-mlp] .viewtoggle button.on,
html[data-mlp] .icon-btn.on,
html[data-mlp] .card-cbx.on,
html[data-mlp] .st-tabs button.on,
html[data-mlp] .st-rt-tabs button.on,
html[data-mlp] .facet-tabs button.on,
html[data-mlp] .tm-tabs button.on,
html[data-mlp] .gif-tag,
html[data-mlp] .hl-head h4 i,
html[data-mlp] .lb-count i,
html[data-mlp] .seg-btn.sel { background: var(--accent); color: var(--accent-ink); }
/* 原样式 .seg-btn.sel 是 background:var(--accent) + color:#fff，琥珀底上白字只有 2.4:1（暗色）/2.9:1（浅色），
   换 --accent-ink 后 ≥ 7:1；顺带把「选中」从渐变收成纯色，和 chip/tabs 统一。 */
html[data-mlp] .chip.on i,
html[data-mlp] .tm-tabs button.on .tm-tabn { background: rgba(255,255,255,.26); color: var(--accent-ink); }
/* 复合/系列标签选中态：渐变 → 纯色 */
html[data-mlp] .tag-chip.comp2.on  { background: var(--comp2-hi2); color:#fff; }
html[data-mlp] .tag-chip.comp3.on  { background: var(--comp3-hi2); color:#fff; }
html[data-mlp] .tag-chip.series.on { background: var(--series-hi2); color:#fff; }

/* ═══ 10. 把硬编码 hex 改指向 token（一次改，两套主题都跟）═══ */
html[data-mlp] .card-code, html[data-mlp] .imp-code, html[data-mlp] .sj-paused { background: var(--code-bg); color: var(--code-ink); }
html[data-mlp] .imp-nfo { background: var(--nfo-bg); color: var(--nfo-ink); }
html[data-mlp] .minitag.series { background: var(--series-bg); color: var(--series-ink); border-color: var(--series-bd); }
html[data-mlp] .minitag.series:hover { background: color-mix(in srgb, var(--series-ink) 14%, var(--series-bg)); border-color: var(--series-ink); }
html[data-mlp] .tag-chip.series { background: var(--series-bg); color: var(--series-ink); border-color: var(--series-bd); }
html[data-mlp] .tag-chip.series i { background: color-mix(in srgb, var(--series-ink) 14%, var(--series-bg)); color: var(--series-ink); }
html[data-mlp] .tag-chip.series:hover { background: color-mix(in srgb, var(--series-ink) 12%, var(--series-bg)); border-color: var(--series-ink); }
html[data-mlp] .tag-chip.comp2 { background: var(--comp2-bg); color: var(--comp2-ink); border-color: var(--comp2-bd); }
html[data-mlp] .tag-chip.comp2 i { background: color-mix(in srgb, var(--comp2-ink) 12%, var(--comp2-bg)); color: var(--comp2-ink); }
html[data-mlp] .tag-chip.comp3 { background: var(--comp3-bg); color: var(--comp3-ink); border-color: var(--comp3-bd); }
html[data-mlp] .tag-chip.comp3 i { background: color-mix(in srgb, var(--comp3-ink) 12%, var(--comp3-bg)); color: var(--comp3-ink); }
html[data-mlp] .icon-btn.source { color: var(--source); border-color: color-mix(in srgb, var(--source-soft) 45%, transparent); background: color-mix(in srgb, var(--source-soft) 10%, var(--surface)); }
html[data-mlp] .icon-btn.pull { color: var(--pull); border-color: color-mix(in srgb, var(--pull-soft) 45%, transparent); background: color-mix(in srgb, var(--pull-soft) 10%, var(--surface)); }
html[data-mlp] .icon-btn.rescrape { color: var(--rescrape); border-color: color-mix(in srgb, var(--rescrape-soft) 45%, transparent); background: color-mix(in srgb, var(--rescrape-soft) 10%, var(--surface)); }
html[data-mlp] .cmp-badge { background: color-mix(in srgb, var(--source-soft) 18%, var(--surface)); color: var(--source); border-color: color-mix(in srgb, var(--source-soft) 38%, transparent); }
html[data-mlp] .card-del:hover, html[data-mlp] .drawer-close:hover, html[data-mlp] .lb-close:hover { color: var(--danger-hover); border-color: var(--danger-hover); }
/* .btn.danger 现状是 #ff8080  pale red on pale red —— 浅色下对比度也不够，一并修 */
html[data-mlp] .btn.danger { color: var(--danger); background: color-mix(in srgb, var(--danger) 10%, var(--surface)); border-color: color-mix(in srgb, var(--danger) 40%, transparent); }
html[data-mlp] .btn.danger:hover { background: color-mix(in srgb, var(--danger) 18%, var(--surface)); color: var(--danger); }
html[data-mlp] .sj-head.done span { color: var(--ok-ink); }   html[data-mlp] .sj-head.done i { background: var(--ok-bg); color: var(--ok-ink); }
html[data-mlp] .sj-head.fail span { color: var(--bad-ink); }  html[data-mlp] .sj-head.fail i { background: var(--bad-bg); color: var(--bad-ink); }
html[data-mlp] .sj-msg.err, html[data-mlp] .sj-ek.ek-severe { color: var(--bad-ink); }
html[data-mlp] .plugin-state.live { background: var(--live-bg); color: var(--live-ink); }
html[data-mlp] .plugin-log { background: var(--log-bg); }
html[data-mlp] .cfg-msg.warn, html[data-mlp] .st-rt-dirty { color: var(--warn-ink); }
html[data-mlp] .sj-rp-sites td.bad { color: var(--danger); }
/* 演员/厂牌无图占位渐变 */
html[data-mlp] .actor-cover .actor-ph, html[data-mlp] .ad-avatar .actor-ph, html[data-mlp] .ad-cand-ph { background: linear-gradient(135deg, var(--actor-ph-a), var(--actor-ph-b)); }
/* 标签管理整页 / 拖放区（现状 #fff、#fbfcfd 写死，暗色下会是刺眼白块） */
html[data-mlp] .tm-work { background: var(--work-bg); }
html[data-mlp] .tm-rules .tm-row, html[data-mlp] .tm-grow, html[data-mlp] .zone { background: var(--zone-bg); }
html[data-mlp] .zone { border-color: var(--zone-bd); }
html[data-mlp] .zone:hover { border-color: var(--zone-bd-hi); background: var(--zone-hi); }
html[data-mlp] .zone.del:hover { border-color: var(--danger); background: color-mix(in srgb, var(--danger) 8%, var(--zone-bg)); }
html[data-mlp] .zone.del .zt span:first-child { color: var(--danger); }
html[data-mlp] .tm-row2:hover { background: var(--row2-hi); border-color: var(--border); }
html[data-mlp] .tm-row2.sel { background: var(--row2-sel-bg); border-color: var(--row2-sel-bd); }
html[data-mlp] .qchip { background: var(--qchip-bg); }
html[data-mlp] .grip { color: var(--grip); }
html[data-mlp] .cbx { border-color: var(--cbx-bd); }
html[data-mlp] .zempty { color: var(--zempty); }
html[data-mlp] .tm-plus { border-color: var(--cbx-bd); }
html[data-mlp] .tm-plus:hover { border-color: var(--accent); color: var(--accent-deep); background: var(--zone-hi); }
html[data-mlp] .hl-up { background: var(--hl-up-bg); border-color: var(--hl-up-bd); }
html[data-mlp] .hl-up:hover { background: var(--hl-up-hi); border-color: var(--accent); }
html[data-mlp] .hl-grid.drop .hl-up { background: var(--hl-up-hi); }
/* 导入弹窗：一整套遗留独立配色，并入 token 后与全站同源 */
html[data-mlp] .imp-hint { color: var(--imp-hint); }
html[data-mlp] .imp-row input { border-color: var(--imp-bd); background: var(--surface); color: var(--text); font-size: var(--fs-sm); border-radius: var(--r-sm); }
html[data-mlp] .imp-list { border-color: var(--imp-list-bd); background: var(--panel); }
html[data-mlp] .imp-item { border-bottom-color: var(--imp-item-bd); }
html[data-mlp] .imp-item:hover { background: var(--imp-hover); }
html[data-mlp] .imp-item .t { color: var(--imp-ink); font-size: var(--fs-sm); }
html[data-mlp] .imp-item .m, html[data-mlp] .imp-empty { color: var(--imp-mute); }
html[data-mlp] .imp-item input[type=checkbox] { accent-color: var(--accent); }
html[data-mlp] .imp-bar { background: var(--imp-bar-bg); }
html[data-mlp] .imp-bar-in { background: var(--imp-bar-in); }
html[data-mlp] .imp-stat { color: var(--imp-ink); font-size: var(--fs-sm); }
html[data-mlp] .imp-errors { background: var(--imp-err-bg); border-color: var(--imp-err-bd); color: var(--imp-err-ink); }

/* ═══ 11. P0 §1 字号/圆角收敛（覆盖高频可见处；9/10/10.5px 一律上提到 11px）═══ */
html[data-mlp] .gif-tag, html[data-mlp] .lb-count i { font-size: var(--fs-2xs); }
html[data-mlp] .minitag, html[data-mlp] .tm-lvl, html[data-mlp] .cmp-badge,
html[data-mlp] .st-rt-idx, html[data-mlp] .tm-tabn, html[data-mlp] .side-badge,
html[data-mlp] .hl-head h4 i, html[data-mlp] .chip i { font-size: var(--fs-2xs); }
html[data-mlp] .st-net-flag, html[data-mlp] .ad-lock { font-size: var(--fs-2xs); }
html[data-mlp] .card-meta, html[data-mlp] .card-date { font-size: var(--fs-xs); }
html[data-mlp] .card-title { font-size: var(--fs-md); }
html[data-mlp] .card-code { font-size: var(--fs-xs); border-radius: var(--r-xs); }
html[data-mlp] .btn, html[data-mlp] .icon-btn, html[data-mlp] .select,
html[data-mlp] .search input, html[data-mlp] .field input, html[data-mlp] .field textarea,
html[data-mlp] .st-num, html[data-mlp] .sc-input, html[data-mlp] .scrape-input input,
html[data-mlp] .tm-search, html[data-mlp] .viewtoggle button { border-radius: var(--r-sm); }
html[data-mlp] .card, html[data-mlp] .actor-card, html[data-mlp] .ad-panel,
html[data-mlp] .st-page, html[data-mlp] .sj-page, html[data-mlp] .tm-page,
html[data-mlp] .batchbar { border-radius: var(--r-md); }
html[data-mlp] .drawer { border-radius: var(--r-lg); }
html[data-mlp] .modal, html[data-mlp] .cmp-dialog { border-radius: var(--r-md); }
html[data-mlp] .chip, html[data-mlp] .tag-chip, html[data-mlp] .st-tabs button,
html[data-mlp] .facet-tabs button, html[data-mlp] .st-rt-tabs button { border-radius: var(--r-pill); }

/* ═══ 12. 密度 ═══ */
html[data-mlp] .grid, html[data-mlp] .grid.cols6 { gap: var(--mlp-gap); }
html[data-mlp] .body { padding: var(--mlp-body-pad); }
html[data-mlp] .actor-grid { gap: var(--mlp-gap); }

/* ═══ 13. P0 §7 可访问性与动效降级（现状两者 0 命中）═══ */
html[data-mlp] :focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
@media (prefers-reduced-motion: reduce) {
  html[data-mlp] *, html[data-mlp] *::before, html[data-mlp] *::after {
    animation-duration: .01ms !important; animation-iteration-count: 1 !important;
    transition-duration: .01ms !important;
  }
}
/* 灯箱本来就是深色，暗色主题下把背景拉近 --bg，消除明暗割裂 */
html[data-mlp="dark"] .overlay.lb { background: rgba(8,9,13,.9); }
/* 滚动条跟随主题 */
html[data-mlp="dark"] { scrollbar-color: var(--surface2) var(--bg); }
html[data-mlp="dark"] ::-webkit-scrollbar-track { background: var(--bg); }
html[data-mlp="dark"] ::-webkit-scrollbar-thumb { background: var(--surface2); border-color: var(--bg); }

/* ═══ 14. 控制面板自身 ═══ */
#mlp-panel {
  position: fixed; right: 16px; bottom: 16px; z-index: 99999;
  width: 236px; padding: 11px 13px 12px;
  background: rgba(24,27,33,.94); color: #e7e9ee;
  border: 1px solid rgba(255,255,255,.13); border-radius: 12px;
  box-shadow: 0 12px 34px rgba(0,0,0,.42);
  font: 12px/1.5 "Segoe UI Variable Text","Segoe UI","Yu Gothic UI","Microsoft YaHei",sans-serif;
  backdrop-filter: blur(10px);
}
#mlp-panel.min { width: auto; padding: 0; background: none; border: 0; box-shadow: none; backdrop-filter: none; }
#mlp-panel.min .mlp-body { display: none; }
#mlp-toggle {
  display: block; margin-left: auto; background: rgba(217,154,43,.9); color: #1c1405;
  border: 0; border-radius: 8px; padding: 5px 11px; font: 700 11.5px/1.4 inherit; cursor: pointer;
}
#mlp-panel.min #mlp-toggle { box-shadow: 0 6px 20px rgba(0,0,0,.4); }
.mlp-body { margin-top: 9px; }
.mlp-grp { margin-bottom: 9px; }
.mlp-grp > b { display: block; font-size: 10.5px; font-weight: 600; letter-spacing: .6px; color: #98a1b3; margin-bottom: 5px; text-transform: uppercase; }
.mlp-seg { display: flex; gap: 3px; background: rgba(255,255,255,.07); padding: 3px; border-radius: 9px; }
.mlp-seg button {
  flex: 1; border: 0; border-radius: 6px; padding: 4px 2px; cursor: pointer;
  background: none; color: #a8afbd; font: 600 11.5px/1.3 inherit; white-space: nowrap;
}
.mlp-seg button:hover { color: #fff; background: rgba(255,255,255,.08); }
.mlp-seg button.on { background: #d99a2b; color: #1c1405; }
.mlp-sw { display: flex; gap: 6px; }
.mlp-sw button {
  flex: 1; height: 24px; border-radius: 7px; cursor: pointer;
  border: 2px solid transparent; padding: 0; position: relative;
}
.mlp-sw button.on { border-color: #fff; }
.mlp-sw button span { position: absolute; inset: auto 0 1px; font: 700 8.5px/1 inherit; color: rgba(255,255,255,.9); text-align: center; text-shadow: 0 1px 2px rgba(0,0,0,.6); }
.mlp-note { font-size: 10.5px; color: #838b9b; line-height: 1.55; margin-top: 2px; }
.mlp-metrics { border-top: 1px solid rgba(255,255,255,.12); padding-top: 8px; font-size: 10.5px; color: #a8afbd; font-variant-numeric: tabular-nums; }
.mlp-metrics div { display: flex; justify-content: space-between; gap: 8px; padding: 1.5px 0; }
.mlp-metrics b { color: #e7e9ee; font-weight: 600; }
.mlp-metrics b.good { color: #63c78a; }
`;

  /* ─────────────────────────────────────────────
     注入与面板
     ───────────────────────────────────────────── */
  const STYLE_ID = 'ml-preview-css';
  let style = document.getElementById(STYLE_ID);
  if (!style) { style = document.createElement('style'); style.id = STYLE_ID; document.head.appendChild(style); }
  style.textContent = CSS;

  const KEY = 'ml-preview-state';
  const S = Object.assign({ mode: 'light', accent: 'amber', density: 'cozy', min: false },
    (() => { try { return JSON.parse(localStorage.getItem(KEY) || '{}'); } catch (e) { return {}; } })());

  const ACCENTS = [
    ['amber',    '琥珀', '#b97a2a'],
    ['indigo',   '靛蓝', '#4a5fc0'],
    ['magenta',  '品红', '#b03a72'],
    ['graphite', '石墨', '#4d5566'],
  ];

  const panel = document.createElement('div');
  panel.id = 'mlp-panel';
  panel.innerHTML = `
    <button id="mlp-toggle" title="折叠/展开预览面板">美化预览</button>
    <div class="mlp-body">
      <div class="mlp-grp"><b>方案</b>
        <div class="mlp-seg" id="mlp-mode">
          <button data-v="off">原始</button><button data-v="light">提案·浅</button><button data-v="dark">提案·暗</button>
        </div>
      </div>
      <div class="mlp-grp"><b>强调色</b><div class="mlp-sw" id="mlp-accent"></div></div>
      <div class="mlp-grp"><b>密度</b>
        <div class="mlp-seg" id="mlp-density">
          <button data-v="cozy">舒适</button><button data-v="compact">紧凑</button>
        </div>
      </div>
      <div class="mlp-note">只读覆盖层，未改产品代码。选择存 localStorage。</div>
      <div class="mlp-metrics" id="mlp-metrics"></div>
    </div>`;
  document.body.appendChild(panel);

  const sw = panel.querySelector('#mlp-accent');
  ACCENTS.forEach(([v, label, hex]) => {
    const b = document.createElement('button');
    b.dataset.v = v; b.style.background = hex; b.title = label;
    b.innerHTML = `<span>${label}</span>`;
    sw.appendChild(b);
  });

  function apply() {
    const root = document.documentElement;
    if (S.mode === 'off') { delete root.dataset.mlp; }
    else { root.dataset.mlp = S.mode; }
    root.dataset.mlpAccent = S.accent;
    root.dataset.mlpDensity = S.density;
    panel.classList.toggle('min', !!S.min);
    panel.querySelectorAll('#mlp-mode button').forEach(b => b.classList.toggle('on', b.dataset.v === S.mode));
    panel.querySelectorAll('#mlp-density button').forEach(b => b.classList.toggle('on', b.dataset.v === S.density));
    panel.querySelectorAll('#mlp-accent button').forEach(b => b.classList.toggle('on', b.dataset.v === S.accent));
    try { localStorage.setItem(KEY, JSON.stringify(S)); } catch (e) {}
    /* 不用 requestAnimationFrame：后台/隐藏标签页 rAF 被冻结，度量面板会一直空白。
       两次 setTimeout —— 80ms 拿当帧布局，700ms 兜住异步渲染（海报、分页切换）。 */
    clearTimeout(apply._t1); clearTimeout(apply._t2);
    apply._t1 = setTimeout(measure, 80);
    apply._t2 = setTimeout(measure, 700);
  }

  /* 实时度量：把方案里那几个数字在当前模式下现场测一遍 */
  function measure() {
    const el = panel.querySelector('#mlp-metrics');
    if (!el) return;
    const active = S.mode !== 'off';
    const q = s => document.querySelector(s);
    const h = e => e ? Math.round(e.getBoundingClientRect().height) : null;
    const rows = [];

    const tb = q('.topbar'), fb = q('.filterbar');
    if (tb && fb) {
      const tbh = h(tb), fbt = parseFloat(getComputedStyle(fb).top);
      const ok = Math.abs(tbh - fbt) <= 1;
      rows.push(['sticky 偏移', `顶栏${tbh} / 筛选top${fbt}`, ok]);
    }
    const cards = [...document.querySelectorAll('.grid > .card')];
    if (cards.length) {
      const slack = cards.map(c => h(c) - h(c.querySelector('.poster')) - h(c.querySelector('.card-info')));
      const spread = Math.max(...slack) - Math.min(...slack);
      rows.push(['卡底死白极差', `${spread}px`, spread <= 4]);
      rows.push(['卡片高', `${h(cards[0])}px`, null]);
      const posters = [...new Set(cards.map(c => h(c.querySelector('.poster'))))];
      rows.push(['海报高度', posters.length === 1 ? `${posters[0]}px 全等` : posters.join('/') + ' 不等', posters.length === 1]);
    }
    const t = q('.card-title');
    if (t) {
      const ff = getComputedStyle(t).fontFamily;
      rows.push(['日文字体入栈', /Yu Gothic/i.test(ff) ? 'Yu Gothic UI ✓' : '未生效', /Yu Gothic/i.test(ff)]);
    }
    if (!active) rows.push(['状态', '原始（未覆盖）', null]);
    el.innerHTML = rows.map(([k, v, ok]) =>
      `<div><span>${k}</span><b class="${ok === true ? 'good' : ''}">${v}</b></div>`).join('');
  }

  panel.querySelector('#mlp-toggle').addEventListener('click', () => { S.min = !S.min; apply(); });
  panel.querySelector('#mlp-mode').addEventListener('click', e => {
    const b = e.target.closest('button'); if (!b) return; S.mode = b.dataset.v; apply();
  });
  panel.querySelector('#mlp-density').addEventListener('click', e => {
    const b = e.target.closest('button'); if (!b) return; S.density = b.dataset.v; apply();
  });
  panel.querySelector('#mlp-accent').addEventListener('click', e => {
    const b = e.target.closest('button'); if (!b) return; S.accent = b.dataset.v; apply();
  });

  apply();
  /* 切到别的分区（演员/刮削/设置）后卡片不在 DOM 里，重新度量 */
  const mo = new MutationObserver(() => { clearTimeout(mo._t); mo._t = setTimeout(measure, 260); });
  mo.observe(document.body, { childList: true, subtree: true });

  window.__mlPreview = {
    set(mode, accent, density) { if (mode) S.mode = mode; if (accent) S.accent = accent; if (density) S.density = density; apply(); },
    destroy() {
      mo.disconnect();
      delete document.documentElement.dataset.mlp;
      delete document.documentElement.dataset.mlpAccent;
      delete document.documentElement.dataset.mlpDensity;
      panel.remove(); style.remove();
      delete window.__mlPreview;
    },
  };
  console.log('%c[ML Preview] 已加载', 'color:#d99a2b;font-weight:700',
    '· __mlPreview.set("dark") 切暗色 · __mlPreview.set("off") 还原 · __mlPreview.destroy() 卸载');
})();
