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
    try { const t = await res.text(); if (t && t.length < 200) msg = t.replace(/"/g, ''); } catch {}
    throw new Error(msg);
  }
  const text = await res.text();
  return text ? JSON.parse(text) : null;
}

const app = createApp({
  components: { StarDisplay, StarInput },
  data() {
    return {
      movies: [], total: 0, page: 1, pageSize: 48, loading: false,
      meta: { tags: [], years: [], series: [], stats: { total: 0, avg: 0, thisYear: 0 } },
      filters: { q: '', tag: '', series: '', minRate: 0, year: '', sort: 'added' },
      view: localStorage.getItem('mv-view') || 'grid',
      detail: null,
      modal: {
        open: false, mode: 'add', editId: null,
        form: { title: '', year: '', director: '', cast: '', company: '', series: '', rating: 0, tags: [], review: '', posterLink: '' },
        poster: '', posterFile: null, posterPreview: ''
      },
      tagInput: '', saving: false,
      lightbox: { open: false, index: 0 },
      dragIndex: null, dropIndex: null, hlBusy: false,
      toast: null, toastTimer: null, searchTimer: null, observer: null
    };
  },
  computed: {
    hasFilter() {
      return this.filters.q || this.filters.tag || this.filters.series || this.filters.minRate > 0 || this.filters.year;
    },
    suggestedTags() {
      return this.meta.tags.map(t => t.name).filter(t => !this.modal.form.tags.includes(t)).slice(0, 8);
    },
    currentAttachment() {
      return (this.detail && this.detail.attachments[this.lightbox.index]) || null;
    }
  },
  watch: {
    detail(v) { if (!v) this.lightbox.open = false; }
  },
  mounted() {
    this.loadMeta();
    this.loadMovies(true);
    this.observer = new IntersectionObserver(entries => {
      if (entries[0].isIntersecting && !this.loading && this.movies.length < this.total) this.loadMovies(false);
    }, { rootMargin: '400px' });
    this.observer.observe(document.getElementById('sentinel'));
    window.addEventListener('keydown', this.onKey);
  },
  beforeUnmount() {
    this.observer?.disconnect();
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
      if (this.filters.tag) p.set('tag', this.filters.tag);
      if (this.filters.series) p.set('series', this.filters.series);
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
      if (reset) { this.page = 1; this.movies = []; this.total = 0; }
      try {
        const data = await api('/api/movies?' + this.buildQuery());
        this.total = data.total;
        this.movies = reset ? data.items : this.movies.concat(data.items);
        this.page++;
      } catch (e) {
        this.showToast(e.message);
      } finally {
        this.loading = false;
      }
    },
    reload() { this.loadMovies(true); },
    onSearch() {
      clearTimeout(this.searchTimer);
      this.searchTimer = setTimeout(() => this.reload(), 300);
    },
    setTag(t) {
      this.filters.tag = this.filters.tag === t ? '' : t;
      this.reload();
    },
    setSeries(s) {
      this.filters.series = this.filters.series === s ? '' : s;
      this.reload();
    },
    clearFilters() {
      this.filters = { q: '', tag: '', series: '', minRate: 0, year: '', sort: this.filters.sort };
      this.reload();
    },
    openDetail(m) { this.detail = m; },
    blankForm() {
      return { title: '', year: '', director: '', cast: '', company: '', series: '', rating: 0, tags: [], review: '', posterLink: '' };
    },
    openAdd() {
      this.modal = { open: true, mode: 'add', editId: null, form: this.blankForm(), poster: '', posterFile: null, posterPreview: '' };
      this.tagInput = '';
      nextTick(() => this.$refs.titleInput?.focus());
    },
    openEdit(m) {
      this.modal = {
        open: true, mode: 'edit', editId: m.id,
        form: {
          title: m.title, year: m.year ? String(m.year) : '', director: m.director,
          cast: m.cast, company: m.company, series: m.series,
          rating: m.rating, tags: [...m.tags],
          review: m.review, posterLink: m.poster.startsWith('/posters/') ? '' : m.poster
        },
        poster: m.poster, posterFile: null, posterPreview: m.thumb || m.poster
      };
      this.tagInput = '';
      this.detail = null;
      nextTick(() => this.$refs.titleInput?.focus());
    },
    closeModal() { if (!this.saving) this.modal.open = false; },
    addTag() {
      const t = this.tagInput.trim().replace(/,+$/, '');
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
        rating: f.rating,
        review: f.review,
        tags: f.tags,
        poster: this.modal.poster
      };
      try {
        let saved;
        if (this.modal.mode === 'add') {
          saved = await api('/api/movies', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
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
        this.modal.open = false;
        this.showToast(this.modal.mode === 'add' ? `已收录《${saved.title}》` : `已保存《${saved.title}》`);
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
        this.showToast('已删除该精彩瞬间', '撤销', async () => {
          try {
            await api('/api/attachments/restore', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(deleted) });
            await this.refreshMovie(movieId);
            this.showToast('已恢复该精彩瞬间');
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
          this.showToast(`已添加 ${n} 个精彩瞬间`);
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
    showToast(text, actionText, action, ms = 3500) {
      clearTimeout(this.toastTimer);
      this.toast = { text, actionText, action: action ? () => { this.toast = null; action(); } : null };
      this.toastTimer = setTimeout(() => { this.toast = null; }, ms);
    }
  }
});

app.mount('#app');