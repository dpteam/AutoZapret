// Только для Android TV. Используем те же поля и обработчики, что на телефоне.
window.setupTv = function (send) {
  'use strict';
  const el = id => document.getElementById(id);
  const wrap = document.querySelector('.wrap');
  const card = id => el(id).closest('.card');
  const make = (tag, parent, text) => {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    parent.appendChild(node);
    return node;
  };
  document.documentElement.classList.add('tv');
  const nav = make('nav', wrap);
  nav.appendChild(wrap.querySelector('h1'));
  const main = make('main', wrap);
  const title = make('h2', main);
  const panel = make('div', main);
  panel.id = 'tv-panel';
  make('footer', wrap, '↑ ↓   Перемещение         OK   Выбор         ←   Меню         Назад   Возврат');

  const home = card('vpn');
  home.id = 'tv-home';
  const proxy = make('div', panel);
  proxy.className = 'card';
  const port = el('port').closest('.row');
  port.querySelector('.hint').textContent = 'Локальный адрес: 127.0.0.1';
  const starTube = 'ru.sberdevices.startube';
  const starPort = make('button', proxy, 'Использовать порт 11081 для YouTube');
  starPort.id = 'tv-startube-port';
  starPort.hidden = true;
  const starNote = make('div', proxy);
  starNote.className = 'hint';
  starPort.onclick = () => send('settings.set', {port:11081});
  proxy.appendChild(port);
  proxy.appendChild(el('power'));
  el('app-mode').options[0].textContent = 'Все приложения';
  el('network-mode').previousElementSibling.querySelector('.hint').textContent =
    'Для подключения по кабелю оставьте «Автоматически».';
  const status = make('div', home);
  status.id = 'tv-status';
  home.insertBefore(status, el('vpn'));
  const setup = make('button', home, 'Выбрать технику');
  const apps = make('button', home, 'Выбрать приложения');
  const appHint = make('div', card('app-mode'));
  appHint.className = 'hint';
  card('app-mode').insertBefore(appHint, el('apps'));
  const groups = [
    ['Подключение', home],
    ['Техника', card('technique'), card('tune-run')],
    ['Приложения', card('app-mode')],
    ['Прокси', proxy, card('tg-run')],
    ['Диагностика', card('env-run'), card('check-run'), card('diag-host'), card('emg-run')],
    ['Журнал', card('log'), card('bundle')]
  ];
  let current = 0;
  let hasStarTube = false;
  const tabs = groups.map(([label, ...cards], index) => {
    const tab = make('button', nav, label);
    const section = make('section', panel);
    cards.forEach(node => section.appendChild(node));
    tab.onclick = () => show(index, true);
    return {tab, section};
  });
  function focus(node) {
    if (!node) return;
    node.focus({preventScroll:true});
    const label = node.closest('label') || node;
    label.scrollIntoView({block:'nearest', inline:'nearest'});
  }
  function controls() {
    return Array.from(tabs[current].section.querySelectorAll('button,input,select,[tabindex="0"]'))
      .filter(node => !node.disabled && node.getClientRects().length);
  }
  function show(index, enter) {
    current = index;
    tabs.forEach(({tab, section}, i) => {
      section.hidden = index !== i;
      tab.setAttribute('aria-current', index === i ? 'page' : 'false');
    });
    title.textContent = groups[index][0];
    panel.scrollTop = 0;
    focus(enter ? controls()[0] : tabs[index].tab);
  }
  setup.onclick = () => show(1, true);
  apps.onclick = () => show(2, true);
  ['log','diag-out','tune-rows','check-list','env-list'].forEach(id => el(id).tabIndex = 0);
  window.azTvBack = function () {
    if (!nav.contains(document.activeElement)) focus(tabs[current].tab);
    else if (current !== 0) show(0, true);
    else return false;
    return true;
  };
  document.addEventListener('keydown', event => {
    const node = document.activeElement;
    const key = event.key;
    const inMenu = nav.contains(node);
    if (key === 'Enter' || key === 'Select') {
      // Поле ввода и системный список открываются штатным нажатием OK.
      if (node.matches('button,input[type=checkbox]')) {
        event.preventDefault();
        if (!event.repeat) node.click();
      }
      return;
    }
    if (!['ArrowLeft','ArrowRight','ArrowUp','ArrowDown'].includes(key)) return;
    const horizontal = key === 'ArrowLeft' || key === 'ArrowRight';
    if (horizontal && node.matches('input[type=text],input[type=number]')) return;
    event.preventDefault();
    const step = key === 'ArrowUp' || key === 'ArrowLeft' ? -1 : 1;
    if (inMenu) {
      if (key === 'ArrowRight') focus(controls()[0]);
      else if (!horizontal && tabs[current + step]) show(current + step, false);
      return;
    }
    const list = controls();
    const index = list.indexOf(node);
    if (index < 0) { focus(list[0] || tabs[current].tab); return; }
    if (horizontal) {
      const next = list[index + step];
      if (next && Math.abs(next.getBoundingClientRect().top - node.getBoundingClientRect().top) < 5) focus(next);
      else if (step < 0) focus(tabs[current].tab);
      return;
    }
    if (node.tabIndex === 0 && node.hasAttribute('tabindex') && node.scrollHeight > node.clientHeight + 1) {
      const before = node.scrollTop;
      node.scrollTop += step * Math.max(40, node.clientHeight * 0.65);
      if (before !== node.scrollTop) return;
    }
    if (list[index + step]) focus(list[index + step]);
    else panel.scrollTop += step * panel.clientHeight * 0.7;
  });
  show(0, true);
  return {
    sortApps(items) {
      hasStarTube = items.some(item => item.package === starTube);
      starPort.hidden = !hasStarTube;
      const priority = item => ['com.google.android.youtube.tv',starTube,
        'com.google.android.youtube'].includes(item.package) ? 0 : 1;
      items.sort((a,b) => priority(a) - priority(b));
    },
    update(state) {
      if (hasStarTube) {
        const selected = state.port === 11081;
        starPort.textContent = selected ? 'Для YouTube выбран порт 11081' : 'Использовать порт 11081 для YouTube';
        starPort.setAttribute('aria-pressed', String(selected));
        starNote.textContent = 'Встроенный YouTube на Salute TV может обращаться к локальному SOCKS5. ' +
          (state.restartRequired ? 'Перезапустите подключение для применения настроек.' : 'Порт можно изменить вручную ниже.');
        appHint.textContent = selected ? 'YouTube на Salute TV · порт SOCKS5: 11081' :
          'Если YouTube сообщает об ошибке сети, откройте «Прокси» и выберите порт 11081.';
      }
      status.textContent = state.vpn ? 'VPN включён' : state.running ? 'Работает SOCKS5' : 'VPN выключен';
      status.classList.toggle('ok', !!state.vpn);
      el('vpn').textContent = (state.vpn ? 'Выключить VPN' : 'Включить VPN') + '  ·  ' + state.vpnScope;
      el('power').hidden = !!state.vpn;
      if (!state.running && !state.vpn && !state.startProblem)
        el('active-technique').textContent = state.technique !== 'youtube' ?
          'Для YouTube выберите технику «YouTube · видео и лента» и укажите приложение для просмотра.' :
          hasStarTube && state.port !== 11081 ? 'Salute TV: для встроенного YouTube выберите порт 11081 в разделе «Прокси».' :
          'Проверьте список приложений и включите VPN. При первом запуске подтвердите подключение.';
      const choice = state.zapretPreset ? el('zapret') : el('technique');
      const option = Array.from(choice.options).find(o => o.value === (state.zapretPreset || state.technique));
      if (option) setup.textContent = 'Техника: ' + option.textContent;
      apps.textContent = 'Приложения: ' + (state.appMode === 'only' ? 'только выбранные' :
        state.appMode === 'except' ? 'кроме выбранных' : 'все');
    }
  };
};
