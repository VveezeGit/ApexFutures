'use strict';

const el = (id) => document.getElementById(id);
const show = (id) => el(id)?.classList.remove('hidden');
const hide = (id) => el(id)?.classList.add('hidden');
const esc = (v) => String(v ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmt = (n, d = 2) => Number(n || 0).toLocaleString('ru-RU', { minimumFractionDigits: d, maximumFractionDigits: d });
const signed = (n, d = 2) => (Number(n) >= 0 ? '+' : '') + fmt(n, d);
const tg = window.Telegram && window.Telegram.WebApp ? window.Telegram.WebApp : null;

let authMode = 'login';
let awaitingRecoveryAck = false;
let token = localStorage.getItem('apex_token') || '';
let pollTimer = null;
let toastTimer = null;
let activeSignalId = null;
let activeTab = 'terminal';
let soundOn = localStorage.getItem('apex_sound') !== '0';
let audioCtx = null;
let confirmCb = null;
let drawerOpen = false;
let btOpen = false;
let eqCurve = [];

let state = {
  isRunning: false, isAutoMode: true, liveMode: false, useMakerEntry: false,
  timeframePair: '15m + 5m', minRank: 'B', targetRr: 2.5,
  wsConnected: false, lastTickSec: -1, mode: 'PAPER', hasKeys: false,
  filters: { orderBook: true, sweep: true, rsi: true, macd: true },
  positions: [], pendingSignal: null
};
let trades = [];
let journal = { q: '', side: 'all', mode: 'all', sort: 'date_desc', selected: new Set() };
let savedViews = [];
try { savedViews = JSON.parse(localStorage.getItem('apex_views') || '[]'); } catch { savedViews = []; }

const FILTER_LABELS = { orderBook: 'Стакан', sweep: 'Свип ликвидности', rsi: 'RSI', macd: 'MACD' };
const MAKER_FEE = 0.0002, TAKER_FEE = 0.00055, SLIP = 0.0001;

function initTelegram() {
  if (!tg) return;
  try {
    tg.ready();
    tg.expand();
    if (tg.setHeaderColor) tg.setHeaderColor('#080b10');
    if (tg.setBackgroundColor) tg.setBackgroundColor('#080b10');
    if (tg.disableVerticalSwipes) tg.disableVerticalSwipes();

    const u = tg.initDataUnsafe && tg.initDataUnsafe.user;
    if (u && u.username && !el('authUser').value) el('authUser').value = u.username;

    applyTgTheme();
    tg.onEvent('themeChanged', applyTgTheme);

    if (tg.BackButton) {
      tg.BackButton.onClick(() => {
        if (drawerOpen) closeDrawer();
        else if (btOpen) closeBt();
        else if (!el('confirmModal').classList.contains('hidden')) hide('confirmModal');
        else if (!el('revealModal').classList.contains('hidden')) hide('revealModal');
        else if (!el('editKeysModal').classList.contains('hidden')) hide('editKeysModal');
        else if (activeTab !== 'terminal') switchTab('terminal');
        else tg.BackButton.hide();
      });
    }

    if (tg.MainButton) {
      tg.MainButton.setParams({ color: '#00f5a0', text_color: '#04130d', is_active: true, is_visible: false });
      tg.MainButton.onClick(() => {
        if (activeSignalId) acceptSignal();
        else if (activeTab === 'terminal') control({ isRunning: !state.isRunning });
      });
    }
  } catch {}
}

function applyTgTheme() {
  // Интерфейс рассчитан на тёмную палитру: подмена цветов светлой темой Telegram ломает контраст.
}

function haptic(kind) {
  if (!tg || !tg.HapticFeedback) return;
  try {
    if (kind === 'error' || kind === 'success' || kind === 'warning') tg.HapticFeedback.notificationOccurred(kind);
    else tg.HapticFeedback.impactOccurred(kind || 'light');
  } catch {}
}

function updateMainButton() {
  if (!tg || !tg.MainButton) return;
  if (!token) { tg.MainButton.hide(); return; }

  if (activeSignalId) {
    tg.MainButton.setParams({ text: '✅ ПРИНЯТЬ СИГНАЛ', color: '#00f5a0', text_color: '#04130d', is_visible: true, is_active: true });
  } else if (activeTab === 'terminal') {
    tg.MainButton.setParams({
      text: state.isRunning ? '⏸ ОСТАНОВИТЬ СКАНЕР' : '▶ ЗАПУСТИТЬ СКАНЕР',
      color: state.isRunning ? '#ff4d6d' : '#00f5a0',
      text_color: state.isRunning ? '#ffffff' : '#04130d',
      is_visible: true,
      is_active: true
    });
  } else {
    tg.MainButton.hide();
  }

  if (tg.BackButton) {
    if (drawerOpen || btOpen || activeTab !== 'terminal' || !el('confirmModal').classList.contains('hidden')) tg.BackButton.show();
    else tg.BackButton.hide();
  }

  if (tg.enableClosingConfirmation && state.positions && state.positions.length) tg.enableClosingConfirmation();
  else if (tg.disableClosingConfirmation) tg.disableClosingConfirmation();
}

function beep(kind) {
  if (!soundOn) return;
  try {
    audioCtx = audioCtx || new (window.AudioContext || window.webkitAudioContext)();
    if (audioCtx.state === 'suspended') audioCtx.resume();
    const o = audioCtx.createOscillator(), g = audioCtx.createGain();
    const f = kind === 'signal' ? 880 : kind === 'open' ? 660 : kind === 'close' ? 440 : kind === 'error' ? 220 : 520;
    o.type = kind === 'error' ? 'sawtooth' : 'sine';
    o.frequency.value = f;
    g.gain.setValueAtTime(0.0001, audioCtx.currentTime);
    g.gain.exponentialRampToValueAtTime(0.08, audioCtx.currentTime + 0.01);
    g.gain.exponentialRampToValueAtTime(0.0001, audioCtx.currentTime + 0.22);
    o.connect(g); g.connect(audioCtx.destination);
    o.start(); o.stop(audioCtx.currentTime + 0.24);
    if (kind === 'signal') o.frequency.setValueAtTime(1174, audioCtx.currentTime + 0.12);
  } catch {}
}

function renderSound() { el('soundBtn').textContent = soundOn ? '🔊' : '🔇'; }

function toast(msg, action) {
  el('toastMsg').textContent = msg;
  const btn = el('toastAction');
  if (action) {
    btn.textContent = action.label;
    btn.classList.remove('hidden');
    btn.onclick = () => { hideToast(); action.fn(); };
  } else {
    btn.classList.add('hidden');
    btn.onclick = null;
  }
  el('toast').classList.add('on');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(hideToast, action ? 6000 : 3200);
}
function hideToast() { el('toast').classList.remove('on'); }

async function apiFetch(url, options = {}) {
  const headers = { 'Content-Type': 'application/json', ...(options.headers || {}) };
  if (token) headers.Authorization = 'Bearer ' + token;
  const res = await fetch(url, { ...options, headers });
  if (res.status === 401 && token) logout();
  return res;
}

async function apiJson(url, body, method) {
  const res = await apiFetch(url, {
    method: method || (body !== undefined ? 'POST' : 'GET'),
    body: body !== undefined ? JSON.stringify(body) : undefined
  });
  let data = null;
  try { data = await res.json(); } catch {}
  return { ok: res.ok, status: res.status, data: data || {} };
}

function setAuthMode(mode) {
  authMode = mode;
  if (el('authRecKey')) el('authRecKey').classList.add('hidden');
  awaitingRecoveryAck = false;
  el('tabLogin').classList.toggle('active', mode === 'login');
  el('tabLogin').classList.toggle('green', mode === 'login');
  el('tabReg').classList.toggle('active', mode === 'register');
  el('tabReg').classList.toggle('green', mode === 'register');
  el('authSubmitBtn').textContent = mode === 'login' ? 'Войти в терминал' : 'Создать аккаунт';
  hide('recoveryBox');
  el('authErr').textContent = '';
}

async function submitAuth() {
  if (awaitingRecoveryAck) { showTerminal(); return; }
  const username = el('authUser').value.trim();
  const password = el('authPass').value;
  const err = el('authErr');
  err.textContent = '';

  if (username.length < 3 || password.length < 8) {
    err.textContent = 'Введите логин (от 3 симв.) и пароль (от 8 симв.)';
    return;
  }

  el('authSubmitBtn').disabled = true;
  try {
    const recMode = !el('authRecKey').classList.contains('hidden');
    const payload = recMode
      ? { username, recoveryKey: el('authRecKey').value.trim(), newPassword: password }
      : { username, password };
    const { ok, status, data } = await apiJson(recMode ? '/auth/recover' : (authMode === 'login' ? '/auth/login' : '/auth/register'), payload);
    if (!ok) {
      err.textContent = status === 429 ? 'Слишком много попыток, подождите минуту' : (data.error || 'Ошибка авторизации');
      haptic('error');
      return;
    }
    token = data.token;
    localStorage.setItem('apex_token', token);
    if ((authMode === 'register' || recMode) && data.recoveryKey) {
      el('recoveryCode').textContent = data.recoveryKey;
      show('recoveryBox');
      el('authSubmitBtn').textContent = 'Я сохранил ключ — продолжить';
      awaitingRecoveryAck = true;
      haptic('success');
      return;
    }
    haptic('success');
    showTerminal();
  } catch {
    err.textContent = 'Сервер недоступен';
  } finally {
    el('authSubmitBtn').disabled = false;
  }
}

async function tryTelegramAuth() {
  if (!tg || !tg.initData || token) return false;
  show('tgAutoAuthStatus');
  try {
    const res = await fetch('/auth/telegram', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ initData: tg.initData })
    });
    if (!res.ok) { hide('tgAutoAuthStatus'); return false; }
    const data = await res.json();
    if (data && data.token) {
      token = data.token;
      localStorage.setItem('apex_token', token);
      showTerminal();
      return true;
    }
  } catch {}
  hide('tgAutoAuthStatus');
  return false;
}

function showTerminal() {
  hide('authScreen');
  show('mainScreen');
  show('bottomDock');
  switchTab('terminal');
  refreshAll();
  if (!pollTimer) pollTimer = setInterval(() => { if (!document.hidden && token) refreshAll(); }, 4000);
  updateMainButton();
}

function logout() {
  token = '';
  localStorage.removeItem('apex_token');
  if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
  hide('mainScreen');
  hide('bottomDock');
  show('authScreen');
  setAuthMode('login');
  closeDrawer();
  closeBt();
  updateMainButton();
}
function switchTab(tab) {
  activeTab = tab;
  ['terminal', 'analytics', 'journal', 'settings', 'profile'].forEach((t) => {
    const p = el('page' + t.charAt(0).toUpperCase() + t.slice(1));
    if (p) p.classList.toggle('on', t === tab);
  });
  document.querySelectorAll('#bottomDock button').forEach((b) => b.classList.toggle('active', b.dataset.tab === tab));
  if (tab === 'profile') { loadProfile(); loadPlans(); }
    if (tab === 'analytics' || tab === 'journal') {
    refreshTrades().then(() => {
      if (activeTab === 'analytics') renderAnalytics();
      if (activeTab === 'journal') renderJournal();
    });
  }
  if (tab === 'analytics') renderAnalytics();
  if (tab === 'journal') renderJournal();
  if (tab === 'settings') renderCalculator();
  updateMainButton();
  haptic('light');
}

let prevSignalId = null, prevPosCount = 0, prevTradeCount = 0;

let pollTick = 0;
async function refreshAll() {
  if (!token) return;
  const before = (state.positions || []).length;
  await refreshState();
  const changed = (state.positions || []).length !== before;
  if (changed || !trades.length || pollTick++ % 4 === 0) await refreshTrades();
  if (activeTab === 'analytics') renderAnalytics();
  if (activeTab === 'journal') renderJournal();
  updateMainButton();
}

async function refreshState() {
  try {
    const res = await apiFetch('/api/state');
    if (!res.ok) return;
    const data = await res.json();
    state = {
      ...state,
      ...data,
      filters: data.filters || state.filters || {},
      positions: data.positions || [],
      pendingSignal: data.pendingSignal || null
    };
    renderState();

    const sid = state.pendingSignal && state.pendingSignal.id;
    if (sid && sid !== prevSignalId) {
      beep('signal');
      haptic('warning');
      toast('🎯 Новый сетап: ' + (state.pendingSignal.signal.symbol || ''));
    }
    prevSignalId = sid || null;

    if ((state.positions || []).length > prevPosCount) {
      beep('open');
      haptic('success');
    }
    prevPosCount = (state.positions || []).length;
  } catch {}
}

async function refreshTrades() {
  try {
    const res = await apiFetch('/api/trades?limit=500');
    if (!res.ok) return;
    const list = await res.json();
    if (Array.isArray(list)) {
      if (list.length > prevTradeCount && prevTradeCount > 0) {
        beep('close');
        haptic('light');
      }
      prevTradeCount = list.length;
      trades = list;
      el('tradesCountBadge').textContent = list.length;
      const dc = el('dockJournalCnt');
      dc.textContent = list.length;
      dc.classList.toggle('hidden', !list.length);
      renderTradesPreview();
    }
  } catch {}
}

function rankClass(r) { return 'rank-badge rank-' + String(r || 'C').replace('+', 'plus'); }

function kpi(lbl, val, cls, sub) {
  return '<div class="kpi ' + (cls || '') + '">' +
    '<div class="k-lbl">' + esc(lbl) + '</div>' +
    '<div class="k-val">' + esc(val) + '</div>' +
    (sub ? '<div class="muted" style="font-size:11px">' + esc(sub) + '</div>' : '') +
    '</div>';
}

function renderState() {
  const online = !!state.wsConnected;
  el('wsPill').className = 'pill ' + (online ? 'green' : 'red');
  el('wsPill').querySelector('.dot').classList.toggle('pulse', online);
  el('wsStatusText').textContent = online ? 'ОНЛАЙН' : 'ОФЛАЙН';

  el('modePill').textContent = state.liveMode ? 'LIVE' : 'PAPER';
  el('modePill').className = 'pill ' + (state.liveMode ? 'green' : 'gold');
  el('rrBadge').textContent = '1:' + state.targetRr;
  el('activeTfBadge').textContent = state.timeframePair;
  el('wsMeta').textContent = 'Bybit V5 · ' + (online ? (state.lastTickSec >= 0 ? 'тик ' + state.lastTickSec + 'с' : 'ожидание') : 'нет связи');

  const b = el('startStopBtn');
  b.textContent = state.isRunning ? '⏸ ОСТАНОВИТЬ СКАНЕР' : '▶ ЗАПУСТИТЬ СКАНЕР';
  b.className = 'btn big ' + (state.isRunning ? 'btn-danger' : 'btn-primary');

  setSeg('modeAutoBtn', 'modeSemiBtn', state.isAutoMode, 'green');
  el('modeHint').textContent = state.isAutoMode ? 'Автоматическое выставление ордеров.' : 'Ручное подтверждение сетапов.';

  setSeg('modeLiveBtn', 'modePaperBtn', !!state.liveMode, 'red');
  el('liveHint').textContent = state.liveMode ? 'LIVE: реальные ордера на Bybit.' : (state.hasKeys ? 'PAPER: виртуально (ключи есть).' : 'PAPER: виртуальные сделки.');

  const maker = !!state.useMakerEntry;
  setSeg('makerOnBtn', 'makerOffBtn', maker, 'green');
  el('makerHint').textContent = maker ? 'Maker: post-only лимитка, меньше комиссия.' : 'Market: вход по рынку сразу.';

  document.querySelectorAll('#tfChips .chip').forEach((c) => c.classList.toggle('on', c.dataset.tf === state.timeframePair));
  document.querySelectorAll('#rankChips .chip').forEach((c) => c.classList.toggle('on', c.dataset.r === state.minRank));
  renderFilterChips();

  const ps = state.pendingSignal;
  if (ps && ps.signal) {
    const s = ps.signal;
    activeSignalId = ps.id;
    hide('scannerEmptyCard');
    show('signalCard');

    const buy = s.side === 'Buy';
    el('signalCard').className = 'card sig-card ' + (buy ? 'buy' : 'sell');
    el('sigSide').textContent = buy ? 'LONG' : 'SHORT';
    el('sigSide').className = buy ? 'side-long' : 'side-short';
    el('sigSymbol').textContent = s.symbol;
    el('sigRank').textContent = 'РАНГ ' + s.rank;
    el('sigRank').className = rankClass(s.rank);
    el('sigReason').textContent = s.reason || '';
    el('sigEntry').textContent = s.entryPrice;
    el('sigSl').textContent = s.stopLoss;
    el('sigTp').textContent = s.takeProfit;

    const risk = Math.abs(Number(s.entryPrice) - Number(s.stopLoss));
    const tp = Math.abs(Number(s.takeProfit) - Number(s.entryPrice));
    const rr = risk > 0 ? tp / risk : 0;
    const stopPct = Number(s.entryPrice) > 0 ? risk / Number(s.entryPrice) * 100 : 0;
    const cost = (maker ? MAKER_FEE : TAKER_FEE + SLIP) + TAKER_FEE + SLIP;
    const drag = tp > 0 ? cost * Number(s.entryPrice) / tp * 100 : 0;

    el('sigCalc').innerHTML =
      '<div class="l"><span class="muted">Фактический R:R</span><b>1:' + fmt(rr, 2) + '</b></div>' +
      '<div class="l"><span class="muted">Стоп / TP</span><b>' + fmt(stopPct, 2) + '% / ' + fmt(stopPct * rr, 2) + '%</b></div>' +
      '<div class="l"><span class="muted">Издержки от TP</span><b class="' + (drag > 12 ? 'err' : drag > 6 ? 'warn' : 'ok') + '">' + fmt(drag, 1) + '%</b></div>';
  } else {
    activeSignalId = null;
    hide('signalCard');
    show('scannerEmptyCard');
    el('scannerStatusText').textContent = state.isRunning
      ? 'Сканер активен: отслеживаю спред ln(Alt/BTC), отклонение Z-Score и импульс BTC по 12 парам...'
      : 'Сканер остановлен. Нажмите «ЗАПУСТИТЬ СКАНЕР» для поиска точек входа.';
  }

  const positions = state.positions || [];
  el('posCnt').textContent = positions.length;
  el('positionsBox').innerHTML = positions.length ? positions.map(posCard).join('') : '<div class="empty">Открытых позиций нет</div>';
  renderTermKpis();
}

function setSeg(onId, offId, on, color) {
  el(onId).classList.toggle('active', on);
  el(offId).classList.toggle('active', !on);
  el(onId).classList.toggle(color || 'green', on);
  el(offId).classList.toggle(color || 'green', !on);
}

function renderFilterChips() {
  document.querySelectorAll('#filterChips .chip').forEach((c) => {
    const k = c.dataset.key;
    c.classList.toggle('on', state.filters[k] !== false);
  });
}

function posCard(p) {
  const buy = p.side === 'Buy';
  const entry = Number(p.entryPrice), sl = Number(p.stopLoss), tp = Number(p.takeProfit);
  const cur = Number(p.currentPrice || p.lastPrice || 0);
  const lo = Math.min(sl, tp), hi = Math.max(sl, tp);
  const span = hi - lo || 1;
  const entryPos = Math.max(0, Math.min(100, (entry - lo) / span * 100)).toFixed(1);

  let curHtml = '';
  if (cur > 0) {
    const pct = Math.max(0, Math.min(100, (cur - lo) / span * 100));
    const pnl = p.unrealizedPnl != null
      ? Number(p.unrealizedPnl)
      : (buy ? (cur - entry) * Number(p.quantity || 0) : (entry - cur) * Number(p.quantity || 0));
    const pnlR = p.unrealizedPnlR != null ? ' (' + signed(p.unrealizedPnlR, 2) + 'R)' : '';
    curHtml = '<b style="left:0;width:' + pct.toFixed(1) + '%"></b>' +
      '<div class="row" style="margin-top:6px"><span class="muted">Цена ' + fmt(cur, 4) + '</span>' +
      '<span class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '" style="font-weight:800">' + signed(pnl) + ' $' + pnlR + '</span></div>';
  }

  const be = p.partialTaken || Math.abs(sl - entry) < 1e-9;
  return '<div class="pos-card" data-pos="' + esc(p.symbol) + '">' +
    '<div class="row"><div><span class="' + (buy ? 'side-long' : 'side-short') + '">' + (buy ? 'LONG' : 'SHORT') + ' ' + esc(p.symbol) + '</span> ' +
    '<span class="' + rankClass(p.rank) + '">' + esc(p.rank) + '</span> ' +
    (p.partialTaken ? '<span class="rank-badge rank-B">PARTIAL</span> ' : '') +
    (be ? '<span class="rank-badge rank-Splus">BE</span> ' : '') +
    '<span class="rank-badge ' + (p.isPaper ? 'rank-C' : 'rank-B') + '">' + (p.isPaper ? 'PAPER' : 'LIVE') + '</span></div>' +
    '<button class="chip" data-close="' + esc(p.symbol) + '" type="button">Закрыть</button></div>' +
    '<div class="geo"><i style="left:' + entryPos + '%"></i>' + curHtml + '</div>' +
    '<div class="muted mono" style="margin-top:6px">Вход ' + esc(p.entryPrice) + ' · SL ' + esc(p.stopLoss) + ' · TP ' + esc(p.takeProfit) + '</div>' +
    (p.reason ? '<div class="note">' + esc(p.reason) + '</div>' : '') + '</div>';
}

function renderTermKpis() {
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  const tt = trades.filter((t) => new Date(t.closedAt || t.openedAt) >= today && t.closedAt);
  const pnl = tt.reduce((s, t) => s + Number(t.pnl || 0), 0);
  const wins = tt.filter((t) => Number(t.pnl) > 0).length;
  const wr = tt.length ? Math.round(wins / tt.length * 100) : 0;

  const closedAll = trades.filter((t) => t.closedAt);
  const allPnl = closedAll.reduce((s, t) => s + Number(t.pnl || 0), 0);

  el('termKpis').innerHTML =
    kpi('PnL сегодня', signed(pnl) + ' $', pnl >= 0 ? 'green' : 'red', tt.length + ' сделок') +
    kpi('WR сегодня', wr + '%', 'cyan', wins + '/' + tt.length) +
    kpi('Позиции', String((state.positions || []).length), 'gold', state.isRunning ? 'сканер ON' : 'сканер OFF') +
kpi('PnL всего', signed(allPnl) + ' $', allPnl >= 0 ? 'green' : 'red', closedAll.length + ' сделок');
}
function renderTradesPreview() {
  const recent = trades.filter((t) => t.closedAt).slice(0, 5);
  el('tradesPreview').innerHTML = recent.length
    ? recent.map((t) => {
        const pnl = Number(t.pnl || 0);
        return '<div class="lock-row" data-trade="' + esc(t.id) + '" style="cursor:pointer">' +
          '<div><span class="' + (t.side === 'Buy' ? 'side-long' : 'side-short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</span> <b>' + esc(t.symbol) + '</b>' +
          '<div class="muted">' + esc(t.reason || '—') + '</div></div>' +
          '<b class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '">' + signed(pnl) + ' $</b></div>';
      }).join('')
    : '<div class="empty">Закрытых сделок пока нет</div>';
}

async function control(patch, undoPatch) {
const prev = { ...state };
state = { ...state, ...patch };
renderState();
updateMainButton();
haptic('light');
const { ok, data } = await apiJson('/api/control', patch);
if (!ok) {
state = prev;
renderState();
updateMainButton();
toast(data.error || 'Не удалось выполнить действие');
haptic('error');
return;
}
if (undoPatch) toast('Готово', { label: 'Отменить', fn: () => control(undoPatch) });
await refreshState();
}
async function setSetting(patch, undoPatch, label) {
const prev = { ...state, filters: { ...state.filters } };
state = { ...state, ...patch };
renderState();
haptic('light');
const { ok, data } = await apiJson('/api/settings', patch);
if (!ok) {
state = prev;
renderState();
toast(data.error || 'Ошибка настройки');
haptic('error');
return;
}
if (undoPatch && label) toast(label, { label: 'Отменить', fn: () => setSetting(undoPatch, null, null) });
await refreshState();
}
async function toggleFilter(key, val) {
const prev = { ...state.filters };
state.filters = { ...state.filters, [key]: val };
renderFilterChips();
haptic('light');
const { ok, data } = await apiJson('/api/settings', { [key]: val });
if (!ok) {
state.filters = prev;
renderFilterChips();
toast(data.error || 'Ошибка фильтра');
haptic('error');
return;
}
toast((FILTER_LABELS[key] || key) + (val ? ' включён' : ' выключен'), { label: 'Отменить', fn: () => toggleFilter(key, !val) });
}
async function acceptSignal() {
if (!activeSignalId) return;
const id = activeSignalId;
activeSignalId = null;
state.pendingSignal = null;
renderState();
updateMainButton();
const { ok, data } = await apiJson('/api/signals/' + encodeURIComponent(id) + '/accept', {});
toast(ok ? (data.message || 'Ордер отправлен') : (data.error || 'Ошибка входа'));
haptic(ok ? 'success' : 'error');
refreshAll();
}
async function skipSignal() {
if (!activeSignalId) return;
const id = activeSignalId;
activeSignalId = null;
state.pendingSignal = null;
renderState();
updateMainButton();
await apiJson('/api/signals/' + encodeURIComponent(id) + '/skip', {});
haptic('light');
refreshState();
}
function renderAnalytics() {
  const list = trades.filter((t) => t.closedAt).slice().reverse();
  const n = list.length;
  el('eqRange').textContent = n
    ? (new Date(list[0].closedAt).toLocaleDateString('ru-RU') + ' → ' + new Date(list[n - 1].closedAt).toLocaleDateString('ru-RU'))
    : 'нет данных';

  let eq = 0, peak = 0, maxDd = 0;
  const curve = [];
  list.forEach((t) => {
    const p = Number(t.pnl || 0);
    eq += p;
    peak = Math.max(peak, eq);
    maxDd = Math.max(maxDd, peak - eq);
    curve.push({ t: t.closedAt, v: eq, sym: t.symbol, pnl: p });
  });
  eqCurve = curve;
  drawEquity(curve);

  const pnls = list.map((t) => Number(t.pnl || 0));
  const total = pnls.reduce((s, x) => s + x, 0);
  const wins = pnls.filter((x) => x > 0);
  const losses = pnls.filter((x) => x <= 0);
  const wr = n ? (wins.length / n * 100) : 0;
  const avgW = wins.length ? wins.reduce((s, x) => s + x, 0) / wins.length : 0;
  const avgL = losses.length ? losses.reduce((s, x) => s + x, 0) / losses.length : 0;
  const pf = losses.length && avgL !== 0 ? Math.abs(wins.reduce((s, x) => s + x, 0) / losses.reduce((s, x) => s + x, 0)) : (wins.length ? Infinity : 0);

  el('anKpis').innerHTML =
    kpi('Сделок', String(n), '', 'закрытых') +
    kpi('Win Rate', fmt(wr, 1) + '%', wr >= 40 ? 'green' : 'gold', wins.length + 'W / ' + losses.length + 'L') +
    kpi('Profit Factor', pf === Infinity ? '∞' : fmt(pf, 2), pf >= 1.3 ? 'green' : 'red', 'avg ' + signed(avgW) + ' / ' + signed(avgL)) +
    kpi('Max Drawdown', '-' + fmt(maxDd) + ' $', 'red', 'итог ' + signed(total) + ' $');

  el('bySymbol').innerHTML = groupRows(list, (t) => t.symbol);
  el('byReason').innerHTML = groupRows(list, (t) => t.reason || '—');
}

function groupRows(list, keyFn) {
  if (!list.length) return '<div class="empty">Нет данных</div>';
  const m = new Map();
  list.forEach((t) => {
    const k = keyFn(t);
    const o = m.get(k) || { n: 0, w: 0, pnl: 0 };
    const p = Number(t.pnl || 0);
    o.n++;
    if (p > 0) o.w++;
    o.pnl += p;
    m.set(k, o);
  });
  const arr = [...m.entries()].sort((a, b) => b[1].pnl - a[1].pnl).slice(0, 12);
  return arr.map(([k, o]) =>
    '<div class="lock-row"><div><b>' + esc(k) + '</b><div class="muted">' + o.n + ' сд. · WR ' + Math.round(o.w / o.n * 100) + '%</div></div>' +
    '<b class="mono ' + (o.pnl >= 0 ? 'ok' : 'err') + '">' + signed(o.pnl) + ' $</b></div>'
  ).join('');
}

function drawEquity(curve) {
  const cv = el('eqCanvas');
  if (!cv) return;
  const box = cv.parentElement;
  const w = box.clientWidth || 320, h = box.clientHeight || 160;
  const dpr = window.devicePixelRatio || 1;
  cv.width = w * dpr;
  cv.height = h * dpr;
  const ctx = cv.getContext('2d');
  ctx.scale(dpr, dpr);
  ctx.clearRect(0, 0, w, h);

  if (!curve.length) {
    ctx.fillStyle = '#8692a6';
    ctx.font = '12px sans-serif';
    ctx.textAlign = 'center';
    ctx.fillText('Нет закрытых сделок', w / 2, h / 2);
    return;
  }

  const vals = curve.map((p) => p.v);
  const min = Math.min(0, ...vals), max = Math.max(0, ...vals);
  const pad = (max - min) * 0.14 || 1;
  const lo = min - pad, hi = max + pad;
  const X = (i) => 10 + i / Math.max(1, curve.length - 1) * (w - 20);
  const Y = (v) => h - 14 - (v - lo) / (hi - lo) * (h - 28);

  const zeroY = Y(0);
  ctx.strokeStyle = 'rgba(255,255,255,0.18)';
  ctx.setLineDash([4, 4]);
  ctx.beginPath();
  ctx.moveTo(10, zeroY);
  ctx.lineTo(w - 10, zeroY);
  ctx.stroke();
  ctx.setLineDash([]);

  const last = curve[curve.length - 1];
  const color = last.v >= 0 ? '#00f5a0' : '#ff4d6d';

  ctx.beginPath();
  curve.forEach((p, i) => { const x = X(i), y = Y(p.v); i ? ctx.lineTo(x, y) : ctx.moveTo(x, y); });
  ctx.strokeStyle = color;
  ctx.lineWidth = 2;
  ctx.stroke();

  ctx.lineTo(X(curve.length - 1), zeroY);
  ctx.lineTo(X(0), zeroY);
  ctx.closePath();
  ctx.fillStyle = last.v >= 0 ? 'rgba(0,245,160,0.12)' : 'rgba(255,77,109,0.12)';
  ctx.fill();

  ctx.fillStyle = color;
  ctx.beginPath();
  ctx.arc(X(curve.length - 1), Y(last.v), 4, 0, Math.PI * 2);
  ctx.fill();
}

function eqHover(e) {
  if (!eqCurve.length) return;
  const cv = el('eqCanvas');
  const r = cv.getBoundingClientRect();
  const clientX = e.touches ? e.touches[0].clientX : e.clientX;
  const x = clientX - r.left;
  const i = Math.max(0, Math.min(eqCurve.length - 1, Math.round((x - 10) / Math.max(1, r.width - 20) * (eqCurve.length - 1))));
  const p = eqCurve[i];
  const tip = el('eqTip');
  tip.innerHTML = esc(new Date(p.t).toLocaleDateString('ru-RU')) + ' · ' + esc(p.sym) +
    ' · <b class="' + (p.pnl >= 0 ? 'ok' : 'err') + '">' + signed(p.pnl) + '</b> · Σ ' + signed(p.v) + ' $';
  tip.style.left = Math.max(60, Math.min(r.width - 60, 10 + i / Math.max(1, eqCurve.length - 1) * (r.width - 20))) + 'px';
  tip.style.top = '12px';
  tip.style.opacity = 1;
}

function filteredTrades() {
  let list = trades.slice();
  const q = journal.q.trim().toLowerCase();
  if (q) list = list.filter((t) => (t.symbol || '').toLowerCase().includes(q) || (t.reason || '').toLowerCase().includes(q));
  if (journal.side !== 'all') list = list.filter((t) => t.side === journal.side);
  if (journal.mode !== 'all') list = list.filter((t) => journal.mode === 'paper' ? t.isPaper : !t.isPaper);

  const s = journal.sort;
  list.sort((a, b) => {
    if (s === 'date_asc') return new Date(a.closedAt || a.openedAt) - new Date(b.closedAt || b.openedAt);
    if (s === 'pnl_desc') return Number(b.pnl || 0) - Number(a.pnl || 0);
    if (s === 'pnl_asc') return Number(a.pnl || 0) - Number(b.pnl || 0);
    if (s === 'symbol') return String(a.symbol).localeCompare(String(b.symbol));
    return new Date(b.closedAt || b.openedAt) - new Date(a.closedAt || a.openedAt);
  });
  return list;
}

function tradeKey(t, i) { return String(t.id || (t.symbol + '|' + t.openedAt + '|' + i)); }

function renderJournal() {
  const list = filteredTrades();
  el('journalSub').textContent = list.length + ' из ' + trades.length;
  el('jSelCnt').textContent = journal.selected.size + ' выбрано';
  el('jEmpty').classList.toggle('hidden', list.length > 0);

  el('jBody').innerHTML = list.map((t, i) => {
    const k = tradeKey(t, i);
    const pnl = Number(t.pnl || 0);
    const sel = journal.selected.has(k);
    return '<tr class="' + (sel ? 'sel' : '') + '" data-k="' + esc(k) + '" data-i="' + i + '">' +
      '<td><span class="cbx ' + (sel ? 'on' : '') + '" data-sel="' + esc(k) + '">' + (sel ? '✓' : '') + '</span></td>' +
      '<td class="mono muted">' + esc(new Date(t.closedAt || t.openedAt).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</td>' +
      '<td><b>' + esc(t.symbol) + '</b></td>' +
      '<td class="' + (t.side === 'Buy' ? 'side-long' : 'side-short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</td>' +
      '<td class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '">' + (t.closedAt ? signed(pnl) + ' $' : 'OPEN') + '</td>' +
      '<td class="mono muted">' + esc(t.entry) + ' → ' + esc(t.exit ?? '—') + '</td>' +
      '<td>' + (t.isPaper ? 'PAPER' : 'LIVE') + '</td></tr>';
  }).join('');
}

function renderViewsSelect() {
  el('jViews').innerHTML = '<option value="">Сохранённые виды...</option>' +
    savedViews.map((v, i) => '<option value="' + i + '">' + esc(v.name) + '</option>').join('');
}

function saveView() {
  const name = prompt('Название вида (фильтры + сортировка):');
  if (!name || !name.trim()) return;
  savedViews.push({ name: name.trim(), q: journal.q, side: journal.side, mode: journal.mode, sort: journal.sort });
  localStorage.setItem('apex_views', JSON.stringify(savedViews));
  renderViewsSelect();
  toast('Вид сохранён');
  haptic('success');
}

function applyView(i) {
  const v = savedViews[i];
  if (!v) return;
  journal.q = v.q || '';
  journal.side = v.side || 'all';
  journal.mode = v.mode || 'all';
  journal.sort = v.sort || 'date_desc';
  el('jSearch').value = journal.q;
  el('jSide').value = journal.side;
  el('jMode').value = journal.mode;
  el('jSort').value = journal.sort;
  renderJournal();
  toast('Вид применён: ' + v.name);
}

function exportCsv(rows, name) {
  const head = ['id', 'openedAt', 'closedAt', 'symbol', 'side', 'qty', 'entry', 'exit', 'pnl', 'reason', 'isPaper'];
  const csv = [head.join(',')].concat(rows.map((t) => head.map((h) => '"' + String(t[h] ?? '').replace(/"/g, '""') + '"').join(','))).join('\n');
  const blob = new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = name;
  a.click();
  URL.revokeObjectURL(a.href);
  toast('Экспортировано: ' + rows.length + ' сделок');
  haptic('success');
}

function openDrawer(title, html) {
  el('drawerTitle').textContent = title;
  el('drawerBody').innerHTML = html;
  el('drawer').classList.add('on');
  el('drawerScrim').classList.add('on');
  drawerOpen = true;
  updateMainButton();
}

function closeDrawer() {
  el('drawer').classList.remove('on');
  el('drawerScrim').classList.remove('on');
  drawerOpen = false;
  updateMainButton();
}

function openTradeDrawer(t) {
  const buy = t.side === 'Buy';
  const pnl = Number(t.pnl || 0);
  const row = (k, v) => '<div class="lock-row"><span class="muted">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>';
  openDrawer('Сделка · ' + t.symbol,
    '<div class="grid g2" style="margin-bottom:10px">' +
      kpi('Сторона', buy ? 'LONG' : 'SHORT', buy ? 'green' : 'red') +
      kpi('PnL', t.closedAt ? signed(pnl) + ' $' : 'ОТКРЫТА', pnl >= 0 ? 'green' : 'red') +
    '</div>' +
    row('Режим', t.isPaper ? 'PAPER' : 'LIVE') +
    row('Количество', t.qty ?? '—') +
    row('Цена входа', t.entry) +
    row('Цена выхода', t.exit ?? '—') +
    row('Открыта', new Date(t.openedAt).toLocaleString('ru-RU')) +
    (t.closedAt ? row('Закрыта', new Date(t.closedAt).toLocaleString('ru-RU')) : '') +
    (t.reason ? '<div class="note">' + esc(t.reason) + '</div>' : '')
  );
}

function openBt() {
el('btModal').classList.add('on');
el('btScrim').classList.add('on');
btOpen = true;
updateMainButton();
}
function closeBt() {
el('btModal').classList.remove('on');
el('btScrim').classList.remove('on');
btOpen = false;
updateMainButton();
}
async function runBt() {
  const b = el('btRunBtn');
  b.disabled = true;
  b.textContent = 'Загружаю свечи и считаю...';
  try {
    const { ok, data: d } = await apiJson('/api/backtest', {});
    if (!ok) {
      toast(d.error || 'Ошибка бэктеста');
      haptic('error');
      return;
    }
    el('btTotalRr').textContent = signed(d.totalR, 1) + ' R';
    el('btWr').textContent = (d.winRate ?? 0) + '%';
    el('btAvgR').textContent = d.avgR != null ? signed(d.avgR, 2) + ' R' : '—';
    el('btDd').textContent = '-' + fmt(d.maxDrawdownR, 1) + ' R';

    let meta = (d.totalTrades ?? 0) + ' сделок · ' + (d.timeframePair || state.timeframePair);
    let days = 0;
    if (d.fromUtc && d.toUtc) {
      days = Math.round((new Date(d.toUtc) - new Date(d.fromUtc)) / 86400000);
      meta += ' · ' + days + ' дн.';
    }
    el('btMeta').textContent = meta;

    const extra = [];
    if (d.profitFactor != null) extra.push(['Profit Factor', fmt(d.profitFactor, 2)]);
    if (d.expectancyR != null) extra.push(['Матожидание', signed(d.expectancyR, 3) + ' R']);
    if (d.maxConsecutiveLosses != null) extra.push(['Макс. серия убытков', String(d.maxConsecutiveLosses)]);
    if (d.openAtEnd) extra.push(['Не закрыто на конец', String(d.openAtEnd)]);
    if (d.minRank) extra.push(['Мин. ранг входа', String(d.minRank)]);
    if (d.rawSignals != null) extra.push(['Всех сетапов найдено', String(d.rawSignals)]);
    if (d.skippedByRules) extra.push(['Отсеяно лимитами/фильтрами', String(d.skippedByRules)]);
    const extraHtml = extra.map(([k, v]) => '<div class="l"><span class="muted">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>').join('');
    let warn = days && days < 60
      ? '<div class="note warn">Короткая выборка (' + days + ' дн.): выводы ненадёжны, это один рыночный режим.</div>'
      : '';
    if ((d.totalTrades ?? 0) < 100)
      warn += '<div class="note warn">Мало сделок (' + (d.totalTrades ?? 0) + '): результат сильно зависит от случая, нужно хотя бы 100.</div>';

    const ranks = d.ranks || [];
    const ranksHtml = ranks.map((r) =>
      '<div class="lock-row"><div><span class="' + rankClass(r.rank) + '">РАНГ ' + esc(r.rank) + '</span> <span class="muted">' + esc(r.trades) + ' сд.</span></div>' +
      '<b class="mono">WR ' + esc(r.winRate) + '% · ' + signed(r.totalR, 1) + ' R</b></div>'
    ).join('') || '<div class="empty">Сетапов на отрезке не найдено</div>';
    const ranksTitle = ranks.length ? '<div class="muted" style="margin-top:8px">Качество рангов (все сетапы, без портфельных лимитов)</div>' : '';
    el('btRanks').innerHTML = extraHtml + warn + ranksTitle + ranksHtml;
    haptic('success');
  } finally {
    b.textContent = 'Запустить на свечах Bybit';
    b.disabled = false;
  }
}

function confirmDialog(title, text, onOk) {
el('confirmTitle').textContent = title;
el('confirmText').textContent = text;
confirmCb = onOk;
show('confirmModal');
updateMainButton();
}
function renderCalculator() {
  const rr = Number(el('calcRr').value);
  const stopPct = Number(el('calcStop').value);
  const frac = Number(el('calcFrac').value) / 100;
  const pr = Number(el('calcPr').value);
  el('calcRrV').textContent = fmt(rr, 1);
  el('calcStopV').textContent = fmt(stopPct, 2) + '%';
  el('calcFracV').textContent = Math.round(frac * 100) + '%';
  el('calcPrV').textContent = fmt(pr, 1) + 'R';
  const entryFee = state.useMakerEntry ? MAKER_FEE : TAKER_FEE + SLIP;
  const exitFee = TAKER_FEE + SLIP;
  const costPct = (entryFee + exitFee) * 100;
  const tpPct = stopPct * rr;
  const drag = tpPct > 0 ? costPct / tpPct * 100 : 0;
  const costR = stopPct > 0 ? costPct / stopPct : 0;
  const winR = frac * pr + (1 - frac) * rr - costR;
  const lossR = 1 + costR;
  const beWr = winR + lossR > 0 ? lossR / (winR + lossR) * 100 : 100;
  const line = (k, v, cls) => '<div class="l"><span class="muted">' + k + '</span><b class="mono ' + (cls || '') + '">' + v + '</b></div>';
  el('calcOut').innerHTML =
    line('TP дистанция', fmt(tpPct, 2) + '%') +
    line('Комиссии + слиппедж', fmt(costPct, 3) + '% (' + fmt(costR, 2) + 'R)') +
    line('Издержки от TP', fmt(drag, 1) + '%', drag > 12 ? 'err' : drag > 6 ? 'warn' : 'ok') +
    line('Чистый выигрыш / проигрыш', '+' + fmt(winR, 2) + 'R / -' + fmt(lossR, 2) + 'R') +
    line('Точка безубытка (WR)', fmt(beWr, 1) + '%');
}

async function loadProfile() {
const res = await apiFetch('/api/profile');
if (!res.ok) return;
const p = await res.json();
el('profName').textContent = p.username;
el('profPlanBadge').textContent = p.plan;
el('profSubStatus').textContent = p.hasAccess ? 'Доступ к торговле открыт' : 'Требуется подписка';
el('profWr').textContent = p.winRate + '%';
el('profTrades').textContent = p.tradesCount;
el('profRr').textContent = (p.netRr >= 0 ? '+' : '') + p.netRr + ' R';
el('valApiKey').textContent = p.hasApiKey ? '•••••••••••• (сохранён)' : 'Не задан';
el('valTgChat').textContent = p.hasTgChat ? 'Привязан' : 'Не привязан';
el('btnClearKeys').classList.toggle('hidden', !p.hasApiKey);
  detectAdmin();
}
async function loadPlans() {
  const res = await apiFetch('/api/plans');
  if (!res.ok) return;
  const plans = await res.json();
  el('plansList').innerHTML = (plans || []).map((pl) =>
    '<div class="lock-row"><div><b>' + esc(pl.planName) + '</b> <span class="muted">(' + (pl.durationDays ? esc(pl.durationDays) + ' дн.' : 'бессрочно') + ')</span>' +
    '<div class="muted">' + esc(pl.description || '') + '</div></div>' +
    '<b class="mono">' + esc(pl.priceRUB) + ' ₽</b></div>'
  ).join('') || '<div class="empty">Тарифов пока нет</div>';
}

// ---------- Админ-панель (права определяются сервером по роли в БД) ----------
const admState = { isAdmin: false, isSuper: false, plans: [], timer: null };

async function detectAdmin() {
  const r = await apiJson('/api/admin/users?take=1');
  admState.isAdmin = r.ok;
  admState.isSuper = false;
  if (r.ok) {
    const a = await apiJson('/api/admin/audit?take=1');
    admState.isSuper = a.ok;
  }
  el('adminCard').classList.toggle('hidden', !admState.isAdmin);
  el('adminAuditCard').classList.toggle('hidden', !admState.isSuper);
  el('admRole').textContent = admState.isSuper ? 'SUPERADMIN' : 'ADMIN';
  if (admState.isAdmin) {
    await loadAdminPlans();
    await loadAdminUsers();
  }
}

async function loadAdminPlans() {
  const r = await apiJson('/api/admin/plans');
  if (!r.ok || !Array.isArray(r.data)) return;
  admState.plans = r.data;
  el('admPlan').innerHTML = r.data
    .filter((p) => p.durationDays || admState.isSuper)
    .map((p) => '<option value="' + esc(p.planName) + '">' + esc(p.planName) + (p.durationDays ? ' (' + esc(p.durationDays) + ' дн.)' : ' (безлимит)') + '</option>')
    .join('');
}

async function loadAdminUsers() {
  const q = el('admSearch').value.trim();
  const r = await apiJson('/api/admin/users?take=50' + (q ? '&q=' + encodeURIComponent(q) : ''));
  if (!r.ok || !Array.isArray(r.data)) { el('admUsers').innerHTML = '<div class="empty">Нет доступа</div>'; return; }
  if (!r.data.length) { el('admUsers').innerHTML = '<div class="empty">Никого не найдено</div>'; return; }
  el('admUsers').innerHTML = r.data.map((u) => {
    const until = u.plan === 'PRIVATE LIFETIME' ? 'бессрочно' : (u.planExpiresAt ? 'до ' + new Date(u.planExpiresAt).toLocaleDateString('ru-RU') : '—');
    const roleBadge = u.role === 'SuperAdmin' ? '<span class="rank-badge rank-SS">SUPER</span> ' : (u.role === 'Admin' ? '<span class="rank-badge rank-A">ADMIN</span> ' : '');
    const canRole = admState.isSuper && u.role !== 'SuperAdmin';
    return '<div class="lock-row" data-uid="' + esc(u.id) + '" data-name="' + esc(u.username) + '" style="align-items:flex-start">' +
      '<div style="min-width:0"><b>' + esc(u.username) + '</b> ' + roleBadge +
      '<span class="pill ' + (u.active ? 'green' : '') + '" style="margin-left:4px">' + (u.active ? 'АКТИВЕН' : 'НЕТ ДОСТУПА') + '</span>' +
      '<div class="muted">#' + esc(u.id) + (u.telegramUsername ? ' · @' + esc(u.telegramUsername) : '') + ' · ' + esc(u.plan) + ' · ' + esc(until) + '</div></div>' +
      '<div class="chips" style="justify-content:flex-end">' +
        '<button class="chip" data-act="grant" type="button">Выдать</button>' +
        '<button class="chip" data-act="revoke" type="button">Отозвать</button>' +
        (canRole ? '<button class="chip" data-act="role" data-role="' + (u.role === 'Admin' ? 'User' : 'Admin') + '" type="button">' + (u.role === 'Admin' ? 'Снять админа' : 'Сделать админом') + '</button>' : '') +
      '</div></div>';
  }).join('');
}

async function admAction(act, row, btn) {
  const userId = Number(row.dataset.uid);
  const name = row.dataset.name;
  const msg = el('admMsg');
  const show = (r) => {
    msg.className = 'note ' + (r.ok ? 'ok' : 'err');
    msg.textContent = r.data.message || r.data.error || (r.ok ? 'Готово' : 'Ошибка');
    haptic(r.ok ? 'success' : 'error');
    loadAdminUsers();
  };
  if (act === 'grant') {
    const plan = el('admPlan').value;
    confirmDialog('Выдать тариф?', plan + ' → ' + name, async () => {
      hide('confirmModal');
      show(await apiJson('/api/admin/grant', { userId, planName: plan }));
    });
  } else if (act === 'revoke') {
    confirmDialog('Отозвать подписку?', name, async () => {
      hide('confirmModal');
      show(await apiJson('/api/admin/revoke', { userId }));
    });
  } else if (act === 'role') {
    const role = btn.dataset.role;
    confirmDialog('Изменить роль?', name + ' → ' + role, async () => {
      hide('confirmModal');
      show(await apiJson('/api/admin/role', { userId, role }));
    });
  }
}

async function loadAudit() {
  const r = await apiJson('/api/admin/audit?take=50');
  if (!r.ok || !Array.isArray(r.data)) { el('admAudit').innerHTML = '<div class="empty">Нет доступа</div>'; return; }
  el('admAudit').innerHTML = r.data.length ? r.data.map((a) =>
    '<div class="lock-row" style="align-items:flex-start"><div><b>' + esc(a.action) + '</b> <span class="muted">#' + esc(a.actorUserId) + ' → ' + (a.targetUserId != null ? '#' + esc(a.targetUserId) : '—') + '</span>' +
    '<div class="muted">' + esc(a.details || '') + '</div></div>' +
    '<span class="muted mono">' + esc(new Date(a.createdAt + (String(a.createdAt).endsWith('Z') ? '' : 'Z')).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</span></div>'
  ).join('') : '<div class="empty">Записей нет</div>';
}

document.addEventListener('DOMContentLoaded', async () => {
initTelegram();
renderSound();
el('tabLogin').onclick = () => setAuthMode('login');
el('tabReg').onclick = () => setAuthMode('register');
el('authSubmitBtn').onclick = submitAuth;
el('btnForgot').onclick = () => {
  const box = el('authRecKey');
  const on = box.classList.toggle('hidden') === false;
  el('authPass').placeholder = on ? 'Новый пароль (от 8 символов)' : 'Пароль (от 8 символов)';
  el('authSubmitBtn').textContent = on ? 'Восстановить доступ' : 'Войти в терминал';
  el('authErr').textContent = on ? 'Укажите логин, ключ восстановления и новый пароль' : '';
};
el('authPass').addEventListener('keydown', (e) => { if (e.key === 'Enter') submitAuth(); });
document.querySelectorAll('#bottomDock button').forEach((b) => b.onclick = () => switchTab(b.dataset.tab));
el('soundBtn').onclick = () => {
soundOn = !soundOn;
localStorage.setItem('apex_sound', soundOn ? '1' : '0');
renderSound();
if (soundOn) beep('open');
toast(soundOn ? 'Звук включён' : 'Звук выключен');
};
el('killBtn').onclick = () => confirmDialog('PANIC', 'Остановить сканер и закрыть все открытые позиции по рынку?', async () => {
hide('confirmModal');
const symbols = (state.positions || []).map((p) => p.symbol);
await control({ isRunning: false });
for (const s of symbols) await apiJson('/api/positions/' + encodeURIComponent(s) + '/close', {});
toast('🛑 Сканер остановлен, закрыто: ' + symbols.length);
haptic('warning');
refreshAll();
});
el('startStopBtn').onclick = () => control({ isRunning: !state.isRunning });
el('modeAutoBtn').onclick = () => control({ isAutoMode: true }, { isAutoMode: false });
el('modeSemiBtn').onclick = () => control({ isAutoMode: false }, { isAutoMode: true });
el('modePaperBtn').onclick = () => control({ liveMode: false }, { liveMode: true });
el('modeLiveBtn').onclick = () => confirmDialog('Включить LIVE?', 'Ордера будут выставляться на реальный счёт Bybit.', () => {
hide('confirmModal');
control({ liveMode: true }, { liveMode: false });
});
el('makerOnBtn').onclick = () => setSetting({ useMakerEntry: true }, { useMakerEntry: false }, 'Maker-вход включён');
el('makerOffBtn').onclick = () => setSetting({ useMakerEntry: false }, { useMakerEntry: true }, 'Market-вход включён');
el('btnAccept').onclick = acceptSignal;
el('btnSkip').onclick = skipSignal;
el('positionsBox').addEventListener('click', (e) => {
const close = e.target.closest('[data-close]');
if (close) {
const sym = close.dataset.close;
confirmDialog('Закрыть ' + sym + '?', 'Позиция будет закрыта по рынку.', async () => {
hide('confirmModal');
await apiJson('/api/positions/' + encodeURIComponent(sym) + '/close', {});
refreshAll();
});
}
});
el('tradesPreview').addEventListener('click', (e) => {
const row = e.target.closest('[data-trade]');
if (!row) return;
const t = trades.find((x) => String(x.id) === row.dataset.trade);
if (t) openTradeDrawer(t);
});
document.querySelectorAll('#tfChips .chip').forEach((c) => c.onclick = () => setSetting({ timeframePair: c.dataset.tf }, { timeframePair: state.timeframePair }, 'ТФ: ' + c.dataset.tf));
document.querySelectorAll('#rankChips .chip').forEach((c) => c.onclick = () => setSetting({ minRank: c.dataset.r }, { minRank: state.minRank }, 'Ранг: ' + c.dataset.r));
document.querySelectorAll('#filterChips .chip').forEach((c) => c.onclick = () => toggleFilter(c.dataset.key, !c.classList.contains('on')));
['calcRr', 'calcStop', 'calcFrac', 'calcPr'].forEach((id) => el(id).addEventListener('input', renderCalculator));
el('jSearch').oninput = (e) => { journal.q = e.target.value; renderJournal(); };
el('jSide').onchange = (e) => { journal.side = e.target.value; renderJournal(); };
el('jMode').onchange = (e) => { journal.mode = e.target.value; renderJournal(); };
el('jSort').onchange = (e) => { journal.sort = e.target.value; renderJournal(); };
el('jViews').onchange = (e) => { if (e.target.value !== '') applyView(Number(e.target.value)); };
el('jSaveView').onclick = saveView;
el('jExport').onclick = () => exportCsv(filteredTrades(), 'apex-journal.csv');
el('jSelAll').onclick = () => { filteredTrades().forEach((t, i) => journal.selected.add(tradeKey(t, i))); renderJournal(); };
el('jSelNone').onclick = () => { journal.selected.clear(); renderJournal(); };
el('jExportSel').onclick = () => {
const sel = filteredTrades().filter((t, i) => journal.selected.has(tradeKey(t, i)));
if (!sel.length) { toast('Сначала выберите сделки'); return; }
exportCsv(sel, 'apex-selected.csv');
};
el('jBody').addEventListener('click', (e) => {
const sel = e.target.closest('[data-sel]');
if (sel) {
e.stopPropagation();
const k = sel.dataset.sel;
journal.selected.has(k) ? journal.selected.delete(k) : journal.selected.add(k);
renderJournal();
return;
}
const tr = e.target.closest('tr[data-i]');
if (!tr) return;
const t = filteredTrades()[Number(tr.dataset.i)];
if (t) openTradeDrawer(t);
});
document.querySelectorAll('.tbl th.s').forEach((th) => th.onclick = () => {
const s = th.dataset.sort;
journal.sort = s === 'pnl' ? (journal.sort === 'pnl_desc' ? 'pnl_asc' : 'pnl_desc') : s === 'symbol' ? 'symbol' : (journal.sort === 'date_desc' ? 'date_asc' : 'date_desc');
el('jSort').value = journal.sort;
renderJournal();
});
el('drawerClose').onclick = closeDrawer;
el('drawerScrim').onclick = closeDrawer;
el('openBt').onclick = openBt;
el('btnCloseBt').onclick = closeBt;
el('btScrim').onclick = closeBt;
el('btRunBtn').onclick = runBt;
el('eqCanvas').addEventListener('mousemove', eqHover);
el('eqCanvas').addEventListener('touchmove', eqHover, { passive: true });
el('eqCanvas').addEventListener('mouseleave', () => { el('eqTip').style.opacity = 0; });
window.addEventListener('resize', () => { if (activeTab === 'analytics') drawEquity(eqCurve); });
  el('admSearch').addEventListener('input', () => { clearTimeout(admState.timer); admState.timer = setTimeout(loadAdminUsers, 350); });
  el('admUsers').addEventListener('click', (e) => {
    const btn = e.target.closest('[data-act]');
    const row = e.target.closest('[data-uid]');
    if (btn && row) admAction(btn.dataset.act, row, btn);
  });
  el('btnAudit').onclick = loadAudit;
  el('btnAdmGrant').onclick = async () => {
const targetUser = el('admTarget').value.trim();
if (!targetUser) return;
const { ok, data } = await apiJson('/api/admin/grant', { targetUser, planName: el('admPlan').value });
el('admMsg').className = 'note ' + (ok ? 'ok' : 'err');
el('admMsg').textContent = data.message || data.error || (ok ? 'Готово' : 'Ошибка');
haptic(ok ? 'success' : 'error');
};
const openReveal = () => { el('revealErr').textContent = ''; el('revealPassInput').value = ''; show('revealModal'); };
el('eye1').onclick = openReveal;
el('eye2').onclick = openReveal;
el('btnCancelReveal').onclick = () => hide('revealModal');
el('btnDoReveal').onclick = async () => {
const { ok, data } = await apiJson('/api/profile/reveal', { password: el('revealPassInput').value });
if (!ok) { el('revealErr').textContent = data.error || 'Неверный пароль'; haptic('error'); return; }
el('valApiKey').textContent = data.bybitApiKey;
el('valTgChat').textContent = data.telegramChat;
hide('revealModal');
setTimeout(loadProfile, 8000);
};
el('btnEditKeys').onclick = () => { el('keysMsg').textContent = ''; show('editKeysModal'); };
el('btnCancelKeys').onclick = () => hide('editKeysModal');
el('btnDoSaveKeys').onclick = async () => {
const btn = el('btnDoSaveKeys');
btn.disabled = true;
el('keysMsg').className = 'note';
el('keysMsg').textContent = 'Сохраняю и проверяю на бирже...';
try {
const { ok, data } = await apiJson('/api/profile/keys', {
bybitApiKey: el('inApiKey').value,
bybitApiSecret: el('inApiSecret').value
});
if (!ok) { el('keysMsg').className = 'note err'; el('keysMsg').textContent = data.error || 'Ошибка'; haptic('error'); return; }
el('inApiKey').value = '';
el('inApiSecret').value = '';
hide('editKeysModal');
toast(data.verified ? '✅ ' + data.message : '⚠️ ' + data.message + (data.warning ? ': ' + data.warning : ''));
haptic('success');
loadProfile();
refreshState();
} finally {
btn.disabled = false;
}
};
el('btnClearKeys').onclick = () => confirmDialog('Удалить ключи Bybit?', 'Ключи будут удалены с сервера. LIVE-торговля станет недоступна.', async () => {
hide('confirmModal');
const { data } = await apiJson('/api/profile/keys/clear', {});
toast(data.message || 'Готово');
loadProfile();
refreshState();
});
el('btnLinkTg').onclick = async () => {
const { ok, data } = await apiJson('/api/telegram/link-code', {});
if (!ok) { toast(data.error || 'Ошибка'); return; }
el('tgLinkCode').textContent = '/link ' + data.code;
el('tgLinkText').textContent = data.botEnabled
? 'Откройте бота' + (data.bot ? ' @' + data.bot : '') + ' в Telegram и отправьте команду (код действует ' + data.minutes + ' минут):'
: 'Отправьте боту в Telegram команду:';
show('tgLinkBox');
if (tg && tg.openTelegramLink && data.bot) {
try { tg.openTelegramLink('https://t.me/' + data.bot.replace('@', '') + '?start=link_' + data.code); } catch {}
}
};
el('copyTgCode').onclick = async () => {
try { await navigator.clipboard.writeText(el('tgLinkCode').textContent); toast('Скопировано'); }
catch { toast(el('tgLinkCode').textContent); }
};
el('confirmOk').onclick = () => { const cb = confirmCb; confirmCb = null; if (cb) cb(); else hide('confirmModal'); updateMainButton(); };
el('confirmCancel').onclick = () => { confirmCb = null; hide('confirmModal'); updateMainButton(); };
el('btnLogout').onclick = logout;
document.addEventListener('keydown', (e) => {
if (e.key === 'Escape') { closeDrawer(); closeBt(); hide('confirmModal'); hide('revealModal'); hide('editKeysModal'); }
});
document.addEventListener('pointerdown', () => { if (soundOn && audioCtx && audioCtx.state === 'suspended') audioCtx.resume(); }, { once: true });
renderCalculator();
renderViewsSelect();
if (token) showTerminal();
else await tryTelegramAuth();
});

/* === HOTFIX 0.8.1: Защита кнопок от гонки запросов при высоком пинге === */
(function () {
  let lastClickTs = 0;
  let activePosts = 0;

  document.addEventListener('click', function (e) {
    const btn = e.target.closest('button');
    if (!btn) return;
    if (btn.closest('.seg') || btn.id === 'startStopBtn' || btn.id === 'killBtn') {
      lastClickTs = Date.now();
      if (btn.id === 'startStopBtn') {
        btn.style.opacity = '0.7';
        setTimeout(() => { btn.style.opacity = ''; }, 900);
      }
    }
  }, true);

  const origFetch = window.fetch;
  window.fetch = function (input, init) {
    const url = typeof input === 'string' ? input : (input && input.url) || '';
    const method = ((init && init.method) || 'GET').toUpperCase();

    if (method !== 'GET' && url.includes('/api/')) {
      activePosts++;
      lastClickTs = Date.now();
      return origFetch.apply(this, arguments).finally(() => {
        activePosts = Math.max(0, activePosts - 1);
        lastClickTs = Date.now();
      });
    }

    if (method === 'GET' && (url.includes('/api/state') || url.includes('/api/settings'))) {
      if (activePosts > 0 || (Date.now() - lastClickTs) < 2200) {
        return new Promise(() => {});
      }
    }

    return origFetch.apply(this, arguments);
  };
})();

/* === HOTFIX 0.8.2: Переключатель ПК / Моб + выдвижное меню === */
(function () {
  const sidebar = document.querySelector('.sidebar');
  const navList = document.querySelector('.nav-list');
  const topLeft = document.querySelector('.topbar-left') || document.querySelector('.topbar');
  if (!sidebar || !navList || !topLeft) return;

  // Переключатель ПК / Моб в шапке
  const sw = document.createElement('div');
  sw.className = 'view-sw';
  sw.innerHTML = '<button type="button" data-vm="pc">💻 ПК</button><button type="button" data-vm="mob">📱 Моб</button>';
  topLeft.appendChild(sw);

  // Кнопка выдвижного меню в нижней панели
  const menuBtn = document.createElement('button');
  menuBtn.type = 'button';
  menuBtn.className = 'mob-menu-btn';
  menuBtn.innerHTML = '<span>▲</span> <span id="mobCurTab">Терминал</span>';
  sidebar.insertBefore(menuBtn, navList);

  function setMode(mode) {
    const isMob = mode === 'mob';
    document.body.classList.toggle('mob-mode', isMob);
    sw.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.vm === mode));
    navList.classList.remove('open');
    localStorage.setItem('apex_view_mode', mode);
  }

  // Автовыбор при первом запуске (< 900px = Моб)
  const saved = localStorage.getItem('apex_view_mode');
  setMode(saved || (window.innerWidth <= 900 ? 'mob' : 'pc'));

  sw.addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-vm]');
    if (btn) setMode(btn.dataset.vm);
  });

  menuBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    const open = navList.classList.toggle('open');
    menuBtn.firstElementChild.textContent = open ? '▼' : '▲';
  });

  navList.addEventListener('click', (e) => {
    const tab = e.target.closest('button');
    if (!tab) return;
    const lbl = document.getElementById('mobCurTab');
    if (lbl) lbl.textContent = tab.textContent.trim();
    navList.classList.remove('open');
    menuBtn.firstElementChild.textContent = '▲';
  });

  document.addEventListener('click', (e) => {
    if (!navList.contains(e.target) && e.target !== menuBtn) {
      navList.classList.remove('open');
      menuBtn.firstElementChild.textContent = '▲';
    }
  });
})();
