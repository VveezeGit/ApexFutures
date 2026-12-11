'use strict';

/* =====================================================================
   ApexFutures · слой данных (app.js)
   Ядро интерфейса (темы, вкладки, тосты, калькулятор, сегменты) живёт
   во встроенном скрипте index.html и опубликовано как window.UI.
   Здесь — авторизация, опрос /api/state, рендер всех страниц,
   управление сканером/настройками, журнал, аналитика, бэктест,
   профиль, ключи, админка и Telegram-интеграция.
   ===================================================================== */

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
    return 'rgba(' + parseInt(m.slice(0, 2), 16) + ',' + parseInt(m.slice(2, 4), 16) + ',' + parseInt(m.slice(4, 6), 16) + ',' + a + ')';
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

// Защита от гонки запросов (Optimistic UI + Debounce + Lock)
let lastMutationAt = 0;
let activeMutations = 0;
let scannerReqInFlight = false;
let settingsDebounceTimer = null;
let pendingSettingsPatch = {};

let state = {
  isRunning: false, isAutoMode: true, liveMode: false, tradingMode: 'PAPER', useMakerEntry: false,
  timeframePair: '1h + 15m', minRank: 'A', targetRr: 2.0,
  wsConnected: false, lastTickSec: -1, mode: 'PAPER', hasKeys: false, hasLiveKeys: false, hasDemoKeys: false,
  tier: null, // 0 = нет подписки, 1 = START, 2 = PRO и выше (приходит из /api/state и /api/profile)
  filters: { orderBook: true, rsi: true },
  scanLog: [], scan: null,
  positions: [], pendingSignal: null
};
let trades = [];
let analyticsModeFilter = 'all';
// Сделки, закрытые из-за перезапуска сервера, — не торговый результат, в статистику не входят.
const isAborted = (t) => { const r = String(t.reason || ''); return r.includes('прервана перезапуском') || r.includes('[TEST]'); };
let journal = { q: '', side: 'all', mode: 'all', sort: 'date_desc', filterPnl: 'all', selected: new Set() };
let savedViews = [];
try { savedViews = JSON.parse(localStorage.getItem('apex_views') || '[]'); } catch { savedViews = []; }

const MAKER_FEE = 0.0002, TAKER_FEE = 0.00055, SLIP = 0.0001;

function markMutation() {
  lastMutationAt = Date.now();
}

function isUiFrozen() {
  return activeMutations > 0 || (Date.now() - lastMutationAt) < 2200;
}

function curMode() {
  return (state.tradingMode || state.mode || (state.liveMode ? 'LIVE' : 'PAPER')).toUpperCase();
}

// ===== Telegram =====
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
        if (openModalId) { const id = openModalId; closeAllModals(); confirmCb = null; if (token) renderState(); }
        else if (activeTab !== 'terminal') goTab('terminal');
        else tg.BackButton.hide();
      });
    }

    if (tg.MainButton) {
      tg.MainButton.setParams({ color: '#00f5a0', text_color: '#04130d', is_active: true, is_visible: false });
      tg.MainButton.onClick(() => {
        if (activeSignalId) acceptSignal();
        else if (activeTab === 'terminal') toggleScanner();
      });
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
      is_active: !scannerReqInFlight
    });
  } else {
    tg.MainButton.hide();
  }

  if (tg.BackButton) {
    if (openModalId || activeTab !== 'terminal') tg.BackButton.show();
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

// ===== Модальные окна =====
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

// ===== API =====
async function apiFetch(url, options = {}) {
  const headers = { 'Content-Type': 'application/json', ...(options.headers || {}) };
  if (token) headers.Authorization = 'Bearer ' + token;
  const method = (options.method || 'GET').toUpperCase();
  const isMutation = method !== 'GET';
  if (isMutation) {
    activeMutations++;
    markMutation();
  }
  try {
    let res = await fetch(url, { ...options, headers });
    if (res.status === 401 && token) {
      // Одиночный 401 в фоне может быть гонкой/сбоем прокси: одна повторная попытка с актуальным токеном, разлогин только если 401 повторился.
      await new Promise((r) => setTimeout(r, 600));
      if (!token) return res;
      const retryHeaders = { ...headers, Authorization: 'Bearer ' + token };
      res = await fetch(url, { ...options, headers: retryHeaders });
      if (res.status === 401 && token) logout();
    }
    return res;
  } finally {
    if (isMutation) {
      activeMutations = Math.max(0, activeMutations - 1);
      markMutation();
    }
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

// ===== Авторизация =====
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

// ===== Вкладки =====
function goTab(tab) {
  activeTab = tab;
  UI.switchTab(tab);
  if (tab === 'profile') { loadProfile(); loadPlans(); setTimeout(payMarkSeen, 3500); }
  if (tab === 'analytics' || tab === 'journal') {
    refreshTrades().then(() => {
      if (activeTab === 'analytics') renderAnalytics();
      if (activeTab === 'journal') renderJournal();
    });
  }
  if (tab === 'analytics') renderAnalytics();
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
    // Если пользователь нажал кнопку пока летел GET — отбрасываем устаревший ответ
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
      const badge = document.querySelector('.nav-btn[data-tab="journal"] .nav-badge');
      if (badge) {
        badge.textContent = list.length;
        badge.classList.toggle('hidden', !list.length);
      }
      renderTradesBody();
    }
  } catch {}
}
// ===== Рендер терминала =====
function updateScanBtn() {
  const b = el('scanBtn');
  if (!b) return;
  if (state.tier === 0) {
    b.disabled = true;
    b.textContent = '🔒 НУЖНА ПОДПИСКА';
    b.className = 'btn big';
    return;
  }
  b.disabled = scannerReqInFlight;
  b.textContent = state.isRunning ? '⏸ ОСТАНОВИТЬ СКАНЕР' : '▶ ЗАПУСТИТЬ СКАНЕР';
  b.className = 'btn big ' + (state.isRunning ? 'btn-danger' : 'btn-acc');
}

function setKpi(id, value, opts = {}) {
  const e = el(id);
  if (!e) return;
  const dec = opts.dec ?? 0;
  const pre = opts.prefix ?? '';
  const suf = opts.suffix ?? '';
  e.dataset.count = String(value);
  e.dataset.dec = String(dec);
  e.dataset.prefix = pre;
  e.dataset.suffix = suf;
  e.textContent = pre + Number(value).toFixed(dec) + suf;
}

function setBar(id, pct) {
  const e = el(id);
  if (!e) return;
  const p = Math.max(0, Math.min(100, Number(pct) || 0));
  e.dataset.w = String(Math.round(p));
  e.style.width = p + '%';
}

function renderState() {
  if (!el('pageTerminal')) return;
  const tMode = curMode();
  const online = !!state.wsConnected;

  // Топбар
  el('connPill').className = 'pill' + (online ? ' ok' : '');
  el('connText').textContent = online ? 'ONLINE' : 'ОФЛАЙН';
  el('modePill').textContent = tMode;
  el('modePill').className = 'pill' + (tMode === 'LIVE' ? ' ok' : tMode === 'PAPER' ? ' gold' : '');
  el('tfBadge').textContent = state.timeframePair;
  const autoPill = el('autoPill');
  autoPill.innerHTML = '<i class="dot"></i>' + (state.isAutoMode ? 'AUTO' : 'РУЧНОЙ');
  autoPill.style.color = state.isAutoMode ? 'var(--acc)' : 'var(--mut)';
  autoPill.style.borderColor = state.isAutoMode ? 'var(--acc-line)' : 'var(--line)';
  updateScanBtn();

  // Hero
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
    '<b class="mono" style="color:var(--text)">' + tt.length + '</b> сделок сегодня · винрейт ' +
    '<b class="mono" style="color:var(--text)">' + (tt.length ? dayWr + '%' : '—') + '</b> · ' +
    'позиций: <b class="mono" style="color:var(--text)">' + (state.positions || []).length + '</b>';
  el('heroChip').textContent = state.isRunning ? '◉ Z-радар · сканер активен' : '◉ Z-радар · сканер остановлен';

  // KPI терминала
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

  // Сигнал / радар / лог / позиции / сделки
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
      ? 'Сканер активен: отслеживаю спред ln(Alt/BTC), отклонение Z-Score и импульс BTC по 12 парам...'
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
  box.innerHTML = list.map((c) => {
    const hot = c.progressPct >= 80;
    const long = c.zScore < 0;
    let stCls = '', stTxt = '';
    if (blocked.includes(c.symbol)) { stCls = ' risk'; stTxt = 'импульс BTC'; }
    else if (hot) { stCls = ' ready'; stTxt = 'близко к порогу (' + fmt(c.absZ, 2) + ' из ' + fmt(Number((state.filters && state.filters.zEntry) || 2.5), 1) + ') · ждём разворот'; }
    else stTxt = 'далеко от порога';
    return '<div class="r-row">' +
      '<div class="r-sym"><b>' + esc(c.symbol) + '</b><span class="dir ' + (long ? 'long' : 'short') + '">' + (long ? 'LONG' : 'SHORT') + '</span></div>' +
      '<div class="r-z">Z ' + (c.zScore > 0 ? '+' : '') + fmt(c.zScore, 2) + '</div>' +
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
    t = 'Проверка ' + ago + ' мин назад · пар: ' + sc.symbols + (sc.bestSymbol ? ' · ближе всех к входу: ' + sc.bestSymbol + ' (|Z| ' + sc.bestAbsZ + ')' : '');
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
  if (!ps.length) {
    body.innerHTML = '<div class="empty-state" style="padding:16px">Открытых позиций нет</div>';
    return;
  }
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
  if (!recent.length) {
    body.innerHTML = '<div class="empty-state" style="padding:16px">Закрытых сделок пока нет</div>';
    return;
  }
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

// ===== Тиры доступа =====
function applyTierUi() {
  const tier = state.tier;
  if (tier === null || tier === undefined) return; // ещё не загрузились — ничего не прячем
  const noSub = tier === 0;
  document.querySelectorAll('.nav-btn').forEach((b) => {
    const t = b.dataset.tab;
    const allowed = !noSub || t === 'profile' || t === 'changelog' || t === 'help' || t === 'app';
    b.classList.toggle('hidden', !allowed);
  });
  if (noSub && activeTab !== 'profile' && activeTab !== 'changelog' && activeTab !== 'help' && activeTab !== 'app') goTab('profile');
  updateScanBtn();
  // Права тарифа (приходят с сервера; запасной расчёт — по номеру уровня)
  const c = state.caps || {
    live: tier >= 2, demo: tier >= 1, settings: tier >= 2, deep: tier >= 5, fullTheme: tier === 3 || tier >= 5,
    dailyLimit: tier >= 4, reversal: tier >= 4,
    presets: tier >= 3 ? ['core', 'core2', 'm15', 'm5', 'safe', 'bal', 'more'] : tier === 2 ? ['core', 'core2'] : tier === 1 ? ['core'] : []
  };
  const lockEl = (node, on, why) => { if (!node) return; node.classList.toggle('tier-locked', !!on); if (on) node.title = why; else node.removeAttribute('title'); };
  document.querySelectorAll('#segMode button').forEach((btn) => {
    const m = btn.dataset.mode;
    if (m === 'DEMO') lockEl(btn, !c.demo, 'Нужна подписка');
    if (m === 'LIVE') lockEl(btn, !c.live, 'Реальный счёт — с тарифа BEGINNER');
  });
  if (!c.live) show('modeLockPlate'); else hide('modeLockPlate');
  // Настройки: на START закрыто всё (кроме «Ядро 1h»); пресеты по тарифу
  ['rankChips', 'filterChips', 'segRisk'].forEach((id) => lockEl(el(id) && el(id).closest('.card'), !c.settings, 'Настройки — с тарифа BEGINNER'));
  document.querySelectorAll('[data-preset]').forEach((b) => lockEl(b, !(c.presets || []).includes(b.dataset.preset), 'Стратегия недоступна на вашем тарифе'));
  // Глубокие настройки (Z-параметры и частичный фикс) — EXPERT+, фильтры разворота и дневной лимит — STARTUP+
  ['zEntrySel', 'zMaxSel', 'zWindowSel'].forEach((id) => lockEl(el(id) && el(id).closest('label'), !c.deep, 'Глубокие настройки — с тарифа EXPERT'));
  ['btcMoveSel', 'regimeSel', 'btcTrendSel', 'betaSel'].forEach((id) => lockEl(el(id) && el(id).closest('label'), !c.reversal, 'Фильтры разворота — с тарифа STARTUP+'));
  lockEl(el('segDll') && el('segDll').closest('.card'), !c.dailyLimit, 'Защита от слива за день — с тарифа STARTUP+');
  lockEl(el('calcFrac') && el('calcFrac').closest('.card'), !c.deep, 'Калькулятор частичного фикса — с тарифа EXPERT');
  // Полная тема: STARTUP и EXPERT+; иначе принудительно упрощённая
  const fullBtn = document.querySelector('#perfSeg [data-perf="full"]');
  lockEl(fullBtn, !c.fullTheme, 'Полная тема — с тарифа STARTUP (кроме STARTUP+)');
  if (!c.fullTheme && !window.__lite) { const lb = document.querySelector('#perfSeg [data-perf="lite"]'); if (lb) lb.click(); }
}

// Переключение DEMO/LIVE с учётом тарифа: ниже PRO — плашка «Доступно с тарифа PRO» (сервер тоже вернёт 403).
function tryExchangeMode(mode) {
  const need = mode === 'LIVE' ? 2 : 1;
  if (state.tier !== null && state.tier !== undefined && state.tier < need) {
    renderState();
    show('modeLockPlate');
    toast(mode === 'LIVE' ? '🔒 Реальный счёт — с тарифа BEGINNER' : '🔒 Нужна подписка');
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
// ===== Аналитика =====
function renderAnalytics() {
  // Сделки, закрытые из-за перезапуска сервера, не являются торговым результатом — в статистику не входят.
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
  el('anTotalHint').textContent = n
    ? n + ' закрытых сделок' + (analyticsModeFilter === 'all' ? '' : ' · ' + analyticsModeFilter)
    : 'нет закрытых сделок';
  setKpi('anWr', wr, { dec: 0, suffix: '%' });
  setBar('anWrBar', wr);
  if (isFinite(pf)) {
    setKpi('anPf', pf, { dec: 2 });
  } else {
    el('anPf').dataset.count = '0';
    el('anPf').textContent = '∞';
  }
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
    o.n++;
    if (p > 0) o.w++;
    o.pnl += p;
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
  cv.width = w * dpr;
  cv.height = h * dpr;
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
  ctx.beginPath();
  ctx.moveTo(10, zeroY);
  ctx.lineTo(w - 10, zeroY);
  ctx.stroke();
  ctx.setLineDash([]);

  const last = curve[curve.length - 1];
  const acc = cssVar('--acc', '#00f5a0');
  const neg = cssVar('--neg', '#ff5d73');
  const color = last.v >= 0 ? acc : neg;

  ctx.beginPath();
  curve.forEach((p, i) => { const x = X(i), y = Y(p.v); i ? ctx.lineTo(x, y) : ctx.moveTo(x, y); });
  ctx.strokeStyle = color;
  ctx.lineWidth = 2;
  ctx.stroke();

  ctx.lineTo(X(curve.length - 1), zeroY);
  ctx.lineTo(X(0), zeroY);
  ctx.closePath();
  ctx.fillStyle = withAlpha(last.v >= 0 ? acc : neg, 0.12);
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
    ' · <b class="' + (p.pnl >= 0 ? 'pos' : 'negc') + '">' + signed(p.pnl) + '</b> · Σ ' + signed(p.v) + ' $';
  tip.style.left = Math.max(60, Math.min(r.width - 60, 10 + i / Math.max(1, eqCurve.length - 1) * (r.width - 20))) + 'px';
  tip.style.top = '12px';
  tip.style.opacity = 1;
}

// ===== Журнал =====
function filteredTrades() {
  let list = trades.slice();
  const q = journal.q.trim().toLowerCase();
  if (q) list = list.filter((t) => (t.symbol || '').toLowerCase().includes(q) || (t.reason || '').toLowerCase().includes(q));
  if (journal.side !== 'all') list = list.filter((t) => t.side === journal.side);
  if (journal.mode !== 'all') {
    list = list.filter((t) => (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase() === journal.mode.toUpperCase());
  }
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
    const k = tradeKey(t, i);
    const pnl = Number(t.pnl || 0);
    const sel = journal.selected.has(k);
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
  // Нативный prompt() заблокирован в Telegram WebView на iOS/Android — используем своё модальное окно.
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
  journal.filterPnl = v.filterPnl || 'all';
  el('jSearch').value = journal.q;
  el('jSide').value = journal.side;
  el('jMode').value = journal.mode;
  el('jSort').value = journal.sort;
  document.querySelectorAll('#jfChips .chip').forEach((c) => c.classList.toggle('active', c.dataset.jf === journal.filterPnl));
  renderJournal();
  toast('Вид применён: ' + v.name);
}

function exportCsv(rows, name) {
  const head = ['id', 'openedAt', 'closedAt', 'symbol', 'side', 'qty', 'entry', 'exit', 'pnl', 'reason', 'tradingMode'];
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

function openTradeModal(t) {
  const buy = t.side === 'Buy';
  const pnl = Number(t.pnl || 0);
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
    row('Количество', t.qty ?? '—') +
    row('Цена входа', t.entry) +
    row('Цена выхода', t.exit ?? '—') +
    row('Открыта', new Date(t.openedAt).toLocaleString('ru-RU')) +
    (t.closedAt ? row('Закрыта', new Date(t.closedAt).toLocaleString('ru-RU')) : '') +
    (t.reason ? '<div class="note" style="margin-top:10px">' + esc(t.reason) + '</div>' : '');
  openModal('tradeModal');
}

// ===== Бэктест =====
function openBt() {
  openModal('btModal');
}
function closeBt() {
  closeModal('btModal');
}

// Бэктест считается на сервере в фоне: выключили экран — результат всё равно придёт (опрос возобновляется при возврате).
let btPolling = false;
async function btFetchResult(startNew) {
  if (startNew) {
    const r = await apiJson('/api/backtest', {});
    if (!r.ok) return { ok: false, data: r.data };
    try { localStorage.setItem('apex-bt-run', String(Date.now())); } catch {}
  }
  for (let i = 0; i < 300; i++) {
    const r = await apiJson('/api/backtest/result');
    if (r.ok && r.data) {
      if (r.data.status === 'done') { try { localStorage.removeItem('apex-bt-run'); } catch {} return { ok: true, data: r.data.report }; }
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
async function runBt(resume) {
  resume = resume === true;
  if (btPolling) return;
  btPolling = true;
  const b = el('btRunBtn');
  b.disabled = true;
  b.textContent = 'Считаю на сервере (можно выключить экран)...';
  try {
    const { ok, data: d } = await btFetchResult(!resume);
    if (!ok) {
      toast(d.error || 'Ошибка бэктеста');
      haptic('error');
      return;
    }
    el('btTotalRr').textContent = signed(d.totalR, 1) + ' R';
    el('btWr').textContent = (d.winRate ?? 0) + '%';
    el('btAvgR').textContent = d.avgR != null ? signed(d.avgR, 2) + ' R' : '—';
    el('btDd').textContent = '−' + fmt(d.maxDrawdownR, 1) + ' R';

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
    if (d.baseline && d.baseline.trades > 0) {
      extra.push(['Случайные входы (без Z-выходов): WR / матожид.', d.baseline.winRate + '% · ' + signed(d.baseline.expectancyR, 3) + ' R']);
      extra.push(['Преимущество над случайным', signed(d.baseline.edgeR, 3) + ' R/сд']);
    }
    const st = d.stats;
    if (st) {
      extra.push(['WR / безубыточный WR', (d.winRate ?? 0) + '% / ' + st.breakevenWinRate + '% (ср. плюс ' + signed(st.avgWinR, 2) + ' R, ср. минус −' + fmt(st.avgLossR, 2) + ' R)']);
      extra.push(['Матожидание, 95% ДИ', '[' + signed(st.expectancyCiLow, 3) + '; ' + signed(st.expectancyCiHigh, 3) + '] R · t=' + st.tStat]);
      extra.push(['Просадка Monte-Carlo (P50 / P95)', '−' + fmt(st.mcDrawdownP50, 1) + ' / −' + fmt(st.mcDrawdownP95, 1) + ' R']);
      extra.push(['Прогонов в плюс (bootstrap)', st.probProfit + '%']);
    }
    const extraHtml = extra.map(([k, v]) => '<div class="l"><span class="mut">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>').join('');
    let warn = days && days < 60
      ? '<div class="note" style="color:var(--acc2)">Короткая выборка (' + days + ' дн.): выводы ненадёжны, это один рыночный режим.</div>'
      : '';
    if (st && st.expectancyCiLow <= 0 && st.expectancyCiHigh >= 0)
      warn += '<div class="note" style="color:var(--acc2)">Матожидание статистически не отличается от нуля (95% ДИ включает 0): плюс может быть случайностью.</div>';
    if ((d.totalTrades ?? 0) < 100)
      warn += '<div class="note" style="color:var(--acc2)">Мало сделок (' + (d.totalTrades ?? 0) + '): результат сильно зависит от случая, нужно хотя бы 100.</div>';

    const ranks = d.ranks || [];
    const ranksHtml = ranks.map((r) =>
      '<div class="lock-row"><div><span class="rank-badge">РАНГ ' + esc(r.rank) + '</span> <span class="note">' + esc(r.trades) + ' сд.</span></div>' +
      '<b class="mono">WR ' + esc(r.winRate) + '% · ' + signed(r.totalR, 1) + ' R</b></div>'
    ).join('') || '<div class="note" style="margin-top:8px">Сетапов на отрезке не найдено</div>';
    const ranksTitle = ranks.length ? '<div class="note" style="margin-top:10px">Качество рангов (все сетапы, без портфельных лимитов)</div>' : '';
    const bd = d.breakdown || {};
    const minN = bd.minReliableTrades || 20;
    const cell = (v, cls) => '<td style="padding:5px 6px;border-bottom:1px solid rgba(255,255,255,.05)" class="' + (cls || '') + '">' + v + '</td>';
    const tbl = (sec) => {
      const rows = sec.buckets.map((b) =>
        '<tr' + (b.trades < minN ? ' style="opacity:.5"' : '') + '>' +
        cell(esc(b.key)) + cell(esc(b.trades)) + cell(Math.round(b.winRate) + '%') +
        cell(signed(b.totalR, 2), b.totalR >= 0 ? 'pos' : 'negc') +
        cell(signed(b.avgR, 2), b.avgR >= 0 ? 'pos' : 'negc') + '</tr>').join('');
      return '<details style="margin-top:10px"><summary style="cursor:pointer;font-size:12.5px;font-weight:700">' + esc(sec.title) + '</summary>' +
        '<table style="width:100%;font-size:12px;border-collapse:collapse;margin-top:6px"><thead><tr>' +
        ['<th style="text-align:left;padding:4px 6px"></th>', '<th style="padding:4px 6px">Сд.</th>', '<th style="padding:4px 6px">WR</th>', '<th style="padding:4px 6px">Σ R</th>', '<th style="padding:4px 6px">ср. R</th>'].join('') +
        '</tr></thead><tbody>' + rows + '</tbody></table>' +
        (sec.hint ? '<div class="note" style="margin-top:4px">' + esc(sec.hint) + '</div>' : '') + '</details>';
    };
    const killers = bd.killers || [];
    const killHtml = (bd.sections || []).length
      ? '<div style="margin-top:14px"><b>Что убивает стратегию</b></div>' + (killers.length
        ? killers.map((k) =>
          '<div class="lock-row" style="margin-top:8px"><div><b>' + esc(k.bucket.key) + '</b><div class="note">' +
          esc(k.dimension) + ' · ' + esc(k.bucket.trades) + ' сд. · WR ' + esc(Math.round(k.bucket.winRate)) + '% · t ' + signed(k.bucket.tStat, 1) +
          '</div></div><div style="text-align:right"><b class="mono negc">' + signed(k.bucket.totalR, 1) + ' R</b>' +
          '<div class="note">без неё: ' + signed(k.totalWithout, 1) + ' R</div></div></div>').join('') +
          '<div class="note" style="color:var(--acc2)">Срезов много, часть «убийц» случайна. Отключай группу только если она в минусе и на Train, и на Test (кнопка выше). Приглушённые строки: меньше ' + minN + ' сделок.</div>'
        : '<div class="note">Групп с минусом (от 15 сделок) нет.</div>')
      : '';
    const bdHtml = killHtml + (bd.sections || []).map(tbl).join('');
    el('btRanks').innerHTML = extraHtml + warn + ranksTitle + ranksHtml + bdHtml;
    haptic('success');
  } finally {
    btPolling = false;
    b.textContent = 'Запустить на свечах Bybit';
    b.disabled = false;
  }
}

async function runBtSweep() {
  const sw = el('btSweepBtn');
  const box = el('btSweepOut');
  sw.disabled = true;
  let s = 0;
  const tm = setInterval(() => { s++; sw.textContent = `⏳ Считаю Train / Test... ${s}с`; }, 1000);
  try {
    const maker = state?.useMakerEntry ? 'true' : 'false';
    const { ok, data } = await apiJson('/api/backtest/sweep?maker=' + maker, {});
    if (ok && Array.isArray(data)) {
      box.innerHTML = data.map(r => `<div class="lock-row" style="margin-top:8px"><div><b>${esc(r.pair)} · Z-Score 1:${esc(r.rr)}</b><div class="note">Train: ${esc(r.trainTrades)} сд. (PF ${Number(r.trainProfitFactor).toFixed(2)}) · Test: ${esc(r.testTrades)} сд. (PF ${Number(r.testProfitFactor).toFixed(2)})</div></div><b class="mono ${r.testTotalR>=0?'pos':'negc'}">${r.testTotalR>=0?'+':''}${Number(r.testTotalR).toFixed(1)}R</b></div>`).join('');
    } else {
      toast(data.error || 'Ошибка перебора');
    }
  } finally {
    clearInterval(tm);
    sw.disabled = false;
    sw.textContent = '🧪 Проверка Train / Test (60д / 30д)';
  }
}
// ===== Сканер и исполнение =====
async function toggleScanner() {
  if (scannerReqInFlight) return;
  const target = !state.isRunning;
  const prev = state.isRunning;
  scannerReqInFlight = true;
  state.isRunning = target;
  markMutation();
  renderState();
  updateMainButton();
  haptic('light');

  try {
    const { ok, data } = await apiJson('/api/control', { isRunning: target });
    if (!ok) {
      state.isRunning = prev;
      toast(data.error || 'Не удалось переключить сканер');
      haptic('error');
    } else {
      state.isRunning = !!data.isRunning;
    }
  } finally {
    scannerReqInFlight = false;
    markMutation();
    renderState();
    updateMainButton();
  }
}

async function control(patch, undoPatch) {
  const prev = { ...state };
  state = { ...state, ...patch };
  if (patch.tradingMode) state.mode = patch.tradingMode;
  markMutation();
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
  if (data.tradingMode) {
    state.tradingMode = data.tradingMode;
    state.mode = data.tradingMode;
    state.liveMode = !!data.liveMode;
    renderState();
    updateMainButton();
  }
  if (undoPatch) toast('Готово', { label: 'Отменить', fn: () => control(undoPatch) });
}

function setSetting(patch, undoPatch, label) {
  const prev = { ...state, filters: { ...state.filters } };
  state = { ...state, ...patch };
  markMutation();
  renderState();
  haptic('light');

  pendingSettingsPatch = { ...pendingSettingsPatch, ...patch };
  clearTimeout(settingsDebounceTimer);
  settingsDebounceTimer = setTimeout(async () => {
    const toSend = { ...pendingSettingsPatch };
    pendingSettingsPatch = {};
    const { ok, data } = await apiJson('/api/settings', toSend);
    if (!ok) {
      state = prev;
      renderState();
      toast(data.error || 'Ошибка настройки');
      haptic('error');
      return;
    }
    if (undoPatch && label) toast(label, { label: 'Отменить', fn: () => setSetting(undoPatch, null, null) });
  }, 350);
}

// Фильтры подтверждения (Стакан заявок / RSI) — независимые переключатели.
function toggleFilter(key, on) {
  state.filters = { ...(state.filters || {}), [key]: on };
  setSetting({ [key]: on }, { [key]: !on }, null);
}

async function acceptSignal() {
  if (!activeSignalId) return;
  const id = activeSignalId;
  activeSignalId = null;
  state.pendingSignal = null;
  markMutation();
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
  markMutation();
  renderState();
  updateMainButton();
  await apiJson('/api/signals/' + encodeURIComponent(id) + '/skip', {});
  haptic('light');
}

// ===== Синхронизация контролов стратегии =====
function syncSegs(tMode) {
  const setIdx = (id, idx) => {
    const seg = el(id);
    if (!seg) return;
    seg.querySelectorAll('button').forEach((b, i) => b.classList.toggle('active', i === idx));
  };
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
  document.querySelectorAll('#rrChips .chip').forEach((x) => {
    x.classList.toggle('active', Math.abs(Number(x.dataset.rr) - rr) < 0.05);
  });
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

const Z_PARAM_MAP = { zEntrySel: 'zEntry', zMaxSel: 'zMax', zWindowSel: 'zWindow', btcMoveSel: 'btcMoveMax', regimeSel: 'regimeMaxPhi', btcTrendSel: 'btcTrendMax', betaSel: 'betaAdjust' };

function bindZParams() {
  Object.entries(Z_PARAM_MAP).forEach(([id, key]) => {
    const e = el(id);
    if (!e) return;
    e.onchange = () => setSetting({ [key]: key === 'betaAdjust' ? e.value === '1' : Number(e.value) }, null, 'Z-Score: ' + key + ' = ' + e.value);
  });
}

function syncZParams() {
  Object.entries(Z_PARAM_MAP).forEach(([id, key]) => {
    const e = el(id);
    let v = state[key];
    if (!e || v == null || document.activeElement === e) return;
    if (key === 'betaAdjust') v = v ? 1 : 0;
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
  const budget = Number(state.riskBudgetUsdt || 0);
  const R = budget * pct / 100;
  const ph = el('paceHint');
  if (ph) ph.textContent = auto
    ? 'Ставки по рангам: ZN ' + fmt(R * 1.75, 2) + '$ · SS ' + fmt(R * 1.5, 2) + '$ · S+ ' + fmt(R * 1.25, 2) + '$ · S ' + fmt(R, 2) + '$ · A ' + fmt(R * 0.75, 2) + '$. Стоп сканера при −' + fmt(budget, 2) + '$'
    : 'Авто-риск выключен: фиксированный риск на сделку в USDT.';
  const pnl = Number(state.budgetPnl || 0);
  const pb = el('paperBalance');
  const isPaper = (state.tradingMode || 'PAPER') === 'PAPER';
  if (pb) {
    pb.classList.toggle('hidden', !(auto && isPaper));
    if (auto && isPaper) pb.textContent = 'Виртуальный баланс: ' + fmt(budget + pnl, 2) + '$ (' + (budget > 0 ? (pnl / budget * 100 >= 0 ? '+' : '') + fmt(pnl / budget * 100, 1) : '0.0') + '% к бюджету)';
  }
  const ts = el('btnTestSignal');
  if (ts) ts.classList.toggle('hidden', !isPaper);
  const bi = auto ? 'Бюджет ' + fmt(budget, 2) + '$ · PnL с момента сброса ' + signed(pnl) + '$' : 'Авто-риск выключен (ручной режим).';
  const biEl = el('budgetInfo');
  if (biEl) biEl.textContent = bi;
  const pbn = el('profBudgetNote');
  if (pbn) pbn.textContent = bi;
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

// ===== Профиль =====
async function loadProfile() {
  const res = await apiFetch('/api/profile');
  if (!res.ok) return;
  const p = await res.json();
  curProfile = p;
  el('profName').textContent = p.username;
  el('profTier').textContent = p.plan;
  if (p.tier !== undefined && p.tier !== null) { state.tier = p.tier; if (p.caps) state.caps = p.caps; applyTierUi(); }
  el('profSub').textContent =
    p.tier >= 1 ? 'Тариф ' + (p.tierName || '') + (p.tier >= 6 ? ': всё без ограничений' : '') :
    'Требуется подписка — выберите тариф ниже';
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

// ===== Тарифы и оплата переводом =====
const pay = { plan: null, phone: '+7 *** *** ** **', isAdmin: false, pending: null };
const TIER_PERKS = {
  'START': 'PAPER и DEMO, только «Ядро 1h», настройки закрыты',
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
  if (d.isAdmin) { box.innerHTML = '<div class="plan-row active"><div><b>UNSTOPPABLE</b><div class="note">Безлимит выдан автоматически (админ)</div></div></div>'; hide('payBox'); loadPayAdmin(); return; }
  box.innerHTML = (d.plans || []).map((pl) =>
    '<div class="plan-row' + (curProfile && curProfile.plan && curProfile.plan.indexOf(pl.planName + ' ') === 0 ? ' active' : '') + '" data-plan="' + esc(pl.planName) + '" style="cursor:pointer">' +
      '<div><b>' + esc(pl.planName) + '</b><div class="note">' + esc(TIER_PERKS[pl.planName] || pl.description || '') + '</div></div>' +
      '<div style="text-align:right"><div class="plan-price">' + esc(pl.priceRUB) + ' ₽ / ' + esc(pl.durationDays) + ' дн.</div></div>' +
    '</div>').join('') || '<div class="empty-state">Тарифов пока нет</div>';
  box.querySelectorAll('[data-plan]').forEach((row) => { row.onclick = () => openPay(row.dataset.plan); });
  refreshPayStatus();
}
async function openPay(plan) {
  pay.plan = plan;
  el('payPlan').textContent = plan;
  el('payPromo').value = '';
  el('payPhone').textContent = pay.phone;
  show('payBox');
  await payQuote();
  el('payBox').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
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
  toast('Заявка отправлена: ждите проверки');
  hide('payBox'); refreshPayStatus();
}
async function refreshPayStatus() {
  const r = await apiJson('/api/billing/status');
  if (!r.ok || !r.data) return;
  pay.pending = r.data.pending;
  const unseen = r.data.unseen || [];
  const nb = el('payNotice');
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
setTimeout(() => { const pb = el('payConfirm'); if (pb) pb.onclick = payConfirm; const pp = el('payPromo'); if (pp) pp.addEventListener('change', payQuote); }, 0);
setTimeout(refreshPayStatus, 3000);
setInterval(() => { if (state.tier !== null && state.tier !== undefined) refreshPayStatus(); }, 60000);

// ===== Админка =====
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
  if (!r.ok || !Array.isArray(r.data)) { el('admUsers').innerHTML = '<div class="empty-state">Нет доступа</div>'; return; }
  if (!r.data.length) { el('admUsers').innerHTML = '<div class="empty-state">Никого не найдено</div>'; return; }
  el('admUsers').innerHTML = r.data.map((u) => {
    const until = u.plan === 'UNSTOPPABLE' ? 'бессрочно' : (u.planExpiresAt ? 'до ' + new Date(u.planExpiresAt).toLocaleDateString('ru-RU') : '—');
    const roleBadge = u.role === 'SuperAdmin' ? '<span class="rank-badge">SUPER</span> ' : (u.role === 'Admin' ? '<span class="rank-badge">ADMIN</span> ' : '');
    const canRole = admState.isSuper && u.role !== 'SuperAdmin';
    return '<div class="lock-row" data-uid="' + esc(u.id) + '" data-name="' + esc(u.username) + '" style="align-items:flex-start;flex-wrap:wrap">' +
      '<div style="min-width:0"><b>' + esc(u.username) + '</b> ' + roleBadge +
      '<span class="pill green" style="margin-left:4px">' + (u.active ? 'АКТИВЕН' : 'НЕТ ДОСТУПА') + '</span>' +
      '<div class="note">#' + esc(u.id) + (u.telegramUsername ? ' · @' + esc(u.telegramUsername) : '') + ' · ' + esc(u.plan) + ' · ' + esc(until) + '</div></div>' +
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
  const showMsg = (r) => {
    msg.style.color = r.ok ? 'var(--pos)' : 'var(--neg)';
    msg.textContent = r.data.message || r.data.error || (r.ok ? 'Готово' : 'Ошибка');
    haptic(r.ok ? 'success' : 'error');
    loadAdminUsers();
  };
  if (act === 'grant') {
    const plan = el('admPlan').value;
    confirmDialog('Выдать тариф?', plan + ' → ' + name, async () => {
      closeModal('confirmModal');
      showMsg(await apiJson('/api/admin/grant', { userId, planName: plan }));
    });
  } else if (act === 'revoke') {
    confirmDialog('Отозвать подписку?', name, async () => {
      closeModal('confirmModal');
      showMsg(await apiJson('/api/admin/revoke', { userId }));
    });
  } else if (act === 'role') {
    const role = btn.dataset.role;
    confirmDialog('Изменить роль?', name + ' → ' + role, async () => {
      closeModal('confirmModal');
      showMsg(await apiJson('/api/admin/role', { userId, role }));
    });
  }
}

async function loadAudit() {
  const r = await apiJson('/api/admin/audit?take=50');
  if (!r.ok || !Array.isArray(r.data)) { el('admAudit').innerHTML = '<div class="empty-state">Нет доступа</div>'; return; }
  el('admAudit').innerHTML = r.data.length ? r.data.map((a) =>
    '<div class="lock-row" style="align-items:flex-start"><div><b>' + esc(a.action) + '</b> <span class="note">#' + esc(a.actorUserId) + ' → ' + (a.targetUserId != null ? '#' + esc(a.targetUserId) : '—') + '</span>' +
    '<div class="note">' + esc(a.details || '') + '</div></div>' +
    '<span class="note mono">' + esc(new Date(a.createdAt + (String(a.createdAt).endsWith('Z') ? '' : 'Z')).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</span></div>'
  ).join('') : '<div class="empty-state">Записей нет</div>';
}

// ===== Ключи / reveal / Telegram-привязка =====
function openRevealModal() {
  el('revealErr').textContent = '';
  el('revealPassInput').value = '';
  openModal('revealModal');
}

async function doReveal() {
  const { ok, data } = await apiJson('/api/profile/reveal', { password: el('revealPassInput').value });
  if (!ok) { el('revealErr').textContent = data.error || 'Неверный пароль'; haptic('error'); return; }
  el('valApiKey').textContent = data.bybitApiKey;
  el('valTgChat').textContent = data.telegramChat;
  closeModal('revealModal');
  setTimeout(loadProfile, 8000);
}

async function saveKeys() {
  const btn = el('btnDoSaveKeys');
  btn.disabled = true;
  el('keysMsg').style.color = '';
  el('keysMsg').textContent = 'Сохраняю и проверяю на бирже...';
  try {
    const { ok, data } = await apiJson('/api/profile/keys', {
      bybitApiKey: el('inApiKey').value,
      bybitApiSecret: el('inApiSecret').value,
      kind: el('inKeyKind').value
    });
    if (!ok) { el('keysMsg').style.color = 'var(--neg)'; el('keysMsg').textContent = data.error || 'Ошибка'; haptic('error'); return; }
    el('inApiKey').value = '';
    el('inApiSecret').value = '';
    closeModal('keysModal');
    toast(data.verified ? '✅ ' + data.message : '⚠️ ' + data.message + (data.warning ? ': ' + data.warning : ''));
    haptic('success');
    loadProfile();
    refreshState();
  } finally {
    btn.disabled = false;
  }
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
// ===== Инициализация =====
(function initMobileNav() {
  const handle = document.querySelector('.nav-handle');
  const scrim = document.querySelector('.nav-scrim');
  const sidebar = document.querySelector('.sidebar');
  if (!handle) return;

  const setOpen = (open) => document.body.classList.toggle('nav-open', open);

  // Открытие/закрытие по тапу на ручку
  handle.addEventListener('click', (e) => {
    e.stopPropagation();
    setOpen(!document.body.classList.contains('nav-open'));
  });

  // Закрытие по клику на затемнение или выбор вкладки
  if (scrim) scrim.addEventListener('click', () => setOpen(false));
  document.querySelectorAll('.nav-btn').forEach((btn) => {
    btn.addEventListener('click', () => setOpen(false));
  });

  // Закрытие по Esc и свайпу вниз/вверх по ручке
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') setOpen(false);
  });

  let startY = 0;
  handle.addEventListener('touchstart', (e) => {
    startY = e.touches[0].clientY;
  }, { passive: true });

  handle.addEventListener('touchend', (e) => {
    const dy = e.changedTouches[0].clientY - startY;
    if (dy < -20) setOpen(true);   // свайп вверх — открыть
    else if (dy > 20) setOpen(false); // свайп вниз — закрыть
  }, { passive: true });
})();

document.addEventListener('DOMContentLoaded', async () => {
  initTelegram();
  renderSound();

  // --- Авторизация ---
  el('authTabLogin').onclick = () => setAuthMode('login');
  el('authTabReg').onclick = () => setAuthMode('register');
  el('authSubmit').onclick = submitAuth;
  el('btnForgot').onclick = () => {
    const box = el('authRecWrap');
    const on = box.classList.toggle('hidden') === false;
    el('authPass').placeholder = on ? 'Новый пароль (от 8 символов)' : 'Пароль (от 8 символов)';
    el('authSubmit').textContent = on ? 'Восстановить доступ' : (authMode === 'login' ? 'Войти в терминал' : 'Создать аккаунт');
    el('authMsg').textContent = on ? 'Укажите логин, ключ восстановления и новый пароль' : '';
  };
  el('btnRecoveryAck').onclick = () => { awaitingRecoveryAck = false; hide('recoveryBox'); showTerminal(); };
  el('authPass').addEventListener('keydown', (e) => { if (e.key === 'Enter') submitAuth(); });
  el('authUser').addEventListener('keydown', (e) => { if (e.key === 'Enter') el('authPass').focus(); });

  // --- Навигация (ядло уже переключает страницы; здесь — слой данных) ---
  document.querySelectorAll('.nav-btn').forEach((b) => {
    b.addEventListener('click', () => goTab(b.dataset.tab));
  });

  // --- Топбар ---
  el('scanBtn').onclick = toggleScanner;
  el('soundBtn').onclick = () => {
    soundOn = !soundOn;
    localStorage.setItem('apex_sound', soundOn ? '1' : '0');
    renderSound();
    if (soundOn) beep('open');
    toast(soundOn ? 'Звук включён' : 'Звук выключен');
  };
  el('panicBtn').onclick = () => confirmDialog('PANIC', 'Остановить сканер и закрыть все открытые позиции по рынку?', async () => {
    closeModal('confirmModal');
    const symbols = (state.positions || []).map((p) => p.symbol);
    await control({ isRunning: false });
    for (const s of symbols) await apiJson('/api/positions/' + encodeURIComponent(s) + '/close', {});
    toast('🛑 Сканер остановлен, закрыто: ' + symbols.length);
    haptic('warning');
    refreshAll();
  });

  // --- Пульт исполнения (визуал сегментов уже wired ядром; здесь — API) ---
  UI.wireSeg('segAuto', (btn) => {
    const auto = btn.textContent.indexOf('АВТО') >= 0;
    control({ isAutoMode: auto }, { isAutoMode: !auto });
  });
  UI.wireSeg('segMode', (btn) => {
    const m = btn.dataset.mode;
    if (m === 'PAPER') control({ tradingMode: 'PAPER', liveMode: false });
    else tryExchangeMode(m);
  });
  UI.wireSeg('segMaker', (btn) => {
    const maker = btn.textContent.indexOf('MAKER') >= 0;
    setSetting({ useMakerEntry: maker }, { useMakerEntry: !maker }, maker ? 'Maker-вход включён' : 'Market-вход включён');
  });

  // --- Стратегия: риск / лимиты ---
  UI.wireSeg('segRisk', (btn) => {
    const auto = btn.textContent.indexOf('Авто') >= 0;
    setSetting({ autoRiskMode: auto }, { autoRiskMode: !auto }, null);
  });
  UI.wireSeg('segDll', (btn) => {
    const on = btn.textContent.trim() === 'ВКЛ';
    setSetting({ dailyLossLimitOn: on }, { dailyLossLimitOn: !on }, null);
  });
  UI.wireSeg('segBe', (btn) => {
    const on = btn.textContent.trim() === 'ВКЛ';
    setSetting({ moveStopToBeAfterPartial: on }, { moveStopToBeAfterPartial: !on }, null);
  });
  el('riskBudgetSave').onclick = saveBudget;
  el('riskBudgetInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveBudget(); });
  el('riskUsdtSave').onclick = saveRisk;
  el('riskUsdtInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveRisk(); });
  el('modeLockGo').onclick = () => { hide('modeLockPlate'); goTab('profile'); };

  // --- Чипы стратегии ---
  document.querySelectorAll('#tfChips .chip').forEach((c) => c.onclick = () => setSetting({ timeframePair: c.dataset.tf }, { timeframePair: state.timeframePair }, 'ТФ: ' + c.dataset.tf));
  document.querySelectorAll('#rankChips .chip').forEach((c) => c.onclick = () => setSetting({ minRank: c.dataset.r }, { minRank: state.minRank }, 'Ранг: ' + c.dataset.r));
  document.querySelectorAll('#paceChips .chip').forEach((c) => c.onclick = () => setSetting({ baseRiskPct: Number(c.dataset.pct) }, null, null));
  el('rrChips').onclick = (e) => {
    const bt = e.target.closest('[data-rr]');
    if (bt) setSetting({ mode: 'ZScore', targetRr: Number(bt.dataset.rr) }, null, 'Целевой R:R 1:' + bt.dataset.rr);
  };
  // Фильтры — независимые тумблеры: ловим на capture-фазе до «радийного» обработчика ядра.
  el('filterChips').addEventListener('click', (e) => {
    const c = e.target.closest('.chip');
    if (!c) return;
    e.stopPropagation();
    const on = !c.classList.contains('active');
    c.classList.toggle('active', on);
    toggleFilter(c.dataset.f, on);
  }, true);

  // --- Калькулятор: ядро следит за input, здесь — сохранение в настройки ---
  el('calcFrac').addEventListener('change', () => setSetting({ partialCloseFraction: Number(el('calcFrac').value) / 100 }, null, null));
  el('calcPr').addEventListener('change', () => setSetting({ partialTakeProfitR: Number(el('calcPr').value) }, null, null));

  // --- Бюджет / тестовый сигнал ---
  el('btnResetBudget').onclick = async () => {
    const { ok, data } = await apiJson('/api/budget/reset', {});
    if (!ok) { toast((data && data.error) || 'Не удалось сбросить'); return; }
    state = { ...state, budgetPnl: 0 };
    renderAutoRisk();
    toast('Виртуальный баланс сброшен');
  };
  el('btnTestSignal').onclick = async () => {
    const { ok, data } = await apiJson('/api/paper/test-signal', {});
    if (!ok) { toast((data && data.error) || 'Не удалось отправить тестовый сигнал'); haptic('error'); return; }
    toast('Тестовый сигнал отправлен в бота');
    refreshState();
  };

  // --- Сигнал: принять / пропустить ---
  el('sigBody').addEventListener('click', (e) => {
    const b = e.target.closest('[data-act]');
    if (!b) return;
    if (b.dataset.act === 'accept') acceptSignal();
    else skipSignal();
  });

  // --- Позиции: закрытие ---
  el('posBody').addEventListener('click', (e) => {
    const close = e.target.closest('[data-close]');
    if (!close) return;
    const sym = close.dataset.close;
    confirmDialog('Закрыть ' + sym + '?', 'Позиция будет закрыта по рынку.', async () => {
      closeModal('confirmModal');
      await apiJson('/api/positions/' + encodeURIComponent(sym) + '/close', {});
      refreshAll();
    });
  });

  // --- Последние сделки: карточка сделки ---
  el('tradesBody').addEventListener('click', (e) => {
    const row = e.target.closest('[data-trade]');
    if (!row) return;
    const t = trades.find((x) => String(x.id) === row.dataset.trade);
    if (t) openTradeModal(t);
  });

  // --- Аналитика: фильтр режимов ---
  document.querySelectorAll('#anModeChips .chip').forEach((c) => c.onclick = () => {
    analyticsModeFilter = c.dataset.m;
    renderAnalytics();
  });

  // --- Журнал ---
  el('jSearch').oninput = (e) => { journal.q = e.target.value; renderJournal(); };
  el('jSide').onchange = (e) => { journal.side = e.target.value; renderJournal(); };
  el('jMode').onchange = (e) => { journal.mode = e.target.value; renderJournal(); };
  el('jSort').onchange = (e) => { journal.sort = e.target.value; renderJournal(); };
  el('jViews').onchange = (e) => { if (e.target.value !== '') applyView(Number(e.target.value)); };
  el('jSaveView').onclick = saveView;
  el('jExport').onclick = () => exportCsv(filteredTrades(), 'apex-journal.csv');
  document.querySelectorAll('#jfChips .chip').forEach((c) => c.onclick = () => {
    journal.filterPnl = c.dataset.jf;
    renderJournal();
  });
  el('jExportSel').onclick = () => {
    const sel = filteredTrades().filter((t, i) => journal.selected.has(tradeKey(t, i)));
    if (!sel.length) { toast('Сначала выберите сделки'); return; }
    exportCsv(sel, 'apex-selected.csv');
  };
  el('journalBody').addEventListener('click', (e) => {
    const chk = e.target.closest('.jchk');
    if (chk) {
      e.stopPropagation();
      const k = chk.dataset.sel;
      journal.selected.has(k) ? journal.selected.delete(k) : journal.selected.add(k);
      renderJournal();
      return;
    }
    const tr = e.target.closest('tr[data-i]');
    if (!tr) return;
    const t = filteredTrades()[Number(tr.dataset.i)];
    if (t) openTradeModal(t);
  });
  el('viewNameOk').onclick = commitView;
  el('viewNameCancel').onclick = () => closeModal('viewNameModal');
  el('viewNameInput').addEventListener('keydown', (e) => { if (e.key === 'Enter') commitView(); });

  // --- Бэктест ---
  el('openBt').onclick = openBt;
  el('btnCloseBt').onclick = closeBt;
  el('btRunBtn').onclick = () => runBt(false);
  el('btSweepBtn').onclick = runBtSweep;

  // --- Кривая доходности ---
  el('eqCanvas').addEventListener('mousemove', eqHover);
  el('eqCanvas').addEventListener('touchmove', eqHover, { passive: true });
  el('eqCanvas').addEventListener('mouseleave', () => { el('eqTip').style.opacity = 0; });
  window.addEventListener('resize', () => { if (activeTab === 'analytics') drawEquity(eqCurve); });

  // --- Админка ---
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
    el('admMsg').style.color = ok ? 'var(--pos)' : 'var(--neg)';
    el('admMsg').textContent = data.message || data.error || (ok ? 'Готово' : 'Ошибка');
    haptic(ok ? 'success' : 'error');
  };

  // --- Профиль: ключи / reveal / Telegram ---
  el('btnReveal').onclick = openRevealModal;
  el('btnCancelReveal').onclick = () => closeModal('revealModal');
  el('btnDoReveal').onclick = doReveal;
  el('btnEditKeys').onclick = () => { el('keysMsg').textContent = ''; el('keysMsg').style.color = ''; openModal('keysModal'); };
  el('btnCancelKeys').onclick = () => closeModal('keysModal');
  el('btnDoSaveKeys').onclick = saveKeys;
  el('btnClearKeys').onclick = () => confirmDialog('Удалить ключи Bybit?', 'Ключи будут удалены с сервера. LIVE-торговля станет недоступна.', async () => {
    closeModal('confirmModal');
    const { data } = await apiJson('/api/profile/keys/clear', {});
    toast(data.message || 'Готово');
    loadProfile();
    refreshState();
  });
  el('btnClearDemoKeys').onclick = () => confirmDialog('Удалить demo-ключи?', 'Ключи демо-счёта будут удалены с сервера.', async () => {
    closeModal('confirmModal');
    const { data } = await apiJson('/api/profile/keys/clear', { kind: 'demo' });
    toast(data.message || 'Готово');
    loadProfile();
    refreshState();
  });
  el('btnLinkTg').onclick = linkTelegram;
  el('copyTgCode').onclick = async () => {
    try { await navigator.clipboard.writeText(el('tgLinkCode').textContent); toast('Скопировано'); }
    catch { toast(el('tgLinkCode').textContent); }
  };
  el('btnLogout').onclick = logout;

  // --- Подтверждение ---
  el('confirmOk').onclick = () => {
    const cb = confirmCb;
    confirmCb = null;
    closeAllModals();
    if (cb) cb();
    else if (token) renderState();
    updateMainButton();
  };
  el('confirmCancel').onclick = afterConfirmClose;

  // --- Закрытие модалок ---
  el('modalScrim').addEventListener('click', afterConfirmClose);
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && openModalId) afterConfirmClose();
  });
  document.addEventListener('pointerdown', () => { if (soundOn && audioCtx && audioCtx.state === 'suspended') audioCtx.resume(); }, { once: true });

  // --- Z-параметры ---
  bindZParams();

  renderViewsSelect();
  if (token) showTerminal();
  else await tryTelegramAuth();
});

const PRESETS = {
  core2: { tf: '1h + 15m', zEntry: 3.5, zMax: 5.5, zWindow: 36, btcMoveMax: 0.015, regimeMaxPhi: 0.70, btcTrendMax: 0.04, minRank: 'S+', orderBook: true, rsi: true, note: 'Ядро+ (как бэктест №3): |Z| 3.0–4.0, S+. Больше сделок (≈46 за 94 дня), t=1.48: плюс есть, значимость ниже. Проверяйте в PAPER.' },
  m15: { tf: '15m + 5m', zEntry: 3.25, zMax: 4.5, zWindow: 48, btcMoveMax: 0.01, regimeMaxPhi: 0.82, btcTrendMax: 0.03, minRank: 'S+', orderBook: true, rsi: true, note: 'ЭКСПЕРИМЕНТ 15m+5m: порог выше и фильтры строже, чтобы комиссии не съедали ход. Не проверено бэктестом: прогоните «Бэктест» и только в PAPER.' },
  m5: { tf: '5m + 1m', zEntry: 3.75, zMax: 5.0, zWindow: 60, btcMoveMax: 0.008, regimeMaxPhi: 0.80, btcTrendMax: 0.03, minRank: 'SS', orderBook: true, rsi: true, note: 'ЭКСПЕРИМЕНТ 5m+1m: только очень сильные перекосы (ранг SS). Сигналов будет мало; не проверено бэктестом, только PAPER.' },
  core: { tf: '1h + 15m', zEntry: 3.5, zMax: 4.5, zWindow: 36, btcMoveMax: 0.015, regimeMaxPhi: 0.70, btcTrendMax: 0.04, minRank: 'S+', orderBook: true, rsi: true, note: 'Ядро (как бэктест №4): |Z| 3.5–4.5 (по новой формуле Z; соответствует старым 3.0–3.5), ранг S+, жёсткий phi, стакан и RSI. Сделок мало (≈0.4 в день), но единственная конфигурация со значимым плюсом (t=2.2). Проверьте 2 недели в PAPER.' },
  safe: { tf: '1h + 15m', zEntry: 3.25, zMax: 5.0, zWindow: 48, btcMoveMax: 0.01, regimeMaxPhi: 0.9, btcTrendMax: 0.03, minRank: 'S+', orderBook: true, rsi: true, note: 'Осторожно: сигналов мало, но они сильнее; BTC-фильтры строже. Ранг S+.' },
  bal: { tf: '1h + 15m', zEntry: 3.0, zMax: 5.0, zWindow: 48, btcMoveMax: 0.012, regimeMaxPhi: 0.95, btcTrendMax: 0.04, minRank: 'S', orderBook: true, rsi: true, note: 'Баланс: порог чуть ниже «Ядра», ранг S. Ниже |Z| 3.0 по бэктестам сделки убыточны.' },
  more: { tf: '1h + 15m', zEntry: 2.75, zMax: 5.5, zWindow: 36, btcMoveMax: 0.015, regimeMaxPhi: 0.95, btcTrendMax: 0.04, minRank: 'S', orderBook: true, rsi: true, note: 'Больше сигналов: порог ниже, фильтры мягче, качество сделок ниже. Только PAPER, пока не проверено бэктестом.' }
};
function applyPreset(key) {
  const p = PRESETS[key]; if (!p) return;
  state.filters = { ...(state.filters || {}), zEntry: p.zEntry, zMax: p.zMax, zWindow: p.zWindow, btcMoveMax: p.btcMoveMax, regimeMaxPhi: p.regimeMaxPhi, btcTrendMax: p.btcTrendMax, ...(p.minRank ? { orderBook: p.orderBook, rsi: p.rsi } : {}) };
  setSetting({ ...(p.tf ? { timeframePair: p.tf } : {}), zEntry: p.zEntry, zMax: p.zMax, zWindow: p.zWindow, btcMoveMax: p.btcMoveMax, regimeMaxPhi: p.regimeMaxPhi, btcTrendMax: p.btcTrendMax, ...(p.minRank ? { minRank: p.minRank, orderBook: p.orderBook, rsi: p.rsi } : {}) }, null, 'Стратегия применена. Бэктест запустите заново: старый отчёт на экране от прошлых настроек');
  const n = el('presetNote'); if (n) n.textContent = p.note;
}
document.querySelectorAll('[data-preset]').forEach((b) => { b.onclick = () => applyPreset(b.dataset.preset); });

/* ===== Промокоды ===== */
let promoAdminLoaded = false;
function promoCalc() {
  const sel = el('promoPlan'); const pl = (admState.plans || []).find((p) => p.planName === (sel && sel.value));
  const pct = Math.min(100, Math.max(0, Number(el('promoPct').value) || 0));
  const box = el('promoCalc'); if (!box) return;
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
  const r = await apiJson('/api/admin/promos');
  const box = el('promoRows'); if (!box) return;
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
    if (r.ok) { el('promoCodeInp').value = ''; try { refreshState && refreshState(); } catch (e) { } }
  };
  el('promoPlan').onchange = promoCalc; el('promoPct').oninput = promoCalc;
  document.querySelectorAll('#promoPctChips .chip').forEach((c) => { c.onclick = () => { el('promoPct').value = c.dataset.p; promoCalc(); }; });
  el('btnPromoCreate').onclick = async () => {
    const body = { planName: el('promoPlan').value, discountPercent: Number(el('promoPct').value), maxUses: Number(el('promoUses').value) || 1, validDays: Number(el('promoDays').value) || 30 };
    const r = await apiJson('/api/admin/promos', body);
    if (!r.ok) { toast((r.data && r.data.error) || 'Ошибка'); return; }
    el('promoNew').textContent = r.data.code;
    try { navigator.clipboard.writeText(r.data.code); toast('Код создан и скопирован'); } catch (e) { toast('Код создан'); }
    loadPromos();
  };
  el('promoRows').addEventListener('click', async (e) => {
    const b = e.target.closest('[data-pc]'); if (!b) return;
    if (b.dataset.pc === 'copy') { try { navigator.clipboard.writeText(b.dataset.c); toast('Скопировано'); } catch (x) { } }
    else if (b.dataset.pc === 'del') { const r = await apiJson('/api/admin/promos/' + b.dataset.id, undefined, 'DELETE'); if (r.ok) loadPromos(); }
  });
}
bindPromo();
