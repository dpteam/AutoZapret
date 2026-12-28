// Проверка реальной разметки WebView с подставным Android-мостом, без устройства.
const fs = require('fs');
const path = require('path');
const {pathToFileURL} = require('url');
const {execFileSync} = require('child_process');
const chrome = process.env.CHROME_BIN || [
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  '/usr/bin/google-chrome', '/usr/bin/chromium'
].find(p => fs.existsSync(p));
if (!chrome) {
  console.log('[skip] нет Chrome/Edge, укажите CHROME_BIN для проверки Android TV');
  process.exit(0);
}
const assets = path.resolve(__dirname, '../android/AutoZapret.Android/Assets');
const tmp = fs.mkdtempSync(path.join(require('os').tmpdir(), 'autozapret-tv-'));

function test() {
  const el = id => document.getElementById(id);
  const active = () => document.activeElement;
  const key = key => active().dispatchEvent(new KeyboardEvent('keydown', {key, bubbles:true, cancelable:true}));
  const deliver = msg => window.azDeliver(JSON.stringify(msg));
  const ensure = (test, name) => { if (!test) throw Error(name); };
  const sent = action => window.messages.filter(m => m.action === action);
  try {
    ensure(sent('ready').length === 1, 'мост не запущен');
    deliver({type:'techniques', items:[{id:'youtube', name:'YouTube'}]});
    deliver({type:'apps',mode:'only',items:[{package:'other',label:'A'},
      {package:'ru.sberdevices.startube',label:'YouTube'}]});
    const state = {type:'state',appMode:'only',vpnScope:'только выбранные',technique:'youtube',requiresByeDpi:true};
    deliver(state);
    if (location.hash === '#tv') {
      ensure(active() === el('vpn') && getComputedStyle(active()).outlineStyle === 'solid', 'фокус при запуске');
      const panel = el('tv-panel');
      ensure(panel.scrollHeight <= panel.clientHeight + 1, `главный экран не помещается: ${innerWidth}x${innerHeight} ${panel.scrollHeight}/${panel.clientHeight}`);
      key('Enter');
      ensure(sent('vpn.toggle').length === 1 && sent('vpn.toggle')[0].enabled, 'запуск VPN');
      key('ArrowDown'); key('Enter');
      ensure(active() === el('technique'), 'техника');
      key('ArrowDown');
      ensure(active() === el('zapret'), 'заблокированный движок');
      key('ArrowLeft'); key('ArrowDown'); key('ArrowRight');
      ensure(active() === el('app-mode'), 'список приложений');
      key('ArrowDown'); key('Enter');
      ensure(sent('apps.toggle').length === 1 && sent('apps.toggle')[0].package === 'ru.sberdevices.startube', 'выбор StarTube');
      ensure(!sent('settings.set').length, 'обнаружение StarTube не должно менять порт');
      const item = active();
      deliver({...state, vpn:true, running:true, activeEngine:'ByeDPI', restartRequired:true});
      ensure(item === active() && item.checked, 'фокус после обновления счётчиков');
      key('ArrowLeft'); key('ArrowDown'); key('Enter'); key('Enter');
      const settings = sent('settings.set');
      ensure(settings.length === 1 && settings[0].port === 11081 && Object.keys(settings[0]).length === 2, 'выбор порта Salute TV');
      deliver({type:'apps',mode:'only',items:[{package:'com.google.android.youtube.tv',label:'YouTube'}]});
      ensure(el('tv-startube-port').hidden, 'нет кнопки Salute TV на обычном ТВ');
      ensure(window.azTvBack() && window.azTvBack() && active() === el('vpn'), 'возврат в подключение');
      key('Enter');
      ensure(sent('vpn.toggle').length === 2 && !sent('vpn.toggle')[1].enabled, 'остановка VPN');
      ensure(window.azTvBack() && !window.azTvBack(), 'выход');
    } else {
      ensure(!document.querySelector('nav') && !window.azTvBack && el('power').offsetWidth, 'изменён экран телефона');

      // Галочки техник для автоподбора и настройки Telegram-прокси.
      deliver({type:'tune-state', auto:true, current:'wifi', networks:[], candidates:[
        {id:'off', name:'без обхода', group:'off', groupTitle:'Без обхода'},
        {id:'split1', name:'Разрез 1', group:'split', groupTitle:'Разрез'},
        {id:'fake8:8', name:'фейк TTL 8', group:'fake', groupTitle:'Фейк (TTL)'}
      ]});
      ensure(document.querySelectorAll('#tune-groups input[data-tune-item]').length === 3, 'галочки техник');
      const tuneSplit = document.querySelector('#tune-groups input[data-tune-group="split"]');
      tuneSplit.checked = false;
      tuneSplit.dispatchEvent(new Event('change', {bubbles:true}));
      ensure(el('tune-selected').textContent.includes('2 из 3'), 'снятие категории техник');
      el('tune-run').click();
      const tuneMsg = sent('tune.run').at(-1);
      ensure(tuneMsg && Array.isArray(tuneMsg.ids) && tuneMsg.ids.length === 2 &&
             tuneMsg.ids.indexOf('split1') < 0, 'выбор техник уходит списком');
      deliver({type:'tune', ok:false, cancelled:false, detail:'ok', rows:[]});

      deliver({type:'tgproxy', running:false, configuredHost:'0.0.0.0', configuredPort:1443,
               relay:'', cfProxy:true});
      ensure(el('tg-host').value === '0.0.0.0' && el('tg-port').value === '1443', 'адрес и порт прокси');
      ensure(el('tg-host-warn').style.display !== 'none', 'предупреждение про сеть');
      el('tg-free-port').click();
      ensure(sent('tgproxy.freePort').length === 1 && sent('tgproxy.freePort')[0].host === '0.0.0.0',
             'поиск свободного порта');
      deliver({type:'tgproxy.freePort.result', ok:true, port:1444, host:'0.0.0.0'});
      ensure(el('tg-port').value === '1444', 'порт из подбора применён');
      el('tg-secret').value = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
      el('tg-secret-apply').click();
      ensure(sent('tgproxy.secret.set').length === 1 &&
             sent('tgproxy.secret.set')[0].value === 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'ручной секрет');
      deliver({type:'tgproxy.secret.set.result', ok:true});
      ensure(el('tg-secret').value === '', 'поле секрета очищено');
    }
    parent.postMessage('OK','*');
  } catch (error) { parent.postMessage(error.message,'*'); }
}

try {
  for (const name of ['tv.js','tv.css']) fs.copyFileSync(path.join(assets,name),path.join(tmp,name));
  const html = fs.readFileSync(path.join(assets,'mobile.html'),'utf8')
    .replace('<head>', '<head><script>window.messages=[];window.Android={post:s=>messages.push(JSON.parse(s))};</script>')
    .replace('</body>', `<script>window.onload=${test};</script></body>`);
  const file = path.join(tmp,'index.html');
  fs.writeFileSync(file,html);
  for (const size of ['960,540','1280,720','412,915']) {
    // Размер окна Chrome включает рамку, WebView телевизора занимает весь экран.
    const [width,height] = size.split(',');
    const url = pathToFileURL(file).href + (size === '412,915' ? '' : '#tv');
    const frame = path.join(tmp,'frame.html');
    fs.writeFileSync(frame, `<iframe style="border:0" width="${width}" height="${height}" src="${url}"></iframe><pre id="result"></pre><script>window.onmessage=e=>document.getElementById('result').textContent=e.data;</script>`);
    const out = execFileSync(chrome, ['--headless=new','--disable-gpu','--no-first-run',
      '--user-data-dir='+path.join(tmp,'profile'), '--window-size=1500,1100', '--dump-dom','--virtual-time-budget=500',pathToFileURL(frame).href],
      {encoding:'utf8',maxBuffer:4*1024*1024,timeout:30000,stdio:['ignore','pipe','pipe']});
    const result = out.match(/<pre[^>]*id="result">([^<]*)<\/pre>/);
    if (!result || result[1] !== 'OK') throw Error(size+': '+(result && result[1] || 'страница не загрузилась'));
    console.log(size + ' OK');
  }
} finally { fs.rmSync(tmp,{recursive:true,force:true,maxRetries:3}); }
