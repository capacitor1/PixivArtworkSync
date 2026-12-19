/**
 * PAS 实时通道客户端（页内直连）。
 *
 * 协议（全部小端序）：
 *   [PktLength: u32][CmdId: u16][Codec: u8][Payload]
 *   Codec 0 = 明文 JSON，1 = Deflate（raw）压缩的 JSON。
 *
 * 请求体是纯二进制明文，例如 logs 请求只发一个 u16 的 take。
 * 状态帧是增量：客户端在本地合并，收到空对象时直接忽略。
 */

export const Cmd = {
  StatusRequest: 0x0001,
  StatusResponse: 0x8001,
  TrafficRequest: 0x0002,
  TrafficResponse: 0x8002,
  LogsRequest: 0x0003,
  LogsResponse: 0x8003,
  ArtworkDaysRequest: 0x0004,
  ArtworkDaysResponse: 0x8004,
  Ping: 0x0005,
  Pong: 0x8005,
  Hello: 0x0006,
  HelloAck: 0x8006,
  // 高频轻量状态：只含实时速度等小字段，体积远小于完整状态帧。
  FastStatusRequest: 0x0007,
  FastStatusResponse: 0x8007,
  Error: 0x8fff,
};

const textDecoder = new TextDecoder();

/** 建立连接的最长等待时间：超过即认为是黑洞连接（SYN 被丢弃、代理挂起等）。 */
const CONNECT_TIMEOUT_MS = 8000;

/**
 * 已连接状态下允许的最长静默时间。
 *
 * 服务端在不变化时**完全不发包**，但轻量状态帧是每 500ms 一拍的：
 * 只要内容有任何变化就会推送，空闲时 activity 等字段保持不变时服务端
 * 会跳过发送，因此不能仅凭「没收到帧」判断掉线。
 * 所以这里用更宽裕的阈值，并且配合下面的主动 Ping 探活。
 */
const STALE_MS = 20000;

/** 主动探活间隔：定期发 Ping，服务端会回 Pong。 */
const PING_INTERVAL_MS = 5000;

const supportsDeflate = (() => {
  try {
    new DecompressionStream('deflate-raw');
    return true;
  } catch {
    return false;
  }
})();

function u16(v) {
  const b = new Uint8Array(2);
  new DataView(b.buffer).setUint16(0, v, true);
  return b;
}

function u32(v) {
  const b = new Uint8Array(4);
  new DataView(b.buffer).setUint32(0, v, true);
  return b;
}

function concat(parts) {
  const len = parts.reduce((n, p) => n + p.length, 0);
  const out = new Uint8Array(len);
  let at = 0;
  for (const p of parts) { out.set(p, at); at += p.length; }
  return out;
}

/** 构造客户端帧：PktLength 覆盖 CmdId 之后的所有字节。 */
function buildFrame(cmdId, payload = new Uint8Array(0)) {
  const body = concat([u16(cmdId), new Uint8Array([0]), payload]);
  return concat([u32(body.length), body]);
}

async function inflateRaw(bytes) {
  const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw'));
  const buf = await new Response(stream).arrayBuffer();
  return new Uint8Array(buf);
}

/** 递归合并状态增量；数组整体替换。 */
function mergePatch(target, patch) {
  for (const [key, value] of Object.entries(patch)) {
    const old = target[key];
    if (
      value && typeof value === 'object' && !Array.isArray(value) &&
      old && typeof old === 'object' && !Array.isArray(old)
    ) {
      mergePatch(old, value);
    } else {
      target[key] = value;
    }
  }
}

export class PasSocket {
  constructor(url) {
    this.url = url;
    this.ws = null;
    this.handlers = new Map();
    this.queue = [];
    this.retry = 0;
    this.closed = false;
    this.ready = false;
    this.status = null;
    this.chain = Promise.resolve();

    /**
     * 连接健康状态：'connecting' | 'online' | 'offline'。
     *
     * 页面顶部的状态灯只看这个值，不再从 status 的 activity 推断——
     * 服务端被掐掉后断开的只是 WebSocket，本地残留的 status 仍然是
     * “idle / 空闲中”，旧逻辑因此会一直显示空闲而看不出掉线。
     */
    this.state = 'connecting';
    this.lastRecvAt = 0;
    this.lastError = null;

    this.connectTimer = null;
    this.pingTimer = null;
    this.healthTimer = null;
    this.reconnectTimer = null;

    /** 状态变化的订阅者：(state, detail) => void */
    this.stateHandlers = [];
  }

  on(cmd, fn) {
    if (!this.handlers.has(cmd)) this.handlers.set(cmd, []);
    this.handlers.get(cmd).push(fn);
    return this;
  }

  /** 订阅连接健康状态的变化（连接中 / 在线 / 离线）。 */
  onState(fn) {
    this.stateHandlers.push(fn);
    try { fn(this.state, { lastError: this.lastError }); } catch { }
    return this;
  }

  setState(state, detail = null) {
    const changed = this.state !== state;
    this.state = state;
    if (detail?.lastError !== undefined) this.lastError = detail.lastError;
    if (!changed) return;
    for (const fn of this.stateHandlers) {
      try { fn(state, { lastError: this.lastError, ...detail }); } catch { }
    }
  }

  connect() {
    this.closed = false;
    this.connectDirect();
  }

  async handleFrame(buf) {
    try {
      if (buf.length < 7) return;
      const view = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
      const cmd = view.getUint16(4, true);
      const codec = buf[6];
      let payload = buf.subarray(7);
      if (codec === 1) payload = await inflateRaw(payload);

      const text = textDecoder.decode(payload);
      let data = text.length ? JSON.parse(text) : null;

      // 两种状态帧都合并进同一个本地状态对象：
      //   StatusResponse     —— 完整状态（含计划泳道），低频；
      //   FastStatusResponse —— 轻量状态（实时速度等），高频。
      // 订阅者始终拿到合并后的完整视图，patch 只含本次变化的字段。
      const isFull = cmd === Cmd.StatusResponse;
      const isFast = cmd === Cmd.FastStatusResponse;
      let patch = null;

      if (isFull || isFast) {
        if (!data || typeof data !== 'object' || Array.isArray(data) || Object.keys(data).length === 0) return;
        patch = data;
        if (this.status) mergePatch(this.status, data);
        else this.status = data;
        data = this.status;
      }

      for (const fn of this.handlers.get(cmd) || []) {
        try { fn(data, patch); } catch (err) { console.error(err); }
      }
    } catch (err) {
      console.error('ws decode failed', err);
    }
  }

  connectDirect() {
    if (this.closed) return;
    if (this.ws && (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING)) return;

    let ws;
    try {
      ws = new WebSocket(this.url);
    } catch (err) {
      this.lastError = err?.message ?? 'new WebSocket failed';
      this.setState('offline', { lastError: this.lastError });
      this.scheduleReconnect();
      return;
    }

    this.ws = ws;
    ws.binaryType = 'arraybuffer';
    this.setState('connecting');

    // 黑洞连接保护：代理把请求挂住时 onopen/onclose 都不会来，
    // 显式超时，主动丢弃并重连，避免状态永远停在“连接中”。
    clearTimeout(this.connectTimer);
    this.connectTimer = setTimeout(() => {
      if (this.ws !== ws || ws.readyState !== WebSocket.CONNECTING) return;
      this.lastError = `连接超时（${Math.round(CONNECT_TIMEOUT_MS / 1000)}s）`;
      this.setState('offline', { lastError: this.lastError });
      try { ws.close(); } catch { }
    }, CONNECT_TIMEOUT_MS);

    ws.onopen = () => {
      if (this.ws !== ws) return;
      clearTimeout(this.connectTimer);
      this.connectTimer = null;
      this.retry = 0;
      this.ready = true;
      this.status = null;
      this.lastRecvAt = Date.now();
      this.lastError = null;
      this.setState('online');
      this.send(Cmd.Hello, new Uint8Array([supportsDeflate ? 1 : 0]));
      for (const [cmd, body] of this.queue.splice(0)) this.send(cmd, body);
      this.startHeartbeat();
    };

    ws.onmessage = ev => {
      if (this.ws !== ws) return;
      this.lastRecvAt = Date.now();
      // 收到任何帧都说明链路是通的（包括服务端“无变化”时跳过的空档）。
      if (this.state !== 'online') this.setState('online');
      const buf = new Uint8Array(ev.data);
      this.chain = this.chain.then(() => this.handleFrame(buf)).catch(err => console.error(err));
    };

    ws.onclose = ev => {
      if (this.ws !== ws) return;
      clearTimeout(this.connectTimer);
      this.connectTimer = null;
      this.stopHeartbeat();
      this.ws = null;
      this.ready = false;
      this.status = null;

      if (this.closed) { this.setState('offline'); return; }

      // 正常关闭（1000/1001）通常意味着服务端下线或重启；
      // 异常码多为代理返回 502/504 后直接断开，两者都要让页面看到“离线”。
      this.lastError = ev?.code === 1000 || ev?.code === 1001
        ? '服务端已关闭连接'
        : (ev?.reason || `连接断开（${ev?.code ?? '?'}）`);
      this.setState('offline', { lastError: this.lastError });
      this.scheduleReconnect();
    };

    ws.onerror = () => {
      if (this.ws !== ws) return;
      this.lastError = this.lastError || '连接失败';
      this.setState('offline', { lastError: this.lastError });
      try { ws.close(); } catch { }
    };
  }

  /** 主动探活 + 静默超时检查。两者都不依赖服务端是否推送内容变化。 */
  startHeartbeat() {
    this.stopHeartbeat();

    this.pingTimer = setInterval(() => {
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) return;
      this.send(Cmd.Ping);
    }, PING_INTERVAL_MS);

    this.healthTimer = setInterval(() => {
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) return;
      if (!this.lastRecvAt) return;
      if (Date.now() - this.lastRecvAt <= STALE_MS) return;

      // 长时间没有任何回包：链路已经死了，但 TCP 还没感知（例如 NAT 超时、
      // 代理静默丢包）。主动关闭，走正常的重连与离线状态。
      this.lastError = '长时间未收到服务端数据';
      this.setState('offline', { lastError: this.lastError });
      try { this.ws.close(); } catch { }
    }, 5000);
  }

  stopHeartbeat() {
    if (this.pingTimer) { clearInterval(this.pingTimer); this.pingTimer = null; }
    if (this.healthTimer) { clearInterval(this.healthTimer); this.healthTimer = null; }
  }

  scheduleReconnect() {
    if (this.closed) return;
    const delay = Math.min(10000, 500 * Math.pow(1.8, this.retry++));
    clearTimeout(this.reconnectTimer);
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      this.connectDirect();
    }, delay);
  }

  /** 立即重试（例如页面重新可见时，不必等退避计时器走完）。 */
  retryNow() {
    if (this.closed) return;
    if (this.state === 'online') return;
    if (this.ws && (this.ws.readyState === WebSocket.OPEN || this.ws.readyState === WebSocket.CONNECTING)) return;
    clearTimeout(this.reconnectTimer);
    this.reconnectTimer = null;
    this.retry = 0;
    this.connectDirect();
  }

  send(cmd, payload = new Uint8Array(0)) {
    const frame = buildFrame(cmd, payload);

    if (this.ws && this.ws.readyState === WebSocket.OPEN) {
      this.ws.send(frame);
      return true;
    }

    this.queue.push([cmd, payload]);
    return false;
  }

  /**
   * 请求状态与计划泳道。
   * @param page 页码（1 起）
   * @param size 每页泳道数；0 表示“显示所有”
   */
  requestStatus(page = 1, size = 20) {
    const body = new Uint8Array(4);
    const view = new DataView(body.buffer);
    view.setUint16(0, page, true);
    view.setUint16(2, size, true);
    return this.send(Cmd.StatusRequest, body);
  }

  requestTraffic() {
    return this.send(Cmd.TrafficRequest);
  }

  /** 只请求轻量状态（实时速度等），用于页面首屏快速渲染。 */
  requestFastStatus() {
    return this.send(Cmd.FastStatusRequest);
  }

  requestLogs(take = 40) {
    return this.send(Cmd.LogsRequest, u16(take));
  }

  requestDays() {
    return this.send(Cmd.ArtworkDaysRequest);
  }

  close() {
    this.closed = true;
    this.ready = false;
    this.status = null;
    this.queue.length = 0;
    this.stopHeartbeat();
    clearTimeout(this.connectTimer);
    clearTimeout(this.reconnectTimer);
    this.connectTimer = null;
    this.reconnectTimer = null;
    const ws = this.ws;
    this.ws = null;
    this.setState('offline');
    try { ws?.close(); } catch {}
  }
}

export function liveSocketUrl() {
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  // 页面位于 {base}/...，ws 位于 {base}/ws
  const path = location.pathname.replace(/\/[^/]*$/, '/');
  return `${proto}//${location.host}${path}ws`;
}

/**
 * 页面级单例连接：顶部状态栏与页面主体复用同一个 WebSocket。
 * 页面切换/关闭时连接随之关闭，不做后台保活。
 */
let liveSocket = null;

export function getLiveSocket() {
  if (!liveSocket) {
    liveSocket = new PasSocket(liveSocketUrl());
    liveSocket.connect();

    window.addEventListener('pagehide', () => liveSocket.close());
    window.addEventListener('pageshow', ev => {
      if (ev.persisted) liveSocket.connect();
    });

    // 移动端切回前台 / 网络恢复时立即重试，不必等退避计时器。
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') liveSocket.retryNow();
    });
    window.addEventListener('online', () => liveSocket.retryNow());
    window.addEventListener('offline', () => {
      liveSocket.setState('offline', { lastError: '网络已断开' });
    });
  }
  return liveSocket;
}
