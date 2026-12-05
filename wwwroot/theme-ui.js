(function () {
  'use strict';

  /* ================= ТЕМЫ ================= */
  var THEMES = {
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
  var ORDER = ['dark', 'orange', 'violet', 'ice', 'crimson'];
  var root = document.documentElement;
  var cur = 'dark';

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
      setPickers(JSON.parse(cv));
      THEMES.custom = buildCustomTheme();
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
    THEMES.custom = buildCustomTheme();
    buildThemeGrid();
    applyThemeAnimated('custom', true);
  });
  var btnSaveCustom = document.getElementById('btnSaveCustom');
  if (btnSaveCustom) btnSaveCustom.addEventListener('click', function () {
    THEMES.custom = buildCustomTheme();
    buildThemeGrid();
    applyThemeAnimated('custom', true);
    try { localStorage.setItem(CUSTOM_KEY, JSON.stringify(pickerVals())); } catch (e) { }
    toast('💾 Своя тема сохранена — вернётся при следующем открытии');
  });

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
    if (saved && THEMES[saved]) { cur = saved; applyVars(THEMES[cur]); markActiveTheme(cur); }
  } catch (e) { }

  /* ---------- применение темы: мгновенно + короткий fade (без волны, без привязки к фону) ---------- */
  function applyThemeAnimated(name) {
    if (!THEMES[name]) return;
    root.classList.add('theme-fade');
    setThemeNow(name);
    setTimeout(function () { root.classList.remove('theme-fade'); }, 450);
    toast('🎨 Тема: ' + THEMES[name].label);
  }
  var toastTimer = null;
  function toast(msg) {
    if (typeof window.toast === 'function') { window.toast(msg); return; }
    var el = document.getElementById('toast'); if (!el) return;
    el.textContent = msg; el.classList.add('show', 'on');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.classList.remove('show', 'on'); }, 2400);
  }
  function cap(s) { return s.charAt(0).toUpperCase() + s.slice(1); }
  void cap; void ORDER;
})();
