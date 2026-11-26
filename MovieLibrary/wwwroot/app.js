const { createApp, nextTick } = Vue;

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

async function api(url, options) {
  const res = await fetch(url, options);
  if (!res.ok) {
    let msg = `请求失败 (${res.status})`;
    let data = null;
    try {
      const t = await res.text();
      if (t && t.length < 200) msg = t.replace(/"/g, '');
      data = JSON.parse(t);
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
      movies: [], total: 0, page: 1, pageSize: 25, loading: false,
      meta: { tags: [], years: [], series: [], seriesFacets: [], labelFacets: [], actors: [], tagRules: [], tagGroups: {}, stats: { total: 0, avg: 0, thisYear: 0 } },
      filters: { q: '', tags: [], series: '', cast: '', label: '', minRate: 0, year: '', sort: 'added' },
      section: 'library',
      facetTab: 'tags',
      actorTab: 'active', actorPage: 1, actorPageSize: 30,
      facetFocus: '',
      tagPicker: { open: false, q: '' },
      tagMgr: { open: false, tab: 'tags', sel: [], editing: null, editValue: '', mergeTarget: '', addTag: '', groups: {}, groupBulk: '', busy: false },
      view: localStorage.getItem('mv-view') || 'grid',
      detail: null,
      modal: {
        open: false, mode: 'add', editId: null,
        form: { title: '', year: '', director: '', cast: '', company: '', series: '', originalTitle: '', label: '', source: '', code: '', releaseDate: '', duration: '', rating: 0, tags: [], review: '', comment: '', posterLink: '' },
        poster: '', posterFile: null, posterPreview: ''
      },
      tagInput: '', saving: false,
      scrape: { code: '', busy: false, done: false, found: false, message: '', title: '', sourceUrl: '', sampleCount: 0, wantSamples: true, sampleUrls: [] },
      scrapeCfg: { open: false, baseUrl: '', backend: 'openaver', amaneBaseUrl: 'http://127.0.0.1:18000', amaneToken: '', amaneExe: '', busy: false, ok: null, msg: '' },
      scrapeBackend: 'openaver',
      lightbox: { open: false, index: 0 },
      dragIndex: null, dropIndex: null, hlBusy: false,
      imp: { open: false, busy: false, root: '', items: [], scanned: false, msg: '' },
      toast: null, toastTimer: null, searchTimer: null
    };
  },
  computed: {
    hasFilter() {
      return this.filters.q || this.filters.tags.length || this.filters.series || this.filters.cast || this.filters.label || this.filters.minRate > 0 || this.filters.year;
    },
    facetTitle() {
      return { actors: '演员', tags: '分类', companies: '厂牌' }[this.section] || '';
    },
    groupNameList() {
      return [...new Set(Object.values(this.meta.tagGroups || {}))];
    },
    batchCodes() {
      return [...new Set((this.scrape.batchText || '').split(/[\s,，;；]+/).map(s => s.trim().toUpperCase()).filter(s => s.length >= 2))];
    },
    batchStats() {
      const rs = this.scrape.batchResults || [];
      return { ok: rs.filter(r => r.ok && !r.updated).length, upd: rs.filter(r => r.ok && r.updated).length, fail: rs.filter(r => !r.ok).length };
    },
    groupedTags() {
      const gm = this.meta.tagGroups || {};
      const order = [];
      const map = {};
      for (const t of this.meta.tags) {
        const g = gm[t.name] || '未分组';
        if (!map[g]) { map[g] = []; order.push(g); }
        map[g].push(t);
      }
      order.sort((a, b) => (a === '未分组') - (b === '未分组'));
      return order.map(name => ({ name, tags: map[name] }));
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
    actorCounts() {
      const c = { active: 0, retired: 0, trans: 0 };
      for (const f of this.meta.actors) c[f.cat === 'retired' || f.cat === 'trans' ? f.cat : 'active']++;
      return c;
    },
    actorFiltered() {
      return this.meta.actors.filter(f => this.actorTab === 'active' ? (f.cat !== 'retired' && f.cat !== 'trans') : f.cat === this.actorTab);
    },
    actorTotalPages() {
      return Math.max(1, Math.ceil(this.actorFiltered.length / this.actorPageSize));
    },
    actorPaged() {
      const s = (this.actorPage - 1) * this.actorPageSize;
      return this.actorFiltered.slice(s, s + this.actorPageSize);
    }
  },
  watch: {
    detail(v) { if (!v) this.lightbox.open = false; }
  },
  mounted() {
    this.loadMeta();
    this.loadMovies(true);
    window.addEventListener('keydown', this.onKey);
  },
  beforeUnmount() {
    window.removeEventListener('keydown', this.onKey);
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
      localStorage.setItem('mv-view', v);
    },
    phColor(m) {
      let h = 0;
      const s = m.title + m.id;
      for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) % 360;
      return `linear-gradient(150deg, hsl(${h},42%,34%), hsl(${(h + 40) % 360},48%,20%))`;
    },
    async loadMeta() {
      try { this.meta = await api('/api/meta'); } catch (e) { this.showToast(e.message); }
    },
    buildQuery() {
      const p = new URLSearchParams();
      if (this.filters.q) p.set('q', this.filters.q);
      this.filters.tags.forEach(t => p.append('tag', t));
      if (this.filters.series) p.set('series', this.filters.series);
      if (this.filters.cast) p.set('cast', this.filters.cast);
      if (this.filters.label) p.set('label', this.filters.label);
      if (this.filters.minRate > 0) p.set('minRate', this.filters.minRate);
      if (this.filters.year) p.set('year', this.filters.year);
      p.set('sort', this.filters.sort);
      p.set('page', this.page);
      p.set('pageSize', this.pageSize);
      return p.toString();
    },
    async loadMovies(reset) {
      if (this.loading) return;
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
    reload() { this.loadMovies(true); },
    onSearch() {
      if (this.section !== 'library') this.section = 'library';
      clearTimeout(this.searchTimer);
      this.searchTimer = setTimeout(() => this.reload(), 300);
    },
    setSection(s) { this.section = s; if (s === 'tags') this.facetTab = 'tags'; if (s === 'actors') this.actorPage = 1; },
    pickFacet(name) {
      this.filters.cast = name;
      this.section = 'library';
      this.reload();
    },
    pickLabelFacet(name) {
      this.filters.label = name;
      this.section = 'library';
      this.reload();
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
      this.detail = null;
      this.filters.cast = name;
      this.section = 'library';
      this.reload();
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
      if (!confirm(`撤销规则「${source}」？今后导入遇到它将不再自动替换。`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/rule/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source }) });
        await this.loadMeta();
        this.tagMgr.groups = Object.assign({}, this.meta.tagGroups || {});
        this.showToast('已撤销规则');
      } catch (e) {
        this.showToast(e.message);
      }
      this.tagMgr.busy = false;
    },
    openTagMgr() { this.tagMgr = { open: true, tab: 'tags', sel: [], editing: null, editValue: '', mergeTarget: '', addTag: '', groups: Object.assign({}, this.meta.tagGroups || {}), groupBulk: '', busy: false }; },
    async saveTagGroup(tags, grp) {
      grp = (grp || '').trim();
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/group', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags, grp }) });
        tags.forEach(t => { if (grp) this.tagMgr.groups[t] = grp; else delete this.tagMgr.groups[t]; });
        await this.loadMeta();
        this.showToast(grp ? `已设组「${grp}」` : '已取消分组');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    toggleTagSel(t) {
      const i = this.tagMgr.sel.indexOf(t);
      if (i >= 0) this.tagMgr.sel.splice(i, 1); else this.tagMgr.sel.push(t);
    },
    startRename(t) { this.tagMgr.editing = t.name; this.tagMgr.editValue = t.name; },
    async commitRename(src) {
      const target = this.tagMgr.editValue;
      if (!target || target === src) { this.tagMgr.editing = null; return; }
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/rename', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ source: src, target }) });
        this.tagMgr.editing = null;
        this.tagMgr.sel = this.tagMgr.sel.map(x => x === src ? target : x);
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已改名：${src} → ${target}`);
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async mergeTags() {
      const target = this.tagMgr.mergeTarget || this.tagMgr.sel[0];
      if (!confirm(`将 ${this.tagMgr.sel.length} 个标签合并为「${target}」？`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/merge', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sources: this.tagMgr.sel, target }) });
        this.tagMgr.sel = []; this.tagMgr.mergeTarget = '';
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast(`已合并到「${target}」`);
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async deleteTags(tags) {
      if (!confirm(`删除标签：${tags.join('、')}？（今后导入将自动丢弃同名标签）`)) return;
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/delete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tags }) });
        this.tagMgr.sel = this.tagMgr.sel.filter(x => !tags.includes(x));
        await Promise.all([this.loadMeta(), this.reload()]);
        this.showToast('已删除');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    async addNewTag() {
      this.tagMgr.busy = true;
      try {
        await api('/api/tags/add', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ tag: this.tagMgr.addTag }) });
        this.tagMgr.addTag = '';
        await this.loadMeta();
        this.showToast('已添加到标签页');
      } catch (e) { this.showToast(e.message); }
      this.tagMgr.busy = false;
    },
    pickTagPicker(t) {
      if (t === '') { this.filters.tags = []; this.reload(); this.tagPicker.open = false; return; }
      this.toggleTag(t);
    },
    clearFilters() {
      this.filters = { q: '', tags: [], series: '', cast: '', label: '', minRate: 0, year: '', sort: this.filters.sort };
      this.reload();
    },
    openDetail(m) { this.detail = m; },
    blankForm() {
      return { title: '', year: '', director: '', cast: '', company: '', series: '', originalTitle: '', label: '', source: '', code: '', releaseDate: '', duration: '', rating: 0, tags: [], review: '', comment: '', posterLink: '' };
    },
    openAdd() {
      this.modal = { open: true, mode: 'add', editId: null, form: this.blankForm(), poster: '', posterFile: null, posterPreview: '' };
      this.tagInput = '';
      this.resetScrape('');
      nextTick(() => this.$refs.titleInput?.focus());
    },
    openScrape() {
      this.modal = { open: true, mode: 'scrape', editId: null, form: this.blankForm(), poster: '', posterFile: null, posterPreview: '' };
      this.tagInput = '';
      this.resetScrape('');
      this.refreshScrapeBackend();
      nextTick(() => this.$refs.scrapeInput?.focus());
    },
    async refreshScrapeBackend() {
      try { const r = await api('/api/scrape/config'); this.scrapeBackend = r.backend || 'openaver'; } catch (e) { }
    },
    openEdit(m) {
      this.modal = {
        open: true, mode: 'edit', editId: m.id,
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
            const sr = await api(`/api/movies/${saved.id}/scrape-samples`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ urls: this.scrape.sampleUrls }) });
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
    async removeMovie(m) {
      try {
        const deleted = await api('/api/movies/' + m.id, { method: 'DELETE' });
        this.movies = this.movies.filter(x => x.id !== m.id);
        this.total = Math.max(0, this.total - 1);
        if (this.detail?.id === m.id) this.detail = null;
        this.loadMeta();
        this.showToast(`已删除《${m.title}》`, '撤销', async () => {
          try {
            await api('/api/movies/restore', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(deleted) });
            this.showToast(`已恢复《${m.title}》`);
            await Promise.all([this.reload(), this.loadMeta()]);
          } catch (e) { this.showToast(e.message); }
        }, 6000);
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
    openImport() {
      this.imp = { open: true, busy: false, root: this.imp.root || '', items: [], scanned: false, msg: '' };
    },
    async scanImport() {
      if (this.imp.busy || !this.imp.root) return;
      this.imp.busy = true;
      this.imp.scanned = false;
      this.imp.items = [];
      try {
        const r = await api('/api/import/scan', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ root: this.imp.root }) });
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
        this.imp.open = false;
        await Promise.all([this.reload(), this.loadMeta()]);
        const extra = r.errors && r.errors.length ? `，${r.errors.length} 个失败` : '';
        this.showToast(`已导入 ${r.done} 部作品${extra}`);
      } catch (e) {
        this.showToast(e.message);
      } finally {
        this.imp.busy = false;
      }
    },
    resetScrape(code) {
      this.scrape = { code: code || '', busy: false, done: false, found: false, message: '', title: '', sourceUrl: '', sampleCount: 0, wantSamples: true, sampleUrls: [], batchMode: false, batchText: '', batchBusy: false, batchStop: false, batchResults: [], batchDone: 0 };
    },
    async openScrapeConfig() {
      this.scrapeCfg = { open: true, baseUrl: '', backend: 'openaver', amaneBaseUrl: 'http://127.0.0.1:18000', amaneToken: '', amaneExe: '', busy: false, ok: null, msg: '' };
      try {
        const r = await api('/api/scrape/config');
        this.scrapeCfg.baseUrl = r.baseUrl || '';
        this.scrapeCfg.backend = r.backend || 'openaver';
        this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl || 'http://127.0.0.1:18000';
        this.scrapeCfg.amaneToken = r.amaneToken || '';
        this.scrapeCfg.amaneExe = r.amaneExe || '';
      } catch (e) { this.scrapeCfg.msg = e.message; this.scrapeCfg.ok = false; }
    },
    async saveScrapeConfig() {
      if (this.scrapeCfg.busy) return;
      this.scrapeCfg.busy = true;
      this.scrapeCfg.msg = '';
      try {
        const r = await api('/api/scrape/config', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ baseUrl: this.scrapeCfg.baseUrl, backend: this.scrapeCfg.backend, amaneBaseUrl: this.scrapeCfg.amaneBaseUrl, amaneToken: this.scrapeCfg.amaneToken, amaneExe: this.scrapeCfg.amaneExe }) });
        this.scrapeCfg.ok = r.ok;
        this.scrapeCfg.msg = r.message;
        this.scrapeCfg.baseUrl = r.baseUrl;
        this.scrapeCfg.backend = r.backend;
        this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl;
        this.scrapeBackend = r.backend || 'openaver';
        if (r.ok) setTimeout(() => { this.scrapeCfg.open = false; }, 700);
      } catch (e) {
        this.scrapeCfg.ok = false;
        this.scrapeCfg.msg = e.message;
      } finally {
        this.scrapeCfg.busy = false;
      }
    },
    async runBatch() {
      if (this.scrape.batchBusy || !this.batchCodes.length) return;
      this.scrape.batchBusy = true;
      this.scrape.batchStop = false;
      this.scrape.batchResults = [];
      this.scrape.batchDone = 0;
      for (const code of this.batchCodes) {
        if (this.scrape.batchStop) break;
        let r;
        try {
          r = await api('/api/scrape/auto', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code }) });
        } catch (e) {
          r = { ok: false, code, title: '', message: e.message, samples: 0, updated: false };
        }
        this.scrape.batchResults.push(r);
        this.scrape.batchDone++;
      }
      this.scrape.batchBusy = false;
      await Promise.all([this.reload(), this.loadMeta()]);
      const s = this.batchStats;
      this.showToast(`批量刮削完成：成功 ${s.ok} · 更新 ${s.upd} · 失败 ${s.fail}${this.scrape.batchStop ? '（已停止）' : ''}`, null, null, 6000);
    },
    async doScrape() {
      if (this.scrape.busy || !this.scrape.code) return;
      this.scrape.busy = true;
      this.scrape.done = false;
      this.scrape.found = false;
      try {
        const r = await api('/api/scrape/openaver/lookup?code=' + encodeURIComponent(this.scrape.code));
        this.scrape.done = true;
        this.scrape.found = !!r.found;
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