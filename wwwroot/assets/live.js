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
  Error: 0x8fff,
};

const textDecoder = new TextDecoder();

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
  }

  on(cmd, fn) {
    if (!this.handlers.has(cmd)) this.handlers.set(cmd, []);
    this.handlers.get(cmd).push(fn);
    return this;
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
      const patch = cmd === Cmd.StatusResponse ? data : null;

      if (cmd === Cmd.StatusResponse) {
        if (!data || typeof data !== 'object' || Array.isArray(data) || Object.keys(data).length === 0) return;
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
    } catch {
      this.scheduleReconnect();
      return;
    }

    this.ws = ws;
    ws.binaryType = 'arraybuffer';

    ws.onopen = () => {
      if (this.ws !== ws) return;
      this.retry = 0;
      this.ready = true;
      this.status = null;
      this.send(Cmd.Hello, new Uint8Array([supportsDeflate ? 1 : 0]));
      for (const [cmd, body] of this.queue.splice(0)) this.send(cmd, body);
    };

    ws.onmessage = ev => {
      if (this.ws !== ws) return;
      const buf = new Uint8Array(ev.data);
      this.chain = this.chain.then(() => this.handleFrame(buf)).catch(err => console.error(err));
    };

    ws.onclose = () => {
      if (this.ws !== ws) return;
      this.ws = null;
      this.ready = false;
      this.status = null;
      if (this.closed) return;
      this.scheduleReconnect();
    };

    ws.onerror = () => {
      if (this.ws !== ws) return;
      try { ws.close(); } catch {}
    };
  }

  scheduleReconnect() {
    if (this.closed) return;
    const delay = Math.min(10000, 500 * Math.pow(1.8, this.retry++));
    setTimeout(() => this.connectDirect(), delay);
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
    const ws = this.ws;
    this.ws = null;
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
  }
  return liveSocket;
}
