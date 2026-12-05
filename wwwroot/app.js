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
let editingKeyType = 'Live';

// Защита от гонки запросов (Optimistic UI + Debounce + Lock)
let lastMutationAt = 0;
let activeMutations = 0;
let scannerReqInFlight = false;
let settingsDebounceTimer = null;
let pendingSettingsPatch = {};

let state = {
  isRunning: false, isAutoMode: true, liveMode: false, tradingMode: 'PAPER', useMakerEntry: false,
  timeframePair: '15m + 5m', minRank: 'B', targetRr: 2.0,
  wsConnected: false, lastTickSec: -1, mode: 'PAPER', hasKeys: false, hasLiveKeys: false, hasDemoKeys: false,
  tier: null, // 0 = нет подписки, 1 = START, 2 = PRO и выше (приходит из /api/state и /api/profile)
  filters: { orderBook: true, sweep: true, rsi: true, macd: true },
  positions: [], pendingSignal: null
};
let trades = [];
let analyticsModeFilter = 'all';
// Сделки, закрытые из-за перезапуска сервера, — не торговый результат, в статистику не входят.
const isAborted = (t) => String(t.reason || '').includes('прервана перезапуском');
let journal = { q: '', side: 'all', mode: 'all', sort: 'date_desc', selected: new Set() };
let savedViews = [];
try { savedViews = JSON.parse(localStorage.getItem('apex_views') || '[]'); } catch { savedViews = []; }

const MAKER_FEE = 0.0002, TAKER_FEE = 0.00055, SLIP = 0.0001;

function markMutation() {
  lastMutationAt = Date.now();
}

function isUiFrozen() {
  return activeMutations > 0 || (Date.now() - lastMutationAt) < 2200;
}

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
  show('authScreen');
  setAuthMode('login');
  closeDrawer();
  closeBt();
  updateMainButton();
}

function switchTab(tab) {
  activeTab = tab;
  ['terminal', 'analytics', 'journal', 'logs', 'settings', 'style', 'changelog', 'profile'].forEach((t) => {
    const p = el('page' + t.charAt(0).toUpperCase() + t.slice(1));
    if (p) p.classList.toggle('on', t === tab);
  });
  document.querySelectorAll('#bottomDock button').forEach((b) => {
    const isAct = b.dataset.tab === tab;
    b.classList.toggle('active', isAct);
    if (isAct && el('mobCurTab')) {
      el('mobCurTab').textContent = b.textContent.replace(/\d+$/, '').trim();
    }
  });
  if (tab === 'profile') { loadProfile(); loadPlans(); }
  if (tab === 'logs') { renderLogs(); startLogsAuto(); }
  else stopLogsAuto();
  if (tab === 'analytics' || tab === 'journal') {
    refreshTrades().then(() => {
      if (activeTab === 'analytics') renderAnalytics();
      if (activeTab === 'journal') renderJournal();
    });
  }
  if (tab === 'analytics') renderAnalytics();
  if (tab === 'journal') renderJournal();
  if (tab === 'settings') syncRrControls(state.targetRr);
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
      el('tradesCountBadge').textContent = list.length;
      const dc = el('dockJournalCnt');
      dc.textContent = list.length;
      dc.classList.toggle('hidden', !list.length);
      renderTradesPreview();
    }
  } catch {}
}

function rankClass(r) { return 'rank-badge rank-' + String(r || 'C').replace('+', 'plus'); }

// ===== Логи сканера (страница «Логи сканера») =====
const logsState = {
  cat: 'ALL',
  symbol: '',
  auto: localStorage.getItem('apex_logs_auto') === '1',
  timer: null,
  lastIds: new Set()
};

function renderLogsAutoBtn() {
  const b = el('logsAuto');
  if (!b) return;
  b.textContent = logsState.auto ? '⟳ Авто: 3с' : '⟳ Авто: выкл';
  b.classList.toggle('on', logsState.auto);
}

async function renderLogs() {
  const box = el('logsList');
  if (!box) return;
  try {
    const qs = '?category=' + encodeURIComponent(logsState.cat)
      + '&limit=30'
      + (logsState.symbol ? '&symbol=' + encodeURIComponent(logsState.symbol) : '');
    const res = await apiFetch('/api/logs' + qs);
    if (!res.ok) { box.innerHTML = '<div class="empty">Журнал недоступен</div>'; return; }
    const data = await res.json();
    const entries = (data && data.entries) || [];
    el('logsSub').textContent = '· всего в буфере: ' + ((data && data.total) || 0);
    if (!entries.length) {
      box.innerHTML = '<div class="empty">Записей нет — запустите сканер или снимите фильтры</div>';
      return;
    }
    const cls = (c) => c === 'ERROR' ? 'err' : c === 'ACTION' ? 'act' : 'scan';
    box.innerHTML = entries.map((e) => {
      const time = new Date(e.timestamp + (String(e.timestamp).endsWith('Z') ? '' : 'Z'))
        .toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });
      return '<div class="log-row ' + cls(e.category) + '">'
        + '<span class="lt">' + esc(time) + '</span>'
        + (e.symbol ? '<span class="lsym">' + esc(e.symbol) + '</span>' : '')
        + '<span class="lmsg">' + esc(e.message) + '</span></div>';
    }).join('');
  } catch {
    box.innerHTML = '<div class="empty">Ошибка загрузки журнала</div>';
  }
}

function startLogsAuto() {
  renderLogsAutoBtn();
  if (logsState.timer) return;
  if (!logsState.auto) return;
  logsState.timer = setInterval(() => { if (activeTab === 'logs' && !document.hidden) renderLogs(); }, 3000);
}
function stopLogsAuto() {
  if (logsState.timer) { clearInterval(logsState.timer); logsState.timer = null; }
}

// ===== Тиры доступа и оформление =====
function applyTierUi() {
  const tier = state.tier;
  if (tier === null || tier === undefined) return; // ещё не загрузились — ничего не прячем
  const noSub = tier === 0;
  document.querySelectorAll('#bottomDock button').forEach((b) => {
    const t = b.dataset.tab;
    const allowed = !noSub || t === 'profile' || t === 'changelog';
    b.classList.toggle('hidden', !allowed);
  });
  if (noSub && activeTab !== 'profile' && activeTab !== 'changelog') switchTab('profile');
  // Кнопка запуска сканера: без подписки — заблокирована.
  const b = el('startStopBtn');
  if (noSub) {
    b.disabled = true;
    b.textContent = '🔒 НУЖНА ПОДПИСКА';
    b.className = 'btn big';
  }
  // DEMO/LIVE: замок для тарифов ниже PRO.
  const locked = tier < 2;
  el('modeDemoBtn').classList.toggle('tier-locked', locked);
  el('modeLiveBtn').classList.toggle('tier-locked', locked);
  el('modeDemoBtn').title = locked ? 'Доступно с тарифа PRO' : '';
  el('modeLiveBtn').title = locked ? 'Доступно с тарифа PRO' : '';
  if (locked) show('modeLockPlate'); else hide('modeLockPlate');
}

function applyUiMode(mode) {
  const v2 = mode === 'v2';
  document.body.dataset.ui = v2 ? 'v2' : 'classic';
  try { localStorage.setItem('apex_ui', v2 ? 'v2' : 'classic'); } catch { /* приватный режим */ }
  const cb = el('uiClassicBtn'), vb = el('uiV2Btn');
  if (cb) cb.className = v2 ? '' : 'active green';
  if (vb) vb.className = v2 ? 'active green' : '';
  if (window.ApexV2) {
    if (v2) {
      let saved = 'cyan';
      try { saved = localStorage.getItem('apex_ui_accent') || 'cyan'; } catch { /* приватный режим */ }
      window.ApexV2.applyAccent(saved);
      window.ApexV2.setActive(true);
    } else {
      window.ApexV2.clearAccent();
      window.ApexV2.setActive(false);
    }
  }
  document.querySelectorAll('#uiAccentChips .chip').forEach((c) => {
    let saved = 'cyan';
    try { saved = localStorage.getItem('apex_ui_accent') || 'cyan'; } catch { /* приватный режим */ }
    c.classList.toggle('on', v2 && c.dataset.acc === saved);
  });
}

// Переключение DEMO/LIVE с учётом тарифа: ниже PRO — плашка «Доступно с тарифа PRO» (сервер тоже вернёт 403).
function tryExchangeMode(mode) {
  if (state.tier !== null && state.tier !== undefined && state.tier < 2) {
    show('modeLockPlate');
    toast('🔒 Доступно с тарифа PRO');
    haptic('error');
    return;
  }
  if (mode === 'LIVE') {
    confirmDialog('Включить LIVE?', 'Ордера будут выставляться на реальный счёт https://bybit.com.', () => {
      hide('confirmModal');
      control({ tradingMode: 'LIVE', liveMode: true }, { tradingMode: 'PAPER', liveMode: false });
    });
  } else {
    control({ tradingMode: 'DEMO', liveMode: true });
  }
}

function kpi(lbl, val, cls, sub) {
  return '<div class="kpi ' + (cls || '') + '">' +
    '<div class="k-lbl">' + esc(lbl) + '</div>' +
    '<div class="k-val">' + esc(val) + '</div>' +
    (sub ? '<div class="muted" style="font-size:11px">' + esc(sub) + '</div>' : '') +
    '</div>';
}

function syncRrControls(rrVal) {
  const rr = Number(rrVal || state.targetRr || 2.0);
  if (el('rrBadge')) el('rrBadge').textContent = '1:' + fmt(rr, 1);
  if (el('calcRr')) el('calcRr').value = rr;
  document.querySelectorAll('#rrPresetChips .chip').forEach((x) => {
    x.classList.toggle('on', Math.abs(Number(x.dataset.rr) - rr) < 0.05);
  });
  renderCalculator();
}

function renderState() {
  const online = !!state.wsConnected;
  el('wsPill').className = 'pill ' + (online ? 'green' : 'red');
  el('wsPill').querySelector('.dot').classList.toggle('pulse', online);
  el('wsStatusText').textContent = online ? 'ОНЛАЙН' : 'ОФЛАЙН';

  const tMode = (state.tradingMode || state.mode || (state.liveMode ? 'LIVE' : 'PAPER')).toUpperCase();
  el('modePill').textContent = tMode;
  el('modePill').className = 'pill ' + (tMode === 'LIVE' ? 'red' : tMode === 'DEMO' ? 'cyan' : 'gold');
  el('activeTfBadge').textContent = state.timeframePair;
  el('wsMeta').textContent = 'Bybit V5 · ' + (online ? (state.lastTickSec >= 0 ? 'тик ' + state.lastTickSec + 'с' : 'ожидание') : 'нет связи');
  syncRrControls(state.targetRr);

  const b = el('startStopBtn');
  b.disabled = scannerReqInFlight;
  b.textContent = state.isRunning ? '⏸ ОСТАНОВИТЬ СКАНЕР' : '▶ ЗАПУСТИТЬ СКАНЕР';
  b.className = 'btn big ' + (state.isRunning ? 'btn-danger' : 'btn-primary');

  setSeg('modeAutoBtn', 'modeSemiBtn', state.isAutoMode, 'green');
  el('modeHint').textContent = state.isAutoMode ? 'Автоматическое выставление ордеров.' : 'Ручное подтверждение сетапов.';

  el('modePaperBtn').className = tMode === 'PAPER' ? 'active gold' : '';
  el('modeDemoBtn').className = tMode === 'DEMO' ? 'active cyan' : '';
  el('modeLiveBtn').className = tMode === 'LIVE' ? 'active red' : '';
  el('liveHint').textContent =
    tMode === 'LIVE' ? 'LIVE: реальные ордера на боевой счёт https://bybit.com.' :
    tMode === 'DEMO' ? 'DEMO: реальные ордера на демо-счёт https://bybit.com.' :
    'PAPER: виртуальная симуляция без отправки на биржу.';

  const maker = !!state.useMakerEntry;
  setSeg('makerOnBtn', 'makerOffBtn', maker, 'green');
  el('makerHint').textContent = maker ? 'Maker: post-only лимитка, меньше комиссия.' : 'Market: вход по рынку сразу.';

  document.querySelectorAll('#tfChips .chip').forEach((c) => c.classList.toggle('on', c.dataset.tf === state.timeframePair));
  document.querySelectorAll('#rankChips .chip').forEach((c) => c.classList.toggle('on', c.dataset.r === state.minRank));
  syncZParams();
  syncRiskControls();
  renderScanDiag();
  renderScanLog();
  applyTierUi();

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
  setSeg('dllOnBtn', 'dllOffBtn', state.dailyLossLimitOn !== false, 'green');
  const auto = state.autoRiskMode !== false;
  setSeg('autoRiskOnBtn', 'autoRiskOffBtn', auto, 'green');
  el('autoRiskBox').classList.toggle('hidden', !auto);
  el('manualRiskBox').classList.toggle('hidden', auto);
  const bud = el('riskBudgetInp');
  if (bud && state.riskBudgetUsdt != null && document.activeElement !== bud) bud.value = Number(state.riskBudgetUsdt);
  const pct = Number(state.baseRiskPct || 5);
  document.querySelectorAll('#paceChips .chip').forEach((c) => c.classList.toggle('active', Number(c.dataset.pct) === pct));
  const budget = Number(state.riskBudgetUsdt || 0);
  const R = budget * pct / 100;
  el('rankStakes').textContent = 'Ставка по рангам: B = ' + fmt(R * 0.5, 2) + '$ · A = ' + fmt(R, 2) + '$ · S+ = ' + fmt(R * 1.25, 2) + '$ · SS = ' + fmt(R * 1.5, 2) + '$. Стоп сканера при -' + fmt(budget, 2) + '$';
  const pnl = Number(state.budgetPnl || 0);
  const pb = el('paperBalance');
  const isPaper = (state.tradingMode || 'PAPER') === 'PAPER';
  if (pb) {
    pb.classList.toggle('hidden', !(auto && isPaper));
    if (auto && isPaper) pb.textContent = 'Виртуальный баланс: ' + fmt(budget + pnl, 2) + '$ (' + (budget > 0 ? (pnl / budget * 100 >= 0 ? '+' : '') + fmt(pnl / budget * 100, 1) : '0.0') + '% к бюджету)';
  }
  const ts = el('btnTestSignal');
  if (ts) ts.classList.toggle('hidden', !isPaper);
  const bi = el('budgetInfo');
  if (bi) bi.textContent = auto ? 'Бюджет ' + fmt(budget, 2) + '$ · PnL с момента сброса ' + fmt(pnl, 2) + '$' : 'Авто-риск выключен (ручной режим).';
}

function syncRiskControls() {
  renderAutoRisk();
  const risk = el('riskUsdtInp');
  if (risk && state.riskUsdt != null && document.activeElement !== risk) risk.value = Number(state.riskUsdt);
  if (state.moveStopToBeAfterPartial != null) setSeg('beOnBtn', 'beOffBtn', !!state.moveStopToBeAfterPartial, 'green');
  const frac = el('calcFrac'), pr = el('calcPr');
  let touched = false;
  if (frac && state.partialCloseFraction != null && document.activeElement !== frac) { frac.value = Math.round(Number(state.partialCloseFraction) * 100); touched = true; }
  if (pr && state.partialTakeProfitR != null && document.activeElement !== pr) { pr.value = Number(state.partialTakeProfitR); touched = true; }
  if (touched) renderCalculator();
}

function renderRadar() {
  const box = el('radarList');
  if (!box) return;
  const list = (state.scan && state.scan.topCandidates) || [];
  if (!state.isRunning || !list.length) { box.innerHTML = ''; return; }
  box.innerHTML = list.map((c) => {
    const hot = c.progressPct >= 80;
    const dir = c.zScore < 0 ? 'LONG' : 'SHORT';
    const col = hot ? (c.zScore < 0 ? 'var(--green,#00f5a0)' : 'var(--orange,#ffb020)') : 'var(--mut,#8a93a6)';
    return '<div style="margin-bottom:8px' + (hot ? ';border-left:3px solid ' + col + ';padding-left:8px' : '') + '">' +
      '<div class="row" style="font-size:13px"><b>' + esc(c.symbol) + ' <span style="color:' + col + '">' + dir + '</span></b>' +
      '<span class="mono">Z = ' + (c.zScore > 0 ? '+' : '') + fmt(c.zScore, 2) + ' · ' + Math.round(c.progressPct) + '%</span></div>' +
      '<div style="height:5px;border-radius:3px;background:rgba(255,255,255,.08);margin-top:4px"><div style="height:5px;border-radius:3px;width:' + Math.min(100, c.progressPct) + '%;background:' + col + '"></div></div></div>';
  }).join('');
}

function renderScanDiag() {
  renderRadar();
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
  const box = el('scanLogList');
  if (!box) return;
  const items = Array.isArray(state.scanLog) ? state.scanLog.slice().reverse() : [];
  if (!items.length) { box.textContent = state.isRunning ? 'Ждём первой проверки…' : 'Сканер выключен'; return; }
  box.innerHTML = items.map((x) => {
    const iso = String(x.t); const dt = new Date(iso.endsWith('Z') ? iso : iso + 'Z');
    const tm = isNaN(dt) ? '' : dt.toLocaleTimeString('ru-RU', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    return '<div><span class="mono" style="opacity:.6">' + esc(tm) + '</span> ' + esc(x.text) + '</div>';
  }).join('');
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

function setSeg(onId, offId, on, color) {
  el(onId).classList.toggle('active', on);
  el(offId).classList.toggle('active', !on);
  el(onId).classList.toggle(color || 'green', on);
  el(offId).classList.toggle(color || 'green', !on);
}

function posCard(p) {
  const buy = p.side === 'Buy';
  const entry = Number(p.entryPrice), sl = Number(p.stopLoss), tp = Number(p.takeProfit);
  const cur = Number(p.currentPrice || p.lastPrice || 0);
  const lo = Math.min(sl, tp), hi = Math.max(sl, tp);
  const span = hi - lo || 1;
  const entryPos = Math.max(0, Math.min(100, (entry - lo) / span * 100)).toFixed(1);

  let barFillHtml = '';
  let priceRowHtml = '';

  if (cur > 0) {
    const pct = Math.max(0, Math.min(100, (cur - lo) / span * 100));
    const pnl = p.unrealizedPnl != null
      ? Number(p.unrealizedPnl)
      : (buy ? (cur - entry) * Number(p.quantity || 0) : (entry - cur) * Number(p.quantity || 0));
    const pnlR = p.unrealizedPnlR != null ? ' (' + signed(p.unrealizedPnlR, 2) + 'R)' : '';

    barFillHtml = '<b style="left:0;width:' + pct.toFixed(1) + '%"></b>';
    priceRowHtml =
      '<div class="row" style="margin-top:8px;gap:8px;flex-wrap:wrap">' +
        '<span class="muted">Цена <b class="mono" style="color:#eef2f8">' + fmt(cur, 4) + '</b></span>' +
        '<span class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '" style="font-weight:800">' + signed(pnl) + ' $' + pnlR + '</span>' +
      '</div>';
  }

  const be = p.partialTaken || Math.abs(sl - entry) < 1e-9;
  const pMode = (p.tradingMode || (p.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
  const modeCls = pMode === 'LIVE' ? 'red' : pMode === 'DEMO' ? 'cyan' : 'gold';

  return '<div class="pos-card" data-pos="' + esc(p.symbol) + '">' +
    '<div class="row" style="align-items:flex-start;gap:8px">' +
      '<div style="display:flex;flex-wrap:wrap;align-items:center;gap:4px;min-width:0">' +
        '<span class="' + (buy ? 'side-long' : 'side-short') + '">' + (buy ? 'LONG' : 'SHORT') + ' ' + esc(p.symbol) + '</span>' +
        '<span class="' + rankClass(p.rank) + '">' + esc(p.rank) + '</span>' +
        (p.partialTaken ? '<span class="rank-badge rank-B">PARTIAL</span>' : '') +
        (be ? '<span class="rank-badge rank-Splus">BE</span>' : '') +
        '<span class="pill ' + modeCls + '" style="padding:1px 7px;font-size:10px">' + esc(pMode) + '</span>' +
      '</div>' +
      '<button class="chip" style="flex-shrink:0" data-close="' + esc(p.symbol) + '" type="button">Закрыть</button>' +
    '</div>' +
    '<div class="geo"><i style="left:' + entryPos + '%"></i>' + barFillHtml + '</div>' +
    priceRowHtml +
    '<div class="muted mono" style="margin-top:6px;font-size:12px;line-height:1.45;word-break:break-word">' +
      'Вход ' + esc(p.entryPrice) + ' · SL ' + esc(p.stopLoss) + ' · TP ' + esc(p.takeProfit) +
    '</div>' +
    (p.reason ? '<div class="note" style="margin-top:8px">' + esc(p.reason) + '</div>' : '') +
  '</div>';
}

function renderTermKpis() {
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  const tt = trades.filter((t) => new Date(t.closedAt || t.openedAt) >= today && t.closedAt && !isAborted(t));
  const pnl = tt.reduce((s, t) => s + Number(t.pnl || 0), 0);
  const wins = tt.filter((t) => Number(t.pnl) > 0).length;
  const wr = tt.length ? Math.round(wins / tt.length * 100) : 0;

  const closedAll = trades.filter((t) => t.closedAt && !isAborted(t));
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
        const tm = (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
        return '<div class="lock-row" data-trade="' + esc(t.id) + '" style="cursor:pointer">' +
          '<div style="min-width:0"><span class="' + (t.side === 'Buy' ? 'side-long' : 'side-short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</span> <b>' + esc(t.symbol) + '</b> <span class="muted" style="font-size:11px">[' + esc(tm) + ']</span>' +
          '<div class="muted" style="font-size:12px">' + esc(t.reason || '—') + '</div></div>' +
          '<b class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '" style="flex-shrink:0">' + signed(pnl) + ' $</b></div>';
      }).join('')
    : '<div class="empty">Закрытых сделок пока нет</div>';
}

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

  el('anKpis').innerHTML =
    kpi('Сделок', String(n), '', analyticsModeFilter === 'all' ? 'все режимы' : analyticsModeFilter) +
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
    '<div class="lock-row"><div><b>' + esc(k) + '</b><div class="muted">' + esc(o.n) + ' сд. · WR ' + Math.round(o.w / o.n * 100) + '%</div></div>' +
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
  if (journal.mode !== 'all') {
    list = list.filter((t) => (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase() === journal.mode.toUpperCase());
  }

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
    const tm = (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
    const cls = tm === 'LIVE' ? 'err' : tm === 'DEMO' ? 'cyn' : 'warn';
    return '<tr class="' + (sel ? 'sel' : '') + '" data-k="' + esc(k) + '" data-i="' + i + '">' +
      '<td><span class="cbx ' + (sel ? 'on' : '') + '" data-sel="' + esc(k) + '">' + (sel ? '✓' : '') + '</span></td>' +
      '<td class="mono muted">' + esc(new Date(t.closedAt || t.openedAt).toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })) + '</td>' +
      '<td><b>' + esc(t.symbol) + '</b></td>' +
      '<td class="' + (t.side === 'Buy' ? 'side-long' : 'side-short') + '">' + (t.side === 'Buy' ? 'LONG' : 'SHORT') + '</td>' +
      '<td class="mono ' + (pnl >= 0 ? 'ok' : 'err') + '">' + (t.closedAt ? signed(pnl) + ' $' : 'OPEN') + '</td>' +
      '<td class="mono muted">' + esc(t.entry) + ' → ' + esc(t.exit ?? '—') + '</td>' +
      '<td class="mono ' + cls + '">' + esc(tm) + '</td></tr>';
  }).join('');
}

function renderViewsSelect() {
  el('jViews').innerHTML = '<option value="">Сохранённые виды...</option>' +
    savedViews.map((v, i) => '<option value="' + i + '">' + esc(v.name) + '</option>').join('');
}

function saveView() {
  // Нативный prompt() заблокирован в Telegram WebView на iOS/Android — используем своё модальное окно.
  el('viewNameInput').value = '';
  show('viewNameModal');
  updateMainButton();
  setTimeout(() => el('viewNameInput').focus(), 50);
}

function commitView() {
  const name = el('viewNameInput').value.trim();
  if (!name) { el('viewNameInput').focus(); return; }
  hide('viewNameModal');
  savedViews.push({ name: name.slice(0, 40), q: journal.q, side: journal.side, mode: journal.mode, sort: journal.sort });
  localStorage.setItem('apex_views', JSON.stringify(savedViews));
  renderViewsSelect();
  updateMainButton();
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
  const tm = (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase();
  const row = (k, v) => '<div class="lock-row"><span class="muted">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>';
  openDrawer('Сделка · ' + t.symbol,
    '<div class="grid g2" style="margin-bottom:10px">' +
      kpi('Сторона', buy ? 'LONG' : 'SHORT', buy ? 'green' : 'red') +
      kpi('PnL', t.closedAt ? signed(pnl) + ' $' : 'ОТКРЫТА', pnl >= 0 ? 'green' : 'red') +
    '</div>' +
    row('Режим', tm) +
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
    if (d.baseline && d.baseline.trades > 0) {
      extra.push(['Случайные входы (без Z-выходов): WR / матожид.', d.baseline.winRate + '% · ' + signed(d.baseline.expectancyR, 3) + ' R']);
      extra.push(['Преимущество над случайным', signed(d.baseline.edgeR, 3) + ' R/сд']);
    }
    const st = d.stats;
    if (st) {
      extra.push(['WR / безубыточный WR', (d.winRate ?? 0) + '% / ' + st.breakevenWinRate + '% (ср. плюс ' + signed(st.avgWinR, 2) + ' R, ср. минус -' + fmt(st.avgLossR, 2) + ' R)']);
      extra.push(['Матожидание, 95% ДИ', '[' + signed(st.expectancyCiLow, 3) + '; ' + signed(st.expectancyCiHigh, 3) + '] R · t=' + st.tStat]);
      extra.push(['Просадка Monte-Carlo (P50 / P95)', '-' + fmt(st.mcDrawdownP50, 1) + ' / -' + fmt(st.mcDrawdownP95, 1) + ' R']);
      extra.push(['Прогонов в плюс (bootstrap)', st.probProfit + '%']);
    }
    const extraHtml = extra.map(([k, v]) => '<div class="l"><span class="muted">' + esc(k) + '</span><b class="mono">' + esc(v) + '</b></div>').join('');
    let warn = days && days < 60
      ? '<div class="note warn">Короткая выборка (' + days + ' дн.): выводы ненадёжны, это один рыночный режим.</div>'
      : '';
    if (st && st.expectancyCiLow <= 0 && st.expectancyCiHigh >= 0)
      warn += '<div class="note warn">Матожидание статистически не отличается от нуля (95% ДИ включает 0): плюс может быть случайностью.</div>';
    if ((d.totalTrades ?? 0) < 100)
      warn += '<div class="note warn">Мало сделок (' + (d.totalTrades ?? 0) + '): результат сильно зависит от случая, нужно хотя бы 100.</div>';

    const ranks = d.ranks || [];
    const ranksHtml = ranks.map((r) =>
      '<div class="lock-row"><div><span class="' + rankClass(r.rank) + '">РАНГ ' + esc(r.rank) + '</span> <span class="muted">' + esc(r.trades) + ' сд.</span></div>' +
      '<b class="mono">WR ' + esc(r.winRate) + '% · ' + signed(r.totalR, 1) + ' R</b></div>'
    ).join('') || '<div class="empty">Сетапов на отрезке не найдено</div>';
    const ranksTitle = ranks.length ? '<div class="muted" style="margin-top:8px">Качество рангов (все сетапы, без портфельных лимитов)</div>' : '';
    const bd = d.breakdown || {};
    const minN = bd.minReliableTrades || 20;
    const tbl = (sec) => {
      const rows = sec.buckets.map((b) =>
        '<tr class="' + (b.trades < minN ? 'dim' : '') + '"><td>' + esc(b.key) + '</td><td>' + esc(b.trades) + '</td><td>' +
        esc(Math.round(b.winRate)) + '%</td><td class="' + (b.totalR >= 0 ? 'ok' : 'err') + '">' + signed(b.totalR, 2) +
        '</td><td class="' + (b.avgR >= 0 ? 'ok' : 'err') + '">' + signed(b.avgR, 2) + '</td></tr>').join('');
      return '<details class="bt-det"><summary>' + esc(sec.title) + '</summary>' +
        '<table class="bt-t"><thead><tr><th></th><th>Сд.</th><th>WR</th><th>Σ R</th><th>ср. R</th></tr></thead><tbody>' + rows + '</tbody></table>' +
        (sec.hint ? '<div class="muted" style="font-size:11px;margin-top:4px">' + esc(sec.hint) + '</div>' : '') + '</details>';
    };
    const killers = bd.killers || [];
    const killHtml = (bd.sections || []).length
      ? '<div style="margin-top:14px"><b>Что убивает стратегию</b></div>' + (killers.length
        ? killers.map((k) =>
          '<div class="lock-row" style="margin-top:8px"><div><b>' + esc(k.bucket.key) + '</b><div class="muted" style="font-size:12px">' +
          esc(k.dimension) + ' · ' + esc(k.bucket.trades) + ' сд. · WR ' + esc(Math.round(k.bucket.winRate)) + '% · t ' + signed(k.bucket.tStat, 1) +
          '</div></div><div style="text-align:right"><b class="mono err">' + signed(k.bucket.totalR, 1) + ' R</b>' +
          '<div class="muted" style="font-size:11px">без неё: ' + signed(k.totalWithout, 1) + ' R</div></div></div>').join('') +
          '<div class="note warn">Срезов много, часть «убийц» случайна. Отключай группу только если она в минусе и на Train, и на Test (кнопка ниже). Приглушённые строки: меньше ' + minN + ' сделок.</div>'
        : '<div class="note ok">Групп с минусом (от 15 сделок) нет.</div>')
      : '';
    const bdHtml = killHtml + (bd.sections || []).map(tbl).join('');
    el('btRanks').innerHTML = extraHtml + warn + ranksTitle + ranksHtml + bdHtml;
    haptic('success');
  } finally {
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
      box.innerHTML = data.map(r => `<div class="lock-row" style="margin-top:8px"><div><b>${esc(r.pair)} · Z-Score 1:${esc(r.rr)}</b><div class="muted" style="font-size:12px">Train: ${esc(r.trainTrades)} сд. (PF ${Number(r.trainProfitFactor).toFixed(2)}) · Test: ${esc(r.testTrades)} сд. (PF ${Number(r.testProfitFactor).toFixed(2)})</div></div><b class="mono ${r.testTotalR>=0?'ok':'err'}">${r.testTotalR>=0?'+':''}${Number(r.testTotalR).toFixed(1)}R</b></div>`).join('');
    } else {
      toast(data.error || 'Ошибка перебора');
    }
  } finally {
    clearInterval(tm);
    sw.disabled = false;
    sw.textContent = '🧪 Проверка Train / Test (60д / 30д)';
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
  const prMax = Math.max(0.5, Math.min(3, rr - 0.1));
  el('calcPr').max = String(prMax);
  if (Number(el('calcPr').value) > prMax) el('calcPr').value = String(prMax);
  const pr = Number(el('calcPr').value);
  el('calcRrV').textContent = fmt(rr, 1);
  el('calcStopV').textContent = fmt(stopPct, 2) + '%';
  el('calcFracV').textContent = Math.round(frac * 100) + '%';
  el('calcPrV').textContent = fmt(pr, 2) + 'R';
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
  if (p.tier !== undefined && p.tier !== null) { state.tier = p.tier; applyTierUi(); }
  el('profSubStatus').textContent =
    p.tier >= 2 ? 'Полный доступ: DEMO и LIVE, все функции' :
    p.tier === 1 ? 'Тариф START: сканер, paper-симуляция и бэктест' :
    'Требуется подписка — выберите тариф ниже';
  el('profWr').textContent = p.winRate + '%';
  el('profTrades').textContent = p.tradesCount;
  el('profRr').textContent = (p.netRr >= 0 ? '+' : '') + p.netRr + ' R';
  el('valApiKey').textContent = p.hasApiKey ? '•••••••••••• (сохранён)' : 'Не задан';
  el('valDemoApiKey').textContent = p.hasDemoApiKey ? '•••••••••••• (сохранён)' : 'Не задан';
  el('valTgChat').textContent = p.hasTgChat ? 'Привязан' : 'Не привязан';
  el('btnClearKeys').classList.toggle('hidden', !p.hasApiKey);
  el('btnClearDemoKeys').classList.toggle('hidden', !p.hasDemoApiKey);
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
    return '<div class="lock-row" data-uid="' + esc(u.id) + '" data-name="' + esc(u.username) + '" style="align-items:flex-start;flex-wrap:wrap">' +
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
  const showMsg = (r) => {
    msg.className = 'note ' + (r.ok ? 'ok' : 'err');
    msg.textContent = r.data.message || r.data.error || (r.ok ? 'Готово' : 'Ошибка');
    haptic(r.ok ? 'success' : 'error');
    loadAdminUsers();
  };
  if (act === 'grant') {
    const plan = el('admPlan').value;
    confirmDialog('Выдать тариф?', plan + ' → ' + name, async () => {
      hide('confirmModal');
      showMsg(await apiJson('/api/admin/grant', { userId, planName: plan }));
    });
  } else if (act === 'revoke') {
    confirmDialog('Отозвать подписку?', name, async () => {
      hide('confirmModal');
      showMsg(await apiJson('/api/admin/revoke', { userId }));
    });
  } else if (act === 'role') {
    const role = btn.dataset.role;
    confirmDialog('Изменить роль?', name + ' → ' + role, async () => {
      hide('confirmModal');
      showMsg(await apiJson('/api/admin/role', { userId, role }));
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

function initMobileMenu() {
  const sidebar = document.querySelector('.sidebar');
  const navList = document.querySelector('.nav-list');
  const topLeft = document.querySelector('.topbar-left') || document.querySelector('.topbar');
  const topRight = document.querySelector('.topbar-right');
  const actions = el('dockActions');
  if (!sidebar || !navList || !topLeft) return;

  const sw = document.createElement('div');
  sw.className = 'view-sw';
  sw.innerHTML = '<button type="button" data-vm="pc">💻 ПК</button><button type="button" data-vm="mob">📱 Моб</button>';
  topLeft.appendChild(sw);

  function setMode(mode) {
    const isMob = mode === 'mob';
    document.body.classList.toggle('mob-mode', isMob);
    // В мобильном режиме PANIC и звук живут в шапке рядом с запуском, а не в нижней панели вкладок.
    if (actions && topRight) (isMob ? topRight : sidebar).appendChild(actions);
    sw.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.vm === mode));
    try { localStorage.setItem('apex_view_mode', mode); } catch { /* приватный режим */ }
  }

  let saved = null;
  try { saved = localStorage.getItem('apex_view_mode'); } catch { /* приватный режим */ }
  setMode(saved || (window.innerWidth <= 900 ? 'mob' : 'pc'));

  sw.addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-vm]');
    if (btn) setMode(btn.dataset.vm);
  });

  // При смене вкладки возвращаемся наверх страницы.
  navList.addEventListener('click', (e) => {
    if (e.target.closest('button')) window.scrollTo({ top: 0 });
  });

  // Пока открыта клавиатура, нижняя панель скрывается (иначе она перекрывает поле ввода).
  const isField = (t) => t && t.matches && t.matches('input:not([type=checkbox]):not([type=radio]):not([type=range]),textarea,select');
  document.addEventListener('focusin', (e) => { if (isField(e.target)) document.body.classList.add('kb'); });
  document.addEventListener('focusout', () => document.body.classList.remove('kb'));
}

document.addEventListener('DOMContentLoaded', async () => {
  initTelegram();
  initMobileMenu();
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

  document.querySelectorAll('#bottomDock button').forEach((b) => {
    b.onclick = () => switchTab(b.dataset.tab);
  });

  el('soundBtn').onclick = () => {
    soundOn = !soundOn;
    localStorage.setItem('apex_sound', soundOn ? '1' : '0');
    renderSound();
    if (soundOn) beep('open');
    toast(soundOn ? 'Звук включён' : 'Звук выключен');
  };

  // Страница «Логи сканера»: фильтры, поиск, очистка, автообновление.
  let logsSearchTimer = null;
  document.querySelectorAll('#logsCats .chip').forEach((c) => c.onclick = () => {
    logsState.cat = c.dataset.cat;
    document.querySelectorAll('#logsCats .chip').forEach((x) => x.classList.toggle('on', x === c));
    renderLogs();
  });
  el('logsSearch').oninput = (e) => {
    clearTimeout(logsSearchTimer);
    logsSearchTimer = setTimeout(() => { logsState.symbol = e.target.value.trim(); renderLogs(); }, 350);
  };
  el('logsRefresh').onclick = () => renderLogs();
  el('logsAuto').onclick = () => {
    logsState.auto = !logsState.auto;
    try { localStorage.setItem('apex_logs_auto', logsState.auto ? '1' : '0'); } catch { /* приватный режим */ }
    renderLogsAutoBtn();
    if (logsState.auto && activeTab === 'logs') { renderLogs(); startLogsAuto(); }
    else stopLogsAuto();
  };
  el('logsClear').onclick = () => confirmDialog('Очистить журнал?', 'Все записи журнала сканера будут удалены.', async () => {
    hide('confirmModal');
    await apiJson('/api/logs/clear', {});
    toast('Журнал очищен');
    renderLogs();
  });

  // Оформление: Классический UI / Новый UI (Beta) + акценты.
  el('uiClassicBtn').onclick = () => { applyUiMode('classic'); toast('Классический UI'); };
  el('uiV2Btn').onclick = () => { applyUiMode('v2'); toast('✨ Новый UI (Beta)'); };
  el('uiModeBtn').onclick = () => {
    const next = document.body.dataset.ui === 'v2' ? 'classic' : 'v2';
    applyUiMode(next);
    toast(next === 'v2' ? '✨ Новый UI (Beta)' : 'Классический UI');
  };
  document.querySelectorAll('#uiAccentChips .chip').forEach((c) => c.onclick = () => {
    if (window.ApexV2) window.ApexV2.applyAccent(c.dataset.acc);
    try { localStorage.setItem('apex_ui_accent', c.dataset.acc); } catch { /* приватный режим */ }
    document.querySelectorAll('#uiAccentChips .chip').forEach((x) => x.classList.toggle('on', x === c));
    if (document.body.dataset.ui !== 'v2') toast('Акцент применится в новом UI');
  });
  applyUiMode(localStorage.getItem('apex_ui') === 'v2' ? 'v2' : 'classic');

  el('killBtn').onclick = () => confirmDialog('PANIC', 'Остановить сканер и закрыть все открытые позиции по рынку?', async () => {
    hide('confirmModal');
    const symbols = (state.positions || []).map((p) => p.symbol);
    await control({ isRunning: false });
    for (const s of symbols) await apiJson('/api/positions/' + encodeURIComponent(s) + '/close', {});
    toast('🛑 Сканер остановлен, закрыто: ' + symbols.length);
    haptic('warning');
    refreshAll();
  });

  el('startStopBtn').onclick = toggleScanner;
  el('modeAutoBtn').onclick = () => control({ isAutoMode: true }, { isAutoMode: false });
  el('modeSemiBtn').onclick = () => control({ isAutoMode: false }, { isAutoMode: true });

  el('modePaperBtn').onclick = () => control({ tradingMode: 'PAPER', liveMode: false });
  el('modeDemoBtn').onclick = () => tryExchangeMode('DEMO');
  el('modeLiveBtn').onclick = () => tryExchangeMode('LIVE');
  el('modeLockGo').onclick = () => { hide('modeLockPlate'); switchTab('profile'); };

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
  el('calcFrac').addEventListener('change', () => setSetting({ partialCloseFraction: Number(el('calcFrac').value) / 100 }, null, null));
  el('calcPr').addEventListener('change', () => setSetting({ partialTakeProfitR: Number(el('calcPr').value) }, null, null));
  el('riskUsdtSave').onclick = saveRisk;
  el('autoRiskOnBtn').onclick = () => setSetting({ autoRiskMode: true }, { autoRiskMode: false }, null);
  el('autoRiskOffBtn').onclick = () => setSetting({ autoRiskMode: false }, { autoRiskMode: true }, null);
  el('dllOnBtn').onclick = () => setSetting({ dailyLossLimitOn: true }, { dailyLossLimitOn: false }, null);
  el('dllOffBtn').onclick = () => setSetting({ dailyLossLimitOn: false }, { dailyLossLimitOn: true }, null);
  el('riskBudgetSave').onclick = saveBudget;
  el('riskBudgetInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveBudget(); });
  document.querySelectorAll('#paceChips .chip').forEach((c) => { c.onclick = () => setSetting({ baseRiskPct: Number(c.dataset.pct) }, null, null); });
  el('btnTestSignal').onclick = async () => {
    const { ok, data } = await apiJson('/api/paper/test-signal', {});
    if (!ok) { toast((data && data.error) || 'Не удалось отправить тестовый сигнал'); haptic('error'); return; }
    toast('Тестовый сигнал отправлен в бота');
    refreshState();
  };
  el('btnResetBudget').onclick = async () => {
    const { ok, data } = await apiJson('/api/budget/reset', {});
    if (!ok) { toast((data && data.error) || 'Не удалось сбросить'); return; }
    state = { ...state, budgetPnl: 0 };
    renderAutoRisk();
    toast('Виртуальный баланс сброшен');
  };
  el('riskUsdtInp').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveRisk(); });
  el('beOnBtn').onclick = () => setSetting({ moveStopToBeAfterPartial: true }, { moveStopToBeAfterPartial: false }, 'Безубыток после фиксации включён');
  el('beOffBtn').onclick = () => setSetting({ moveStopToBeAfterPartial: false }, { moveStopToBeAfterPartial: true }, 'Безубыток после фиксации выключен');
  el('viewNameOk').onclick = commitView;
  el('viewNameCancel').onclick = () => { hide('viewNameModal'); updateMainButton(); };
  el('viewNameInput').addEventListener('keydown', (e) => { if (e.key === 'Enter') commitView(); });
  el('rrPresetChips').onclick = (e) => {
    const bt = e.target.closest('[data-rr]');
    if (bt) setSetting({ mode: 'ZScore', targetRr: Number(bt.dataset.rr) }, null, 'Целевой R:R 1:' + bt.dataset.rr);
  };
  el('btSweepBtn').onclick = runBtSweep;
  bindZParams();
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
  bybitApiSecret: el('inApiSecret').value,
  kind: el('inKeyKind').value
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
  el('btnClearDemoKeys').onclick = () => confirmDialog('Удалить demo-ключи?', 'Ключи демо-счёта будут удалены с сервера.', async () => {
  hide('confirmModal');
  const { data } = await apiJson('/api/profile/keys/clear', { kind: 'demo' });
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
try { tg.openTelegramLink('https://t.me/' + String(data.bot).replace('@', '') + '?start=link_' + data.code); } catch {}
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
if (e.key === 'Escape') { closeDrawer(); closeBt(); hide('confirmModal'); hide('revealModal'); hide('editKeysModal'); hide('viewNameModal'); }
});
document.addEventListener('pointerdown', () => { if (soundOn && audioCtx && audioCtx.state === 'suspended') audioCtx.resume(); }, { once: true });
renderCalculator();
renderViewsSelect();
if (token) showTerminal();
else await tryTelegramAuth();
});