// P3 体验增强：自定义合集 / 发现漫游 / 批量编辑器 / 统计仪表盘 / 厂牌层级树
window.MlP3Mixin = {
  methods: {
    // ===== P3-3 自定义合集 =====
    async loadCollections() {
      try { const r = await api('/api/collections'); this.colls.list = r.items || []; }
      catch (e) { this.showToast(e.message); }
    },
    async createCollection() {
      const name = (window.prompt('合集名称：') || '').trim();
      if (!name) return;
      try { await apiPost('/api/collections', { name }); await this.loadCollections(); this.showToast('已创建合集：' + name); }
      catch (e) { this.showToast(e.message); }
    },
    async renameCollection(c) {
      const name = (window.prompt('新名称：', c.name) || '').trim();
      if (!name || name === c.name) return;
      try { await apiPut('/api/collections/' + c.id, { name, note: c.note }); await this.loadCollections(); }
      catch (e) { this.showToast(e.message); }
    },
    async deleteCollection(c) {
      if (!confirm(`删除合集「${c.name}」？只删合集本身，影片不受影响。`)) return;
      try {
        await apiDel('/api/collections/' + c.id);
        if (this.colls.current && this.colls.current.id === c.id) this.closeCollection();
        await this.loadCollections();
      } catch (e) { this.showToast(e.message); }
    },
    async openCollection(c) {
      this.colls.busy = true;
      try {
        const r = await api('/api/collections/' + c.id + '/items');
        this.colls.current = { id: c.id, name: r.name, note: r.note };
        this.colls.items = r.items || [];
      } catch (e) { this.showToast(e.message); }
      finally { this.colls.busy = false; }
    },
    closeCollection() { this.colls.current = null; this.colls.items = []; },
    async removeCollItem(m) {
      try {
        await apiDel(`/api/collections/${this.colls.current.id}/items/${m.id}`);
        this.colls.items = this.colls.items.filter(x => x.id !== m.id);
      } catch (e) { this.showToast(e.message); }
    },
    async moveCollItem(i, d) {
      const j = i + d;
      if (j < 0 || j >= this.colls.items.length) return;
      const list = this.colls.items.slice();
      const t = list[i]; list[i] = list[j]; list[j] = t;
      this.colls.items = list;
      try { await apiPost(`/api/collections/${this.colls.current.id}/reorder`, { ids: list.map(m => m.id) }); }
      catch (e) { this.showToast(e.message); this.openCollection(this.colls.current); }
    },
    // 批量模式的「加入合集」：输入名称，不存在则新建
    async batchAddToCollection() {
      const ids = this.batch.sel.slice();
      if (!ids.length) return;
      if (!this.colls.list.length) await this.loadCollections();
      const hint = this.colls.list.map(c => c.name).join(' / ');
      const name = (window.prompt('加入合集（输入名称，不存在则新建）' + (hint ? '：\n已有：' + hint : '：'), this.colls.list.length === 1 ? this.colls.list[0].name : '') || '').trim();
      if (!name) return;
      try {
        let c = this.colls.list.find(x => x.name.toLowerCase() === name.toLowerCase());
        if (!c) { const r = await apiPost('/api/collections', { name }); c = { id: r.id }; await this.loadCollections(); }
        const r2 = await apiPost(`/api/collections/${c.id}/items`, { ids });
        this.batch.sel = [];
        this.showToast(`已加入 ${r2.added} 部到合集「${name}」` + (r2.skipped ? `（跳过重复 ${r2.skipped}）` : ''));
      } catch (e) { this.showToast(e.message); }
    },
    // ===== P3-4 发现 / 随机漫游 =====
    async openDiscover(tab) {
      this.discover.open = true;
      this.discover.tab = tab || 'random';
      await this.loadDiscover();
    },
    async loadDiscover() {
      this.discover.busy = true;
      try {
        const r = await api(`/api/movies?sort=${this.discover.tab}&page=1&pageSize=12`);
        this.discover.items = r.items || [];
      } catch (e) { this.showToast(e.message); }
      finally { this.discover.busy = false; }
    },
    discoverGo(m) { this.discover.open = false; this.openDetail(m); },
    // ===== P3-2 批量编辑器 =====
    openBatchEdit() {
      if (!this.batch.sel.length) return;
      this.bedit = { open: true, useRating: false, rating: 4, clearRating: false, addTags: '', removeTags: '', useSeries: false, series: '', clearSeries: false, busy: false };
    },
    splitTags(s) { return (s || '').split(/[,，、]/).map(x => x.trim()).filter(Boolean); },
    async submitBatchEdit() {
      const b = this.bedit;
      const body = {
        ids: this.batch.sel.slice(),
        setRating: b.useRating ? Number(b.rating) : null,
        clearRating: !!b.clearRating,
        addTags: this.splitTags(b.addTags),
        removeTags: this.splitTags(b.removeTags),
        setSeries: b.useSeries ? b.series.trim() : null,
        clearSeries: !!b.clearSeries
      };
      if (body.setRating === null && !body.clearRating && !body.addTags.length && !body.removeTags.length && !body.setSeries && !body.clearSeries) {
        this.showToast('请至少勾选一项修改'); return;
      }
      b.busy = true;
      try {
        const r = await apiPost('/api/movies/batch-edit', body);
        b.open = false;
        this.batch.sel = [];
        await Promise.all([this.loadMovies(true), this.loadMeta()]);
        this.showToast(`已改动 ${r.changed} / ${r.movies} 部` + (r.changed < r.movies ? '（其余被字段锁跳过或本就一致）' : ''));
      } catch (e) { this.showToast(e.message); }
      finally { b.busy = false; }
    },
    // ===== P3-5 统计仪表盘 =====
    async loadDashboard() {
      this.dash.busy = true; this.dash.err = '';
      try { this.dash.data = await api('/api/stats/dashboard'); }
      catch (e) { this.dash.err = e.message; }
      finally { this.dash.busy = false; }
    },
    barW(v, max) { return Math.max(2, Math.round(100 * (v || 0) / (max || 1))) + '%'; },
    dashMax(list, key) { return Math.max(...(list || []).map(x => x[key || 'count'] || 0), 1); },
    // ===== P3-6 厂牌层级树 =====
    async toggleLabelTree() {
      this.labelTree.on = !this.labelTree.on;
      if (this.labelTree.on && !this.labelTree.items.length) {
        this.labelTree.busy = true;
        try { const r = await api('/api/meta/labeltree'); this.labelTree.items = r.items || []; }
        catch (e) { this.showToast(e.message); }
        finally { this.labelTree.busy = false; }
      }
    },
    ltToggle(company) {
      this.labelTree.open = Object.assign({}, this.labelTree.open, { [company]: !this.labelTree.open[company] });
    },
    ltPickLabel(name) {
      this.filters.label = name; this.filters.company = '';
      this.section = 'library'; this.reload();
    },
    ltPickCompany(name) {
      if (name === '（未知制作商）') return;
      this.filters.company = name; this.filters.label = '';
      this.section = 'library'; this.reload();
    }
  }
};
