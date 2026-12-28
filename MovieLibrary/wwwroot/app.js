const { createApp, nextTick } = Vue;

const app = createApp({
  // 方法按功能域拆进 wwwroot/mixins/*.js（index.html 在 app.js 之前加载）；
  // data/computed/watch 仍留在本文件，所以这里只多一行 mixins
  mixins: [MlActorsMixin, MlTagsMixin, MlImportMixin, MlSettingsMixin, MlScrapeMixin, MlPoolMixin, MlP2Mixin, MlP3Mixin],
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
      theme: localStorage.getItem('ml-theme') || 'day',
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
      actorMerge: { to: '', busy: false },
      autoRules: { list: [], field: 'tags', condKind: 'cast_has', condValue: '', actValue: '', busy: false, msg: '' },
      dead: { show: false, list: [], counts: null, busy: false, err: '' },
      phash: { busy: false, msg: '', status: null },
      // P3：合集 / 漫游 / 批量编辑 / 仪表盘 / 厂牌树
      colls: { list: [], current: null, items: [], busy: false },
      discover: { open: false, tab: 'random', items: [], busy: false },
      bedit: { open: false, useRating: false, rating: 4, clearRating: false, addTags: '', removeTags: '', useSeries: false, series: '', clearSeries: false, busy: false },
      dash: { data: null, busy: false, err: '' },
      labelTree: { on: false, items: [], open: {}, busy: false },
      exp: { dir: '', running: false, err: '', status: null, timer: null },
      scrapeCfg: { amaneBaseUrl: AMANE_BASE, amaneToken: '', amaneExe: '', concurrency: 4, hourlyQuota: 0, backend: 'sidecar', scrapeContentType: '', fp: {}, busy: false, ok: null, msg: '' },
      backupCfg: { enabled: true, keep: 10, dir2: '', last: '', prebatch: true, prebatchMin: 20, files: [], busy: false, msg: '' },
      schedCfg: { enabled: false, time: '03:00', steps: ['enqueue', 'samples', 'backup'], radarLimit: 60, last: '', running: false, log: [], busy: false, msg: '' },
      schedStepCn: { radar: '新番雷达', subscribe: '订阅追新', enqueue: '池入队', samples: '补剧照', backup: '在线备份', checkup: '库体检' },
      sub: { items: [], kind: 'actor', name: '', busy: false, msg: '' },
      pool: { items: [], counts: { pending: 0, queued: 0, done: 0, dropped: 0 }, tab: 'pending', q: '', addText: '', addSource: 'manual', busy: false },
      views: [],
      palette: { open: false, q: '', movies: [], actors: [], tags: [], timer: null },
      actorFill: { busy: false },
      ctList: Object.entries(NET_CT).map(([k, v]) => ({ k, v })),
      sidecar: { installed: false, venvReady: false, running: false, ownedByApp: false, pid: null, version: '', amane: '', runningVersion: '', runningAmane: '', drift: false, port: 0, baseUrl: '', dir: '', logTail: '', autoStart: true, busy: false },
      cropCfg: { rules: [], busy: false, ok: null, msg: '' },
      cropEd: { open: false, scope: 'movie', movieId: 0, code: '', prefix: '', samples: [], sampleIdx: 0, x0: 0.54, x1: 1, rot: 0, imgW: 0, imgH: 0, cropCardSrc: '', busy: false, ok: null, msg: '' },
      net: { loading: false, err: '', catalog: null, health: null, loaded: false, recheckSite: '' },
      routesCfg: { loading: false, err: '', ok: '', data: null, loaded: false, type: '', draft: {}, saving: false, drag: null },
      siteCfg: { loading: false, loaded: false, err: '', ok: '', configs: {}, sites: [], site: 'javdb', cookie: '', testCode: '', saving: false, testing: false, testResult: null, updated_at: null },
      thumbVer: loadThumbVer(),
      scrapeJobs: [], jobCounts: { running: 0, queued: 0, hold: 0, dup: 0, done: 0, fail: 0 }, jobTotal: 0,
      jobQuota: 0, jobWindow: 0,
      attRetryBusy: false, samplesRetry: { running: false, total: 0, done: 0, added: 0 }, samplesRetryTimer: null,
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
    fpFields() { return FP_FIELDS.map(k => ({ k, label: FIELD_CN[k] || k })); },
    cropWinStyle() { const ed = this.cropEd; return { left: (ed.x0 * 100) + '%', width: ((ed.x1 - ed.x0) * 100) + '%' }; },
    cropMaskLStyle() { return { left: '0', width: (this.cropEd.x0 * 100) + '%' }; },
    cropMaskRStyle() { return { left: (this.cropEd.x1 * 100) + '%', right: '0' }; },
    cropSample() { return this.cropEd.samples[this.cropEd.sampleIdx] || null; },
    cropRatioText() { return (this.cropEd.x1 - this.cropEd.x0).toFixed(2); },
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
    jobsActive() { return this.scrapeJobs.filter(j => j.status === 'running' || j.status === 'queued' || j.status === 'hold' || j.status === 'dup'); },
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
    this.loadViews();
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
      if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) { e.preventDefault(); this.togglePalette(); return; }
      if (this.palette.open) {
        if (e.key === 'Escape') this.closePalette();
        return;
      }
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
    toggleTheme() {
      this.theme = this.theme === 'night' ? 'day' : 'night';
      if (this.theme === 'night') document.documentElement.setAttribute('data-theme', 'night');
      else document.documentElement.removeAttribute('data-theme');
      localStorage.setItem('ml-theme', this.theme);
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
      if (s === 'scrape' || s === 'settings' || s === 'pool' || s === 'collections' || s === 'stats') return [];
      return ['tags', 'facets'];
    },
    clearAdv(k) {
      const f = this.filters;
      const keys = k === 'all' ? ['minRate', 'maxRate', 'yearFrom', 'yearTo', 'minDur', 'maxDur', 'noPoster', 'noMeta'] : [k];
      keys.forEach(key => { f[key] = (key === 'noPoster' || key === 'noMeta') ? false : (key === 'minRate' || key === 'maxRate' ? 0 : ''); });
      this.reload();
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
    setSection(s) { this.flushMeta(false); this.section = s; this.actorReturn = null; const miss = this.metaParts(s).filter(k => !this.metaLoaded[k]); if (miss.length) this.loadMeta(miss); if (s === 'tags') this.facetTab = 'tags'; if (s === 'actors') { this.actorPage = 1; this.actorDetail = null; this.actorInfoEdit = null; } if (s === 'library') this.reload(); if (s === 'settings') this.loadSettings(); if (s === 'pool') { this.loadPool(true); this.loadSubs(); } if (s === 'collections') { this.closeCollection(); this.loadCollections(); } if (s === 'stats') this.loadDashboard(); },
    gotoSettings(tab) { this.settingsTab = tab || 'scrape'; this.closeModal(); this.setSection('settings'); this.enterSettingsTab(); },
    // ===== 保存视图（P0-3）=====
    async loadViews() {
      try { this.views = await api('/api/views'); } catch (e) { /* 静默：视图是增强件，拉不到不阻塞主界面 */ }
    },
    async saveCurrentView() {
      const name = (window.prompt('视图名称（同名覆盖）：') || '').trim();
      if (!name) return;
      try {
        await apiPost('/api/views', { name, state: JSON.stringify({ filters: this.filters }) });
        await this.loadViews();
        this.showToast('视图已保存：' + name);
      } catch (e) { this.showToast(e.message); }
    },
    applyView(v) {
      try {
        const st = JSON.parse(v.state);
        if (st && st.filters) this.filters = Object.assign({}, this.filters, st.filters);
        if (this.section !== 'library') this.setSection('library');
        else this.reload();
      } catch (e) { this.showToast('视图数据损坏：' + v.name); }
    },
    async deleteView(v) {
      try { await apiDel('/api/views/' + v.id); await this.loadViews(); } catch (e) { this.showToast(e.message); }
    },
    // ===== Ctrl+K 命令面板（P0-4）=====
    togglePalette() { this.palette.open ? this.closePalette() : this.openPalette(); },
    openPalette() {
      this.palette.open = true; this.palette.q = '';
      this.palette.movies = []; this.palette.actors = []; this.palette.tags = [];
      this.$nextTick(() => { const el = this.$refs.paletteInput; if (el) el.focus(); });
    },
    closePalette() { this.palette.open = false; clearTimeout(this.palette.timer); },
    paletteSearch() {
      clearTimeout(this.palette.timer);
      this.palette.timer = setTimeout(async () => {
        const q = this.palette.q.trim();
        if (!q) { this.palette.movies = []; this.palette.actors = []; this.palette.tags = []; return; }
        try {
          const r = await api('/api/quicksearch?q=' + encodeURIComponent(q));
          this.palette.movies = r.movies || []; this.palette.actors = r.actors || []; this.palette.tags = r.tags || [];
        } catch (e) { /* 输入中瞬时失败不打扰 */ }
      }, 250);
    },
    async paletteGoMovie(id) {
      this.closePalette();
      try {
        const m = await api('/api/movies/' + id);
        if (this.section !== 'library') this.section = 'library';
        this.openDetail(m);
      } catch (e) { this.showToast(e.message); }
    },
    paletteGoActor(name) { this.closePalette(); this.filterByActor(name); },
    paletteGoTag(name) {
      this.closePalette();
      this.filters.tags = [name];
      if (this.section !== 'library') this.setSection('library');
      else this.reload();
    },
    setSettingsTab(tab) { this.settingsTab = tab; this.scrapeCfg.msg = ''; this.cropCfg.msg = ''; this.net.err = ''; this.routesCfg.err = ''; this.routesCfg.ok = ''; this.siteCfg.err = ''; this.siteCfg.ok = ''; this.enterSettingsTab(); },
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
        const r = await apiPost(`/api/movies/${id}/locks`, { fields: next });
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
        const r = await apiPost('/api/movies/restore', { dir, ids });
        await Promise.all([this.loadMovies(true), this.loadMeta()]);
        this.batch.sel = [];
        this.showToast('已恢复 ' + r.restored + ' 部' + (r.skipped ? '（跳过 ' + r.skipped + '）' : ''));
      } catch (e) { this.showToast(e.message); }
    },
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
    clearFilters() {
      this.filters = { q: '', tags: [], series: '', cast: '', label: '', company: '', minRate: 0, maxRate: 0, yearFrom: '', yearTo: '', minDur: '', maxDur: '', noPoster: false, noMeta: false, sort: this.filters.sort };
      this.reload();
    },
    openDetail(m) {
      this.detail = m;
      // P3-4 观看打点：详情抽屉打开即算「看过」，最久没看排序的数据源；失败不打扰
      if (m && m.id) apiPost(`/api/movies/${m.id}/viewed`).catch(() => {});
    },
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
            saved = await apiPost('/api/movies', body);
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
              saved = await apiPut('/api/movies/' + e.data.duplicateId, body);
              updatedExisting = true;
            } else throw e;
          }
        } else {
          saved = await apiPut('/api/movies/' + this.modal.editId, body);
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
            const sr = await apiPost(`/api/movies/${saved.id}/scrape-samples`, { urls: this.scrape.sampleUrls }, 180000);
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
        const r = await apiPost('/api/movies/batch-delete', { ids });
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
        const r = await apiDel('/api/movies/' + m.id);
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
        const deleted = await apiDel('/api/attachments/' + a.id);
        const list = this.detail.attachments;
        list.splice(list.indexOf(a), 1);
        if (!list.length) this.lightbox.open = false;
        else this.lightbox.index = Math.min(this.lightbox.index, list.length - 1);
        this.showToast('已删除该剧照', '撤销', async () => {
          try {
            await apiPost('/api/attachments/restore', deleted);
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
      apiPost(`/api/movies/${this.detail.id}/attachments/reorder`, list.map(a => a.id))
        .then(() => this.refreshMovie(this.detail.id))
        .catch(e => { this.showToast(e.message); this.refreshMovie(this.detail.id); });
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
      const t = String(text || '');
      let kind = '';
      if (action) kind = 'err';
      else if (/失败|错误|异常|无法|不能/.test(t)) kind = 'err';
      else if (/^请|^暂无|^没有|限流|冷却|不支持|不参与|一次只/.test(t)) kind = 'warn';
      else if (/^已|成功/.test(t)) kind = 'ok';
      this.toast = { text, kind, actionText, action: action ? () => { this.toast = null; action(); } : null };
      this.toastTimer = setTimeout(() => { this.toast = null; }, ms);
    }
  }
});

app.mount('#app');