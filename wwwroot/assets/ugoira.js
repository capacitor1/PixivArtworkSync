/**
 * 动图（ugoira）播放器。
 *
 * 后端只保存原始 zip 与 metadata，前端负责：
 *   1. 下载 zip；
 *   2. 用 assets/zip.js 解压出各帧；
 *   3. 按 metadata.frames 的顺序与 delay 逐帧绘制到 canvas。
 *
 * 这个模块同时服务两处场景：
 *   - 作品详情页的完整查看器（fit: 'contain'，保持原始比例）；
 *   - 作品列表 / 瀑布流的封面缩略图（fit: 'cover'，裁剪填满容器）。
 *
 * 解压结果按 zip 地址共享缓存：切换视图或重新渲染时不会重复下载、重复解压。
 * 播放只在元素进入视口且页面可见时进行，离开即暂停。
 */

import { readZip, mimeOf } from './zip.js';

const IMAGE_RE = /\.(jpe?g|png|webp|gif)$/i;

/** 同时缓存多少个 zip 的解压结果（每个约几 MB，8 个足够覆盖一屏）。 */
const ZIP_CACHE_MAX = 8;

/**
 * zipUrl -> { frames, images, decoded }
 *   frames:  [{ delay }]              仅有帧时长（位图解码后即释放 blob URL）
 *   images:  Promise<(Image|null)[]>   已解码的帧
 *   decoded: boolean                   是否已完成解码（可安全淘汰）
 */
const zipCache = new Map();

/** 同一 zip 的并发请求去重：zipUrl -> Promise<entry> */
const pending = new Map();

/** 页面可见性：所有播放器共享一个监听，避免上百个缩略图各挂一个。 */
let pageVisible = !document.hidden;
let visibilityBound = false;
const visibilityListeners = new Set();

function bindVisibility() {
  if (visibilityBound) return;
  visibilityBound = true;
  document.addEventListener('visibilitychange', () => {
    pageVisible = !document.hidden;
    for (const fn of visibilityListeners) fn(pageVisible);
  });
}

/** 默认没有 metadata 时，按文件名自然序播放 zip 内的所有图片。 */
function framesFromZip(files) {
  return [...files.keys()]
    .filter(name => IMAGE_RE.test(name))
    .sort((a, b) => a.localeCompare(b, undefined, { numeric: true }))
    .map(file => ({ file, delayMs: 100 }));
}

function normalizeFrames(frames) {
  return (frames || [])
    .map(f => ({
      file: f?.file,
      // 后端字段是 delayMs；兼容旧数据的 delay。
      delay: Math.max(20, Number(f?.delayMs ?? f?.delay ?? 100) || 100),
    }))
    .filter(f => !!f.file);
}

function decodeImage(url) {
  return new Promise(resolve => {
    const img = new Image();
    img.decoding = 'async';
    img.onload = () => resolve(img);
    img.onerror = () => resolve(null);
    img.src = url;
  });
}

/** 超出上限时淘汰最久未使用且已解码完成的条目。 */
function trimCache() {
  if (zipCache.size <= ZIP_CACHE_MAX) return;
  for (const [key, entry] of zipCache) {
    if (zipCache.size <= ZIP_CACHE_MAX) break;
    if (!entry.decoded) continue;
    zipCache.delete(key);
  }
}

async function decodeInto(url, frameMeta) {
  const res = await fetch(url);
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const files = await readZip(await res.arrayBuffer());

  const list = frameMeta.length ? frameMeta : framesFromZip(files);
  const urls = [];
  const frames = [];

  for (const frame of list) {
    const bytes = files.get(frame.file);
    if (!bytes) continue;
    const blob = new Blob([bytes], { type: mimeOf(frame.file) });
    urls.push(URL.createObjectURL(blob));
    frames.push({ delay: frame.delay });
  }

  if (!frames.length) throw new Error('zip 中未找到可用的帧');

  // 并行解码；首帧就绪后即可开始播放，其余帧继续在后台解。
  // 解码完成后释放 blob URL：Image 已持有解码后的位图，不再需要原始字节。
  const images = Promise.all(urls.map(decodeImage)).then(list => {
    for (const u of urls) {
      try { URL.revokeObjectURL(u); } catch { }
    }
    return list;
  });

  const entry = { frames, images, decoded: false };
  images.then(() => { entry.decoded = true; }).catch(() => { entry.decoded = true; });
  return entry;
}

async function loadFrames(zipUrl, frameMeta) {
  const cached = zipCache.get(zipUrl);
  if (cached) {
    // 命中即提到末尾（LRU）。
    zipCache.delete(zipUrl);
    zipCache.set(zipUrl, cached);
    return cached;
  }

  // 同一个 zip 的并发请求合并成一次。
  let task = pending.get(zipUrl);
  if (!task) {
    task = decodeInto(zipUrl, frameMeta)
      .then(entry => {
        zipCache.set(zipUrl, entry);
        trimCache();
        return entry;
      })
      .finally(() => pending.delete(zipUrl));
    pending.set(zipUrl, task);
  }

  return task;
}

export class UgoiraPlayer {
  /**
   * @param {HTMLElement} host 容器（需要能容纳绝对定位的加载层）
   * @param {object} opts
   * @param {string} opts.zipUrl 原始 zip 地址
   * @param {Array}  [opts.frames] metadata.frames（缺省时按 zip 内图片顺序播放）
   * @param {number} [opts.width]  兜底宽度
   * @param {number} [opts.height] 兜底高度
   * @param {'contain'|'cover'} [opts.fit='contain']
   * @param {boolean} [opts.lazy=false] 进入视口后才加载 zip（列表缩略图场景）
   * @param {string} [opts.loadingText]
   * @param {string} [opts.errorText]
   */
  constructor(host, opts = {}) {
    this.host = host;
    this.zipUrl = opts.zipUrl;
    this.frameMeta = normalizeFrames(opts.frames);
    this.nativeW = opts.width || 0;
    this.nativeH = opts.height || 0;
    this.fit = opts.fit === 'cover' ? 'cover' : 'contain';
    this.lazy = !!opts.lazy;
    this.loadingText = opts.loadingText ?? '加载中…';
    this.errorText = opts.errorText ?? '加载失败';

    this.destroyed = false;
    this.started = false;
    this.initStarted = false;
    this.visible = !this.lazy;
    this.index = 0;
    this.timer = null;
    this.images = [];
    this.frames = [];
    this.entry = null;

    this.canvas = document.createElement('canvas');
    this.canvas.className = 'ugoira-canvas' + (this.fit === 'cover' ? ' cover' : '');
    this.host.append(this.canvas);

    this.status = document.createElement('div');
    this.status.className = 'ugoira-status';
    // 懒加载的缩略图在进入视口前不显示加载文案，避免整屏都是占位文字。
    this.status.textContent = this.lazy ? '' : this.loadingText;
    this.host.append(this.status);

    bindVisibility();
    this.onVisibility = visible => {
      if (!visible) this.stopTimer();
      else this.schedule();
    };
    visibilityListeners.add(this.onVisibility);

    this.observeVisibility();
    this.observeResize();
    if (!this.lazy) this.init();
  }

  observeVisibility() {
    if (!('IntersectionObserver' in window)) {
      this.visible = true;
      this.init();
      return;
    }

    this.io = new IntersectionObserver(entries => {
      for (const entry of entries) this.visible = entry.isIntersecting;
      if (!this.visible) { this.stopTimer(); return; }

      // 懒加载：首次进入视口时才拉取 zip。
      if (this.lazy && !this.initStarted) { this.init(); return; }
      this.schedule();
    }, { rootMargin: '200px' });

    this.io.observe(this.canvas);
  }

  observeResize() {
    if (this.fit !== 'cover' || !('ResizeObserver' in window)) return;
    this.ro = new ResizeObserver(() => {
      if (!this.started) return;
      this.resize();
      this.draw(this.index);
    });
    this.ro.observe(this.host);
  }

  async init() {
    if (this.initStarted || this.destroyed) return;
    this.initStarted = true;
    if (!this.status.textContent) this.status.textContent = this.loadingText;

    try {
      const entry = await loadFrames(this.zipUrl, this.frameMeta);
      if (this.destroyed) { trimCache(); return; }

      this.entry = entry;

      const images = await entry.images;
      if (this.destroyed) return;

      const first = images.find(img => img && img.naturalWidth);
      if (!first) throw new Error('无法解码帧');

      if (!this.nativeW) this.nativeW = first.naturalWidth || 720;
      if (!this.nativeH) this.nativeH = first.naturalHeight || 720;

      this.images = images;
      this.frames = entry.frames;
      this.status.remove();

      this.resize();
      this.draw(0);
      this.index = 1 % Math.max(1, this.images.length);
      this.started = true;
      this.schedule();
    } catch (err) {
      if (this.destroyed) return;
      this.status.classList.add('failed');
      this.status.textContent = `${this.errorText}：${err?.message || err}`;
    }
  }

  /** 根据 fit 模式确定 canvas 位图尺寸。 */
  resize() {
    if (this.fit === 'cover') {
      const dpr = window.devicePixelRatio || 1;
      const w = Math.max(1, Math.round(this.host.clientWidth * dpr));
      const h = Math.max(1, Math.round(this.host.clientHeight * dpr));
      if (this.canvas.width !== w || this.canvas.height !== h) {
        this.canvas.width = w;
        this.canvas.height = h;
      }
      return;
    }

    // contain：位图用原始尺寸，交给 CSS 的 max-width / max-height 等比缩放。
    const w = this.nativeW || 720;
    const h = this.nativeH || 720;
    if (this.canvas.width !== w || this.canvas.height !== h) {
      this.canvas.width = w;
      this.canvas.height = h;
    }
  }

  draw(index) {
    if (this.destroyed || !this.started) return;

    const canvas = this.canvas;
    const ctx = canvas.getContext('2d');
    const img = this.images[index] || this.images[0];
    if (!img || !img.naturalWidth) return;

    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.clearRect(0, 0, canvas.width, canvas.height);

    if (this.fit === 'cover') {
      // 等比放大到填满容器后居中裁切（等价于 object-fit: cover）。
      const scale = Math.max(canvas.width / img.naturalWidth, canvas.height / img.naturalHeight);
      const w = img.naturalWidth * scale;
      const h = img.naturalHeight * scale;
      ctx.drawImage(img, (canvas.width - w) / 2, (canvas.height - h) / 2, w, h);
    } else {
      ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
    }
  }

  schedule() {
    this.stopTimer();
    if (this.destroyed || !this.started || !this.visible || !pageVisible) return;
    const delay = this.frames?.[this.index]?.delay || 100;
    this.timer = setTimeout(() => {
      this.timer = null;
      if (this.destroyed || !this.visible || !pageVisible) return;
      this.draw(this.index);
      this.index = (this.index + 1) % this.images.length;
      this.schedule();
    }, delay);
  }

  stopTimer() {
    if (this.timer) {
      clearTimeout(this.timer);
      this.timer = null;
    }
  }

  destroy() {
    if (this.destroyed) return;
    this.destroyed = true;
    this.stopTimer();
    this.io?.disconnect();
    this.ro?.disconnect();
    visibilityListeners.delete(this.onVisibility);

    // 位图与 blob URL 由共享缓存管理，这里只解除引用。
    this.entry = null;
    this.images = [];
    this.frames = [];
    this.canvas.remove();
    this.status.remove();
  }
}

/** 在 host 内播放动图并返回播放器；重新渲染前必须调用 player.destroy()。 */
export function mountUgoira(host, opts) {
  return new UgoiraPlayer(host, opts);
}
