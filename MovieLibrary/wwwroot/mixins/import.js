// 番号导入导出：txt 导出、文件夹扫描导入、导入任务续跑与轮询
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
window.MlImportMixin = {
  methods: {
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
          const r = await apiPost('/api/import/scan', { root: this.imp.root }, 180000);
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
          const r = await apiPost('/api/import/run', { root: this.imp.root, folders });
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
        try { await apiPost(`/api/import/jobs/${this.imp.job.id}/cancel`); } catch (e) { this.showToast(e.message); }
      },
      dismissImportJob() {
        this.imp.job = null;
      },
  }
};
