// 演员墙与演员详情：分类/分页/别名折叠/资料编辑与字段锁/单演员刮削/头像上传
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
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
