// 设置页：刮削后端与插件、站点凭证、路由表、网络诊断、封面裁切与缩略图重建、库体检
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
window.MlSettingsMixin = {
  methods: {
      async runCheckup(fix) {
        if (this.cu.busy || this.cu.fixing) return;
        if (fix) this.cu.fixing = true; else this.cu.busy = true;
        this.cu.err = ''; this.cu.fixedMsg = '';
        try {
          // 修复要遍历整个 posters/ 并可能合并重号，万级库下不快，超时放宽到 5 分钟
          const r = await apiPost('/api/maintenance/checkup' + (fix ? '?fix=true' : ''), undefined, fix ? 300000 : 180000);
          this.cu.report = r;
          if (fix && r.applied) {
            this.cu.fixedMsg = `已修复：删除孤儿文件 ${r.applied.orphanFilesDeleted} 个 · 重号合并${r.applied.duplicatesMerged ? '完成' : '无需处理'} · 清空坏头像 ${r.applied.avatarsCleared} 个`;
            await Promise.all([this.reload(), this.loadMeta()]);
          }
        } catch (e) { this.cu.err = e.message; }
        finally { this.cu.busy = false; this.cu.fixing = false; }
      },
      enterSettingsTab() {
        if (this.settingsTab === 'net' && !this.net.loaded && !this.net.loading) this.loadNet(false);
        if (this.settingsTab === 'routes' && !this.routesCfg.loaded && !this.routesCfg.loading) this.loadRoutes();
        if (this.settingsTab === 'scrape' && !this.siteCfg.loaded && !this.siteCfg.loading) this.loadSiteConfig();
        // 体检是只读的，进分页就自动扫一次，省掉「点进来还要再点一下」
        if (this.settingsTab === 'checkup' && !this.cu.report && !this.cu.busy && !this.cu.fixing) this.runCheckup(false);
        // 导出是后台任务：进分页拉一次状态（在跑则自动续上轮询）
        if (this.settingsTab === 'export') this.pollExport();
        if (this.settingsTab === 'backup') this.loadBackupCfg();
        if (this.settingsTab === 'schedule') this.loadSchedCfg();
      },
      // ===== 每日自动备份（P0-2）=====
      async loadBackupCfg() {
        try {
          const r = await api('/api/backup/config');
          this.backupCfg = { enabled: !!r.enabled, keep: r.keep || 10, dir2: r.dir2 || '', last: r.last || '', prebatch: !!r.prebatch, prebatchMin: r.prebatchMin || 20, files: r.files || [], busy: false, msg: '' };
        } catch (e) { this.backupCfg.msg = e.message; }
      },
      async saveBackupCfg() {
        try {
          await apiPut('/api/backup/config', { enabled: this.backupCfg.enabled, keep: Math.min(Math.max(Number(this.backupCfg.keep) || 10, 1), 90), dir2: this.backupCfg.dir2 || '' });
          this.backupCfg.msg = '已保存';
        } catch (e) { this.backupCfg.msg = e.message; }
      },
      async runBackupNow() {
        if (this.backupCfg.busy) return;
        this.backupCfg.busy = true;
        this.backupCfg.msg = '';
        try {
          const r = await apiPost('/api/backup/run', {});
          this.backupCfg.msg = r.ok ? '备份完成：' + r.path : (r.message || '备份失败');
          await this.loadBackupCfg();
          this.backupCfg.msg = r.ok ? '备份完成' : (r.message || '备份失败');
        } catch (e) { this.backupCfg.msg = e.message; }
        finally { this.backupCfg.busy = false; }
      },
      // ===== 每日例程调度器（P1-4）=====
      async loadSchedCfg() {
        try {
          const r = await api('/api/schedule/config');
          this.schedCfg = { enabled: !!r.enabled, time: r.time || '03:00', steps: r.steps || [], radarLimit: r.radarLimit || 60, last: r.last || '', running: !!r.running, log: r.log || [], busy: false, msg: '' };
        } catch (e) { this.schedCfg.msg = e.message; }
      },
      async saveSchedCfg() {
        try {
          await apiPut('/api/schedule/config', { enabled: this.schedCfg.enabled, time: this.schedCfg.time, steps: this.schedCfg.steps, radarLimit: Math.min(Math.max(Number(this.schedCfg.radarLimit) || 60, 1), 300) });
          this.schedCfg.msg = '已保存';
        } catch (e) { this.schedCfg.msg = e.message; }
      },
      toggleSchedStep(s) {
        const i = this.schedCfg.steps.indexOf(s);
        if (i >= 0) this.schedCfg.steps.splice(i, 1); else this.schedCfg.steps.push(s);
        this.saveSchedCfg();
      },
      async runSchedNow() {
        if (this.schedCfg.busy || this.schedCfg.running) return;
        this.schedCfg.busy = true;
        this.schedCfg.msg = '例程运行中…';
        try {
          await apiPost('/api/schedule/run', {}, 600000);
          this.schedCfg.msg = '';
          await this.loadSchedCfg();
          this.schedCfg.msg = '例程完成';
        } catch (e) { this.schedCfg.msg = e.message; }
        finally { this.schedCfg.busy = false; }
      },
      async runExport(kind) {
        if (this.exp.running) return;
        this.exp.err = '';
        try {
          const r = await apiPost('/api/export/start', { dir: this.exp.dir.trim(), kind });
          this.exp.dir = r.dir || this.exp.dir;
          this.exp.running = true;
          this.pollExport();
        } catch (e) { this.exp.err = e.message; }
      },
      async pollExport() {
        clearTimeout(this.exp.timer);
        try {
          const s = await api('/api/export/status');
          this.exp.status = s;
          this.exp.running = s.running;
          if (s.err) this.exp.err = s.err;
          if (s.running) this.exp.timer = setTimeout(() => this.pollExport(), 1000);
        } catch (e) { this.exp.err = e.message; this.exp.running = false; }
      },
      resetScrape(code) {
        this.scrape = { code: code || '', ct: '', busy: false, done: false, found: false, message: '', title: '', sourceUrl: '', sampleCount: 0, wantSamples: true, sampleUrls: [], trace: null };
      },
      async loadSettings() {
        this.scrapeCfg = { amaneBaseUrl: AMANE_BASE, amaneToken: '', amaneExe: '', concurrency: 4, hourlyQuota: 0, backend: 'sidecar', scrapeContentType: '', fp: {}, busy: false, ok: null, msg: '' };
        try {
          const r = await api('/api/scrape/config');
          this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl || AMANE_BASE;
          this.scrapeCfg.amaneToken = r.amaneToken || '';
          this.scrapeCfg.amaneExe = r.amaneExe || '';
          this.scrapeCfg.concurrency = r.concurrency || 4;
          this.scrapeCfg.hourlyQuota = r.hourlyQuota || 0;
          if (r.backend === 'amane' || r.backend === 'sidecar') this.scrapeCfg.backend = r.backend;
          this.scrapeCfg.scrapeContentType = r.scrapeContentType || '';
          try {
            const fp = JSON.parse(r.fieldPriority || '{}');
            const rows = {};
            for (const [k, v] of Object.entries(fp)) rows[k] = Array.isArray(v) ? v.join(',') : '';
            this.scrapeCfg.fp = rows;
          } catch (e) { this.scrapeCfg.fp = {}; }
        } catch (e) { this.scrapeCfg.msg = e.message; this.scrapeCfg.ok = false; }
        this.loadSidecar();
        this.loadSamplesRetry();
        this.cropCfg = { rules: [], busy: false, ok: null, msg: '' };
        try {
          const c = await api('/api/cover-crop');
          this.cropCfg.rules = Object.entries(c.rules || {})
            .map(([prefix, s]) => ({ prefix, w: s.w, x: s.x, rot: s.rot }))
            .sort((a, b) => a.prefix.localeCompare(b.prefix));
        } catch (e) { this.cropCfg.msg = e.message; this.cropCfg.ok = false; }
      },
      tsrc(u) {
        if (!u) return u;
        return this.thumbVer ? u + (u.includes('?') ? '&' : '?') + 'v=' + this.thumbVer : u;
      },
      // 卡片小 cover 按图形比例选缩放模式：竖向/方形图钉高裁左右（与 abp-340 等高），横宽图维持 contain 完整显示。
      // CSS 无法按 naturalWidth/Height 分支，只能在 load 时切类；src 变化（重刮/换封面）会再次触发 load，类随之更新。
      fitPoster(e) {
        const img = e.target;
        img.classList.toggle('fit-tall', img.naturalHeight >= img.naturalWidth && img.naturalWidth > 0);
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
          rules[p] = { w, x, rot: r.rot || 0 };
        }
        this.cropCfg.busy = true;
        this.cropCfg.msg = '';
        try {
          await apiPost('/api/cover-crop', { rules });
          // 进度文案要走中性/成功配色：cropCfg.ok 可能是上一次失败留下的 false
          this.cropCfg.ok = true;
          const n = await this.regenThumbs((d, t) => { this.cropCfg.msg = `小 cover 重生成中 ${d}/${t}`; });
          this.cropCfg.rules = Object.entries(rules).map(([prefix, s]) => ({ prefix, w: s.w, x: s.x, rot: s.rot })).sort((a, b) => a.prefix.localeCompare(b.prefix));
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
        const r = await apiPost('/api/cover-crop/regen');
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
          x0: 0.54, x1: 1, rot: 0, imgW: 0, imgH: 0, cropCardSrc: '', busy: false, ok: null, msg: ''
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
          let best = null, bestLen = -1;
          const codeU = (s.code || '').toUpperCase();
          for (const [p, spec] of Object.entries(this.cropEdRules || {})) {
            if (p.length > bestLen && codeU.startsWith(p)) { best = spec; bestLen = p.length; }
          }
          if (s.cropW != null) {
            w = s.cropW; x = s.cropX;
          } else if (best) { w = best.w; x = best.x; }
          // 旋转同后端口径：单片未设（null/undefined）回落前缀规则，显式 0 覆盖规则
          const rot = s.cropRot != null ? s.cropRot : (best ? best.rot : 0);
          if (w == null) {
            const landscape = img.naturalWidth * 5 >= img.naturalHeight * 6;
            w = landscape ? 0.46 : 1;
          }
          x = Math.min(Math.max(x == null ? 1 - w : x, 0), 1 - w);
          ed.x0 = x; ed.x1 = x + w;
          ed.rot = ((rot || 0) % 360 + 360) % 360;
          this.cropEdSrc = img;
          this.drawCropStage();
          this.renderCropPreview();
        };
        img.onerror = () => { ed.ok = false; ed.msg = '封面图加载失败'; };
        img.src = this.tsrc(s.poster);
      },
      // 舞台画布 = 旋转后的封面栅格：裁切窗口坐标相对旋转后画面，与后端 MakeThumbnail 先旋转后裁切同序
      drawCropStage() {
        const ed = this.cropEd;
        const img = this.cropEdSrc;
        const cv = this.$refs.cropStageCv;
        if (!img || !cv) return;
        const swap = ed.rot === 90 || ed.rot === 270;
        const w = swap ? img.naturalHeight : img.naturalWidth;
        const h = swap ? img.naturalWidth : img.naturalHeight;
        cv.width = w; cv.height = h;
        const c = cv.getContext('2d');
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.clearRect(0, 0, w, h);
        c.translate(w / 2, h / 2);
        c.rotate(ed.rot * Math.PI / 180);
        c.drawImage(img, -img.naturalWidth / 2, -img.naturalHeight / 2);
        ed.imgW = w; ed.imgH = h;
        this.cropEdImg = cv;
      },
      rotateCrop(d) {
        const ed = this.cropEd;
        ed.rot = ((ed.rot + d) % 360 + 360) % 360;
        this.drawCropStage();
        this.renderCropPreview();
      },
      renderCropPreview() {
        const ed = this.cropEd;
        const img = this.cropEdImg;
        if (!img || !ed.imgW) return;
        const fw = Math.max(1, Math.round(ed.imgW * (ed.x1 - ed.x0)));
        const fx = Math.round(ed.imgW * ed.x0);
        // 与后端 MakeThumbnail 同基准：窗口横向（宽>高）钉宽 800、否则钉高 539，只缩放不补白
        let outW, outH;
        if (fw > ed.imgH) { outW = 800; outH = Math.max(1, Math.round(ed.imgH * 800 / fw)); }
        else { outH = 539; outW = Math.max(1, Math.round(fw * 539 / ed.imgH)); }
        // 产出栅格走离屏画布：卡片预览直接用片库同款 <img class="poster"> + fitPoster，显示即所得
        const tc = document.createElement('canvas');
        tc.width = outW; tc.height = outH;
        const t = tc.getContext('2d');
        t.imageSmoothingQuality = 'high';
        t.drawImage(img, fx, 0, fw, ed.imgH, 0, 0, outW, outH);
        ed.cropCardSrc = tc.toDataURL('image/jpeg', 0.85);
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
            const r = await apiPost(`/api/movies/${s.id}/crop`, { x, w, rot: ed.rot });
            const m = this.movies.find(mm => mm.id === s.id);
            // 后端换了新缩略图文件名，就地替换即可，不必再动全局 thumbVer
            if (m) { m.cropX = r.cropX; m.cropW = r.cropW; m.cropRot = r.cropRot; if (r.thumb) m.thumb = r.thumb; }
            if (this.detail && this.detail.id === s.id) { this.detail.cropX = r.cropX; this.detail.cropW = r.cropW; this.detail.cropRot = r.cropRot; if (r.thumb) this.detail.thumb = r.thumb; }
            ed.ok = true;
            ed.msg = '已保存本片裁切并重生成';
          } else {
            if (!ed.prefix) { ed.ok = false; ed.msg = '请填写番号前缀'; ed.busy = false; return; }
            const cur = (await api('/api/cover-crop')).rules || {};
            cur[ed.prefix] = { w, x, rot: ed.rot };
            await apiPost('/api/cover-crop', { rules: cur });
            ed.ok = true;
            const n = await this.regenThumbs((d, t) => { ed.msg = `小 cover 重生成中 ${d}/${t}`; });
            this.cropCfg.rules = Object.entries(cur).map(([prefix, s]) => ({ prefix, w: s.w, x: s.x, rot: s.rot })).sort((a, b) => a.prefix.localeCompare(b.prefix));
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
          const r = await apiPost(`/api/movies/${s.id}/crop`, { x: null, w: null, rot: null });
          const m = this.movies.find(mm => mm.id === s.id);
          if (m) { m.cropX = null; m.cropW = null; m.cropRot = null; if (r.thumb) m.thumb = r.thumb; }
          if (this.detail && this.detail.id === s.id) { this.detail.cropX = null; this.detail.cropW = null; this.detail.cropRot = null; if (r.thumb) this.detail.thumb = r.thumb; }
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
          const fpObj = {};
          for (const f of FP_FIELDS) {
            const s = (this.scrapeCfg.fp[f] || '').trim();
            if (s) fpObj[f] = s.split(/[,，\s]+/).map(x => x.trim().toLowerCase()).filter(Boolean);
          }
          const r = await apiPut('/api/scrape/config', { backend: this.scrapeCfg.backend, amaneBaseUrl: this.scrapeCfg.amaneBaseUrl, amaneToken: this.scrapeCfg.amaneToken, amaneExe: this.scrapeCfg.amaneExe, concurrency: Number(this.scrapeCfg.concurrency) || 4, scrapeContentType: this.scrapeCfg.scrapeContentType || '', hourlyQuota: Math.min(Math.max(Number(this.scrapeCfg.hourlyQuota) || 0, 0), 3600), fieldPriority: JSON.stringify(fpObj) });
          this.scrapeCfg.ok = r.ok;
          this.scrapeCfg.msg = r.message;
          if (r.amaneBaseUrl) this.scrapeCfg.amaneBaseUrl = r.amaneBaseUrl;
          this.scrapeCfg.concurrency = r.concurrency;
          // PUT 各分支响应体不带 hourlyQuota，本地按后端口径钳一遍即可（后端已落库同值）
          this.scrapeCfg.hourlyQuota = Math.min(Math.max(Number(this.scrapeCfg.hourlyQuota) || 0, 0), 3600);
          await this.loadSidecar();
        } catch (e) {
          this.scrapeCfg.ok = false;
          this.scrapeCfg.msg = e.message;
        } finally {
          this.scrapeCfg.busy = false;
        }
      },
      // ===== 缺失剧照补下：批量后台任务 + 单片同步补下 =====
      async loadSamplesRetry() {
        try {
          const s = await api('/api/scrape/samples-retry');
          this.samplesRetry = { running: !!s.running, total: s.total || 0, done: s.done || 0, added: s.added || 0 };
          if (this.samplesRetry.running && !this.samplesRetryTimer)
            this.samplesRetryTimer = setInterval(() => this.loadSamplesRetry(), 2000);
          if (!this.samplesRetry.running && this.samplesRetryTimer) {
            clearInterval(this.samplesRetryTimer);
            this.samplesRetryTimer = null;
          }
        } catch (e) { this.pollErr('剧照补下进度轮询', e); }
      },
      async startSamplesRetry() {
        try {
          const r = await apiPost('/api/scrape/samples-retry');
          if (!r.started && !r.total) { this.showToast('没有缺失剧照的影片'); return; }
          await this.loadSamplesRetry();
          if (r.started) this.showToast(`开始补下 ${r.total} 部影片的缺失剧照`);
        } catch (e) { this.showToast(e.message); }
      },
      async retryMovieSamples() {
        if (!this.detail || this.attRetryBusy) return;
        const id = this.detail.id;
        this.attRetryBusy = true;
        try {
          const r = await apiPost(`/api/movies/${id}/samples-retry`, undefined, 300000);
          this.showToast(r.added > 0 ? `已补下 ${r.added} 张剧照` + (r.remaining ? `，仍缺失 ${r.remaining} 张` : '')
            : (r.remaining ? `未能补下，仍缺失 ${r.remaining} 张（源站不可达或已失效）` : '没有缺失的剧照'));
          // 抽屉与列表行可能共用同一对象，详情重新拉取后把列表行也换掉，徽章与剧照数即时更新
          const fresh = await api('/api/movies/' + id);
          if (this.detail && this.detail.id === id) this.detail = fresh;
          const i = this.movies.findIndex(m => m.id === id);
          if (i >= 0) this.movies[i] = fresh;
        } catch (e) { this.showToast(e.message); }
        finally { this.attRetryBusy = false; }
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
          const r = await apiPost('/api/plugin/sidecar/' + action);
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
          await apiPost('/api/plugin/sidecar/stop');
          const r = await apiPost('/api/plugin/sidecar/start');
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
          await apiPut('/api/plugin/sidecar/autostart', { enable: !!this.sidecar.autoStart });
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
          const r = await apiPut('/api/scrape/routes', { routes: this.routesCfg.draft }, 30000);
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
          const r = await apiPut('/api/scrape/site-config', { site, cookie: this.siteCfg.cookie }, 30000);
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
          const r = await apiPut('/api/scrape/site-config', { site, clear: true }, 30000);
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
          const r = await apiPost('/api/scrape/site-config/test', { site, code: (this.siteCfg.testCode || '').trim() }, 90000);
          this.siteCfg.testResult = r;
        } catch (e) { this.siteCfg.err = e.message; }
        finally { this.siteCfg.testing = false; }
      },
  }
};
