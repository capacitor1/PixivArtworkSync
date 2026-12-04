/**
 * PAS 实时通道客户端。
 *
 * 协议（全部小端序）：
 *   [PktLength: u32][CmdId: u16][Codec: u8][Payload]
 *   Codec 0 = 明文 JSON，1 = Deflate（raw）压缩的 JSON。
 *
 * 请求体是纯二进制明文，例如 logs 请求只发一个 u16 的 take。
 *
 * 浏览器若支持 DecompressionStream('deflate-raw') 则声明能力，服务端才会压缩；
 * 否则服务端始终发明文，保证兼容。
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

const textEncoder = new TextEncoder();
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

export class PasSocket {
  constructor(url) {
    this.url = url;
    this.ws = null;
    this.handlers = new Map();
    this.queue = [];
    this.retry = 0;
    this.closed = false;
    this.ready = false;

    // 优先使用 SharedWorker：页面切换/刷新时连接不重建。
    this.worker = null;
    this.port = null;
  }

  on(cmd, fn) {
    if (!this.handlers.has(cmd)) this.handlers.set(cmd, []);
    this.handlers.get(cmd).push(fn);
    return this;
  }

  connect() {
    this.closed = false;

    if (this.trySharedWorker()) return;

    this.connectDirect();
  }

  /** SharedWorker 不可用（如某些隐私模式）时返回 false，由调用方回退。 */
  trySharedWorker() {
    if (typeof SharedWorker === 'undefined') return false;

    try {
      const worker = new SharedWorker(new URL('./ws-worker.js', import.meta.url), {
        name: 'pas-live',
      });

      this.worker = worker;
      this.port = worker.port;
      this.port.onmessage = ev => this.handleWorkerMessage(ev.data);
      this.port.start();
      this.port.postMessage({ t: 'init', path: this.url });
      return true;
    } catch {
      return false;
    }
  }

  async handleWorkerMessage(msg) {
    if (!msg) return;

    if (msg.t === 'state') {
      const wasReady = this.ready;
      this.ready = !!msg.ready;
      if (this.ready && !wasReady) {
        // 连接就绪：发出 Hello 并冲刷排队的请求。
        this.send(Cmd.Hello, new Uint8Array([supportsDeflate ? 1 : 0]));
        for (const [cmd, body] of this.queue.splice(0)) this.send(cmd, body);
      }
      return;
    }

    if (msg.t === 'frame' && msg.buf) {
      await this.handleFrame(new Uint8Array(msg.buf));
    }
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
      const data = text.length ? JSON.parse(text) : null;
      for (const fn of this.handlers.get(cmd) || []) {
        try { fn(data); } catch (err) { console.error(err); }
      }
    } catch (err) {
      console.error('ws decode failed', err);
    }
  }

  connectDirect() {
    const ws = new WebSocket(this.url);
    ws.binaryType = 'arraybuffer';
    this.ws = ws;

    ws.onopen = () => {
      this.retry = 0;
      this.ready = true;
      this.send(Cmd.Hello, new Uint8Array([supportsDeflate ? 1 : 0]));
      for (const [cmd, body] of this.queue.splice(0)) this.send(cmd, body);
    };

    ws.onmessage = ev => this.handleFrame(new Uint8Array(ev.data));

    ws.onclose = () => {
      this.ready = false;
      if (this.closed) return;
      const delay = Math.min(10000, 500 * Math.pow(1.8, this.retry++));
      setTimeout(() => this.connectDirect(), delay);
    };

    ws.onerror = () => { try { ws.close(); } catch {} };
  }

  send(cmd, payload = new Uint8Array(0)) {
    const frame = buildFrame(cmd, payload);

    if (this.port) {
      if (!this.ready) {
        this.queue.push([cmd, payload]);
        return false;
      }
      this.port.postMessage({ t: 'frame', buf: frame }, [frame.buffer]);
      return true;
    }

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
    // 共享连接由 worker 保活，这里只解除本页面的登记。
    this.closed = true;
    try { this.port?.postMessage({ t: 'bye' }); } catch {}
    try { this.ws?.close(); } catch {}
  }
}

export function liveSocketUrl() {
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  // 页面位于 {base}/...，ws 位于 {base}/ws
  const path = location.pathname.replace(/\/[^/]*$/, '/');
  return `${proto}//${location.host}${path}ws`;
}

/**
 * 全局共享的连接：顶部状态栏与页面主体复用同一个 WebSocket，
 * 避免多条连接、也避免退化成 REST 轮询。
 */
let sharedSocket = null;

export function getSharedSocket() {
  if (!sharedSocket) {
    sharedSocket = new PasSocket(liveSocketUrl());
    sharedSocket.connect();

    // 页面卸载时通知 worker 解除登记（worker 会保活一段时间，覆盖切页空档）。
    window.addEventListener('pagehide', () => {
      try { sharedSocket?.port?.postMessage({ t: 'bye' }); } catch {}
    });
  }
  return sharedSocket;
}

