// 全站唯一的 fetch 封装。原先 47 处调用各自手写
// `{ method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(x) }`，
// 漏写 headers 就是静默 415，故收成 apiPost / apiPut / apiDel 三个入口。

// Amane 桌面应用默认地址：设置页可改，这里只是缺省值，别在别处再硬编码一份
const AMANE_BASE = 'http://127.0.0.1:18000';

async function api(url, options, timeoutMs = 60000) {
  let res;
  try {
    res = await fetch(url, { signal: AbortSignal.timeout(timeoutMs), ...options });
  } catch (e) {
    if (e && (e.name === 'TimeoutError' || e.name === 'AbortError')) throw new Error('请求超时，请重试');
    throw e;
  }
  if (!res.ok) {
    let msg = `请求失败 (${res.status})`;
    let data = null;
    try {
      const t = await res.text();
      try { data = JSON.parse(t); } catch {}
      if (data && typeof data.message === 'string' && data.message) msg = data.message;
      else if (t && t.length < 200) msg = t.replace(/"/g, '');
    } catch {}
    const e = new Error(msg);
    e.status = res.status;
    e.data = data;
    throw e;
  }
  const text = await res.text();
  return text ? JSON.parse(text) : null;
}

async function apiJson(method, url, body, timeoutMs) {
  // 无 body 时不带 Content-Type：保持与改写前 `{ method: "POST" }` 完全一致的请求形状
  const withBody = body !== undefined;
  return api(url, {
    method,
    ...(withBody ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {})
  }, timeoutMs);
}
// timeoutMs 传 undefined 即沿用 api() 的 60s 缺省
const apiPost = (url, body, timeoutMs) => apiJson('POST', url, body, timeoutMs);
const apiPut = (url, body, timeoutMs) => apiJson('PUT', url, body, timeoutMs);
const apiDel = (url, timeoutMs) => api(url, { method: 'DELETE' }, timeoutMs);
