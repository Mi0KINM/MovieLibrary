// 共享常量与无状态组件：从 app.js 抽出，index.html 在 app.js 之前加载
// （app.js 曾是 2600+ 行的单根组件，改任何一处都要在整个文件里找上下文）

// 图片走一年强缓存，只有「原地覆盖同名文件」的全局重生成需要破缓存，版本号持久化以免每次启动全量重下
function loadThumbVer() { try { return Number(localStorage.getItem('mlThumbVer')) || 0; } catch (e) { return 0; } }
function saveThumbVer(v) { try { localStorage.setItem('mlThumbVer', String(v)); } catch (e) { } }

// 网络检测（只读）：sidecar /v1/sources 与 /v1/sources/health 的枚举值 → 中文文案
const NET_CT = { censored: '有码', uncensored: '无码', fc2: 'FC2', chinese: '国产', amateur: '素人', western: '欧美', hentai: '动画' };
const FIELD_CN = { title: '标题', plot: '简介', actors: '演员', directors: '导演', tags: '标签', series: '系列', release: '发行日', studio: '片商', publisher: '出版', label: '厂牌', runtime: '时长', rating: '评分', poster: '封面', thumb: '封套', trailer: '预告', extrafanart: '剧照', number: '番号', original_title: '原题' };
const EK_CN = { not_found: '查无此号', route_disabled: '路由禁用', timeout: '超时', rate_limited: '限速', parse: '解析失败', network: '网络错误', unknown: '未知' };
// 可配置字段级源优先级的字段集（FIELD_CN 的子集，与 sidecar MetadataField 对齐）
const FP_FIELDS = ['title', 'actors', 'release', 'series', 'studio', 'publisher', 'tags', 'plot', 'runtime'];
const NET_REASON = {
  cloudflare_challenge: 'Cloudflare 人机验证', cloudflare_blocked: 'Cloudflare 拦截', geo_restricted: '地域限制',
  ip_banned: 'IP 被封', age_verification: '需年龄验证', timeout: '超时', network: '网络错误', rate_limited: '限流',
  server_error: '服务器错误', http_error: 'HTTP 错误', api_error: '接口错误', empty_response: '空响应',
  not_found: '查无此文', no_usable_metadata: '无可用元数据', parse_error: '解析失败',
  crawler_unavailable: '爬虫不可用', unexpected: '未知错误'
};
const NET_SKIP = {
  missing_credential: '缺凭据', unknown_source: '源未启用', no_http_upstream: '非 HTTP 源',
  undeclared: '未声明探测地址', no_url: '无探测地址'
};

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
