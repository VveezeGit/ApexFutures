'use strict';

const UI = window.UI;

const el = (id) => document.getElementById(id);
const show = (id) => el(id)?.classList.remove('hidden');
const hide = (id) => el(id)?.classList.add('hidden');
const esc = (v) => String(v ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmt = (n, d = 2) => Number(n || 0).toLocaleString('ru-RU', { minimumFractionDigits: d, maximumFractionDigits: d });
const signed = (n, d = 2) => (Number(n) >= 0 ? '+' : '') + fmt(n, d);
const tg = window.Telegram && window.Telegram.WebApp ? window.Telegram.WebApp : null;
const toast = (msg, action) => UI.toast(msg, action);

function cssVar(name, fallback) {
  try {
    const v = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    return v || fallback;
  } catch { return fallback; }
}
function withAlpha(hex, a) {
  const m = String(hex).replace('#', '');
  if (m.length === 3) {
    return 'rgba(' + [parseInt(m[0] + m[0], 16), parseInt(m[1] + m[1], 16), parseInt(m[2] + m[2], 16)].join(',') + ',' + a + ')';
  }
  if (m.length === 6) {
    return 'rgba(' + [parseInt(m.slice(0, 2), 16), parseInt(m.slice(2, 4), 16), parseInt(m.slice(4, 6), 16)].join(',') + ',' + a + ')';
  }
  return 'rgba(0,245,160,' + a + ')';
}

let authMode = 'login';
let awaitingRecoveryAck = false;
let token = localStorage.getItem('apex_token') || '';
let pollTimer = null;
let activeSignalId = null;
let activeTab = 'terminal';
let soundOn = localStorage.getItem('apex_sound') !== '0';
let audioCtx = null;
let confirmCb = null;
let eqCurve = [];
let openModalId = null;
let curProfile = {};

let lastMutationAt = 0;
let activeMutations = 0;
let scannerReqInFlight = false;
let settingsDebounceTimer = null;
let pendingSettingsPatch = {};

let state = {
  isRunning: false, isAutoMode: true, liveMode: false, tradingMode: 'PAPER', useMakerEntry: false,
  timeframePair: '1h + 15m', minRank: 'A', targetRr: 2.0,
  wsConnected: false, lastTickSec: -1, mode: 'PAPER', hasKeys: false, hasLiveKeys: false, hasDemoKeys: false,
  tier: null,
  filters: { orderBook: true, rsi: true },
  scanLog: [], scan: null,
  positions: [], pendingSignal: null
};
let trades = [];
let analyticsModeFilter = 'all';
const isAborted = (t) => { const r = String(t.reason || ''); return r.includes('прервана перезапуском') || r.includes('[TEST]'); };
let journal = { q: '', side: 'all', mode: 'all', sort: 'date_desc', filterPnl: 'all', selected: new Set() };
let savedViews = [];
try { savedViews = JSON.parse(localStorage.getItem('apex_views') || '[]'); } catch { savedViews = []; }

const MAKER_FEE = 0.0002, TAKER_FEE = 0.00055, SLIP = 0.0001;

function getZVal(key) {
  if (state[key] !== undefined && state[key] !== null) return state[key];
  if (state.filters && state.filters[key] !== undefined && state.filters[key] !== null) return state.filters[key];
  return null;
}

function markMutation() { lastMutationAt = Date.now(); }
function isUiFrozen() { return activeMutations > 0 || (Date.now() - lastMutationAt) < 2200; }
function curMode() { return (state.tradingMode || state.mode || (state.liveMode ? 'LIVE' : 'PAPER')).toUpperCase(); }

function initTelegram() {
  if (!tg) return;
  try {
    tg.ready();
    tg.expand();
    if (tg.setHeaderColor) tg.setHeaderColor('#070a10');
    if (tg.setBackgroundColor) tg.setBackgroundColor('#070a10');
    if (tg.disableVerticalSwipes) tg.disableVerticalSwipes();
    const u = tg.initDataUnsafe && tg.initDataUnsafe.user;
    if (u && u.username && !el('authUser').value) el('authUser').value = u.username;
    if (tg.BackButton) {
      tg.BackButton.onClick(() => {
        if (openModalId) { closeAllModals(); confirmCb = null; if (token) renderState(); }
        else if (activeTab !== 'terminal') goTab('terminal');
        else tg.BackButton.hide();
      });
    }
    if (tg.MainButton) {
      tg.MainButton.setParams({ color: '#00f5a0', text_color: '#04130d', is_active: true, is_visible: false });
      tg.MainButton.onClick(() => { if (activeSignalId) acceptSignal(); });
    }
  } catch {}
}

function haptic(kind) {
  if (!tg || !tg.HapticFeedback) return;
  try {
    if (kind === 'error' || kind === 'success' || kind === 'warning') tg.HapticFeedback.notificationOccurred(kind);
    else tg.HapticFeedback.impactOccurred(kind || 'light');
  } catch {}
}

function updateMainButton() {
  if (!tg) return;
  if (tg.MainButton) {
    if (token && activeSignalId) {
      tg.MainButton.setParams({ text: '✅ ПРИНЯТЬ СИГНАЛ', color: '#00f5a0', text_color: '#04130d', is_visible: true, is_active: true });
    } else {
      tg.MainButton.hide();
    }
  }
  if (tg.BackButton) {
    if (token && (openModalId || activeTab !== 'terminal')) tg.BackButton.show();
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

const MODAL_IDS = ['confirmModal', 'btModal', 'tradeModal', 'revealModal', 'keysModal', 'viewNameModal'];
function openModal(id) {
  MODAL_IDS.forEach((m) => el(m).classList.toggle('hidden', m !== id));
  el('modalScrim').classList.remove('hidden');
  openModalId = id;
  updateMainButton();
}
function closeModal(id) {
  el(id).classList.add('hidden');
  if (openModalId === id) openModalId = null;
  if (!openModalId) el('modalScrim').classList.add('hidden');
  updateMainButton();
}
function closeAllModals() {
  MODAL_IDS.forEach((m) => el(m).classList.add('hidden'));
  el('modalScrim').classList.add('hidden');
  openModalId = null;
  updateMainButton();
}
function confirmDialog(title, text, onOk) {
  el('confirmTitle').textContent = title;
  el('confirmText').textContent = text;
  confirmCb = onOk;
  openModal('confirmModal');
}
function afterConfirmClose() {
  confirmCb = null;
  closeAllModals();
  if (token) renderState();
  updateMainButton();
}

async function apiFetch(url, options = {}) {
  const headers = { 'Content-Type': 'application/json', ...(options.headers || {}) };
  if (token) headers.Authorization = 'Bearer ' + token;
  const method = (options.method || 'GET').toUpperCase();
  const isMutation = method !== 'GET';
  if (isMutation) { activeMutations++; markMutation(); }
  try {
    let res = await fetch(url, { ...options, headers });
    if (res.status === 401 && token) {
      await new Promise((r) => setTimeout(r, 600));
      if (!token) return res;
      res = await fetch(url, { ...options, headers: { ...headers, Authorization: 'Bearer ' + token } });
      if (res.status === 401 && token) logout();
    }
    return res;
  } finally {
    if (isMutation) { activeMutations = Math.max(0, activeMutations - 1); markMutation(); }
  }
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
  el('authRecWrap').classList.add('hidden');
  awaitingRecoveryAck = false;
  el('authTabLogin').classList.toggle('active', mode === 'login');
  el('authTabReg').classList.toggle('active', mode === 'register');
  el('authSubmit').textContent = mode === 'login' ? 'Войти в терминал' : 'Создать аккаунт';
  hide('recoveryBox');
  el('authMsg').textContent = '';
}

async function submitAuth() {
  if (awaitingRecoveryAck) { showTerminal(); return; }
  const username = el('authUser').value.trim();
  const password = el('authPass').value;
  const err = el('authMsg');
  err.textContent = '';
  if (username.length < 3 || password.length < 8) {
    err.textContent = 'Введите логин (от 3 симв.) и пароль (от 8 симв.)';
    return;
  }
  el('authSubmit').disabled = true;
  try {
    const recMode = !el('authRecWrap').classList.contains('hidden');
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
      el('authSubmit').textContent = 'Я сохранил ключ — продолжить';
      awaitingRecoveryAck = true;
      haptic('success');
      return;
    }
    haptic('success');
    showTerminal();
  } catch {
    err.textContent = 'Сервер недоступен';
  } finally {
    el('authSubmit').disabled = false;
  }
}

async function tryTelegramAuth() {
  if (!tg || !tg.initData || token) return false;
  show('tgAutoStatus');
  try {
    const res = await fetch('/auth/telegram', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ initData: tg.initData })
    });
    if (!res.ok) { hide('tgAutoStatus'); return false; }
    const data = await res.json();
    if (data && data.token) {
      token = data.token;
      localStorage.setItem('apex_token', token);
      showTerminal();
      return true;
    }
  } catch {}
  hide('tgAutoStatus');
  return false;
}

function showTerminal() {
  el('authGate').classList.add('hide');
  hide('tgAutoStatus');
  goTab('terminal');
  refreshAll();
  if (!pollTimer) pollTimer = setInterval(() => { if (!document.hidden && token) refreshAll(); }, 4000);
  updateMainButton();
}

function logout() {
  token = '';
  localStorage.removeItem('apex_token');
  if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
  el('authGate').classList.remove('hide');
  setAuthMode('login');
  closeAllModals();
  activeSignalId = null;
  updateMainButton();
}

function goTab(tab) {
  activeTab = tab;
  if (window.__markTab) window.__markTab(tab);
  UI.switchTab(tab);
  if (tab === 'profile') { loadProfile(); loadPlans(); setTimeout(payMarkSeen, 3500); }
  if (tab === 'analytics' || tab === 'journal') {
    refreshTrades().then(() => {
      if (activeTab === 'analytics') renderAnalytics();
      if (activeTab === 'journal') renderJournal();
    });
  }
  if (tab === 'analytics') { renderAnalytics(); resumeSweep(); }
  if (tab === 'journal') renderJournal();
  if (tab === 'settings') syncControls();
  if (tab === 'app') loadPromoTab();
  updateMainButton();
  haptic('light');
}

let prevSignalId = null, prevPosCount = 0, prevTradeCount = 0, pollTick = 0;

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
  if (isUiFrozen()) return;
  const reqStartedAt = Date.now();
  try {
    const res = await apiFetch('/api/state');
    if (!res.ok) return;
    const data = await res.json();
    if (isUiFrozen() || lastMutationAt > reqStartedAt) return;
    const tMode = (data.tradingMode || data.mode || (data.liveMode ? 'LIVE' : 'PAPER')).toUpperCase();
    state = {
      ...state,
      ...data,
      tradingMode: tMode,
      mode: tMode,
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
    if ((state.positions || []).length > prevPosCount) { beep('open'); haptic('success'); }
    prevPosCount = (state.positions || []).length;
  } catch {}
}

async function refreshTrades() {
  try {
    const res = await apiFetch('/api/trades?limit=500');
    if (!res.ok) return;
    const list = await res.json();
    if (Array.isArray(list)) {
      if (list.length > prevTradeCount && prevTradeCount > 0) { beep('close'); haptic('light'); }
      prevTradeCount = list.length;
      trades = list;
      const badge = document.querySelector('.nav-btn[data-tab="journal"] .nav-badge');
      if (badge) { badge.textContent = list.length; badge.classList.toggle('hidden', !list.length); }
      renderTradesBody();
    }
  } catch {}
}

function updateScanBtn() {
  const b = el('scanBtn');
  if (!b) return;
  b.disabled = scannerReqInFlight;
  b.textContent = state.isRunning ? '⏸ ОСТАНОВИТЬ СКАНЕР' : '▶ ЗАПУСТИТЬ СКАНЕР';
  b.className = 'btn big ' + (state.isRunning ? 'btn-danger' : 'btn-acc');
}

function setKpi(id, value, opts = {}) {
  const e = el(id);
  if (!e) return;
  const dec = opts.dec ?? 0, pre = opts.prefix ?? '', suf = opts.suffix ?? '';
  e.dataset.count = String(value); e.dataset.dec = String(dec); e.dataset.prefix = pre; e.dataset.suffix = suf;
  e.textContent = pre + Number(value).toFixed(dec) + suf;
}

function setBar(id, pct) {
  const e = el(id);
  if (!e) return;
  const p = Math.max(0, Math.min(100, Number(pct) || 0));
  e.dataset.w = String(Math.round(p));
  e.style.width = p + '%';
}

function renderStrategyModules() {
  const modules = Array.isArray(state.strategyModules) ? state.strategyModules : [];
  const map = {
    btcDeviation: ['moduleBtcStatus', null],
    impulseReversal: ['moduleImpulseStatus', 'moduleImpulseCount'],
    postFundingReaction: ['moduleFundingStatus', 'moduleFundingCount'],
    rangeExpansion: ['moduleRangeStatus', 'moduleRangeCount']
  };
  for (const module of modules) {
    const ids = map[module.key];
    if (!ids) continue;
    const status = el(ids[0]);
    if (status) {
      const label = module.key === 'btcDeviation'
        ? 'ОСНОВНАЯ'
        : (!module.enabled
          ? 'ВЫКЛЮЧЕН'
          : (module.executionEnabled ? 'АКТИВНА' : 'АНАЛИЗ · БЕЗ ОРДЕРОВ'));
      status.textContent = label;
      status.className = 'pill' + (module.key === 'btcDeviation' || (module.enabled && module.executionEnabled) ? ' green' : '');
      status.title = module.key === 'btcDeviation'
        ? 'Основной пользовательский сканер'
        : (module.executionEnabled
          ? 'Модуль включён'
          : 'Модуль только анализирует рынок и формирует сигналы; автоматическое исполнение не подключено');
    }
    const count = ids[1] && el(ids[1]);
    if (count) count.textContent = Number(module.signals || 0) + ' сигналов';
  }
}

function renderCoordinatorHistory() {
  const host = el('coordinatorHistory');
  if (!host) return;
  const rows = Array.isArray(state.coordinatorHistory) ? state.coordinatorHistory : [];
  const count = el('coordinatorHistoryCount');
  if (count) count.textContent = String(rows.length);
  if (!rows.length) { host.textContent = 'Пока нет зарегистрированных сигналов координатора.'; return; }
  host.innerHTML = rows.slice(0, 40).map(x => {
    const time = x.timestampUtc ? new Date(x.timestampUtc).toLocaleTimeString('ru-RU') : '—';
    const status = x.status === 'EXECUTED' ? 'ОТКРЫТА СДЕЛКА' : x.status === 'ERROR' ? 'ОШИБКА' : x.status === 'LOCKED' ? 'МОНЕТА ЗАНЯТА' : x.status === 'NO_TARGETS' ? 'НЕТ ПОЛУЧАТЕЛЕЙ' : 'ОТКЛОНЁН';
    return '<div class="t-row" style="display:grid;grid-template-columns:1fr auto;gap:8px"><span><b>' + esc(x.strategy) + ' · ' + esc(x.symbol) + ' ' + esc(x.side) + '</b><small class="note" style="display:block">' + esc(x.reason || '') + '</small></span><span class="note" style="text-align:right">' + esc(time) + '<br>' + esc(status) + '</span></div>';
  }).join('');
}

function renderState() {
  if (!el('pageTerminal')) return;
  renderStrategyModules();
  renderCoordinatorHistory();
  const tMode = curMode();
  const online = !!state.wsConnected;

  el('connPill').className = 'pill' + (online ? ' ok' : '');
  el('connText').textContent = online ? 'ONLINE' : 'ОФЛАЙН';
  const tradeAge = state.lastTradeSec != null && Number.isFinite(Number(state.lastTradeSec)) ? Math.round(Number(state.lastTradeSec)) + 'с' : 'нет данных';
  const tickerAge = state.lastTickerSec != null && Number.isFinite(Number(state.lastTickerSec)) ? Math.round(Number(state.lastTickerSec)) + 'с' : 'нет данных';
  const wsDetails = 'Сделки: ' + tradeAge + ' · Тикер: ' + tickerAge +
    ' · Подключений: ' + Number(state.wsSuccessfulConnections || 0) +
    (state.wsLastError ? ' · Последняя ошибка: ' + String(state.wsLastError) : '');
  el('connPill').title = wsDetails;
  el('modePill').textContent = tMode;
  el('modePill').className = 'pill' + (tMode === 'LIVE' ? ' ok' : tMode === 'PAPER' ? ' gold' : '');
  el('tfBadge').textContent = state.timeframePair;
  const autoPill = el('autoPill');
  autoPill.innerHTML = '<i class="dot"></i>' + (state.isAutoMode ? 'AUTO' : 'РУЧНОЙ');
  autoPill.style.color = state.isAutoMode ? 'var(--acc)' : 'var(--mut)';
  autoPill.style.borderColor = state.isAutoMode ? 'var(--acc-line)' : 'var(--line)';
  updateScanBtn();

  const today = new Date();
  today.setHours(0, 0, 0, 0);
  const tt = trades.filter((t) => new Date(t.closedAt || t.openedAt) >= today && t.closedAt && !isAborted(t));
  const dayPnl = tt.reduce((s, t) => s + Number(t.pnl || 0), 0);
  const dayWins = tt.filter((t) => Number(t.pnl) > 0).length;
  const dayWr = tt.length ? Math.round(dayWins / tt.length * 100) : 0;
  const closedAll = trades.filter((t) => t.closedAt && !isAborted(t));
  const allPnl = closedAll.reduce((s, t) => s + Number(t.pnl || 0), 0);

  el('pnlValue').textContent = signed(allPnl);
  el('heroStats').innerHTML =
    '<b class="mono" style="color:var(--text)">' + tt.length + '</b> сделок сегодня · удачных ' +
    '<b class="mono" style="color:var(--text)">' + (tt.length ? dayWr + '%' : '—') + '</b> · ' +
    'позиций: <b class="mono" style="color:var(--text)">' + (state.positions || []).length + '</b>';
  el('heroChip').textContent = state.isRunning ? '◉ Поиск сделок включён' : '◉ Поиск сделок выключен';

  setKpi('kpiPnl', dayPnl, { dec: 2, prefix: dayPnl >= 0 ? '+' : '' });
  el('kpiPnl').className = 'value ' + (dayPnl >= 0 ? 'pos' : 'negc');
  el('kpiPnlHint').textContent = 'закрытых сделок сегодня: ' + tt.length;
  setKpi('kpiWr', dayWr, { dec: 0, suffix: '%' });
  setBar('kpiWrBar', dayWr);
  setKpi('kpiPos', (state.positions || []).length, { dec: 0 });
  el('kpiPosHint').textContent = state.isRunning ? 'сканер ON' : 'сканер OFF';
  const budget = Number(state.riskBudgetUsdt || 0);
  const bPnl = Number(state.budgetPnl || 0);
  const bPct = budget > 0 ? Math.max(0, Math.min(100, Math.round(bPnl / budget * 100))) : 0;
  setKpi('kpiBudget', bPct, { dec: 0, suffix: '%' });
  setBar('kpiBudgetBar', bPct);
  el('kpiBudgetHint').textContent = fmt(bPnl, 2) + ' / ' + fmt(budget, 0) + ' USDT';

  renderSignal();
  renderRadar();
  renderScanDiag();
  renderScanLog();
  renderPositions();
  renderTradesBody();
  syncControls();
  applyTierUi();
}

function renderSignal() {
  const ps = state.pendingSignal;
  if (ps && ps.signal) {
    const s = ps.signal;
    activeSignalId = ps.id;
    hide('sigEmpty');
    show('sigBody');
    el('sigRank').textContent = 'РАНГ ' + (s.rank || '—');
    const buy = s.side === 'Buy';
    const maker = !!state.useMakerEntry;
    const risk = Math.abs(Number(s.entryPrice) - Number(s.stopLoss));
    const tp = Math.abs(Number(s.takeProfit) - Number(s.entryPrice));
    const rr = risk > 0 ? tp / risk : 0;
    const stopPct = Number(s.entryPrice) > 0 ? risk / Number(s.entryPrice) * 100 : 0;
    const cost = (maker ? MAKER_FEE : TAKER_FEE + SLIP) + TAKER_FEE + SLIP;
    const drag = tp > 0 ? cost * Number(s.entryPrice) / tp * 100 : 0;
    el('sigBody').innerHTML =
      '<div class="row" style="margin-top:10px">' +
        '<span class="' + (buy ? 'side-long' : 'side-short') + '">' + (buy ? 'LONG' : 'SHORT') + '</span>' +
        '<b style="font-size:15px">' + esc(s.symbol) + '</b>' +
        '<span class="pill green" style="margin-left:auto">Z-Score</span>' +
      '</div>' +
      '<div class="sig-box">' +
        '<div class="sig-cell"><span>Вход</span><b>' + esc(s.entryPrice) + '</b></div>' +
        '<div class="sig-cell"><span>SL</span><b class="negc">' + esc(s.stopLoss) + '</b></div>' +
        '<div class="sig-cell"><span>TP</span><b class="pos">' + esc(s.takeProfit) + '</b></div>' +
      '</div>' +
      (s.reason ? '<div class="note" style="margin-bottom:8px">' + esc(s.reason) + '</div>' : '') +
      '<div class="note" style="margin-bottom:12px">Фактический R:R 1:' + fmt(rr, 2) +
        ' · стоп ' + fmt(stopPct, 2) + '% · издержки от TP ' + fmt(drag, 1) + '%</div>' +
      '<div class="row">' +
        '<button class="btn btn-acc" type="button" data-act="accept">✅ Принять</button>' +
        '<button class="btn" type="button" data-act="skip">⏭ Пропустить</button>' +
      '</div>';
  } else {
    activeSignalId = null;
    el('sigRank').textContent = 'НЕТ СИГНАЛА';
    hide('sigBody');
    show('sigEmpty');
    el('sigEmptyText').textContent = state.isRunning
      ? 'Сканер активен: анализируются относительная цена Alt/BTC, отклонение Z-Score и импульс BTC по 12 парам.'
      : 'Сканер остановлен. Нажмите «ЗАПУСТИТЬ СКАНЕР» для поиска точек входа.';
  }
}

function renderRadar() {
  const box = el('radarBody');
  if (!box) return;
  const sc = state.scan;
  const list = (sc && sc.topCandidates) || [];
  el('radarLive').innerHTML = '<i></i>' + (state.isRunning ? 'live · ' + list.length + ' пар' : 'пауза');
  if (!state.isRunning || !list.length) {
    box.innerHTML = '<div class="empty-state"><span class="big-ico">📡</span>' +
      (state.isRunning ? 'Кандидаты появятся после первой проверки…' : 'Кандидаты появятся при запущенном сканере') + '</div>';
    return;
  }
  const blocked = (sc && sc.blocked) || [];
  const zEnt = Number(getZVal('zEntry') || 2.5);
  box.innerHTML = list.map((c) => {
    const hot = c.progressPct >= 80;
    const long = c.zScore < 0;
    let stCls = '', stTxt = '';
    if (blocked.includes(c.symbol)) { stCls = ' risk'; stTxt = 'импульс BTC'; }
    else if (hot) { stCls = ' ready'; stTxt = 'близко к порогу (' + fmt(c.absZ, 2) + ' из ' + fmt(zEnt, 1) + ') · ждём разворот'; }
    else stTxt = 'далеко от порога';
    return '<div class="r-row">' +
      '<div class="r-sym"><b>' + esc(c.symbol) + '</b><span class="dir ' + (long ? 'long' : 'short') + '">' + (long ? 'LONG' : 'SHORT') + '</span></div>' +
      '<div class="r-z">откл. ' + (c.zScore > 0 ? '+' : '') + fmt(c.zScore, 2) + '</div>' +
      '<div class="r-bar"><i' + (hot ? ' class="hot"' : '') + ' style="width:' + Math.min(100, Math.max(0, Number(c.progressPct) || 0)) + '%"></i></div>' +
      '<div class="r-status' + stCls + '">' + stTxt + '</div>' +
    '</div>';
  }).join('');
}

function renderScanDiag() {
  const d = el('scanDiag');
  const sc = state.scan;
  if (!d || !sc) return;
  let t = '';
  if (sc.pause) t = '⏸ ' + sc.pause;
  else if (!state.isRunning) t = 'Сканер выключен';
  else if (!sc.lastUtc) t = 'Ждём закрытия свечи…';
  else {
    const ago = Math.max(0, Math.round((Date.now() - new Date(sc.lastUtc + (String(sc.lastUtc).endsWith('Z') ? '' : 'Z')).getTime()) / 60000));
    t = 'Проверка ' + ago + ' мин назад · пар: ' + sc.symbols + (sc.bestSymbol ? ' · ближе всех к входу: ' + sc.bestSymbol + ' (отклонение ' + sc.bestAbsZ + ')' : '');
  }
  if (sc.blocked && sc.blocked.length) t += ' · отключены на 24ч: ' + sc.blocked.join(', ');
  d.textContent = t;
}

function renderScanLog() {
  const box = el('scanLogBody');
  if (!box) return;
  const pill = el('scanLogPill');
  const items = Array.isArray(state.scanLog) ? state.scanLog.slice().reverse() : [];
  if (!items.length) {
    box.innerHTML = '<div class="empty-state" style="padding:12px">' + (state.isRunning ? 'Ждём первой проверки…' : 'Сканер выключен') + '</div>';
    if (pill) pill.textContent = state.isRunning ? 'ожидание' : 'OFF';
    return;
  }
  if (pill) pill.textContent = state.isRunning ? 'ON' : 'OFF';
  box.innerHTML = items.map((x) => {
    const iso = String(x.t);
    const dt = new Date(iso.endsWith('Z') ? iso : iso + 'Z');
    const tm = isNaN(dt) ? '' : dt.toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    return '<div class="scan-log-line"><b>' + esc(tm) + '</b> ' + esc(x.text) + '</div>';
  }).join('');
}

function renderPositions() {
  const ps = state.positions || [];
  el('posCount').textContent = ps.length;
  const body = el('posBody');
  if (!body) return;
  if (!ps.length) { body.innerHTML = '<div class="empty-state" style="padding:16px">Открытых позиций нет</div>'; return; }
  body.innerHTML = ps.map((p) => {
    const buy = p.side === 'Buy';
    const pnlR = p.unrealizedPnlR != null ? Number(p.unrealizedPnlR) : null;
    const pnlTxt = pnlR != null ? signed(pnlR, 2) + 'R' : '—';
    const pnlCls = pnlR == null ? 'mut' : pnlR >= 0 ? 'pos' : 'negc';
    const badges = [];
    if (p.rank) badges.push(esc(p.rank));
    if (p.partialTaken) badges.push('PARTIAL');
    return '<div class="pos-row">' +
      '<div><span class="' + (buy ? 'side-long' : 'side-short') + '">' + (buy ? 'LONG' : 'SHORT') + '</span> <b>' + esc(p.symbol) + '</b>' +
        '<div class="note">вход ' + esc(p.entryPrice) + ' · ×' + esc(p.quantity ?? '—') + (badges.length ? ' · ' + badges.join(' · ') : '') + '</div></div>' +
      '<div style="text-align:right"><b class="' + pnlCls + ' mono">' + pnlTxt + '</b>' +
        '<div class="note mono">SL ' + esc(p.stopLoss) + ' · TP ' + esc(p.takeProfit) + '</div></div>' +
      '<button class="chip" data-close="' + esc(p.symbol) + '" type="button">Закрыть</button>' +
    '</div>';
  }).join('');
}

function renderTradesBody() {
  const body = el('tradesBody');
  if (!body) return;
  const recent = trades.filter((t) => t.closedAt).slice(0, 6);
  if (!recent.length) { body.innerHTML = '<div class="empty-state" style="padding:16px">Закрытых сделок пока нет</div>'; return; }
  body.innerHTML = recent.map((t) => {
    const pnl = Number(t.pnl || 0);
    const tm = new Date(t.closedAt).toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit' });
    return '<div class="t-row" data-trade="' + esc(t.id) + '" style="cursor:pointer">' +
      '<span><b>' + esc(t.symbol) + '</b></span>' +
      '<span><span class="dir ' + (t.side === 'Buy' ? 'long' : 'short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</span></span>' +
      '<span class="mono ' + (pnl >= 0 ? 'pos' : 'negc') + '">' + signed(pnl) + '</span>' +
      '<span class="mut mono">' + esc(tm) + '</span>' +
    '</div>';
  }).join('');
}

function applyTierUi() {
  const tier = state.tier;
  if (tier === null || tier === undefined) return;
  document.querySelectorAll('.nav-btn').forEach((b) => b.classList.remove('hidden'));
  updateScanBtn();
  const defaultCaps = {
    live: tier >= 2, demo: tier >= 1, settings: tier >= 2, deep: tier >= 5, fullTheme: tier === 3 || tier >= 5,
    dailyLimit: tier >= 4, reversal: tier >= 4,
    presets: tier >= 3 ? ['core', 'core2', 'm15', 'm5', 'safe', 'bal', 'more'] : tier === 2 ? ['core', 'core2'] : tier === 1 ? ['core'] : []
  };
  const c = { ...defaultCaps, ...(state.caps || {}) };
  const lockEl = (node, on, why) => { if (!node) return; node.classList.toggle('tier-locked', !!on); if (on) node.title = why; else node.removeAttribute('title'); };
  document.querySelectorAll('#segMode button').forEach((btn) => {
    const m = btn.dataset.mode;
    if (m === 'DEMO') lockEl(btn, !c.demo, 'Нужен ApexFutures+');
    if (m === 'LIVE') lockEl(btn, !c.live, 'Реальный счёт — с ApexFutures+');
  });
  if (!c.live) show('modeLockPlate'); else hide('modeLockPlate');
  ['rankChips', 'filterChips', 'segRisk'].forEach((id) => lockEl(el(id) && el(id).closest('.card'), !c.settings, 'Настройки — с ApexFutures+'));
  ['zEntrySel', 'zMaxSel', 'zWindowSel'].forEach((id) => lockEl(el(id) && el(id).closest('label'), !c.deep, 'Глубокие настройки — с ApexFutures+'));
  ['btcMoveSel', 'regimeSel', 'btcTrendSel', 'betaSel', 'shortSel'].forEach((id) => lockEl(el(id) && el(id).closest('label'), !c.reversal, 'Фильтры разворота — с ApexFutures+'));
  lockEl(el('segDll') && el('segDll').closest('.card'), !c.dailyLimit, 'Защита от слива за день — с ApexFutures+');
  lockEl(el('calcFrac') && el('calcFrac').closest('.card'), !c.deep, 'Калькулятор частичного фикса — с ApexFutures+');
  if (!c.fullTheme && !window.__lite) { const lb = document.querySelector('#perfSeg [data-perf="lite"]'); if (lb) lb.click(); }
}

function tryExchangeMode(mode) {
  const caps = state.caps || {};
  if (state.tier !== null && state.tier !== undefined && !(mode === 'LIVE' ? caps.live : caps.demo)) {
    renderState();
    show('modeLockPlate');
    toast(mode === 'LIVE' ? '🔒 Реальный счёт — с ApexFutures+' : '🔒 Нужен ApexFutures+');
    haptic('error');
    return;
  }
  if (mode === 'LIVE') {
    confirmDialog('Включить LIVE?', 'Ордера будут выставляться на реальный счёт https://bybit.com.', () => {
      closeModal('confirmModal');
      control({ tradingMode: 'LIVE', liveMode: true }, { tradingMode: 'PAPER', liveMode: false });
    });
  } else {
    control({ tradingMode: 'DEMO', liveMode: true });
  }
}

function renderAnalytics() {
  let list = trades.filter((t) => t.closedAt && !isAborted(t));
  if (analyticsModeFilter !== 'all') {
    list = list.filter((t) => (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase() === analyticsModeFilter);
  }
  list = list.slice().reverse();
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

  setKpi('anTotalR', total, { dec: 2, prefix: total >= 0 ? '+' : '' });
  el('anTotalR').className = 'value ' + (total >= 0 ? 'pos' : 'negc');
  el('anTotalHint').textContent = n ? n + ' закрытых сделок' + (analyticsModeFilter === 'all' ? '' : ' · ' + analyticsModeFilter) : 'нет закрытых сделок';
  setKpi('anWr', wr, { dec: 0, suffix: '%' });
  setBar('anWrBar', wr);
  if (isFinite(pf)) setKpi('anPf', pf, { dec: 2 });
  else { el('anPf').dataset.count = '0'; el('anPf').textContent = '∞'; }
  el('anPfHint').textContent = n ? 'ср. плюс ' + signed(avgW) + ' / минус ' + signed(avgL) : 'прибыль / убыток';
  setKpi('anDd', maxDd, { dec: 2, prefix: '−' });
  el('anDdHint').textContent = 'USDT · итог ' + signed(total) + ' $';

  el('byCoinBody').innerHTML = groupRows(list, (t) => t.symbol, false);
  el('byReasonBody').innerHTML = groupRows(list, (t) => t.reason || '—', true);
}

function groupRows(list, keyFn, isReason) {
  if (!list.length) return '<div class="empty-state" style="padding:14px">Нет данных</div>';
  const m = new Map();
  list.forEach((t) => {
    const k = keyFn(t);
    const o = m.get(k) || { n: 0, w: 0, pnl: 0 };
    const p = Number(t.pnl || 0);
    o.n++; if (p > 0) o.w++; o.pnl += p;
    m.set(k, o);
  });
  const arr = [...m.entries()].sort((a, b) => b[1].pnl - a[1].pnl).slice(0, 12);
  const maxAbs = Math.max(1, ...arr.map(([, o]) => Math.abs(o.pnl)));
  return arr.map(([k, o]) => {
    const pct = Math.max(4, Math.round(Math.abs(o.pnl) / maxAbs * 100));
    const up = o.pnl >= 0;
    const label = isReason
      ? '<span class="note">' + esc(k) + '</span>'
      : '<span><b>' + esc(k) + '</b><div class="note">' + o.n + ' сд. · WR ' + Math.round(o.w / o.n * 100) + '%</div></span>';
    return '<div class="brk-row">' + label +
      '<div class="brk-bar"><i class="' + (up ? 'up' : 'dn') + '" data-w="' + pct + '" style="width:' + pct + '%"></i></div>' +
      '<span class="mono ' + (up ? 'pos' : 'negc') + '" style="text-align:right">' + signed(o.pnl) + '</span></div>';
  }).join('');
}

function drawEquity(curve) {
  const cv = el('eqCanvas');
  if (!cv) return;
  const box = cv.parentElement;
  const w = box.clientWidth || 320, h = box.clientHeight || 160;
  const dpr = window.devicePixelRatio || 1;
  cv.width = w * dpr; cv.height = h * dpr;
  const ctx = cv.getContext('2d');
  ctx.scale(dpr, dpr);
  ctx.clearRect(0, 0, w, h);
  if (!curve.length) {
    ctx.fillStyle = cssVar('--mut', '#8a93a6');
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
  ctx.beginPath(); ctx.moveTo(10, zeroY); ctx.lineTo(w - 10, zeroY); ctx.stroke();
  ctx.setLineDash([]);
  const last = curve[curve.length - 1];
  const acc = cssVar('--acc', '#00f5a0'), neg = cssVar('--neg', '#ff5d73');
  const color = last.v >= 0 ? acc : neg;
  ctx.beginPath();
  curve.forEach((p, i) => { const x = X(i), y = Y(p.v); i ? ctx.lineTo(x, y) : ctx.moveTo(x, y); });
  ctx.strokeStyle = color; ctx.lineWidth = 2; ctx.stroke();
  ctx.lineTo(X(curve.length - 1), zeroY); ctx.lineTo(X(0), zeroY); ctx.closePath();
  ctx.fillStyle = withAlpha(last.v >= 0 ? acc : neg, 0.12); ctx.fill();
  ctx.fillStyle = color; ctx.beginPath(); ctx.arc(X(curve.length - 1), Y(last.v), 4, 0, Math.PI * 2); ctx.fill();
}

function eqHover(e) {
  if (!eqCurve.length) return;
  const cv = el('eqCanvas'), r = cv.getBoundingClientRect();
  const clientX = e.touches ? e.touches[0].clientX : e.clientX;
  const x = clientX - r.left;
  const i = Math.max(0, Math.min(eqCurve.length - 1, Math.round((x - 10) / Math.max(1, r.width - 20) * (eqCurve.length - 1))));
  const p = eqCurve[i], tip = el('eqTip');
  tip.innerHTML = esc(new Date(p.t).toLocaleDateString('ru-RU')) + ' · ' + esc(p.sym) +
    ' · <b class="' + (p.pnl >= 0 ? 'pos' : 'negc') + '">' + signed(p.pnl) + '</b> · Σ ' + signed(p.v) + ' $';
  tip.style.left = Math.max(60, Math.min(r.width - 60, 10 + i / Math.max(1, eqCurve.length - 1) * (r.width - 20))) + 'px';
  tip.style.top = '12px'; tip.style.opacity = 1;
}

function filteredTrades() {
  let list = trades.slice();
  const q = journal.q.trim().toLowerCase();
  if (q) list = list.filter((t) => (t.symbol || '').toLowerCase().includes(q) || (t.reason || '').toLowerCase().includes(q));
  if (journal.side !== 'all') list = list.filter((t) => t.side === journal.side);
  if (journal.mode !== 'all') list = list.filter((t) => (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase() === journal.mode.toUpperCase());
  if (journal.filterPnl === 'win') list = list.filter((t) => Number(t.pnl || 0) > 0);
  if (journal.filterPnl === 'loss') list = list.filter((t) => Number(t.pnl || 0) <= 0);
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
  el('journalSub').textContent = trades.length
    ? list.length + ' из ' + trades.length + ' сделок' + (journal.filterPnl !== 'all' ? ' · ' + (journal.filterPnl === 'win' ? 'прибыльные' : 'убыточные') : '')
    : 'Сделки появятся после первого закрытия позиции';
  el('jSelCnt').textContent = 'Выбрано: ' + journal.selected.size;
  el('journalBody').innerHTML = list.length ? list.map((t, i) => {
    const k = tradeKey(t, i), pnl = Number(t.pnl || 0), sel = journal.selected.has(k);
    const tm = (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
    const mCls = tm === 'LIVE' ? 'live' : tm === 'DEMO' ? 'demo' : 'paper';
    return '<tr class="jrow-sel' + (sel ? ' sel' : '') + '" data-k="' + esc(k) + '" data-i="' + i + '">' +
      '<td><input type="checkbox" class="jchk"' + (sel ? ' checked' : '') + ' data-sel="' + esc(k) + '"></td>' +
      '<td class="mono">' + esc(new Date(t.closedAt || t.openedAt).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</td>' +
      '<td><b>' + esc(t.symbol) + '</b>' + (t.rank ? ' <span class="rank-badge">' + esc(t.rank) + '</span>' : '') + '</td>' +
      '<td><span class="dir ' + (t.side === 'Buy' ? 'long' : 'short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</span></td>' +
      '<td class="mono ' + (pnl >= 0 ? 'pos' : 'negc') + '">' + (t.closedAt ? signed(pnl) : 'OPEN') + '</td>' +
      '<td class="mono mut">' + esc(t.entry) + ' → ' + esc(t.exit ?? '—') + '</td>' +
      '<td><span class="mode-badge ' + mCls + '">' + esc(tm) + '</span></td>' +
      '<td class="note">' + esc(t.reason || '—') + '</td></tr>';
  }).join('') : '<tr><td colspan="8"><div class="empty-state" style="padding:16px">' +
    (trades.length ? 'Под фильтры ничего не подходит' : 'Закрытых сделок пока нет') + '</div></td></tr>';
}

function renderViewsSelect() {
  el('jViews').innerHTML = '<option value="">Сохранённые виды...</option>' +
    savedViews.map((v, i) => '<option value="' + i + '">' + esc(v.name) + '</option>').join('');
}

function saveView() {
  el('viewNameInput').value = '';
  openModal('viewNameModal');
  setTimeout(() => el('viewNameInput').focus(), 50);
}

function commitView() {
  const name = el('viewNameInput').value.trim();
  if (!name) { el('viewNameInput').focus(); return; }
  closeModal('viewNameModal');
  savedViews.push({ name: name.slice(0, 40), q: journal.q, side: journal.side, mode: journal.mode, sort: journal.sort, filterPnl: journal.filterPnl });
  localStorage.setItem('apex_views', JSON.stringify(savedViews));
  renderViewsSelect();
  toast('Вид сохранён'); haptic('success');
}

function applyView(i) {
  const v = savedViews[i];
  if (!v) return;
  journal.q = v.q || ''; journal.side = v.side || 'all'; journal.mode = v.mode || 'all';
  journal.sort = v.sort || 'date_desc'; journal.filterPnl = v.filterPnl || 'all';
  el('jSearch').value = journal.q; el('jSide').value = journal.side; el('jMode').value = journal.mode; el('jSort').value = journal.sort;
  document.querySelectorAll('#jfChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.jf === journal.filterPnl));
  renderJournal();
  toast('Вид применён: ' + v.name);
}

function exportCsv(rows, name) {
  const head = ['id', 'openedAt', 'closedAt', 'symbol', 'side', 'qty', 'entry', 'exit', 'pnl', 'reason', 'tradingMode'];
  const csv = [head.join(',')].concat(rows.map((t) => head.map((h) => '"' + String(t[h] ?? '').replace(/"/g, '""') + '"').join(','))).join('\n');
  const blob = new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob); a.download = name; a.click();
  URL.revokeObjectURL(a.href);
  toast('Экспортировано: ' + rows.length + ' сделок'); haptic('success');
}

function openTradeModal(t) {
  const buy = t.side === 'Buy', pnl = Number(t.pnl || 0);
  const tm = (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
  const mCls = tm === 'LIVE' ? 'live' : tm === 'DEMO' ? 'demo' : 'paper';
  el('tradeTitle').textContent = 'Сделка · ' + t.symbol;
  const row = (k, v) => '<div class="lock-row"><span class="note">' + esc(k) + '</span><b>' + esc(v) + '</b></div>';
  el('tradeBody').innerHTML =
    '<div class="row" style="margin:12px 0;gap:8px">' +
      '<span class="' + (buy ? 'side-long' : 'side-short') + '">' + (buy ? 'LONG' : 'SHORT') + '</span>' +
      '<b class="mono ' + (pnl >= 0 ? 'pos' : 'negc') + '">' + (t.closedAt ? signed(pnl) + ' $' : 'ОТКРЫТА') + '</b>' +
      '<span class="mode-badge ' + mCls + '" style="margin-left:auto">' + esc(tm) + '</span>' +
    '</div>' +
    row('Количество', t.qty ?? '—') + row('Цена входа', t.entry) + row('Цена выхода', t.exit ?? '—') +
    row('Открыта', new Date(t.openedAt).toLocaleString('ru-RU')) +
    (t.closedAt ? row('Закрыта', new Date(t.closedAt).toLocaleString('ru-RU')) : '') +
    (t.reason ? '<div class="note" style="margin-top:10px">' + esc(t.reason) + '</div>' : '');
  openModal('tradeModal');
}

function openBt() {
  openModal('btModal');
}
// Train/Test мог остаться считаться на сервере — возвращаем таймер и таблицу.
function resumeSweep() {
  apiJson('/api/backtest/sweep/result')
    .then((r) => { if (r.ok && r.data.status === 'running' && !sweepAbort) runBtSweep(); })
    .catch(() => {});
}
// Крестик только прячет окно: расчёты и таймер продолжаются.
function closeBt() { closeModal('btModal'); }

let btPolling = false;
let btRun = 0, sweepAbort = null;
// Настройки изменились или окно закрыто: старый расчёт больше не нужен.
function btCancel() {
  const busy = btPolling || sweepAbort;
  btRun++;
  if (sweepAbort) { sweepAbort.abort(); sweepAbort = null; }
  let pending = null; try { pending = localStorage.getItem('apex-bt-run'); localStorage.removeItem('apex-bt-run'); } catch {}
  if (busy || pending) apiFetch('/api/backtest', { method: 'DELETE' }).catch(() => {});
}
function btClear() {
  ['btTotalRr', 'btWr', 'btAvgR', 'btDd'].forEach((id) => { el(id).textContent = '—'; });
  el('btMeta').textContent = ''; el('btRanks').innerHTML = ''; el('btSweepOut').innerHTML = '';
}
async function btFetchResult(startNew) {
  const run = btRun;
  if (startNew) {
    const r = await apiJson('/api/backtest', {});
    if (!r.ok) return { ok: false, data: r.data };
    try { localStorage.setItem('apex-bt-run', String(Date.now())); } catch {}
  }
  for (let i = 0; i < 300; i++) {
    const r = await apiJson('/api/backtest/result');
    if (run !== btRun) return { ok: false, cancelled: true, data: {} };
    if (r.ok && r.data) {
      if (r.data.status === 'done') { try { localStorage.removeItem('apex-bt-run'); } catch {} return { ok: true, data: Object.assign({}, r.data.report, { _used: r.data.used }) }; }
      if (r.data.status === 'error') { try { localStorage.removeItem('apex-bt-run'); } catch {} return { ok: false, data: { error: r.data.error } }; }
      if (r.data.status === 'none') { try { localStorage.removeItem('apex-bt-run'); } catch {} return { ok: false, data: { error: 'Результат не найден — запустите заново' } }; }
    }
    await new Promise((res) => setTimeout(res, 2000));
  }
  return { ok: false, data: { error: 'Бэктест слишком долго считается' } };
}
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState !== 'visible' || btPolling) return;
  let t = null; try { t = localStorage.getItem('apex-bt-run'); } catch {}
  if (t && Date.now() - Number(t) < 20 * 60000) { openBt(); runBt(true); }
});
function btStrategyName(d) {
  const u = d._used || null;
  const tfp = (u && u.pair) || d.timeframePair || state.timeframePair;
  if (!u) return tfp;
  return 'Индивидуальные параметры (' + tfp + ', |Z| ' + u.zEntry + '–' + u.zMax + ', окно ' + u.zWindow + ', ранг ≥ ' + u.minRank + ')';
}

async function runBt(resume) {
  resume = resume === true;
  if (btPolling) return;
  btPolling = true;
  const b = el('btRunBtn');
  b.disabled = true; b.textContent = 'Считаю на сервере (можно выключить экран)...';
  try {
    const { ok, data: d, cancelled } = await btFetchResult(!resume);
    if (cancelled) return;
    if (!ok) { toast(d.error || 'Ошибка бэктеста'); haptic('error'); return; }
    el('btTotalRr').textContent = signed(d.totalR, 1) + ' R';
    el('btWr').textContent = (d.winRate ?? 0) + '%';
    el('btAvgR').textContent = d.avgR != null ? signed(d.avgR, 2) + ' R' : '—';
    el('btDd').textContent = '−' + fmt(d.maxDrawdownR, 1) + ' R';
    let meta = (d.totalTrades ?? 0) + ' сделок · ' + btStrategyName(d);
    let days = 0;
    if (d.fromUtc && d.toUtc) { days = Math.round((new Date(d.toUtc) - new Date(d.fromUtc)) / 86400000); meta += ' · ' + days + ' дн.'; }
    el('btMeta').textContent = meta;
    const extra = [];
    if (d.profitFactor != null) extra.push(['Прибыль ÷ убыток', fmt(d.profitFactor, 2)]);
    if (d.expectancyR != null) extra.push(['В среднем на сделку', signed(d.expectancyR, 3) + ' R']);
    if (d.maxConsecutiveLosses != null) extra.push(['Убытков подряд, максимум', d.maxConsecutiveLosses]);
    if (d.rawSignals != null) extra.push(['Всего найдено сигналов', d.rawSignals]);
    if (d.skippedByRules) extra.push(['Пропущено из-за лимитов', d.skippedByRules]);
    if (d.openAtEnd) extra.push(['Ещё не закрыты', d.openAtEnd]);
    if (d.baseline && d.baseline.trades > 0) extra.push(['Лучше случайных входов на', signed(d.baseline.edgeR, 3) + ' R за сделку']);
    const st = d.stats;
    if (st) {
      extra.push(['Нужно удачных, чтобы выйти в ноль', st.breakevenWinRate + '%']);
      extra.push(['Возможный спад (обычный / плохой)', fmt(st.mcDrawdownP50, 1) + ' / ' + fmt(st.mcDrawdownP95, 1) + ' R']);
      extra.push(['Шанс остаться в плюсе', st.probProfit + '%']);
    }
    const warn = [];
    if (st && st.expectancyCiLow <= 0 && st.expectancyCiHigh >= 0) warn.push('Результат близок к нулю: плюс может быть случайным.');
    if ((d.totalTrades ?? 0) < 100) warn.push('Мало сделок (меньше 100): выводы ненадёжны.');
    const line = (k, v) => '<div class="l"><span class="mut">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>';
    const bucket = (x) => line(x.key + ' · ' + x.trades + ' сд. · ' + Math.round(x.winRate) + '%', signed(x.totalR, 1) + ' R');
    const bd = d.breakdown || {};
    const sections = (bd.sections || []).map((sec) =>
      '<details style="margin-top:10px"><summary style="cursor:pointer;font-weight:700">' + esc(sec.title) + '</summary><div style="margin-top:6px">' +
      sec.buckets.map(bucket).join('') + (sec.hint ? '<div class="note">' + esc(sec.hint) + '</div>' : '') + '</div></details>').join('');
    const killers = (bd.killers || []).map((k) => line(k.dimension + ': ' + k.bucket.key, signed(k.bucket.totalR, 1) + ' R')).join('');
    const ranks = d.ranks || [];
    const strategyRows = (d.strategyBreakdown || []).map(x =>
      '<div class="lock-row" style="align-items:flex-start"><div style="min-width:0"><b>' + esc(x.strategy) + '</b><div class="note">' +
      (x.included ? (x.trades + ' сд. · WR ' + x.winRate + '% · среднее ' + signed(x.avgR, 3) + ' R') : 'НЕ РАССЧИТАНА') +
      '<div class="note">' + esc(x.note || '') + '</div>' +
      ((x.details || []).length ? '<details><summary style="cursor:pointer">Подробнее</summary>' + x.details.slice(0, x.details.findIndex(l => l.startsWith('=== КАЖДАЯ')) >>> 0).map(l => '<div class="note">' + esc(l) + '</div>').join('') + '</details>' : '') + '</div></div><b class="mono">' + (x.included ? signed(x.totalR, 2) + ' R' : '—') + '</b></div>').join('');
    const tradeRows = (d.tradeDetails || []).map((t, i) =>
      '<div class="lock-row"><div style="min-width:0"><b>' + (i + 1) + '. ' + esc(t.symbol) + ' · ' + esc(t.side === 'Buy' ? 'LONG' : 'SHORT') + '</b>' +
      '<div class="note">' + esc(t.strategy) + ' · вход ' + esc(new Date(t.entryUtc).toLocaleString('ru-RU')) + ' · выход ' + esc(new Date(t.exitUtc).toLocaleString('ru-RU')) +
      '<br>' + esc(t.exit || '—') + ' · ' + esc(t.holdBars) + ' свеч.</div></div><b class="mono ' + (t.r >= 0 ? 'pos' : 'negc') + '">' + signed(t.r, 2) + ' R</b></div>').join('');
    el('btRanks').innerHTML =
      '<div class="note" style="margin-bottom:8px">R — ваш риск на одну сделку. Рискуете 1$, тогда +2 R = +2$.</div>' +
      (strategyRows ? '<details open style="margin:10px 0"><summary style="cursor:pointer;font-weight:700">Результаты по стратегиям</summary>' + strategyRows + '</details>' : '') +
      (tradeRows ? '<details style="margin:10px 0"><summary style="cursor:pointer;font-weight:700">Все сделки (' + (d.tradeDetails || []).length + ')</summary>' + tradeRows + '</details>' : '') +
      extra.map(([k, v]) => line(k, v)).join('') +
      warn.map((w) => '<div class="note" style="color:var(--acc2)">' + esc(w) + '</div>').join('') +
      (ranks.length ? '<div class="note" style="margin-top:10px">По силе сигнала (ZN — самый сильный), без лимитов</div>' : '') +
      (ranks.map((r) =>
        '<div class="lock-row"><div><span class="rank-badge">РАНГ ' + esc(r.rank) + '</span> <span class="note">' + esc(r.trades) + ' сд.</span></div>' +
        '<b class="mono">удачных ' + esc(r.winRate) + '% · ' + signed(r.totalR, 1) + ' R</b></div>'
      ).join('') || '<div class="note" style="margin-top:8px">Подходящих сигналов за период не было</div>') +
      (killers ? '<div style="margin-top:14px"><b>Где стратегия теряет</b></div>' + killers : '') + sections;
    haptic('success');
  } finally {
    btPolling = false; b.textContent = 'Запустить на свечах Bybit'; b.disabled = false;
  }
}

async function runBtSweep() {
  if (sweepAbort) return;
  const sw = el('btSweepBtn'), box = el('btSweepOut'), ctl = sweepAbort = new AbortController();
  sw.disabled = true; box.innerHTML = ''; let s = 0;
  const tm = setInterval(() => { s++; sw.textContent = `⏳ Проверяю... ${s}с`; }, 1000);
  ctl.signal.addEventListener('abort', () => { clearInterval(tm); sw.disabled = false; sw.textContent = SWEEP_LABEL; });
  try {
    const maker = state?.useMakerEntry ? 'true' : 'false';
    const res = await apiFetch('/api/backtest/sweep?maker=' + maker, { method: 'POST', body: '{}', signal: ctl.signal });
    let data = await res.json().catch(() => ({}));
    let ok = res.ok;
    // Сервер считает в фоне: опрашиваем готовность, обрывы связи не страшны.
    for (let i = 0; ok && !Array.isArray(data) && i < 420; i++) {
      await new Promise((done) => setTimeout(done, 3000));
      if (ctl.signal.aborted) return;
      const r = await apiJson('/api/backtest/sweep/result').catch(() => null);
      if (!r || !r.ok) continue;
      if (r.data.seconds > s) s = r.data.seconds; // после перезапуска приложения время берём с сервера
      if (r.data.status === 'done') { data = r.data.rows; if (r.data.warning) toast('Посчитано не всё. ' + r.data.warning); }
      else if (r.data.status !== 'running') { ok = false; data = { error: r.data.error || 'Результат не найден, запустите заново' }; }
    }
    if (ctl.signal.aborted) return;
    if (ok && Array.isArray(data)) {
      box.innerHTML =
        '<div class="note" style="margin-top:10px">Крупное число — итог за последние 30 дней. Подсвечены варианты с положительным средним R и на Train, и на Test.</div>' +
        data.map(r => {
          const bothPos = Number(r.trainExpectancyR) > 0 && Number(r.testExpectancyR) > 0;
          const border = bothPos ? 'border-color:var(--acc-line);background:var(--acc-soft);' : '';
          return `<div class="lock-row" style="margin-top:8px;padding:10px;border:1px solid var(--line);border-radius:10px;${border}">
            <div style="min-width:0;padding-right:8px">
              <b>${esc(r.mode)}</b> <span class="pill" style="margin-left:4px">R:R 1:${fmt(r.rr, 1)}</span>
              <div class="note" style="margin-top:4px">Train: <b>${esc(r.trainTrades)}</b> сд. · PF <b>${fmt(r.trainProfitFactor, 2)}</b> · ср. <b>${signed(r.trainExpectancyR, 3)} R</b></div>
              <div class="note">Test (30д): <b>${esc(r.testTrades)}</b> сд. · PF <b>${fmt(r.testProfitFactor, 2)}</b> · ср. <b>${signed(r.testExpectancyR, 3)} R</b> · DD <b>−${fmt(r.testMaxDrawdownR, 1)} R</b></div>
            </div>
            <b class="mono ${Number(r.testTotalR) >= 0 ? 'pos' : 'negc'}" style="font-size:14px;white-space:nowrap">${signed(r.testTotalR, 1)} R</b>
          </div>`;
        }).join('');
    } else toast(data.error || 'Ошибка проверки');
  } catch (e) {
    if (!ctl.signal.aborted) toast('Связь прервалась, запустите проверку ещё раз');
  } finally {
    if (sweepAbort === ctl) { sweepAbort = null; clearInterval(tm); sw.disabled = false; sw.textContent = SWEEP_LABEL; }
  }
}
async function sendBtFile(event) {
  const b = event.currentTarget;
  b.disabled = true;
  try {
    const { ok, data } = await apiJson('/api/backtest/export', {});
    toast(ok ? 'Файл отправлен в бота' : (data.error || 'Не удалось отправить файл'));
  } catch {
    toast('Связь прервалась, попробуйте ещё раз');
  } finally {
    b.disabled = false;
  }
}
const SWEEP_LABEL = '🧪 Проверить на свежих данных (Train / Test)';

async function toggleScanner() {
  if (scannerReqInFlight) return;
  const target = !state.isRunning, prev = state.isRunning;
  scannerReqInFlight = true; state.isRunning = target;
  markMutation(); renderState(); updateMainButton(); haptic('light');
  try {
    const { ok, data } = await apiJson('/api/control', { isRunning: target });
    if (!ok) { state.isRunning = prev; toast(data.error || 'Не удалось переключить сканер'); haptic('error'); }
    else state.isRunning = !!data.isRunning;
  } finally {
    scannerReqInFlight = false; markMutation(); renderState(); updateMainButton();
  }
}

async function control(patch, undoPatch) {
  const prev = { ...state };
  state = { ...state, ...patch };
  if (patch.tradingMode) state.mode = patch.tradingMode;
  markMutation(); renderState(); updateMainButton(); haptic('light');
  const { ok, data } = await apiJson('/api/control', patch);
  if (!ok) { state = prev; renderState(); updateMainButton(); toast(data.error || 'Не удалось выполнить действие'); haptic('error'); return; }
  if (data.tradingMode) { state.tradingMode = data.tradingMode; state.mode = data.tradingMode; state.liveMode = !!data.liveMode; renderState(); updateMainButton(); }
  if (undoPatch) toast('Готово', { label: 'Отменить', fn: () => control(undoPatch) });
}

function setSetting(patch, undoPatch, label) {
  btCancel(); btClear();
  const prev = { ...state, filters: { ...state.filters } };
  state = { ...state, ...patch, filters: { ...(state.filters || {}), ...patch } };
  markMutation(); renderState(); haptic('light');
  pendingSettingsPatch = { ...pendingSettingsPatch, ...patch };
  clearTimeout(settingsDebounceTimer);
  settingsDebounceTimer = setTimeout(async () => {
    const toSend = { ...pendingSettingsPatch };
    pendingSettingsPatch = {};
    const { ok, data } = await apiJson('/api/settings', toSend);
    if (!ok) { state = prev; renderState(); toast(data.error || 'Ошибка настройки'); haptic('error'); return; }
    if (undoPatch && label) toast(label, { label: 'Отменить', fn: () => setSetting(undoPatch, null, null) });
  }, 350);
}

function toggleFilter(key, on) {
  state.filters = { ...(state.filters || {}), [key]: on };
  setSetting({ [key]: on }, { [key]: !on }, null);
}

async function acceptSignal() {
  if (!activeSignalId) return;
  const id = activeSignalId;
  activeSignalId = null; state.pendingSignal = null;
  markMutation(); renderState(); updateMainButton();
  const { ok, data } = await apiJson('/api/signals/' + encodeURIComponent(id) + '/accept', {});
  toast(ok ? (data.message || 'Ордер отправлен') : (data.error || 'Ошибка входа'));
  haptic(ok ? 'success' : 'error');
  refreshAll();
}

async function skipSignal() {
  if (!activeSignalId) return;
  const id = activeSignalId;
  activeSignalId = null; state.pendingSignal = null;
  markMutation(); renderState(); updateMainButton();
  await apiJson('/api/signals/' + encodeURIComponent(id) + '/skip', {});
  haptic('light');
}

function syncSegs(tMode) {
  const setIdx = (id, idx) => { const seg = el(id); if (seg) seg.querySelectorAll('button').forEach((b, i) => b.classList.toggle('active', i === idx)); };
  setIdx('segAuto', state.isAutoMode ? 0 : 1);
  setIdx('segMode', tMode === 'PAPER' ? 0 : tMode === 'DEMO' ? 1 : 2);
  setIdx('segMaker', state.useMakerEntry ? 1 : 0);
  setIdx('segRisk', state.autoRiskMode !== false ? 0 : 1);
  setIdx('segDll', state.dailyLossLimitOn === true ? 0 : 1);
  setIdx('segBe', !!state.moveStopToBeAfterPartial ? 1 : 0);
  UI.updateExecHint();
}

function syncRrControls() {
  const rr = Number(state.targetRr || 2.0);
  el('rrBadge').textContent = '1:' + fmt(rr, 1);
  if (el('calcRr')) el('calcRr').value = rr;
  document.querySelectorAll('#rrChips .chip').forEach((x) => x.classList.toggle('active', Math.abs(Number(x.dataset.rr) - rr) < 0.05));
  UI.calcUpdate();
}

function syncControls() {
  syncSegs(curMode());
  syncRrControls();
  document.querySelectorAll('#tfChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.tf === state.timeframePair));
  document.querySelectorAll('#rankChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.r === ((['B','C'].includes(state.minRank)) ? 'A' : state.minRank)));
  document.querySelectorAll('#filterChips .chip').forEach((c) => c.classList.toggle('active', !!(state.filters || {})[c.dataset.f]));
  document.querySelectorAll('#anModeChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.m === analyticsModeFilter));
  document.querySelectorAll('#jfChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.jf === journal.filterPnl));
  syncZParams();
  syncRiskControls();
}

const Z_PARAM_MAP = { zEntrySel: 'zEntry', zMaxSel: 'zMax', zWindowSel: 'zWindow', btcMoveSel: 'btcMoveMax', regimeSel: 'regimeMaxPhi', btcTrendSel: 'btcTrendMax', betaSel: 'betaAdjust', shortSel: 'shortOnly' };

function bindZParams() {
  Object.entries(Z_PARAM_MAP).forEach(([id, key]) => {
    const e = el(id);
    if (!e) return;
    e.onchange = () => setSetting({ [key]: key === 'betaAdjust' || key === 'shortOnly' ? e.value === '1' : Number(e.value) }, null, 'Z-Score: ' + key + ' = ' + e.value);
  });
}

function syncZParams() {
  Object.entries(Z_PARAM_MAP).forEach(([id, key]) => {
    const e = el(id);
    let v = getZVal(key);
    if (!e || v == null || document.activeElement === e) return;
    if (key === 'betaAdjust' || key === 'shortOnly') v = v ? 1 : 0;
    const want = String(Number(v));
    const opt = Array.from(e.options).find((o) => String(Number(o.value)) === want);
    if (opt) e.value = opt.value;
  });
}

function renderAutoRisk() {
  const auto = state.autoRiskMode !== false;
  el('autoRiskBox').classList.toggle('hidden', !auto);
  el('manualRiskBox').classList.toggle('hidden', auto);
  const bud = el('riskBudgetInp');
  if (bud && state.riskBudgetUsdt != null && document.activeElement !== bud) bud.value = Number(state.riskBudgetUsdt);
  const pct = Number(state.baseRiskPct || 5);
  document.querySelectorAll('#paceChips .chip').forEach((c) => c.classList.toggle('active', Number(c.dataset.pct) === pct));
  const budget = Number(state.riskBudgetUsdt || 0), R = budget * pct / 100;
  const ph = el('paceHint');
  if (ph) ph.textContent = auto
    ? 'Ставки по рангам: ZN ' + fmt(R * 1.75, 2) + '$ · SS ' + fmt(R * 1.5, 2) + '$ · S+ ' + fmt(R * 1.25, 2) + '$ · S ' + fmt(R, 2) + '$ · A ' + fmt(R * 0.75, 2) + '$. Стоп сканера при −' + fmt(budget, 2) + '$'
    : 'Авто-риск выключен: фиксированный риск на сделку в USDT.';
  const pnl = Number(state.budgetPnl || 0), pb = el('paperBalance'), isPaper = (state.tradingMode || 'PAPER') === 'PAPER';
  if (pb) {
    pb.classList.toggle('hidden', !(auto && isPaper));
    if (auto && isPaper) pb.textContent = 'Виртуальный баланс: ' + fmt(budget + pnl, 2) + '$ (' + (budget > 0 ? (pnl / budget * 100 >= 0 ? '+' : '') + fmt(pnl / budget * 100, 1) : '0.0') + '% к бюджету)';
  }
  const ts = el('btnTestSignal'); if (ts) ts.classList.toggle('hidden', !isPaper);
  const bi = auto ? 'Бюджет ' + fmt(budget, 2) + '$ · Итог с момента сброса ' + signed(pnl) + '$' : 'Авто-риск выключен (ручной режим).';
  if (el('budgetInfo')) el('budgetInfo').textContent = bi;
  if (el('profBudgetNote')) el('profBudgetNote').textContent = bi;
  UI.setCalcBudget(budget);
  UI.setCalcPace(pct);
}

function syncRiskControls() {
  renderAutoRisk();
  const risk = el('riskUsdtInp');
  if (risk && state.riskUsdt != null && document.activeElement !== risk) risk.value = Number(state.riskUsdt);
  const frac = el('calcFrac'), pr = el('calcPr');
  let touched = false;
  if (frac && state.partialCloseFraction != null && document.activeElement !== frac) { frac.value = Math.round(Number(state.partialCloseFraction) * 100); touched = true; }
  if (pr && state.partialTakeProfitR != null && document.activeElement !== pr) { pr.value = Number(state.partialTakeProfitR); touched = true; }
  if (touched) UI.calcUpdate();
}

function saveBudget() {
  const v = Number(String(el('riskBudgetInp').value).replace(',', '.'));
  if (!(v >= 1 && v <= 1000000)) { toast('Бюджет: от 1 до 1 000 000 USDT'); return; }
  setSetting({ riskBudgetUsdt: v }, { riskBudgetUsdt: state.riskBudgetUsdt }, 'Бюджет риска: ' + fmt(v, 2) + ' USDT');
}

function saveRisk() {
  const v = Number(String(el('riskUsdtInp').value).replace(',', '.'));
  if (!(v >= 0.5 && v <= 10000)) { toast('Риск: от 0.5 до 10000 USDT'); return; }
  setSetting({ riskUsdt: v }, { riskUsdt: state.riskUsdt }, 'Риск на сделку: ' + fmt(v, 2) + ' USDT');
}

async function loadProfile() {
  const res = await apiFetch('/api/profile');
  if (!res.ok) return;
  const p = await res.json();
  curProfile = p;
  el('profName').textContent = p.username;
  el('profTier').textContent = p.plan;
  if (p.tier !== undefined && p.tier !== null) { state.tier = p.tier; if (p.caps) state.caps = p.caps; applyTierUi(); }
  el('profSub').textContent = p.tier >= 1 ? 'ApexFutures+: без ограничений' : 'Бесплатный тариф: до 5 сделок в день';
  el('profWr').textContent = p.winRate + '%';
  el('profTrades').textContent = p.tradesCount;
  el('profRr').textContent = (p.netRr >= 0 ? '+' : '') + p.netRr + ' R';
  el('profRr').className = p.netRr >= 0 ? 'pos' : 'negc';
  el('profMode').textContent = (p.tradingMode || state.tradingMode || 'PAPER').toUpperCase();
  el('valApiKey').textContent = p.hasApiKey ? '•••••••••••• (сохранён)' : 'Не задан';
  el('valDemoApiKey').textContent = p.hasDemoApiKey ? '•••••••••••• (сохранён)' : 'Не задан';
  el('valTgChat').textContent = p.hasTgChat ? 'Привязан' : 'Не привязан';
  el('btnClearKeys').classList.toggle('hidden', !p.hasApiKey);
  el('btnClearDemoKeys').classList.toggle('hidden', !p.hasDemoApiKey);
  detectAdmin();
}

const pay = { plan: null, phone: '+7 *** *** ** **', isAdmin: false, pending: null };
const TIER_PERKS = {
  'START': 'PAPER и DEMO, базовый набор настроек',
  'BEGINNER': 'Настройки, реальный счёт, 2 стратегии',
  'STARTUP': 'Все стратегии + полная тема',
  'STARTUP+': '+ защита от слива за день, фильтры разворота (без полной темы)',
  'EXPERT': 'Полный функционал',
  'INSANE': 'Полный функционал, 90 дней',
  'CRAZY': 'Полный функционал, 360 дней'
};
async function loadPlans() {
  const r = await apiJson('/api/billing/info');
  const box = el('plansList');
  if (!r.ok || !r.data) { box.innerHTML = '<div class="empty-state">Не удалось загрузить тарифы</div>'; return; }
  const d = r.data; pay.phone = d.phone || pay.phone; pay.isAdmin = !!d.isAdmin;
  if (d.isAdmin) { box.innerHTML = '<div class="plan-row active"><div><b>ApexFutures+</b><div class="note">Включён автоматически по вашей роли</div></div></div>'; hide('payBox'); loadPayAdmin(); return; }
  box.innerHTML = (d.plans || []).map((pl) =>
    '<div class="plan-row' + (curProfile && curProfile.plan && curProfile.plan.indexOf(pl.planName + ' ') === 0 ? ' active' : '') + '" data-plan="' + esc(pl.planName) + '" style="cursor:pointer">' +
      '<div><b>' + esc(pl.planName) + '</b><div class="note">' + esc(TIER_PERKS[pl.planName] || pl.description || '') + '</div></div>' +
      '<div style="text-align:right"><div class="plan-price">' + esc(pl.priceRUB) + ' ₽ / ' + esc(pl.durationDays) + ' дн.</div></div>' +
    '</div>').join('') || '<div class="empty-state">Тарифов пока нет</div>';
  box.querySelectorAll('[data-plan]').forEach((row) => { row.onclick = () => openPay(row.dataset.plan); });
  refreshPayStatus();
}
async function openPay(plan) {
  pay.plan = plan; el('payPlan').textContent = plan; el('payPromo').value = ''; el('payPhone').textContent = pay.phone;
  show('payBox'); await payQuote(); el('payBox').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
}
async function payQuote() {
  const promo = el('payPromo').value.trim();
  const r = await apiJson('/api/billing/quote', { planName: pay.plan, promo });
  const out = el('payAmount');
  if (!r.ok) { out.textContent = (r.data && r.data.error) || 'Ошибка'; el('payConfirm').disabled = true; return; }
  out.textContent = 'К оплате: ' + r.data.amount + ' ₽' + (r.data.amount !== r.data.price ? ' (вместо ' + r.data.price + ' ₽)' : '');
  el('payConfirm').disabled = !!pay.pending;
}
async function payConfirm() {
  const promo = el('payPromo').value.trim();
  el('payConfirm').disabled = true;
  const r = await apiJson('/api/billing/request', { planName: pay.plan, promo });
  if (!r.ok) { toast((r.data && r.data.error) || 'Ошибка'); el('payConfirm').disabled = false; return; }
  toast('Заявка отправлена: ждите проверки'); hide('payBox'); refreshPayStatus();
}
async function refreshPayStatus() {
  const r = await apiJson('/api/billing/status');
  if (!r.ok || !r.data) return;
  pay.pending = r.data.pending;
  const unseen = r.data.unseen || [], nb = el('payNotice');
  let html = '';
  if (r.data.pending) html += '<div class="note">⏳ Заявка на ' + esc(r.data.pending.planName) + ' (' + esc(r.data.pending.amountRUB) + ' ₽) на проверке</div>';
  unseen.forEach((u) => { html += '<div class="note" style="color:' + (u.status === 'approved' ? 'var(--green,#2ecc71)' : 'var(--red,#e74c3c)') + '">' + (u.status === 'approved' ? '✅ Оплата подтверждена: ' + esc(u.planName) : '❌ Заявка отклонена: ' + esc(u.planName)) + '</div>'; });
  if (nb) { nb.innerHTML = html; nb.classList.toggle('hidden', !html); }
  const bang = el('profBang'); if (bang) bang.classList.toggle('hidden', !unseen.some((u) => u.status === 'approved'));
}
async function payMarkSeen() {
  await apiJson('/api/billing/seen', {});
  const bang = el('profBang'); if (bang) bang.classList.add('hidden');
}
async function loadPayAdmin() {
  const r = await apiJson('/api/billing/admin/pending');
  const card = el('payAdminCard');
  if (!card) return;
  if (!r.ok || !Array.isArray(r.data)) { card.classList.add('hidden'); return; }
  card.classList.remove('hidden');
  el('payAdminList').innerHTML = r.data.map((x) =>
    '<div class="plan-row"><div><b>#' + x.id + ' ' + esc(x.username) + '</b><div class="note">' + esc(x.planName) + ' · ' + esc(x.amountRUB) + ' ₽' + (x.promoCode ? ' · ' + esc(x.promoCode) : '') + '</div></div>' +
    '<div class="row" style="gap:6px"><button class="btn" data-pay-ok="' + x.id + '" type="button">✅ Выдать</button><button class="btn btn-danger" data-pay-no="' + x.id + '" type="button">✖</button></div></div>'
  ).join('') || '<div class="note">Заявок нет</div>';
  card.querySelectorAll('[data-pay-ok]').forEach((b) => { b.onclick = async () => { const q = await apiJson('/api/billing/admin/' + b.dataset.payOk + '/approve', {}); toast(q.ok ? 'Тариф выдан' : ((q.data && q.data.error) || 'Ошибка')); loadPayAdmin(); }; });
  card.querySelectorAll('[data-pay-no]').forEach((b) => { b.onclick = async () => { await apiJson('/api/billing/admin/' + b.dataset.payNo + '/reject', {}); loadPayAdmin(); }; });
}

const admState = { isAdmin: false, isSuper: false, plans: [], timer: null };
async function detectAdmin() {
  const r = await apiJson('/api/admin/users?take=1');
  admState.isAdmin = r.ok; admState.isSuper = false;
  if (r.ok) { const a = await apiJson('/api/admin/audit?take=1'); admState.isSuper = a.ok; }
  el('adminCard').classList.toggle('hidden', !admState.isAdmin);
  el('admRole').textContent = admState.isSuper ? 'SUPERADMIN' : 'ADMIN';
  if (admState.isAdmin) { await loadAdminPlans(); await loadAdminUsers(); }
}
async function loadAdminPlans() {
  const r = await apiJson('/api/admin/plans');
  if (!r.ok || !Array.isArray(r.data)) return;
  admState.plans = r.data;
  el('admPlan').innerHTML = r.data.filter((p) => p.durationDays || admState.isSuper)
    .map((p) => '<option value="' + esc(p.planName) + '">' + esc(p.planName) + (p.durationDays ? ' (' + esc(p.durationDays) + ' дн.)' : ' (безлимит)') + '</option>').join('');
}
async function loadAdminUsers() {
  const q = el('admSearch').value.trim();
  const r = await apiJson('/api/admin/users?take=50' + (q ? '&q=' + encodeURIComponent(q) : ''));
  if (!r.ok || !Array.isArray(r.data)) { el('admUsers').innerHTML = '<div class="empty-state">Нет доступа</div>'; return; }
  if (!r.data.length) { el('admUsers').innerHTML = '<div class="empty-state">Никого не найдено</div>'; return; }
  el('admUsers').innerHTML = r.data.map((u) => {
    const until = u.lifetime ? 'бессрочно' : (u.planExpiresAt ? 'до ' + new Date(u.planExpiresAt).toLocaleDateString('ru-RU') : '—');
    const roleBadge = u.role === 'SuperAdmin' ? '<span class="rank-badge">SUPER</span> ' : (u.role === 'Admin' ? '<span class="rank-badge">ADMIN</span> ' : '');
    const canRole = admState.isSuper && u.role !== 'SuperAdmin';
    return '<div class="lock-row" data-uid="' + esc(u.id) + '" data-name="' + esc(u.username) + '" style="align-items:flex-start;flex-wrap:wrap">' +
      '<div style="min-width:0"><b>' + esc(u.username) + '</b> ' + roleBadge +
      '<span class="pill green" style="margin-left:4px">' + (u.active ? 'АКТИВЕН' : 'НЕТ ДОСТУПА') + '</span>' +
      '<div class="note">#' + esc(u.id) + (u.telegramUsername ? ' · @' + esc(u.telegramUsername) : '') + ' · ' + esc(u.plan) + ' · ' + esc(until) + '</div></div>' +
      '<div class="chips" style="justify-content:flex-end">' +
        (u.role === 'User' ? '<button class="chip" data-act="grant" type="button">Выдать</button>' +
        '<button class="chip" data-act="revoke" type="button">Отозвать</button>' : '') +
        (canRole ? '<button class="chip" data-act="role" data-role="' + (u.role === 'Admin' ? 'User' : 'Admin') + '" type="button">' + (u.role === 'Admin' ? 'Снять админа' : 'Сделать админом') + '</button>' : '') +
      '</div></div>';
  }).join('');
}
async function admAction(act, row, btn) {
  const userId = Number(row.dataset.uid), name = row.dataset.name, msg = el('admMsg');
  const showMsg = (r) => { msg.style.color = r.ok ? 'var(--pos)' : 'var(--neg)'; msg.textContent = r.data.message || r.data.error || (r.ok ? 'Готово' : 'Ошибка'); haptic(r.ok ? 'success' : 'error'); loadAdminUsers(); };
  if (act === 'grant') {
    const plan = el('admPlan').value;
    confirmDialog('Выдать тариф?', plan + ' → ' + name, async () => { closeModal('confirmModal'); showMsg(await apiJson('/api/admin/grant', { userId, planName: plan })); });
  } else if (act === 'revoke') {
    confirmDialog('Отозвать подписку?', name, async () => { closeModal('confirmModal'); showMsg(await apiJson('/api/admin/revoke', { userId })); });
  } else if (act === 'role') {
    const role = btn.dataset.role;
    confirmDialog('Изменить роль?', name + ' → ' + role, async () => { closeModal('confirmModal'); showMsg(await apiJson('/api/admin/role', { userId, role })); });
  }
}
async function loadAudit() {
  const r = await apiJson('/api/admin/audit?take=50');
  if (!r.ok || !Array.isArray(r.data)) { el('admAudit').innerHTML = '<div class="empty-state">Нет доступа</div>'; return; }
  const what = { grant_plus: 'выдал подписку', grant: 'выдал бессрочную подписку', revoke_plus: 'отозвал подписку', role: 'изменил роль', merge: 'объединил аккаунты', promo: 'активировал промокод', promo_create: 'создал промокод' };
  el('admAudit').innerHTML = r.data.length ? r.data.map((a) =>
    '<div class="lock-row" style="align-items:flex-start"><div><div><b>' + esc(a.actor) + '</b> ' + esc(what[a.action] || a.action) +
    (a.target && a.targetUserId !== a.actorUserId ? ' → <b>' + esc(a.target) + '</b>' : '') + '</div>' +
    '<div class="note">' + esc(a.details || '') + '</div></div>' +
    '<span class="note mono">' + esc(new Date(a.createdAt + (String(a.createdAt).endsWith('Z') ? '' : 'Z')).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</span></div>'
  ).join('') : '<div class="empty-state">Записей нет</div>';
}

function openRevealModal() { el('revealErr').textContent = ''; el('revealPassInput').value = ''; openModal('revealModal'); }
async function doReveal() {
  const { ok, data } = await apiJson('/api/profile/reveal', { password: el('revealPassInput').value });
  if (!ok) { el('revealErr').textContent = data.error || 'Неверный пароль'; haptic('error'); return; }
  el('valApiKey').textContent = data.bybitApiKey || 'Не задан';
  if (data.bybitDemoApiKey && el('valDemoApiKey')) el('valDemoApiKey').textContent = data.bybitDemoApiKey;
  el('valTgChat').textContent = data.telegramChat || 'Не привязан';
  closeModal('revealModal');
  setTimeout(loadProfile, 8000);
}
async function saveKeys() {
  const btn = el('btnDoSaveKeys'); btn.disabled = true;
  el('keysMsg').style.color = ''; el('keysMsg').textContent = 'Сохраняю и проверяю на бирже...';
  try {
    const { ok, data } = await apiJson('/api/profile/keys', { bybitApiKey: el('inApiKey').value, bybitApiSecret: el('inApiSecret').value, kind: el('inKeyKind').value });
    if (!ok) { el('keysMsg').style.color = 'var(--neg)'; el('keysMsg').textContent = data.error || 'Ошибка'; haptic('error'); return; }
    el('inApiKey').value = ''; el('inApiSecret').value = '';
    closeModal('keysModal');
    toast(data.verified ? '✅ ' + data.message : '⚠️ ' + data.message + (data.warning ? ': ' + data.warning : ''));
    haptic('success'); loadProfile(); refreshState();
  } finally { btn.disabled = false; }
}
async function linkTelegram() {
  const { ok, data } = await apiJson('/api/telegram/link-code', {});
  if (!ok) { toast(data.error || 'Ошибка'); return; }
  el('tgLinkCode').textContent = '/link ' + data.code;
  el('tgLinkText').textContent = data.botEnabled
    ? 'Откройте бота' + (data.bot ? ' @' + data.bot : '') + ' в Telegram и отправьте команду (код действует ' + data.minutes + ' минут):'
    : 'Отправьте боту в Telegram команду:';
  show('tgLinkBox');
  if (tg && tg.openTelegramLink && data.bot) {
    try { tg.openTelegramLink('https://t.me/' + String(data.bot).replace('@', '') + '?start=link_' + data.code); } catch {}
  }
}

let promoAdminLoaded = false;
function promoCalc() {
  const sel = el('promoPlan'), pl = (admState.plans || []).find((p) => p.planName === (sel && sel.value));
  const pct = Math.min(100, Math.max(0, Number(el('promoPct').value) || 0)), box = el('promoCalc');
  if (!box) return;
  if (!pl) { box.textContent = ''; return; }
  const price = Number(pl.priceRUB || 0), fin = Math.round(price * (100 - pct)) / 100;
  box.textContent = 'Цена ' + price + ' ₽ → со скидкой ' + pct + '%: ' + fin + ' ₽' + (pct >= 100 ? ' (тариф выдаётся бесплатно)' : '');
}
async function loadPromoTab() {
  if (!promoAdminLoaded) { await detectAdmin(); promoAdminLoaded = true; }
  const sup = !!admState.isSuper;
  el('promoAdmin').classList.toggle('hidden', !sup);
  el('promoList').classList.toggle('hidden', !sup);
  if (!sup) return;
  const plans = admState.plans || [];
  el('promoPlan').innerHTML = plans.map((p) => '<option value="' + esc(p.planName) + '">' + esc(p.planName) + ' — ' + esc(p.priceRUB) + ' ₽</option>').join('');
  promoCalc(); loadPromos();
}
async function loadPromos() {
  const r = await apiJson('/api/admin/promos'), box = el('promoRows');
  if (!box) return;
  if (!r.ok || !Array.isArray(r.data) || !r.data.length) { box.innerHTML = '<div class="note">Пока нет кодов</div>'; return; }
  box.innerHTML = r.data.map((p) =>
    '<div style="padding:8px 0;border-top:1px solid var(--line)"><div class="row between" style="gap:8px"><b class="mono" style="font-size:12px;word-break:break-all">' + esc(p.code) + '</b>' +
    '<span class="row" style="gap:6px;flex-wrap:nowrap"><button class="chip" data-pc="copy" data-c="' + esc(p.code) + '" type="button">Копия</button><button class="chip" data-pc="del" data-id="' + esc(p.id) + '" type="button">✕</button></span></div>' +
    '<div class="note">' + esc(p.plan || '—') + ' · -' + esc(p.discount) + '% · ' + esc(p.usedCount) + '/' + esc(p.maxUses) + ' · до ' + new Date(p.expiresAt).toLocaleDateString('ru-RU') + ' · ' + (p.active ? '🟢 активен' : '⚪ неактивен') + '</div></div>').join('');
}
function bindPromo() {
  const pr = el('btnPromoRedeem'); if (!pr) return;
  pr.onclick = async () => {
    const code = el('promoCodeInp').value.trim();
    if (!code) { el('promoMsg').textContent = 'Введите промокод'; return; }
    pr.disabled = true;
    const r = await apiJson('/api/promo/redeem', { code });
    pr.disabled = false;
    el('promoMsg').textContent = r.ok ? r.data.message : ((r.data && r.data.error) || 'Ошибка');
    el('promoMsg').className = 'note ' + (r.ok ? 'pos' : 'negc');
    if (r.ok) { el('promoCodeInp').value = ''; try { refreshState && refreshState(); } catch {} }
  };
  if (el('promoPlan')) el('promoPlan').onchange = promoCalc;
  if (el('promoPct')) el('promoPct').oninput = promoCalc;
  document.querySelectorAll('#promoPctChips .chip').forEach((c) => { c.onclick = () => { el('promoPct').value = c.dataset.p; promoCalc(); }; });
  if (el('btnPromoCreate')) el('btnPromoCreate').onclick = async () => {
    const body = { planName: el('promoPlan').value, discountPercent: Number(el('promoPct').value), maxUses: Number(el('promoUses').value) || 1, validDays: Number(el('promoDays').value) || 30 };
    const r = await apiJson('/api/admin/promos', body);
    if (!r.ok) { toast((r.data && r.data.error) || 'Ошибка'); return; }
    el('promoNew').textContent = r.data.code;
    try { navigator.clipboard.writeText(r.data.code); toast('Код создан и скопирован'); } catch { toast('Код создан'); }
    loadPromos();
  };
  if (el('promoRows')) el('promoRows').addEventListener('click', async (e) => {
    const b = e.target.closest('[data-pc]'); if (!b) return;
    if (b.dataset.pc === 'copy') { try { navigator.clipboard.writeText(b.dataset.c); toast('Скопировано'); } catch {} }
    else if (b.dataset.pc === 'del') { const r = await apiJson('/api/admin/promos/' + b.dataset.id, undefined, 'DELETE'); if (r.ok) loadPromos(); }
  });
}

document.addEventListener('DOMContentLoaded', async () => {
  initTelegram();
  renderSound();

  el('authTabLogin').onclick = () => setAuthMode('login');
  el('authTabReg').onclick = () => setAuthMode('register');
  el('authSubmit').onclick = submitAuth;
  el('btnForgot').onclick = () => {
    const box = el('authRecWrap'), on = box.classList.toggle('hidden') === false;
    el('authPass').placeholder = on ? 'Новый пароль (от 8 символов)' : 'Пароль (от 8 символов)';
    el('authSubmit').textContent = on ? 'Восстановить доступ' : (authMode === 'login' ? 'Войти в терминал' : 'Создать аккаунт');
    el('authMsg').textContent = on ? 'Укажите логин, ключ восстановления и новый пароль' : '';
  };
  el('btnRecoveryAck').onclick = () => { awaitingRecoveryAck = false; hide('recoveryBox'); showTerminal(); };
  el('authPass').addEventListener('keydown', (e) => { if (e.key === 'Enter') submitAuth(); });
  el('authUser').addEventListener('keydown', (e) => { if (e.key === 'Enter') el('authPass').focus(); });

  document.querySelectorAll('.nav-btn').forEach((b) => b.addEventListener('click', () => goTab(b.dataset.tab)));

  el('scanBtn').onclick = toggleScanner;
  el('soundBtn').onclick = () => {
    soundOn = !soundOn; localStorage.setItem('apex_sound', soundOn ? '1' : '0');
    renderSound(); if (soundOn) beep('open'); toast(soundOn ? 'Звук включён' : 'Звук выключен');
  };
  el('panicBtn').onclick = () => confirmDialog('PANIC', 'Остановить сканер и закрыть все открытые позиции по рынку?', async () => {
    closeModal('confirmModal');
    const symbols = (state.positions || []).map((p) => p.symbol);
    await control({ isRunning: false });
    for (const s of symbols) await apiJson('/api/positions/' + encodeURIComponent(s) + '/close', {});
    toast('🛑 Сканер остановлен, закрыто: ' + symbols.length);
    haptic('warning'); refreshAll();
  });

  UI.wireSeg('segAuto', (btn) => { const auto = btn.textContent.indexOf('АВТО') >= 0; control({ isAutoMode: auto }, { isAutoMode: !auto }); });
  UI.wireSeg('segMode', (btn) => { const m = btn.dataset.mode; if (m === 'PAPER') control({ tradingMode: 'PAPER', liveMode: false }); else tryExchangeMode(m); });
  UI.wireSeg('segMaker', (btn) => { const maker = btn.textContent.indexOf('MAKER') >= 0; setSetting({ useMakerEntry: maker }, { useMakerEntry: !maker }, maker ? 'Maker-вход включён' : 'Market-вход включён'); });
  UI.wireSeg('segRisk', (btn) => { setSetting({ autoRiskMode: btn.textContent.indexOf('Авто') >= 0 }, { autoRiskMode: !(btn.textContent.indexOf('Авто') >= 0) }, null); });
  UI.wireSeg('segDll', (btn) => { const on = btn.textContent.trim() === 'ВКЛ'; setSetting({ dailyLossLimitOn: on }, { dailyLossLimitOn: !on }, null); });
  UI.wireSeg('segBe', (btn) => { const on = btn.textContent.trim() === 'ВКЛ'; setSetting({ moveStopToBeAfterPartial: on }, { moveStopToBeAfterPartial: !on }, null); });

  el('riskBudgetSave').onclick = saveBudget;
  el('riskBudgetInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveBudget(); });
  el('riskUsdtSave').onclick = saveRisk;
  el('riskUsdtInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveRisk(); });
  el('modeLockGo').onclick = () => { hide('modeLockPlate'); goTab('profile'); };

  document.querySelectorAll('#tfChips .chip').forEach((c) => c.onclick = () => setSetting({ timeframePair: c.dataset.tf }, { timeframePair: state.timeframePair }, 'ТФ: ' + c.dataset.tf));
  document.querySelectorAll('#rankChips .chip').forEach((c) => c.onclick = () => setSetting({ minRank: c.dataset.r }, { minRank: state.minRank }, 'Ранг: ' + c.dataset.r));
  document.querySelectorAll('#paceChips .chip').forEach((c) => c.onclick = () => setSetting({ baseRiskPct: Number(c.dataset.pct) }, null, null));
  el('rrChips').onclick = (e) => {
    const bt = e.target.closest('[data-rr]');
    if (bt) setSetting({ mode: 'ZScore', targetRr: Number(bt.dataset.rr) }, null, 'Целевой R:R 1:' + bt.dataset.rr);
  };
  el('filterChips').addEventListener('click', (e) => {
    const c = e.target.closest('.chip'); if (!c) return; e.stopPropagation();
    const on = !c.classList.contains('active'); c.classList.toggle('active', on); toggleFilter(c.dataset.f, on);
  }, true);

  el('calcFrac').addEventListener('change', () => setSetting({ partialCloseFraction: Number(el('calcFrac').value) / 100 }, null, null));
  el('calcPr').addEventListener('change', () => setSetting({ partialTakeProfitR: Number(el('calcPr').value) }, null, null));

  el('btnResetBudget').onclick = async () => {
    const { ok, data } = await apiJson('/api/budget/reset', {});
    if (!ok) { toast((data && data.error) || 'Не удалось сбросить'); return; }
    state = { ...state, budgetPnl: 0 }; renderAutoRisk(); toast('Виртуальный баланс сброшен');
  };
  el('btnTestSignal').onclick = async () => {
    const { ok, data } = await apiJson('/api/paper/test-signal', {});
    if (!ok) { toast((data && data.error) || 'Не удалось отправить тестовый сигнал'); haptic('error'); return; }
    toast('Тестовый сигнал отправлен в Telegram'); refreshState();
  };

  el('sigBody').addEventListener('click', (e) => { const b = e.target.closest('[data-act]'); if (b) (b.dataset.act === 'accept' ? acceptSignal() : skipSignal()); });
  el('posBody').addEventListener('click', (e) => {
    const close = e.target.closest('[data-close]'); if (!close) return; const sym = close.dataset.close;
    confirmDialog('Закрыть ' + sym + '?', 'Позиция будет закрыта по рынку.', async () => { closeModal('confirmModal'); await apiJson('/api/positions/' + encodeURIComponent(sym) + '/close', {}); refreshAll(); });
  });
  el('tradesBody').addEventListener('click', (e) => {
    const row = e.target.closest('[data-trade]'); if (!row) return;
    const t = trades.find((x) => String(x.id) === row.dataset.trade); if (t) openTradeModal(t);
  });

  document.querySelectorAll('#anModeChips .chip').forEach((c) => c.onclick = () => { analyticsModeFilter = c.dataset.m; renderAnalytics(); });
  el('jSearch').oninput = (e) => { journal.q = e.target.value; renderJournal(); };
  el('jSide').onchange = (e) => { journal.side = e.target.value; renderJournal(); };
  el('jMode').onchange = (e) => { journal.mode = e.target.value; renderJournal(); };
  el('jSort').onchange = (e) => { journal.sort = e.target.value; renderJournal(); };
  el('jViews').onchange = (e) => { if (e.target.value !== '') applyView(Number(e.target.value)); };
  el('jSaveView').onclick = saveView;
  el('jExport').onclick = () => exportCsv(filteredTrades(), 'apex-journal.csv');
  document.querySelectorAll('#jfChips .chip').forEach((c) => c.onclick = () => { journal.filterPnl = c.dataset.jf; renderJournal(); });
  el('jExportSel').onclick = () => {
    const sel = filteredTrades().filter((t, i) => journal.selected.has(tradeKey(t, i)));
    if (!sel.length) { toast('Сначала выберите сделки'); return; }
    exportCsv(sel, 'apex-selected.csv');
  };
  el('journalBody').addEventListener('click', (e) => {
    const chk = e.target.closest('.jchk');
    if (chk) { e.stopPropagation(); const k = chk.dataset.sel; journal.selected.has(k) ? journal.selected.delete(k) : journal.selected.add(k); renderJournal(); return; }
    const tr = e.target.closest('tr[data-i]'); if (!tr) return;
    const t = filteredTrades()[Number(tr.dataset.i)]; if (t) openTradeModal(t);
  });
  el('viewNameOk').onclick = commitView;
  el('viewNameCancel').onclick = () => closeModal('viewNameModal');
  el('viewNameInput').addEventListener('keydown', (e) => { if (e.key === 'Enter') commitView(); });

  el('openBt').onclick = openBt;
  el('btnCloseBt').onclick = closeBt;
  if (el('btnCloseTrade')) el('btnCloseTrade').onclick = () => closeModal('tradeModal');
  el('btRunBtn').onclick = () => runBt(false);
  el('btSweepBtn').onclick = runBtSweep;
  el('btExportBtn').onclick = sendBtFile;
  el('ttExportBtn').onclick = sendBtFile;

  el('eqCanvas').addEventListener('mousemove', eqHover);
  el('eqCanvas').addEventListener('touchmove', eqHover, { passive: true });
  el('eqCanvas').addEventListener('mouseleave', () => { el('eqTip').style.opacity = 0; });
  window.addEventListener('resize', () => { if (activeTab === 'analytics') drawEquity(eqCurve); });

  el('admSearch').addEventListener('input', () => { clearTimeout(admState.timer); admState.timer = setTimeout(loadAdminUsers, 350); });
  el('admUsers').addEventListener('click', (e) => { const btn = e.target.closest('[data-act]'), row = e.target.closest('[data-uid]'); if (btn && row) admAction(btn.dataset.act, row, btn); });
  el('btnAudit').onclick = loadAudit;
  el('btnAdmGrant').onclick = async () => {
    const targetUser = el('admTarget').value.trim(); if (!targetUser) return;
    const { ok, data } = await apiJson('/api/admin/grant', { targetUser, planName: el('admPlan').value });
    el('admMsg').style.color = ok ? 'var(--pos)' : 'var(--neg)';
    el('admMsg').textContent = data.message || data.error || (ok ? 'Готово' : 'Ошибка');
    haptic(ok ? 'success' : 'error');
  };

  el('btnReveal').onclick = openRevealModal;
  el('btnCancelReveal').onclick = () => closeModal('revealModal');
  el('btnDoReveal').onclick = doReveal;
  el('btnEditKeys').onclick = () => { el('keysMsg').textContent = ''; el('keysMsg').style.color = ''; openModal('keysModal'); };
  el('btnCancelKeys').onclick = () => closeModal('keysModal');
  el('btnDoSaveKeys').onclick = saveKeys;
  el('btnClearKeys').onclick = () => confirmDialog('Удалить ключи Bybit?', 'Ключи будут удалены с сервера. LIVE-торговля станет недоступна.', async () => {
    closeModal('confirmModal'); const { data } = await apiJson('/api/profile/keys/clear', {});
    toast(data.message || 'Готово'); loadProfile(); refreshState();
  });
  el('btnClearDemoKeys').onclick = () => confirmDialog('Удалить demo-ключи?', 'Ключи демо-счёта будут удалены с сервера.', async () => {
    closeModal('confirmModal'); const { data } = await apiJson('/api/profile/keys/clear', { kind: 'demo' });
    toast(data.message || 'Готово'); loadProfile(); refreshState();
  });
  el('btnLinkTg').onclick = linkTelegram;
  el('copyTgCode').onclick = async () => {
    try { await navigator.clipboard.writeText(el('tgLinkCode').textContent); toast('Скопировано'); }
    catch { toast(el('tgLinkCode').textContent); }
  };
  el('btnLogout').onclick = logout;

  if (el('payConfirm')) el('payConfirm').onclick = payConfirm;
  if (el('payPromo')) el('payPromo').addEventListener('change', payQuote);
  setTimeout(refreshPayStatus, 3000);
  setInterval(() => { if (state.tier !== null && state.tier !== undefined) refreshPayStatus(); }, 60000);

  el('confirmOk').onclick = () => { const cb = confirmCb; confirmCb = null; closeAllModals(); if (cb) cb(); else if (token) renderState(); updateMainButton(); };
  el('confirmCancel').onclick = afterConfirmClose;
  el('modalScrim').addEventListener('click', afterConfirmClose);
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && openModalId) afterConfirmClose(); });
  document.addEventListener('pointerdown', () => { if (soundOn && audioCtx && audioCtx.state === 'suspended') audioCtx.resume(); }, { once: true });

  bindZParams();
  bindPromo();
  renderViewsSelect();
  if (token) showTerminal();
  else await tryTelegramAuth();
});

window.__goTab = goTab;
