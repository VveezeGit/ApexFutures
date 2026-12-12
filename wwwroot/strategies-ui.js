// Карточка стратегий: показывает только то, что подтвердил сервер.
(function () {
  'use strict';
  const PRESETS = { conservative: 'Консервативный', balanced: 'Сбалансированный', aggressive: 'Агрессивный', custom: 'Свой' };
  const byId = id => document.getElementById(id);
  let data = null, busy = false, seq = 0;
  const open = new Set(), drafts = {};

  function node(tag, props, ...children) {
    const n = Object.assign(document.createElement(tag), props || {});
    n.append(...children);
    return n;
  }
  function message(text) { const m = byId('strategyMsg'); if (m) m.textContent = text || ''; }

  async function load(force) {
    if (!token || busy) return;
    const list = byId('strategyList');
    if (!list || (!force && (list.offsetParent === null || list.contains(document.activeElement)))) return;
    const mine = ++seq;
    try {
      const r = await apiJson('/api/strategies');
      if (mine !== seq || busy) return;
      if (r.ok && r.data) { data = r.data; render(); }
      else message('Не удалось получить состояние стратегий');
    } catch (e) { message('Нет связи с сервером'); }
  }

  async function change(url, body) {
    if (busy || !data) return;
    busy = true; seq++; render(); message('Сохраняю…');
    let text = 'Сервер не подтвердил изменение';
    try {
      const r = await apiJson(url, Object.assign({ revision: data.revision }, body));
      if (r.ok && r.data) { data = r.data; delete drafts[url.split('/').pop()]; text = 'Сохранено на сервере'; }
      else if (r.data && r.data.error) text = r.data.error;
    } catch (e) { text = 'Нет связи с сервером'; }
    busy = false;
    render();
    await load(true);
    message(text);
  }

  function select(value, options, onChange) {
    const s = node('select', { className: 'inp', style: 'width:auto;min-width:160px', disabled: busy, onchange: () => onChange(s.value) });
    for (const [v, label] of options) s.append(node('option', { value: v, textContent: label }));
    s.value = String(value);
    return s;
  }

  function card(item) {
    const toggle = node('button', {
      type: 'button', disabled: busy, className: 'chip' + (item.enabled ? ' active' : ''),
      textContent: item.enabled ? 'ВКЛ' : 'ВЫКЛ',
      onclick: () => change('/api/strategies/' + item.key, { enabled: !item.enabled })
    });
    toggle.setAttribute('aria-pressed', String(item.enabled));
    toggle.setAttribute('aria-label', item.name);
    const box = node('div', { style: 'padding:10px 0;border-bottom:1px solid rgba(128,128,128,.25)' },
      node('div', { className: 'row between' }, node('b', { textContent: item.name }), toggle));
    if (!item.params.length) {
      box.append(node('small', { textContent: 'Основной сканер. Параметры — в профилях сканера.' }));
      return box;
    }
    if (item.enabled) box.append(node('small', { style: 'display:block;margin-top:4px',
      textContent: item.status || 'Запускается…' }));
    box.append(node('div', { className: 'row', style: 'gap:8px;flex-wrap:wrap;margin-top:6px' },
      select(item.preset, Object.entries(PRESETS), v => change('/api/strategies/' + item.key, { preset: v })),
      select(item.priority, [[1, 'Приоритет высокий'], [2, 'Приоритет средний'], [3, 'Приоритет низкий']],
        v => change('/api/strategies/' + item.key, { priority: Number(v) }))));
    const details = node('details', { open: open.has(item.key) }, node('summary', { textContent: 'Параметры' }));
    details.ontoggle = () => details.open ? open.add(item.key) : open.delete(item.key);
    const draft = drafts[item.key] || {};
    for (const p of item.params) {
      const input = node('input', { type: 'number', step: 'any', min: p.min, max: p.max, disabled: busy,
        className: 'inp', value: draft[p.key] ?? p.value, style: 'width:120px' });
      input.oninput = () => { (drafts[item.key] = drafts[item.key] || {})[p.key] = input.value; };
      details.append(node('label', { className: 'row between', style: 'margin-top:6px' },
        node('span', { textContent: p.label }), input));
    }
    details.append(node('button', { type: 'button', className: 'chip', textContent: 'Сохранить параметры', disabled: busy,
      onclick: () => {
        const params = {};
        for (const [k, v] of Object.entries(drafts[item.key] || {})) {
          if (v === '' || !Number.isFinite(Number(v))) { message('Введите числа во все изменённые поля'); return; }
          params[k] = Number(v);
        }
        if (Object.keys(params).length) change('/api/strategies/' + item.key, { params });
      } }),
      node('button', { type: 'button', className: 'chip', textContent: 'Сбросить', disabled: busy,
        onclick: () => change('/api/strategies/' + item.key, { preset: 'balanced' }) }));
    box.append(details);
    if (!data.canCustomize) {
      box.querySelectorAll('select, input, details button').forEach(x => { x.disabled = true; });
      box.append(node('small', { textContent: '🔒 Пресеты и параметры — с ApexFutures+' }));
    }
    return box;
  }

  function riskCard() {
    const stop = data.stopNewEntries;
    const limits = [[0, 'Без лимита'], ...[1, 2, 3, 5, 10, 20].map(n => [n, String(n)])];
    if (!limits.some(l => l[0] === data.maxOpenPositions)) limits.push([data.maxOpenPositions, String(data.maxOpenPositions)]);
    return node('div', { style: 'padding:10px 0;border-bottom:1px solid rgba(128,128,128,.25)' },
      node('button', { type: 'button', disabled: busy, className: 'chip' + (stop ? ' active' : ''),
        textContent: stop ? '🛑 Новые входы остановлены — разрешить' : 'Остановить новые входы',
        onclick: () => change('/api/risk', { stopNewEntries: !stop }) }),
      node('label', { className: 'row between', style: 'margin-top:8px' },
        node('span', { textContent: 'Максимум открытых позиций' }),
        select(data.maxOpenPositions, limits, v => change('/api/risk', { maxOpenPositions: Number(v) }))),
      node('small', { textContent: 'Открытые позиции и их стопы продолжают работать.' }),
      node('button', { type: 'button', disabled: busy, className: 'chip' + (data.paperTrade ? ' active' : ''),
        style: 'display:block;margin-top:8px',
        textContent: data.paperTrade ? 'Учебные сделки новых стратегий: ВКЛ' : 'Учебные сделки новых стратегий: ВЫКЛ',
        onclick: () => change('/api/risk', { paperTrade: !data.paperTrade }) }),
      node('small', { textContent: 'Только PAPER и при запущенном сканере. Считаются в общий дневной лимит сделок и убытка.' }));
  }

  function render() {
    const list = byId('strategyList'), journal = byId('strategyJournal');
    if (!list || !data) return;
    list.replaceChildren(riskCard(), ...data.strategies.map(card));
    if (!journal) return;
    journal.replaceChildren(node('b', { textContent: 'Решения координатора' }),
      ...(data.decisions.length
        ? data.decisions.map(d => node('div', { textContent:
            `${d.allowed ? '✅' : '⛔'} ${d.symbol} ${d.side} · ${d.strategy} · ${d.mode} — ${d.reason}` }))
        : [node('div', { textContent: 'Пока пусто (после перезапуска сервера очищается).' })]));
  }

  setInterval(() => load(!data), 4000);
  load(false);
})();
