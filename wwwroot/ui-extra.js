document.addEventListener('focusin',function(e){var t=e.target;if(t&&t.closest&&t.closest('.modal')&&/INPUT|TEXTAREA|SELECT/.test(t.tagName)){setTimeout(function(){try{t.scrollIntoView({block:'center',behavior:'smooth'})}catch(_){}},320)}});
if(window.visualViewport){visualViewport.addEventListener('resize',function(){document.querySelectorAll('.modal:not(.hidden)').forEach(function(m){m.style.maxHeight=(visualViewport.height-20)+'px'})})}
;
(function(){
  var sb=document.getElementById('sidebar'),hd=document.getElementById('navHandle'),sc=document.getElementById('navScrim'),nl=document.getElementById('navList'),tx=document.getElementById('navHandleTxt');
  if(!sb||!hd||!nl)return;
  function open(v){document.body.classList.toggle('nav-open',!!v);}
  function label(){var a=nl.querySelector('.nav-btn.active .sh');tx.textContent='▲ Меню' + (a?' · '+a.textContent:'');}
  hd.addEventListener('click',function(){open(!document.body.classList.contains('nav-open'));});
  sc.addEventListener('click',function(){open(false);});
  nl.addEventListener('click',function(e){if(e.target.closest('.nav-btn'))setTimeout(function(){open(false);label();},0);});
  new MutationObserver(label).observe(nl,{attributes:true,subtree:true,attributeFilter:['class']});
  label();
  var y0=null,zone=false,done=false;
  document.addEventListener('touchstart',function(e){var t=e.touches[0];y0=t.clientY;done=false;zone=(window.innerHeight-t.clientY)<90||!!e.target.closest('#sidebar');},{passive:true});
  document.addEventListener('touchmove',function(e){
    if(y0===null||done||window.innerWidth>900||!zone)return;
    var dy=e.touches[0].clientY-y0, isOpen=document.body.classList.contains('nav-open');
    if(!isOpen&&dy<-30){done=true;open(true);}
    else if(isOpen&&dy>40){done=true;open(false);}
  },{passive:true});
  document.addEventListener('touchend',function(){y0=null;},{passive:true});
  document.addEventListener('touchcancel',function(){y0=null;},{passive:true});
})();
;
(function(){
  function go(tab,anim){
    document.body.classList.remove('pop-open','nav-open');
    window.scrollTo({top:0,behavior:'instant'});
    if(window.__goTab)window.__goTab(tab);
    else{var b=document.querySelector('.nav-btn[data-tab="'+tab+'"]');if(b)b.click();}
    if(anim){
      var p=document.getElementById('pageAnalytics');
      if(p){p.classList.remove('from-left');void p.offsetWidth;p.classList.add('from-left');setTimeout(function(){p.classList.remove('from-left');},400);}
    }
  }
  var m=document.getElementById('menuAnalytics'),p=document.getElementById('profileBtn');
  if(m)m.addEventListener('click',function(){go('analytics',true);});
  if(p)p.addEventListener('click',function(){go('profile',false);});
})();
;
window.addEventListener('error',function(e){var d=document.getElementById('apxErr')||document.body.appendChild(Object.assign(document.createElement('div'),{id:'apxErr',style:'position:fixed;top:0;left:0;right:0;z-index:999;background:#7a1020;color:#fff;font:11px monospace;padding:4px 8px'}));d.textContent='JS: '+e.message+' @'+(e.filename||'').split('/').pop()+':'+e.lineno;});
try{(function(){
  var $=function(s,r){return (r||document).querySelector(s);}, $$=function(s,r){return Array.prototype.slice.call((r||document).querySelectorAll(s));};
  var HELP={};
  $$('#pageHelp b').forEach(function(b){var p=b.parentElement;if(!p||p.tagName!=='DIV')return;var title=b.textContent.replace(/\.$/,'').trim();var body=p.textContent.replace(b.textContent,'').trim();if(title&&body)HELP[title]=body;});
  function helpFor(start){var k=Object.keys(HELP).filter(function(x){return x.indexOf(start)===0;})[0];return k?{t:k,b:HELP[k]}:null;}
  var scrim=document.createElement('div');scrim.className='apx-pop-scrim';
  var pop=document.createElement('div');pop.className='apx-pop';pop.innerHTML='<h3 id="apxPopT"></h3><div class="opts" id="apxPopO"></div><p id="apxPopB"></p>';
  document.body.appendChild(scrim);document.body.appendChild(pop);
  function closePop(){document.body.classList.remove('pop-open');}
  scrim.addEventListener('click',closePop);
  function openPop(title,body,opts){
    $('#apxPopT').textContent=title;$('#apxPopB').textContent=body||'';
    var box=$('#apxPopO');box.innerHTML='';
    (opts||[]).forEach(function(o){var b=document.createElement('button');b.type='button';b.className='chip'+(o.active?' active':'');b.textContent=o.label;
      b.addEventListener('click',function(){closePop();setTimeout(o.fn,0);});box.appendChild(b);});
    document.body.classList.add('pop-open');
  }
  var MAP=[
    ['Вход при |Z|','Вход при |Z|'],
    ['Не входить при','Не входить при'],
    ['Окно Z','Окно Z'],
    ['Стоп-фильтр BTC','Стоп-фильтр BTC'],
    ['Фильтр «возврата','Фильтр «возврата'],
    ['Фильтр тренда BTC','Фильтр тренда'],
    ['Спред','Спред'],
    ['Риск и фиксация','Авто-риск'],
    ['Таймфреймы','Таймфреймы'],
    ['Минимальный ранг','Ранг'],
    ['Пульт исполнения','Авто / Ручной'],
    ['Алгоритм: Z-Score','Z-Score'],
    ['Бюджет риска','Бюджет'],
    ['Фильтры подтверждения','Ранг'],
    ['Дневной лимит потерь','Дневной лимит убытка'],
    ['Перенос стопа в безубыток','Частичная фиксация'],
    ['Частичный фикс','Частичная фиксация'],
    ['Уровень фикса','Частичная фиксация'],
    ['Калькулятор сделки','R:R']
  ];
  var EXTRA={'Стратегии и пресеты':['Стратегии и пресеты','Один тап переключает целую стратегию: таймфрейм, пороги Z, фильтры и мин. ранг. «Ядро 1h» — самая проверенная; «Эксперимент» — не проверено бэктестом.']};
  function addQ(el,title,body){
    if(!el||$('.qbtn',el))return;
    var q=document.createElement('button');q.type='button';q.className='qbtn';q.textContent='?';q.setAttribute('aria-label','Что это');
    q.addEventListener('click',function(e){e.preventDefault();e.stopPropagation();openPop(title,body);});
    el.appendChild(q);
  }
  function attachQ(){
    $$('.page label, .page .label, .page h2').forEach(function(el){
      if(el.closest('#pageHelp'))return;
      var txt=el.firstChild&&el.firstChild.nodeType===3?el.firstChild.textContent:el.textContent;txt=(txt||'').trim();
      for(var i=0;i<MAP.length;i++){if(txt.indexOf(MAP[i][0])===0||(MAP[i][0].length>10&&txt.indexOf(MAP[i][0])>=0)){var h=helpFor(MAP[i][1]);if(h)addQ(el,h.t,h.b);return;}}
      for(var k in EXTRA){if(txt.indexOf(k)===0){addQ(el,EXTRA[k][0],EXTRA[k][1]);return;}}
    });
  }
  attachQ();
  function pickFrom(title,helpKey,items){var h=helpFor(helpKey);openPop(title,h?h.b:'',items);}
  var mp=$('#modePill'),tp=$('#tfPill'),rp=$('#rrPill'),ap=$('#autoPill');
  if(mp)mp.addEventListener('click',function(){pickFrom('Режим торговли','PAPER / DEMO',$$('#segMode button').map(function(b){return{label:b.textContent.trim(),active:b.classList.contains('active'),fn:function(){b.click();}};}));});
  if(tp)tp.addEventListener('click',function(){pickFrom('Таймфреймы','Таймфреймы',$$('#tfChips .chip').map(function(b){return{label:b.textContent.trim(),active:b.classList.contains('active'),fn:function(){b.click();}};}));});
  if(rp)rp.addEventListener('click',function(){pickFrom('Цель R:R','R:R',$$('#rrChips .chip').map(function(b){return{label:b.textContent.trim(),active:b.classList.contains('active'),fn:function(){b.click();}};}));});
  if(ap)ap.addEventListener('click',function(){pickFrom('Вход по сигналу','Авто / Ручной',$$('#segAuto button').map(function(b){return{label:b.textContent.trim(),active:b.classList.contains('active'),fn:function(){b.click();}};}));});
  $$('[data-goto]').forEach(function(b){b.addEventListener('click',function(){var tab=b.getAttribute('data-goto');if(window.__goTab)window.__goTab(tab);});});
  var nl=$('#navList');
  function mark(){var a=$('.nav-btn.active',nl);document.body.setAttribute('data-tab',a?a.getAttribute('data-tab'):(window.__curTab||'terminal'));}
  new MutationObserver(mark).observe(nl,{attributes:true,subtree:true,attributeFilter:['class']});
  window.__markTab=function(tab){window.__curTab=tab;document.body.setAttribute('data-tab',tab);};
  window.__markTab('terminal');
})();}catch(e){console.error(e);}
