// 演员墙与演员详情：分类/分页/别名折叠/资料编辑与字段锁/单演员刮削/头像上传
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
// P2 大库整理五件套：演员合并（P2-1）/ 自动打标规则（P2-3）/ 死号管理（P2-5）/ phash 封面查重（P2-4）
window.MlP2Mixin = {
  methods: {
    async runActorMerge() {
      const am = this.actorMerge;
      if (!this.actorDetail || am.busy) return;
      const to = am.to.trim();
      if (!to) { this.showToast('请输入要合并到的目标演员名'); return; }
      if (!confirm(`把「${this.actorDetail.name}」合并到「${to}」？作品、资料、分类全部转移，今后刮削到旧艺名会自动收敛为目标名。`)) return;
      am.busy = true;
      try {
        const r = await apiPost('/api/actors/merge', { from: this.actorDetail.name, to });
        this.showToast(r.message || '合并完成');
        this.actorMerge = { to: '', busy: false };
        this.closeActorDetail();
        await this.loadMeta();
      } catch (e) { this.showToast(e.message); }
      finally { am.busy = false; }
    },
    async loadAutoRules() {
      try { const r = await api('/api/auto-rules'); this.autoRules.list = (r && r.items) || []; } catch (e) { this.autoRules.msg = e.message; }
    },
    async addAutoRule() {
      const ar = this.autoRules;
      if (ar.busy) return;
      if (!ar.condValue.trim() || !ar.actValue.trim()) { ar.msg = '条件值与动作值都不能为空'; return; }
      ar.busy = true; ar.msg = '';
      try {
        await apiPost('/api/auto-rules', { field: ar.field, condKind: ar.condKind, condValue: ar.condValue.trim(), actValue: ar.actValue.trim() });
        ar.condValue = ''; ar.actValue = '';
        await this.loadAutoRules();
      } catch (e) { ar.msg = e.message; }
      finally { ar.busy = false; }
    },
    async toggleAutoRule(r) {
      try { await apiPost(`/api/auto-rules/${r.id}/toggle`); await this.loadAutoRules(); } catch (e) { this.showToast(e.message); }
    },
    async delAutoRule(r) {
      try { await apiDel('/api/auto-rules/' + r.id); await this.loadAutoRules(); } catch (e) { this.showToast(e.message); }
    },
    async applyAutoRulesAll() {
      const ar = this.autoRules;
      if (ar.busy) return;
      if (!confirm('对全库运行一遍所有启用的自动打标规则？锁定的字段不会被动。')) return;
      ar.busy = true; ar.msg = '';
      try {
        const r = await apiPost('/api/auto-rules/apply-all', undefined, 600000);
        ar.msg = `全库运行完成：改动 ${r.movies} 部影片、共 ${r.changed} 处`;
        await this.loadMeta();
      } catch (e) { ar.msg = e.message; }
      finally { ar.busy = false; }
    },
    async toggleDeadPanel() {
      this.dead.show = !this.dead.show;
      if (this.dead.show && !this.dead.list.length) await this.loadDead();
    },
    async loadDead() {
      const d = this.dead;
      d.busy = true; d.err = '';
      try {
        const r = await api('/api/deadcodes');
        d.list = r.items || []; d.counts = r.counts || null;
      } catch (e) { d.err = e.message; }
      finally { d.busy = false; }
    },
    async deadRetry(codes) {
      const d = this.dead;
      if (d.busy || !codes.length) return;
      d.busy = true;
      try {
        const r = await apiPost('/api/deadcodes/retry', { codes });
        this.showToast(`已重新入队 ${r.enqueued} 个` + (r.skipped ? `，跳过 ${r.skipped} 个（已在库或有在途任务）` : ''));
        await this.loadDead();
      } catch (e) { this.showToast(e.message); }
      finally { d.busy = false; }
    },
    async deadAbandon(codes) {
      const d = this.dead;
      if (d.busy) return;
      if (!confirm(`把 ${codes.length} 个番号标记为放弃？雷达 / 追新 / 手动落池将不再收录它们。`)) return;
      d.busy = true;
      try { await apiPost('/api/deadcodes/abandon', { codes }); await this.loadDead(); } catch (e) { this.showToast(e.message); }
      finally { d.busy = false; }
    },
    async deadRestore(code) {
      try { await apiPost('/api/deadcodes/restore', { codes: [code] }); await this.loadDead(); } catch (e) { this.showToast(e.message); }
    },
    deadExport() { window.location = '/api/deadcodes/export'; },
    async runPhashBackfill() {
      const p = this.phash;
      if (p.busy) return;
      p.busy = true; p.msg = '';
      try {
        const r = await apiPost('/api/phash/backfill');
        if (!r.started) { p.msg = r.message || '任务已在运行或无需补算'; p.busy = false; return; }
        p.msg = `开始补算 ${r.total} 张封面指纹…`;
        this.pollPhash();
      } catch (e) { p.msg = e.message; p.busy = false; }
    },
    async pollPhash() {
      const p = this.phash;
      try {
        const s = await api('/api/phash/status');
        p.status = s;
        if (s.running) { p.msg = `指纹补算中 ${s.done}/${s.total}`; setTimeout(() => this.pollPhash(), 2000); return; }
        p.msg = `指纹补算完成，剩余未算 ${s.missing} 张`;
        p.busy = false;
        if (this.cu.report) await this.runCheckup(false);
      } catch (e) { p.msg = e.message; p.busy = false; }
    },
  }
};

window.MlActorsMixin = {
  methods: {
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
          await apiPost('/api/actors/category', { name: f.name, cat: next === 'active' ? '' : next });
          f.cat = next === 'active' ? '' : next;
        } catch (e) {
          this.showToast(e.message);
        }
      },
      async refreshAvatars() {
        this.avatarLoading = true;
        try {
          const r = await apiPost('/api/actors/refresh-avatars');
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
      async actorFillWorks() {
        if (!this.actorDetail || this.actorFill.busy) return;
        this.actorFill.busy = true;
        try {
          const r = await apiPost('/api/actor-works/scan', { name: this.actorDetail.name }, 200000);
          this.showToast(r.found
            ? `${this.actorDetail.name}：扫到 ${r.found} 部 · 新入池 ${r.added} · 已在库 ${r.inLib} · 池内重复 ${r.dupPool}`
            : (r.message || '没有扫到作品'));
        } catch (e) { this.showToast(e.message); }
        finally { this.actorFill.busy = false; }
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
          const r = await apiPost('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/info', body);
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
          const r = await apiPost('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/locks', { fields: [...cur] });
          this.actorDetail.lockedFields = r.lockedFields;
        } catch (e) { this.showToast(e.message); }
      },
      async actorScrapeRun(amaneId) {
        if (this.actorScrape.busy) return;
        this.actorScrape.busy = true;
        this.actorScrape.msg = '';
        this.actorScrape.showCandidates = false;
        try {
          const r = await apiPost('/api/actors/' + encodeURIComponent(this.actorDetail.name) + '/scrape', { amaneId: amaneId || null });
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
  }
};
