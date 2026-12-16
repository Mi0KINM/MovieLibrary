// 标签·系列·复合标签管理器：选择/重命名/合并/删除/恢复/分组与拖拽排序/工作队列
// 从 app.js 根组件 methods 抽出的 Vue mixin：方法合并进同一个实例，this 与调用方语义完全不变。
// 只搬方法——data/computed/watch 仍留在 app.js，不把响应式状态也打散。
window.MlTagsMixin = {
  methods: {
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
        if (!confirm(`解除规则「${source}」？今后导入遇到它将不再自动替换。`)) return;
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/tags/rule/delete', { source });
          await this.loadMeta();
          this.showToast('已解除规则');
        } catch (e) {
          this.showToast(e.message);
        }
        this.tagMgr.busy = false;
      },
      async delSeriesRule(source) {
        if (!confirm(`解除系列规则「${source}」？今后导入遇到它将不再自动映射为新名。`)) return;
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/series/rule/delete', { source });
          await this.loadMeta();
          this.showToast('已解除系列规则');
        } catch (e) {
          this.showToast(e.message);
        }
        this.tagMgr.busy = false;
      },
      openTagMgr() {
        this.flushMeta(false);
        this.tagsView = 'manage';
        this.tagMgr.tab = 'tags';
        this.tagMgr.sel = [];
        this.deletedMgr.sel = [];
        this.workRel = { comps: [], rules: [], groups: [] };
        this.workDel = { restore: [], purge: [] };
        this.mgrQ = '';
        this.tagMgr.qRename = null;
        this.tagMgr.qMerge = [];
        this.tagMgr.qDelete = [];
        this.tagMgr.qGroup = [];
        this.seriesMgr.sel = [];
        this.seriesMgr.qRename = null;
        this.seriesMgr.qDelete = [];
        this.seriesMgr.editValue = '';
        this.compMgr.sel = [];
        this.compMgr.qRename = null;
        this.compMgr.qDelete = [];
        this.compMgr.editValue = '';
        this.compCreate = { members: [], name: '' };
        this.workKind = 'tag';
      },
      async saveTagGroup(tags, grp) {
        grp = (grp || '').trim();
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/tags/group', { tags, grp });
          this.tagMgr.qGroup = this.tagMgr.qGroup.filter(t => !tags.includes(t));
          await this.loadMeta();
          this.showToast(grp ? `已设组「${grp}」` : '已取消分组');
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      },
      // 标签/系列/复合/已删除四套管理器的「点选」与「拖起」逐字相同，只差状态对象与 kind。
      // 收进 selToggle / mgrDragStart 两个共享实现；保留下面这些具名薄壳是因为 index.html
      // 模板直接按名字调用，而且具名才好 grep——生成式命名会让模板里的名字在源码里搜不到。
      // （deleteTags/deleteSeries/deleteComps 看着也像，但返回值约定、payload 键名 tags/names、
      //   以及 deleteComps 还要顺手清 compCreate.members 都不同，合并要靠开关参数区分反而更难读，故不动）
      selToggle(stateKey, t) {
        const sel = this[stateKey].sel;
        const i = sel.indexOf(t);
        if (i >= 0) sel.splice(i, 1); else sel.push(t);
      },
      mgrDragStart(e, stateKey, kind, name) {
        const mgr = this[stateKey];
        const names = mgr.sel.includes(name) ? mgr.sel.slice() : [name];
        e.dataTransfer.setData('text/plain', JSON.stringify({ kind, names }));
        e.dataTransfer.effectAllowed = 'copyMove';
      },
      toggleTagSel(t) { this.selToggle('tagMgr', t); },
      onTagDragStart(e, name) { this.mgrDragStart(e, 'tagMgr', 'tag', name); },
      workDrop(e, zone) {
        e.preventDefault();
        let p = null;
        try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
        if (!p || (p.kind !== 'tag' && p.kind !== 'series' && p.kind !== 'comp') || !Array.isArray(p.names)) return;
        this.workEnqueue(zone, p.kind, p.names.filter(n => typeof n === 'string'));
      },
      workClick(zone) {
        const ts = this.tagMgr.sel.length, ss = this.seriesMgr.sel.length, cs = this.compMgr.sel.length;
        if (zone === 'comp') {
          if (ss) { this.showToast('系列不参与复合标签'); return; }
          if (!ts && !cs) return;
          this.workEnqueue('comp', 'tag', [...this.tagMgr.sel, ...this.compMgr.sel]);
          return;
        }
        if ((ts && ss) || (ts && cs) || (ss && cs)) { this.showToast('一次只勾选一类：标签、系列或复合'); return; }
        const kind = ts ? 'tag' : cs ? 'comp' : 'series';
        const sel = ts ? this.tagMgr.sel : cs ? this.compMgr.sel : this.seriesMgr.sel;
        if (!sel.length) return;
        this.workEnqueue(zone, kind, sel.slice());
      },
      switchWorkKind(k) {
        if (this.workKind === k) return;
        const mgrs = { tag: this.tagMgr, series: this.seriesMgr, comp: this.compMgr };
        const had = Object.entries(mgrs).some(([key, m]) => key !== k && !!(m.qRename || (m.qDelete || []).length || (m.qMerge || []).length || (m.qGroup || []).length));
        for (const [key, m] of Object.entries(mgrs)) {
          if (key === k) continue;
          m.qRename = null; m.qDelete = []; m.editValue = '';
          if (m.qMerge) m.qMerge = [];
          if (m.qGroup) m.qGroup = [];
          if ('mergeTarget' in m) m.mergeTarget = '';
          if ('groupBulk' in m) m.groupBulk = '';
        }
        this.workKind = k;
        if (had) this.showToast(`已切换到${{ tag: '标签', series: '系列', comp: '复合' }[k]}操作，其他队列已清空`);
      },
      workEnqueue(zone, kind, names) {
        if (!names.length) return;
        if (zone === 'comp') {
          if (kind === 'series') { this.showToast('系列不参与复合标签'); return; }
          this.compCreate.members = [...new Set([...this.compCreate.members, ...names])];
          this.tagMgr.sel = this.tagMgr.sel.filter(t => !names.includes(t));
          this.compMgr.sel = this.compMgr.sel.filter(t => !names.includes(t));
          return;
        }
        if ((zone === 'merge' || zone === 'group') && kind !== 'tag') {
          this.showToast(kind === 'series' ? '系列不支持合并/分组，请用改名或删除' : '复合标签不支持合并/分组');
          return;
        }
        this.switchWorkKind(kind);
        const m = kind === 'tag' ? this.tagMgr : kind === 'comp' ? this.compMgr : this.seriesMgr;
        if (zone === 'rename') { m.qRename = names[0]; m.editValue = names[0]; }
        else if (zone === 'merge') m.qMerge = [...new Set([...m.qMerge, ...names])];
        else if (zone === 'delete') m.qDelete = [...new Set([...m.qDelete, ...names])];
        else if (zone === 'group') m.qGroup = [...new Set([...m.qGroup, ...names])];
        m.sel = m.sel.filter(t => !names.includes(t));
      },
      workUnqueue(zone, name) {
        if (zone === 'comp') { this.compCreate.members = this.compCreate.members.filter(t => t !== name); return; }
        const m = this.wm;
        if (zone === 'rename') m.qRename = null;
        else if (zone === 'merge') m.qMerge = m.qMerge.filter(t => t !== name);
        else if (zone === 'delete') m.qDelete = m.qDelete.filter(t => t !== name);
        else if (zone === 'group') m.qGroup = m.qGroup.filter(t => t !== name);
      },
      onRuleDragStart(e, source, series) {
        e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'rule', source, series }));
        e.dataTransfer.effectAllowed = 'move';
      },
      onDeletedDragStart(e, name) { this.mgrDragStart(e, 'deletedMgr', 'deleted', name); },
      readDrag(e) {
        e.preventDefault();
        let p = null;
        try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
        return p;
      },
      dropRelease(e, zone) {
        const p = this.readDrag(e);
        if (!p) return;
        if (zone === 'comps') {
          if (p.kind !== 'comp') { this.showToast('解除复合请拖入复合标签'); return; }
          this.workRel.comps = [...new Set([...this.workRel.comps, ...p.names])];
          this.compMgr.sel = this.compMgr.sel.filter(x => !p.names.includes(x));
        } else if (zone === 'rules') {
          if (p.kind !== 'rule') { this.showToast('解除规则请拖入规则行'); return; }
          const key = (p.series ? 'S:' : 'T:') + p.source;
          if (!this.workRel.rules.some(r => r.key === key)) {
            this.workRel.rules.push({ key, source: p.source, series: !!p.series, label: (p.series ? '系列 · ' : '标签 · ') + p.source });
          }
        } else if (zone === 'groups') {
          if (p.kind !== 'group') { this.showToast('解除分组请拖入分组行'); return; }
          if (p.name === '未分组') { this.showToast('「未分组」不能解除'); return; }
          this.workRel.groups = [...new Set([...this.workRel.groups, p.name])];
        }
      },
      dropDeleted(e, zone) {
        const p = this.readDrag(e);
        if (!p || p.kind !== 'deleted') { this.showToast('请拖入已删除标签'); return; }
        this.workDel[zone] = [...new Set([...this.workDel[zone], ...p.names])];
        this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !p.names.includes(x));
      },
      releaseClick(zone) {
        if (zone === 'comps') {
          if (!this.compMgr.sel.length) return;
          this.workRel.comps = [...new Set([...this.workRel.comps, ...this.compMgr.sel])];
          this.compMgr.sel = [];
          return;
        }
        if (!this.deletedMgr.sel.length) return;
        this.workDel[zone] = [...new Set([...this.workDel[zone], ...this.deletedMgr.sel])];
        this.deletedMgr.sel = [];
      },
      unqueueRelease(zone, key) {
        if (zone === 'rules') { this.workRel.rules = this.workRel.rules.filter(r => r.key !== key); return; }
        this.workRel[zone] = this.workRel[zone].filter(x => x !== key);
      },
      unqueueDeleted(zone, name) {
        this.workDel[zone] = this.workDel[zone].filter(x => x !== name);
      },
      releaseGroupTags() {
        const gm = this.meta.tagGroups || {};
        const set = new Set(this.workRel.groups);
        return Object.keys(gm).filter(t => set.has(gm[t]));
      },
      delWorkRefs(list) {
        const m = {};
        (this.meta.deletedTags || []).forEach(t => { m[t.name] = t.count || 0; });
        return list.reduce((s, n) => s + (m[n] || 0), 0);
      },
      async commitRelease(zone) {
        if (zone === 'comps') {
          const list = this.workRel.comps.slice();
          if (await this.deleteComps(list)) this.workRel.comps = this.workRel.comps.filter(x => !list.includes(x));
        } else if (zone === 'rules') {
          const list = this.workRel.rules.slice();
          if (!list.length) return;
          if (!confirm(`解除 ${list.length} 条规则：${list.map(r => r.label).join('、')}？今后导入不再自动替换，已改过的存量不还原。`)) return;
          this.tagMgr.busy = true;
          try {
            for (const r of list) {
              await apiPost(r.series ? '/api/series/rule/delete' : '/api/tags/rule/delete', { source: r.source });
            }
            this.workRel.rules = this.workRel.rules.filter(x => !list.some(r => r.key === x.key));
            await this.loadMeta();
            this.showToast(`已解除 ${list.length} 条规则`);
          } catch (e) { this.showToast(e.message); }
          this.tagMgr.busy = false;
        } else if (zone === 'groups') {
          const groups = this.workRel.groups.slice();
          const tags = this.releaseGroupTags();
          if (!groups.length) return;
          if (!tags.length) { this.workRel.groups = []; this.showToast('这些分组里没有标签'); return; }
          if (!confirm(`解除分组：${groups.join('、')}？组内 ${tags.length} 个标签将回到「未分组」，标签与影片数据不变。`)) return;
          this.tagMgr.busy = true;
          try {
            await apiPost('/api/tags/group', { tags, grp: '' });
            this.workRel.groups = [];
            await this.loadMeta();
            this.showToast(`已解除 ${groups.length} 个分组`);
          } catch (e) { this.showToast(e.message); }
          this.tagMgr.busy = false;
        }
      },
      async commitDelWork(zone) {
        const names = this.workDel[zone].slice();
        if (!names.length) return;
        const ok = zone === 'restore' ? await this.restoreTags(names) : await this.purgeTags(names);
        if (ok) this.workDel[zone] = this.workDel[zone].filter(x => !names.includes(x));
      },
      groupCount(g) {
        const gm = this.meta.tagGroups || {};
        return this.meta.tags.reduce((s, t) => s + ((gm[t.name] || '未分组') === g ? t.count : 0), 0);
      },
      moveGroup(i, d) {
        const j = i + d;
        if (j < 0 || j >= this.orderedGroupNames.length) return;
        const arr = this.orderedGroupNames.slice();
        [arr[i], arr[j]] = [arr[j], arr[i]];
        this.groupOrder = arr;
        this.persistGroupOrder();
      },
      onGroupDragStart(e, i) {
        e.dataTransfer.setData('text/plain', JSON.stringify({ kind: 'group', i, name: this.orderedGroupNames[i] }));
        e.dataTransfer.effectAllowed = 'copyMove';
      },
      onGroupDrop(e, i) {
        e.preventDefault();
        let p = null;
        try { p = JSON.parse(e.dataTransfer.getData('text/plain')); } catch { p = null; }
        if (!p || p.kind !== 'group' || typeof p.i !== 'number' || p.i === i) return;
        const arr = this.orderedGroupNames.slice();
        const [g] = arr.splice(p.i, 1);
        arr.splice(i, 0, g);
        this.groupOrder = arr;
        this.persistGroupOrder();
      },
      async persistGroupOrder() {
        try {
          await apiPost('/api/tags/group-order', { order: this.groupOrder });
          this.meta.tagGroupOrder = this.groupOrder.slice();
        } catch (e) { this.showToast(e.message); }
      },
      // 三套改名流程也逐字相同，只差状态对象、端点与 toast 文案（系列要多说一句「记入规则」）
      async mgrRename(stateKey, url, src, msg) {
        const mgr = this[stateKey];
        const target = mgr.editValue;
        if (!src || !target || target === src) { mgr.qRename = null; return; }
        mgr.busy = true;
        try {
          await apiPost(url, { source: src, target });
          mgr.qRename = null;
          mgr.sel = mgr.sel.map(x => x === src ? target : x);
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast(msg(src, target));
        } catch (e) { this.showToast(e.message); }
        mgr.busy = false;
      },
      commitRename(src) { return this.mgrRename('tagMgr', '/api/tags/rename', src, (s, t) => `已改名：${s} → ${t}`); },
      async mergeTags() {
        const sources = this.tagMgr.qMerge;
        const target = this.tagMgr.mergeTarget || sources[0];
        if (sources.length < 2 || !target) return;
        if (!confirm(`将 ${sources.length} 个标签合并为「${target}」？`)) return;
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/tags/merge', { sources, target });
          this.tagMgr.qMerge = []; this.tagMgr.mergeTarget = '';
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast(`已合并到「${target}」`);
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      },
      async deleteTags(tags) {
        if (!tags.length) return;
        if (!confirm(`删除标签：${tags.join('、')}？影片上的关联数据保留但不再显示，今后可在「已删除」页恢复。`)) return;
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/tags/delete', { tags });
          this.tagMgr.sel = this.tagMgr.sel.filter(x => !tags.includes(x));
          this.tagMgr.qDelete = this.tagMgr.qDelete.filter(x => !tags.includes(x));
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast('已删除');
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      },
      async restoreTags(names) {
        if (!names.length || this.tagMgr.busy) return false;
        this.tagMgr.busy = true;
        let ok = false;
        try {
          const r = await apiPost('/api/tags/restore', { tags: names });
          ok = true;
          this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !names.includes(x));
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast(r.restored ? `已恢复 ${names.join('、')}` : '已解除删除标记');
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
        return ok;
      },
      async purgeTags(names) {
        if (!names.length || this.tagMgr.busy) return false;
        if (!confirm(`彻底清除：${names.join('、')}？这会真的删掉它们在所有影片上的关联记录，不可撤销。`)) return false;
        this.tagMgr.busy = true;
        let ok = false;
        try {
          const r = await apiPost('/api/tags/purge', { tags: names });
          ok = true;
          this.deletedMgr.sel = this.deletedMgr.sel.filter(x => !names.includes(x));
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast(`已清除 ${r.purged} 个标签的关联数据`);
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
        return ok;
      },
      toggleDeletedSel(name) { this.selToggle('deletedMgr', name); },
      toggleSeriesSel(t) { this.selToggle('seriesMgr', t); },
      onSeriesDragStart(e, name) { this.mgrDragStart(e, 'seriesMgr', 'series', name); },
      commitWorkRename() {
        const q = this.wm.qRename;
        if (this.workKind === 'series') this.commitSeriesRename(q);
        else if (this.workKind === 'comp') this.commitCompRename(q);
        else this.commitRename(q);
      },
      deleteWork() {
        const q = this.wm.qDelete;
        if (this.workKind === 'series') this.deleteSeries(q);
        else if (this.workKind === 'comp') this.deleteComps(q);
        else this.deleteTags(q);
      },
      commitSeriesRename(src) { return this.mgrRename('seriesMgr', '/api/series/rename', src, (s, t) => `已改名并记入规则：${s} → ${t}`); },
      async deleteSeries(list) {
        if (!list.length) return;
        if (!confirm(`删除系列：${list.join('、')}？（仅清空受影响影片的系列字段，不删除影片）`)) return;
        this.seriesMgr.busy = true;
        try {
          await apiPost('/api/series/delete', { tags: list });
          this.seriesMgr.sel = this.seriesMgr.sel.filter(x => !list.includes(x));
          this.seriesMgr.qDelete = this.seriesMgr.qDelete.filter(x => !list.includes(x));
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast('已删除系列');
        } catch (e) { this.showToast(e.message); }
        this.seriesMgr.busy = false;
      },
      toggleCompSel(t) { this.selToggle('compMgr', t); },
      onCompDragStart(e, name) { this.mgrDragStart(e, 'compMgr', 'comp', name); },
      // 长列表分批显示：未展开时只取前 facetLimit 条，展开后返回全量。
      // force 用于「用户已在搜索」的场景——搜索结果本就是用户要找的，不再截断
      facetSlice(list, key, force) {
        if (force || this.facetExpanded[key]) return list;
        return list.length > this.facetLimit ? list.slice(0, this.facetLimit) : list;
      },
      facetHidden(key, list, force) {
        if (force || this.facetExpanded[key]) return 0;
        return list.length > this.facetLimit ? list.length - this.facetLimit : 0;
      },
      toggleFacet(key) { this.facetExpanded[key] = !this.facetExpanded[key]; },
      compLeaves(name) {
        const comps = this.meta.composites || [];
        // 本方法绑在分类页每个复合标签 chip 的 :title 上，渲染路径里被反复调用；
        // 原实现每次都用 comps.find 线性扫描 + 递归，复合标签多时是 O(C^2)。
        // 这里按 meta 对象身份做索引与结果缓存（meta 整体替换时才失效），
        // 缓存挂在实例上而非 data，避免被 Vue 响应式代理。
        if (this._compSrc !== this.meta) {
          this._compSrc = this.meta;
          this._compIdx = new Map(comps.map(c => [c.name, c]));
          this._compCache = new Map();
        }
        const hit = this._compCache.get(name);
        if (hit) return hit;
        const seen = new Set(), out = [];
        const walk = (n, path) => {
          if (path.has(n)) return;
          const c = this._compIdx.get(n);
          if (c) { path.add(n); c.members.forEach(m => walk(m, path)); path.delete(n); }
          else if (!seen.has(n)) { seen.add(n); out.push(n); }
        };
        walk(name, new Set());
        this._compCache.set(name, out);
        return out;
      },
      commitCompRename(src) { return this.mgrRename('compMgr', '/api/composites/rename', src, (s, t) => `已改名：${s} → ${t}`); },
      async deleteComps(list) {
        if (!list.length) return false;
        if (!confirm(`删除复合标签：${list.join('、')}？（仅移除定义，不影响影片；成员被删空的高阶复合会连带删除）`)) return false;
        this.compMgr.busy = true;
        let ok = false;
        try {
          await apiPost('/api/composites/delete', { names: list });
          ok = true;
          this.compMgr.sel = this.compMgr.sel.filter(x => !list.includes(x));
          this.compMgr.qDelete = this.compMgr.qDelete.filter(x => !list.includes(x));
          this.compCreate.members = this.compCreate.members.filter(x => !list.includes(x));
          await Promise.all([this.loadMeta(), this.reload()]);
          this.showToast('已删除复合标签');
        } catch (e) { this.showToast(e.message); }
        this.compMgr.busy = false;
        return ok;
      },
      async createComp() {
        const members = this.compCreate.members;
        const name = this.compCreate.name;
        if (members.length < 2 || !name || this.compMgr.busy) return;
        const comps = this.meta.composites || [];
        const lvl = n => { const c = comps.find(x => x.name === n); return c ? c.level : 1; };
        if (Math.max(...members.map(lvl)) > 2) { this.showToast('暂支持到 3 级：成员最高只能 2 级'); return; }
        this.compMgr.busy = true;
        try {
          const r = await apiPost('/api/composites/add', { name, members });
          this.compCreate = { members: [], name: '' };
          await this.loadMeta();
          this.showToast(`已创建 ${r.level} 级复合「${name}」`);
        } catch (e) { this.showToast(e.message); }
        this.compMgr.busy = false;
      },
      async addNewTag() {
        if (!this.tagMgr.addTag || this.tagMgr.busy) return;
        this.tagMgr.busy = true;
        try {
          await apiPost('/api/tags/add', { tag: this.tagMgr.addTag });
          this.tagMgr.addTag = '';
          await this.loadMeta();
          this.showToast('已添加到标签页');
        } catch (e) { this.showToast(e.message); }
        this.tagMgr.busy = false;
      },
      openTagAdd() {
        this.tagMgr.adding = true;
        this.$nextTick(() => { const i = this.$refs.tagAddInput; if (i) i.focus(); });
      },
      cancelTagAdd() {
        this.tagMgr.addTag = '';
        this.tagMgr.adding = false;
      },
      blurTagAdd() {
        if (!this.tagMgr.adding) return;
        if (this.tagMgr.addTag) this.addNewTag();
        this.tagMgr.adding = false;
      },
      pickTagPicker(t) {
        if (t === '') { this.filters.tags = []; this.reload(); this.tagPicker.open = false; return; }
        this.toggleTag(t);
      },
  }
};
