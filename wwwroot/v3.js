/* Регистрация, главный экран, профиль с покупкой подписки ApexFutures+, знакомство. */
document.addEventListener('DOMContentLoaded', function () {
  const $ = (id) => document.getElementById(id);
  const make = (tag, cls, html) => { const n = document.createElement(tag); if (cls) n.className = cls; if (html) n.innerHTML = html; return n; };
  const save = (k, v) => { try { localStorage.setItem(k, v); } catch {} };
  const load = (k) => { try { return localStorage.getItem(k); } catch { return null; } };

  const PAYMENT_PHONE = '+7 *** *** ** **';
  const PLAN_PRICES = { 1: 99, 7: 490, 30: 990 };

  /* ---------- регистрация ---------- */
  const card = document.querySelector('.auth-card');
  const authUserParent = $('authUser')?.parentElement;
  const authPassParent = $('authPass')?.parentElement;
  const authSubmit = $('authSubmit');
  const btnForgotParent = $('btnForgot')?.parentElement;
  const authMsg = $('authMsg');
  const loginNodes = [authUserParent, authPassParent, authSubmit, btnForgotParent, authMsg].filter(Boolean);

  const field = (id, label, type, ph, ac) =>
    '<div class="auth-field"><label for="' + id + '">' + label + '</label><input id="' + id + '" type="' + type + '" placeholder="' + ph + '" autocomplete="' + ac + '"></div>';

  let reg = $('rgRoot');
  if (!reg) {
    reg = make('div', 'hidden',
      '<div id="rgForm">' +
      field('rgNick', 'Никнейм', 'text', 'Как вас называть', 'username') +
      field('rgTg', 'Юзернейм Telegram', 'text', '@username', 'off') +
      field('rgPass', 'Пароль', 'password', 'От 8 символов, латиница, A и 1', 'new-password') +
      field('rgPass2', 'Повторите пароль', 'password', 'Ещё раз', 'new-password') +
      '<label class="rg-check"><input type="checkbox" id="rgData"><span>Согласен на обработку персональных данных</span></label>' +
      '<label class="rg-check"><input type="checkbox" id="rgRules"><span>Принимаю правила платформы</span></label>' +
      '<div class="note" style="margin-bottom:8px">Сначала откройте бота и нажмите «Старт», чтобы получить код.</div>' +
      '<button class="auth-submit" id="rgSend" type="button">Подтвердить</button></div>' +
      '<div id="rgCodeBox" class="hidden">' +
      field('rgCode', 'Код из Telegram (6 цифр)', 'text', '000000', 'one-time-code') +
      '<button class="auth-submit" id="rgDone" type="button">Завершить регистрацию</button>' +
      '<div class="auth-alt"><a id="rgBack">Назад</a></div></div>' +
      '<div class="auth-msg" id="rgMsg"></div>');
    reg.id = 'rgRoot';
    if (card && $('tgAutoStatus')) {
      card.insertBefore(reg, $('tgAutoStatus'));
    } else if (card) {
      card.append(reg);
    }
  }

  if ($('rgCode')) {
    $('rgCode').inputMode = 'numeric';
    $('rgCode').maxLength = 6;
  }

  let ticket = null;
  const codeStep = (on) => {
    $('rgCodeBox')?.classList.toggle('hidden', !on);
    $('rgForm')?.classList.toggle('hidden', on);
    if ($('rgMsg')) $('rgMsg').textContent = '';
  };
  const showReg = (on) => {
    reg.classList.toggle('hidden', !on);
    loginNodes.forEach((n) => n.classList.toggle('hidden', on));
    $('authRecWrap')?.classList.add('hidden');
    $('recoveryBox')?.classList.add('hidden');
    $('authTabReg')?.classList.toggle('active', on);
    $('authTabLogin')?.classList.toggle('active', !on);
    if (on) codeStep(false);
  };
  if ($('authTabReg')) $('authTabReg').onclick = () => showReg(true);
  if ($('authTabLogin')) $('authTabLogin').onclick = () => { showReg(false); if (typeof setAuthMode === 'function') setAuthMode('login'); };
  if ($('rgBack')) $('rgBack').onclick = () => codeStep(false);

  async function post(url, body, btn) {
    if ($('rgMsg')) $('rgMsg').textContent = '';
    if (btn) btn.disabled = true;
    try {
      const r = await apiJson(url, body);
      if (!r.ok && $('rgMsg')) {
        $('rgMsg').textContent = r.status === 429 ? 'Слишком много попыток, подождите 10 минут' : (r.data?.error || 'Ошибка');
      }
      return r.ok ? r.data : null;
    } catch {
      if ($('rgMsg')) $('rgMsg').textContent = 'Сервер недоступен';
      return null;
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  if ($('rgSend')) {
    $('rgSend').onclick = async () => {
      const p = $('rgPass').value;
      const err = !/^(?=.*[A-Z])(?=.*[0-9])[!-~]{8,128}$/.test(p)
        ? 'Пароль: от 8 символов, только латиница, заглавная буква и цифра'
        : p !== $('rgPass2').value ? 'Пароли не совпадают'
        : !$('rgData').checked || !$('rgRules').checked ? 'Отметьте обе галочки' : '';
      if (err) { $('rgMsg').textContent = err; return; }
      const d = await post('/auth/register/code', {
        nickname: $('rgNick').value,
        tgUsername: $('rgTg').value,
        password: p,
        passwordRepeat: $('rgPass2').value,
        acceptData: true,
        acceptRules: true
      }, $('rgSend'));
      if (d) { ticket = d.ticket; codeStep(true); $('rgCode').focus(); }
    };
  }

  if ($('rgDone')) {
    $('rgDone').onclick = async () => {
      const d = await post('/auth/register', { ticket, code: $('rgCode').value }, $('rgDone'));
      if (!d) return;
      token = d.token; save('apex_token', token); save('apx-new', '1');
      reg.classList.add('hidden');
      if ($('recoveryCode')) $('recoveryCode').textContent = d.recoveryKey;
      $('recoveryBox')?.classList.remove('hidden');
      const note = $('recoveryBox')?.querySelector('.note');
      if (note) note.textContent = 'Ваш ID: ' + d.id + '. Ключ восстановления показывается один раз, сохраните его:';
      window.awaitingRecoveryAck = true;
    };
  }

  /* ---------- главный экран ---------- */
  const page = $('pageTerminal');
  if (page && $('presetCard') && $('segMode') && $('scanBtn') && $('panicBtn') && !$('modeCard')) {
    const modeCard = make('div', 'card', '<div class="label" style="margin-bottom:8px">Режим</div>');
    modeCard.id = 'modeCard';
    modeCard.append($('segMode'));
    if ($('modeLockPlate')) modeCard.append($('modeLockPlate'));
    const scanSlot = make('div');
    scanSlot.id = 'scanSlot';
    scanSlot.append($('scanBtn'), $('panicBtn'));
    page.prepend(modeCard, $('presetCard'), scanSlot);
    modeCard.style.marginBottom = $('presetCard').style.marginBottom = scanSlot.style.marginBottom = '14px';
  }

  const homeBtn = document.querySelector('.nav-btn[data-tab="terminal"]');
  if (homeBtn && homeBtn.querySelector('.sh')) homeBtn.querySelector('.sh').textContent = 'Главная';
  if ($('styleBtn') && typeof goTab === 'function') $('styleBtn').onclick = () => goTab('style');

  /* ---------- профиль: подписка ApexFutures+ ---------- */
  const prof = $('pageProfile');
  let selectedDays = 30;
  let appliedDiscountPct = 0;
  let appliedPromoCode = '';

  function computePayAmount() {
    const base = PLAN_PRICES[selectedDays] || 990;
    const discounted = Math.max(0, Math.round(base * (100 - appliedDiscountPct) / 100));
    return { base, discounted };
  }

  function syncPlusSummary() {
    const el = $('plusSummaryLine');
    if (!el) return;
    const { base, discounted } = computePayAmount();
    const promoPart = appliedPromoCode ? ' · промокод ' + appliedPromoCode + ' (-' + appliedDiscountPct + '%)' : '';
    el.textContent = 'Срок: ' + selectedDays + 'д · К оплате: ' + discounted + ' ₽' + (discounted !== base ? ' (вместо ' + base + ' ₽)' : '') + promoPart;
  }

  if (prof && !$('plusPurchaseCard')) {
    const plusCard = make('div', 'card',
      '<div class="row between" style="margin-bottom:6px"><b>Купить подписку</b><span class="pill">ApexFutures+</span></div>' +
      '<div class="note" style="margin-bottom:12px">Снимает лимит в 5 сделок в день, открывает все настройки ручной стратегии, расширенные пресеты и полный доступ ко всем модулям терминала.</div>' +
      '<div class="label" style="margin-bottom:6px">Срок подписки</div>' +
      '<div class="chips" id="plusDaysChips" style="margin-bottom:12px">' +
        '<button class="chip" type="button" data-days="1">1д</button>' +
        '<button class="chip" type="button" data-days="7">7д</button>' +
        '<button class="chip active" type="button" data-days="30">30д</button>' +
      '</div>' +
      '<div class="auth-field" style="margin-bottom:10px">' +
        '<label for="plusPromoInput">Промокод</label>' +
        '<div style="display:flex;gap:8px;align-items:center">' +
          '<input id="plusPromoInput" type="text" placeholder="#APEXPLUS-..." style="flex:1">' +
          '<button class="chip" id="plusPromoApplyBtn" type="button">Применить</button>' +
        '</div>' +
      '</div>' +
      '<div class="note" style="margin-bottom:10px">Способ оплаты: <b>перевод</b> · Номер: <b class="mono">' + PAYMENT_PHONE + '</b></div>' +
      '<div class="note" id="plusSummaryLine" style="margin-bottom:10px"></div>' +
      '<button class="btn btn-acc" id="plusPayBtn" type="button" style="width:100%">Оплатить</button>' +
      '<div class="note" id="plusPayStatus" style="margin-top:8px"></div>'
    );
    plusCard.id = 'plusPurchaseCard';
    plusCard.style.marginBottom = '14px';
    prof.prepend(plusCard);

    syncPlusSummary();

    $('plusDaysChips')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-days]');
      if (!btn) return;
      selectedDays = Number(btn.dataset.days) || 30;
      $('plusDaysChips').querySelectorAll('.chip').forEach((c) => c.classList.toggle('active', Number(c.dataset.days) === selectedDays));
      syncPlusSummary();
    });

    $('plusPromoApplyBtn')?.addEventListener('click', async () => {
      const raw = ($('plusPromoInput')?.value || '').trim().toUpperCase();
      if (!raw) {
        if ($('plusPayStatus')) $('plusPayStatus').textContent = 'Введите промокод.';
        return;
      }
      const btn = $('plusPromoApplyBtn');
      if (btn) btn.disabled = true;
      try {
        const res = await apiJson('/api/promo/redeem', { code: raw });
        if (res.ok) {
          appliedPromoCode = raw;
          const m = String(res.data?.message || '').match(/Скидка\s+(\d+(?:[.,]\d+)?)%/i);
          appliedDiscountPct = m ? Number(m[1].replace(',', '.')) : 0;
          syncPlusSummary();
          if ($('plusPayStatus')) $('plusPayStatus').textContent = res.data?.message || 'Промокод применён.';
        } else if ($('plusPayStatus')) {
          $('plusPayStatus').textContent = res.data?.error || res.data?.message || 'Промокод не подошёл.';
        }
      } catch {
        if ($('plusPayStatus')) $('plusPayStatus').textContent = 'Ошибка проверки промокода.';
      } finally {
        if (btn) btn.disabled = false;
      }
    });

    $('plusPayBtn')?.addEventListener('click', async () => {
      const { discounted } = computePayAmount();
      const payload = {
        plan: 'ApexFutures+',
        days: selectedDays,
        paymentMethod: 'transfer',
        phone: PAYMENT_PHONE,
        amountRub: discounted,
        promoCode: appliedPromoCode || null
      };
      const btn = $('plusPayBtn');
      if (btn) btn.disabled = true;
      try {
        const res = await apiJson('/api/billing/request', payload);
        if ($('plusPayStatus')) {
          $('plusPayStatus').textContent = res.ok
            ? (res.data?.message || 'Заявка отправлена. Переведите ' + discounted + ' ₽ на ' + PAYMENT_PHONE + ' — после подтверждения подписка ApexFutures+ будет активирована.')
            : (res.data?.error || 'Переведите ' + discounted + ' ₽ на ' + PAYMENT_PHONE + ' и дождитесь подтверждения оплаты.');
        }
      } catch {
        if ($('plusPayStatus')) {
          $('plusPayStatus').textContent = 'Переведите ' + discounted + ' ₽ на ' + PAYMENT_PHONE + '. Заявка обрабатывается по текущей процедуре подтверждения.';
        }
      } finally {
        if (btn) btn.disabled = false;
      }
    });

    if (!$('weekCard')) {
      const week = make('div', 'card', '<div class="label" style="margin-bottom:8px">За 7 дней</div><div id="weekStats"></div>');
      week.id = 'weekCard';
      week.style.marginBottom = '14px';
      prof.prepend(week);
    }

    const gotoEl = prof.querySelector('[data-goto]');
    const extra = gotoEl ? gotoEl.closest('.card') : null;
    if (extra && !extra.dataset.enhanced) {
      extra.dataset.enhanced = '1';
      [['journal', '📒 Журнал сделок']].forEach(([t, text]) => {
        const b = make('button', 'chip'); b.type = 'button'; b.textContent = text;
        b.onclick = () => { if (typeof goTab === 'function') goTab(t); };
        extra.querySelector('.chips')?.prepend(b);
      });
      const sound = $('soundBtn');
      if (sound) { sound.style.marginTop = '10px'; extra.append(sound); }
      extra.style.marginTop = '14px';
      prof.append(extra);
    }
  }

  function renderWeek() {
    if (!$('weekStats') || typeof trades === 'undefined') return;
    const from = Date.now() - 7 * 864e5;
    const mode = ((typeof state !== 'undefined' && state?.tradingMode) || 'PAPER').toUpperCase();
    const list = trades.filter((t) => t.closedAt && t.pnl != null && new Date(t.closedAt).getTime() >= from
      && (t.tradingMode || (t.isPaper ? 'PAPER' : 'LIVE')).toUpperCase() === mode);
    const pnl = list.reduce((s, t) => s + Number(t.pnl), 0);
    const wins = list.filter((t) => Number(t.pnl) > 0).length;
    $('weekStats').innerHTML = list.length
      ? '<b class="mono ' + (pnl >= 0 ? 'pos' : 'negc') + '" style="font-size:24px">' + (pnl >= 0 ? '+' : '') + pnl.toFixed(2) + ' USDT</b><div class="note">' + mode + ' · сделок: ' + list.length + ' · винрейт: ' + Math.round(wins / list.length * 100) + '%</div>'
      : '<div class="note">' + mode + ': за неделю закрытых сделок нет</div>';
  }

  if (typeof goTab === 'function') {
    const baseGoTab = goTab;
    goTab = function (tab) {
      baseGoTab(tab);
      if (tab === 'profile' && typeof refreshTrades === 'function') refreshTrades().then(renderWeek);
    };
    window.__goTab = goTab;
  }

  /* ---------- приветствие, уровень, обучение ---------- */
  function screen(html) {
    document.querySelectorAll('.ob').forEach((n) => n.remove());
    const s = make('div', 'ob', '<div>' + html + '</div>');
    document.body.append(s);
    return s;
  }

  const STEPS = {
    beginner: [
      ['#segMode', 'Режим', 'PAPER: виртуальные деньги. DEMO: демо-счёт Bybit. LIVE: настоящие деньги.'],
      ['#presetCard', 'Стратегия', 'Пресеты и параметры. Без ApexFutures+ действует лимит 5 сделок/день и ограничения ручной стратегии.'],
      ['#scanBtn', 'Сканер', 'Ищет входы по выбранной стратегии. PANIC под ним закрывает всё.'],
      ['#profileBtn', 'Профиль', 'Покупка ApexFutures+ (1д/7д/30д, промокод, перевод на +7 *** *** ** **), статистика и API-ключи.']
    ],
    advanced: [
      ['#presetCard', 'Пресеты', 'С подпиской ApexFutures+ доступны все пресеты и полная настройка стратегии.'],
      ['#scanBtn', 'Сканер', 'Z-Score пары Alt/BTC, вход на развороте.']
    ]
  };

  function tour(steps, i) {
    document.querySelectorAll('.tour-box').forEach((n) => n.remove());
    document.querySelectorAll('.tour-hl').forEach((n) => n.classList.remove('tour-hl'));
    if (i >= steps.length) return;
    const [sel, title, text] = steps[i];
    const target = document.querySelector(sel);
    if (target) { target.classList.add('tour-hl'); target.scrollIntoView({ block: 'center' }); }
    const box = make('div', 'tour-box', '<b>' + title + '</b><div class="note" style="margin:6px 0 10px">' + text + '</div><div style="display:flex;gap:8px"><button class="btn" type="button" style="flex:1">Пропустить</button><button class="btn btn-acc" type="button" style="flex:2">' + (i + 1 < steps.length ? 'Дальше' : 'Готово') + ' · ' + (i + 1) + '/' + steps.length + '</button></div>');
    const [skip, next] = box.querySelectorAll('button');
    const close = () => { box.remove(); if (target) target.classList.remove('tour-hl'); };
    skip.onclick = () => { close(); window.scrollTo(0, 0); };
    next.onclick = () => { close(); if (i + 1 >= steps.length) window.scrollTo(0, 0); tour(steps, i + 1); };
    document.body.append(box);
  }

  function chooseLevel() {
    const s = screen('<h1>Ваш уровень знаний</h1><button class="btn" data-l="beginner" type="button">🌱 Новичок</button><button class="btn" data-l="advanced" type="button">📈 Продвинутый</button><button class="btn" data-l="expert" type="button">🧠 Эксперт</button>');
    s.querySelectorAll('[data-l]').forEach((b) => b.onclick = () => {
      const level = b.dataset.l;
      save('apx-level', level); save('apx-new', '');
      document.body.classList.toggle('lvl-expert', level === 'expert');
      s.remove(); if (typeof goTab === 'function') goTab('terminal'); tour(STEPS[level] || [], 0);
    });
  }

  let greeted = false;
  async function welcome() {
    let role = '';
    try { const r = await apiJson('/api/profile'); if (r.ok) role = r.data?.role || ''; } catch {}
    if (typeof token === 'undefined' || !token) return;
    const name = role === 'SuperAdmin' ? 'ApexFutures+' : 'ApexFutures';
    if ($('brandTitle')) $('brandTitle').textContent = name;
    document.title = name;
    const level = load('apx-level');
    document.body.classList.toggle('lvl-expert', level === 'expert');
    if (greeted) return;
    greeted = true;
    const s = screen('<h1>Добро пожаловать в ' + name + '</h1><button class="btn btn-acc" type="button">Продолжить</button>');
    s.querySelector('button').onclick = () => { s.remove(); if (!level || load('apx-new')) chooseLevel(); };
  }

  if (typeof showTerminal === 'function') {
    const baseShow = showTerminal;
    showTerminal = function () { showReg(false); baseShow(); welcome(); };
  }
  if (typeof logout === 'function') {
    const baseLogout = logout;
    logout = function () { greeted = false; if ($('brandTitle')) $('brandTitle').textContent = 'ApexFutures'; document.querySelectorAll('.ob,.tour-box').forEach((n) => n.remove()); baseLogout(); };
  }
  if (typeof token !== 'undefined' && token) welcome();
});
