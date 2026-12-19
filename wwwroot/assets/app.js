/* PAS 前端公共工具。
 * 所有页面都位于 pathBase 的同一层级（/index.html、/artworks、/admin、/artwork.html），
 * 因此使用相对 URL 即可自动适配可配置的子目录（如 /pixiv/）。
 */

import { getLiveSocket, Cmd } from './live.js';

export const api = {
  async get(path) {
    const res = await fetch(path, { credentials: 'same-origin' });
    if (!res.ok) {
      const err = new Error(`HTTP ${res.status}`);
      err.status = res.status;
      try { err.body = await res.json(); } catch { }
      throw err;
    }
    return res.json();
  },
  async send(path, method, body) {
    const res = await fetch(path, {
      method,
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    let data = null;
    try { data = await res.json(); } catch { }
    if (!res.ok) {
      const err = new Error(data?.error || `HTTP ${res.status}`);
      err.status = res.status;
      err.body = data;
      throw err;
    }
    return data;
  },
};

export const fmt = {
  bytes(n) {
    if (!Number.isFinite(n) || n <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let i = 0, v = n;
    while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
    return `${v.toFixed(v >= 100 || i === 0 ? 0 : 1)} ${units[i]}`;
  },
  num(n) { return new Intl.NumberFormat('zh-CN').format(Math.round(n || 0)); },
  speed(n) { return `${fmt.bytes(n)}/s`; },
  time(ms) {
    if (!ms) return '—';
    return new Date(ms).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  },
  dateTime(ms) {
    if (!ms) return '—';
    return new Date(ms).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' });
  },
  dayLabel(dateStr) {
    const d = new Date(dateStr + 'T00:00:00');
    const today = new Date();
    const isToday = d.toDateString() === today.toDateString();
    return isToday ? '今天' : d.toLocaleDateString('zh-CN', { month: 'numeric', day: 'numeric' });
  },
  weekday(dateStr) {
    const names = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];
    return names[new Date(dateStr + 'T00:00:00').getDay()];
  },
  duration(ms) {
    const s = Math.floor((ms || 0) / 1000);
    const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60);
    if (d) return `${d} 天 ${h} 小时`;
    if (h) return `${h} 小时 ${m} 分`;
    if (m) return `${m} 分`;
    return `${s} 秒`;
  },
  relative(ms) {
    const diff = Date.now() - ms;
    if (diff < 60000) return '刚刚';
    if (diff < 3600000) return `${Math.floor(diff / 60000)} 分钟前`;
    if (diff < 86400000) return `${Math.floor(diff / 3600000)} 小时前`;
    return `${Math.floor(diff / 86400000)} 天前`;
  },
  interval(ms) {
    if (!ms) return '—';
    const hours = ms / 3600000;
    if (hours < 48) return `${hours.toFixed(hours < 10 ? 1 : 0)} 小时`;
    return `${(hours / 24).toFixed(1)} 天`;
  },
};

/**
 * 轻量提示条。
 *
 * 注意：showModal() 打开的 <dialog> 位于浏览器 top layer，任何 z-index 都无法盖过它的遮罩；
 * 而且 dialog 内部 position:fixed 的定位基准也会变化。
 * 因此当有对话框打开时，直接把提示条插进该 dialog 的内容区（inline），
 * 确保用户一定看得见。
 */
export function toast(msg) {
  const openDialog = document.querySelector('dialog[open]');

  if (openDialog) {
    let node = openDialog.querySelector('.inline-toast');
    if (!node) {
      node = document.createElement('div');
      node.className = 'inline-toast';
      // 优先放在按钮行之前，若没有则追加到末尾。
      const foot = openDialog.querySelector('.dlg-foot');
      if (foot) openDialog.insertBefore(node, foot);
      else openDialog.appendChild(node);
    }

    node.textContent = msg;
    node.classList.remove('show');
    requestAnimationFrame(() => requestAnimationFrame(() => node.classList.add('show')));

    clearTimeout(node._t);
    node._t = setTimeout(() => node.classList.remove('show'), 2800);
    return;
  }

  let node = document.querySelector('body > .toast');
  if (!node) {
    node = document.createElement('div');
    node.className = 'toast';
    document.body.appendChild(node);
  }

  node.textContent = msg;
  node.classList.remove('show');
  requestAnimationFrame(() => requestAnimationFrame(() => node.classList.add('show')));

  clearTimeout(node._t);
  node._t = setTimeout(() => node.classList.remove('show'), 2600);
}

export function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'class') node.className = v;
    else if (k === 'html') node.innerHTML = v;
    else if (k.startsWith('on') && typeof v === 'function') node.addEventListener(k.slice(2), v);
    else if (v !== null && v !== undefined) node.setAttribute(k, v);
  }
  for (const c of children.flat()) {
    if (c === null || c === undefined) continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

/* ---------------------------------------------------------------- charting */

export function drawSeries(canvas, series, opts = {}) {
  const dpr = window.devicePixelRatio || 1;
  const rect = canvas.getBoundingClientRect();
  const w = Math.max(10, rect.width);
  const h = Math.max(10, rect.height || opts.height || 210);
  canvas.width = w * dpr;
  canvas.height = h * dpr;
  const ctx = canvas.getContext('2d');
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);

  const css = getComputedStyle(document.documentElement);
  const line = css.getPropertyValue('--line').trim() || '#e7e5e4';
  const ink3 = css.getPropertyValue('--ink-3').trim() || '#a8a29e';

  const padL = 54, padR = 12, padT = 12, padB = 26;
  const iw = w - padL - padR;
  const ih = h - padT - padB;

  const all = series.flatMap(s => s.data);
  const max = Math.max(1e-6, ...all.map(v => (Number.isFinite(v) ? v : 0)));
  const niceMax = niceCeil(max);

  ctx.strokeStyle = line;
  ctx.lineWidth = 1;
  ctx.font = '10px ui-monospace, monospace';
  ctx.fillStyle = ink3;
  for (let g = 0; g <= 4; g++) {
    const y = padT + ih * (g / 4);
    ctx.beginPath();
    ctx.moveTo(padL, y);
    ctx.lineTo(padL + iw, y);
    ctx.stroke();
    const value = niceMax * (1 - g / 4);
    const text = opts.formatY ? opts.formatY(value) : String(Math.round(value));
    ctx.fillText(text, 6, y + 3);
  }

  for (const s of series) {
    const data = s.data;
    if (!data.length) continue;
    const n = data.length;
    ctx.beginPath();
    ctx.lineWidth = s.width || 1.8;
    ctx.strokeStyle = s.color;
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    for (let i = 0; i < n; i++) {
      const x = padL + iw * (n === 1 ? 0.5 : i / (n - 1));
      const y = padT + ih * (1 - Math.min(1, data[i] / niceMax));
      i === 0 ? ctx.moveTo(x, y) : ctx.lineTo(x, y);
    }
    ctx.stroke();

    if (s.fill) {
      const lastX = padL + iw * (n === 1 ? 0.5 : 1);
      ctx.lineTo(lastX, padT + ih);
      ctx.lineTo(padL + iw * (n === 1 ? 0.5 : 0), padT + ih);
      ctx.closePath();
      const grad = ctx.createLinearGradient(0, padT, 0, padT + ih);
      grad.addColorStop(0, s.fill);
      grad.addColorStop(1, 'transparent');
      ctx.fillStyle = grad;
      ctx.fill();
    }
  }

  const labels = opts.xLabels || [];
  if (labels.length) {
    ctx.fillStyle = ink3;
    ctx.font = '10px ui-monospace, monospace';
    for (let i = 0; i < labels.length; i++) {
      const x = padL + iw * (labels.length === 1 ? 0.5 : i / (labels.length - 1));
      ctx.fillText(labels[i], Math.min(x, w - padR - 30), h - 7);
    }
  }
}

function niceCeil(v) {
  if (v <= 0) return 1;
  const exp = Math.floor(Math.log10(v));
  const base = Math.pow(10, exp);
  const m = v / base;
  const nice = m <= 1 ? 1 : m <= 2 ? 2 : m <= 2.5 ? 2.5 : m <= 5 ? 5 : 10;
  return nice * base;
}

/* ---------------------------------------------------------------- shared ui */

export function renderTopbar(active) {
  const items = [
    ['index.html', '状态', 'home'],
    ['artworks', '作品', 'artworks'],
    ['admin', '管理', 'admin'],
  ];
  const bar = el('div', { class: 'topbar' },
    el('div', { class: 'topbar-inner' },
      el('a', { class: 'brand', href: 'index.html' },
        el('img', { src: 'favicon.ico', alt: '' }),
        el('span', {}, 'PixivArtworkSync')),
      el('nav', { class: 'nav' },
        items.map(([href, label, key]) =>
          el('a', { href, class: active === key ? 'active' : '' }, label))),
      el('div', { class: 'spacer' }),
      el('div', { class: 'pill' },
        el('span', { class: 'dot', id: 'status-dot' }),
        el('span', { id: 'status-pill' }, '连接中…'))));
  document.body.prepend(bar);

  // 顶部状态栏复用页面级的实时连接，不再单独轮询 REST。
  const sock = getLiveSocket();

  /**
   * 顶栏只表达两件事：
   *   - 连接是否健康（由 socket.state 决定，与业务数据无关）；
   *   - 连接正常时顺带显示同步进度。
   *
   * 关键：服务端被掐掉后，本地残留的 status 仍然是 idle，若直接用 activity
   * 渲染，页面会一直显示“空闲中”，看起来像一切正常。所以 offline 优先。
   */
  let lastStatus = null;

  const renderTopbar = () => {
    const dot = document.getElementById('status-dot');
    const label = document.getElementById('status-pill');
    if (!dot || !label) return;

    if (sock.state === 'offline') {
      dot.className = 'dot warn';
      label.textContent = '连接已断开';
      label.title = sock.lastError || '';
      return;
    }

    if (sock.state === 'connecting') {
      dot.className = 'dot warn';
      label.textContent = '连接中…';
      label.title = '';
      return;
    }

    // 在线：再按业务状态显示。
    const s = lastStatus;
    const map = {
      idle: ['live', '空闲中'],
      syncing: ['busy', '同步中'],
      downloading: ['busy', '下载中'],
    };
    const [cls, text] = s?.activity ? (map[s.activity] || ['live', '空闲中']) : ['live', '空闲中'];
    dot.className = 'dot ' + cls;
    label.textContent = s?.currentAuthor ? `${text} · ${s.currentAuthor}` : text;
    label.title = '';
  };

  const onStatus = s => {
    if (!s) return;
    lastStatus = s;
    renderTopbar();
  };

  sock.on(Cmd.StatusResponse, onStatus);
  sock.on(Cmd.FastStatusResponse, onStatus);
  sock.onState(renderTopbar);

  renderTopbar();
}
