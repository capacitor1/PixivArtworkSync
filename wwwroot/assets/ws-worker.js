/**
 * 共享 WebSocket 宿主（SharedWorker）。
 *
 * 为什么需要它：
 *   本项目是传统的多页结构，每次点击导航浏览器都会销毁旧文档、创建新文档。
 *   如果 WebSocket 建在页面里，每次切页都要断开重连，服务端也会反复握手。
 *   把连接放进 SharedWorker 后，多个页面（含切页瞬间的重叠）共用同一条连接。
 *
 * 生命周期：
 *   - 第一个页面接入时建立 WebSocket；
 *   - 最后一个页面离开后额外保活 KEEPALIVE_MS，覆盖“切页空档”；
 *   - 保活期内有新页面接入则继续复用，不重连。
 *
 * 消息约定：
 *   page  → worker: { t: 'init', path } / { t: 'frame', buf } / { t: 'bye' }
 *   worker → page: { t: 'state', ready } / { t: 'frame', buf }
 */

const KEEPALIVE_MS = 30000;

const ports = new Set();
let socket = null;
let keepTimer = null;
let retry = 0;
let pending = [];
let wsPath = '';

function broadcast(msg, transfer) {
  for (const port of ports) {
    try {
      port.postMessage(msg, transfer || []);
    } catch {
      // 端口已关闭，忽略
    }
  }
}

function isOpen() {
  return socket !== null && socket.readyState === WebSocket.OPEN;
}

function notifyState() {
  broadcast({ t: 'state', ready: isOpen() });
}

function scheduleReconnect() {
  if (ports.size === 0) return;
  const delay = Math.min(10000, 500 * Math.pow(1.8, retry++));
  setTimeout(ensureSocket, delay);
}

function ensureSocket() {
  if (!wsPath) return;
  if (isOpen() || (socket && socket.readyState === WebSocket.CONNECTING)) return;

  try {
    socket = new WebSocket(wsPath);
  } catch {
    scheduleReconnect();
    return;
  }

  socket.binaryType = 'arraybuffer';

  socket.onopen = () => {
    retry = 0;
    notifyState();
    const queued = pending.splice(0);
    for (const buf of queued) {
      try { socket.send(buf); } catch { }
    }
  };

  socket.onmessage = ev => {
    broadcast({ t: 'frame', buf: ev.data }, [ev.data]);
  };

  socket.onclose = () => {
    socket = null;
    notifyState();
    scheduleReconnect();
  };

  socket.onerror = () => {
    try { socket.close(); } catch { }
  };
}

function cancelKeepAlive() {
  if (keepTimer) {
    clearTimeout(keepTimer);
    keepTimer = null;
  }
}

function attach(port) {
  ports.add(port);
  port.start();
  cancelKeepAlive();
  ensureSocket();
  notifyState();
}

function detach(port) {
  ports.delete(port);
  if (ports.size > 0) return;

  cancelKeepAlive();
  keepTimer = setTimeout(() => {
    if (ports.size > 0) return;
    try { socket?.close(); } catch { }
    socket = null;
  }, KEEPALIVE_MS);
}

self.onconnect = ev => {
  const port = ev.ports[0];

  port.onmessage = msg => {
    const data = msg.data || {};

    switch (data.t) {
      case 'init':
        if (data.path) wsPath = data.path;
        attach(port);
        break;
      case 'frame':
        if (data.buf) {
          if (isOpen()) {
            try { socket.send(data.buf); } catch { }
          } else {
            pending.push(data.buf);
            ensureSocket();
          }
        }
        break;
      case 'bye':
        detach(port);
        break;
      default:
        break;
    }
  };

  port.start();
};
