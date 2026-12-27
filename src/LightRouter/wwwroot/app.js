'use strict';

const PRESETS = [
  { id: 'openminds', name: 'OpenMinds', baseUrl: 'https://openminds.one/v1', authType: 'bearer', discover: true, wireApi: 'responses', chatPath: '/responses', free: true, models: ['gpt-6-astra', 'gpt-6.1-sol'] },
  { id: 'openai', name: 'OpenAI / ChatGPT', baseUrl: 'https://api.openai.com/v1', authType: 'bearer', discover: true, models: ['gpt-4o-mini', 'gpt-4o'] },
  { id: 'claude', name: 'Claude', baseUrl: 'https://api.anthropic.com/v1', authType: 'header', authHeaderName: 'x-api-key', discover: false, wireApi: 'anthropic', chatPath: '/messages', models: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5', 'claude-sonnet-4-6'] },
  { id: 'xingchi-claude', name: 'Xingchi Claude', baseUrl: 'https://api.xingchiapi.com/v1', authType: 'header', authHeaderName: 'x-api-key', discover: true, wireApi: 'anthropic', chatPath: '/messages', systemPrefix: "You are Claude Code, Anthropic's official CLI for Claude.", headers: { 'anthropic-beta': 'claude-code-20250219,oauth-2025-04-20,fine-grained-tool-streaming-2025-05-14,interleaved-thinking-2025-05-14', 'x-app': 'cli', 'app': 'cli', 'User-Agent': 'claude-cli/2.1.248 (external, cli)' }, models: ['claude-fable-5-2', 'claude-mythos-5-2', 'claude-opus-5-5', 'claude-sonnet-5-5'] },
  { id: 'deepseek', name: 'DeepSeek', baseUrl: 'https://api.deepseek.com/v1', authType: 'bearer', discover: true, models: ['deepseek-chat', 'deepseek-reasoner'] },
  { id: 'openrouter', name: 'OpenRouter', baseUrl: 'https://openrouter.ai/api/v1', authType: 'bearer', discover: true, models: ['meta-llama/llama-3.1-8b-instruct:free', 'qwen/qwen-2.5-coder-32b-instruct:free'] },
  { id: 'opencode', name: 'OpenCode Console', baseUrl: 'https://opencode.ai/inference/openai/v1', authType: 'bearer', discover: true, modelsPath: 'https://opencode.ai/inference/v1/models', models: ['deepseek-v4.1-flash-free', 'nemotron-3.5-super-vl-free'] },
  { id: 'nvidia', name: 'NVIDIA Nemotron', baseUrl: 'https://integrate.api.nvidia.com/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'gemini', name: 'Google Gemini', baseUrl: 'https://generativelanguage.googleapis.com/v1beta/openai', authType: 'bearer', discover: true, models: ['gemini-2.5-pro', 'gemini-2.5-flash'] },
  { id: 'groq', name: 'Groq', baseUrl: 'https://api.groq.com/openai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'mistral', name: 'Mistral', baseUrl: 'https://api.mistral.ai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'xai', name: 'xAI Grok', baseUrl: 'https://api.x.ai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'together', name: 'Together AI', baseUrl: 'https://api.together.xyz/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'cerebras', name: 'Cerebras', baseUrl: 'https://api.cerebras.ai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'fireworks', name: 'Fireworks AI', baseUrl: 'https://api.fireworks.ai/inference/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'sambanova', name: 'SambaNova', baseUrl: 'https://api.sambanova.ai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'moonshot', name: 'Moonshot Kimi', baseUrl: 'https://api.moonshot.ai/v1', authType: 'bearer', discover: true, models: [] },
  { id: 'qwen', name: 'Alibaba Qwen', baseUrl: 'https://dashscope.aliyuncs.com/compatible-mode/v1', authType: 'bearer', discover: true, models: [] }
];

const state = { config: null, stats: null, models: null, meta: null, probes: {}, admin: localStorage.getItem('lr_admin') || '' };
let chainFilter = '';
let modelFilter = '';
let modelLimit = 80;
const $ = id => document.getElementById(id);
const esc = v => String(v == null ? '' : v).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const clone = o => JSON.parse(JSON.stringify(o));

async function api(path, opts = {}) {
  const headers = {};
  if (state.admin) headers['X-Admin-Password'] = state.admin;
  let body;
  if (opts.body !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(opts.body); }
  const res = await fetch(path, { method: opts.method || 'GET', headers, body, cache: 'no-store' });
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = null; }
  if (res.status === 401) { showLogin('Неверный пароль'); throw new Error('Неверный пароль'); }
  if (!res.ok) {
    const msg = (data && (data.error || (data.errors || []).join('; '))) || `HTTP ${res.status}`;
    const e = new Error(typeof msg === 'string' ? msg : JSON.stringify(msg)); e.status = res.status; e.data = data; throw e;
  }
  return data;
}

function toast(text, kind = '') {
  const el = document.createElement('div');
  el.className = 'toast ' + kind; el.textContent = text;
  $('toasts').appendChild(el);
  setTimeout(() => el.remove(), 4000);
}

// Короткая расшифровка ошибки: 1–2 слова + цвет (tone). Зеркалит серверный классификатор.
function decodeError(status, msg) {
  const m = String(msg ?? '').toLowerCase();
  const st = status || (m.match(/http\s?(\d{3})/) || [])[1] || 0;
  const has = (...xs) => xs.some(x => m.includes(x));
  if (has('not available in your region', 'your region', 'region restriction', 'geographic', 'unsupported region') || st === 451)
    return { label: 'Регион закрыт', tone: 'violet', hint: 'Модель недоступна в вашем регионе — нужен VPN другой страны или другая модель.' };
  if (has('context length', 'context_length', 'too many tokens', 'prompt is too long'))
    return { label: 'Слишком длинно', tone: 'amber', hint: 'Запрос не влезает в контекст модели.' };
  if (st === 402 || has('insufficient balance', 'balance is empty', 'insufficient quota', 'payment required', 'no credits', 'out of credits', 'billed from your balance'))
    return { label: 'Нет денег', tone: 'red', hint: 'На аккаунте пусто — пополните баланс или отключите модель.' };
  if (has('free usage limit', 'usage limit reached', 'limit reached', 'quota exceeded'))
    return { label: 'Лимит исчерпан', tone: 'amber', hint: 'Бесплатный лимит закончился — подождите сброса или переключите подключение.' };
  if (st === 429 || has('rate limit', 'too many requests'))
    return { label: 'Лимит запросов', tone: 'amber', hint: 'Слишком частые запросы — модель на паузе.' };
  if ((st === 401 || st === 403) && has('invalid api key', 'incorrect api key', 'unauthorized', 'invalid_api_key', 'authentication failed'))
    return { label: 'Ключ неверный', tone: 'red', hint: 'Ключ отклонён — замените ключ подключения.' };
  if (st === 401 || st === 403)
    return { label: 'Запрещено', tone: 'red', hint: 'Провайдер запретил запрос — проверьте ключ и права.' };
  if (st === 408 || has('timed out', 'timeout', 'time-out'))
    return { label: 'Таймаут', tone: 'orange', hint: 'Провайдер долго не отвечал.' };
  if (has('name resolution', 'dns', 'connection refused', 'network', 'no such host', 'connection reset', 'certificate'))
    return { label: 'Нет сети', tone: 'orange', hint: 'Не удалось соединиться с провайдером — проверьте интернет/VPN.' };
  if (st === 404 && has('model'))
    return { label: 'Нет модели', tone: 'grey', hint: 'Такой модели у провайдера нет — обновите каталоги.' };
  if (st >= 500)
    return { label: 'Сервер недоступен', tone: 'red', hint: 'У провайдера внутренняя ошибка.' };
  if (st === 400)
    return { label: 'Плохой запрос', tone: 'grey', hint: 'Провайдер отклонил формат запроса.' };
  return { label: 'Ошибка', tone: 'grey', hint: String(msg ?? '') };
}

function errorToast(e) {
  const d = e && e.data;
  if (d && d.label) { toast(`${d.label}: ${d.error || e.message}`, 'err'); return; }
  const dec = decodeError(e && e.status, e && e.message);
  toast(dec.label === 'Ошибка' ? (e.message || 'Ошибка') : `${dec.label}: ${e.message}`, 'err');
}

async function loadAll() {
  const [cfg, stats, models] = await Promise.all([api('/admin/config'), api('/admin/stats'), api('/admin/models')]);
  state.config = cfg.config; state.meta = cfg.meta; state.stats = stats; state.models = models;
}

function profile() {
  return state.config.profiles.find(p => p.id === state.config.activeProfile) || state.config.profiles[0];
}

function isEnabled(m) {
  const list = state.config.enabledModels || [];
  if (!list.length) return true;
  return list.some(x => x.toLowerCase() === m.key.toLowerCase() || x.toLowerCase() === m.connection + '::*');
}

function chainEntries() {
  return (state.config && state.config.fallbackChain) || [];
}

function connEnabledMap() {
  const map = {};
  ((state.config && state.config.connections) || []).forEach(c => { map[String(c.id).toLowerCase()] = c.enabled !== false; });
  return map;
}

// Голый ID модели может сам начинаться с имени подключения (openrouter/free,
// nvidia/...:free) — такую запись нельзя читать как публичный "conn/model".
function isBareModelId(e) {
  const all = (state.models && state.models.models) || [];
  return all.some(m => String(m.model).toLowerCase() === e.toLowerCase());
}

function bareIdFromEntry(entry) {
  const e = String(entry || '');
  const sep = e.indexOf('::');
  if (sep >= 0) return e.slice(sep + 2);
  if (isBareModelId(e)) return e;
  const conns = ((state.config && state.config.connections) || [])
    .slice().sort((a, b) => b.id.length - a.id.length);
  for (const c of conns) {
    if (e.toLowerCase().startsWith(c.id.toLowerCase() + '/')) return e.slice(c.id.length + 1);
  }
  return e;
}

function chainPosForBareId(id) {
  const needle = String(id).toLowerCase();
  return chainEntries().findIndex(e => bareIdFromEntry(e).toLowerCase() === needle);
}

// Аккаунт записи цепочки: "conn::model" -> conn, "conn/model" -> conn, голая модель -> null (все аккаунты).
function chainEntryConn(entry) {
  const e = String(entry || '');
  const sep = e.indexOf('::');
  if (sep >= 0) return e.slice(0, sep);
  if (isBareModelId(e)) return null;
  const conns = ((state.config && state.config.connections) || [])
    .slice().sort((a, b) => b.id.length - a.id.length);
  for (const c of conns) {
    if (e.toLowerCase().startsWith(c.id.toLowerCase() + '/')) return c.id;
  }
  return null;
}

// Непрерывный блок записей одной модели (позиция цепочки): голая запись или несколько
// закреплённых "conn::model" подряд. Возвращает [start, end) или null.
function chainBlockRange(entries, id) {
  const needle = String(id).toLowerCase();
  const start = entries.findIndex(e => bareIdFromEntry(e).toLowerCase() === needle);
  if (start < 0) return null;
  let end = start + 1;
  while (end < entries.length && bareIdFromEntry(entries[end]).toLowerCase() === needle) end++;
  return { start, end };
}

function inChainModel(m) {
  return chainEntries().some(e => {
    const entry = String(e);
    if (entry.includes('::')) return entry.toLowerCase() === m.key.toLowerCase();
    return entry.toLowerCase() === m.model.toLowerCase() || entry.toLowerCase() === String(m.id || '').toLowerCase();
  });
}

// Одна строка на модель, независимо от аккаунтов: аккаунты — чипы внутри строки.
function distinctModels() {
  const all = ((state.models && state.models.models) || []).filter(m => String(m.model).toLowerCase() !== 'auto');
  const byId = new Map();
  for (const m of all) {
    let g = byId.get(m.model.toLowerCase());
    if (!g) { g = { id: m.model, conns: [], free: m.free, keys: [] }; byId.set(m.model.toLowerCase(), g); }
    if (!g.conns.includes(m.connection)) g.conns.push(m.connection);
    g.keys.push(m.key);
    if (g.free !== 'free' && m.free === 'free') g.free = 'free';
    else if (g.free === 'paid' && m.free === 'unknown') g.free = 'unknown';
  }
  return Array.from(byId.values()).sort((a, b) => {
    const ap = chainPosForBareId(a.id), bp = chainPosForBareId(b.id);
    if (ap >= 0 || bp >= 0) return (ap < 0 ? Infinity : ap) - (bp < 0 ? Infinity : bp);
    return a.id.localeCompare(b.id);
  });
}

function recalcMode() {
  const chain = chainEntries();
  const anyPaid = ((state.models && state.models.models) || []).some(m =>
    m.free !== 'free' && (chain.length ? inChainModel(m) : isEnabled(m)));
  state.config.mode = anyPaid ? 'balanced' : 'zero_cost';
  const p = profile();
  if (p) { p.allowPaid = anyPaid; p.allowUnknownCost = anyPaid; p.manualModels = []; p.mode = null; }
}

function renderChain() {
  const listEl = $('chain-list'); if (!listEl) return;
  const entries = chainEntries();
  const summary = $('chain-summary');
  if (summary) {
    if (!entries.length) {
      summary.textContent = 'Цепочка пуста — работает обычный выбор по чекбоксам ниже.';
    } else {
      const cmap = connEnabledMap();
      const groupsById = {};
      distinctModels().forEach(g => { groupsById[g.id.toLowerCase()] = g; });
      const parts = [];
      for (let i = 0; i < entries.length;) {
        const bare = bareIdFromEntry(entries[i]);
        const conns = [];
        let j = i;
        while (j < entries.length && bareIdFromEntry(entries[j]).toLowerCase() === bare.toLowerCase()) {
          const cn = chainEntryConn(entries[j]);
          if (cn) conns.push(cn);
          j++;
        }
        const g = groupsById[bare.toLowerCase()];
        const unknown = !g;
        const onlyDisabled = g && !g.conns.some(c => cmap[String(c).toLowerCase()] !== false);
        const note = unknown ? ' [нет в каталоге]' : onlyDisabled ? ' [только выключенные подключения]' : '';
        parts.push(`${parts.length + 1}. ${bare}${conns.length ? ` [${conns.join(', ')}]` : ''}${note}`);
        i = j;
      }
      summary.textContent = `Порядок: ${parts.join('  →  ')}`;
    }
  }
  const q = chainFilter.trim().toLowerCase();
  const cmap = connEnabledMap();
  const groups = distinctModels().filter(g => q
    ? g.id.toLowerCase().includes(q) || g.conns.some(c => c.toLowerCase().includes(q))
    : chainBlockRange(entries, g.id) !== null).slice(0, 80);
  listEl.innerHTML = groups.length ? groups.map(g => {
    const block = chainBlockRange(entries, g.id);
    const inChain = block !== null;
    const connOn = c => cmap[String(c).toLowerCase()] !== false;
    const hasEnabledConn = g.conns.some(connOn);
    const pos = inChain ? block.start : -1;
    let badgeNo = 0;
    if (inChain) {
      badgeNo = 1;
      for (let i = 1; i <= block.start; i++) {
        if (bareIdFromEntry(entries[i]).toLowerCase() !== bareIdFromEntry(entries[i - 1]).toLowerCase()) badgeNo++;
      }
    }
    let chips;
    if (!inChain) {
      chips = g.conns.map(c => `<span class="chip${connOn(c) ? '' : ' off'}" title="${connOn(c) ? '' : 'Подключение выключено — модель не участвует в запросах'}">${esc(c)}</span>`).join('');
    } else {
      const blockEntries = entries.slice(block.start, block.end);
      const pinned = blockEntries.map(chainEntryConn).filter(Boolean);
      const bareMode = pinned.length === 0;
      chips = g.conns.map(c => {
        const isPinned = pinned.some(p => p.toLowerCase() === c.toLowerCase());
        const cls = bareMode ? '' : (isPinned ? ' pinned' : ' off');
        const offNote = connOn(c) ? '' : ' (подключение выключено)';
        const title = (bareMode ? `Закрепить эту позицию только за аккаунтом ${c}`
          : isPinned ? `Убрать аккаунт ${c} из этой позиции`
          : `Добавить аккаунт ${c} в эту позицию`) + offNote;
        return `<button class="chip chip-pin${cls}" data-chain-pin="${esc(g.id)}" data-chain-conn="${esc(c)}" title="${esc(title)}">${esc(c)}</button>`;
      }).join('');
    }
    return `<div class="chain-row${hasEnabledConn ? '' : ' dimmed'}">
      ${inChain ? `<span class="order-badge">${badgeNo}</span>` : '<span class="order-spot"></span>'}
      <label class="check"><input type="checkbox" data-chain="${esc(g.id)}" ${inChain ? 'checked' : ''}>
        <span class="model-name">${esc(g.id)}</span></label>
      ${chips}
      ${hasEnabledConn ? '' : '<span class="tag grey" title="Все подключения с этой моделью выключены — включите подключение, иначе модель не будет участвовать в запросах">выключено</span>'}
      <span class="tag ${g.free}">${g.free}</span>
      ${inChain ? `<button class="arrow-btn" data-chain-up="${esc(g.id)}" ${block.start === 0 ? 'disabled' : ''} title="Раньше в цепочке">↑</button>
      <button class="arrow-btn" data-chain-down="${esc(g.id)}" ${block.end >= entries.length ? 'disabled' : ''} title="Позже в цепочке">↓</button>` : ''}
    </div>`;
  }).join('') : `<p class="muted">${q ? 'Ничего не нашлось.' : 'Цепочка пуста. Найдите модель через поиск, чтобы добавить её.'}</p>`;
}

function renderStats() {
  const s = (state.stats && state.stats.stats) || {};
  const b = (state.stats && state.stats.budget) || {};
  const items = [
    ['Запросов', s.totalRequests || 0, `успешно ${s.successRequests || 0}`],
    ['Бесплатных', s.freeRequests || 0, `платных ${s.paidRequests || 0}`],
    ['Расход', '$' + Number(s.monthSpend || 0).toFixed(3), b.monthlyLimitUsd ? `лимит $${Number(b.monthlyLimitUsd).toFixed(2)}` : 'без лимита'],
    ['Ошибок / fallback', `${s.failedRequests || 0} / ${s.fallbacks || 0}`, `модель: ${s.lastModel || '—'}`]
  ];
  $('stats').innerHTML = items.map(([l, v, sub]) =>
    `<div class="stat"><div class="label">${esc(l)}</div><div class="value">${esc(v)}</div><div class="sub">${esc(sub)}</div></div>`).join('');
  const chainN = state.config ? (state.config.fallbackChain || []).length : 0;
  $('top-status').textContent = `режим: ${state.config ? state.config.mode : '—'} · модель: ${(s.lastModel || 'auto')}${chainN ? ` · цепочка: ${chainN}` : ''}`;
}

function probeTag(key) {
  const p = state.probes[key];
  if (!p) return '';
  if (p.state === 'checking') return '<span class="tag checking">проверка…</span>';
  const title = esc([p.hint, p.error].filter(Boolean).join(' — '));
  if (p.state === 'ok') return `<span class="tag ok" title="${title}">${esc(p.label || 'Работает')}${p.ms != null ? ` · ${esc(p.ms)} мс` : ''}</span>`;
  return `<span class="tag ${esc(p.tone || 'bad')}" title="${title}">${esc(p.label || 'Ошибка')}</span>`;
}

function renderModels() {
  const q = modelFilter.trim().toLowerCase();
  const allModels = ((state.models && state.models.models) || []).filter(m =>
    !q || String(m.model).toLowerCase().includes(q) || String(m.connection).toLowerCase().includes(q));
  const models = allModels.slice(0, modelLimit);
  $('model-count').textContent = `${models.length} из ${allModels.length}`;
  $('model-more').classList.toggle('hidden', models.length >= allModels.length);
  const conns = state.config.connections;
  const parts = conns.filter(c => models.some(m => m.connection === c.id)).map(c => {
    const list = models.filter(m => m.connection === c.id);
    const all = list.some(m => (state.config.enabledModels || []).some(x => x.toLowerCase() === c.id + '::*'));
    return `<div class="conn-group ${c.enabled === false ? 'dimmed' : ''}">
      <div class="conn-title">
        <label class="check"><input type="checkbox" data-conn="${esc(c.id)}" ${all ? 'checked' : ''}> <strong>${esc(c.name)}</strong></label>
        <span class="chip">${esc(c.id)}</span>
        <span class="muted">${list.length} моделей</span><span class="grow"></span>
        ${c.enabled === false ? '<span class="tag grey">выключено</span>' : ''}
        ${state.meta && state.meta.secrets && state.meta.secrets[c.id] ? '<span class="tag ok">ключ</span>' : '<span class="tag unknown">без ключа</span>'}
      </div>
      ${list.map(m => `<div class="model-row">
        <label class="check"><input type="checkbox" data-model="${esc(m.key)}" ${isEnabled(m) ? 'checked' : ''} ${all ? 'disabled' : ''}>
          <span class="model-name">${esc(m.model)}</span></label>
        <span class="tag ${m.free}">${m.free}</span>
        ${probeTag(m.key)}
        <a href="#" class="link" data-probe="${esc(m.key)}">проверить</a>
      </div>`).join('')}
    </div>`;
  }).join('');
  $('models').innerHTML = parts || '<p class="muted">Модели не найдены.</p>';
}

function renderConnections() {
  const secrets = (state.meta && state.meta.secrets) || {};
  const runtime = (state.stats && state.stats.connections) || [];
  const rtById = {};
  runtime.forEach(r => { if (r && r.id) rtById[String(r.id).toLowerCase()] = r; });
  const rows = state.config.connections.map(c => {
    const rt = rtById[String(c.id).toLowerCase()];
    const cooling = rt && rt.status === 'cooldown';
    const dec = cooling && rt.lastError ? decodeError(0, rt.lastError) : null;
    return `<div class="conn-row ${c.enabled === false ? 'dimmed' : ''}">
      <label class="check" title="Включено ли это подключение"><input type="checkbox" data-conn-toggle="${esc(c.id)}" ${c.enabled === false ? '' : 'checked'}></label>
      <div class="grow"><div class="name">${esc(c.name)} <span class="chip">${esc(c.id)}</span> <span class="muted">${esc(c.provider)}</span>
        ${secrets[c.id] ? '<span class="tag ok">ключ есть</span>' : '<span class="tag bad">нет ключа</span>'}
        ${cooling ? `<span class="tag amber" title="${esc(rt.lastError || '')}">пауза ${rt.cooldownSeconds ?? '?'}с</span>` : ''}
        ${rt && rt.status === 'exhausted' ? '<span class="tag amber">локальный лимит</span>' : ''}
        ${c.enabled === false ? '<span class="tag grey">выключено</span>' : ''}</div>
      <div class="url">${esc(c.baseUrl)}</div>
      ${cooling && dec ? `<div class="muted">${esc(dec.label)}: ${esc(rt.lastError)}</div>` : ''}</div>
      <button class="linklike" data-key-replace="${esc(c.id)}">заменить ключ</button>
      <button class="linklike" data-conn-test="${esc(c.id)}">проверить</button>
      <button class="remove" data-remove="${esc(c.id)}">удалить</button></div>`;
  }).join('');
  $('connections').innerHTML = rows || '<p class="muted">Пока нет подключений.</p>';
}

function renderVpn() {
  const el = $('vpn-note'); if (!el) return;
  const net = (state.meta && state.meta.network) || {};
  const adapters = net.vpnAdapters || [];
  if (adapters.length)
    el.textContent = `VPN: виден туннельный адаптер (${adapters.join(', ')}) — это системный VPN, и трафик LightRouter к провайдерам идёт через него, как у любого процесса Windows.`;
  else if (net.proxyEnv)
    el.textContent = 'VPN/прокси: задан HTTPS_PROXY — исходящие запросы LightRouter идут через него.';
  else
    el.textContent = 'VPN: туннельных адаптеров не видно. Если ваш VPN — только расширение браузера или прокси-приложение, LightRouter через него НЕ ходит; системный (TUN) VPN подхватывается автоматически.';
}

function render() {
  if (!state.config) return;
  renderStats(); renderChain(); renderModels(); renderConnections(); renderVpn();
}

async function save() {
  recalcMode();
  const res = await api('/admin/config', { method: 'POST', body: state.config });
  state.config = res.config;
  await loadAll(); render();
  toast('Конфигурация сохранена', 'ok');
}

function openModal(title, body) {
  const root = $('modal-root');
  root.innerHTML = `<div class="modal-backdrop"><div class="modal"><h2>${esc(title)}</h2>${body}<div class="modal-actions"></div></div></div>`;
  return root.querySelector('.modal');
}
function modalActions(modal, actions) {
  const box = modal.querySelector('.modal-actions');
  actions.forEach(a => {
    const b = document.createElement('button');
    b.className = 'btn ' + (a.primary ? 'primary' : 'ghost');
    b.textContent = a.label;
    b.onclick = async () => { try { await a.on(); } catch (e) { errorToast(e); } };
    box.appendChild(b);
  });
}
function closeModal() { $('modal-root').innerHTML = ''; }

function openConnect() {
  const modal = openModal('Подключить', `
    <p class="muted">Быстрое подключение — вставьте только API key.</p>
    <div class="presets">${PRESETS.map(p => `<button class="preset" data-preset="${esc(p.id)}">${esc(p.name)}</button>`).join('')}</div>
    <a href="#" class="link toggle-link" id="manual-toggle">подключить вручную</a>`);
  modal.querySelectorAll('[data-preset]').forEach(b => b.onclick = () => openQuick(b.dataset.preset));
  modal.querySelector('#manual-toggle').onclick = e => { e.preventDefault(); openManual(); };
  modalActions(modal, [{ label: 'Закрыть', on: closeModal }]);
}

async function renderApiKeys(modal) {
  const listEl = modal.querySelector('#api-keys-list');
  if (!listEl) return;
  const data = await api('/admin/client-keys');
  const keys = data.keys || [];
  if (!keys.length) { listEl.innerHTML = '<p class="muted">Ключей пока нет.</p>'; return; }
  listEl.innerHTML = keys.map(k => `
    <div class="api-row">
      <span class="chip" title="хэш ключа: ${esc(k.hash || '')}">${esc(k.fingerprint || '')}…</span>
      <span class="grow">${esc(k.label || 'без названия')}${k.createdAt ? ` <span class="muted">${esc(String(k.createdAt).slice(0, 10))}</span>` : ''}</span>
      ${k.primary ? '<span class="tag ok">основной</span>' : ''}
      <span class="api-plain" data-api-plain="${esc(k.hash || '')}"></span>
      ${k.retrievable ? `<button class="linklike" data-api-show="${esc(k.hash || '')}">показать</button><button class="linklike" data-api-copy-primary>копировать</button>` : ''}
      ${k.primary ? '' : `<button class="linklike danger" data-api-delete="${esc(k.hash || '')}">удалить</button>`}
    </div>`).join('');
  listEl.querySelectorAll('[data-api-show]').forEach(b => b.onclick = async () => {
    try {
      const r = await api('/admin/client-key');
      const span = listEl.querySelector(`[data-api-plain="${CSS.escape(b.dataset.apiShow)}"]`);
      if (span) span.textContent = r.clientKey || '';
    } catch (e) { errorToast(e); }
  });
  listEl.querySelectorAll('[data-api-copy-primary]').forEach(b => b.onclick = async () => {
    try {
      const r = await api('/admin/client-key');
      try { await navigator.clipboard.writeText(r.clientKey || ''); } catch {}
      toast('Основной ключ скопирован', 'ok');
    } catch (e) { errorToast(e); }
  });
  listEl.querySelectorAll('[data-api-delete]').forEach(b => b.onclick = async () => {
    if (!b.dataset.armed) { b.dataset.armed = '1'; b.textContent = 'точно удалить?'; return; }
    try {
      await api(`/admin/client-keys/${encodeURIComponent(b.dataset.apiDelete)}`, { method: 'DELETE' });
      toast('Ключ удалён', 'ok');
      await renderApiKeys(modal);
    } catch (e) { errorToast(e); }
  });
}

function revealApiKey(modal, plaintext) {
  const box = modal.querySelector('#api-new-key');
  if (!box) return;
  box.innerHTML = `
    <p class="muted"><span class="tag ok">новый ключ</span> скопируйте его сейчас — больше он не покажется.</p>
    <div class="field"><input id="api-plaintext" type="text" readonly value="${esc(plaintext)}"></div>
    <button class="btn ghost" id="api-copy-new">Копировать</button>`;
  const inp = box.querySelector('#api-plaintext');
  box.querySelector('#api-copy-new').onclick = async () => {
    inp.select();
    try { await navigator.clipboard.writeText(inp.value); } catch {}
    toast('Ключ скопирован', 'ok');
  };
  inp.focus(); inp.select();
}

function openApiKeys() {
  const modal = openModal('Ключи LightRouter API', `
    <p class="muted">Эти ключи клиенты (OpenCode и другие агенты) передают в заголовке
    <code>Authorization: Bearer …</code> при запросах к LightRouter. Основной ключ защищён от удаления,
    остальные можно удалить в любой момент. В конфиге хранятся только хэши ключей.</p>
    <div id="api-keys-list"><p class="muted">Загрузка…</p></div>
    <div id="api-new-key"></div>
    <div class="field"><span>Название ключа</span><input id="api-label" type="text" placeholder="например: OpenCode на рабочем ПК"></div>
    <div class="field"><span>Свой ключ — добавить вручную</span><input id="api-custom-key" type="text" placeholder="минимум 8 символов, без пробелов" autocomplete="off"></div>`);
  modalActions(modal, [
    { label: 'Закрыть', on: closeModal },
    { label: 'Добавить свой', on: async () => {
      const input = modal.querySelector('#api-custom-key');
      const key = input.value.trim();
      if (!key) { toast('Вставьте свой ключ', 'err'); return; }
      await api('/admin/client-keys/add', { method: 'POST', body: { key, label: modal.querySelector('#api-label').value.trim() } });
      input.value = '';
      toast('Ключ добавлен', 'ok');
      await renderApiKeys(modal);
    } },
    { label: 'Создать ключ', primary: true, on: async () => {
      const r = await api('/admin/client-keys', { method: 'POST', body: { label: modal.querySelector('#api-label').value.trim() } });
      revealApiKey(modal, r.key);
      await renderApiKeys(modal);
    } }
  ]);
  renderApiKeys(modal).catch(errorToast);
}

function uniqueId(base) {
  let id = base, n = 2;
  while (state.config.connections.some(c => c.id === id)) id = base + '-' + (n++);
  return id;
}

async function finishConnection(conn, key, presetKey, preset) {
  const cfg = clone(state.config);
  cfg.connections.push(conn);
  cfg.enabledModels = (cfg.enabledModels || []).filter(x => x.toLowerCase() !== conn.id + '::*');
  cfg.enabledModels.push(conn.id + '::*');
  const p = cfg.profiles.find(x => x.id === cfg.activeProfile) || cfg.profiles[0];
  if (p) {
    p.allowed = p.allowed || [];
    if (!p.allowed.some(g => g.connection === conn.id && g.model === '*')) p.allowed.push({ connection: conn.id, model: '*' });
  }
  cfg.modelOverrides = cfg.modelOverrides || [];
  if (preset && preset.free && Array.isArray(preset.models)) {
    for (const m of preset.models) {
      if (!cfg.modelOverrides.some(o => o.connection === conn.id && o.model === m))
        cfg.modelOverrides.push({ connection: conn.id, model: m, free: true });
    }
  }
  const res = await api('/admin/config', { method: 'POST', body: cfg });
  state.config = res.config;
  await api(`/admin/connections/${encodeURIComponent(conn.id)}/secret`, { method: 'POST', body: { apiKey: key } });
  try { await api('/admin/models/refresh', { method: 'POST', body: { connection: conn.id } }); } catch {}
  await loadAll(); render(); closeModal();
  toast(`${conn.name} (${conn.id}) подключён`, 'ok');
}

function openQuick(id) {
  const p = PRESETS.find(x => x.id === id); if (!p) return;
  const modal = openModal('Подключить ' + p.name, `
    <p class="muted">${esc(p.baseUrl)}</p>
    <div class="field"><span>API key</span><input id="q-key" type="password" placeholder="sk-…"></div>
    <p class="muted">Пресет сам задаст адрес, авторизацию и каталог моделей.</p>`);
  modalActions(modal, [
    { label: 'Отмена', on: closeModal },
    { label: 'Добавить', primary: true, on: async () => {
      const key = modal.querySelector('#q-key').value.trim();
      if (!key) { toast('Вставьте API key', 'err'); return; }
      const cid = uniqueId(p.id);
      const conn = {
        id: cid, name: cid === p.id ? p.name : `${p.name} (${cid.slice(p.id.length + 1)})`, provider: p.id, baseUrl: p.baseUrl,
        chatPath: p.chatPath || '/chat/completions', modelsPath: p.modelsPath || '/models', authType: p.authType,
        authHeaderName: p.authHeaderName || null, wireApi: p.wireApi || 'chat',
        systemPrefix: p.systemPrefix || null,
        headers: p.headers || {}, allowedModels: p.models || [], allowDiscoveredModels: p.discover,
        enabled: true, priority: 100, limits: { cooldownSeconds: 60 }
      };
      await finishConnection(conn, key, 'quick', p);
    } }
  ]);
}

function openManual() {
  const modal = openModal('Подключить вручную', `
    <div class="grid2">
      <div class="field"><span>ID</span><input id="m-id" placeholder="my-provider"></div>
      <div class="field"><span>Название</span><input id="m-name" placeholder="My provider"></div>
      <div class="field"><span>Base URL</span><input id="m-url" placeholder="https://api.example.com/v1"></div>
      <div class="field"><span>Auth</span><select id="m-auth"><option>bearer</option><option>header</option><option>query</option><option>none</option></select></div>
      <div class="field"><span>Протокол</span><select id="m-wire"><option value="chat">Chat Completions</option><option value="responses">Responses API</option><option value="anthropic">Anthropic Messages API</option></select></div>
      <div class="field"><span>API key</span><input id="m-key" type="password"></div>
      <div class="field"><span>Заголовок (для header)</span><input id="m-header" placeholder="x-api-key"></div>
    </div>
    <div class="field"><span>Разрешённые модели (через запятую; пусто = каталог)</span><input id="m-models"></div>`);
  modalActions(modal, [
    { label: 'Отмена', on: closeModal },
    { label: 'Добавить', primary: true, on: async () => {
      const q = id => modal.querySelector('#' + id).value.trim();
      if (!q('m-id') || !q('m-url')) { toast('Нужны ID и Base URL', 'err'); return; }
      const cid = uniqueId(q('m-id'));
      const wireRaw = q('m-wire');
      const wire = wireRaw === 'responses' || wireRaw === 'anthropic' ? wireRaw : 'chat';
      const conn = {
        id: cid, name: q('m-name') || cid, provider: q('m-id'), baseUrl: q('m-url'),
        chatPath: wire === 'responses' ? '/responses' : wire === 'anthropic' ? '/messages' : '/chat/completions',
        modelsPath: '/models', authType: q('m-auth'),
        wireApi: wire,
        authHeaderName: q('m-header') || null, headers: {},
        allowedModels: q('m-models').split(',').map(x => x.trim()).filter(Boolean),
        allowDiscoveredModels: !q('m-models'), enabled: true, priority: 100, limits: { cooldownSeconds: 60 }
      };
      await finishConnection(conn, q('m-key'), 'manual');
    } }
  ]);
}

async function saveWithConfig(next) {
  const res = await api('/admin/config', { method: 'POST', body: next });
  state.config = res.config;
  await loadAll(); render();
}

function applyProbeResult(r) {
  if (!r || !r.key) return;
  state.probes[r.key] = {
    state: r.ok ? 'ok' : 'bad', error: r.error, status: r.status,
    label: r.label, tone: r.tone, hint: r.hint, code: r.code, ms: r.ms
  };
}

async function probe(key) {
  state.probes[key] = { state: 'checking' }; renderModels();
  try {
    const r = await api('/admin/models/probe', { method: 'POST', body: { key } });
    applyProbeResult(r);
  } catch (e) {
    if (e.data && e.data.key) applyProbeResult(e.data);
    else { const d = decodeError(e.status, e.message); state.probes[key] = { state: 'bad', error: e.message, label: d.label, tone: d.tone, hint: d.hint }; }
  }
  renderModels();
}

async function probeAll() {
  if (state.probingAll) return;
  const chainActive = chainEntries().length > 0;
  const models = ((state.models && state.models.models) || []).filter(m => chainActive ? inChainModel(m) : isEnabled(m));
  if (!models.length) { toast('Нет включённых моделей для проверки', 'err'); return; }
  state.probingAll = true;
  models.forEach(m => { state.probes[m.key] = { state: 'checking' }; });
  renderModels();
  try {
    const r = await api('/admin/models/probe-all', { method: 'POST', body: { keys: models.map(m => m.key) } });
    (r.results || []).forEach(applyProbeResult);
    const ok = r.results ? r.results.filter(x => x.ok).length : 0;
    toast(`Проверка завершена: работает ${ok} из ${r.total || models.length}`, ok ? 'ok' : 'err');
  } catch (e) {
    errorToast(e);
    models.forEach(m => {
      if (state.probes[m.key] && state.probes[m.key].state === 'checking') {
        const d = decodeError(e.status, e.message);
        state.probes[m.key] = { state: 'bad', error: e.message, label: d.label, tone: d.tone, hint: d.hint };
      }
    });
  } finally { state.probingAll = false; }
  renderModels();
}

function openKeyModal(connId) {
  const conn = state.config.connections.find(c => c.id === connId);
  const modal = openModal('Заменить ключ — ' + (conn ? conn.name : connId), `
    <p class="muted">${esc(connId)} · ${esc(conn ? conn.baseUrl : '')}</p>
    <div class="field"><span>Новый API key</span><input id="k-key" type="password" placeholder="sk-…"></div>
    <p class="muted">Старый ключ этого подключения будет заменён. Другие подключения не затрагиваются.</p>`);
  modalActions(modal, [
    { label: 'Отмена', on: closeModal },
    { label: 'Сохранить ключ', primary: true, on: async () => {
      const key = modal.querySelector('#k-key').value.trim();
      if (!key) { toast('Вставьте API key', 'err'); return; }
      await api(`/admin/connections/${encodeURIComponent(connId)}/secret`, { method: 'POST', body: { apiKey: key } });
      try { await api('/admin/models/refresh', { method: 'POST', body: { connection: connId } }); } catch {}
      await loadAll(); render(); closeModal();
      toast(`Ключ подключения ${connId} заменён`, 'ok');
    } }
  ]);
}

document.addEventListener('click', async e => {
  const t = e.target.closest('[data-action],[data-model],[data-conn],[data-probe],[data-remove],[data-conn-toggle],[data-key-replace],[data-conn-test],[data-chain],[data-chain-up],[data-chain-down],[data-chain-pin]');
  if (!t) return;
  e.preventDefault();
  try {
    if (t.dataset.model) {
      const cfg = clone(state.config);
      const key = t.dataset.model;
      cfg.enabledModels = cfg.enabledModels || [];
      if (t.checked) { if (!cfg.enabledModels.some(x => x.toLowerCase() === key.toLowerCase())) cfg.enabledModels.push(key); }
      else cfg.enabledModels = cfg.enabledModels.filter(x => x.toLowerCase() !== key.toLowerCase());
      state.config = cfg; await save();
    } else if (t.dataset.conn) {
      const cfg = clone(state.config);
      const key = t.dataset.conn + '::*';
      cfg.enabledModels = cfg.enabledModels || [];
      if (t.checked) {
        cfg.enabledModels = cfg.enabledModels.filter(x => !x.toLowerCase().startsWith(t.dataset.conn.toLowerCase() + '::'));
        cfg.enabledModels.push(key);
      } else cfg.enabledModels = cfg.enabledModels.filter(x => x.toLowerCase() !== key.toLowerCase());
      state.config = cfg; await save();
    } else if (t.dataset.chain) {
      const cfg = clone(state.config);
      const id = t.dataset.chain;
      const needle = id.toLowerCase();
      cfg.fallbackChain = cfg.fallbackChain || [];
      const matches = e2 => {
        const sep = String(e2).indexOf('::');
        const bare = sep >= 0 ? String(e2).slice(sep + 2) : String(e2);
        return bare.toLowerCase() === needle ||
          cfg.connections.some(c => String(e2).toLowerCase() === `${c.id}/${id}`.toLowerCase());
      };
      if (t.checked) { if (!cfg.fallbackChain.some(matches)) cfg.fallbackChain.push(id); }
      else cfg.fallbackChain = cfg.fallbackChain.filter(e2 => !matches(e2));
      state.config = cfg; await save();
    } else if (t.dataset.chainPin) {
      // Клик по чипу аккаунта: закрепить позицию цепочки за аккаунтами.
      // Голая запись -> только этот аккаунт; добавить/убрать аккаунт в закреплённой
      // позиции; убрать последнего закреплённого -> снова все аккаунты (голая запись).
      const cfg = clone(state.config);
      const id = t.dataset.chainPin;
      const connId = t.dataset.chainConn;
      cfg.fallbackChain = cfg.fallbackChain || [];
      const block = chainBlockRange(cfg.fallbackChain, id);
      if (block) {
        const pinnedKey = `${connId}::${id}`;
        const blockEntries = cfg.fallbackChain.slice(block.start, block.end);
        const pinnedConns = blockEntries.map(chainEntryConn).filter(Boolean);
        const isPinned = pinnedConns.some(p => p.toLowerCase() === connId.toLowerCase());
        if (pinnedConns.length === 0) {
          cfg.fallbackChain.splice(block.start, block.end - block.start, pinnedKey);
        } else if (!isPinned) {
          cfg.fallbackChain.splice(block.end, 0, pinnedKey);
        } else if (blockEntries.length === 1) {
          cfg.fallbackChain.splice(block.start, 1, id);
        } else {
          const at = cfg.fallbackChain.findIndex((e2, i) => i >= block.start && i < block.end &&
            (chainEntryConn(e2) || '').toLowerCase() === connId.toLowerCase());
          if (at >= 0) cfg.fallbackChain.splice(at, 1);
        }
        state.config = cfg; await save();
      }
    } else if (t.dataset.chainUp || t.dataset.chainDown) {
      const cfg = clone(state.config);
      const id = t.dataset.chainUp || t.dataset.chainDown;
      cfg.fallbackChain = cfg.fallbackChain || [];
      const block = chainBlockRange(cfg.fallbackChain, id);
      if (block) {
        const neighbor = t.dataset.chainUp
          ? chainBlockRange(cfg.fallbackChain, bareIdFromEntry(cfg.fallbackChain[block.start - 1] || ''))
          : chainBlockRange(cfg.fallbackChain, bareIdFromEntry(cfg.fallbackChain[block.end] || ''));
        const moved = cfg.fallbackChain.splice(block.start, block.end - block.start);
        if (t.dataset.chainUp && neighbor) {
          cfg.fallbackChain.splice(neighbor.start, 0, ...moved);
          state.config = cfg; await save();
        } else if (t.dataset.chainDown && neighbor) {
          cfg.fallbackChain.splice(neighbor.end - moved.length, 0, ...moved);
          state.config = cfg; await save();
        }
      }
    } else if (t.dataset.probe) {
      await probe(t.dataset.probe);
    } else if (t.dataset.connToggle) {
      const cfg = clone(state.config);
      const c = cfg.connections.find(x => x.id === t.dataset.connToggle);
      if (c) { c.enabled = t.checked; state.config = cfg; await save(); }
    } else if (t.dataset.keyReplace) {
      openKeyModal(t.dataset.keyReplace);
    } else if (t.dataset.connTest) {
      const r = await api(`/admin/connections/${encodeURIComponent(t.dataset.connTest)}/test`, { method: 'POST', body: {} });
      if (r.ok) toast(`Подключение ${t.dataset.connTest}: каталог доступен, моделей ${r.models}`, 'ok');
      else { const d = decodeError(null, r.error); toast(`${d.label}: ${r.error || 'каталог недоступен'}`, 'err'); }
      await loadAll(); render();
    } else if (t.dataset.remove) {
      if (!confirm('Удалить подключение?')) return;
      const cfg = clone(state.config);
      cfg.connections = cfg.connections.filter(c => c.id !== t.dataset.remove);
      cfg.enabledModels = (cfg.enabledModels || []).filter(x => !x.toLowerCase().startsWith(t.dataset.remove.toLowerCase() + '::'));
      cfg.fallbackChain = (cfg.fallbackChain || []).filter(x =>
        !x.toLowerCase().startsWith(t.dataset.remove.toLowerCase() + '::') &&
        !x.toLowerCase().startsWith(t.dataset.remove.toLowerCase() + '/'));
      cfg.modelOverrides = (cfg.modelOverrides || []).filter(o => o.connection !== t.dataset.remove);
      cfg.profiles.forEach(p => {
        p.allowed = (p.allowed || []).filter(g => g.connection !== t.dataset.remove);
        p.manualModels = (p.manualModels || []).filter(x => !x.startsWith(t.dataset.remove + '::'));
      });
      await saveWithConfig(cfg);
      try { await api(`/admin/connections/${encodeURIComponent(t.dataset.remove)}/secret`, { method: 'DELETE' }); } catch (err) { errorToast(err); }
    } else if (t.dataset.action === 'chain-clear') {
      const cfg = clone(state.config);
      cfg.fallbackChain = [];
      state.config = cfg; await save();
    } else if (t.dataset.action === 'enable-free') {
      const cfg = clone(state.config);
      cfg.enabledModels = ((state.models && state.models.models) || []).filter(m => m.free === 'free').map(m => m.key);
      state.config = cfg; await save();
    } else if (t.dataset.action === 'probe-all') {
      await probeAll();
    } else if (t.dataset.action === 'refresh-models') {
      await api('/admin/models/refresh', { method: 'POST', body: {} });
      await loadAll(); render(); toast('Каталоги обновлены', 'ok');
    }
  } catch (err) { errorToast(err); }
});

function showLogin(msg) {
  $('app').classList.add('hidden'); $('login').classList.remove('hidden');
  if (msg) $('login-error').textContent = msg;
  setTimeout(() => $('login-token').focus(), 30);
}

$('login-btn').onclick = async () => {
  state.admin = $('login-token').value.trim();
  localStorage.setItem('lr_admin', state.admin);
  try { await loadAll(); $('login').classList.add('hidden'); $('app').classList.remove('hidden'); render(); }
  catch (e) { state.admin = ''; localStorage.removeItem('lr_admin'); showLogin('Неверный пароль'); }
};
$('login-token').onkeydown = e => { if (e.key === 'Enter') $('login-btn').click(); };
$('connect-btn').onclick = openConnect;
$('api-btn').onclick = openApiKeys;
document.querySelectorAll('[data-view]').forEach(tab => tab.onclick = () => {
  document.querySelectorAll('[data-view]').forEach(button => {
    const active = button === tab;
    button.classList.toggle('active', active);
    if (active) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
  });
  document.querySelectorAll('[data-panel]').forEach(panel =>
    panel.classList.toggle('hidden', panel.dataset.panel !== tab.dataset.view));
});
$('shutdown-btn').onclick = async () => {
  if (!window.confirm('Выключить LightRouter полностью?\nAPI и панель остановятся, процесс закроется.')) return;
  const btn = $('shutdown-btn');
  btn.disabled = true;
  btn.textContent = 'Выключаю…';
  const showOff = () => {
    $('app').classList.add('hidden');
    $('login').classList.add('hidden');
    $('shutdown-screen').classList.remove('hidden');
  };
  try {
    await api('/admin/shutdown', { method: 'POST', body: {} });
    toast('LightRouter выключается…');
    setTimeout(showOff, 600);
  } catch (e) {
    // Сервер мог остановиться раньше ответа — это и есть успешное выключение.
    if (!e || !e.status) { showOff(); return; }
    btn.disabled = false;
    btn.textContent = '⏻ Выключить';
    errorToast(e);
  }
};

function applyTheme(t) {
  document.documentElement.dataset.theme = t;
  try { localStorage.setItem('lr_theme', t); } catch {}
  const btn = $('theme-btn');
  if (btn) { btn.textContent = t === 'dark' ? '☀' : '☾'; btn.title = t === 'dark' ? 'Светлая тема' : 'Тёмная тема'; }
}
$('theme-btn').onclick = () => applyTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark');
const savedTheme = (() => { try { return localStorage.getItem('lr_theme'); } catch { return null; } })();
const initialTheme = savedTheme || document.documentElement.dataset.theme ||
  (window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
applyTheme(initialTheme === 'dark' ? 'dark' : 'light');

const chainFilterInput = $('chain-filter');
if (chainFilterInput) chainFilterInput.oninput = () => { chainFilter = chainFilterInput.value || ''; renderChain(); };
const modelFilterInput = $('model-filter');
modelFilterInput.oninput = () => { modelFilter = modelFilterInput.value || ''; modelLimit = 80; renderModels(); };
$('model-more').onclick = () => { modelLimit += 80; renderModels(); };

(async function boot() {
  try { await loadAll(); $('app').classList.remove('hidden'); render(); }
  catch (e) { showLogin(''); }
  setInterval(async () => {
    if (!state.config || document.hidden || $('modal-root').children.length) return;
    try { state.stats = await api('/admin/stats'); renderStats(); } catch {}
  }, 8000);
})();
