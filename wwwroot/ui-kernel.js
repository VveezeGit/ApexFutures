(function () {
  'use strict';

  /* ================= ТЕМЫ ================= */
  var THEMES = {
    strict: {
      label: 'Строгая', desc: 'Графит и спокойная сталь, без неона',
      vars: {
        '--bg': '#0f1115', '--bg2': '#15181d',
        '--card': 'rgba(255,255,255,.03)',
        '--line': 'rgba(255,255,255,.09)', '--line-hi': 'rgba(255,255,255,.17)',
        '--acc': '#8fabc9', '--acc-soft': 'rgba(143,171,201,.11)', '--acc-line': 'rgba(143,171,201,.38)',
        '--acc2': '#b9a580', '--acc2-soft': 'rgba(185,165,128,.11)',
        '--text': '#e4e6ea', '--mut': '#8b919c',
        '--glass': 'rgba(15,17,21,.7)'
      },
      bgRgb: '15,17,21', accRgb: '143,171,201',
      lines: ['143,171,201', '185,165,128', '120,128,145'],
      orbs: ['143,171,201', '185,165,128']
    },
    dark: {
      label: 'Тёмная', desc: 'Классическая тьма и зелёный неон',
      vars: {
        '--bg': '#070a10', '--bg2': '#0c1119',
        '--card': 'rgba(255,255,255,.035)',
        '--line': 'rgba(255,255,255,.08)', '--line-hi': 'rgba(255,255,255,.16)',
        '--acc': '#00f5a0', '--acc-soft': 'rgba(0,245,160,.10)', '--acc-line': 'rgba(0,245,160,.35)',
        '--acc2': '#ffb020', '--acc2-soft': 'rgba(255,176,32,.10)',
        '--text': '#e8ecf4', '--mut': '#8a93a6',
        '--glass': 'rgba(8,10,16,.55)'
      },
      bgRgb: '7,10,16', accRgb: '0,245,160',
      lines: ['0,245,160', '255,176,32', '124,140,255'],
      orbs: ['0,245,160', '255,176,32']
    },
    orange: {
      label: 'Тёмно-оранжевая', desc: 'Тёплый уголь и янтарные акценты',
      vars: {
        '--bg': '#0c0703', '--bg2': '#171006',
        '--card': 'rgba(255,176,32,.05)',
        '--line': 'rgba(255,190,90,.12)', '--line-hi': 'rgba(255,190,90,.24)',
        '--acc': '#ffb020', '--acc-soft': 'rgba(255,176,32,.12)', '--acc-line': 'rgba(255,176,32,.40)',
        '--acc2': '#ff7a45', '--acc2-soft': 'rgba(255,122,69,.12)',
        '--text': '#f6efe3', '--mut': '#a3906f',
        '--glass': 'rgba(12,7,3,.55)'
      },
      bgRgb: '12,7,3', accRgb: '255,176,32',
      lines: ['255,176,32', '255,122,69', '255,220,150'],
      orbs: ['255,176,32', '255,122,69']
    },
    violet: {
      label: 'Фиолетовая', desc: 'Глубокий индиго и неоновая сирень',
      vars: {
        '--bg': '#0a0714', '--bg2': '#130c24',
        '--card': 'rgba(167,139,250,.05)',
        '--line': 'rgba(167,139,250,.13)', '--line-hi': 'rgba(167,139,250,.26)',
        '--acc': '#a78bfa', '--acc-soft': 'rgba(167,139,250,.12)', '--acc-line': 'rgba(167,139,250,.40)',
        '--acc2': '#f472b6', '--acc2-soft': 'rgba(244,114,182,.12)',
        '--text': '#ece8f8', '--mut': '#9187ad',
        '--glass': 'rgba(10,7,20,.55)'
      },
      bgRgb: '10,7,20', accRgb: '167,139,250',
      lines: ['167,139,250', '244,114,182', '96,165,250'],
      orbs: ['167,139,250', '244,114,182']
    },
    ice: {
      label: 'Ледяная', desc: 'Холодный сапфир и морозный циан',
      vars: {
        '--bg': '#060b12', '--bg2': '#0a1522',
        '--card': 'rgba(56,189,248,.05)',
        '--line': 'rgba(56,189,248,.12)', '--line-hi': 'rgba(56,189,248,.25)',
        '--acc': '#38bdf8', '--acc-soft': 'rgba(56,189,248,.12)', '--acc-line': 'rgba(56,189,248,.40)',
        '--acc2': '#818cf8', '--acc2-soft': 'rgba(129,140,248,.12)',
        '--text': '#e6f1fa', '--mut': '#7e93a8',
        '--glass': 'rgba(6,11,18,.55)'
      },
      bgRgb: '6,11,18', accRgb: '56,189,248',
      lines: ['56,189,248', '129,140,248', '45,212,191'],
      orbs: ['56,189,248', '129,140,248']
    },
    crimson: {
      label: 'Багровая', desc: 'Багровый закат и тёмная вишня',
      vars: {
        '--bg': '#0d0508', '--bg2': '#180a10',
        '--card': 'rgba(255,93,115,.05)',
        '--line': 'rgba(255,93,115,.12)', '--line-hi': 'rgba(255,93,115,.25)',
        '--acc': '#ff5d73', '--acc-soft': 'rgba(255,93,115,.12)', '--acc-line': 'rgba(255,93,115,.40)',
        '--acc2': '#ffb020', '--acc2-soft': 'rgba(255,176,32,.12)',
        '--text': '#f7e9ec', '--mut': '#a68089',
        '--glass': 'rgba(13,5,8,.55)'
      },
      bgRgb: '13,5,8', accRgb: '255,93,115',
      lines: ['255,93,115', '255,176,32', '244,114,182'],
      orbs: ['255,93,115', '255,176,32']
    }
  };
  var ORDER = ['strict', 'dark', 'orange', 'violet', 'ice', 'crimson'];
  var root = document.documentElement;
  var cur = 'strict';

  function curTheme() { return THEMES[cur]; }

  function applyVars(th) {
    for (var k in th.vars) root.style.setProperty(k, th.vars[k]);
  }

  function markActiveTheme(name) {
    var cards = document.querySelectorAll('.theme-card');
    for (var i = 0; i < cards.length; i++) {
      cards[i].classList.toggle('active', cards[i].dataset.theme === name);
    }
    var nm = document.getElementById('themeName');
    if (nm && THEMES[name]) nm.textContent = THEMES[name].label;
  }

  function setThemeNow(name) {
    if (!THEMES[name]) return;
    cur = name;
    applyVars(THEMES[name]);
    markActiveTheme(name);
    try { localStorage.setItem('apex-theme', name); } catch (e) { }
  }

  /* ================= СВОЯ ТЕМА (конструктор палитры) ================= */
  var CUSTOM_KEY = 'apex-custom-vars';
  var pickIds = ['cBg', 'cAcc', 'cAcc2', 'cText', 'cMut'];

  function hexToRgb(hex) {
    var h = String(hex || '').replace('#', '');
    if (h.length === 3) h = h[0] + h[0] + h[1] + h[1] + h[2] + h[2];
    var n = parseInt(h, 16);
    if (isNaN(n)) return { r: 128, g: 128, b: 128 };
    return { r: (n >> 16) & 255, g: (n >> 8) & 255, b: n & 255 };
  }
  function rgbStr(c) { return c.r + ',' + c.g + ',' + c.b; }
  function mixRgb(a, b, t) {
    return {
      r: Math.round(a.r + (b.r - a.r) * t),
      g: Math.round(a.g + (b.g - a.g) * t),
      b: Math.round(a.b + (b.b - a.b) * t)
    };
  }
  function hslToHex(h, s, l) {
    s /= 100; l /= 100;
    var k = function (n) { return (n + h / 30) % 12; };
    var a = s * Math.min(l, 1 - l);
    var f = function (n) {
      var col = l - a * Math.max(-1, Math.min(k(n) - 3, Math.min(9 - k(n), 1)));
      return Math.round(255 * col).toString(16).padStart(2, '0');
    };
    return '#' + f(0) + f(8) + f(4);
  }

  function pickerVals() {
    var o = {};
    for (var i = 0; i < pickIds.length; i++) {
      var el = document.getElementById(pickIds[i]);
      o[pickIds[i]] = el ? el.value : '';
    }
    if (!o.cBg) o.cBg = '#070a10';
    if (!o.cAcc) o.cAcc = '#00f5a0';
    if (!o.cAcc2) o.cAcc2 = '#ffb020';
    if (!o.cText) o.cText = '#e8ecf4';
    if (!o.cMut) o.cMut = '#8a93a6';
    return o;
  }
  function setPickers(vals) {
    for (var k in vals) {
      var el = document.getElementById(k);
      if (el) el.value = vals[k];
      var v = document.getElementById(k + 'V');
      if (v) v.textContent = vals[k];
    }
  }
  function refreshPickerLabels() {
    var vals = pickerVals();
    for (var k in vals) {
      var v = document.getElementById(k + 'V');
      if (v) v.textContent = vals[k];
    }
  }

  function buildCustomTheme() {
    var v = pickerVals();
    var bg = hexToRgb(v.cBg), acc = hexToRgb(v.cAcc), acc2 = hexToRgb(v.cAcc2);
    var bg2 = mixRgb(bg, { r: 255, g: 255, b: 255 }, 0.06);
    var third = mixRgb(acc, acc2, 0.5);
    return {
      label: 'Своя тема',
      desc: 'Палитра: ' + v.cAcc + ' / ' + v.cAcc2,
      vars: {
        '--bg': v.cBg,
        '--bg2': 'rgb(' + rgbStr(bg2) + ')',
        '--card': 'rgba(' + rgbStr(acc) + ',0.05)',
        '--line': 'rgba(' + rgbStr(acc) + ',0.13)',
        '--line-hi': 'rgba(' + rgbStr(acc) + ',0.26)',
        '--acc': v.cAcc,
        '--acc-soft': 'rgba(' + rgbStr(acc) + ',0.12)',
        '--acc-line': 'rgba(' + rgbStr(acc) + ',0.40)',
        '--acc2': v.cAcc2,
        '--acc2-soft': 'rgba(' + rgbStr(acc2) + ',0.12)',
        '--text': v.cText,
        '--mut': v.cMut,
        '--glass': 'rgba(' + rgbStr(bg) + ',.55)'
      },
      bgRgb: rgbStr(bg),
      accRgb: rgbStr(acc),
      lines: [rgbStr(acc), rgbStr(acc2), rgbStr(third)],
      orbs: [rgbStr(acc), rgbStr(acc2)]
    };
  }

  /* загрузить сохранённую палитру */
  try {
    var cv = localStorage.getItem(CUSTOM_KEY);
    if (cv) {
      var parsedCv = JSON.parse(cv);
      setPickers(parsedCv);
      THEMES.custom = buildCustomTheme();
      var savedLib = JSON.parse(localStorage.getItem('apex-theme-lib') || '[]') || [];
      for (var li = 0; li < savedLib.length; li++) {
        if (savedLib[li].v && savedLib[li].v.cBg === parsedCv.cBg && savedLib[li].v.cAcc === parsedCv.cAcc && savedLib[li].v.cAcc2 === parsedCv.cAcc2) {
          THEMES.custom.label = savedLib[li].n;
          break;
        }
      }
    }
  } catch (e) { }

  /* пикеры: живые подписи hex */
  for (var pci = 0; pci < pickIds.length; pci++) {
    (function (id) {
      var el = document.getElementById(id);
      if (el) el.addEventListener('input', refreshPickerLabels);
    })(pickIds[pci]);
  }
  var btnRandom = document.getElementById('btnRandom');
  if (btnRandom) btnRandom.addEventListener('click', function () {
    var h = Math.random() * 360;
    var h2 = (h + 50 + Math.random() * 140) % 360;
    setPickers({
      cBg: hslToHex(h, 28, 4 + Math.random() * 4),
      cAcc: hslToHex(h, 85, 52 + Math.random() * 14),
      cAcc2: hslToHex(h2, 80, 52 + Math.random() * 12),
      cText: hslToHex(h, 24, 88),
      cMut: hslToHex(h, 12, 56)
    });
    toast('🎲 Палитра собрана — нажми «Применить», чтобы увидеть');
  });
  var btnApplyCustom = document.getElementById('btnApplyCustom');
  if (btnApplyCustom) btnApplyCustom.addEventListener('click', function () {
    var inp = document.getElementById('cName');
    customName = inp ? inp.value.trim() : '';
    THEMES.custom = buildCustomTheme();
    if (customName) THEMES.custom.label = customName;
    buildThemeGrid();
    applyThemeAnimated('custom', true);
  });
  /* ===== Библиотека «Свои темы» + коды обмена #APEX... ===== */
  var LIB_KEY = 'apex-theme-lib';
  var customName = '';
  function loadLib() { try { return JSON.parse(localStorage.getItem(LIB_KEY) || '[]') || []; } catch (e) { return []; } }
  function saveLib(a) { try { localStorage.setItem(LIB_KEY, JSON.stringify(a)); } catch (e) { } }
  function vals2bytes(v) {
    var out = [];
    ['cBg', 'cAcc', 'cAcc2', 'cText', 'cMut'].forEach(function (k) {
      var c = hexToRgb(v[k]); out.push(c.r, c.g, c.b);
    });
    return out;
  }
  function themeCode(v) {
    var b = vals2bytes(v), bin = '';
    for (var i = 0; i < b.length; i++) bin += String.fromCharCode(b[i]);
    return '#APEX' + btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }
  function parseCode(code) {
    code = String(code || '').trim();
    if (code.slice(0, 5).toUpperCase() !== '#APEX') return null;
    var b64 = code.slice(5).replace(/-/g, '+').replace(/_/g, '/');
    while (b64.length % 4) b64 += '=';
    var bin;
    try { bin = atob(b64); } catch (e) { return null; }
    if (bin.length !== 15) return null;
    var h = function (i) { return '#' + [0, 1, 2].map(function (j) { return ('0' + bin.charCodeAt(i * 3 + j).toString(16)).slice(-2); }).join(''); };
    return { cBg: h(0), cAcc: h(1), cAcc2: h(2), cText: h(3), cMut: h(4) };
  }
  function copyText(t) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(t).then(function () { toast('📋 Код скопирован: ' + t); }, function () { window.prompt('Скопируйте код:', t); });
    } else window.prompt('Скопируйте код:', t);
  }
  function esc2(x) { return String(x).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }
  function renderLib() {
    var box = document.getElementById('myThemes'); if (!box) return;
    var lib = loadLib();
    if (!lib.length) { box.innerHTML = '<div class="note">Пока пусто. Соберите палитру, введите название и нажмите «Сохранить».</div>'; return; }
    box.innerHTML = lib.map(function (t, i) {
      return '<div class="row between" style="padding:8px 0;border-top:1px solid var(--line);gap:8px">' +
        '<span style="display:flex;align-items:center;gap:8px;min-width:0"><span class="tc-dots"><i style="background:' + t.v.cBg + ';border:1px solid var(--line-hi)"></i><i style="background:' + t.v.cAcc + '"></i><i style="background:' + t.v.cAcc2 + '"></i></span><b style="overflow:hidden;text-overflow:ellipsis">' + esc2(t.n) + '</b></span>' +
        '<span class="row" style="gap:6px;flex-wrap:nowrap"><button class="chip" data-lib="use" data-i="' + i + '" type="button">Применить</button><button class="chip" data-lib="code" data-i="' + i + '" type="button">Код</button><button class="chip" data-lib="del" data-i="' + i + '" type="button">✕</button></span></div>';
    }).join('');
  }
  function useVals(v, name) {
    setPickers(v); customName = name || '';
    THEMES.custom = buildCustomTheme();
    if (customName) THEMES.custom.label = customName;
    buildThemeGrid();
    applyThemeAnimated('custom', true);
  }
  var btnSaveCustom = document.getElementById('btnSaveCustom');
  if (btnSaveCustom) btnSaveCustom.addEventListener('click', function () {
    var inp = document.getElementById('cName');
    var name = inp ? inp.value.trim() : '';
    if (!name) { toast('✍️ Введите название темы'); if (inp) inp.focus(); return; }
    var v = pickerVals(), lib = loadLib();
    var ix = -1; lib.forEach(function (t, i) { if (t.n.toLowerCase() === name.toLowerCase()) ix = i; });
    if (ix >= 0) lib[ix] = { n: name, v: v }; else lib.push({ n: name, v: v });
    saveLib(lib);
    try { localStorage.setItem(CUSTOM_KEY, JSON.stringify(v)); } catch (e) { }
    useVals(v, name); renderLib();
    toast('💾 Тема «' + name + '» сохранена. Код: ' + themeCode(v));
  });
  var myThemes = document.getElementById('myThemes');
  if (myThemes) myThemes.addEventListener('click', function (e) {
    var b = e.target.closest('[data-lib]'); if (!b) return;
    var lib = loadLib(), t = lib[Number(b.dataset.i)]; if (!t) return;
    if (b.dataset.lib === 'use') useVals(t.v, t.n);
    else if (b.dataset.lib === 'code') copyText(themeCode(t.v));
    else if (b.dataset.lib === 'del') { lib.splice(Number(b.dataset.i), 1); saveLib(lib); renderLib(); }
  });
  var btnImport = document.getElementById('btnImportTheme');
  if (btnImport) btnImport.addEventListener('click', function () {
    var inp = document.getElementById('importCode');
    var v = parseCode(inp ? inp.value : '');
    if (!v) { toast('❌ Неверный код. Он должен начинаться с #APEX'); return; }
    var nm = document.getElementById('cName'); var name = (nm && nm.value.trim()) || ('Чужая ' + themeCode(v).slice(5, 9));
    var lib = loadLib(); lib.push({ n: name, v: v }); saveLib(lib);
    useVals(v, name); renderLib();
    if (inp) inp.value = '';
    toast('✅ Тема «' + name + '» добавлена в «Свои темы»');
  });
  renderLib();

  /* ---------- построение выбора тем ---------- */
  var themeGrid = document.getElementById('themeGrid');
  function themeOrder() { return ORDER.concat(THEMES.custom ? ['custom'] : []); }
  function buildThemeGrid() {
    themeGrid.innerHTML = '';
    themeOrder().forEach(function (key) {
      var th = THEMES[key];
      var b = document.createElement('button');
      b.className = 'theme-card' + (key === cur ? ' active' : '');
      b.type = 'button';
      b.dataset.theme = key;
      b.innerHTML =
        '<span class="tc-dots">' +
        '<i style="background:' + th.vars['--bg'] + ';border:1px solid ' + th.vars['--line-hi'] + '"></i>' +
        '<i style="background:' + th.vars['--acc'] + '"></i>' +
        '<i style="background:' + th.vars['--acc2'] + '"></i>' +
        '</span>' +
        '<span class="tc-name">' + th.label + '</span>' +
        '<span class="tc-desc">' + th.desc + '</span>' +
        '<span class="tc-check">✓</span>';
      b.addEventListener('click', function () { applyThemeAnimated(key); });
      themeGrid.appendChild(b);
    });
    markActiveTheme(cur);
  }
  buildThemeGrid();

  /* стартовая тема (без анимации) */
  try {
    var saved = localStorage.getItem('apex-theme');
    // один раз переводим со старой темы по умолчанию на «Строгую»
    if (!localStorage.getItem('apex-strict')) { localStorage.setItem('apex-strict', '1'); if (!saved || saved === 'dark') saved = 'strict'; }
    applyVars(THEMES[cur]); markActiveTheme(cur);
    if (saved && THEMES[saved]) { cur = saved; applyVars(THEMES[cur]); markActiveTheme(cur); }
  } catch (e) { }

  /* ================= ПЛАВНАЯ СМЕНА ТЕМЫ: ВОЛНА ПО ВСЕМУ ИНТЕРФЕЙСУ =================
     Никаких точек, плёнок и затемнения. Граница цвета бежит по экрану слева направо
     (~2 секунды). Фоновый график перекрашивается вдоль линии (canvas), а интерфейс —
     карточки, границы, сайдбар, топбар — перекрашивает ТОТ ЖЕ скрипт-драйвер, который
     крутит canvas: каждый кадр цвет каждого элемента считается от одной и той же
     позиции границы (bx) и того же мягкого края (FEATHER). Поэтому интерфейс и график
     физически гарантированно перекрашиваются синхронно — интерфейс не «догоняет» фон никогда.
     Левее волны уже новый стиль, правее — ещё старый.
     При смене цвета посреди волны фронт НЕ сбрасывается: он продолжает бежать,
     а новый цвет плавно перехватывает перекрашивающийся (trans.retarget). */
  var VAR_KEYS = ['--bg', '--bg2', '--card', '--line', '--line-hi', '--acc', '--acc-soft', '--acc-line', '--acc2', '--acc2-soft', '--text', '--mut', '--glass'];
  var trans = null;    /* {t0, dur, from, target, toName, fromTh, toTh, retarget} */
  var waveEls = null;  /* элементы под драйвером: [{el, x, done}] */

  function clamp01(v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

  function parseColor(str) {
    if (!str) return null;
    str = String(str).trim();
    var m;
    if (str.charAt(0) === '#') {
      var h = str.slice(1);
      if (h.length === 3) h = h[0] + h[0] + h[1] + h[1] + h[2] + h[2];
      var n = parseInt(h, 16);
      if (isNaN(n)) return null;
      return { r: (n >> 16) & 255, g: (n >> 8) & 255, b: n & 255, a: 1 };
    }
    m = str.match(/rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)\s*(?:,\s*([\d.]+)\s*)?\)/i);
    if (m) return { r: +m[1], g: +m[2], b: +m[3], a: m[4] === undefined ? 1 : +m[4] };
    return null;
  }

  function colorToRgba(c) {
    var a = Math.round(c.a * 1000) / 1000;
    return 'rgba(' + c.r + ',' + c.g + ',' + c.b + ',' + a + ')';
  }

  function lerpColor(a, b, t) {
    return {
      r: Math.round(a.r + (b.r - a.r) * t),
      g: Math.round(a.g + (b.g - a.g) * t),
      b: Math.round(a.b + (b.b - a.b) * t),
      a: a.a + (b.a - a.a) * t
    };
  }

  /* смешение строк 'r,g,b' для канваса */
  function mixRgbStr(a, b, t) {
    var pa = a.split(','), pb = b.split(',');
    return Math.round(+pa[0] + (+pb[0] - +pa[0]) * t) + ',' +
      Math.round(+pa[1] + (+pb[1] - +pa[1]) * t) + ',' +
      Math.round(+pa[2] + (+pb[2] - +pa[2]) * t);
  }

  /* плавное смешение двух canvas-тем (r,g,b-поля): нужно при смене цвета
     посреди волны — целевой цвет слева от фронта перетекает из старого в новый */
  function mixTheme(a, b, t) {
    function mixArr(x, y) {
      var out = [], i;
      for (i = 0; i < x.length; i++) out.push(mixRgbStr(x[i], y[i], t));
      return out;
    }
    return {
      bgRgb: mixRgbStr(a.bgRgb, b.bgRgb, t),
      accRgb: mixRgbStr(a.accRgb, b.accRgb, t),
      lines: mixArr(a.lines, b.lines),
      orbs: mixArr(a.orbs, b.orbs)
    };
  }

  function snapshotVars() {
    var cs = getComputedStyle(root), snap = {};
    for (var i = 0; i < VAR_KEYS.length; i++) {
      snap[VAR_KEYS[i]] = parseColor(cs.getPropertyValue(VAR_KEYS[i]));
    }
    return snap;
  }

  /* стиль закрашивания: строка 'r,g,b' или объект волны {from,to,bx,f} */
  function paintStyle(like, alpha) {
    if (typeof like === 'string') return 'rgba(' + like + ',' + alpha + ')';
    var g = ctx.createLinearGradient(like.bx - like.f, 0, like.bx + like.f, 0);
    g.addColorStop(0, 'rgba(' + like.to + ',' + alpha + ')');
    g.addColorStop(1, 'rgba(' + like.from + ',' + alpha + ')');
    return g;
  }

  /* какой краской красить слой idx во время волны (или после — просто base) */
  function paintOf(base, wave, idx) {
    if (!wave) return base;
    return { from: wave.fromTh.lines[idx], to: wave.toTh.lines[idx], bx: wave.bx, f: wave.f };
  }

  /* --- параметры волны --- */
  var FRONT_M = 120;      /* запас границы за края экрана, px */
  var FRONT_DUR = 1600;   /* время бега границы по экрану, мс */
  var FEATHER = 110;      /* мягкий край границы, px — ОДИН И ТОТ ЖЕ для графика и драйвера интерфейса */
  var RETARGET_DUR = 300; /* плавный перехват цвета при смене темы посреди волны, мс */
  var FINISH_MARGIN = 450;/* запас от конца фронта до finishTrans, мс */
  var transTimer = 0;

  /* ================= ДРАЙВЕР ИНТЕРФЕЙСА =================
     Запускается КАЖДЫЙ КАДР из frame() канваса и использует ту же позицию границы (bx)
     и тот же мягкий край (FEATHER), что и график: элемент на координате X получает новый
     цвет ровно когда граница проходит через него — рассинхрон с фоном невозможен.
     Элементы впереди волны не трогаем (они наследуют старую палитру из :root),
     прошедшие — один раз получаем точный финальный цвет. */
  function writeVars(el, fromC, toC, s) {
    var st = el.style, i, k, fk;
    for (i = 0; i < VAR_KEYS.length; i++) {
      k = VAR_KEYS[i];
      fk = fromC[k];
      if (!fk) { st.removeProperty(k); continue; }
      st.setProperty(k, colorToRgba(lerpColor(fk, toC[k], s)));
    }
  }

  function clearWaveVars(el) {
    var st = el.style, i;
    for (i = 0; i < VAR_KEYS.length; i++) st.removeProperty(VAR_KEYS[i]);
  }

  /* текущая позиция границы на экране, px — та же формула, что и у канваса */
  function frontBx(now) {
    if (!trans) return -1e9;
    var wp = clamp01((now - trans.t0) / trans.dur);
    return -FRONT_M + wp * wp * (3 - 2 * wp) * (W + 2 * FRONT_M);
  }

  /* цвета текущего момента: A — старая палитра, T — цель, effT — эффективная цель
     (во время перехвата плавно идёт от старой цели к новой) */
  function domWaveColors(now) {
    var A = trans.from, T = trans.target, effT = T, vi, vk;
    if (trans.retarget) {
      var q = clamp01((now - trans.retarget.t0) / trans.retarget.dur);
      var e = q * q * (3 - 2 * q);
      effT = {};
      for (vi = 0; vi < VAR_KEYS.length; vi++) {
        vk = VAR_KEYS[vi];
        effT[vk] = trans.retarget.domFrom[vk] ? lerpColor(trans.retarget.domFrom[vk], T[vk], e) : T[vk];
      }
    }
    return { A: A, T: T, effT: effT };
  }

  /* собрать элементы под драйвер: X-координаты + мгновенное актуальное состояние.
     Вызывается в начале волны, а также при смене вкладки и ресайзе окна во время волны
     (скрытые элементы с нулевым rect не трогаем — у них не было своих инлайн-значений) */
  function armWaveElements() {
    var now = performance.now();
    var bx = frontBx(now);
    var st = trans ? domWaveColors(now) : null;
    var els = document.querySelectorAll('body, body *');
    var n = els.length, i, r, it, s;
    var arr = [];
    for (i = 0; i < n; i++) {
      if (els[i] === document.body) continue; /* градиент body драйвит отдельно — глобально по длине волны */
      r = els[i].getBoundingClientRect();
      if (r.width === 0 && r.height === 0) continue;
      it = { el: els[i], x: r.left, done: false };
      if (st) {
        s = clamp01((bx - it.x) / (2 * FEATHER) + 0.5);
        if (s <= 0) {
          writeVars(it.el, st.A, st.A, 0); /* фиксируем СТАРУЮ палитру инлайном — перекрашенные родители не «засвечивают» ещё не дошедших детей */
        } else if (s >= 1 && !trans.retarget) {
          writeVars(it.el, st.A, st.T, 1);
          it.done = true;
        } else {
          writeVars(it.el, st.A, st.effT, s);
        }
      }
      arr.push(it);
    }
    waveEls = arr;
  }

  /* покадровый драйвер: вызывается из frame() сразу после расчёта границы канваса */
  function driveDomWave(now, bx) {
    if (!waveEls || !trans) return;
    /* перехват завершён — снимаем retarget и один раз прописываем элементам точный финальный цвет */
    if (trans.retarget && now - trans.retarget.t0 >= trans.retarget.dur) {
      trans.retarget = null;
      for (var ri = 0; ri < waveEls.length; ri++) waveEls[ri].done = false;
    }
    var st = domWaveColors(now);
    var A = st.A, T = st.T, effT = st.effT;
    var twoF = 2 * FEATHER, i, it, s;
    for (i = 0; i < waveEls.length; i++) {
      it = waveEls[i];
      s = clamp01((bx - it.x) / twoF + 0.5);
      if (s <= 0) continue;                       /* волна не дошла — старый цвет */
      if (s >= 1 && !trans.retarget) {
        if (!it.done) { it.done = true; writeVars(it.el, A, T, 1); }
        continue;
      }
      writeVars(it.el, A, effT, s);               /* в полосе мягкого края или во время перехвата */
    }
    /* градиент body: плавно перетекает за всю длину волны (глобальный прогресс) */
    var wp = clamp01((now - trans.t0) / trans.dur);
    var bgE = wp * wp * (3 - 2 * wp);
    var bs = document.body.style;
    bs.setProperty('--bg', colorToRgba(lerpColor(A['--bg'], effT['--bg'], bgE)));
    bs.setProperty('--bg2', colorToRgba(lerpColor(A['--bg2'], effT['--bg2'], bgE)));
  }

  function finishTrans() {
    if (!trans) return;
    var nm = trans.toName;
    cur = nm;
    applyVars(THEMES[nm]); /* точные финальные значения палитры на :root */
    if (waveEls) {
      for (var i = 0; i < waveEls.length; i++) clearWaveVars(waveEls[i].el);
      waveEls = null;
    }
    var bs = document.body.style;
    bs.removeProperty('--bg');
    bs.removeProperty('--bg2');
    trans = null;
  }

  function applyThemeAnimated(name) {
    if (!THEMES[name]) return;
    var reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    if (reduced || window.__lite) { setThemeNow(name); try { localStorage.setItem('apex-theme', name); } catch (e) { } return; }
    if (name === cur && !trans) { markActiveTheme(name); return; }
    if (trans && trans.toName === name) { markActiveTheme(name); return; }

    var to = THEMES[name];
    markActiveTheme(name);
    try { localStorage.setItem('apex-theme', name); } catch (e) { }
    var now = performance.now();
    var target = {}, k;
    for (k in to.vars) target[k] = parseColor(to.vars[k]) || { r: 255, g: 255, b: 255, a: 1 };

    if (trans) {
      /* ПЕРЕНАЦЕЛИВАНИЕ ИДУЩЕЙ ВОЛНЫ: фронт НЕ сбрасывается в начало, а продолжает бежать.
         Canvas: целевой цвет слева от фронта перетекает из старой цели в новую
         (retarget.fromTh). Интерфейс: драйвер так же плавно перехватывает старую цель
         новой (retarget.domFrom) — уже перекрашенные элементы доежаются до нового цвета. */
      var effTo = trans.toTh;
      var domFrom = {};
      if (trans.retarget) {
        /* предыдущий перехват ещё не закончился — продолжаем от текущего смешения */
        var q = clamp01((now - trans.retarget.t0) / trans.retarget.dur);
        var e = q * q * (3 - 2 * q);
        effTo = mixTheme(trans.retarget.fromTh, trans.toTh, e);
        for (k in trans.target) {
          domFrom[k] = trans.retarget.domFrom[k] ? lerpColor(trans.retarget.domFrom[k], trans.target[k], e) : trans.target[k];
        }
      } else {
        for (k in trans.target) domFrom[k] = trans.target[k];
      }
      trans.retarget = { t0: now, fromTh: effTo, domFrom: domFrom, dur: RETARGET_DUR };
      trans.toName = name;
      trans.toTh = to;
      trans.target = target;
      clearTimeout(transTimer);
      transTimer = setTimeout(finishTrans, Math.max(trans.t0 + trans.dur + FINISH_MARGIN - now, RETARGET_DUR + 200));
      return;
    }

    trans = {
      t0: now,
      dur: FRONT_DUR,
      from: snapshotVars(),
      target: target,
      toName: name,
      fromTh: curTheme(),
      toTh: to,
      retarget: null
    };
    armWaveElements();
    clearTimeout(transTimer);
    transTimer = setTimeout(finishTrans, trans.dur + FINISH_MARGIN);
  }

  /* ================= TOAST / УВЕДОМЛЕНИЯ ================= */
  var toastEl = document.getElementById('toast');
  var toastTimer = null;
  function toast(msg, action) {
    if (action && typeof action.fn === 'function') {
      toastEl.innerHTML = '';
      var span = document.createElement('span');
      span.textContent = msg;
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'toast-action';
      btn.textContent = action.label;
      btn.addEventListener('click', function () {
        clearTimeout(toastTimer);
        toastEl.classList.remove('show');
        action.fn();
      });
      toastEl.appendChild(span);
      toastEl.appendChild(btn);
      clearTimeout(toastTimer);
      toastEl.classList.add('show');
      toastTimer = setTimeout(function () { toastEl.classList.remove('show'); }, 6000);
    } else {
      toastEl.textContent = msg;
      clearTimeout(toastTimer);
      toastEl.classList.add('show');
      toastTimer = setTimeout(function () { toastEl.classList.remove('show'); }, 2600);
    }
  }
  document.addEventListener('click', function (e) {
    var t = e.target.closest ? e.target.closest('[data-toast]') : null;
    if (t) toast(t.dataset.toast);
  });

  /* ================= ВКЛАДКИ ================= */
  var TABS = ['terminal', 'analytics', 'journal', 'settings', 'style', 'app', 'help', 'changelog', 'profile'];
  function cap(s) { return s.charAt(0).toUpperCase() + s.slice(1); }

  function countUps(scope) {
    var els = scope.querySelectorAll('[data-count]');
    for (var i = 0; i < els.length; i++) {
      (function (el) {
        var to = parseFloat(el.dataset.count) || 0;
        var dec = parseInt(el.dataset.dec || '0', 10);
        var pre = el.dataset.prefix || '';
        var suf = el.dataset.suffix || '';
        var t0 = performance.now(), DUR = 800;
        if (el._cnt) cancelAnimationFrame(el._cnt);
        function tick(now) {
          var p = Math.min(1, (now - t0) / DUR);
          var ease = 1 - Math.pow(1 - p, 3);
          el.textContent = pre + (to * ease).toFixed(dec) + suf;
          if (p < 1) el._cnt = requestAnimationFrame(tick);
        }
        el._cnt = requestAnimationFrame(tick);
      })(els[i]);
    }
  }

  function fillBars(scope) {
    var els = scope.querySelectorAll('[data-w]');
    for (var i = 0; i < els.length; i++) els[i].style.width = els[i].dataset.w + '%';
  }

  function switchTab(tab) {
    TABS.forEach(function (t) {
      var pg = document.getElementById('page' + cap(t));
      if (pg) pg.classList.toggle('on', t === tab);
    });
    var btns = document.querySelectorAll('.nav-btn');
    for (var i = 0; i < btns.length; i++) btns[i].classList.toggle('active', btns[i].dataset.tab === tab);
    var page = document.getElementById('page' + cap(tab));
    if (page) { countUps(page); fillBars(page); }
    /* если волна ещё идёт — пересобрать элементы драйвера для только что показанной страницы */
    if (trans) armWaveElements();
  }

  var navBtns = document.querySelectorAll('.nav-btn');
  for (var ni = 0; ni < navBtns.length; ni++) {
    navBtns[ni].addEventListener('click', function () { switchTab(this.dataset.tab); });
  }

  /* ================= СЕГМЕНТЫ / ЧИПЫ ================= */
  function segActive(id) {
    var s = document.getElementById(id);
    return s ? s.querySelector('button.active') : null;
  }
  function wireSeg(id, cb) {
    var seg = document.getElementById(id);
    if (!seg) return;
    var btns = seg.querySelectorAll('button');
    for (var i = 0; i < btns.length; i++) {
      btns[i].addEventListener('click', function () {
        for (var j = 0; j < btns.length; j++) btns[j].classList.remove('active');
        this.classList.add('active');
        if (cb) cb(this);
      });
    }
  }
  function updateExecHint() {
    var auto = segActive('segAuto'), mode = segActive('segMode'), maker = segActive('segMaker');
    var parts = [];
    if (auto) parts.push(auto.textContent.indexOf('АВТО') >= 0
      ? 'AUTO: вход по сигналу без подтверждения.'
      : 'РУЧНОЙ: сигнал ждёт подтверждения в терминале.');
    if (mode) parts.push(mode.dataset.mode + ': ' + (
      mode.dataset.mode === 'PAPER' ? 'виртуальный счёт.' :
      mode.dataset.mode === 'DEMO' ? 'демо-счёт Bybit.' : 'боевой счёт — осторожно.'));
    if (maker) parts.push(maker.textContent.indexOf('MAKER') >= 0 ? 'Вход лимейкой (post-only).' : 'Вход по рынку.');
    var hint = document.getElementById('execHint');
    if (hint) hint.textContent = parts.join(' ');
  }

  wireSeg('segAuto', function (btn) {
    var auto = btn.textContent.indexOf('АВТО') >= 0;
    var pill = document.getElementById('autoPill');
    pill.innerHTML = '<i class="dot"></i>' + (auto ? 'AUTO' : 'РУЧНОЙ');
    pill.style.color = auto ? 'var(--acc)' : 'var(--mut)';
    pill.style.borderColor = auto ? 'var(--acc-line)' : 'var(--line)';
    updateExecHint();
  });
  wireSeg('segMode', function (btn) {
    document.getElementById('modePill').textContent = btn.dataset.mode;
    updateExecHint();
  });
  wireSeg('segMaker', updateExecHint);
  updateExecHint();

  /* универсальные группы чипов */
  var chipGroups = document.querySelectorAll('.chips');
  for (var ci = 0; ci < chipGroups.length; ci++) {
    (function (group) {
      var chips = group.querySelectorAll('.chip');
      for (var i = 0; i < chips.length; i++) {
        chips[i].addEventListener('click', function () {
          for (var j = 0; j < chips.length; j++) chips[j].classList.remove('active');
          this.classList.add('active');
        });
      }
    })(chipGroups[ci]);
  }

  /* ================= КАЛЬКУЛЯТОР ================= */
  var calcState = { budget: 20, pace: 5 };
  var calcRr = document.getElementById('calcRr');
  var calcStop = document.getElementById('calcStop');
  var calcFrac = document.getElementById('calcFrac');
  var calcPr = document.getElementById('calcPr');

  function calcUpdate() {
    if (!calcRr) return;
    var rr = parseFloat(calcRr.value), stop = parseFloat(calcStop.value);
    var frac = parseFloat(calcFrac.value), pr = parseFloat(calcPr.value);
    document.getElementById('calcRrV').textContent = rr.toFixed(1);
    document.getElementById('calcStopV').textContent = stop.toFixed(2) + '%';
    document.getElementById('calcFracV').textContent = frac + '%';
    document.getElementById('calcPrV').textContent = pr.toFixed(2) + 'R';
    var risk = calcState.budget * calcState.pace / 100;
    var notional = risk / (stop / 100);
    var target = risk * rr;
    var fees = notional * 0.0011;
    document.getElementById('outRisk').textContent = risk.toFixed(2) + ' USDT';
    document.getElementById('outNotional').textContent = notional.toFixed(1) + ' USDT';
    document.getElementById('outTarget').textContent = '+' + target.toFixed(2) + ' USDT';
    document.getElementById('outFees').textContent = '−' + fees.toFixed(2) + ' USDT';
  }
  function calcNote() {
    var n = document.getElementById('calcNote');
    if (n) n.textContent = 'Бюджет ' + calcState.budget + ' USDT · темп ' + calcState.pace +
      '% за R. Значения пересчитываются плавно при изменении ползунков.';
  }
  function setCalcBudget(v) { calcState.budget = v; calcNote(); calcUpdate(); }
  function setCalcPace(v) { calcState.pace = v; calcNote(); calcUpdate(); }
  [calcRr, calcStop, calcFrac, calcPr].forEach(function (s) {
    if (s) s.addEventListener('input', calcUpdate);
  });
  calcNote();
  calcUpdate();

  /* ================= ЧАСЫ ================= */
  var clockEl = document.getElementById('clock');
  function tickClock() {
    var d = new Date();
    function p(n) { return (n < 10 ? '0' : '') + n; }
    if (clockEl) clockEl.textContent = p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
  }
  tickClock();
  setInterval(tickClock, 1000);

  /* ================= ФОНОВЫЕ ГРАФИКИ ================= */
  var canvas = document.getElementById('bg');
  var ctx = canvas.getContext('2d');
  var W = 0, H = 0;

  function resize() {
    var dpr = Math.min(window.devicePixelRatio || 1, 2);
    W = window.innerWidth; H = window.innerHeight;
    canvas.width = Math.round(W * dpr);
    canvas.height = Math.round(H * dpr);
    canvas.style.width = W + 'px';
    canvas.style.height = H + 'px';
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    if (trans) armWaveElements(); /* окно изменилось — пересобрать X-координаты под драйвер */
  }
  window.addEventListener('resize', resize);
  resize();

  var reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  var SP = 7, CSPACE = 30;
  var scroll = 0, cscroll = 0, t = 0;

  function makeWalk(base, amp) {
    var n = Math.ceil(W / SP) + 3;
    var a = new Array(n), v = base, vel = 0, i;
    for (i = 0; i < n; i++) {
      vel += (Math.random() - 0.5) * amp;
      vel *= 0.9;
      v += vel;
      v += (base - v) * 0.01;
      a[i] = v;
    }
    return { a: a, base: base, amp: amp, vel: 0 };
  }
  function stepWalk(w) {
    w.vel += (Math.random() - 0.5) * w.amp;
    w.vel *= 0.9;
    var v = w.a[w.a.length - 1] + w.vel;
    v += (w.base - v) * 0.01;
    w.a.push(v);
    w.a.shift();
  }

  var s1 = makeWalk(0.60, 0.011);
  var s2 = makeWalk(0.40, 0.008);
  var s3 = makeWalk(0.78, 0.007);

  var CN = Math.ceil(W / CSPACE) + 3;
  var candles = [];
  (function () {
    var v = 0.5, vel = 0, i, o, c;
    for (i = 0; i < CN; i++) {
      o = v;
      vel += (Math.random() - 0.5) * 0.022;
      vel *= 0.85;
      c = o + vel;
      c += (0.5 - c) * 0.02;
      candles.push({ o: o, c: c, h: Math.max(o, c) + Math.random() * 0.02, l: Math.min(o, c) - Math.random() * 0.02 });
      v = c;
    }
  })();
  function stepCandle() {
    var prev = candles[candles.length - 1];
    var o = prev.c;
    var c = o + (Math.random() - 0.5) * 0.032;
    c += (0.5 - c) * 0.015;
    candles.push({ o: o, c: c, h: Math.max(o, c) + Math.random() * 0.016, l: Math.min(o, c) - Math.random() * 0.016 });
    candles.shift();
  }

  function drawOrbs(th, wave) {
    var c1x = W * 0.2 + Math.sin(t * 0.10) * 60;
    var c2x = W * 0.85 + Math.cos(t * 0.08) * 80;
    var o1 = th.orbs[0], o2 = th.orbs[1];
    if (wave) {
      o1 = mixRgbStr(wave.fromTh.orbs[0], wave.toTh.orbs[0], clamp01((wave.bx - c1x) / (2 * wave.f) + 0.5));
      o2 = mixRgbStr(wave.fromTh.orbs[1], wave.toTh.orbs[1], clamp01((wave.bx - c2x) / (2 * wave.f) + 0.5));
    }
    var g1 = ctx.createRadialGradient(c1x, H * 0.22, 0, c1x, H * 0.22, Math.max(W, H) * 0.5);
    g1.addColorStop(0, 'rgba(' + o1 + ',0.05)');
    g1.addColorStop(1, 'rgba(' + o1 + ',0)');
    ctx.fillStyle = g1; ctx.fillRect(0, 0, W, H);
    var g2 = ctx.createRadialGradient(c2x, H * 0.82, 0, c2x, H * 0.82, Math.max(W, H) * 0.45);
    g2.addColorStop(0, 'rgba(' + o2 + ',0.045)');
    g2.addColorStop(1, 'rgba(' + o2 + ',0)');
    ctx.fillStyle = g2; ctx.fillRect(0, 0, W, H);
  }

  function drawGrid() {
    ctx.save();
    ctx.lineWidth = 1;
    ctx.strokeStyle = 'rgba(255,255,255,0.045)';
    var y;
    for (y = H % 90; y < H; y += 90) { ctx.beginPath(); ctx.moveTo(0, y + 0.5); ctx.lineTo(W, y + 0.5); ctx.stroke(); }
    ctx.strokeStyle = 'rgba(255,255,255,0.028)';
    var off = (t * 6) % 150, x;
    for (x = W - off; x > -150; x -= 150) { ctx.beginPath(); ctx.moveTo(x + 0.5, 0); ctx.lineTo(x + 0.5, H); ctx.stroke(); }
    ctx.restore();
  }

  function drawCandles(th, wave) {
    var x0 = W - (CN - 1) * CSPACE - cscroll;
    var i, k, x, up, yo, yc, yh, yl, top, hgt, upCol;
    ctx.save();
    for (i = 0; i < CN; i++) {
      k = candles[i];
      x = x0 + i * CSPACE;
      if (x < -CSPACE || x > W + CSPACE) continue;
      up = k.c >= k.o;
      upCol = th.accRgb;
      if (wave && up) upCol = mixRgbStr(wave.fromTh.accRgb, wave.toTh.accRgb, clamp01((wave.bx - x) / (2 * wave.f) + 0.5));
      ctx.globalAlpha = 0.06;
      ctx.strokeStyle = up ? 'rgb(' + upCol + ')' : 'rgb(255,93,115)';
      ctx.fillStyle = ctx.strokeStyle;
      yo = k.o * H; yc = k.c * H; yh = k.h * H; yl = k.l * H;
      ctx.beginPath(); ctx.moveTo(x, yh); ctx.lineTo(x, yl); ctx.stroke();
      top = Math.min(yo, yc);
      hgt = Math.max(2, Math.abs(yc - yo));
      ctx.fillRect(x - 5, top, 10, hgt);
    }
    ctx.restore();
  }

  function tracePath(x0, a, n) {
    var i;
    ctx.moveTo(x0, a[0] * H);
    for (i = 1; i < n - 1; i++) {
      ctx.quadraticCurveTo(x0 + i * SP, a[i] * H, x0 + i * SP + SP / 2, (a[i] + a[i + 1]) * H / 2);
    }
    ctx.lineTo(x0 + (n - 1) * SP, a[n - 1] * H);
  }

  function drawSeries(w, style, width, alpha, withFill) {
    var a = w.a, n = a.length;
    var x0 = W - (n - 1) * SP - scroll;
    ctx.save();
    ctx.lineJoin = 'round'; ctx.lineCap = 'round';
    if (withFill) {
      if (typeof style === 'string') {
        ctx.beginPath();
        tracePath(x0, a, n);
        ctx.lineTo(x0 + (n - 1) * SP, H);
        ctx.lineTo(x0, H);
        ctx.closePath();
        var g = ctx.createLinearGradient(0, 0, 0, H);
        g.addColorStop(0, 'rgba(' + style + ',0.10)');
        g.addColorStop(1, 'rgba(' + style + ',0)');
        ctx.fillStyle = g; ctx.fill();
      } else {
        /* во время волны заливка перекрашивается двумя проходами по clip */
        var bx = Math.max(0, Math.min(W, style.bx));
        ctx.save();
        ctx.beginPath(); ctx.rect(0, 0, bx, H); ctx.clip();
        ctx.beginPath();
        tracePath(x0, a, n);
        ctx.lineTo(x0 + (n - 1) * SP, H);
        ctx.lineTo(x0, H);
        ctx.closePath();
        var g1 = ctx.createLinearGradient(0, 0, 0, H);
        g1.addColorStop(0, 'rgba(' + style.to + ',0.10)');
        g1.addColorStop(1, 'rgba(' + style.to + ',0)');
        ctx.fillStyle = g1; ctx.fill();
        ctx.restore();
        ctx.save();
        ctx.beginPath(); ctx.rect(bx, 0, W - bx, H); ctx.clip();
        ctx.beginPath();
        tracePath(x0, a, n);
        ctx.lineTo(x0 + (n - 1) * SP, H);
        ctx.lineTo(x0, H);
        ctx.closePath();
        var g2 = ctx.createLinearGradient(0, 0, 0, H);
        g2.addColorStop(0, 'rgba(' + style.from + ',0.10)');
        g2.addColorStop(1, 'rgba(' + style.from + ',0)');
        ctx.fillStyle = g2; ctx.fill();
        ctx.restore();
      }
    }
    ctx.beginPath(); tracePath(x0, a, n);
    ctx.strokeStyle = paintStyle(style, alpha * 0.22);
    ctx.lineWidth = width * 4.5;
    ctx.stroke();
    ctx.beginPath(); tracePath(x0, a, n);
    ctx.strokeStyle = paintStyle(style, alpha);
    ctx.lineWidth = width;
    ctx.stroke();
    ctx.restore();
  }

  function drawHead(w, rgb) {
    var a = w.a, n = a.length;
    var x = W - scroll, y = a[n - 1] * H;
    var r = 2.6 + Math.sin(t * 2.2) * 1.1;
    var g = ctx.createRadialGradient(x, y, 0, x, y, r * 7);
    g.addColorStop(0, 'rgba(' + rgb + ',0.45)');
    g.addColorStop(1, 'rgba(' + rgb + ',0)');
    ctx.fillStyle = g;
    ctx.beginPath(); ctx.arc(x, y, r * 7, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = 'rgba(' + rgb + ',0.95)';
    ctx.beginPath(); ctx.arc(x, y, r, 0, Math.PI * 2); ctx.fill();
  }

  var last = performance.now();
  function frame(now) {
    if (window.__lite) { last = now; if (canvas) canvas.style.display = 'none'; setTimeout(function () { requestAnimationFrame(frame); }, 700); return; }
    if (canvas && canvas.style.display === 'none') canvas.style.display = '';
    var dt = Math.min(0.05, (now - last) / 1000);
    last = now;
    t += dt;
    scroll += 30 * dt;
    cscroll += 12 * dt;
    while (scroll >= SP) { scroll -= SP; stepWalk(s1); stepWalk(s2); stepWalk(s3); }
    while (cscroll >= CSPACE) { cscroll -= CSPACE; stepCandle(); }

    var th = curTheme();
    var wave = null;
    if (trans) {
      var wp = clamp01((now - trans.t0) / trans.dur);
      var toTh = trans.toTh;
      if (trans.retarget) {
        /* смена цвета посреди волны: целевой цвет слева от фронта плавно
           перетекает из предыдущей цели в новую — фронт не сбрасывается */
        var rq = clamp01((now - trans.retarget.t0) / trans.retarget.dur);
        toTh = mixTheme(trans.retarget.fromTh, trans.toTh, rq * rq * (3 - 2 * rq));
      }
      var bx = -FRONT_M + (wp * wp * (3 - 2 * wp)) * (W + 2 * FRONT_M);
      wave = {
        bx: bx,
        f: FEATHER,
        fromTh: trans.fromTh,
        toTh: toTh
      };
      driveDomWave(now, bx); /* интерфейс перекрашивается ТОЙ ЖЕ границей — синхронно с графиком */
    }
    ctx.clearRect(0, 0, W, H);
    drawOrbs(th, wave);
    drawGrid();
    drawCandles(th, wave);
    drawSeries(s3, paintOf(th.lines[2], wave, 2), 1.2, 0.20, false);
    drawSeries(s2, paintOf(th.lines[1], wave, 1), 1.4, 0.34, false);
    drawSeries(s1, paintOf(th.lines[0], wave, 0), 1.8, 0.72, true);
    var headCol = th.lines[0];
    if (wave) {
      headCol = mixRgbStr(wave.fromTh.lines[0], wave.toTh.lines[0],
        clamp01((wave.bx - (W - scroll)) / (2 * wave.f) + 0.5));
    }
    drawHead(s1, headCol);

    if (!reduced) requestAnimationFrame(frame);
  }
  requestAnimationFrame(frame);

  /* первичное заполнение активной вкладки */
  (function () {
    var page = document.querySelector('.page.on');
    if (page) { countUps(page); fillBars(page); }
  })();

  /* ================= ПУБЛИЧНЫЙ API ДЛЯ app.js ================= */
  window.UI = {
    toast: toast,
    hideToast: function () { clearTimeout(toastTimer); toastEl.classList.remove('show'); },
    switchTab: switchTab,
    segActive: segActive,
    wireSeg: wireSeg,
    updateExecHint: updateExecHint,
    countUps: countUps,
    fillBars: fillBars,
    calcUpdate: calcUpdate,
    setCalcBudget: setCalcBudget,
    setCalcPace: setCalcPace
  };
})();

(function () {
  function setPerf(mode) {
    var lite = mode === 'lite';
    window.__lite = lite;
    document.documentElement.classList.toggle('lite', lite);
    try { localStorage.setItem('apex-perf', lite ? 'lite' : 'full'); } catch (e) { }
    var seg = document.getElementById('perfSeg');
    if (seg) seg.querySelectorAll('button').forEach(function (b) { b.classList.toggle('active', b.dataset.perf === (lite ? 'lite' : 'full')); });
    var n = document.getElementById('perfNote');
    if (n) n.textContent = lite ? 'Включена упрощённая тема: фон без анимации, переключение темы мгновенное.' : 'Включена полная тема: фоновый график, анимации и волна смены темы.';
  }
  var seg = document.getElementById('perfSeg');
  if (seg) seg.addEventListener('click', function (e) { var b = e.target.closest('[data-perf]'); if (b) setPerf(b.dataset.perf); });
  var cur = 'full'; try { cur = localStorage.getItem('apex-perf') === 'lite' ? 'lite' : 'full'; } catch (e) { }
  setPerf(cur);
})();
