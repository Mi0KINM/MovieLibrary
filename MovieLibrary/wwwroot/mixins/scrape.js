// 刮削任务与多源对比：轮询/提交/重试/暂停/取消、详情重刮、对比回填、批次报告
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
window.MlScrapeMixin = {
  methods: {
      async loadReport() {
        this.reportBusy = true;
        try {
          this.report = await api('/api/scrape/report' + (this.reportDays > 0 ? '?days=' + this.reportDays : ''));
        } catch (e) { this.showToast(e.message); }
        finally { this.reportBusy = false; }
      },
      setReportDays(d) { this.reportDays = d; this.loadReport(); },
      async loadJobs() {
        try {
          const data = await api('/api/scrape/jobs');
          const prevDone = this.jobCounts.done;
          const prevActive = this.jobCounts.running + this.jobCounts.queued;
          this.scrapeJobs = data.items || [];
          this.jobCounts = Object.assign({ running: 0, queued: 0, hold: 0, dup: 0, done: 0, fail: 0 }, data.counts || {});
          this.jobTotal = data.total || 0;
          this.jobQuota = data.quota || 0;
          this.jobWindow = data.windowCount || 0;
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
          const r = await apiPost('/api/scrape/jobs', { codes: list });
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
          const r = await apiPost('/api/scrape/jobs', { codes: [code], force: true });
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
            await apiPut('/api/movies/' + m.id, body);
          }
          const coverRow = rowOf('cover'), stillRow = rowOf('extrafanart');
          if (coverRow || stillRow) {
            // P3-1 落选封面存附件：没被选中的其他封面候选 URL 一并传给后端存成 backdrop
            let extra = null;
            if (coverRow) {
              const cg = this.cmpGroups.find(x => x.key === 'cover');
              const urls = cg.rows.filter(r => r.key !== coverRow.key).flatMap(r => r.urls || []);
              if (urls.length) extra = [...new Set(urls)];
            }
            const r = await apiPost(`/api/movies/${m.id}/merge-media`, { coverUrls: coverRow ? coverRow.urls : null, stillUrls: stillRow ? stillRow.urls : null, replaceStills: !!stillRow, extraCoverUrls: extra }, 300000);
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
        try { await apiPost(`/api/scrape/jobs/${j.id}/retry`); this.loadJobs(); } catch (e) { this.showToast(e.message); }
      },
      async delJob(j) {
        try { await apiDel(`/api/scrape/jobs/${j.id}`); this.loadJobs(); } catch (e) { this.showToast(e.message); }
      },
      async toggleJobsPause() {
        if (this.jobsBusy) return;
        const to = this.jobsPaused ? 'resume' : 'pause';
        this.jobsBusy = true;
        try {
          await apiPost('/api/scrape/jobs/' + to);
          await this.loadJobs();
          this.showToast(this.jobsPaused ? '已暂停：在途任务跑完后不再认领新任务' : '已继续：排队任务开始处理');
        } catch (e) { this.showToast(e.message); }
        finally { this.jobsBusy = false; }
      },
      async cancelJob(j) {
        try { await apiPost(`/api/scrape/jobs/${j.id}/cancel`); this.loadJobs(); } catch (e) { this.showToast(e.message); }
      },
      async toggleJobHold(j) {
        try { await apiPost(`/api/scrape/jobs/${j.id}/hold`); this.loadJobs(); } catch (e) { this.showToast(e.message); }
      },
      async cancelAllJobs() {
        const n = this.jobCounts.running + this.jobCounts.queued + this.jobCounts.hold + this.jobCounts.dup;
        if (!n) return;
        if (!confirm(`取消全部 ${n} 个未完成任务？进行中的会直接中断。`)) return;
        try {
          const r = await apiPost('/api/scrape/jobs/cancel-all');
          this.showToast(`已取消 ${r.cancelled} 个任务`);
          this.loadJobs();
        } catch (e) { this.showToast(e.message); }
      },
      async retryAllJobs() {
        const n = this.jobCounts.fail;
        if (!n) return;
        if (!confirm(`把 ${n} 个失败任务（含已取消）全部重新排队？`)) return;
        try {
          const r = await apiPost('/api/scrape/jobs/retry-all');
          this.showToast(`已重新排队 ${r.requeued} 个任务`);
          this.loadJobs();
        } catch (e) { this.showToast(e.message); }
      },
      async clearJobs(st) {
        const label = st === 'done' ? '已完成' : '失败';
        if (!confirm(`清空全部${label}记录？`)) return;
        try {
          const r = await apiPost('/api/scrape/jobs/clear', { status: st });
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
  }
};
