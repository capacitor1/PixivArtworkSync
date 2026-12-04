/**
 * 极简 ZIP 读取器（只读，够用即可）。
 *
 * 用途：播放 ugoira。PAS 后端保存的是 Pixiv 原始 zip，
 * 前端需要按 {id}_ugoira.json 里 frames 的顺序解压出每帧图片。
 *
 * 支持的压缩方式：0（store）、8（deflate）。
 * 现代浏览器可用 DecompressionStream('deflate-raw') 解 raw deflate。
 */

const EOCD_SIG = 0x06054b50;
const CENTRAL_SIG = 0x02014b50;
const LOCAL_SIG = 0x04034b50;

/** 从尾部往前找 EOCD（可能带注释，所以最多回扫 64KB）。 */
function findEocd(view, bytes) {
  const maxBack = Math.min(bytes.length, 0xffff + 22);
  for (let i = bytes.length - 22; i >= bytes.length - maxBack; i--) {
    if (i < 0) break;
    if (view.getUint32(i, true) === EOCD_SIG) return i;
  }
  return -1;
}

async function inflateRaw(bytes) {
  const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw'));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

/**
 * 解析 zip，返回 { 文件名: Uint8Array }。
 * 只解析中央目录里登记的文件，忽略目录项。
 */
export async function readZip(arrayBuffer) {
  const bytes = new Uint8Array(arrayBuffer);
  const view = new DataView(arrayBuffer);

  const eocd = findEocd(view, bytes);
  if (eocd < 0) throw new Error('不是有效的 ZIP（找不到 EOCD）');

  const entryCount = view.getUint16(eocd + 10, true);
  const cdOffset = view.getUint32(eocd + 16, true);

  const files = new Map();
  let p = cdOffset;

  for (let i = 0; i < entryCount; i++) {
    if (p + 46 > bytes.length) break;
    if (view.getUint32(p, true) !== CENTRAL_SIG) break;

    const method = view.getUint16(p + 10, true);
    const compSize = view.getUint32(p + 20, true);
    const nameLen = view.getUint16(p + 28, true);
    const extraLen = view.getUint16(p + 30, true);
    const commentLen = view.getUint16(p + 32, true);
    const localOffset = view.getUint32(p + 42, true);

    const nameBytes = bytes.subarray(p + 46, p + 46 + nameLen);
    const name = new TextDecoder('utf-8').decode(nameBytes);

    p += 46 + nameLen + extraLen + commentLen;

    // 目录项跳过
    if (name.endsWith('/')) continue;

    // 定位本地头后的实际数据
    if (localOffset + 30 > bytes.length) continue;
    if (view.getUint32(localOffset, true) !== LOCAL_SIG) continue;

    const lNameLen = view.getUint16(localOffset + 26, true);
    const lExtraLen = view.getUint16(localOffset + 28, true);
    const dataStart = localOffset + 30 + lNameLen + lExtraLen;

    const raw = bytes.subarray(dataStart, dataStart + compSize);

    try {
      if (method === 0) {
        files.set(name, raw);
      } else if (method === 8) {
        files.set(name, await inflateRaw(raw));
      }
    } catch {
      // 单帧损坏不影响其它帧
    }
  }

  return files;
}

/** 从 zip 文件名推断 MIME。 */
export function mimeOf(name) {
  const ext = name.slice(name.lastIndexOf('.') + 1).toLowerCase();
  switch (ext) {
    case 'jpg':
    case 'jpeg': return 'image/jpeg';
    case 'png': return 'image/png';
    case 'webp': return 'image/webp';
    case 'gif': return 'image/gif';
    default: return 'application/octet-stream';
  }
}
