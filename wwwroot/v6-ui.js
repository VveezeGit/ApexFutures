(function(){
  if (window.__v6UiInitialized) return;
  window.__v6UiInitialized = true;

  const pages = { terminal:'pageTerminal', analytics:'pageAnalytics', journal:'pageJournal', settings:'pageSettings', changelog:'pageChangelog', profile:'pageProfile' };
  let isBooting = false;

  function activateTab(t) {
    document.querySelectorAll('#bottomDock button').forEach(b => b.classList.toggle('active', b.dataset.tab === t));
    Object.entries(pages).forEach(([k, id]) => document.getElementById(id)?.classList.toggle('on', k === t));
    if (t !== 'changelog') {
      if (typeof switchTab === 'function') {
        switchTab(t);
      } else if (typeof goTab === 'function') {
        goTab(t);
      }
      document.querySelectorAll('#bottomDock button').forEach(b => b.classList.toggle('active', b.dataset.tab === t));
    }
  }

  function boot() {
    if (isBooting) return;
    isBooting = true;
    try {
      document.querySelectorAll('#bottomDock button').forEach(btn => {
        if (!btn.dataset.v6Bound) {
          btn.dataset.v6Bound = '1';
          btn.addEventListener('click', () => activateTab(btn.dataset.tab));
        }
      });

      const tfCard = document.querySelector('#tfChips')?.closest('.card');
      if (tfCard && !document.getElementById('modeChipsCard')) {
        const c = document.createElement('div');
        c.className = 'card'; c.id = 'modeChipsCard';
        c.innerHTML = `<div class="row"><b>Алгоритм: Z-Score (Alt / BTC)</b><span class="pill green">АКТИВЕН</span></div>
          <div class="muted" style="margin-top:4px;font-size:12px">Парный возврат к средней относительно BTC на 12 ликвидных парах.</div>
          <div class="row" style="margin-top:12px"><span class="muted">Целевой R:R</span>
            <div class="chips" id="rrPresetChips">${[0.8, 1.0, 1.2].map(r => `<button class="chip" data-rr="${r}" type="button">1:${r}</button>`).join('')}</div>
          </div>`;
        tfCard.parentNode.insertBefore(c, tfCard);
        c.querySelector('#rrPresetChips').addEventListener('click', (e) => {
          const b = e.target.closest('[data-rr]');
          if (b && typeof setSetting === 'function') setSetting({ mode: 'ZScore', targetRr: Number(b.dataset.rr) }, null, 'Целевой R:R 1:' + b.dataset.rr);
        });
      }

      const runBtn = document.getElementById('btRunBtn');
      if (runBtn && !document.getElementById('btSweepBtn')) {
        const sw = document.createElement('button');
        sw.id = 'btSweepBtn'; sw.type = 'button'; sw.className = 'btn';
        sw.style.cssText = 'margin-top:8px;width:100%;background:rgba(0,245,160,.08);color:#00f5a0;border:1px solid rgba(0,245,160,.35)';
        sw.textContent = '🧪 Проверка Train / Test (60д / 30д)';
        runBtn.parentNode.insertBefore(sw, runBtn.nextSibling);
        const box = document.createElement('div'); box.id = 'btSweepOut';
        document.getElementById('btRanks')?.parentNode?.appendChild(box);
        sw.addEventListener('click', async () => {
          sw.disabled = true; let s = 0;
          const tm = setInterval(() => { s++; sw.textContent = `⏳ Считаю Train / Test... ${s}с`; }, 1000);
          try {
            const maker = (typeof state !== 'undefined' && state?.useMakerEntry) ? 'true' : 'false';
            const { ok, data } = await apiJson('/api/backtest/sweep?maker=' + maker, {});
            if (ok && Array.isArray(data)) {
              box.innerHTML = data.map(r => `<div class="lock-row" style="margin-top:8px"><div><b>${r.mode} · 1:${r.rr}</b><div class="muted" style="font-size:12px">Train: ${r.trainTrades} сд. (PF ${Number(r.trainProfitFactor).toFixed(2)}) · Test: ${r.testTrades} сд. (PF ${Number(r.testProfitFactor).toFixed(2)})</div></div><b class="mono ${r.testTotalR>=0?'ok':'err'}">${r.testTotalR>=0?'+':''}${Number(r.testTotalR).toFixed(1)}R</b></div>`).join('');
            }
          } finally {
            clearInterval(tm);
            sw.disabled = false;
            sw.textContent = '🧪 Проверка Train / Test (60д / 30д)';
          }
        });
      }
    } finally {
      isBooting = false;
    }
  }

  function zBind() {
    const map = { zEntrySel: 'zEntry', zMaxSel: 'zMax', zWindowSel: 'zWindow', btcMoveSel: 'btcMoveMax', regimeSel: 'regimeMaxPhi', btcTrendSel: 'btcTrendMax', betaSel: 'betaAdjust' };
    Object.entries(map).forEach(([id, key]) => {
      const e = document.getElementById(id);
      if (e && !e.dataset.bound) {
        e.dataset.bound = '1';
        e.addEventListener('change', () => {
          if (typeof setSetting === 'function') {
            setSetting({ [key]: key === 'betaAdjust' ? e.value === '1' : Number(e.value) }, null, 'Z-Score: ' + key + ' = ' + e.value);
          }
        });
      }
    });
  }

  function zSync() {
    if (typeof state === 'undefined' || !state) return;
    zBind();
    const map = { zEntrySel: state.zEntry, zMaxSel: state.zMax, zWindowSel: state.zWindow, btcMoveSel: state.btcMoveMax, regimeSel: state.regimeMaxPhi, btcTrendSel: state.btcTrendMax, betaSel: state.betaAdjust };
    Object.entries(map).forEach(([id, v]) => {
      const e = document.getElementById(id);
      if (!e || v == null || document.activeElement === e) return;
      const want = String(Number(v));
      const opt = Array.from(e.options).find(o => String(Number(o.value)) === want);
      if (opt) e.value = opt.value;
    });
    const d = document.getElementById('scanDiag');
    const sc = state.scan;
    if (d && sc) {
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
  }

  if (window.__v6UiInterval) clearInterval(window.__v6UiInterval);
  window.__v6UiInterval = setInterval(() => {
    if (document.hidden) return;
    if (!document.getElementById('modeChipsCard') || !document.getElementById('btSweepBtn')) {
      boot();
    }
    if (typeof state !== 'undefined' && state) {
      zSync();
      document.querySelectorAll('#rrPresetChips .chip').forEach(x => x.classList.toggle('on', Number(x.dataset.rr) === Number(state.targetRr)));
    }
  }, 1000);

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot, { once: true });
  } else {
    boot();
  }
})();
