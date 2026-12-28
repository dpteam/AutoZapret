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
    const app = el('btn-upd-app-check'), engine = el('btn-upd-engine-check');
    const install = el('btn-upd-app-install'), engineInstall = el('btn-upd-engine-install');
    const channel = el('set-update-channel'), download = el('btn-engine-download');
    const progress = el('upd-progress');
    const available = target => deliver({type:'upd.state',target,ok:true,hasUpdate:true,message:'2.0'});
    assert(install.disabled && engineInstall.disabled, 'установка до проверки');
    engine.click(); app.click(); download.click();
    assert(engine.textContent === 'Проверяю…' && app.disabled && channel.disabled && download.disabled &&
      !sent('upd.app.check').length && !sent('engine.download').length, 'параллельная проверка');
    deliver({type:'error',action:'upd-app',message:'чужая ошибка'});
    assert(engine.disabled, 'чужая ошибка сняла блокировку');
    deliver({type:'error',action:'upd-engine',message:'нет ответа'});
    assert(!engine.disabled && engine.textContent === 'Проверить' && el('upd-engine-state').textContent === 'нет ответа', 'ошибка проверки движка');
    engine.click(); available('engine');
    assert(!engineInstall.disabled && !engineInstall.style.display, 'обновление движка доступно');
    engineInstall.click(); engineInstall.click();
    deliver({type:'upd.progress',target:'app',done:true,ok:true,line:'чужой ответ'});
    assert(engineInstall.disabled && engineInstall.textContent === 'Обновляю…' && sent('upd.engine.install').length === 1 && app.disabled, 'повтор установки');
    deliver({type:'error',action:'upd-install',message:'файл занят'});
    assert(!engineInstall.disabled && progress.textContent === 'файл занят', 'ошибка установки движка');
    engineInstall.click();
    deliver({type:'upd.progress',line:'50%',done:false,ok:false});
    assert(progress.textContent === '50%' && !progress.classList.contains('diag-bad') && engine.disabled, 'промежуточный прогресс');
    deliver({type:'upd.progress',line:'готово',done:true,ok:true});
    assert(!engine.disabled && engineInstall.disabled && engineInstall.style.display === 'none', 'завершение без target');
    app.click(); available('engine');
    assert(app.disabled && el('upd-engine-state').textContent === 'готово', 'опоздавший ответ по движку');
    available('app');
    engine.click(); available('engine');
    channel.value = 'beta'; channel.dispatchEvent(new Event('change'));
    available('app');
    assert(install.disabled && install.style.display === 'none' && !engineInstall.disabled &&
      sent('settings.set').some(m => m.updateChannel === 'beta'), 'старый результат при смене канала');
    app.click(); deliver({...state,updateChannel:'stable'}); available('app');
    assert(!app.disabled && install.disabled && !channel.disabled, 'смена канала во время проверки');
    app.click(); deliver({type:'upd.state',target:'app',ok:false,hasUpdate:true,message:'ошибка'});
    assert(install.disabled && !app.disabled, 'ошибочная проверка разрешила установку');
    app.click(); deliver({type:'error',action:'upd-app',message:'ошибка проверки'});
    assert(!app.disabled && el('upd-app-state').textContent === 'ошибка проверки', 'исключение проверки приложения');
    app.click(); available('app');
    window.confirm = () => false; install.click();
    assert(!sent('upd.app.install').length && !install.disabled, 'отмена подтверждения');
    window.confirm = () => true; install.click();
    deliver({type:'error',action:'upd-app-install',message:'диск заполнен'});
    assert(!install.disabled && !engine.disabled && install.textContent === 'Обновить', 'исключение установки приложения');
    install.click(); deliver({type:'upd.progress',target:'app',line:'сбой',done:true,ok:false});
    assert(!install.disabled && progress.classList.contains('diag-bad'), 'повтор после ошибки установки');
    install.click(); deliver({type:'upd.progress',target:'app',line:'готово',done:true,ok:true});
    assert(install.disabled && !app.disabled && !channel.disabled && progress.classList.contains('diag-ok'), 'установка приложения');
    const realTimer = window.setTimeout;
    let expire;
    window.setTimeout = (fn, ms) => ms >= 60000 ? (expire = fn, 0) : realTimer(fn, ms);
    app.click(); expire(); available('app');
    assert(!app.disabled && install.disabled && el('upd-app-state').textContent.includes('истекло'), 'таймаут проверки');
    const staleId = sent('upd.app.check').at(-1).requestId;
    app.click();
    deliver({type:'upd.state',requestId:staleId,target:'app',ok:true,hasUpdate:true});
    assert(app.disabled && install.disabled, 'просроченный ответ принят при повторной проверке');
    deliver({type:'upd.state',requestId:sent('upd.app.check').at(-1).requestId,target:'app',ok:true,hasUpdate:false});
    engineInstall.click(); expire();
    assert(!engine.disabled && engineInstall.disabled && !channel.disabled && progress.textContent.includes('истекло'), 'таймаут установки');
    window.setTimeout = realTimer;
    download.click();
    assert(app.disabled && engine.disabled && download.disabled, 'скачивание одновременно с обновлением');
    deliver({type:'error',action:'engine-download',message:'ошибка скачивания'});
    assert(!app.disabled && !engine.disabled && !download.disabled, 'ошибка скачивания');
    el('btn-secret-show').click(); deliver({type:'proxy.secret',value:'demo'});
    assert(el('set-proxy-secret').value === 'demo' && el('set-proxy-secret').type === 'text', 'показ секрета');
    document.querySelector('[data-screen=home]').click(); deliver({type:'proxy.secret',value:'late'});
    assert(el('set-proxy-secret').value === '' && el('set-proxy-secret').type === 'password', 'секрет при уходе с экрана');

    // ручной ключ и свободный порт для Telegram-прокси
    el('set-proxy-secret').value = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
    el('btn-secret-apply').click();
    assert(sent('secret.set').length === 1 && sent('secret.set')[0].value === 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'ручной секрет');
    deliver({type:'proxy.secretResult',ok:true,value:'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'});
    assert(el('set-proxy-secret').value === '', 'поле секрета очищено после сохранения');
    el('btn-proxy-free-port').click();
    assert(sent('proxy.freePort').length === 1, 'поиск свободного порта');
    deliver({type:'proxy.freePortResult',ok:true,port:1444,host:'127.0.0.1'});
    assert(el('set-proxy-port').value === '1444', 'порт применён');
    const hostField = el('set-proxy-host');
    hostField.value = '0.0.0.0'; hostField.dispatchEvent(new Event('input'));
    assert(el('proxy-host-warn').style.display !== 'none', 'предупреждение о доступности из сети');
    hostField.value = '127.0.0.1'; hostField.dispatchEvent(new Event('input'));
    assert(el('proxy-host-warn').style.display === 'none', 'предупреждение скрыто для localhost');

    // первый запуск: подсказка и переходы к hosts
    deliver({type:'onboarding',show:true});
    assert(el('onboarding-card').style.display !== 'none', 'подсказка первого запуска');
    el('btn-onboarding-done').click();
    assert(sent('onboarding.done').length === 1 && el('onboarding-card').style.display === 'none', 'скрытие подсказки');
    el('btn-goto-hosts').click();
    assert(el('screen-fixes').classList.contains('active'), 'переход к hosts');

    // редактор hosts: применение набора помечает несохранённые изменения
    deliver({type:'hosts.raw',ok:true,text:'127.0.0.1 localhost',summary:''});
    assert(el('hosts-raw-dirty').style.display === 'none', 'чистый редактор hosts');
    deliver({type:'hosts.edited',text:'127.0.0.1 localhost\n1.2.3.4 example.com',summary:'добавлено 1'});
    assert(el('hosts-raw-dirty').style.display !== 'none' &&
           el('btn-hosts-raw-save').classList.contains('pulse'), 'несохранённые изменения hosts');

    // HTTP-прокси: одна кнопка включает и прописывает
    el('btn-http-proxy-quick').click();
    const quick = sent('httpproxy.toggle').at(-1);
    assert(quick && quick.enabled === true && quick.applyEnv === true, 'включение HTTP-прокси одной кнопкой');
    deliver({type:'httpproxy.result',ok:true,message:'включено'});

    // выбор стратегий для перебора галочками: категория, подкатегория, список id
    deliver({type:'diag.targets',engine:'v1',strategies:3,customStrategies:0,own:false,count:4,usable:4,
      items:[
        {id:'flowseal.general',name:'general',targets:['youtube','discord','games'],group:'flowseal',custom:false},
        {id:'stressozz.Yv01',name:'Yv01',targets:['youtube'],group:'stressozz',custom:false},
        {id:'youtube.quic-fake',name:'YouTube QUIC (fake)',targets:['youtube'],group:'youtube',custom:false}
      ]});
    assert(el('diag-test-groups').querySelectorAll('input[data-strategy]').length === 3, 'галочки стратегий');
    assert(el('diag-test-selected-hint').textContent.includes('3 из 3'), 'выбрано всё');
    const groupCheck = el('diag-test-groups').querySelector('input[data-group="stressozz"]');
    groupCheck.checked = false;
    groupCheck.dispatchEvent(new Event('change', {bubbles:true}));
    assert(el('diag-test-selected-hint').textContent.includes('2 из 3'), 'снятие категории');
    el('btn-diag-test').click();
    const testMsg = sent('diag.test').at(-1);
    assert(testMsg && Array.isArray(testMsg.ids) && testMsg.ids.length === 2 && testMsg.ids.indexOf('stressozz.Yv01') < 0, 'выбор галочек уходит списком');
    deliver({type:'diag.test',items:[],summary:'ok',cancelled:false});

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
  const flags = ['--headless=new','--no-first-run','--disable-gpu','--disable-background-networking','--disable-component-update',
    '--disable-sync','--host-resolver-rules=MAP * ~NOTFOUND','--user-data-dir='+path.join(dir,'profile'),'--virtual-time-budget=500'];
  for (const size of ['820,620','1000,720']) {
    const args = flags.concat('--window-size='+size, '--dump-dom');
    if (process.argv.includes('--screenshots')) args.push('--screenshot='+path.resolve('artifacts','desktop-'+size+'.png'));
    const dom = execFileSync(chrome,args.concat(pathToFileURL(target).href),{encoding:'utf8',timeout:30000,maxBuffer:6*1024*1024,stdio:['ignore','pipe','pipe']});
    const result = dom.match(/<pre[^>]*id="desktop-test">([^<]*)<\/pre>/);
    if (!result || !result[1].startsWith('OK ')) throw Error(size+': '+(result && result[1] || 'нет результата'));
    console.log(size + ': ' + result[1]);
  }
} finally { fs.rmSync(dir,{recursive:true,force:true,maxRetries:3}); }
