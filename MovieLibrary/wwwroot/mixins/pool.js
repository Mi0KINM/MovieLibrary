// 番号池（P1-1）：扩库蓄水层的前端。数据状态 pool 在 app.js data，这里只有方法。
window.MlPoolMixin = {
  methods: {
    poolSrcCn(s) { return { manual: '手动', radar: '雷达', actor: '演员补全', subscribe: '订阅', import: '导入' }[s] || s; },
    poolStatusCn(s) { return { pending: '待入队', queued: '已入队', done: '已入库', dropped: '已放弃' }[s] || s; },
    async loadPool(reset) {
      if (reset) this.pool.items = [];
      try {
        const q = new URLSearchParams();
        if (this.pool.tab) q.set('status', this.pool.tab);
        if (this.pool.q.trim()) q.set('q', this.pool.q.trim());
        q.set('offset', this.pool.items.length);
        const r = await api('/api/pool?' + q.toString());
        this.pool.items = this.pool.items.concat(r.items || []);
        this.pool.counts = r.counts || this.pool.counts;
      } catch (e) { this.showToast(e.message); }
    },
    async poolAdd() {
      const text = this.pool.addText.trim();
      if (!text || this.pool.busy) return;
      this.pool.busy = true;
      try {
        const r = await apiPost('/api/pool/add', { codes: text, source: this.pool.addSource, note: '' });
        this.pool.addText = '';
        this.showToast(`已入池 ${r.added} · 已在库 ${r.inLib} · 池内重复跳过 ${r.dupPool}`);
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.pool.busy = false; }
    },
    async radarScan() {
      if (this.pool.busy) return;
      this.pool.busy = true;
      try {
        const r = await apiPost('/api/radar/scan', {}, 150000);
        this.showToast(r.found ? `扫到 ${r.found} 个 · 新入池 ${r.added} · 已在库 ${r.inLib} · 池内重复 ${r.dupPool}` : (r.message || '没有扫到新番号'));
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.pool.busy = false; }
    },
    async poolEnqueue(ids) {
      if (this.pool.busy) return;
      this.pool.busy = true;
      try {
        const r = await apiPost('/api/pool/enqueue', ids ? { ids } : {});
        this.showToast(r.enqueued ? `已入队 ${r.enqueued} 个番号，由刮削队列按配额消化` : (r.message || '没有可入队的番号'));
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.pool.busy = false; }
    },
    async poolSetStatus(id, status) {
      if (this.pool.busy) return;
      this.pool.busy = true;
      try {
        await apiPost(`/api/pool/${id}/status`, { status });
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.pool.busy = false; }
    },
    async poolDelete(id) {
      try {
        await apiDel('/api/pool/' + id);
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
    },
    async poolClear() {
      if (this.pool.busy) return;
      this.pool.busy = true;
      try {
        const r = await apiPost('/api/pool/clear', {});
        this.showToast('已清空 ' + r.cleared + ' 条终态行');
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.pool.busy = false; }
    },
    async poolGoMovie(movieId) {
      try {
        const m = await api('/api/movies/' + movieId);
        this.section = 'library';
        this.openDetail(m);
      } catch (e) { this.showToast(e.message); }
    },
    // ===== 订阅追新（P1-5）=====
    async loadSubs() {
      try {
        const r = await api('/api/subscriptions');
        this.sub.items = r.items || [];
      } catch (e) { this.showToast(e.message); }
    },
    async subAdd() {
      const name = this.sub.name.trim();
      if (!name || this.sub.busy) return;
      this.sub.busy = true;
      try {
        const r = await apiPost('/api/subscriptions/add', { kind: this.sub.kind, name });
        this.sub.name = '';
        this.showToast(r.existed ? '订阅已存在，已重新启用' : '已添加订阅');
        await this.loadSubs();
      } catch (e) { this.showToast(e.message); }
      finally { this.sub.busy = false; }
    },
    async subToggle(s) {
      try {
        await apiPost(`/api/subscriptions/${s.id}/toggle`, {});
        await this.loadSubs();
      } catch (e) { this.showToast(e.message); }
    },
    async subDel(s) {
      try {
        await apiDel('/api/subscriptions/' + s.id);
        await this.loadSubs();
      } catch (e) { this.showToast(e.message); }
    },
    // id 传了扫单条，不传扫全部启用订阅；扫完刷新池列表（新番号已落 pending）
    async subScan(id) {
      if (this.sub.busy) return;
      this.sub.busy = true;
      try {
        const r = await apiPost('/api/subscriptions/scan', id ? { id } : {}, 300000);
        this.showToast(r.message || '扫描完成');
        await this.loadSubs();
        this.pool.items = [];
        await this.loadPool(true);
      } catch (e) { this.showToast(e.message); }
      finally { this.sub.busy = false; }
    }
  }
};
