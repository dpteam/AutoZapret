// Запускаем ту же страницу, что в WebView2, без прав администратора и драйвера.
const fs = require('fs');
const path = require('path');
const {pathToFileURL} = require('url');
const {execFileSync} = require('child_process');
const chrome = process.env.CHROME_BIN || [
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  '/usr/bin/google-chrome', '/usr/bin/chromium'
].find(p => fs.existsSync(p));
if (!chrome) { console.log('[skip] нет Chrome/Edge'); process.exit(0); }

function run() {
  const el = id => document.getElementById(id);
  const deliver = data => window.receive({data});
  const sent = action => window.messages.filter(m => m.action === action);
  let n = 0;
  function assert(ok, label) { if (!ok) throw Error(label); n++; }
  try {
    const state = {type:'state', platform:'windows', protection:'off', engineReady:true,
      engineV1:true, engineV2:true, engineKind:'v1', engineVersion:'1.10.4', strategyId:'general',
      admin:true, portable:true, gameFilter:'off', cfProxy:true, proxyPort:1443, proxyEnabled:true};
    const items = [
      {id:'video',name:'Video',targets:['youtube'],profiles:2,custom:true,note:'Видео'},
      {id:'general',name:'General',targets:['general'],profiles:5,note:'Общий'},
      {id:'bad',name:'Other',converted:true,convertedOk:false,note:'Не поддерживается'}
    ];
    const list = {type:'strategies',items,engineKind:'v1',sections:[{id:'video',title:'YouTube',count:1,ids:['video']}]};
    deliver(state); deliver(list);
    const select = el('strategy-select');
    const search = el('strategy-search');
    const section = document.querySelector('#sections-list select');
    assert(select.value === 'general' && !el('power').disabled, 'первоначальный выбор');
    assert(!section.value && section.nextElementSibling.disabled, 'секция без выбора');
    assert(select.querySelector('[value=bad]').disabled, 'несовместимая стратегия');
    assert(el('proxy-state').textContent === 'выключен', 'сохранённый флаг прокси не означает запуск');
    assert(el('set-cf-proxy').getAttribute('aria-checked') === 'true', 'режим CfProxy');
    search.value = 'YOUTUBE'; search.dispatchEvent(new Event('input'));
    assert(select.value === 'general' && select.options.length === 2 && !sent('strategy.select').length, 'поиск меняет выбор');
    search.value = 'unknown'; search.dispatchEvent(new Event('input'));
    assert(select.disabled && select.value === 'general' && el('strategy-count').textContent === 'Нет совпадений', 'пустой поиск');
    search.value = ''; search.dispatchEvent(new Event('input'));
    section.value = 'video'; section.dispatchEvent(new Event('change'));
    deliver(state); section.nextElementSibling.click();
    assert(sent('strategy.select').length === 1 && sent('strategy.select')[0].id === 'video', 'выбор в секции потерян при обновлении');
    deliver({...state,strategyId:'video',protection:'on',activeStrategyId:'general',activeStrategy:'General',activeEngineKind:'v1'});
    assert(select.value === 'video' && !el('btn-delete-strategy').disabled && el('strategy-note').textContent.includes('Видео'), 'описание и кнопка удаления');
    assert(el('selection-status').textContent.includes('сохранён') && el('status-detail').textContent.includes('General'), 'активная стратегия');
    deliver({...state,selectionBusy:true});
    assert(el('power').disabled && el('set-engine').disabled && select.disabled, 'смена движка');
    deliver({...state,engineKind:'v2',strategyId:'v2.a'});
    deliver({...list,engineKind:'v2',items:[{id:'v2.a',name:'v2'}],sections:[]});
    deliver(list);
    assert(select.value === 'v2.a' && el('strategy-v1-toggle-row').style.display !== 'none', 'устаревший каталог');
    deliver({...list,engineKind:'v2',items:[],sections:[]});
    assert(!select.value && select.disabled && el('btn-copy-strategy').disabled && el('power').disabled, 'пустой каталог');
    deliver({...state,engineKind:'v2',strategyId:'missing',protection:'on',engineReady:false});
    assert(!el('power').disabled, 'невозможно остановить при недоступном движке');
    deliver({...state,serviceRunning:true});
    assert(el('power').disabled && el('status-dot').classList.contains('on'), 'управление службой');
    deliver(state); deliver(list);
    assert(!el('selection-status').textContent, 'устаревшая подсказка о перезапуске');
    el('proxy-state').click();
    assert(el('screen-proxy').classList.contains('active') && sent('proxy.state').length, 'переход к прокси');
    deliver({type:'proxy',error:'Ошибка порта'});
    deliver({type:'proxy',running:true,port:1443,configuredPort:1444});
    assert(el('proxy-address').textContent.endsWith(':1443') && el('proxy-port-note').textContent.includes('1444'), 'порт работающего прокси');
    assert(!el('proxy-status-line').classList.contains('diag-bad') && el('proxy-toggle').getAttribute('aria-checked') === 'true', 'статус после восстановления');
    el('btn-proxy-test').click();
    assert(el('btn-proxy-test').disabled && sent('proxy.test').length === 1, 'запуск теста');
    deliver({type:'error',action:'proxy-test',message:'Нет подключения'});
    assert(!el('btn-proxy-test').disabled && el('proxy-test-result').textContent.includes('Нет подключения'), 'ошибка теста');
    deliver({type:'proxy.test',steps:[{name:'<i>DC</i>',detail:'<b>resPQ</b>',ok:true}],advice:'<img>'});
    assert(!el('proxy-test-result').querySelector('i,b,img'), 'диагностика интерпретировала HTML');
    document.querySelector('[data-screen=settings]').click();
    el('btn-secret-show').click(); deliver({type:'proxy.secret',value:'demo'});
    assert(el('set-proxy-secret').textContent === 'demo', 'показ секрета');
    document.querySelector('[data-screen=home]').click(); deliver({type:'proxy.secret',value:'late'});
    assert(el('set-proxy-secret').textContent === '••••••••', 'секрет при уходе с экрана');
    deliver({...state,protection:'on',activeStrategy:'General',activeStrategyId:'general',activeEngineKind:'v1',uptimeSec:162,proxyRunning:true});
    assert(el('connection-card').scrollWidth <= el('connection-card').clientWidth, 'горизонтальное переполнение главной');
    assert(document.querySelector('.content').scrollWidth <= document.querySelector('.content').clientWidth, 'горизонтальная прокрутка главной');
    el('toast').classList.remove('visible');
    deliver({type:'net.speed',ok:true,downText:'4,8 МБ/с',upText:'182 КБ/с'});
    el('desktop-test').textContent = 'OK '+n;
  } catch (e) { el('desktop-test').textContent = 'FAIL '+e.message; }
}

const read = name => fs.readFileSync(path.join(__dirname,'../web',name),'utf8');
const stub = `window.messages=[]; window.chrome=window.chrome||{};window.chrome.webview={postMessage:m=>messages.push(m),addEventListener:(name,fn)=>window.receive=fn};`;
const html = read('ui.html').replace('/*{{THEME}}*/',()=>read('theme.css')).replace('{{VERSION}}','0.3.7')
  .replace('//{{APP}}',()=>stub+'\n'+read('app.js')+'\nwindow.onload='+run+';')
  .replace('</body>','<pre hidden id="desktop-test"></pre></body>');
const dir = fs.mkdtempSync(path.join(require('os').tmpdir(),'az-desktop-'));
try {
  const target = path.join(dir,'test.html');
  fs.writeFileSync(target,html);
  const flags = ['--headless=new','--no-first-run','--disable-gpu','--user-data-dir='+path.join(dir,'profile'),'--virtual-time-budget=500'];
  for (const size of ['820,620','1000,720']) {
    const args = flags.concat('--window-size='+size, '--dump-dom');
    if (process.argv.includes('--screenshots')) args.push('--screenshot='+path.resolve('artifacts','desktop-'+size+'.png'));
    const dom = execFileSync(chrome,args.concat(pathToFileURL(target).href),{encoding:'utf8',timeout:30000,maxBuffer:6*1024*1024,stdio:['ignore','pipe','pipe']});
    const result = dom.match(/<pre[^>]*id="desktop-test">([^<]*)<\/pre>/);
    if (!result || !result[1].startsWith('OK ')) throw Error(size+': '+(result && result[1] || 'нет результата'));
    console.log(size + ': ' + result[1]);
  }
} finally { fs.rmSync(dir,{recursive:true,force:true,maxRetries:3}); }
