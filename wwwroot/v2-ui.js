'use strict';
/* ===== Новый UI (Beta): волновой фон и акценты =====
   Изолирован от app.js: читает только body[data-ui="v2"] и собственный canvas #v2Wave.
   Все кнопки и функции приложения работают в обоих режимах одинаково — здесь только декор. */
(function () {
  const canvas = document.getElementById('v2Wave');
  if (!canvas) return;
  const ctx = canvas.getContext('2d');
  let W = 0, H = 0, dpr = 1, raf = 0, t = 0, active = false;

  // Палитры акцентов: [основной RGB, дополнительный RGB] — как темы дизайн-макета.
  const ACCENTS = {
    cyan: ['56,189,248', '129,140,248'],
    indigo: ['129,140,248', '56,189,248'],
    emerald: ['45,212,191', '56,189,248'],
    crimson: ['255,93,115', '251,113,133']
  };
  let accent = ACCENTS.cyan;
  try {
    const saved = localStorage.getItem('apex_ui_accent');
    if (saved && ACCENTS[saved]) accent = ACCENTS[saved];
  } catch { /* приватный режим */ }

  const reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

  function resize() {
    dpr = Math.min(window.devicePixelRatio || 1, 2);
    W = window.innerWidth; H = window.innerHeight;
    canvas.width = Math.max(1, W * dpr); canvas.height = Math.max(1, H * dpr);
    canvas.style.width = W + 'px'; canvas.style.height = H + 'px';
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    if (!active) draw();
  }

  // Три слоистые синусоиды с медленным дрейфом фаз — «живой» фон как в дизайн-макете.
  function draw() {
    ctx.clearRect(0, 0, W, H);
    // Мягкие орбы света по углам.
    const orbs = [
      [W * 0.18, H * 0.22, Math.max(W, H) * 0.42, accent[0], 0.10],
      [W * 0.85, H * 0.75, Math.max(W, H) * 0.38, accent[1], 0.08]
    ];
    for (const [x, y, r, rgb, a] of orbs) {
      const g = ctx.createRadialGradient(x, y, 0, x, y, r);
      g.addColorStop(0, 'rgba(' + rgb + ',' + a + ')');
      g.addColorStop(1, 'rgba(' + rgb + ',0)');
      ctx.fillStyle = g;
      ctx.fillRect(0, 0, W, H);
    }
    // Волны.
    const layers = [
      { base: 0.62, amp: 0.055, sp: 0.9, ph: 0.0, a: 0.16, w: 1.6 },
      { base: 0.72, amp: 0.075, sp: 0.6, ph: 2.1, a: 0.11, w: 1.2 },
      { base: 0.84, amp: 0.05, sp: 1.3, ph: 4.2, a: 0.07, w: 1.0 }
    ];
    for (let li = 0; li < layers.length; li++) {
      const L = layers[li];
      const rgb = li === 1 ? accent[1] : accent[0];
      ctx.beginPath();
      const step = 8;
      for (let x = -step; x <= W + step; x += step) {
        const p = x / W;
        const y = H * (L.base
          + L.amp * Math.sin(p * 5.1 + t * L.sp + L.ph)
          + L.amp * 0.5 * Math.sin(p * 11.3 - t * L.sp * 0.7 + L.ph * 1.7));
        if (x <= 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.strokeStyle = 'rgba(' + rgb + ',' + L.a + ')';
      ctx.lineWidth = L.w;
      ctx.stroke();
      // Заливка под волной до низа экрана — мягкий градиент «стекла».
      ctx.lineTo(W + step, H + step); ctx.lineTo(-step, H + step); ctx.closePath();
      const fg = ctx.createLinearGradient(0, H * L.base, 0, H);
      fg.addColorStop(0, 'rgba(' + rgb + ',' + (L.a * 0.35) + ')');
      fg.addColorStop(1, 'rgba(' + rgb + ',0)');
      ctx.fillStyle = fg;
      ctx.fill();
    }
  }

  function frame() {
    t += 0.012;
    draw();
    raf = requestAnimationFrame(frame);
  }

  function setActive(on) {
    active = !!on;
    if (raf) { cancelAnimationFrame(raf); raf = 0; }
    if (!active) { draw(); return; }
    if (reduced) { draw(); return; } // без анимации — статичный кадр
    if (!raf) raf = requestAnimationFrame(frame);
  }

  function applyAccent(name) {
    if (ACCENTS[name]) accent = ACCENTS[name];
    try { localStorage.setItem('apex_ui_accent', name); } catch { /* приватный режим */ }
    // Инлайн-переменные body перекрывают палитру из CSS — акценты живут только в v2-режиме.
    const b = document.body;
    if (name === 'cyan') { ['--grn', '--grn2', '--cyn'].forEach((k) => b.style.removeProperty(k)); }
    else if (name === 'indigo') {
      b.style.setProperty('--grn', '#818cf8');
      b.style.setProperty('--grn2', 'rgba(129,140,248,.14)');
      b.style.setProperty('--cyn', '#a5b4fc');
    } else if (name === 'emerald') {
      b.style.setProperty('--grn', '#34d399');
      b.style.setProperty('--grn2', 'rgba(52,211,153,.14)');
      b.style.setProperty('--cyn', '#2dd4bf');
    } else if (name === 'crimson') {
      b.style.setProperty('--grn', '#fb7185');
      b.style.setProperty('--grn2', 'rgba(251,113,133,.14)');
      b.style.setProperty('--cyn', '#fda4af');
    }
    draw();
  }

  function clearAccent() {
    const b = document.body;
    ['--grn', '--grn2', '--cyn'].forEach((k) => b.style.removeProperty(k));
    draw();
  }

  window.addEventListener('resize', resize);
  document.addEventListener('visibilitychange', () => {
    if (!active) return;
    if (document.hidden) { if (raf) { cancelAnimationFrame(raf); raf = 0; } }
    else if (!raf && !reduced) raf = requestAnimationFrame(frame);
  });

  resize();
  // Начальное состояние: если страница открыта уже в v2 — включить.
  setActive(document.body.dataset.ui === 'v2');

  window.ApexV2 = { setActive, applyAccent, clearAccent, getAccent: () => Object.keys(ACCENTS).find((k) => ACCENTS[k] === accent) || 'cyan' };
})();
