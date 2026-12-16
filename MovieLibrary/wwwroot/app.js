const { createApp, nextTick } = Vue;

// 图片走一年强缓存，只有「原地覆盖同名文件」的全局重生成需要破缓存，版本号持久化以免每次启动全量重下
function loadThumbVer() { try { return Number(localStorage.getItem('mlThumbVer')) || 0; } catch (e) { return 0; } }
function saveThumbVer(v) { try { localStorage.setItem('mlThumbVer', String(v)); } catch (e) { } }

// 网络检测（只读）：sidecar /v1/sources 与 /v1/sources/health 的枚举值 → 中文文案
const NET_CT = { censored: '有码', uncensored: '无码', fc2: 'FC2', chinese: '国产', amateur: '素人', western: '欧美', hentai: '动画' };
const FIELD_CN = { title: '标题', plot: '简介', actors: '演员', directors: '导演', tags: '标签', series: '系列', release: '发行日', studio: '片商', publisher: '出版', label: '厂牌', runtime: '时长', rating: '评分', poster: '封面', thumb: '封套', trailer: '预告', extrafanart: '剧照', number: '番号', original_title: '原题' };
const EK_CN = { not_found: '查无此号', route_disabled: '路由禁用', timeout: '超时', rate_limited: '限速', parse: '解析失败', network: '网络错误', unknown: '未知' };
const NET_REASON = {
  cloudflare_challenge: 'Cloudflare 人机验证', cloudflare_blocked: 'Cloudflare 拦截', geo_restricted: '地域限制',
  ip_banned: 'IP 被封', age_verification: '需年龄验证', timeout: '超时', network: '网络错误', rate_limited: '限流',
  server_error: '服务器错误', http_error: 'HTTP 错误', api_error: '接口错误', empty_response: '空响应',
  not_found: '查无此文', no_usable_metadata: '无可用元数据', parse_error: '解析失败',
  crawler_unavailable: '爬虫不可用', unexpected: '未知错误'
};
const NET_SKIP = {
  missing_credential: '缺凭据', unknown_source: '源未启用', no_http_upstream: '非 HTTP 源',
  undeclared: '未声明探测地址', no_url: '无探测地址'
};

const StarDisplay = {
  props: { rating: { type: Number, default: 0 }, size: { type: Number, default: 13 } },
  computed: {
    pct() { return Math.max(0, Math.min(100, this.rating / 5 * 100)); }
  },
  template: `
    <span class="stars" :style="{fontSize: size+'px'}" :title="rating ? rating.toFixed(1)+' 星' : '未评分'">★★★★★<span class="fill" :style="{width: pct+'%'}">★★★★★</span></span>`
};

const StarInput = {
  props: { modelValue: { type: Number, default: 0 } },
  emits: ['update:modelValue'],
  data() { return { hover: 0 }; },
  computed: {
    shown() { return this.hover || this.modelValue; }
  },
  methods: {
    set(v) { this.$emit('update:modelValue', v === this.modelValue ? 0 : v); }
  },
  template: `
    <span class="star-input" @mouseleave="hover=0">
      <template v-for="s in 5" :key="s">
        <span class="half left" :class="{lit: shown >= s-0.5}" @mouseenter="hover=s-0.5" @click="set(s-0.5)">
          <svg viewBox="0 0 24 24" fill="currentColor"><path d="M12 2l2.9 6.3 6.9.8-5.1 4.7 1.4 6.8-6.1-3.5-6.1 3.5 1.4-6.8L2.2 9.1l6.9-.8z"/></svg>
        </span>
        <span class="half right" :class="{lit: shown >= s}" @mouseenter="hover=s" @click="set(s)">
          <svg viewBox="0 0 24 24" fill="currentColor"><path d="M12 2l2.9 6.3 6.9.8-5.1 4.7 1.4 6.8-6.1-3.5-6.1 3.5 1.4-6.8L2.2 9.1l6.9-.8z"/></svg>
        </span>
      </template>
      <span class="val">{{ shown ? shown.toFixed(1) : '' }}</span>
      <button v-if="modelValue>0" class="clear-rate" @click.stop="$emit('update:modelValue',0)" title="清除评分">清除</button>
    </span>`
};

async function api(url, options, timeoutMs = 60000) {
  let res;
  try {
    res = await fetch(url, { signal: AbortSignal.timeout(timeoutMs), ...options });
  } catch (e) {
    if (e && (e.name === 'TimeoutError' || e.name === 'AbortError')) throw new Error('请求超时，请重试');
    throw e;
  }
  if (!res.ok) {
    let msg = `请求失败 (${res.status})`;
    let data = null;
    try {
      const t = await res.text();
      try { data = JSON.parse(t); } catch {}
      if (data && typeof data.message === 'string' && data.message) msg = data.message;
      else if (t && t.length < 200) msg = t.replace(/"/g, '');
    } catch {}
    const e = new Error(msg);
    e.status = res.status;
    e.data = data;
    throw e;
  }
  const text = await res.text();
  return text ? JSON.parse(text) : null;
}

const app = createApp({
  components: { StarDisplay, StarInput },
  data() {
    return {
      movies: [], total: 0, page: 1, pageSize: 30, loading: false,
      batch: { on: false, sel: [], busy: false },
      meta: { tags: [], years: [], series: [], seriesFacets: [], labelFacets: [], companyFacets: [], actors: [], tagRules: [], seriesRules: [], deletedTags: [], tagGroups: {}, composites: [], stats: { total: 0, avg: 0, thisYear: 0 } },
      // year 单值换成 yearFrom/yearTo 区间：万级库下「全部年份」下拉要滚几千项，区间才用得动
      filters: { q: '', tags: [], series: '', cast: '', label: '', company: '', minRate: 0, maxRate: 0, yearFrom: '', yearTo: '', minDur: '', maxDur: '', noPoster: false, noMeta: false, sort: 'added' },
      advPicker: false,
      section: 'library',
      facetTab: 'tags',
      companyTab: 'label',
      // 分类页/选择器长列表分批显示：万级库下标签约 3000、系列约 2000、发行商约 1500，
      // 一次性渲染会造出上万个 DOM 节点（每个 chip 还带 transition），首帧布局卡数秒
      facetLimit: 80, facetExpanded: {},
      actorTab: 'active', actorPage: 1, actorPageSize: 30, avatarLoading: false, actorDetail: null, actorInfoEdit: null, actorReturn: null,
      aliasOpen: false, aliasHidden: 0, reviewOpen: false, reviewLong: false,
      actorScrape: { busy: false, msg: '', candidates: [], showCandidates: false }, actorAvatarUploading: false,
      facetFocus: '',
      tagPicker: { open: false, q: '' },
      // 已加载过的 meta 分区：切 section 时只补拉还没加载过的，脏了才整包重拉
      metaLoaded: { tags: false, facets: false, actors: false },
      tagMgr: { tab: 'tags', sel: [], editValue: '', mergeTarget: '', addTag: '', adding: false, groupBulk: '', qRename: null, qMerge: [], qDelete: [], qGroup: [], busy: false },
      seriesMgr: { sel: [], qRename: null, qDelete: [], editValue: '', busy: false },
      deletedMgr: { sel: [] },
      workRel: { comps: [], rules: [], groups: [] },
      workDel: { restore: [], purge: [] },
      compMgr: { sel: [], qRename: null, qDelete: [], editValue: '', busy: false },
      compCreate: { members: [], name: '' },
      mgrQ: '',
      workKind: 'tag',
      tagsView: 'facets',
      groupOrder: [],
      view: localStorage.getItem('mv-view') || 'grid',
      detail: null,
      modal: {
        open: false, mode: 'add', editId: null,
        form: { title: '', year: '', director: '', cast: '', company: '', series: '', originalTitle: '', label: '', source: '', code: '', releaseDate: '', duration: '', rating: 0, tags: [], review: '', comment: '', posterLink: '' },
        locks: [],
        poster: '', posterFile: null, posterPreview: ''
      },
      tagInput: '', saving: false,
      scrape: { code: '', ct: '', busy: false, done: false, found: false, message: '', title: '', sourceUrl: '', sampleCount: 0, wantSamples: true, sampleUrls: [], trace: null },
      settingsTab: 'scrape',
      cu: { busy: false, fixing: false, report: null, err: '', fixedMsg: '' },
      scrapeCfg: { amaneBaseUrl: 'http://127.0.0.1:18000', amaneToken: '', amaneExe: '', concurrency: 4, backend: 'sidecar', scrapeContentType: '', busy: false, ok: null, msg: '' },
      ctList: Object.entries(NET_CT).map(([k, v]) => ({ k, v })),
      sidecar: { installed: false, venvReady: false, running: false, ownedByApp: false, pid: null, version: '', amane: '', runningVersion: '', runningAmane: '', drift: false, port: 0, baseUrl: '', dir: '', logTail: '', autoStart: true, busy: false },
      cropCfg: { rules: [], busy: false, ok: null, msg: '' },
      cropEd: { open: false, scope: 'movie', movieId: 0, code: '', prefix: '', samples: [], sampleIdx: 0, x0: 0.54, x1: 1, imgW: 0, imgH: 0, busy: false, ok: null, msg: '' },
      net: { loading: false, err: '', catalog: null, health: null, loaded: false, recheckSite: '' },
      routesCfg: { loading: false, err: '', ok: '', data: null, loaded: false, type: '', draft: {}, saving: false, drag: null },
      siteCfg: { loading: false, loaded: false, err: '', ok: '', configs: {}, sites: [], site: 'javdb', cookie: '', testCode: '', saving: false, testing: false, testResult: null, updated_at: null },
      thumbVer: loadThumbVer(),
      scrapeJobs: [], jobCounts: { running: 0, queued: 0, hold: 0, done: 0, fail: 0 }, jobTotal: 0,
      jobsPaused: false, jobsBusy: false,
      jobAdd: '', jobsTimer: null, jobsIdle: 0,
      detailScrape: { active: false, code: '' }, detailWatch: null, pollErrAt: {}, jobsPrimed: false,
      cmp: { open: false, busy: false, ready: false, err: '', code: '', movieId: 0, raw: {}, route: [], fieldSources: {}, selections: {}, loadAll: false },
      metaDirty: false, metaFlushTimer: null,
      lightbox: { open: false, index: 0 },
      dragIndex: null, dropIndex: null, hlBusy: false,
      imp: { open: false, busy: false, root: '', items: [], scanned: false, msg: '', job: null }, impTimer: null,
      toast: null, toastTimer: null, searchTimer: null, pendingLoad: false,
      // 批次报告：按需拉取（含时间窗与按站命中率），不跟 jobs 一起轮询
      report: null, reportDays: 0, reportBusy: false
    };
  },
  computed: {
    cropWinStyle() { const ed = this.cropEd; return { left: (ed.x0 * 100) + '%', width: ((ed.x1 - ed.x0) * 100) + '%' }; },
    cropMaskLStyle() { return { left: '0', width: (this.cropEd.x0 * 100) + '%' }; },
    cropMaskRStyle() { return { left: (this.cropEd.x1 * 100) + '%', right: '0' }; },
    cropSample() { return this.cropEd.samples[this.cropEd.sampleIdx] || null; },
    cropRatioText() { return (this.cropEd.x1 - this.cropEd.x0).toFixed(2); },
    cropOutText() {
      const ed = this.cropEd;
      if (!ed.imgW) return '—';
      const fw = Math.max(1, Math.round(ed.imgW * (ed.x1 - ed.x0)));
      const h = Math.max(1, Math.round(ed.imgH * 368 / fw));
      return h < 536 ? '368x536（内容 ' + h + ' 高，上下留白）' : '368x' + h;
    },
    cropScopeTarget() {
      const ed = this.cropEd;
      return ed.scope === 'movie'
        ? (ed.code || ('影片 #' + ed.movieId))
        : ('前缀 ' + ed.prefix + ' 全部影片');
    },
    hasFilter() {
      return this.filters.q || this.filters.tags.length || this.filters.series || this.filters.cast || this.filters.label || this.filters.company || this.advCount > 0;
    },
    // 区间/维护型筛选同样必须出胶囊：漏了会「列表被筛到 3 部却看不出被筛了、也无法一键清除」
    advChips() {
      const f = this.filters, out = [];
      if (f.minRate > 0) out.push({ k: 'minRate', label: `评分 ≥ ${f.minRate}` });
      if (f.maxRate > 0) out.push({ k: 'maxRate', label: `评分 ≤ ${f.maxRate}` });
      if (f.yearFrom) out.push({ k: 'yearFrom', label: `年份 ≥ ${f.yearFrom}` });
      if (f.yearTo) out.push({ k: 'yearTo', label: `年份 ≤ ${f.yearTo}` });
      if (f.minDur) out.push({ k: 'minDur', label: `时长 ≥ ${f.minDur} 分` });
      if (f.maxDur) out.push({ k: 'maxDur', label: `时长 ≤ ${f.maxDur} 分` });
      if (f.noPoster) out.push({ k: 'noPoster', label: '无封面' });
      if (f.noMeta) out.push({ k: 'noMeta', label: '缺元数据' });
      return out;
    },
    advCount() { return this.advChips.length; },
    // 三样可修项全为 0 时「修复」没有意义，直接禁掉，免得用户点了以为没反应
    cuClean() { const r = this.cu.report; return !r || (r.orphanFiles === 0 && r.dupGroups === 0 && r.missingAvatars === 0); },
    facetTitle() {
      if (this.section === 'companies') return this.companyTab === 'company' ? '制作商' : '发行商';
      return { actors: '演员', tags: '分类' }[this.section] || '';
    },
    groupNameList() {
      return this.orderedGroupNames.filter(g => g !== '未分组');
    },
    orderedGroupNames() {
      const gm = this.meta.tagGroups || {};
      const present = ['未分组', ...new Set(Object.values(gm))];
      const saved = (this.groupOrder || []).filter(g => present.includes(g));
      const rest = present.filter(g => !saved.includes(g));
      return [...saved, ...rest];
    },
    mgrTags() {
      const q = this.mgrQ.toLowerCase();
      if (!q) return this.meta.tags;
      return this.meta.tags.filter(t => t.name.toLowerCase().includes(q));
    },
    deleteImpact() {
      const m = {};
      this.meta.tags.forEach(t => { m[t.name] = t.count; });
      return this.tagMgr.qDelete.reduce((s, n) => s + (m[n] || 0), 0);
    },
    mgrSeries() {
      const q = this.mgrQ.toLowerCase();
      const list = this.meta.seriesFacets || [];
      if (!q) return list;
      return list.filter(s => s.name.toLowerCase().includes(q));
    },
    mgrComps() {
      const q = this.mgrQ.toLowerCase();
      const list = this.meta.composites || [];
      if (!q) return list;
      return list.filter(c => c.name.toLowerCase().includes(q));
    },
    mgrDeleted() {
      const q = this.mgrQ.toLowerCase();
      const list = this.meta.deletedTags || [];
      if (!q) return list;
      return list.filter(t => t.name.toLowerCase().includes(q));
    },
    deletedRefs() {
      return (this.meta.deletedTags || []).reduce((s, t) => s + (t.count || 0), 0);
    },
    tmSubtitle() {
      return { tags: '标签管理', comps: '复合标签管理', rules: '规则管理', groups: '分组管理', deleted: '已删除标签管理' }[this.tagMgr.tab];
    },
    tmWorkTitle() {
      return this.tagMgr.tab === 'tags' ? ({ tag: '标签', series: '系列', comp: '复合' }[this.workKind])
        : { comps: '复合', rules: '规则', groups: '分组', deleted: '已删除' }[this.tagMgr.tab];
    },
    tmStatsText() {
      const t = this.tagMgr.tab;
      if (t === 'deleted') return (this.meta.deletedTags || []).length + ' 个已删除标签 · 关联 ' + this.deletedRefs + ' · 已选 ' + this.deletedMgr.sel.length;
      if (t === 'comps') return (this.meta.composites || []).length + ' 个复合 · 已选 ' + this.compMgr.sel.length;
      if (t === 'rules') return (this.meta.tagRules || []).length + ' 条标签规则 · ' + (this.meta.seriesRules || []).length + ' 条系列规则';
      if (t === 'groups') return this.orderedGroupNames.length + ' 个分组';
      return this.meta.tags.length + ' 个标签 · 已选 ' + this.tagMgr.sel.length;
    },
    releaseGroupCount() {
      return this.releaseGroupTags().length;
    },
    seriesDeleteImpact() {
      const m = {};
      (this.meta.seriesFacets || []).forEach(s => { m[s.name] = s.count; });
      return this.seriesMgr.qDelete.reduce((s, n) => s + (m[n] || 0), 0);
    },
    jobsActive() { return this.scrapeJobs.filter(j => j.status === 'running' || j.status === 'queued' || j.status === 'hold'); },
    jobsDone() { return this.scrapeJobs.filter(j => j.status === 'done'); },
    jobsFail() { return this.scrapeJobs.filter(j => j.status === 'fail' || j.status === 'cancelled'); },
    cmpGroups() {
      const defs = [
        ['title', '标题', 'text'], ['actors', '演员', 'join'], ['studio', '制作商', 'text'],
        ['publisher', '发行商', 'text'], ['release', '发行日期', 'text'], ['runtime', '时长', 'text'],
        ['series', '系列', 'text'], ['tags', '标签', 'tags'], ['plot', '剧情', 'text'],
        ['directors', '导演', 'join'], ['scores', '评分', 'score'],
        ['cover', '封面', 'media'], ['extrafanart', '剧照', 'media'],
      ];
      // Compare 栏不展示这些字段（用户指定），Result 栏保留全量
      const noCmp = new Set(['title', 'release', 'runtime', 'scores', 'directors', 'studio', 'publisher']);
      const raw = this.cmp.raw || {};
      const order = (this.cmp.route || []).length ? this.cmp.route : Object.keys(raw);
      const groups = [];
      for (const [key, label, kind] of defs) {
        const byVal = new Map();
        for (const site of order) {
          const d = raw[site];
          if (!d) continue;
          let display = '', value = null, urls = null;
          if (kind === 'media') {
            urls = key === 'cover' ? [...(d.thumb_urls || []), ...(d.poster_urls || [])] : (d.extrafanart || []);
            if (!urls.length) continue;
            display = urls.length + ' 图';
            value = urls.join('|');
          } else if (kind === 'join') {
            const names = (d[key] || []).map(a => (a && a.name) ? a.name : String(a || '')).filter(Boolean);
            if (!names.length) continue;
            display = names.join(', ');
            value = display;
          } else if (kind === 'tags') {
            const t = d[key] || [];
            if (!t.length) continue;
            display = t.join(', ');
            value = display;
          } else if (kind === 'score') {
            const s = (d[key] || [])[0];
            if (!s || typeof s.score !== 'number') continue;
            display = s.score.toFixed(2);
            value = s.score;
          } else {
            const v = d[key];
            // 时长(runtime)等字段是数字，一并纳入文本对比
            if (v === null || v === undefined || v === '') continue;
            display = String(v);
            value = display;
          }
          const vk = String(value);
          if (!byVal.has(vk)) byVal.set(vk, { key: vk, sites: [], display, value, urls });
          byVal.get(vk).sites.push(site);
        }
        // 标签各站不一致时补一行并集候选（按路由顺序去重），供一键合并全部站的标签
        if (kind === 'tags' && byVal.size > 1) {
          const union = [];
          for (const site of order)
            for (const x of ((raw[site] && raw[site][key]) || []))
              if (x && !union.includes(x)) union.push(x);
          const vk = union.join(', ');
          if (vk && !byVal.has(vk)) byVal.set(vk, { key: vk, sites: ['各站并集'], display: vk, value: vk, urls: null, union: true });
        }
        if (byVal.size) groups.push({ key, label, kind, media: kind === 'media', hideCmp: noCmp.has(key), rows: [...byVal.values()] });
      }
      return groups;
    },
    cmpChanged() {
      const out = [];
      for (const g of this.cmpGroups) {
        const sel = this.cmp.selections[g.key];
        if (!sel) continue;
        const row = g.rows.find(r => r.key === sel);
        const base = this.cmpBase(g);
        if (row && base && row.sites.includes(base)) continue;
        out.push(g.key);
      }
      return out;
    },
    jobsFinished() { return this.jobCounts.done + this.jobCounts.fail; },
    groupedTags() {
      const gm = this.meta.tagGroups || {};
      const map = {};
      const comps = (this.meta.composites || []).map(c => ({ name: c.name, count: c.count, comp: true, level: c.level }));
      for (const t of [...this.meta.tags, ...comps]) {
        const g = gm[t.name] || '未分组';
        if (!map[g]) map[g] = [];
        map[g].push(t);
      }
      for (const g in map) map[g].sort((a, b) => b.count - a.count);
      return this.orderedGroupNames.filter(g => map[g]).map(name => ({ name, tags: map[name] }));
    },
    pickerTags() {
      const q = this.tagPicker.q.toLowerCase();
      if (!q) return this.meta.tags;
      return this.meta.tags.filter(t => t.name.toLowerCase().includes(q));
    },
    suggestedTags() {
      const kw = this.tagInput.trim().toUpperCase();
      const names = this.meta.tags.map(t => t.name).filter(t => !this.modal.form.tags.includes(t));
      return (kw ? names.filter(t => t.toUpperCase().includes(kw)) : names).slice(0, 8);
    },
    currentAttachment() {
      return (this.detail && this.detail.attachments[this.lightbox.index]) || null;
    },
    totalPages() {
      return Math.max(1, Math.ceil(this.total / this.pageSize));
    },
    batchSelSet() {
      return new Set(this.batch.sel);
    },
    actorCounts() {
      const c = { active: 0, retired: 0, trans: 0 };
      for (const f of this.meta.actors) c[f.cat === 'retired' || f.cat === 'trans' ? f.cat : 'active']++;
      return c;
    },
    actorFiltered() {
      const q = this.filters.q.toLowerCase();
      return this.meta.actors.filter(f => (this.actorTab === 'active' ? (f.cat !== 'retired' && f.cat !== 'trans') : f.cat === this.actorTab) && (!q || f.name.toLowerCase().includes(q)));
    },
    actorTotalPages() {
      return Math.max(1, Math.ceil(this.actorFiltered.length / this.actorPageSize));
    },
    actorPaged() {
      const s = (this.actorPage - 1) * this.actorPageSize;
      return this.actorFiltered.slice(s, s + this.actorPageSize);
    },
    companyFiltered() {
      const q = this.filters.q.toLowerCase();
      // 发行商 = label（amane publisher），制作商 = company（amane studio）。
      // company 一直有数据但此前没有任何浏览入口，只能靠搜索框 LIKE 命中
      const list = (this.companyTab === 'company' ? this.meta.companyFacets : this.meta.labelFacets) || [];
      if (!q) return list;
      return list.filter(f => f.name.toLowerCase().includes(q));
    },
    wm() { return this.workKind === 'series' ? this.seriesMgr : this.workKind === 'comp' ? this.compMgr : this.tagMgr; },
    netRows() {
      const cat = (this.net.catalog && this.net.catalog.sources) || [];
      const items = {};
      for (const it of ((this.net.health && this.net.health.items) || [])) items[it.site] = it;
      const rows = cat.map(s => {
        const it = items[s.site] || null;
        const types = (s.content_types || []).map(c => NET_CT[c] || c);
        if (s.actor_profile || s.actor_image) types.push('演员');
        return {
          site: s.site,
          kind: s.kind,
          status: it ? it.status : 'none',
          hasItem: !!it,
          reason: it ? it.reason : null,
          skipReason: it ? it.skip_reason : null,
          httpStatus: it ? it.http_status : null,
          detail: it ? it.detail : null,
          elapsedMs: it ? it.elapsed_ms : null,
          typesText: types.join(' '),
          cred: !!s.needs_credential,
          browser: s.use_browser === 'always'
        };
      });
      const order = { failed: 0, skipped: 1, ok: 2, none: 3 };
      rows.sort((a, b) => (order[a.status] - order[b.status]) || a.site.localeCompare(b.site));
      return rows;
    },
    netTotals() {
      const t = { total: 0, ok: 0, failed: 0, skipped: 0, unprobed: 0 };
      for (const r of this.netRows) {
        t.total++;
        if (r.status === 'ok') t.ok++;
        else if (r.status === 'failed') t.failed++;
        else if (r.status === 'skipped') t.skipped++;
        else t.unprobed++;
      }
      return t;
    },
    routeTypes() {
      const d = this.routesCfg.data;
      if (!d) return [];
      const draft = this.routesCfg.draft || {};
      const sel = {};
      for (const [t, list] of Object.entries(draft)) sel[t] = new Set(list);
      return (d.types || []).map(t => ({
        slug: t,
        name: NET_CT[t] || t,
        selected: draft[t] || [],
        pool: (d.sources || []).filter(s => !sel[t].has(s.site)).map(s => ({
          site: s.site,
          sup: (s.content_types || []).includes(t),
          types: (s.content_types || []).map(c => NET_CT[c] || c).join(' ')
        })).sort((a, b) => (Number(b.sup) - Number(a.sup)) || a.site.localeCompare(b.site))
      }));
    },
    routesDirty() {
      const d = this.routesCfg.data;
      if (!d || !d.routes) return false;
      return JSON.stringify(d.routes) !== JSON.stringify(this.routesCfg.draft);
    },
    curRouteType() {
      return this.routeTypes.find(t => t.slug === this.routesCfg.type) || { selected: [], pool: [] };
    },
    scCur() {
      const s = (this.siteCfg.site || '').trim().toLowerCase();
      return (s && this.siteCfg.configs[s]) || null;
    }
  },
  watch: {
    // 关闭详情抽屉时一并停掉重刮削轮询：原先只关灯箱，2 秒轮询会一直跑到任务终态，
    // 与 jobsTimer 叠加成对同一接口的双份轮询
    detail(v) { if (!v) { this.lightbox.open = false; this.stopDetailScrape(); } }
  },
  mounted() {
    this.loadMeta(this.metaParts(this.section));
    this.loadMovies(true);
    this.loadJobs();
    this.jobsTimer = setInterval(() => {
      if (this.jobsIdle >= 5 && this.jobsIdle % 5 !== 0) { this.jobsIdle++; return; }
      this.loadJobs();
    }, 2000);
    this.resumeImportJob();
    window.addEventListener('keydown', this.onKey);
  },
  beforeUnmount() {
    window.removeEventListener('keydown', this.onKey);
    clearInterval(this.jobsTimer);
    clearTimeout(this.metaFlushTimer);
    clearInterval(this.impTimer);
    clearTimeout(this.toastTimer);
    clearTimeout(this.searchTimer);
  },
  methods: {
    onKey(e) {
      if (this.lightbox.open) {
        if (e.key === 'Escape') this.lightbox.open = false;
        else if (e.key === 'ArrowLeft') this.lbStep(-1);
        else if (e.key === 'ArrowRight') this.lbStep(1);
        return;
      }
      if (e.key === 'Escape') {
        if (this.modal.open) this.closeModal();
        else if (this.detail) this.detail = null;
      }
    },
    setView(v) {
      this.view = v;
      // 批量选择只作用于卡片网格，切到列表视图时一并退出，避免按钮亮着却无落区
      if (v !== 'grid') { this.batch.on = false; this.batch.sel = []; }
      localStorage.setItem('mv-view', v);
    },
    phColor(m) {
      let h = 0;
      const s = m.title + m.id;
      for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) % 360;
      return `linear-gradient(150deg, hsl(${h},42%,34%), hsl(${(h + 40) % 360},48%,20%))`;
    },
    labelPhClass(name) {
      const n = (name || '').length;
      if (n <= 12) return 'lp-s';
      return /\s/.test(name) ? 'lp-h' : 'lp-m';
    },
    labelWords(name) {
      return (name || '').split(/\s+/);
    },
    labelPhColor(name) {
      const s = name || '';
      let h = 0;
      for (let i = s.length - 1; i >= 0; i--) h = (h * 37 + s.charCodeAt(i)) % 360;
      return { background: `linear-gradient(150deg, hsl(${h},42%,34%), hsl(${(h + 40) % 360},48%,20%))` };
    },
    // 分区拉取 meta：不传 parts = 三区全拉（等价旧整包 /api/meta，30+ 个既有调用点行为不变）；
    // 传了就只拉当前 section 要用的区——actors 是最大的一块（每人一次头像查询），composites 是最贵的一块
    // （每个复合标签一次 COUNT），片库页不需要前者、演员墙不需要后者
    async loadMeta(parts) {
      this.metaDirty = false;
      clearTimeout(this.metaFlushTimer);
      this.metaFlushTimer = null;
      const want = parts && parts.length ? parts : ['tags', 'facets', 'actors'];
      try {
        const rs = await Promise.all(want.map(k => api('/api/meta/' + k)));
        const merged = {};
        rs.forEach(r => Object.assign(merged, r));
        this.meta = { ...this.meta, ...merged };
        want.forEach(k => { this.metaLoaded[k] = true; });
        this.groupOrder = (this.meta.tagGroupOrder || []).slice();
      } catch (e) { this.showToast(e.message); }
    },
    metaParts(s) {
      if (s === 'actors') return ['actors'];
      if (s === 'companies') return ['facets'];
      if (s === 'scrape' || s === 'settings') return [];
      return ['tags', 'facets'];
    },
    clearAdv(k) {
      const f = this.filters;
      const keys = k === 'all' ? ['minRate', 'maxRate', 'yearFrom', 'yearTo', 'minDur', 'maxDur', 'noPoster', 'noMeta'] : [k];
      keys.forEach(key => { f[key] = (key === 'noPoster' || key === 'noMeta') ? false : (key === 'minRate' || key === 'maxRate' ? 0 : ''); });
      this.reload();
    },
    async runCheckup(fix) {
      if (this.cu.busy || this.cu.fixing) return;
      if (fix) this.cu.fixing = true; else this.cu.busy = true;
      this.cu.err = ''; this.cu.fixedMsg = '';
      try {
        // 修复要遍历整个 posters/ 并可能合并重号，万级库下不快，超时放宽到 5 分钟
        const r = await api('/api/maintenance/checkup' + (fix ? '?fix=true' : ''), { method: 'POST' }, fix ? 300000 : 180000);
        this.cu.report = r;
        if (fix && r.applied) {
          this.cu.fixedMsg = `已修复：删除孤儿文件 ${r.applied.orphanFilesDeleted} 个 · 重号合并${r.applied.duplicatesMerged ? '完成' : '无需处理'} · 清空坏头像 ${r.applied.avatarsCleared} 个`;
          await Promise.all([this.reload(), this.loadMeta()]);
        }
      } catch (e) { this.cu.err = e.message; }
      finally { this.cu.busy = false; this.cu.fixing = false; }
    },
    buildQuery() {
      const p = new URLSearchParams();
      if (this.filters.q) p.set('q', this.filters.q);
      this.filters.tags.forEach(t => p.append('tag', t));
      if (this.filters.series) p.set('series', this.filters.series);
      if (this.filters.cast) p.set('cast', this.filters.cast);
      if (this.filters.label) p.set('label', this.filters.label);
      if (this.filters.company) p.set('company', this.filters.company);
      if (this.filters.minRate > 0) p.set('minRate', this.filters.minRate);
      if (this.filters.maxRate > 0) p.set('maxRate', this.filters.maxRate);
      if (this.filters.yearFrom) p.set('yearFrom', this.filters.yearFrom);
      if (this.filters.yearTo) p.set('yearTo', this.filters.yearTo);
      if (this.filters.minDur) p.set('minDur', this.filters.minDur);
      if (this.filters.maxDur) p.set('maxDur', this.filters.maxDur);
      if (this.filters.noPoster) p.set('noPoster', 'true');
      if (this.filters.noMeta) p.set('noMeta', 'true');
      p.set('sort', this.filters.sort);
      p.set('page', this.page);
      p.set('pageSize', this.pageSize);
      return p.toString();
    },
    async loadMovies(reset) {
      if (this.loading) { if (reset) this.pendingLoad = true; return; }
      this.loading = true;
      if (reset) this.page = 1;
      try {
        const data = await api('/api/movies?' + this.buildQuery());
        this.total = data.total;
        this.movies = data.items;
        if (this.page > this.totalPages) {
          this.page = this.totalPages;
          const d2 = await api('/api/movies?' + this.buildQuery());
          this.movies = d2.items;
        }
      } catch (e) {
        this.showToast(e.message);
      } finally {
        this.loading = false;
        if (this.pendingLoad) { this.pendingLoad = false; this.loadMovies(true); }
      }
    },
    goToPage(n) {
      const p = Math.min(Math.max(1, n), this.totalPages);
      if (p === this.page || this.loading) return;
      this.page = p;
      this.loadMovies(false).then(() => {
        const sc = document.querySelector('main.body');
        if (sc) sc.scrollTo({ top: 0 });
        window.scrollTo({ top: 0 });
      });
    },
    setActorTab(t) {
      if (this.actorTab === t) return;
      this.actorTab = t;
      this.actorPage = 1;
    },
    goActorPage(n) {
      const p = Math.min(Math.max(1, n), this.actorTotalPages);
      if (p === this.actorPage) return;
      this.actorPage = p;
      nextTick(() => {
        const sc = document.querySelector('main.body');
        if (sc) sc.scrollTo({ top: 0 });
        window.scrollTo({ top: 0 });
      });
    },
    async cycleActorCat(f) {
      const next = f.cat === 'retired' ? 'trans' : f.cat === 'trans' ? 'active' : 'retired';
      try {
        await api('/api/actors/category', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: f.name, cat: next === 'active' ? '' : next }) });
        f.cat = next === 'active' ? '' : next;
      } catch (e) {
        this.showToast(e.message);
      }
    },
    async refreshAvatars() {
      this.avatarLoading = true;
      try {
        const r = await api('/api/actors/refresh-avatars', { method: 'POST' });
        if (r.ok) { this.showToast('头像索引已更新：' + r.count + ' 条'); await this.loadMeta(); }
        else this.showToast('刷新失败：' + (r.error || '未知错误'));
      } catch (e) { this.showToast(e.message); }
      this.avatarLoading = false;
    },
    async openActor(name) {
      this.resetAdClamps();
      try {
        const d = await api('/api/actors/' + encodeURIComponent(name));
        this.actorDetail = d;
        this.actorInfoEdit = null;
        this.actorScrape = { busy: false, msg: '', candidates: [], showCandidates: false };
        await this.measureClamps();
      } catch (e) { this.showToast(e.message); }
    },
    resetAdClamps() { this.aliasOpen = false; this.aliasHidden = 0; this.reviewOpen = false; this.reviewLong = false; },
    toggleAlias() { this.aliasOpen = !this.aliasOpen; this.measureClamps(); },
    // 收容判据靠实测：折叠态下量出被裁掉的胶囊数与点评是否超行，展开后不再重算，否则「收起」按钮会自己消失
    async measureClamps() {
      await this.$nextTick();
      const a = this.$refs.aliasWrap;
      if (a && !this.aliasOpen) {
        const box = a.getBoundingClientRect();
        this.aliasHidden = [...a.children].filter(x => x.getBoundingClientRect().bottom > box.bottom + 1).length;
      }
      const p = this.$refs.reviewP;
      if (p && !this.reviewOpen) this.reviewLong = p.scrollHeight > p.clientHeight + 2;
    },
    closeActorDetail() {
      this.actorDetail = null; this.actorInfoEdit = null; this.actorScrape = { busy: false, msg: '', candidates: [], showCandidates: false };
      const back = this.actorReturn;
      this.actorReturn = null;
      if (back == null) return;
      this.section = 'library';
      const m = this.movies.find(x => x.id === back);
      if (m) this.detail = m;
    },
    isLocked(field) { return (this.actorDetail && this.actorDetail.lockedFields || []).includes(field); },
    fmtHeight(s) {
      const t = (s || '').trim();
      return /^\d+(\.\d+)?$/.test(t) ? t + 'cm' : t;
    },
    actorAge(s) {
      const m = /(\d{4})\D+(\d{1,2})\D+(\d{1,2})/.exec(s || '');
      if (!m) return 0;
      const now = new Date();
      let age = now.getFullYear() - Number(m[1]);
      if ((now.getMonth() + 1) * 100 + now.getDate() < Number(m[2]) * 100 + Number(m[3])) age--;
      return age > 0 && age < 120 ? age : 0;
    },
    startEditInfo() {
      const i = this.actorDetail.info || {};
      this.actorInfoEdit = {
        birthday: i.birthday || '', height: i.height || '', bust: i.bust || '', waist: i.waist || '',
        hip: i.hip || '', cup: i.cup || '', review: i.review || '',
        aliasesText: (i.aliases || []).join(', ')
      };
    },
    async saveInfo() {
      try {
        const e = this.actorInfoEdit;
        const body = {
          birthday: e.birthday, height: e.height, bust: e.bust, waist: e.waist, hip: e.hip,
          cup: e.cup, review: e.review,
          aliases: (e.aliasesText || '').split(/[,，、;；]/).map(x => x.trim()).filter(Boolean)
        };
        const r = await api('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/info', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
        this.actorDetail.info = { ...this.actorDetail.info, ...body, aliases: body.aliases };
        if (r && r.lockedFields) this.actorDetail.lockedFields = r.lockedFields;
        this.actorInfoEdit = null;
        this.resetAdClamps();
        await this.measureClamps();
        this.showToast('已保存（改动字段已自动加锁）');
      } catch (e) { this.showToast(e.message); }
    },
    async toggleLock(field) {
      if (!this.actorDetail) return;
      const cur = new Set(this.actorDetail.lockedFields || []);
      if (cur.has(field)) cur.delete(field); else cur.add(field);
      try {
        const r = await api('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/locks', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ fields: [...cur] }) });
        this.actorDetail.lockedFields = r.lockedFields;
      } catch (e) { this.showToast(e.message); }
    },
    async actorScrapeRun(amaneId) {
      if (this.actorScrape.busy) return;
      this.actorScrape.busy = true;
      this.actorScrape.msg = '';
      this.actorScrape.showCandidates = false;
      try {
        const r = await api('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/scrape', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ amaneId: amaneId || null }) });
        if (r.needChoice && r.candidates) {
          this.actorScrape.candidates = r.candidates;
          this.actorScrape.showCandidates = true;
          this.actorScrape.msg = r.message || '';
        } else if (r.ok) {
          this.actorScrape.msg = r.message || '刮削完成';
          await this.openActor(this.actorDetail.name);
          await this.loadMeta();
        } else {
          this.actorScrape.msg = r.message || '刮削失败';
        }
      } catch (e) { this.actorScrape.msg = e.message; }
      this.actorScrape.busy = false;
    },
    cancelActorCandidates() { this.actorScrape.showCandidates = false; this.actorScrape.candidates = []; },
    async uploadActorAvatar(ev) {
      const f = ev.target.files && ev.target.files[0];
      ev.target.value = '';
      if (!f) return;
      this.actorAvatarUploading = true;
      try {
        const fd = new FormData();
        fd.append('file', f);
        const r = await api('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/avatar', { method: 'POST', body: fd });
        if (r && r.lockedFields) this.actorDetail.lockedFields = r.lockedFields;
        await this.openActor(this.actorDetail.name);
        await this.loadMeta();
        this.showToast('头像已上传');
      } catch (e) { this.showToast(e.message); }
      this.actorAvatarUploading = false;
    },
    reload() { this.flushMeta(false); this.loadMovies(true); },
    onSearch() {
      if (this.section === 'actors' || this.section === 'companies') { this.actorPage = 1; return; }
      if (this.section !== 'library') this.section = 'library';
      clearTimeout(this.searchTimer);
      this.searchTimer = setTimeout(() => this.reload(), 300);
    },
    clearSearch() {
      clearTimeout(this.searchTimer);
      this.filters.q = '';
      this.actorPage = 1;
      if (this.section === 'library') this.reload();
    },
    setSection(s) { this.flushMeta(false); this.section = s; this.actorReturn = null; const miss = this.metaParts(s).filter(k => !this.metaLoaded[k]); if (miss.length) this.loadMeta(miss); if (s === 'tags') this.facetTab = 'tags'; if (s === 'actors') { this.actorPage = 1; this.actorDetail = null; this.actorInfoEdit = null; } if (s === 'library') this.reload(); if (s === 'settings') this.loadSettings(); },
    gotoSettings(tab) { this.settingsTab = tab || 'scrape'; this.closeModal(); this.setSection('settings'); this.enterSettingsTab(); },
    setSettingsTab(tab) { this.settingsTab = tab; this.scrapeCfg.msg = ''; this.cropCfg.msg = ''; this.net.err = ''; this.routesCfg.err = ''; this.routesCfg.ok = ''; this.siteCfg.err = ''; this.siteCfg.ok = ''; this.enterSettingsTab(); },
    enterSettingsTab() {
      if (this.settingsTab === 'net' && !this.net.loaded && !this.net.loading) this.loadNet(false);
      if (this.settingsTab === 'routes' && !this.routesCfg.loaded && !this.routesCfg.loading) this.loadRoutes();
      if (this.settingsTab === 'scrape' && !this.siteCfg.loaded && !this.siteCfg.loading) this.loadSiteConfig();
      // 体检是只读的，进分页就自动扫一次，省掉「点进来还要再点一下」
      if (this.settingsTab === 'checkup' && !this.cu.report && !this.cu.busy && !this.cu.fixing) this.runCheckup(false);
    },
    filterByActor(name) {
      this.actorDetail = null; this.actorInfoEdit = null; this.actorReturn = null;
      this.filters.cast = name;
      this.section = 'library';
      this.reload();
    },
    pickLabelFacet(name) {
      this.filters.label = this.companyTab === 'company' ? '' : name;
      this.filters.company = this.companyTab === 'company' ? name : '';
      this.section = 'library';
      this.reload();
    },
    setCompanyTab(t) {
      if (this.companyTab === t) return;
      this.companyTab = t;
      this.facetFocus = null;
      this.filters.q = '';
    },
    // 可锁字段：与后端 MovieLockableFields 一致。rating/review/comment 不在其中，
    // 刮削本来就不覆盖它们
    lockableFields() {
      return [
        { k: 'title', t: '片名' }, { k: 'originalTitle', t: '原题' }, { k: 'code', t: '番号' },
        { k: 'cast', t: '演员' }, { k: 'director', t: '导演' }, { k: 'company', t: '制作商' },
        { k: 'label', t: '发行商' }, { k: 'series', t: '系列' }, { k: 'releaseDate', t: '发行日' },
        { k: 'year', t: '年份' }, { k: 'duration', t: '时长' }, { k: 'source', t: '来源' },
        { k: 'tags', t: '标签' }
      ];
    },
    async toggleMovieLock(k) {
      const id = this.modal.editId;
      if (!id) return;
      const cur = this.modal.locks || [];
      const next = cur.includes(k) ? cur.filter(x => x !== k) : [...cur, k];
      this.modal.locks = next;
      try {
        const r = await api(`/api/movies/${id}/locks`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ fields: next }) });
        this.modal.locks = r.lockedFields || next;
        // 内存列表是加锁前抓的，不回写的话重开编辑弹窗显示的是旧锁态，
        // 用户以为没存上再点一次就等于把刚加的锁解掉
        const row = this.movies.find(m => m.id === id);
        if (row) row.lockedFields = [...this.modal.locks];
      } catch (e) {
        this.modal.locks = cur;
        this.showToast(e.message);
      }
    },
    // 误删恢复：删除接口回传快照目录名与 id 列表，这里原样回传即可精确还原（含封面目录）
    async restoreMovies(dir, ids) {
      if (!dir || !ids?.length) return;
      try {
        const r = await api('/api/movies/restore', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ dir, ids }) });
        await Promise.all([this.loadMovies(true), this.loadMeta()]);
        this.batch.sel = [];
        this.showToast('已恢复 ' + r.restored + ' 部' + (r.skipped ? '（跳过 ' + r.skipped + '）' : ''));
      } catch (e) { this.showToast(e.message); }
    },
    async loadReport() {
      this.reportBusy = true;
      try {
        this.report = await api('/api/scrape/report' + (this.reportDays > 0 ? '?days=' + this.reportDays : ''));
      } catch (e) { this.showToast(e.message); }
      finally { this.reportBusy = false; }
    },
    setReportDays(d) { this.reportDays = d; this.loadReport(); },
    goFacet(section, name) {
      this.detail = null;
      this.facetFocus = name;
      this.setSection(section);
    },
    castList(s) {
      return (s || '').split(/[,，、/;| ]+/).map(x => x.trim()).filter(Boolean);
    },
    goCast(name) {
      const fromLib = this.section === 'library';
      const movie = this.detail;
      this.openActor(name).then(() => {
        if (!this.actorDetail) return;
        this.actorReturn = fromLib && movie ? movie.id : null;
        this.detail = null;
        if (fromLib) { this.flushMeta(false); this.section = 'actors'; }
      });
    },
    goLabel(name) {
      this.detail = null;
      this.filters.label = name;
      this.section = 'library';
      this.reload();
    },
    toggleTag(t) {
      const i = this.filters.tags.indexOf(t);
      if (i >= 0) this.filters.tags.splice(i, 1); else this.filters.tags.push(t);
      this.reload();
    },
    pickTagView(t) {
      this.toggleTag(t);
      this.section = 'library';
    },
    pickSeriesView(s) {
      this.filters.series = this.filters.series === s ? '' : s;
      this.section = 'library';
      this.reload();
    },
    async delTagRule(source) {
      if (!confirm(`解除规则「${source}」？今后导入遇到它将不再自动替换。`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/rule/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source }) });
        await this.loadMeta();
        this.showToast('已解除规则');
      } catch (e) {
        this.showToast(e.message);
      }
      this.tagMgr.busy = false;
    },
    async delSeriesRule(source) {
      if (!confirm(`解除系列规则「${source}」？今后导入遇到它将不再自动映射为新名。`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/series/rule/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source }) });
        await this.loadMeta();
        this.showToast('已解除系列规则');
      } catch (e) {
        this.showToast(e.message);
      }
      this.tagMgr.busy = false;
    },
    openTagMgr() {
      this.flushMeta(false);
      this.tagsView = 'manage';
      this.tagMgr.tab = 'tags';
      this.tagMgr.sel = [];
      this.deletedMgr.sel = [];
      this.workRel = { comps: [], rules: [], groups: [] };
      this.workDel = { restore: [], purge: [] };
      this.mgrQ = '';
      this.tagMgr.qRename = null;
      this.tagMgr.qMerge = [];
      this.tagMgr.qDelete = [];
      this.tagMgr.qGroup = [];
      this.seriesMgr.sel = [];
      this.seriesMgr.qRename = null;
      this.seriesMgr.qDelete = [];
      this.seriesMgr.editValue = '';
      this.compMgr.sel = [];
      this.compMgr.qRename = null;
      this.compMgr.qDelete = [];
      this.compMgr.editValue = '';
      this.compCreate = { members: [], name: '' };
      this.workKind = 'tag';
    },
    async saveTagGroup(tags, grp) {
      grp = (grp || '').trim();
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/group', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags, grp }) });
        this.tagMgr.qGroup = this.tagMgr.qGroup.filter(t => !tags.includes(t));
        await this.loadMeta();
        this.showToast(grp ? `已设组「${grp}」` : '已取消分组');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    toggleTagSel(t) {
      const i = this.tagMgr.sel.indexOf(t);
      if (i >= 0) this.tagMgr.sel.splice(i, 1); else this.tagMgr.sel.push(t);
    },
    onTagDragStart(e, name) {
      const names = this.tagMgr.sel.includes(name) ? this.tagMgr.sel.slice() : [name];
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'tag', names }));
      e.dataTransfer.effectAllowed = 'copyMove';
    },
    workDrop(e, zone) {
      e.preventDefault();
      let p = null;
      try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
      if (!p || (p.kind !== 'tag' && p.kind !== 'series' && p.kind !== 'comp') || !Array.isArray(p.names)) return;
      this.workEnqueue(zone, p.kind, p.names.filter(n => typeof n === 'string'));
    },
    workClick(zone) {
      const ts = this.tagMgr.sel.length, ss = this.seriesMgr.sel.length, cs = this.compMgr.sel.length;
      if (zone === 'comp') {
        if (ss) { this.showToast('系列不参与复合标签'); return; }
        if (!ts && !cs) return;
        this.workEnqueue('comp', 'tag', [...this.tagMgr.sel, ...this.compMgr.sel]);
        return;
      }
      if ((ts && ss) || (ts && cs) || (ss && cs)) { this.showToast('一次只勾选一类：标签、系列或复合'); return; }
      const kind = ts ? 'tag' : cs ? 'comp' : 'series';
      const sel = ts ? this.tagMgr.sel : cs ? this.compMgr.sel : this.seriesMgr.sel;
      if (!sel.length) return;
      this.workEnqueue(zone, kind, sel.slice());
    },
    switchWorkKind(k) {
      if (this.workKind === k) return;
      const mgrs = { tag: this.tagMgr, series: this.seriesMgr, comp: this.compMgr };
      const had = Object.entries(mgrs).some(([key, m]) => key !== k && !!(m.qRename || (m.qDelete || []).length || (m.qMerge || []).length || (m.qGroup || []).length));
      for (const [key, m] of Object.entries(mgrs)) {
        if (key === k) continue;
        m.qRename = null; m.qDelete = []; m.editValue = '';
        if (m.qMerge) m.qMerge = [];
        if (m.qGroup) m.qGroup = [];
        if ('mergeTarget' in m) m.mergeTarget = '';
        if ('groupBulk' in m) m.groupBulk = '';
      }
      this.workKind = k;
      if (had) this.showToast(`已切换到${{ tag: '标签', series: '系列', comp: '复合' }[k]}操作，其他队列已清空`);
    },
    workEnqueue(zone, kind, names) {
      if (!names.length) return;
      if (zone === 'comp') {
        if (kind === 'series') { this.showToast('系列不参与复合标签'); return; }
        this.compCreate.members = [...new Set([...this.compCreate.members, ...names])];
        this.tagMgr.sel = this.tagMgr.sel.filter(t => !names.includes(t));
        this.compMgr.sel = this.compMgr.sel.filter(t => !names.includes(t));
        return;
      }
      if ((zone === 'merge' || zone === 'group') && kind !== 'tag') {
        this.showToast(kind === 'series' ? '系列不支持合并/分组，请用改名或删除' : '复合标签不支持合并/分组');
        return;
      }
      this.switchWorkKind(kind);
      const m = kind === 'tag' ? this.tagMgr : kind === 'comp' ? this.compMgr : this.seriesMgr;
      if (zone === 'rename') { m.qRename = names[0]; m.editValue = names[0]; }
      else if (zone === 'merge') m.qMerge = [...new Set([...m.qMerge, ...names])];
      else if (zone === 'delete') m.qDelete = [...new Set([...m.qDelete, ...names])];
      else if (zone === 'group') m.qGroup = [...new Set([...m.qGroup, ...names])];
      m.sel = m.sel.filter(t => !names.includes(t));
    },
    workUnqueue(zone, name) {
      if (zone === 'comp') { this.compCreate.members = this.compCreate.members.filter(t => t !== name); return; }
      const m = this.wm;
      if (zone === 'rename') m.qRename = null;
      else if (zone === 'merge') m.qMerge = m.qMerge.filter(t => t !== name);
      else if (zone === 'delete') m.qDelete = m.qDelete.filter(t => t !== name);
      else if (zone === 'group') m.qGroup = m.qGroup.filter(t => t !== name);
    },
    onRuleDragStart(e, source, series) {
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'rule', source, series }));
      e.dataTransfer.effectAllowed = 'move';
    },
    onDeletedDragStart(e, name) {
      const names = this.deletedMgr.sel.includes(name) ? this.deletedMgr.sel.slice() : [name];
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'deleted', names }));
      e.dataTransfer.effectAllowed = 'copyMove';
    },
    readDrag(e) {
      e.preventDefault();
      let p = null;
      try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
      return p;
    },
    dropRelease(e, zone) {
      const p = this.readDrag(e);
      if (!p) return;
      if (zone === 'comps') {
        if (p.kind !== 'comp') { this.showToast('解除复合请拖入复合标签'); return; }
        this.workRel.comps = [...new Set([...this.workRel.comps, ...p.names])];
        this.compMgr.sel = this.compMgr.sel.filter(x => !p.names.includes(x));
      } else if (zone === 'rules') {
        if (p.kind !== 'rule') { this.showToast('解除规则请拖入规则行'); return; }
        const key = (p.series ? 'S:' : 'T:') + p.source;
        if (!this.workRel.rules.some(r => r.key === key)) {
          this.workRel.rules.push({ key, source: p.source, series: !!p.series, label: (p.series ? '系列 · ' : '标签 · ') + p.source });
        }
      } else if (zone === 'groups') {
        if (p.kind !== 'group') { this.showToast('解除分组请拖入分组行'); return; }
        if (p.name === '未分组') { this.showToast('「未分组」不能解除'); return; }
        this.workRel.groups = [...new Set([...this.workRel.groups, p.name])];
      }
    },
    dropDeleted(e, zone) {
      const p = this.readDrag(e);
      if (!p || p.kind !== 'deleted') { this.showToast('请拖入已删除标签'); return; }
      this.workDel[zone] = [...new Set([...this.workDel[zone], ...p.names])];
      this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !p.names.includes(x));
    },
    releaseClick(zone) {
      if (zone === 'comps') {
        if (!this.compMgr.sel.length) return;
        this.workRel.comps = [...new Set([...this.workRel.comps, ...this.compMgr.sel])];
        this.compMgr.sel = [];
        return;
      }
      if (!this.deletedMgr.sel.length) return;
      this.workDel[zone] = [...new Set([...this.workDel[zone], ...this.deletedMgr.sel])];
      this.deletedMgr.sel = [];
    },
    unqueueRelease(zone, key) {
      if (zone === 'rules') { this.workRel.rules = this.workRel.rules.filter(r => r.key !== key); return; }
      this.workRel[zone] = this.workRel[zone].filter(x => x !== key);
    },
    unqueueDeleted(zone, name) {
      this.workDel[zone] = this.workDel[zone].filter(x => x !== name);
    },
    releaseGroupTags() {
      const gm = this.meta.tagGroups || {};
      const set = new Set(this.workRel.groups);
      return Object.keys(gm).filter(t => set.has(gm[t]));
    },
    delWorkRefs(list) {
      const m = {};
      (this.meta.deletedTags || []).forEach(t => { m[t.name] = t.count || 0; });
      return list.reduce((s, n) => s + (m[n] || 0), 0);
    },
    async commitRelease(zone) {
      if (zone === 'comps') {
        const list = this.workRel.comps.slice();
        if (await this.deleteComps(list)) this.workRel.comps = this.workRel.comps.filter(x => !list.includes(x));
      } else if (zone === 'rules') {
        const list = this.workRel.rules.slice();
        if (!list.length) return;
        if (!confirm(`解除 ${list.length} 条规则：${list.map(r => r.label).join('、')}？今后导入不再自动替换，已改过的存量不还原。`)) return;
        this.tagMgr.busy = true;
        try {
          for (const r of list) {
            await api(r.series ? '/api/series/rule/delete' : '/api/tags/rule/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source: r.source }) });
          }
          this.workRel.rules = this.workRel.rules.filter(x => !list.some(r => r.key === x.key));
          await this.loadMeta();
          this.showToast(`已解除 ${list.length} 条规则`);
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      } else if (zone === 'groups') {
        const groups = this.workRel.groups.slice();
        const tags = this.releaseGroupTags();
        if (!groups.length) return;
        if (!tags.length) { this.workRel.groups = []; this.showToast('这些分组里没有标签'); return; }
        if (!confirm(`解除分组：${groups.join('、')}？组内 ${tags.length} 个标签将回到「未分组」，标签与影片数据不变。`)) return;
        this.tagMgr.busy = true;
        try {
          await api('/api/tags/group', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags, grp: '' }) });
          this.workRel.groups = [];
          await this.loadMeta();
          this.showToast(`已解除 ${groups.length} 个分组`);
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      }
    },
    async commitDelWork(zone) {
      const names = this.workDel[zone].slice();
      if (!names.length) return;
      const ok = zone === 'restore' ? await this.restoreTags(names) : await this.purgeTags(names);
      if (ok) this.workDel[zone] = this.workDel[zone].filter(x => !names.includes(x));
    },
    groupCount(g) {
      const gm = this.meta.tagGroups || {};
      return this.meta.tags.reduce((s, t) => s + ((gm[t.name] || '未分组') === g ? t.count : 0), 0);
    },
    moveGroup(i, d) {
      const j = i + d;
      if (j < 0 || j >= this.orderedGroupNames.length) return;
      const arr = this.orderedGroupNames.slice();
      [arr[i], arr[j]] = [arr[j], arr[i]];
      this.groupOrder = arr;
      this.persistGroupOrder();
    },
    onGroupDragStart(e, i) {
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'group', i, name: this.orderedGroupNames[i] }));
      e.dataTransfer.effectAllowed = 'copyMove';
    },
    onGroupDrop(e, i) {
      e.preventDefault();
      let p = null;
      try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
      if (!p || p.kind !== 'group' || typeof p.i !== 'number' || p.i === i) return;
      const arr = this.orderedGroupNames.slice();
      const [g] = arr.splice(p.i, 1);
      arr.splice(i, 0, g);
      this.groupOrder = arr;
      this.persistGroupOrder();
    },
    async persistGroupOrder() {
      try {
        await api('/api/tags/group-order', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ order: this.groupOrder }) });
        this.meta.tagGroupOrder = this.groupOrder.slice();
      } catch (e) { this.showToast(e.message); }
    },
    async commitRename(src) {
      const target = this.tagMgr.editValue;
      if (!src || !target || target === src) { this.tagMgr.qRename = null; return; }
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/rename', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source: src, target }) });
        this.tagMgr.qRename = null;
        this.tagMgr.sel = this.tagMgr.sel.map(x => x === src ? target : x);
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已改名：${src} → ${target}`);
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async mergeTags() {
      const sources = this.tagMgr.qMerge;
      const target = this.tagMgr.mergeTarget || sources[0];
      if (sources.length < 2 || !target) return;
      if (!confirm(`将 ${sources.length} 个标签合并为「${target}」？`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/merge', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sources, target }) });
        this.tagMgr.qMerge = []; this.tagMgr.mergeTarget = '';
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已合并到「${target}」`);
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async deleteTags(tags) {
      if (!tags.length) return;
      if (!confirm(`删除标签：${tags.join('、')}？影片上的关联数据保留但不再显示，今后可在「已删除」页恢复。`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags }) });
        this.tagMgr.sel = this.tagMgr.sel.filter(x => !tags.includes(x));
        this.tagMgr.qDelete = this.tagMgr.qDelete.filter(x => !tags.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast('已删除');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async restoreTags(names) {
      if (!names.length || this.tagMgr.busy) return false;
      this.tagMgr.busy = true;
      let ok = false;
      try {
        const r = await api('/api/tags/restore', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags: names }) });
        ok = true;
        this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !names.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(r.restored ? `已恢复 ${names.join('、')}` : '已解除删除标记');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
      return ok;
    },
    async purgeTags(names) {
      if (!names.length || this.tagMgr.busy) return false;
      if (!confirm(`彻底清除：${names.join('、')}？这会真的删掉它们在所有影片上的关联记录，不可撤销。`)) return false;
      this.tagMgr.busy = true;
      let ok = false;
      try {
        const r = await api('/api/tags/purge', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags: names }) });
        ok = true;
        this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !names.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已清除 ${r.purged} 个标签的关联数据`);
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
      return ok;
    },
    toggleDeletedSel(name) {
      const i = this.deletedMgr.sel.indexOf(name);
      if (i >= 0) this.deletedMgr.sel.splice(i, 1); else this.deletedMgr.sel.push(name);
    },
    toggleSeriesSel(t) {
      const i = this.seriesMgr.sel.indexOf(t);
      if (i >= 0) this.seriesMgr.sel.splice(i, 1); else this.seriesMgr.sel.push(t);
    },
    onSeriesDragStart(e, name) {
      const names = this.seriesMgr.sel.includes(name) ? this.seriesMgr.sel.slice() : [name];
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'series', names }));
      e.dataTransfer.effectAllowed = 'copyMove';
    },
    commitWorkRename() {
      const q = this.wm.qRename;
      if (this.workKind === 'series') this.commitSeriesRename(q);
      else if (this.workKind === 'comp') this.commitCompRename(q);
      else this.commitRename(q);
    },
    deleteWork() {
      const q = this.wm.qDelete;
      if (this.workKind === 'series') this.deleteSeries(q);
      else if (this.workKind === 'comp') this.deleteComps(q);
      else this.deleteTags(q);
    },
    async commitSeriesRename(src) {
      const target = this.seriesMgr.editValue;
      if (!src || !target || target === src) { this.seriesMgr.qRename = null; return; }
      this.seriesMgr.busy = true;
      try {
        await api('/api/series/rename', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source: src, target }) });
        this.seriesMgr.qRename = null;
        this.seriesMgr.sel = this.seriesMgr.sel.map(x => x === src ? target : x);
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已改名并记入规则：${src} → ${target}`);
      } catch (e) { this.showToast(e.message); }
      this.seriesMgr.busy = false;
    },
    async deleteSeries(list) {
      if (!list.length) return;
      if (!confirm(`删除系列：${list.join('、')}？（仅清空受影响影片的系列字段，不删除影片）`)) return;
      this.seriesMgr.busy = true;
      try {
        await api('/api/series/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags: list }) });
        this.seriesMgr.sel = this.seriesMgr.sel.filter(x => !list.includes(x));
        this.seriesMgr.qDelete = this.seriesMgr.qDelete.filter(x => !list.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast('已删除系列');
      } catch (e) { this.showToast(e.message); }
      this.seriesMgr.busy = false;
    },
    toggleCompSel(t) {
      const i = this.compMgr.sel.indexOf(t);
      if (i >= 0) this.compMgr.sel.splice(i, 1); else this.compMgr.sel.push(t);
    },
    onCompDragStart(e, name) {
      const names = this.compMgr.sel.includes(name) ? this.compMgr.sel.slice() : [name];
      e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'comp', names }));
      e.dataTransfer.effectAllowed = 'copyMove';
    },
    // 长列表分批显示：未展开时只取前 facetLimit 条，展开后返回全量。
    // force 用于「用户已在搜索」的场景——搜索结果本就是用户要找的，不再截断
    facetSlice(list, key, force) {
      if (force || this.facetExpanded[key]) return list;
      return list.length > this.facetLimit ? list.slice(0, this.facetLimit) : list;
    },
    facetHidden(key, list, force) {
      if (force || this.facetExpanded[key]) return 0;
      return list.length > this.facetLimit ? list.length - this.facetLimit : 0;
    },
    toggleFacet(key) { this.facetExpanded[key] = !this.facetExpanded[key]; },
    compLeaves(name) {
      const comps = this.meta.composites || [];
      // 本方法绑在分类页每个复合标签 chip 的 :title 上，渲染路径里被反复调用；
      // 原实现每次都用 comps.find 线性扫描 + 递归，复合标签多时是 O(C^2)。
      // 这里按 meta 对象身份做索引与结果缓存（meta 整体替换时才失效），
      // 缓存挂在实例上而非 data，避免被 Vue 响应式代理。
      if (this._compSrc !== this.meta) {
        this._compSrc = this.meta;
        this._compIdx = new Map(comps.map(c => [c.name, c]));
        this._compCache = new Map();
      }
      const hit = this._compCache.get(name);
      if (hit) return hit;
      const seen = new Set(), out = [];
      const walk = (n, path) => {
        if (path.has(n)) return;
        const c = this._compIdx.get(n);
        if (c) { path.add(n); c.members.forEach(m => walk(m, path)); path.delete(n); }
        else if (!seen.has(n)) { seen.add(n); out.push(n); }
      };
      walk(name, new Set());
      this._compCache.set(name, out);
      return out;
    },
    async commitCompRename(src) {
      const target = this.compMgr.editValue;
      if (!src || !target || target === src) { this.compMgr.qRename = null; return; }
      this.compMgr.busy = true;
      try {
        await api('/api/composites/rename', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source: src, target }) });
        this.compMgr.qRename = null;
        this.compMgr.sel = this.compMgr.sel.map(x => x === src ? target : x);
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已改名：${src} → ${target}`);
      } catch (e) { this.showToast(e.message); }
      this.compMgr.busy = false;
    },
    async deleteComps(list) {
      if (!list.length) return false;
      if (!confirm(`删除复合标签：${list.join('、')}？（仅移除定义，不影响影片；成员被删空的高阶复合会连带删除）`)) return false;
      this.compMgr.busy = true;
      let ok = false;
      try {
        await api('/api/composites/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ names: list }) });
        ok = true;
        this.compMgr.sel = this.compMgr.sel.filter(x => !list.includes(x));
        this.compMgr.qDelete = this.compMgr.qDelete.filter(x => !list.includes(x));
        this.compCreate.members = this.compCreate.members.filter(x => !list.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast('已删除复合标签');
      } catch (e) { this.showToast(e.message); }
      this.compMgr.busy = false;
      return ok;
    },
    async createComp() {
      const members = this.compCreate.members;
      const name = this.compCreate.name;
      if (members.length < 2 || !name || this.compMgr.busy) return;
      const comps = this.meta.composites || [];
      const lvl = n => { const c = comps.find(x => x.name === n); return c ? c.level : 1; };
      if (Math.max(...members.map(lvl)) > 2) { this.showToast('暂支持到 3 级：成员最高只能 2 级'); return; }
      this.compMgr.busy = true;
      try {
        const r = await api('/api/composites/add', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name, members }) });
        this.compCreate = { members: [], name: '' };
        await this.loadMeta();
        this.showToast(`已创建 ${r.level} 级复合「${name}」`);
      } catch (e) { this.showToast(e.message); }
      this.compMgr.busy = false;
    },
    async addNewTag() {
      if (!this.tagMgr.addTag || this.tagMgr.busy) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/add', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tag: this.tagMgr.addTag }) });
        this.tagMgr.addTag = '';
        await this.loadMeta();
        this.showToast('已添加到标签页');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    openTagAdd() {
      this.tagMgr.adding = true;
      this.$nextTick(() => { const i = this.$refs.tagAddInput; if (i) i.focus(); });
    },
    cancelTagAdd() {
      this.tagMgr.addTag = '';
      this.tagMgr.adding = false;
    },
    blurTagAdd() {
      if (!this.tagMgr.adding) return;
      if (this.tagMgr.addTag) this.addNewTag();
      this.tagMgr.adding = false;
    },
    pickTagPicker(t) {
      if (t === '') { this.filters.tags = []; this.reload(); this.tagPicker.open = false; return; }
      this.toggleTag(t);
    },
    clearFilters() {
      this.filters = { q: '', tags: [], series: '', cast: '', label: '', company: '', minRate: 0, maxRate: 0, yearFrom: '', yearTo: '', minDur: '', maxDur: '', noPoster: false, noMeta: false, sort: this.filters.sort };
      this.reload();
    },
    openDetail(m) { this.detail = m; },
    blankForm() {
      return { title: '', year: '', director: '', cast: '', company: '', series: '', originalTitle: '', label: '', source: '', code: '', releaseDate: '', duration: '', rating: 0, tags: [], review: '', comment: '', posterLink: '' };
    },
    openAdd() {
      this.modal = { open: true, mode: 'add', editId: null, locks: [], form: this.blankForm(), poster: '', posterFile: null, posterPreview: '' };
      this.tagInput = '';
      this.resetScrape('');
      nextTick(() => this.$refs.titleInput?.focus());
    },
    openScrape() {
      this.modal = { open: true, mode: 'scrape', editId: null, locks: [], form: this.blankForm(), poster: '', posterFile: null, posterPreview: '' };
      this.tagInput = '';
      this.resetScrape('');
      nextTick(() => this.$refs.scrapeInput?.focus());
    },
    openEdit(m) {
      this.modal = {
        open: true, mode: 'edit', editId: m.id, locks: [...(m.lockedFields || [])],
        form: {
          title: m.title, year: m.year ? String(m.year) : '', director: m.director,
          cast: m.cast, company: m.company, series: m.series,
          originalTitle: m.originalTitle || '', label: m.label || '', source: m.source || '',
          code: m.code, releaseDate: m.releaseDate, duration: m.duration ? String(m.duration) : '',
          rating: m.rating, tags: [...m.tags],
          review: m.review, comment: m.comment, posterLink: m.poster.startsWith('/posters/') ? '' : m.poster
        },
        poster: m.poster, posterFile: null, posterPreview: m.thumb || m.poster
      };
      this.tagInput = '';
      this.resetScrape(m.code || '');
      this.detail = null;
      nextTick(() => this.$refs.titleInput?.focus());
    },
    closeModal() { if (!this.saving) this.modal.open = false; },
    addTag() {
      const t = this.tagInput.trim().replace(/,+$/, '').toUpperCase();
      if (t && !this.modal.form.tags.includes(t)) this.modal.form.tags.push(t);
      this.tagInput = '';
    },
    onTagKey(e) {
      if (e.key === ',') { e.preventDefault(); this.addTag(); }
    },
    dropTag(t) { this.modal.form.tags = this.modal.form.tags.filter(x => x !== t); },
    pickTag(t) { if (!this.modal.form.tags.includes(t)) this.modal.form.tags.push(t); },
    onPosterFile(e) {
      const file = e.target.files[0];
      e.target.value = '';
      if (!file) return;
      if (file.size > 20 * 1024 * 1024) { this.showToast('图片不能超过 20MB'); return; }
      this.modal.posterFile = file;
      this.modal.form.posterLink = '';
      this.modal.poster = '';
      const reader = new FileReader();
      reader.onload = () => { this.modal.posterPreview = reader.result; };
      reader.readAsDataURL(file);
    },
    onPosterLink() {
      const link = this.modal.form.posterLink;
      this.modal.posterFile = null;
      this.modal.poster = link;
      this.modal.posterPreview = link;
    },
    clearPoster() {
      this.modal.posterFile = null;
      this.modal.poster = '';
      this.modal.form.posterLink = '';
      this.modal.posterPreview = '';
    },
    async saveMovie() {
      const f = this.modal.form;
      if (!f.title || this.saving) return;
      this.addTag();
      this.saving = true;
      const body = {
        title: f.title,
        year: f.year ? parseInt(f.year, 10) : null,
        director: f.director,
        cast: f.cast,
        company: f.company,
        series: f.series,
        originalTitle: f.originalTitle,
        label: f.label,
        source: f.source,
        code: f.code,
        releaseDate: f.releaseDate,
        duration: f.duration ? parseInt(f.duration, 10) : null,
        rating: f.rating,
        review: f.review,
        comment: f.comment,
        tags: f.tags,
        poster: this.modal.poster
      };
      try {
        let saved;
        let updatedExisting = false;
        if (this.modal.mode !== 'edit') {
          try {
            saved = await api('/api/movies', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
          } catch (e) {
            if (e.status === 409 && e.data?.duplicateId) {
              const old = await api('/api/movies/' + e.data.duplicateId);
              body.rating = old.rating;
              body.review = old.review;
              body.comment = old.comment;
              body.tags = [...new Set([...(old.tags || []), ...body.tags])];
              if (old.poster) {
                this.modal.posterFile = null;
                if (!body.poster) body.poster = old.poster;
              }
              saved = await api('/api/movies/' + e.data.duplicateId, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
              updatedExisting = true;
            } else throw e;
          }
        } else {
          saved = await api('/api/movies/' + this.modal.editId, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
        }
        if (this.modal.posterFile) {
          const fd = new FormData();
          fd.append('file', this.modal.posterFile);
          const up = await api(`/api/movies/${saved.id}/poster`, { method: 'POST', body: fd });
          saved.poster = up.poster;
          saved.thumb = up.thumb;
        }
        let sampleNote = '';
        if (this.scrape.wantSamples && this.scrape.sampleUrls.length) {
          try {
            const sr = await api(`/api/movies/${saved.id}/scrape-samples`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ urls: this.scrape.sampleUrls }) }, 180000);
            if (sr.added > 0) sampleNote = `，${sr.added} 张剧照`;
          } catch (e) { sampleNote = '，剧照下载失败'; }
        }
        this.modal.open = false;
        const verb = updatedExisting ? '已更新' : this.modal.mode === 'scrape' ? '已刮削' : this.modal.mode === 'add' ? '已收录' : '已保存';
        this.showToast(`${verb}《${saved.title}》` + sampleNote);
        await Promise.all([this.reload(), this.loadMeta()]);
        if (this.detail?.id === saved.id) await this.refreshMovie(saved.id);
      } catch (e) {
        this.showToast(e.message);
      } finally {
        this.saving = false;
      }
    },
    toggleBatch() {
      this.batch.on = !this.batch.on;
      if (!this.batch.on) this.batch.sel = [];
    },
    batchToggle(id) {
      const i = this.batch.sel.indexOf(id);
      if (i >= 0) this.batch.sel.splice(i, 1); else this.batch.sel.push(id);
    },
    async batchSelectAll() {
      this.batch.busy = true;
      try {
        const data = await api('/api/movies/ids?' + this.buildQuery());
        this.batch.sel = data.ids;
        this.showToast('已选中 ' + data.ids.length + ' 部（' + (this.hasFilter ? '当前筛选结果' : '片库全部') + '）');
      } catch (e) { this.showToast(e.message); }
      this.batch.busy = false;
    },
    batchClear() { this.batch.sel = []; },
    async batchDelete() {
      const ids = this.batch.sel.slice();
      if (!ids.length || this.batch.busy) return;
      if (!confirm('将选中的 ' + ids.length + ' 部影片彻底删除？记录与封面、剧照文件一并清除。')) return false;
      this.batch.busy = true;
      try {
        const r = await api('/api/movies/batch-delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ ids }) });
        this.batch.sel = [];
        await Promise.all([this.loadMovies(true), this.loadMeta()]);
        this.showToast('已删除 ' + r.deleted + ' 部' + (r.skipped ? '（跳过 ' + r.skipped + ' 部）' : ''),
          r.restoreDir ? '恢复' : '', r.restoreDir ? () => this.restoreMovies(r.restoreDir, r.restoreIds) : null, 12000);
        return true;
      } catch (e) { this.showToast(e.message); return false; }
      finally { this.batch.busy = false; }
    },
    async removeMovie(m) {
      if (!confirm('彻底删除《' + (m.title || m.code || '未命名') + '》？记录与封面、剧照文件一并清除。')) return;
      try {
        const r = await api('/api/movies/' + m.id, { method: 'DELETE' });
        this.movies = this.movies.filter(x => x.id !== m.id);
        this.total = Math.max(0, this.total - 1);
        if (this.detail?.id === m.id) this.detail = null;
        this.batch.sel = this.batch.sel.filter(id => id !== m.id);
        this.loadMeta();
        this.showToast(`已删除《${m.title}》`, r.restoreDir ? '恢复' : '',
          r.restoreDir ? () => this.restoreMovies(r.restoreDir, r.restoreIds) : null, 12000);
      } catch (e) {
        this.showToast(e.message);
      }
    },
    openLightbox(i) {
      this.lightbox = { open: true, index: i };
    },
    lbStep(d) {
      const list = this.detail.attachments;
      const i = this.lightbox.index + d;
      if (i < 0 || i >= list.length) return;
      this.lightbox.index = i;
    },
    async refreshMovie(id) {
      const m = await api('/api/movies/' + id);
      const i = this.movies.findIndex(x => x.id === id);
      if (i >= 0) this.movies[i] = m;
      if (this.detail?.id === id) {
        this.detail = m;
        if (this.lightbox.open) {
          if (!m.attachments.length) this.lightbox.open = false;
          else this.lightbox.index = Math.min(this.lightbox.index, m.attachments.length - 1);
        }
      }
    },
    async removeAttachment(a) {
      const movieId = a.movieId;
      try {
        const deleted = await api('/api/attachments/' + a.id, { method: 'DELETE' });
        const list = this.detail.attachments;
        list.splice(list.indexOf(a), 1);
        if (!list.length) this.lightbox.open = false;
        else this.lightbox.index = Math.min(this.lightbox.index, list.length - 1);
        this.showToast('已删除该剧照', '撤销', async () => {
          try {
            await api('/api/attachments/restore', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(deleted) });
            await this.refreshMovie(movieId);
            this.showToast('已恢复该剧照');
          } catch (e) { this.showToast(e.message); }
        }, 6000);
      } catch (e) { this.showToast(e.message); }
    },
    async uploadHighlights(files) {
      if (this.hlBusy || !this.detail) return;
      this.hlBusy = true;
      let n = 0;
      try {
        for (const f of files) {
          if (f.size > 20 * 1024 * 1024) { this.showToast('单个文件不能超过 20MB'); continue; }
          const fd = new FormData();
          fd.append('file', f);
          await api(`/api/movies/${this.detail.id}/attachments`, { method: 'POST', body: fd });
          n++;
        }
        if (n) {
          await this.refreshMovie(this.detail.id);
          this.showToast(`已添加 ${n} 个剧照`);
        }
      } catch (e) {
        this.showToast(e.message);
        if (n) await this.refreshMovie(this.detail.id);
      } finally {
        this.hlBusy = false;
      }
    },
    onHighlightFiles(e) {
      const files = [...e.target.files];
      e.target.value = '';
      this.uploadHighlights(files);
    },
    onHighlightDrop(e) {
      if (e.dataTransfer.files.length) this.uploadHighlights([...e.dataTransfer.files]);
    },
    onThumbDragStart(i) { this.dragIndex = i; },
    onThumbDragOver(i) { this.dropIndex = i; },
    onThumbDrop(i, e) {
      const from = this.dragIndex;
      this.dragIndex = null;
      this.dropIndex = null;
      if (from === null) {
        if (e?.dataTransfer?.files.length) this.uploadHighlights([...e.dataTransfer.files]);
        return;
      }
      if (from === i) return;
      const list = this.detail.attachments;
      const [moved] = list.splice(from, 1);
      list.splice(i, 0, moved);
      api(`/api/movies/${this.detail.id}/attachments/reorder`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(list.map(a => a.id)) })
        .then(() => this.refreshMovie(this.detail.id))
        .catch(e => { this.showToast(e.message); this.refreshMovie(this.detail.id); });
    },
    async exportCodes() {
      try {
        const r = await fetch('/api/export/codes');
        if (!r.ok) throw new Error('导出失败：' + r.status);
        const text = await r.text();
        const count = text.split(/\r?\n/).filter(x => x.trim()).length;
        if (!count) { this.showToast('片库暂无番号'); return; }
        const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
        const a = document.createElement('a');
        a.href = url;
        a.download = 'codes-' + new Date().toISOString().slice(0, 10).replace(/-/g, '') + '.txt';
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 5000);
        this.showToast('已导出 ' + count + ' 个番号');
      } catch (e) { this.showToast(e.message || '导出失败'); }
    },
    openImport() {
      this.imp = { open: true, busy: false, root: this.imp.root || '', items: [], scanned: false, msg: '', job: this.imp.job };
      if (!this.imp.job) this.resumeImportJob();
    },
    async resumeImportJob() {
      if (this.imp.job) return;
      try {
        const list = await api('/api/import/jobs');
        const run = list.find(j => j.status === 'running');
        if (run) { this.imp.job = run; this.pollImportJob(); }
      } catch (e) { }
    },
    async scanImport() {
      if (this.imp.busy || !this.imp.root) return;
      this.imp.busy = true;
      this.imp.scanned = false;
      this.imp.items = [];
      try {
        const r = await api('/api/import/scan', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ root: this.imp.root }) }, 180000);
        this.imp.items = r.items.map(i => ({ ...i, pick: true }));
        this.imp.scanned = true;
        this.imp.msg = this.imp.items.length ? '' : '该目录下没有含图片的子文件夹';
      } catch (e) {
        this.imp.scanned = true;
        this.imp.msg = e.message;
      } finally {
        this.imp.busy = false;
      }
    },
    async runImport() {
      const folders = this.imp.items.filter(i => i.pick).map(i => i.folder);
      if (this.imp.busy || !folders.length) return;
      this.imp.busy = true;
      try {
        const r = await api('/api/import/run', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ root: this.imp.root, folders }) });
        this.imp.job = { id: r.jobId, status: 'running', total: folders.length, doneCount: 0, current: '', message: '', errors: [] };
        this.pollImportJob();
      } catch (e) {
        this.showToast(e.message);
      } finally {
        this.imp.busy = false;
      }
    },
    pollImportJob() {
      clearInterval(this.impTimer);
      const tick = async () => {
        if (!this.imp.job || this.imp.job.status !== 'running') { clearInterval(this.impTimer); return; }
        try {
          const j = await api(`/api/import/jobs/${this.imp.job.id}`);
          const wasRunning = this.imp.job.status === 'running';
          this.imp.job = j;
          if (j.status !== 'running' && wasRunning) {
            clearInterval(this.impTimer);
            await Promise.all([this.reload(), this.loadMeta()]);
            const failed = j.errors ? j.errors.length : 0;
            if (j.status === 'canceled') this.showToast(`导入已取消，完成 ${j.doneCount} 部`);
            else if (j.status === 'fail') this.showToast(`导入失败：${j.message || '未知错误'}`);
            else this.showToast(`已导入 ${j.doneCount} 部作品${failed ? `，${failed} 个失败` : ''}`);
            if (j.status === 'done' && !failed) setTimeout(() => { this.imp.job = null; }, 1500);
          }
        } catch (e) { this.pollErr('导入进度轮询', e); }
      };
      this.impTimer = setInterval(tick, 1200);
      tick();
    },
    async cancelImport() {
      if (!this.imp.job) return;
      try { await api(`/api/import/jobs/${this.imp.job.id}/cancel`, { method: 'POST' }); } catch (e) { this.showToast(e.message); }
    },
    dismissImportJob() {
      this.imp.job = null;
    },
    resetScrape(code) {
      this.scrape = { code: code || '', ct: '', busy: false, done: false, found: false, message: '', title: '', sourceUrl: '', sampleCount: 0, wantSamples: true, sampleUrls: [], trace: null };
    },
    async loadSettings() {
      this.scrapeCfg = { amaneBaseUrl: 'http://127.0.0.1:18000', amaneToken: '', amaneExe: '', concurrency: 4, backend: 'sidecar', scrapeContentType: '', busy: false, ok: null, msg: '' };
      try {
        const r = await api('/api/scrape/config');
        this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl || 'http://127.0.0.1:18000';
        this.scrapeCfg.amaneToken = r.amaneToken || '';
        this.scrapeCfg.amaneExe = r.amaneExe || '';
        this.scrapeCfg.concurrency = r.concurrency || 4;
        if (r.backend === 'amane' || r.backend === 'sidecar') this.scrapeCfg.backend = r.backend;
        this.scrapeCfg.scrapeContentType = r.scrapeContentType || '';
      } catch (e) { this.scrapeCfg.msg = e.message; this.scrapeCfg.ok = false; }
      this.loadSidecar();
      this.cropCfg = { rules: [], busy: false, ok: null, msg: '' };
      try {
        const c = await api('/api/cover-crop');
        this.cropCfg.rules = Object.entries(c.rules || {})
          .map(([prefix, s]) => ({ prefix, w: s.w, x: s.x }))
          .sort((a, b) => a.prefix.localeCompare(b.prefix));
      } catch (e) { this.cropCfg.msg = e.message; this.cropCfg.ok = false; }
    },
    tsrc(u) {
      if (!u) return u;
      return this.thumbVer ? u + (u.includes('?') ? '&' : '?') + 'v=' + this.thumbVer : u;
    },
    async saveCoverCrop() {
      if (this.cropCfg.busy) return;
      const rules = {};
      for (const r of this.cropCfg.rules) {
        const p = (r.prefix || '').trim().toUpperCase();
        if (!p) continue;
        const w = parseFloat(r.w);
        if (!(w > 0 && w <= 1)) {
          this.cropCfg.ok = false;
          this.cropCfg.msg = `前缀 ${p} 的宽度比例无效（应在 0 到 1 之间）`;
          return;
        }
        const x = r.x == null || r.x === '' ? 1 - w : parseFloat(r.x);
        if (!(x >= 0 && x <= 1 - w)) {
          this.cropCfg.ok = false;
          this.cropCfg.msg = `前缀 ${p} 的起点越界（应在 0 到 ${(1 - w).toFixed(2)} 之间）`;
          return;
        }
        rules[p] = { w, x };
      }
      this.cropCfg.busy = true;
      this.cropCfg.msg = '';
      try {
        await api('/api/cover-crop', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ rules }) });
        // 进度文案要走中性/成功配色：cropCfg.ok 可能是上一次失败留下的 false
        this.cropCfg.ok = true;
        const n = await this.regenThumbs((d, t) => { this.cropCfg.msg = `小 cover 重生成中 ${d}/${t}`; });
        this.cropCfg.rules = Object.entries(rules).map(([prefix, s]) => ({ prefix, w: s.w, x: s.x })).sort((a, b) => a.prefix.localeCompare(b.prefix));
        this.cropCfg.ok = true;
        this.cropCfg.msg = `已保存，重新生成 ${n} 张小 cover`;
      } catch (e) {
        this.cropCfg.ok = false;
        this.cropCfg.msg = e.message;
      } finally {
        this.cropCfg.busy = false;
      }
    },
    // 全局重生成已改后台任务：POST 立即返回 total，轮询 status 直到跑完，返回实际重生成张数。
    // 万级库下同步等要数分钟，把前端超时放到 600s 只是把阻塞转嫁给用户。
    async regenThumbs(onProgress) {
      const r = await api('/api/cover-crop/regen', { method: 'POST' });
      let s = r.started ? { running: true, total: r.total, done: 0, lastCount: 0 }
        : await api('/api/cover-crop/regen/status');
      if (onProgress) onProgress(s.done || 0, s.total || 0);
      while (s.running) {
        await new Promise(res => setTimeout(res, 1000));
        s = await api('/api/cover-crop/regen/status');
        if (onProgress) onProgress(s.done || 0, s.total || 0);
      }
      this.thumbVer = Date.now(); saveThumbVer(this.thumbVer);
      return s.lastCount || 0;
    },
    guessPrefix(code) {
      const c = (code || '').trim().toUpperCase();
      if (!c) return '';
      const parts = c.split('-');
      if (parts[0].startsWith('FC2') && parts.length > 2) return parts.slice(0, 2).join('-');
      return parts[0];
    },
    async openCropEditor(opts) {
      const movie = opts.movie || null;
      const prefix = (opts.prefix || (movie ? this.guessPrefix(movie.code) : '')).trim().toUpperCase();
      let samples;
      if (movie) {
        if (!movie.poster) { this.showToast('该影片没有封面，无法调整'); return; }
        samples = [movie];
      } else {
        const pool = this.movies.filter(m => m.poster);
        const match = prefix ? pool.filter(m => (m.code || '').toUpperCase().startsWith(prefix)) : [];
        samples = match.length ? match : pool;
      }
      if (!samples.length) { this.showToast('没有可用的样本封面'); return; }
      this.cropEd = {
        open: true, scope: movie ? 'movie' : 'prefix',
        movieId: movie ? movie.id : 0, code: movie ? movie.code : '',
        prefix, samples, sampleIdx: 0,
        x0: 0.54, x1: 1, imgW: 0, imgH: 0, busy: false, ok: null, msg: ''
      };
      let rules = {};
      try { rules = (await api('/api/cover-crop')).rules || {}; } catch (e) { /* 用默认启发式 */ }
      this.cropEdRules = rules;
      this.loadCropSample();
    },
    loadCropSample() {
      const ed = this.cropEd;
      const s = ed.samples[ed.sampleIdx];
      if (!s) return;
      ed.imgW = 0; ed.imgH = 0; ed.msg = ''; ed.ok = null;
      const img = new Image();
      img.onload = () => {
        ed.imgW = img.naturalWidth;
        ed.imgH = img.naturalHeight;
        this.cropEdImg = img;
        let w = null, x = null;
        if (s.cropW != null) {
          w = s.cropW; x = s.cropX;
        } else {
          const code = (s.code || '').toUpperCase();
          let best = null, bestLen = -1;
          for (const [p, spec] of Object.entries(this.cropEdRules || {})) {
            if (p.length > bestLen && code.startsWith(p)) { best = spec; bestLen = p.length; }
          }
          if (best) { w = best.w; x = best.x; }
        }
        if (w == null) {
          const landscape = img.naturalWidth * 5 >= img.naturalHeight * 6;
          w = landscape ? 0.46 : 1;
        }
        x = Math.min(Math.max(x == null ? 1 - w : x, 0), 1 - w);
        ed.x0 = x; ed.x1 = x + w;
        this.renderCropPreview();
      };
      img.onerror = () => { ed.ok = false; ed.msg = '封面图加载失败'; };
      img.src = this.tsrc(s.poster);
    },
    switchCropSample(i) {
      this.cropEd.sampleIdx = i;
      this.loadCropSample();
    },
    renderCropPreview() {
      const ed = this.cropEd;
      const img = this.cropEdImg;
      if (!img || !ed.imgW) return;
      const fw = Math.max(1, Math.round(ed.imgW * (ed.x1 - ed.x0)));
      const fx = Math.round(ed.imgW * ed.x0);
      const outW = 368;
      const outH = Math.max(1, Math.round(ed.imgH * outW / fw));
      // 与后端一致：高度不足 536 时补白到 368x536、垂直居中，避免卡片 cover 放大
      const canvasH = Math.max(outH, 536);
      const tc = this.$refs.cropThumbCv;
      if (tc) {
        tc.width = outW; tc.height = canvasH;
        const t = tc.getContext('2d');
        if (canvasH > outH) {
          t.fillStyle = '#ffffff';
          t.fillRect(0, 0, outW, canvasH);
        }
        t.imageSmoothingQuality = 'high';
        t.drawImage(img, fx, 0, fw, ed.imgH, 0, (canvasH - outH) / 2, outW, outH);
      }
      const cc = this.$refs.cropCardCv;
      if (cc && tc) {
        const cw = 368, ch = 536;
        cc.width = cw; cc.height = ch;
        const c = cc.getContext('2d');
        const scale = Math.max(cw / outW, ch / outH);
        const dw = outW * scale, dh = outH * scale;
        c.fillStyle = '#23262c';
        c.fillRect(0, 0, cw, ch);
        c.imageSmoothingQuality = 'high';
        c.drawImage(tc, (cw - dw) / 2, (ch - dh) / 2, dw, dh);
      }
    },
    cropDragStart(mode, e) {
      e.preventDefault();
      e.stopPropagation();
      const wrap = this.$refs.cropWrap;
      if (!wrap) return;
      const rect = wrap.getBoundingClientRect();
      const drag = { mode, sx: e.clientX, x0: this.cropEd.x0, x1: this.cropEd.x1 };
      const move = (ev) => {
        const d = (ev.clientX - drag.sx) / rect.width;
        const ed = this.cropEd, minW = 0.05;
        let x0 = drag.x0, x1 = drag.x1;
        if (drag.mode === 'move') {
          const w = x1 - x0;
          x0 = Math.min(1 - w, Math.max(0, x0 + d));
          x1 = x0 + w;
        } else if (drag.mode === 'l') {
          x0 = Math.min(x1 - minW, Math.max(0, x0 + d));
        } else {
          x1 = Math.max(x0 + minW, Math.min(1, x1 + d));
        }
        ed.x0 = x0; ed.x1 = x1;
        this.renderCropPreview();
      };
      const up = () => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
      };
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
    },
    async saveCropEditor() {
      const ed = this.cropEd;
      if (ed.busy) return;
      const x = +ed.x0.toFixed(4);
      const w = +(ed.x1 - ed.x0).toFixed(4);
      ed.busy = true; ed.msg = '';
      try {
        if (ed.scope === 'movie') {
          const s = this.cropSample;
          if (!s) { ed.ok = false; ed.msg = '没有目标影片'; ed.busy = false; return; }
          const r = await api(`/api/movies/${s.id}/crop`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ x, w }) });
          const m = this.movies.find(mm => mm.id === s.id);
          // 后端换了新缩略图文件名，就地替换即可，不必再动全局 thumbVer
          if (m) { m.cropX = r.cropX; m.cropW = r.cropW; if (r.thumb) m.thumb = r.thumb; }
          if (this.detail && this.detail.id === s.id) { this.detail.cropX = r.cropX; this.detail.cropW = r.cropW; if (r.thumb) this.detail.thumb = r.thumb; }
          ed.ok = true;
          ed.msg = '已保存本片裁切并重生成';
        } else {
          if (!ed.prefix) { ed.ok = false; ed.msg = '请填写番号前缀'; ed.busy = false; return; }
          const cur = (await api('/api/cover-crop')).rules || {};
          cur[ed.prefix] = { w, x };
          await api('/api/cover-crop', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ rules: cur }) });
          ed.ok = true;
          const n = await this.regenThumbs((d, t) => { ed.msg = `小 cover 重生成中 ${d}/${t}`; });
          this.cropCfg.rules = Object.entries(cur).map(([prefix, s]) => ({ prefix, w: s.w, x: s.x })).sort((a, b) => a.prefix.localeCompare(b.prefix));
          ed.ok = true;
          ed.msg = `已保存前缀规则，重新生成 ${n} 张小 cover`;
        }
        setTimeout(() => { this.cropEd.open = false; }, 700);
      } catch (e) {
        ed.ok = false;
        ed.msg = e.message;
      } finally {
        ed.busy = false;
      }
    },
    async clearMovieCrop() {
      const ed = this.cropEd;
      if (ed.busy) return;
      const s = this.cropSample;
      if (!s) return;
      ed.busy = true; ed.msg = '';
      try {
        const r = await api(`/api/movies/${s.id}/crop`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ x: null, w: null }) });
        const m = this.movies.find(mm => mm.id === s.id);
        if (m) { m.cropX = null; m.cropW = null; if (r.thumb) m.thumb = r.thumb; }
        if (this.detail && this.detail.id === s.id) { this.detail.cropX = null; this.detail.cropW = null; if (r.thumb) this.detail.thumb = r.thumb; }
        ed.ok = true;
        ed.msg = '已清除单片自定义，回落到前缀/默认裁切';
        setTimeout(() => { this.cropEd.open = false; }, 700);
      } catch (e) {
        ed.ok = false;
        ed.msg = e.message;
      } finally {
        ed.busy = false;
      }
    },
    async saveScrapeConfig() {
      if (this.scrapeCfg.busy) return;
      this.scrapeCfg.busy = true;
      this.scrapeCfg.msg = '';
      try {
        const r = await api('/api/scrape/config', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ backend: this.scrapeCfg.backend, amaneBaseUrl: this.scrapeCfg.amaneBaseUrl, amaneToken: this.scrapeCfg.amaneToken, amaneExe: this.scrapeCfg.amaneExe, concurrency: Number(this.scrapeCfg.concurrency) || 4, scrapeContentType: this.scrapeCfg.scrapeContentType || '' }) });
        this.scrapeCfg.ok = r.ok;
        this.scrapeCfg.msg = r.message;
        if (r.amaneBaseUrl) this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl;
        this.scrapeCfg.concurrency = r.concurrency;
        await this.loadSidecar();
      } catch (e) {
        this.scrapeCfg.ok = false;
        this.scrapeCfg.msg = e.message;
      } finally {
        this.scrapeCfg.busy = false;
      }
    },
    // sidecar 插件状态：GET 只探测不拉起，启停走 POST
    async loadSidecar() {
      try {
        const s = await api('/api/plugin/sidecar');
        this.sidecar = Object.assign({}, this.sidecar, s, { busy: false });
      } catch (e) { /* 面板未打开或后端异常时静默 */ }
    },
    async sidecarCtl(action) {
      if (this.sidecar.busy) return;
      this.sidecar.busy = true;
      try {
        const r = await api('/api/plugin/sidecar/' + action, { method: 'POST' });
        if (r.data) this.sidecar = Object.assign({}, this.sidecar, r.data, { busy: false });
        this.scrapeCfg.ok = r.ok;
        this.scrapeCfg.msg = r.message;
      } catch (e) {
        this.scrapeCfg.ok = false;
        this.scrapeCfg.msg = e.message;
      } finally {
        this.sidecar.busy = false;
      }
    },
    // 升级 amane 内核后旧进程还在跑：先停再启，让新内核生效
    async sidecarRestart() {
      if (this.sidecar.busy) return;
      this.sidecar.busy = true;
      try {
        await api('/api/plugin/sidecar/stop', { method: 'POST' });
        const r = await api('/api/plugin/sidecar/start', { method: 'POST' });
        if (r.data) this.sidecar = Object.assign({}, this.sidecar, r.data, { busy: false });
        this.scrapeCfg.ok = r.ok;
        this.scrapeCfg.msg = r.message;
      } catch (e) {
        this.scrapeCfg.ok = false;
        this.scrapeCfg.msg = e.message;
      } finally {
        this.sidecar.busy = false;
      }
    },
    async sidecarAutoStart() {
      try {
        await api('/api/plugin/sidecar/autostart', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enable: !!this.sidecar.autoStart }) });
      } catch (e) { this.scrapeCfg.msg = e.message; }
    },
    // ── 网络检测（阶段1 只读）：透传 sidecar /v1/sources 与 /v1/sources/health ──
    async loadNet(force, scope) {
      if (this.net.loading) return;
      this.net.loading = true;
      this.net.err = '';
      try {
        if (!this.net.catalog) this.net.catalog = await api('/api/scrape/sources');
        let q = '';
        if (force) q += '?refresh=1';
        if (scope === 'all') q += (q ? '&' : '?') + 'scope=all';
        // 首次/强制全量探测 26 源实测 8-10s，浏览器源兜底预算下留足余量
        this.net.health = await api('/api/scrape/sources/health' + q, undefined, 210000);
        this.net.loaded = true;
      } catch (e) { this.net.err = e.message; }
      finally { this.net.loading = false; }
    },
    async recheckNetSource(site) {
      if (this.net.loading || this.net.recheckSite) return;
      this.net.recheckSite = site;
      this.net.err = '';
      try {
        this.net.health = await api('/api/scrape/sources/health?source=' + encodeURIComponent(site), undefined, 210000);
      } catch (e) { this.net.err = e.message; }
      finally { this.net.recheckSite = ''; }
    },
    netStatusText(s) { return { ok: '可访问', failed: '不可访问', skipped: '无法探测', none: '未纳入探测' }[s] || s; },
    netReasonText(r) {
      const base = NET_REASON[r.reason] || r.reason || '失败';
      const extra = [];
      if (r.httpStatus) extra.push('HTTP ' + r.httpStatus);
      if (r.detail) extra.push(String(r.detail).slice(0, 80));
      return base + (extra.length ? '（' + extra.join('，') + '）' : '');
    },
    netSkipText(r) {
      const base = NET_SKIP[r.skipReason] || r.skipReason || '无法探测';
      return base + (r.detail ? '（' + String(r.detail).slice(0, 60) + '）' : '');
    },
    // ── 源配置（阶段3 可编辑）：GET/PUT sidecar /v1/routes，draft 为编辑副本 ──
    async loadRoutes() {
      if (this.routesCfg.loading) return;
      this.routesCfg.loading = true;
      this.routesCfg.err = '';
      this.routesCfg.ok = '';
      try {
        const r = await api('/api/scrape/routes');
        if (!r || r.ok === false) throw new Error(r && r.message ? r.message : '未返回路由数据');
        this.routesCfg.data = r;
        if (!r.types || !r.types.length) throw new Error('路由数据缺少内容类型清单');
        this.routesCfg.draft = this.rtSnapshot(r.routes || {});
        if (!r.types.includes(this.routesCfg.type)) this.routesCfg.type = r.types[0];
        this.routesCfg.loaded = true;
      } catch (e) { this.routesCfg.err = e.message; }
      finally { this.routesCfg.loading = false; }
    },
    rtSnapshot(routes) {
      const d = this.routesCfg.data;
      const types = (d && d.types) || Object.keys(routes);
      const o = {};
      for (const t of types) o[t] = [...(routes[t] || [])];
      return o;
    },
    rtAdd(t, site) {
      const arr = this.routesCfg.draft[t];
      if (arr && !arr.includes(site)) arr.push(site);
      this.routesCfg.ok = '';
    },
    rtRemove(t, i) {
      const arr = this.routesCfg.draft[t];
      if (arr) arr.splice(i, 1);
      this.routesCfg.ok = '';
    },
    rtDragStart(t, i, e) {
      this.routesCfg.drag = { t, i };
      if (e.dataTransfer) { e.dataTransfer.effectAllowed = 'move'; try { e.dataTransfer.setData('text/plain', String(i)); } catch {} }
    },
    rtDragOver(t, e) {
      const d = this.routesCfg.drag;
      if (!d || d.t !== t) return;
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
    },
    rtDrop(t, i, e) {
      if (e.dataTransfer) e.preventDefault();
      const d = this.routesCfg.drag;
      this.routesCfg.drag = null;
      if (!d || d.t !== t || d.i === i) return;
      const arr = this.routesCfg.draft[t];
      if (!arr) return;
      const [m] = arr.splice(d.i, 1);
      arr.splice(i, 0, m);
      this.routesCfg.ok = '';
    },
    rtDragEnd() { this.routesCfg.drag = null; },
    rtRestore() {
      const d = this.routesCfg.data;
      if (!d) return;
      this.routesCfg.draft = this.rtSnapshot(d.default_routes || {});
      this.routesCfg.err = '';
      this.routesCfg.ok = '已回填 amane 默认路由，点击「保存」后才会写入';
    },
    async rtSave() {
      if (this.routesCfg.saving) return;
      this.routesCfg.saving = true;
      this.routesCfg.err = '';
      this.routesCfg.ok = '';
      try {
        const r = await api('/api/scrape/routes', {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ routes: this.routesCfg.draft })
        }, 30000);
        if (!r || r.ok === false) throw new Error(r && r.message ? r.message : '保存失败');
        this.routesCfg.data = Object.assign(this.routesCfg.data, { routes: this.rtSnapshot(r.routes || this.routesCfg.draft), customized: true, disabled_types: r.disabled_types || [] });
        this.routesCfg.draft = this.rtSnapshot(this.routesCfg.data.routes);
        const n = (r.disabled_types || []).length;
        this.routesCfg.ok = '已保存并写入 sidecar' + (n ? '；' + n + ' 个类型路由为空（该类型刮削已禁用）' : '');
      } catch (e) { this.routesCfg.err = e.message; }
      finally { this.routesCfg.saving = false; }
    },
    async loadSiteConfig() {
      if (this.siteCfg.loading) return;
      this.siteCfg.loading = true;
      this.siteCfg.err = '';
      try {
        const r = await api('/api/scrape/site-config', undefined, 30000);
        if (!r || r.ok === false) throw new Error(r && r.message ? r.message : '读取失败');
        this.siteCfg.configs = r.configs || {};
        this.siteCfg.sites = r.sites || [];
        this.siteCfg.updated_at = r.updated_at || null;
        this.siteCfg.loaded = true;
      } catch (e) { this.siteCfg.err = e.message; }
      finally { this.siteCfg.loading = false; }
    },
    async scSave() {
      const site = (this.siteCfg.site || '').trim();
      if (!site) { this.siteCfg.err = '请填写站点名'; return; }
      if (this.siteCfg.saving) return;
      this.siteCfg.saving = true;
      this.siteCfg.err = ''; this.siteCfg.ok = ''; this.siteCfg.testResult = null;
      try {
        const r = await api('/api/scrape/site-config', {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ site, cookie: this.siteCfg.cookie })
        }, 30000);
        if (!r || r.ok === false) throw new Error(r && r.message ? r.message : '保存失败');
        this.siteCfg.configs = r.configs || this.siteCfg.configs;
        this.siteCfg.sites = r.sites || this.siteCfg.sites;
        this.siteCfg.updated_at = r.updated_at || null;
        const c = this.siteCfg.configs[site];
        this.siteCfg.ok = '已保存 ' + site + (c && c.cookie_count ? '（cookie ' + c.cookie_count + ' 项）' : '') + '，写入本机 sidecar/site_config.json';
        this.siteCfg.cookie = '';  // 敏感值不留在 DOM
      } catch (e) { this.siteCfg.err = e.message; }
      finally { this.siteCfg.saving = false; }
    },
    async scClear() {
      const site = (this.siteCfg.site || '').trim();
      if (!site || this.siteCfg.saving) return;
      this.siteCfg.saving = true;
      this.siteCfg.err = ''; this.siteCfg.ok = ''; this.siteCfg.testResult = null;
      try {
        const r = await api('/api/scrape/site-config', {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ site, clear: true })
        }, 30000);
        if (!r || r.ok === false) throw new Error(r && r.message ? r.message : '清除失败');
        this.siteCfg.configs = r.configs || {};
        this.siteCfg.updated_at = r.updated_at || null;
        this.siteCfg.ok = '已清除 ' + site + ' 的凭证';
        this.siteCfg.cookie = '';
      } catch (e) { this.siteCfg.err = e.message; }
      finally { this.siteCfg.saving = false; }
    },
    async scTest() {
      const site = (this.siteCfg.site || '').trim();
      if (!site || this.siteCfg.testing) return;
      this.siteCfg.testing = true;
      this.siteCfg.err = ''; this.siteCfg.testResult = null;
      try {
        const r = await api('/api/scrape/site-config/test', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ site, code: (this.siteCfg.testCode || '').trim() })
        }, 90000);
        this.siteCfg.testResult = r;
      } catch (e) { this.siteCfg.err = e.message; }
      finally { this.siteCfg.testing = false; }
    },
    async loadJobs() {
      try {
        const data = await api('/api/scrape/jobs');
        const prevDone = this.jobCounts.done;
        const prevActive = this.jobCounts.running + this.jobCounts.queued;
        this.scrapeJobs = data.items || [];
        this.jobCounts = Object.assign({ running: 0, queued: 0, hold: 0, done: 0, fail: 0 }, data.counts || {});
        this.jobTotal = data.total || 0;
        this.jobsPaused = !!data.paused;
        const active = this.jobCounts.running + this.jobCounts.queued;
        this.jobsIdle = active ? 0 : this.jobsIdle + 1;
        // 详情抽屉的重刮进度复用这一次结果，不再自己开第二条 2s 轮询；
        // 终态时它会同步 flushMeta，所以下面要跳过重复的那一次
        const watching = this.detailWatch;
        this.tickDetailScrape(this.scrapeJobs);
        const tickFlushed = watching && !this.detailWatch;
        // 首次轮询拿到的 done 计数不是「刚刮完」：库里有历史记录时每次启动都会白拉一次全量 meta
        if (!this.jobsPrimed) { this.jobsPrimed = true; return; }
        // 每刮完一条就重拉全量 meta 与首页列表会让批量期间一直在重渲染，改成标脏去抖
        if (this.jobCounts.done > prevDone) {
          this.markMetaDirty();
          if (!active && !tickFlushed) this.flushMeta();
        } else if (prevActive > 0 && !active && !tickFlushed) {
          this.flushMeta();
        }
      } catch (e) { this.pollErr('刮削状态轮询', e); }
    },
    // 轮询类失败原先一律静默吞掉，看起来和「没有新进度」一模一样：进度条冻住却没有任何解释。
    // 统一走这里，同类错误 30 秒只提示一次，免得每 2 秒弹一个 toast。
    pollErr(kind, e) {
      const now = Date.now();
      if (now - (this.pollErrAt[kind] || 0) < 30000) return;
      this.pollErrAt[kind] = now;
      this.showToast(kind + '失败：' + (e && e.message ? e.message : e));
    },
    markMetaDirty() {
      this.metaDirty = true;
      clearTimeout(this.metaFlushTimer);
      this.metaFlushTimer = setTimeout(() => this.flushMeta(), 10000);
    },
    flushMeta(withList = true) {
      clearTimeout(this.metaFlushTimer);
      this.metaFlushTimer = null;
      if (!this.metaDirty) return;
      this.metaDirty = false;
      this.loadMeta();
      // 调用方自己会重拉列表时不再重复请求，只保留页码不变的那次
      if (withList) this.loadMovies(false);
    },
    async submitJobs(codes) {
      const list = [...new Set(codes.map(c => (c || '').trim().toUpperCase()).filter(c => c.length >= 2))];
      if (!list.length) { this.showToast('无有效番号'); return; }
      try {
        const r = await api('/api/scrape/jobs', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ codes: list }) });
        this.showToast(r.added ? `已加入 ${r.added} 个刮削任务` : '番号均已在进行中');
        this.loadJobs();
      } catch (e) { this.showToast(e.message); }
    },
    async rescrapeDetail() {
      const m = this.detail;
      if (!m || !m.code) return;
      if (this.detailScrape.active && this.detailScrape.code === m.code) return;
      this.stopDetailScrape();
      const code = m.code;
      let baseId = 0;
      try { const d0 = await api('/api/scrape/jobs'); baseId = (d0.items || []).reduce((a, x) => Math.max(a, x.id), 0); } catch (e) { }
      this.detailScrape = { active: true, code };
      try {
        const r = await api('/api/scrape/jobs', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ codes: [code] }) });
        this.showToast(r.added ? '重新刮削已排队：' + code : code + ' 已在刮削队列中');
      } catch (e) {
        this.stopDetailScrape();
        this.showToast(e.message);
        return;
      }
      this.pollDetailScrape(code, baseId);
    },
    // 只登记要看的那一条，真正的轮询由 loadJobs 那一条 2s 定时器驱动（原来抽屉自己再开一条，
    // 两条打同一个 /api/scrape/jobs：请求翻倍，还会各自触发一次 meta 重拉）
    pollDetailScrape(code, baseId) {
      this.detailWatch = { code, baseId, trackId: 0 };
      this.tickDetailScrape(this.scrapeJobs);
    },
    async tickDetailScrape(items) {
      const w = this.detailWatch;
      if (!w) return;
      const code = w.code;
      const cand = (items || []).filter(x => x.code === code);
      let j = w.trackId ? cand.find(x => x.id === w.trackId) : null;
      if (!j) {
        j = cand.find(x => x.id > w.baseId)
          || cand.find(x => x.status === 'running' || x.status === 'queued' || x.status === 'hold')
          || cand.reduce((a, x) => (!a || x.id > a.id ? x : a), null);
        if (j) w.trackId = j.id;
      }
      // 记录被清空视为结束，避免空转
      if (!j) { this.stopDetailScrape(); return; }
      if (j.status === 'running' || j.status === 'queued' || j.status === 'hold') return;
      this.stopDetailScrape();
      // 以下都在第一个 await 之前同步发生，loadJobs 才能靠 detailWatch 是否被清掉判断「这一轮已经刷过了」
      this.metaDirty = true;
      this.flushMeta();
      this.showToast(j.status === 'done' ? '重新刮削完成：' + code : '刮削失败：' + (j.message || code));
      if (this.detail && this.detail.code === code) {
        try { this.detail = await api('/api/movies/' + this.detail.id); }
        catch (e) { this.showToast('详情刷新失败：' + e.message); }
      }
    },
    stopDetailScrape() {
      this.detailWatch = null;
      this.detailScrape = { active: false, code: '' };
    },
    cmpBase(g) {
      const fs = this.cmp.fieldSources || {};
      const alts = { scores: ['scores', 'score'], cover: ['cover', 'poster'], extrafanart: ['extrafanart', 'stills'], directors: ['directors', 'director'], actors: ['actors', 'cast'] };
      for (const k of (alts[g.key] || [g.key])) if (fs[k]) return fs[k];
      return '';
    },
    cmpResultValue(g) {
      const sel = this.cmp.selections[g.key];
      const row = sel ? g.rows.find(r => r.key === sel) : null;
      if (row) return row.display;
      if (g.media) return '—';
      const m = this.detail || {};
      const cur = { title: m.title, actors: m.cast, studio: m.company, publisher: m.label, release: m.releaseDate, runtime: m.duration ? m.duration + ' 分钟' : '', series: m.series, tags: (m.tags || []).join(', '), plot: m.review, directors: m.director, scores: m.rating ? m.rating.toFixed(1) : '' }[g.key];
      return cur || '—';
    },
    cmpResultSource(g) {
      const sel = this.cmp.selections[g.key];
      if (sel) {
        const row = g.rows.find(r => r.key === sel);
        if (row) return row.sites.join(',');
      }
      return this.cmpBase(g) || '—';
    },
    cmpSelect(g, row) {
      const s = Object.assign({}, this.cmp.selections);
      if (s[g.key] === row.key) delete s[g.key];
      else s[g.key] = row.key;
      this.cmp.selections = s;
    },
    async openCompare(m) {
      if (!m || !m.code || this.cmp.busy) return;
      this.cmp = { open: true, busy: true, ready: false, err: '', code: m.code, movieId: m.id, raw: {}, route: [], fieldSources: {}, selections: {}, loadAll: false };
      try {
        const r = await api('/api/compare?code=' + encodeURIComponent(m.code) + '&id=' + m.id, undefined, 180000);
        if (!r.ok) { this.cmp.err = r.error || '抓取失败'; return; }
        this.cmp.raw = r.raw || {};
        this.cmp.route = r.route || [];
        this.cmp.fieldSources = r.fieldSources || {};
        this.cmp.ready = true;
      } catch (e) { this.cmp.err = e.message; }
      finally { this.cmp.busy = false; }
    },
    async cmpApply() {
      const m = this.detail;
      if (!m || this.cmp.busy || !this.cmpChanged.length) return;
      this.cmp.busy = true;
      try {
        const rowOf = k => {
          const gr = this.cmpGroups.find(x => x.key === k);
          const sel = this.cmp.selections[k];
          return gr && sel ? gr.rows.find(r => r.key === sel) : null;
        };
        const changed = this.cmpChanged;
        const textKeys = changed.filter(k => k !== 'cover' && k !== 'extrafanart');
        if (textKeys.length) {
          const body = { title: m.title, year: m.year, director: m.director, cast: m.cast, company: m.company, series: m.series, originalTitle: m.originalTitle, label: m.label, source: m.source, code: m.code, releaseDate: m.releaseDate, duration: m.duration, rating: m.rating, review: m.review, comment: m.comment, tags: [...(m.tags || [])], poster: m.poster };
          for (const k of textKeys) {
            const row = rowOf(k);
            if (!row) continue;
            if (k === 'title') body.title = row.value;
            else if (k === 'actors') body.cast = row.value;
            else if (k === 'studio') body.company = row.value;
            else if (k === 'publisher') body.label = row.value;
            else if (k === 'release') body.releaseDate = row.value;
            else if (k === 'runtime') body.duration = parseInt(row.value, 10) || null;
            else if (k === 'series') body.series = row.value;
            else if (k === 'tags') body.tags = row.display.split(', ');
            else if (k === 'plot') body.review = row.value;
            else if (k === 'directors') body.director = row.value;
            else if (k === 'scores') body.rating = Math.max(0, Math.min(5, Math.round(row.value) / 2));
          }
          await api('/api/movies/' + m.id, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
        }
        const coverRow = rowOf('cover'), stillRow = rowOf('extrafanart');
        if (coverRow || stillRow) {
          const r = await api(`/api/movies/${m.id}/merge-media`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ coverUrls: coverRow ? coverRow.urls : null, stillUrls: stillRow ? stillRow.urls : null, replaceStills: !!stillRow }) }, 300000);
          if (!r.ok) this.showToast(r.error || '媒体合并失败');
        }
        try { this.detail = await api('/api/movies/' + m.id); } catch (e) { this.showToast('合并已写入，但详情刷新失败：' + e.message); }
        this.metaDirty = true;
        this.flushMeta();
        this.cmp.open = false;
        this.showToast('已应用合并：' + m.code);
      } catch (e) { this.showToast(e.message); }
      finally { this.cmp.busy = false; }
    },
    async importTxt(ev) {
      const f = ev.target.files && ev.target.files[0];
      ev.target.value = '';
      if (!f) return;
      const text = await f.text();
      this.submitJobs(text.split(/[\s,，;；]+/));
    },
    addJobInput() {
      const list = this.jobAdd.split(/[\s,，;；]+/);
      this.jobAdd = '';
      this.submitJobs(list);
    },
    async retryJob(j) {
      try { await api(`/api/scrape/jobs/${j.id}/retry`, { method: 'POST' }); this.loadJobs(); } catch (e) { this.showToast(e.message); }
    },
    async delJob(j) {
      try { await api(`/api/scrape/jobs/${j.id}`, { method: 'DELETE' }); this.loadJobs(); } catch (e) { this.showToast(e.message); }
    },
    async toggleJobsPause() {
      if (this.jobsBusy) return;
      const to = this.jobsPaused ? 'resume' : 'pause';
      this.jobsBusy = true;
      try {
        await api('/api/scrape/jobs/' + to, { method: 'POST' });
        await this.loadJobs();
        this.showToast(this.jobsPaused ? '已暂停：在途任务跑完后不再认领新任务' : '已继续：排队任务开始处理');
      } catch (e) { this.showToast(e.message); }
      finally { this.jobsBusy = false; }
    },
    async cancelJob(j) {
      try { await api(`/api/scrape/jobs/${j.id}/cancel`, { method: 'POST' }); this.loadJobs(); } catch (e) { this.showToast(e.message); }
    },
    async toggleJobHold(j) {
      try { await api(`/api/scrape/jobs/${j.id}/hold`, { method: 'POST' }); this.loadJobs(); } catch (e) { this.showToast(e.message); }
    },
    async cancelAllJobs() {
      const n = this.jobCounts.running + this.jobCounts.queued + this.jobCounts.hold;
      if (!n) return;
      if (!confirm(`取消全部 ${n} 个未完成任务？进行中的会直接中断。`)) return;
      try {
        const r = await api('/api/scrape/jobs/cancel-all', { method: 'POST' });
        this.showToast(`已取消 ${r.cancelled} 个任务`);
        this.loadJobs();
      } catch (e) { this.showToast(e.message); }
    },
    async retryAllJobs() {
      const n = this.jobCounts.fail;
      if (!n) return;
      if (!confirm(`把 ${n} 个失败任务（含已取消）全部重新排队？`)) return;
      try {
        const r = await api('/api/scrape/jobs/retry-all', { method: 'POST' });
        this.showToast(`已重新排队 ${r.requeued} 个任务`);
        this.loadJobs();
      } catch (e) { this.showToast(e.message); }
    },
    async clearJobs(st) {
      const label = st === 'done' ? '已完成' : '失败';
      if (!confirm(`清空全部${label}记录？`)) return;
      try {
        const r = await api('/api/scrape/jobs/clear', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ status: st }) });
        this.showToast(`已清空 ${r.removed} 条记录`);
        this.loadJobs();
      } catch (e) { this.showToast(e.message); }
    },
    async doScrape() {
      if (this.scrape.busy || !this.scrape.code) return;
      this.scrape.busy = true;
      this.scrape.done = false;
      this.scrape.found = false;
      this.scrape.trace = null;
      try {
        let u = '/api/scrape/lookup?code=' + encodeURIComponent(this.scrape.code);
        if (this.scrape.ct) u += '&content_type=' + encodeURIComponent(this.scrape.ct);
        const r = await api(u, undefined, 180000);
        this.scrape.done = true;
        this.scrape.found = !!r.found;
        this.scrape.trace = this.buildTrace(r);
        if (!r.found) { this.scrape.message = r.message || '未找到'; return; }
        this.applyScrape(r);
        if (this.modal.mode === 'scrape') await this.saveMovie();
      } catch (e) {
        this.scrape.done = true;
        this.scrape.found = false;
        this.scrape.message = e.message;
      } finally {
        this.scrape.busy = false;
      }
    },
    buildTrace(r) {
      let rep = {};
      let fs = {};
      try { rep = JSON.parse(r.scrapeReport || '{}'); } catch (e) { rep = {}; }
      try { fs = JSON.parse(r.fieldSources || '{}'); } catch (e) { fs = {}; }
      const perSite = Array.isArray(rep.perSite) ? rep.perSite : [];
      const fields = Object.entries(fs).filter(([, v]) => v).map(([k, v]) => ({ name: FIELD_CN[k] || k, site: v }));
      if (!rep.contentType && !perSite.length && !fields.length) return null;
      return { ct: NET_CT[rep.contentType] || rep.contentType || '', totalMs: rep.totalMs || 0, perSite, fields };
    },
    ekText(ek) { return EK_CN[ek] || ek; },
    siteStatusText(st) { return st === 'ok' ? '成功' : st === 'empty' ? '无结果' : st === 'error' ? '失败' : st === 'unregistered' ? '未注册' : (st || '—'); },
    applyScrape(r) {
      const f = this.modal.form;
      if (r.title) f.title = r.title;
      if (r.code) f.code = r.code;
      if (r.year) f.year = String(r.year);
      if (r.director) f.director = r.director;
      if (r.cast) f.cast = r.cast;
      if (r.company) f.company = r.company;
      if (r.series) f.series = r.series;
      if (r.originalTitle) f.originalTitle = r.originalTitle;
      if (r.label) f.label = r.label;
      if (r.source) f.source = r.source;
      if (r.releaseDate) f.releaseDate = r.releaseDate;
      if (r.duration) f.duration = String(r.duration);
      if (r.review) f.review = r.review;
      if (r.tags && r.tags.length) for (const t of r.tags) if (!f.tags.includes(t)) f.tags.push(t);
      this.scrape.title = r.title || f.title;
      this.scrape.sourceUrl = r.sourceUrl || '';
      this.scrape.sampleUrls = r.sampleUrls || [];
      this.scrape.sampleCount = this.scrape.sampleUrls.length;
      this.scrape.wantSamples = this.scrape.sampleCount > 0;
      if (r.coverDataUrl) {
        this.modal.posterPreview = r.coverDataUrl;
        this.modal.posterFile = this.dataUrlToFile(r.coverDataUrl, 'cover.jpg');
        this.modal.form.posterLink = '';
        this.modal.poster = '';
      }
    },
    dataUrlToFile(dataUrl, name) {
      try {
        const [meta, b64] = dataUrl.split(',');
        const mime = (meta.match(/data:(.*?);/) || [])[1] || 'image/jpeg';
        const bin = atob(b64);
        const arr = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
        return new File([arr], name, { type: mime });
      } catch { return null; }
    },
    showToast(text, actionText, action, ms = 3500) {
      clearTimeout(this.toastTimer);
      this.toast = { text, actionText, action: action ? () => { this.toast = null; action(); } : null };
      this.toastTimer = setTimeout(() => { this.toast = null; }, ms);
    }
  }
});

app.mount('#app');