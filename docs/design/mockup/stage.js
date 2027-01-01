'use strict';

// Mockup only: the desk around the window. It draws the window frames that the
// system draws in reality, the macOS menu bar, the pretend folder dialog and
// the switcher. The address keeps the choices:
//   index.html?os=mac&state=trouble&lang=en&theme=dark&view=settings&tab=updates
//   bare=1 hides the switcher, frozen=1 stops every timer, w= and h= set the size
(() => {
  const params = new URLSearchParams(location.search);
  const choice = (name, allowed, fallback) => (allowed.includes(params.get(name)) ? params.get(name) : fallback);
  const sizes = { min: [440, 420], usual: [680, 560], large: [1000, 720] };
  const states = window.HUB_MOCK.STATES.map(([id]) => id);
  const stage = {
    os: choice('os', ['win', 'mac'], 'win'), state: choice('state', states, 'updates'), lang: choice('lang', ['system', 'ru', 'en'], 'ru'),
    theme: choice('theme', ['system', 'light', 'dark'], 'system'), size: choice('size', Object.keys(sizes), 'usual'), notes: params.get('notes') === '1',
    bare: params.get('bare') === '1', frozen: params.get('frozen') === '1',
  };
  const $ = id => document.getElementById(id);
  const systemDark = matchMedia('(prefers-color-scheme: dark)');
  let app = null, abort = null, settings = {};

  // What each setting needs from the host. Shown by the switch in the panel.
  const NEEDS = {
    language: ['Нужно: хаб хранит настройку и отдаёт коды ошибок вместо русских фраз', 'Needed: the host stores it and returns error codes instead of Russian text'],
    theme: ['Нужно: хаб хранит настройку и красит заголовок окна', 'Needed: the host stores it and colours the title bar'],
    browser: ['Открывать Chrome и Edge хаб умеет. Нужно: хранить выбор, на Mac своё открытие', 'The host can open Chrome and Edge. Needed: store the choice, a way to open them on a Mac'],
    components: ['Нужно только хранить: видимость и порядок знает одно окно', 'Needed: storage only; nothing but the window knows visibility and order'],
    folders: ['Работает уже сейчас', 'Works today'],
    auto: ['Сейчас этим владеет каждое расширение. Нужно: хаб хранит выбор и передаёт его, расширения слушаются. До этого раздел показывать нельзя', 'Each extension owns this today. Needed: the host stores and sends the choice, extensions obey it. Until then the section must not be shown'],
    report: ['Нужно новое действие хаба', 'Needs a new host action'],
    logs: ['Журналы есть. Нужно разрешить их папку в «Открыть папку»', 'The logs exist. Needed: allow their folder in the open folder action'],
    releases: ['Нужно новое действие с одним постоянным адресом', 'Needs a new action with one fixed address'],
    remove: ['Есть как команда --uninstall. Нужно: вызов из окна и удаление файлов хаба', 'Exists as --uninstall. Needed: a call from the window and removal of the hub’s files'],
  };

  const dark = () => (settings.theme === 'system' || !settings.theme ? systemDark.matches : settings.theme === 'dark');

  function remember() {
    for (const name of ['os', 'state', 'lang', 'theme', 'size']) params.set(name, stage[name]);
    if (stage.notes) params.set('notes', '1'); else params.delete('notes');
    try { history.replaceState(null, '', '?' + params); } catch { /* a file opened from the disk may refuse */ }
  }

  // ---- the system folder dialog, as a list of typical answers ----

  function pickFolder(args) {
    const { os } = stage;
    const ru = app.language() === 'ru';
    const answers = args.purpose === 'install'
      ? (os === 'mac' ? [['/Users/user/Extensions', ''], ['/Users/user/Documents', ru ? 'хаб откажет' : 'the hub will refuse']] : [['D:\\Programs', ''], ['C:\\Program Files', ru ? 'хаб откажет' : 'the hub will refuse']])
      : [[window.HUB_MOCK.PATHS[os].own, ''], [os === 'mac' ? '/Users/user/Extensions' : 'C:\\Users\\user\\Downloads', ru ? 'там нет расширения' : 'no extension there']];
    const dialog = $('picker');
    return new Promise(resolve => {
      const done = result => { dialog.close(); resolve(result); };
      const cancel = () => resolve({ success: false, errorCode: 'CANCELLED' });
      dialog.replaceChildren(app.el('p', { class: 'picker-title' }, args.title),
        app.el('p', {}, ru ? 'Здесь откроется системное окно выбора папки. В макете выберите ответ:' : 'The system folder dialog opens here. In the mockup, pick an answer:'),
        ...answers.map(([path, hint]) => app.el('button', { type: 'button', onclick: () => done({ success: true, path }) }, path, hint && app.el('span', {}, hint))),
        app.el('button', { type: 'button', onclick: () => { dialog.close(); cancel(); } }, ru ? 'Отмена' : 'Cancel'));
      dialog.oncancel = cancel;
      dialog.showModal();
    });
  }

  // ---- macOS menu bar: on a Mac settings live here, not in the toolbar ----

  function menuBar() {
    const bar = $('menubar');
    const { t } = app;
    const edit = command => () => document.execCommand(command);
    const menus = [
      ['Extension Hub', [
        { label: t('mac.about'), run: () => app.openSettings('about') }, { label: t('action.check') + '…', hint: '⌘R', run: () => app.load(true) }, '-',
        { label: t('action.settings'), hint: '⌘,', run: () => app.openSettings() }, '-',
        { label: t('mac.hideApp'), hint: '⌘H', run() {} }, { label: t('mac.quit'), hint: '⌘Q', run() {} }]],
      [t('mac.file'), [{ label: t('action.updateAll'), disabled: app.updatable().length < 2, run: app.updateAll }, '-', { label: t('mac.closeWindow'), hint: '⌘W', run: () => app.closeSettings() }]],
      [t('mac.edit'), [{ label: t('mac.copy'), hint: '⌘C', run: edit('copy') }, { label: t('mac.selectAll'), hint: '⌘A', run: edit('selectAll') }]],
      [t('mac.view'), ['movielist', 'binder'].map(id => ({ label: t('set.components.show', { name: app.nameIn(id) }), keepIcon: true, iconName: (app.ui.settings.hidden || []).includes(id) ? null : 'check', run: () => toggleHidden(id) }))],
      [t('mac.window'), [{ label: t('mac.minimize'), hint: '⌘M', run() {} }]],
      [t('mac.help'), [{ label: t('about.releases'), run() {} }]],
    ];
    bar.replaceChildren(app.el('span', { class: 'apple' }), ...menus.map(([title, items], index) => {
      const open = event => {
        items.alignStart = true;
        $('menubar').querySelectorAll('button').forEach(node => node.classList.toggle('open', node === event.currentTarget));
        app.openMenu(items, event.currentTarget, null, $('desk'));
      };
      return app.el('button', { type: 'button', class: index === 0 ? 'strong' : '', onclick: open, onpointerenter: event => { if (app.ui.menu && bar.querySelector('.open') && !event.currentTarget.classList.contains('open')) open(event); } }, title);
    }));
  }
  function toggleHidden(id) {
    const hidden = app.ui.settings.hidden || [];
    app.ui.settings.hidden = hidden.includes(id) ? hidden.filter(item => item !== id) : [...hidden, id];
    app.render();
  }

  // ---- windows ----

  function paintTheme() {
    const theme = dark() ? 'dark' : 'light';
    document.documentElement.dataset.theme = theme;
    document.documentElement.style.colorScheme = theme;
  }

  function start() {
    abort?.abort();
    clearInterval(start.timer);
    abort = new AbortController();
    const mac = stage.os === 'mac';
    document.documentElement.dataset.os = stage.os;
    document.documentElement.classList.toggle('bare', stage.bare);
    const [width, height] = [Number(params.get('w')) || sizes[stage.size][0], Number(params.get('h')) || sizes[stage.size][1]];
    const frame = $('window');
    frame.style.width = width + 'px';
    frame.style.height = height + 'px';
    $('settings-window').hidden = true;
    const main = $('app'), settingsRoot = $('settings-app');
    main.replaceChildren(); settingsRoot.replaceChildren();
    settings = { language: stage.lang, theme: stage.theme };
    paintTheme();
    const host = window.HUB_MOCK.createHost({ os: stage.os, state: stage.state, settings, frozen: stage.frozen, pickFolder, changed: () => app.load(false) });
    app = window.HubApp.create({
      os: stage.os, host, main, settings: settingsRoot, signal: abort.signal, poll: 400,
      notes: () => stage.notes && ((key, language) => NEEDS[key][language === 'ru' ? 0 : 1]),
      onSettings: next => { settings = next; stage.lang = next.language; stage.theme = next.theme; paintTheme(); syncPanel(); remember(); },
      onRender: api => { $('settings-window').hidden = !mac || api.ui.view !== 'settings'; document.documentElement.lang = api.language(); if (mac) menuBar(); },
      onMenuClosed: () => $('menubar').querySelectorAll('.open').forEach(node => node.classList.remove('open')),
    });
    window.hubApp = app;
    app.ready.then(() => { if (params.get('view') === 'settings') { app.openSettings(params.get('tab') || 'general'); params.delete('view'); params.delete('tab'); } });
  }

  // ---- the switcher ----

  function syncPanel() {
    for (const input of document.querySelectorAll('#panel [data-choice]')) {
      const { choice: name } = input.dataset;
      if (input.type === 'radio') input.checked = input.value === stage[name];
      else if (input.type === 'checkbox') input.checked = stage[name];
      else input.value = stage[name];
    }
  }
  function buildPanel() {
    $('state').replaceChildren(...window.HUB_MOCK.STATES.map(([id, title]) => new Option(title, id)));
    $('panel').addEventListener('change', event => {
      const input = event.target, name = input.dataset.choice;
      if (!name) return;
      stage[name] = input.type === 'checkbox' ? input.checked : input.value;
      remember();
      if (name === 'notes') app.render();
      else if (name === 'lang' || name === 'theme') {
        app.ui.settings = { ...app.ui.settings, language: stage.lang, theme: stage.theme };
        settings = app.ui.settings;
        paintTheme(); app.render();
      } else start();
    });
    $('restart').addEventListener('click', start);
  }

  systemDark.addEventListener('change', paintTheme);
  $('settings-close').addEventListener('click', () => app.closeSettings());
  buildPanel(); syncPanel(); start();
})();
