/**
 * 原始 JSON 渲染器（只读，带语法高亮）。
 *
 * 设计要点：
 *   - 只做「按类型上色」，不给括号、逗号、缩进加任何标记，保持阅读时的结构感；
 *   - 值按类型区分：字符串 = 正文原色（浅色主题为纯黑），数字 = 柔和青绿，
 *     布尔 = 柔和紫，null = 柔和灰；键名 = 柔和蓝灰。整体饱和度压得很低，
 *     和页面现有的极简配色保持一致，不喧宾夺主；
 *   - 不做任何字数截断：一次渲染完整内容（极长文本才退化为纯文本，见 MAX_TOKENS）。
 *
 * 用法：
 *   import { renderJson } from './assets/json-view.js';
 *   renderJson(document.getElementById('jsonbox'), node);
 */

const ESCAPES = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' };
const escapeHtml = s => s.replace(/[&<>"]/g, c => ESCAPES[c]);

/**
 * 高亮 token 上限。
 *
 * 超过这个量级（通常是几百 KB 的 JSON）继续逐个 token 包 <span> 会让首次渲染
 * 明显卡顿，此时退化为纯文本展示：内容依然完整，只是不再着色。
 */
const MAX_TOKENS = 120_000;

const INDENT = '  ';

/** 渲染过程中的可变状态。 */
function createState() {
  return { html: [], tokens: 0, truncated: false };
}

function push(state, text) {
  state.html.push(text);
}

function pushToken(state, cls, text) {
  state.tokens++;
  if (state.tokens > MAX_TOKENS) {
    state.truncated = true;
    return;
  }
  state.html.push(`<span class="${cls}">${escapeHtml(text)}</span>`);
}

/**
 * 递归展开 JSON 值。
 * 返回 true 表示正常写完，false 表示 token 数超限、需要退回纯文本。
 */
function emit(state, value, indent) {
  if (state.truncated) return false;

  if (value === null) { pushToken(state, 'json-null', 'null'); return true; }

  switch (typeof value) {
    case 'string':
      pushToken(state, 'json-str', JSON.stringify(value));
      return true;

    case 'number':
      pushToken(state, 'json-num', Number.isFinite(value) ? String(value) : 'null');
      return true;

    case 'boolean':
      pushToken(state, 'json-bool', value ? 'true' : 'false');
      return true;

    case 'object':
      break;

    default:
      // undefined / function / symbol 在合法 JSON 中不会出现，按 null 处理。
      pushToken(state, 'json-null', 'null');
      return true;
  }

  const pad = INDENT.repeat(indent + 1);
  const padEnd = INDENT.repeat(indent);

  if (Array.isArray(value)) {
    if (value.length === 0) { push(state, '[]'); return true; }

    push(state, '[\n');
    for (let i = 0; i < value.length; i++) {
      push(state, pad);
      if (!emit(state, value[i], indent + 1)) return false;
      push(state, i === value.length - 1 ? '\n' : ',\n');
    }
    push(state, padEnd + ']');
    return true;
  }

  const keys = Object.keys(value);
  if (keys.length === 0) { push(state, '{}'); return true; }

  push(state, '{\n');
  for (let i = 0; i < keys.length; i++) {
    const key = keys[i];
    push(state, pad);
    // 键名整体着色（含引号），但没有额外的括号标记。
    pushToken(state, 'json-key', JSON.stringify(key));
    push(state, ': ');
    if (!emit(state, value[key], indent + 1)) return false;
    push(state, i === keys.length - 1 ? '\n' : ',\n');
  }
  push(state, padEnd + '}');
  return true;
}

/** 纯文本兜底：完整内容，不截断，只是没有颜色。 */
function renderPlain(container, value) {
  container.className = 'jsonbox json-hl';
  container.textContent = JSON.stringify(value, null, 2);
}

/**
 * 把任意 JSON 值渲染进容器。
 * @param {HTMLElement} container 目标元素（会被设为 jsonbox json-hl）
 * @param {unknown} value 已解析的 JSON 值
 */
export function renderJson(container, value) {
  const state = createState();
  const ok = emit(state, value, 0);

  if (!ok) {
    renderPlain(container, value);
    return;
  }

  container.className = 'jsonbox json-hl';
  container.innerHTML = state.html.join('');
}

/**
 * 直接渲染一段 JSON 文本。
 * 解析失败时按纯文本显示，保证用户至少能看到原始内容。
 */
export function renderJsonText(container, text) {
  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch {
    container.className = 'jsonbox json-hl';
    container.textContent = text;
    return;
  }
  renderJson(container, parsed);
}
