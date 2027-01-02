'use strict';

// The page of the hub window, one for both systems. It knows nothing about
// files or addresses: it asks the host for the state and sends it the user's
// choices. The platform changes the stylesheet, a few texts (key@mac), the
// order of dialog buttons and where settings open; everything else is shared.
//
//   HubApp.create({ os, host, main, settings })
//     host.call(action, args) -> Promise<result>      as in HubWindow.RunAction
//     main      the element of the main window
//     settings  the element of the settings window (macOS); on Windows the
//               settings are a page inside the main window
(() => {
  const TEXTS = window.HUB_TEXTS, ICONS = window.HUB_ICONS, MARKS = window.HUB_MARKS;
  const RUNNING = ['queued', 'downloading', 'replacing', 'installing', 'verifying'];
  const TABS = ['general', 'components', 'folders', 'updates', 'about'];
  const TAB_ICONS = { general: 'settings', components: 'list', folders: 'folder', updates: 'refresh', about: 'info' };
  const DEFAULTS = { language: 'system', theme: 'system', browser: 'chrome', order: ['movielist', 'player', 'binder'], hidden: [], autoUpdate: {} };

  // How a finished operation is read. The files are in the folder but the browser
  // never ran them; the operation left nothing to do; anything else failed.
  const NOT_STARTED = ['CONFIRMATION_EXPIRED', 'CONFIRMATION_ABANDONED', 'RELOAD_VERSION_MISMATCH'];
  const CLOSED = ['RECOVERY_DISMISSED', 'SETUP_PATH_CHANGED', 'RECOVERED_AFTER_INTERRUPTION', 'SUITE_MANUAL_REPAIR_CONFIRMED'];

  const isRunning = operation => Boolean(operation && RUNNING.includes(operation.status));

  function compareVersions(first, second) {
    const a = String(first).split('.').map(Number), b = String(second).split('.').map(Number);
    for (let i = 0; i < 4; i++) if ((a[i] || 0) !== (b[i] || 0)) return (a[i] || 0) - (b[i] || 0);
    return 0;
  }

  function el(tag, attributes, ...children) {
    const node = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes || {})) {
      if (value === null || value === undefined || value === false) continue;
      if (name === 'class') node.className = value;
      else if (name.startsWith('on')) node.addEventListener(name.slice(2), value);
      else node.setAttribute(name, value === true ? '' : value);
    }
    for (const child of children.flat(3)) {
      if (child === null || child === undefined || child === false || child === '') continue;
      node.append(child instanceof Node ? child : document.createTextNode(String(child)));
    }
    return node;
  }

  function svg(markup, className, size) {
    const node = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    node.setAttribute('viewBox', `0 0 ${size} ${size}`);
    node.setAttribute('class', className);
    node.setAttribute('aria-hidden', 'true');
    node.innerHTML = markup;
    return node;
  }
  const icon = (name, extra) => svg(ICONS[name], 'icon' + (extra ? ' ' + extra : ''), 16);
  const mark = id => el('span', { class: 'mark', 'data-mark': id }, svg(MARKS[id], 'mark-art', 32));

  function create(options) {
    const { os, host, main } = options;
    const mac = os === 'mac';
    const ui = {
      status: null, settings: { ...DEFAULTS }, checking: false, checkedAt: null, environment: {},
      expanded: new Set(), autoExpanded: new Set(), hiddenOpen: false, queue: [],
      view: 'main', tab: 'general', dialog: null, menu: null, toast: null, fresh: null,
    };

    // ---- texts ----

    const language = () => {
      if (ui.settings.language !== 'system') return ui.settings.language;
      return (options.systemLanguage || navigator.language || 'ru').toLowerCase().startsWith('ru') ? 'ru' : 'en';
    };
    const has = key => Object.prototype.hasOwnProperty.call(TEXTS, key);
    function t(key, values) {
      const entry = (mac && TEXTS[key + '@mac']) || TEXTS[key];
      if (!entry) return key;
      return entry[language() === 'ru' ? 0 : 1].replace(/\{(\w+)\}/g, (_, name) => (values && values[name] !== undefined && values[name] !== null ? values[name] : ''));
    }
    // A component's name as a title, inside a sentence, and with the name people knew before.
    const nameOf = id => t('name.' + id);
    const nameIn = id => t(has(`name.${id}.in`) ? `name.${id}.in` : 'name.' + id);
    const formerOf = id => (has(`name.${id}.former`) ? t(`name.${id}.former`) : null);
    const nameFull = id => nameIn(id) + (formerOf(id) ? ` (${t('name.former', { former: formerOf(id) })})` : '');
    const browserName = () => (ui.settings.browser === 'edge' ? 'Microsoft Edge' : 'Google Chrome');
    const time = date => new Intl.DateTimeFormat(language(), { hour: 'numeric', minute: '2-digit' }).format(date);
    function reason(code, values) {
      // The host names a component by its id; the page knows what it is called.
      if (values && values.productId) values = { ...values, name: nameIn(values.productId) };
      if (/^HTTP_\d+$/.test(code || '')) return t('error.HTTP', { code: code.slice(5) });
      return has('error.' + code) ? t('error.' + code, values) : t('error.unknown', { code: code || '?' });
    }
    // A refusal on its own is a sentence, whatever case its text starts with.
    const sentence = text => (text.charAt(0).toUpperCase() + text.slice(1)).replace(/([^.!?])$/, '$1.');

    // ---- the state of a component: what a row, its details and the head show ----

    // tone: ok, quiet, info, busy, warn, bad. problem counts in the head.
    function describe(id) {
      const model = { id, name: nameOf(id), version: null, tone: 'ok', icon: 'check', line: '', action: null, notes: [], busy: false, progress: null, problem: false, update: false, installed: true };
      return id === 'hub' ? describeHub(model) : id === 'player' ? describePlayer(model) : describeProduct(model);
    }

    const act = (label, run, extra) => ({ label, run, ...extra });
    const note = (tone, text, actions) => ({ tone, text, actions: actions || [] });

    function describeProduct(model) {
      const id = model.id;
      const product = model.product = ui.status.products.find(item => item.id === id);
      const operation = product.operation;
      const openExtensions = act(t('action.openExtensions'), () => run('openExtensionsPage', { browser: ui.settings.browser }));
      const update = act(t('action.update'), () => run('updateProduct', { productId: id }));
      const set = (tone, iconName, line, action, extra) => Object.assign(model, { tone, icon: iconName, line, action }, extra);
      model.version = product.installedVersion;
      model.update = product.updateAvailable;
      model.rollback = product.canRollback ? product.rollbackVersion : null;

      if (isRunning(operation)) {
        return set('busy', 'refresh', operation.status === 'replacing' ? t('state.replacing') : t('state.downloading', { version: operation.version }), null, { busy: true, update: false, installed: Boolean(product.installedVersion) });
      }
      if (!product.connected) {
        if (product.foreignState) model.notes.push(note('warn', t('note.foreign')));
        return set('quiet', null, product.latestVersion ? t('state.absent') : t('state.absent.offline'), act(t('action.install'), () => openInstall(id)), { installed: false });
      }

      // Everything that is wrong goes into the notes; the first one is the row's line.
      const states = [];
      const push = (order, tone, iconName, line, action, text, actions, extra) => states.push({ order, tone, iconName, line, action, text, actions, extra: extra || {} });
      if (operation && operation.status === 'recovery_required') {
        if (operation.manual) {
          push(0, 'bad', 'error', t('state.recovery.manual'), act(t('action.choose'), () => toggle(id, true), { opens: true }), t('note.recovery.manual'), [
            act(t('note.recovery.restore'), () => run('resolveRecovery', { productId: id, restore: true }, t('done.recovered')), { primary: true }),
            act(t('note.recovery.keep'), () => run('resolveRecovery', { productId: id, restore: false }, t('done.kept')))], { open: true });
        } else {
          const recover = act(t('action.recover'), () => run('resolveRecovery', { productId: id, restore: true }, t('done.recovered')));
          push(0, 'bad', 'error', t('state.recovery.auto'), recover, t('note.recovery.auto'));
        }
      }
      if (!product.configured) {
        const reinstall = act(t('action.reinstall'), () => run('installProduct', { productId: id, folder: product.path }));
        push(1, 'bad', 'error', t('state.folder'), reinstall, t('note.folder', { name: nameIn(id) }), [act(t('folder.change'), () => changeFolder(id))]);
      }
      if (product.configured && !product.registered) {
        push(2, 'bad', 'error', t('state.unregistered'), act(t('action.reconnect'), () => run('connectFolder', { productId: id, folder: product.path }, t('done.connected'))), t('note.unregistered'));
      }
      if (product.requiredHubVersion) {
        push(3, 'warn', 'warning', t('state.hubRequired', { version: product.latestVersion, hub: product.requiredHubVersion }),
          act(t('action.updateHub'), () => run('updateHub')), t('note.hubRequired', { version: product.latestVersion, hub: product.requiredHubVersion }));
      }
      if (operation && operation.status === 'awaiting_confirmation') {
        push(5, 'info', 'browser', t('state.awaiting', { version: operation.version }), openExtensions, t('note.awaiting', { version: operation.version }), [], { browserStep: true });
      }
      if (operation && operation.status === 'failed') {
        if (operation.errorCode === 'ROLLED_BACK') {
          push(7, 'quiet', 'rollback', t('state.rolledback', { version: product.installedVersion }), product.updateAvailable ? update : null, t('note.rolledback', { version: product.skippedVersion || product.latestVersion }));
          model.update = false;
        } else if (NOT_STARTED.includes(operation.errorCode)) {
          push(4, 'warn', 'warning', t('state.expired', { version: operation.version }), openExtensions, t('note.expired', { version: operation.version }));
        } else if (!CLOSED.includes(operation.errorCode)) {
          push(3.5, 'bad', 'error', t('state.failed', { version: operation.version }), { ...update, label: t('action.retry') }, t('note.failed', { version: operation.version, reason: reason(operation.errorCode) }));
        }
      }
      const load = product.configured && !(operation && operation.status === 'awaiting_confirmation')
        && (id === 'movielist' ? Boolean(operation && operation.fresh && operation.status === 'succeeded') : !product.bindingVerified);
      if (load) {
        model.steps = true;
        push(6, 'info', 'browser', t('state.load'), act(t('action.howto'), () => toggle(id, true), { opens: true }), null, [], { browserStep: true, open: Boolean(operation && operation.fresh) });
      }
      states.sort((a, b) => a.order - b.order);
      for (const state of states) if (state.text) model.notes.push(note(state.tone, state.text, [...(state.actions || [])]));
      if (operation && operation.errorCode === 'RECOVERED_AFTER_INTERRUPTION') model.notes.push(note('quiet', t('note.recovered')));
      if (product.feedError && product.feedError !== 'HUB_TOO_OLD') model.notes.push(note('quiet', t('note.feed', { reason: reason(product.feedError) })));
      if (states.length) {
        const first = states[0];
        return set(first.tone, first.iconName, first.line, first.action, {
          problem: states.some(state => state.tone === 'bad' || state.tone === 'warn'), browserStep: Boolean(first.extra.browserStep), open: Boolean(first.extra.open),
        });
      }
      if (product.updateAvailable) return set('info', 'update', t('state.update', { version: product.latestVersion }), update);
      if (!product.latestVersion || product.feedError) return set('quiet', 'offline', t('state.unchecked'), null);
      return set('ok', 'check', t('state.ok'), null);
    }

    function describePlayer(model) {
      const player = model.player = ui.status.player;
      const operation = player.operation;
      const set = (tone, iconName, line, action, extra) => Object.assign(model, { tone, icon: iconName, line, action }, extra);
      const install = act(t('action.installPlayer'), () => run('installPlayer'));
      const update = act(t('action.update'), () => run('updatePlayer'));
      model.version = player.version;
      model.update = Boolean(player.latestVersion && player.version && !player.needsFullSetup && compareVersions(player.latestVersion, player.version) > 0);
      if (isRunning(operation)) {
        const percent = operation.totalBytes ? Math.floor(100 * (operation.downloadedBytes || 0) / operation.totalBytes) : null;
        const line = operation.status === 'downloading'
          ? t(percent === null ? 'state.downloading' : 'state.downloading.percent', { version: player.latestVersion, percent })
          : operation.status === 'verifying' ? t('state.verifying') : t('state.installing');
        return set('busy', 'refresh', line, null, { busy: true, progress: operation.status === 'downloading' ? percent : null, update: false });
      }
      if (operation && (operation.status === 'failed' || operation.status === 'recovery_required') && !CLOSED.includes(operation.errorCode)) {
        model.notes.push(note('bad', t('note.player.failed', { version: operation.version || player.latestVersion, reason: reason(operation.errorCode) }),
          [act(t('action.dismiss'), () => run('dismissComponent', { operationId: operation.operationId }))]));
        return set('bad', 'error', t('state.player.failed'), { ...(player.needsFullSetup ? install : update), label: t('action.retry') }, { problem: true });
      }
      if (!player.installed) {
        model.notes.push(note('quiet', t('note.player.absent', { name: nameIn('movielist') })));
        return set('quiet', null, t('state.absent.player'), player.latestVersion ? install : null, { installed: false });
      }
      if (player.status === 'installation_invalid' || player.status === 'migration_required') {
        const damaged = player.status === 'installation_invalid';
        model.notes.push(note(damaged ? 'bad' : 'warn', t(damaged ? 'note.player.damaged' : 'note.player.old')));
        return set(damaged ? 'bad' : 'warn', damaged ? 'error' : 'warning', t(damaged ? 'state.player.damaged' : 'state.player.old'), player.latestVersion ? { ...install, label: t('action.reinstall') } : null, { problem: true });
      }
      if (player.catalogError && player.catalogError !== 'CATALOG_NOT_PUBLISHED') model.notes.push(note('quiet', t('note.feed', { reason: reason(player.catalogError) })));
      if (model.update) return set('info', 'update', t('state.update', { version: player.latestVersion }), update);
      if (!player.latestVersion) return set('quiet', 'offline', t('state.unchecked'), null);
      return set('ok', 'check', t(player.ready ? 'state.ok.running' : player.running === false ? 'state.ok.stopped' : 'state.ok'), null);
    }

    function describeHub(model) {
      const hub = model.hub = ui.status.hub;
      const operation = hub.operation;
      const set = (tone, iconName, line, action, extra) => Object.assign(model, { tone, icon: iconName, line, action }, extra);
      const update = act(t('action.update'), () => run('updateHub'));
      model.version = hub.installedVersion;
      model.update = hub.updateAvailable;
      if (isRunning(operation)) return set('busy', 'refresh', `${t('state.hub.running', { version: operation.version })}. ${t('note.hub.running')}`, null, { busy: true, update: false });
      if (hub.restartNeeded) {
        model.notes.push(note('info', t('note.hub.restart', { version: hub.installedVersion })));
        return set('info', 'info', t('state.hub.restart'), act(t('action.restart'), () => run('restartHub')), { update: false });
      }
      if (operation && (operation.status === 'failed' || operation.status === 'recovery_required')) {
        model.notes.push(note('bad', t('note.hub.failed', { reason: reason(operation.errorCode) }), [act(t('action.dismiss'), () => run('dismissComponent', { operationId: operation.operationId }))]));
        return set('bad', 'error', t('state.hub.failed', { version: operation.version }), { ...update, label: t('action.retry') }, { problem: true });
      }
      if (hub.updateAvailable) return set('info', 'update', t('state.update', { version: hub.latestVersion }), update);
      if (hub.feedError && hub.feedError !== 'HUB_KEY_MISSING') {
        model.notes.push(note('quiet', t('note.feed', { reason: reason(hub.feedError) })));
        return set('quiet', 'offline', t('state.unchecked'), null);
      }
      return hub.latestVersion ? set('ok', 'check', t('state.ok'), null) : set('quiet', 'info', t('state.unchecked'), null);
    }

    // The player exists on Windows only and matters only next to MovieList.
    function componentIds() {
      const known = ui.status.products.map(product => product.id);
      const movieList = ui.status.products.find(product => product.id === 'movielist');
      if (ui.status.player && movieList && (movieList.connected || ui.status.player.installed)) known.push('player');
      const order = [...ui.settings.order, ...DEFAULTS.order];
      return known.sort((a, b) => order.indexOf(a) - order.indexOf(b));
    }
    const isHidden = id => ui.settings.hidden.includes(id);

    // ---- actions ----

    let acting = false;
    async function run(action, args, done) {
      if (acting) return null;
      acting = true;
      try {
        const result = await host.call(action, args || {});
        if (!result.success && result.errorCode !== 'CANCELLED') toast(sentence(reason(result.errorCode, { productId: args && args.productId, ...result })), { bad: true });
        else if (result.success && done) toast(done);
        return result;
      } finally {
        acting = false;
        await load(false);
      }
    }

    // One after another: the hub first when an extension waits for it,
    // otherwise last, because replacing the hub closes this window.
    function updatable() {
      const ids = [...componentIds(), 'hub'].filter(id => { const model = describe(id); return model.update && !model.problem && !model.busy; });
      const hubFirst = componentIds().some(id => id !== 'player' && ui.status.products.find(product => product.id === id)?.requiredHubVersion);
      return hubFirst ? ['hub', ...ids.filter(id => id !== 'hub')].filter(id => ids.includes(id)) : ids;
    }
    function updateAll() { ui.queue = updatable(); advance(); render(); }
    async function advance() {
      if (!ui.queue.length || acting || [...componentIds(), 'hub'].some(id => describe(id).busy)) return;
      const id = ui.queue.shift();
      if (!describe(id).update) { advance(); return; }
      const result = await run(id === 'hub' ? 'updateHub' : id === 'player' ? 'updatePlayer' : 'updateProduct', { productId: id });
      if (!result || !result.success) ui.queue = [];
    }

    async function changeFolder(id) {
      const product = ui.status.products.find(item => item.id === id);
      const result = await host.call('chooseFolder', { title: t('host.pick.connect', { name: nameFull(id) }), initial: product.path || '', purpose: 'connect' });
      if (result.success) await run('connectFolder', { productId: id, folder: result.path }, t('done.connected'));
    }

    function toggle(id, open) {
      const next = open === undefined ? !ui.expanded.has(id) : open;
      if (next) { ui.expanded.add(id); ui.fresh = id; } else ui.expanded.delete(id);
      render();
      ui.fresh = null;
    }

    async function saveSettings(change) {
      ui.settings = { ...ui.settings, ...change };
      render();
      if (options.onSettings) options.onSettings(ui.settings);
      await host.call('saveSettings', ui.settings);
    }
    function hide(id) {
      const before = ui.settings.hidden;
      ui.expanded.delete(id);
      saveSettings({ hidden: [...before, id] });
      toast(sentence(t('hidden.toast', { name: nameIn(id) })), { undo: () => saveSettings({ hidden: before }) });
    }
    const unhide = id => saveSettings({ hidden: ui.settings.hidden.filter(item => item !== id) });
    function move(id, step) {
      const visible = componentIds().filter(item => !isHidden(item) || ui.view === 'settings');
      const neighbour = visible[visible.indexOf(id) + step];
      if (!neighbour) return;
      const order = componentIds();
      order.splice(order.indexOf(id), 1);
      order.splice(order.indexOf(neighbour) + (step > 0 ? 1 : 0), 0, id);
      saveSettings({ order });
    }

    let toastTimer = 0;
    function toast(text, extra) {
      ui.toast = { text, ...extra };
      clearTimeout(toastTimer);
      toastTimer = setTimeout(() => { ui.toast = null; render(); }, ui.toast.bad ? 9000 : ui.toast.undo ? 7000 : 4000);
      render();
    }

    // ---- small parts ----

    function button(action, extra) {
      const { kind, key, iconName } = extra || {};
      return el('button', { class: 'button' + (kind ? ' ' + kind : ''), type: 'button', 'data-key': key, onclick: action.run }, iconName && icon(iconName), action.label);
    }
    const iconButton = (iconName, label, run, key, extra) =>
      el('button', { class: 'icon-button', type: 'button', 'aria-label': label, title: label, 'data-key': key, onclick: run, ...extra }, icon(iconName));
    const link = (label, run, key) => el('button', { class: 'link', type: 'button', onclick: run, 'data-key': key }, label);
    const spinner = () => el('span', { class: 'spinner', 'aria-hidden': 'true' });
    const TONE_ICONS = { bad: 'error', warn: 'warning', info: 'info', quiet: 'info' };

    function infoBar(tone, text, actions, key) {
      return el('div', { class: 'info', 'data-tone': tone },
        icon(TONE_ICONS[tone] || 'info', 'info-icon'),
        el('p', { class: 'info-text' }, text),
        actions && actions.length ? el('div', { class: 'info-actions' }, actions.map((action, index) => button(action, { kind: action.primary ? 'primary' : '', key: `${key}-${index}` }))) : null);
    }

    // A long path breaks after a separator, not in the middle of a name.
    const breakable = path => path.split(/(?<=[\\/])/).flatMap(part => [part, el('wbr')]);

    function pathLine(id, path) {
      const target = id === 'player' ? 'player' : id;
      return el('div', { class: 'path-line' },
        el('span', { class: 'path', title: path }, breakable(path)),
        el('span', { class: 'path-actions' },
          iconButton('copy', t('folder.copy'), () => run('copyText', { text: path }, t('done.copied')), 'copy-' + id),
          iconButton('folder', t('folder.open'), () => run('openFolder', { target }), 'open-' + id)));
    }

    // ---- rows ----

    function rowMenu(model) {
      const { id, product } = model;
      const items = [];
      const add = (label, iconName, run, extra) => items.push({ label, iconName, run, ...extra });
      if (id === 'hub') {
        add(t('about.report.button'), 'copy', () => run('copyReport', {}, t('done.report')));
        add(t('about.logs'), 'folder', () => run('openFolder', { target: 'logs' }));
        items.push('-');
        add(t('menu.about'), 'info', () => openSettings('about'));
        return items;
      }
      const path = id === 'player' ? model.player.installPath : product.path;
      if (path) {
        add(t('folder.open'), 'folder', () => run('openFolder', { target: id }));
        add(t('folder.copy'), 'copy', () => run('copyText', { text: path }, t('done.copied')));
      }
      if (product && product.connected) {
        if (!model.busy) add(t('folder.change'), null, () => changeFolder(id));
        items.push('-');
        add(t('menu.howto'), 'help', () => { ui.stepsFor = id; toggle(id, true); });
        add(t('menu.extensions'), 'browser', () => run('openExtensionsPage', { browser: ui.settings.browser }));
        if (model.rollback && !model.busy) add(t('menu.rollback', { version: model.rollback }), 'rollback', () => openRollback(id));
      }
      if (product && !product.connected) add(t('folder.connect'), 'folder', () => changeFolder(id));
      if (items.length) items.push('-');
      if (isHidden(id)) add(t('menu.unhide'), 'eye', () => unhide(id));
      else {
        const visible = componentIds().filter(item => !isHidden(item));
        add(t('menu.up'), 'up', () => move(id, -1), { disabled: visible[0] === id });
        add(t('menu.down'), 'down', () => move(id, 1), { disabled: visible.at(-1) === id });
        add(t('menu.hide'), 'eyeOff', () => hide(id));
      }
      return items;
    }

    function steps(model) {
      const step = (text, action, key) => el('li', {}, el('span', {}, text), action && link(action.label, action.run, key));
      return el('section', { class: 'steps' },
        el('div', {}, el('h3', {}, t('steps.title', { name: nameIn(model.id), browser: browserName() })), model.steps && el('p', { class: 'muted' }, t('note.unverified'))),
        el('ol', {},
          step(t('steps.copy'), act(t('steps.copyButton'), () => run('copyText', { text: model.product.path }, t('done.copied'))), 'step-copy'),
          step(t('steps.open'), act(t('steps.openButton'), () => run('openExtensionsPage', { browser: ui.settings.browser })), 'step-open'),
          step(t('steps.dev')),
          step(t('steps.load'))),
        el('p', { class: 'muted' }, t('steps.manifest')));
    }

    function details(model) {
      const { id, product } = model;
      const parts = model.notes.map((item, index) => infoBar(item.tone, item.text, item.actions, `note-${id}-${index}`));
      if (product && product.connected && !model.busy && (model.steps || ui.stepsFor === id)) parts.push(steps(model));
      const facts = [];
      const fact = (label, ...value) => facts.push(el('div', { class: 'fact' }, el('dt', {}, label), el('dd', {}, value)));
      if (product && product.connected) fact(t('details.folder'), pathLine(id, product.path));
      if (product && product.connected && formerOf(id)) fact(t('details.former'), formerOf(id));
      if (id === 'player' && model.player.installPath) {
        fact(t('details.folder'), pathLine(id, model.player.installPath));
        if (model.player.running !== undefined) fact(t('details.service'), model.player.running ? t('details.service.running', { port: model.player.port }) : t('details.service.stopped'));
      }
      if (model.rollback && !model.busy) {
        fact(t('details.previous'), el('div', { class: 'path-line' }, el('span', {}, t('details.previous.text', { version: model.rollback })),
          button(act(t('menu.rollback', { version: model.rollback }), () => openRollback(id)), { kind: 'small', key: 'rollback-' + id })));
      }
      const notes = product && product.notes && (product.updateAvailable || (product.operation && product.operation.status === 'awaiting_confirmation')) ? product.notes : null;
      if (notes) fact(t('details.notes', { version: product.latestVersion }), el('p', { class: 'release-notes' }, typeof notes === 'string' ? notes : notes[language()]));
      if (facts.length) parts.push(el('dl', { class: 'facts' }, facts));
      return parts;
    }

    function row(id, context) {
      const model = describe(id);
      const queued = ui.queue.includes(id) && !model.busy;
      if (queued) Object.assign(model, { line: t('state.queued'), tone: 'quiet', icon: 'update', action: null });
      // A decision and the steps after an install open by themselves, once.
      const openKey = `${id}:${model.line}`;
      if (model.open && !ui.autoExpanded.has(openKey)) { ui.autoExpanded.add(openKey); ui.expanded.add(id); }
      const content = details(model);
      const expandable = content.length > 0;
      const open = expandable && ui.expanded.has(id);
      const panel = `details-${id}`;
      const menu = event => { event.preventDefault(); openMenu(rowMenu(model), event.type === 'contextmenu' && event.clientX ? { x: event.clientX, y: event.clientY } : event.currentTarget, 'more-' + id); };
      const primary = model.action && (model.tone === 'bad' || model.tone === 'warn' || model.tone === 'info' || !model.installed) && (context.primaryId === id || (context.welcome && !model.installed));
      const text = [
        el('span', { class: 'row-title' }, el('span', { class: 'row-name' }, model.name),
          model.installed && el('span', { class: 'row-version' }, model.version || t('version.unknown'))),
        el('span', { class: 'row-line', 'data-tone': model.tone }, model.busy ? spinner() : model.icon && icon(model.icon), el('span', {}, model.line))];
      return el('li', { class: 'row' + (open ? ' open' : '') + (ui.fresh === id ? ' fresh' : ''), 'data-id': id, 'data-tone': model.tone, oncontextmenu: menu },
        el('div', { class: 'row-main', onclick: event => { if (expandable && !event.target.closest('button')) toggle(id); } },
          mark(id),
          expandable
            ? el('button', { class: 'row-head', type: 'button', 'aria-expanded': String(open), 'aria-controls': panel, 'data-key': 'row-' + id, onclick: () => toggle(id) }, text)
            : el('div', { class: 'row-head' }, text),
          el('div', { class: 'row-actions' },
            model.action && !(open && model.action.opens) && button(model.action, { kind: primary ? 'primary' : '', key: 'main-' + id }),
            iconButton('more', t('more.label', { name: model.name }), menu, 'more-' + id, { 'aria-haspopup': 'menu' })),
          el('span', { class: 'row-chevron' + (expandable ? '' : ' none'), 'aria-hidden': 'true' }, icon('chevron'))),
        model.busy && el('div', { class: 'bar' + (model.progress === null ? ' moving' : '') }, bar(model.progress)),
        open && el('div', { class: 'row-details', id: panel }, content));
    }
    function bar(percent) {
      const fill = el('span', { class: 'bar-fill' });
      if (percent !== null) fill.style.inlineSize = percent + '%';
      return fill;
    }

    // ---- main view ----

    function summary(models) {
      const all = [...models.values()];
      const problems = all.filter(model => model.problem).length;
      const updates = updatable().length;
      const connected = ui.status.products.some(product => product.connected);
      const offline = ui.status.products.every(product => product.feedError && product.feedError !== 'HUB_TOO_OLD');
      const checked = ui.checking ? t('checked.now') : ui.checkedAt ? t('checked.at', { time: time(ui.checkedAt) }) : '';
      if (models.get('hub').busy) return [t('summary.selfupdate'), t('note.hub.running')];
      if (all.some(model => model.busy)) return [t(all.some(model => model.busy && !model.installed) ? 'summary.installing' : 'summary.working'), checked];
      if (problems) return [t('summary.problems', { count: problems }), checked];
      if (!connected) return [t('summary.none'), offline ? t('checked.never') : t('checked.first')];
      if (offline) return [t('summary.offline'), ui.checking || !ui.checkedAt ? checked : t('checked.offline', { time: time(ui.checkedAt) })];
      if (all.some(model => model.browserStep)) return [t('summary.browser'), checked];
      if (updates) return [t('summary.updates', { count: updates }), checked];
      return [t('summary.ok'), checked];
    }

    function head(models) {
      const [title, sub] = summary(models);
      const many = updatable().length > 1 && ![...models.values()].some(model => model.busy) && !ui.queue.length;
      const check = iconButton('refresh', `${t('action.check')} (${mac ? '⌘R' : 'F5'})`, () => load(true), 'check', { disabled: ui.checking });
      if (ui.checking) check.classList.add('spinning');
      return el('header', { class: 'head', 'data-drag': true },
        el('div', { class: 'head-text' },
          // The title bar of Windows already carries the name; macOS shows the name and the state together.
          mac ? [el('h1', {}, 'Extension Hub'), el('p', { role: 'status' }, title)]
            : [el('h1', { role: 'status' }, title), el('p', {}, sub)]),
        el('div', { class: 'head-actions' },
          many && button(act(t('action.updateAll'), updateAll), { kind: 'primary', key: 'all' }),
          check,
          !mac && iconButton('settings', `${t('action.settings')} (Ctrl+,)`, () => openSettings(), 'settings')));
    }

    function hiddenBlock(hidden, models, context) {
      if (!hidden.length) return null;
      const names = hidden.map(nameIn).join(', ');
      const bad = hidden.map(id => models.get(id)).find(model => model.problem);
      const other = hidden.map(id => models.get(id));
      const text = bad ? t('hidden.problem', { name: nameIn(bad.id), state: bad.line.charAt(0).toLowerCase() + bad.line.slice(1) })
        : other.some(model => model.busy) ? t('hidden.working', { names })
          : other.some(model => model.update) ? t('hidden.updates', { names }) : t('hidden.title', { names });
      return el('section', { class: 'hidden' + (ui.hiddenOpen ? ' open' : '') },
        el('button', { class: 'hidden-head', type: 'button', 'aria-expanded': String(ui.hiddenOpen), 'data-key': 'hidden', 'data-tone': bad ? bad.tone : 'quiet', onclick: () => { ui.hiddenOpen = !ui.hiddenOpen; render(); } },
          icon(bad ? TONE_ICONS[bad.tone] : 'eyeOff'), el('span', {}, text), icon('chevron', 'chevron')),
        ui.hiddenOpen && el('ul', { class: 'group' }, hidden.map(id => row(id, context))));
    }

    function mainView() {
      const ids = componentIds();
      const models = new Map([...ids, 'hub'].map(id => [id, describe(id)]));
      const visible = ids.filter(id => !isHidden(id)), hidden = ids.filter(isHidden);
      // One primary button in the window: "update all" when it is shown,
      // otherwise the worst row that has an action.
      const many = updatable().length > 1;
      const rank = { bad: 0, warn: 1, info: 2, quiet: 3 };
      const acting = [...visible, 'hub'].map(id => models.get(id)).filter(model => model.action && model.tone in rank && !(model.installed && model.tone === 'quiet'));
      const anyOpen = acting.find(model => model.open && ui.expanded.has(model.id));
      acting.sort((a, b) => rank[a.tone] - rank[b.tone]);
      const connected = ui.status.products.some(product => product.connected);
      // At the start both extensions are equal; a move to Applications comes before either.
      const context = { primaryId: many || anyOpen || !connected ? null : acting[0] && acting[0].id, welcome: !connected && !ui.environment.needsInstall };
      const welcome = !connected && ui.environment.firstRun;
      return [head(models),
        el('div', { class: 'scroll' }, el('div', { class: 'content' },
          !mac || connected ? null : el('p', { class: 'lead' }, summary(models)[1]),
          ui.environment.installBusy && infoBar('warn', t('note.busyInstall')),
          welcome && (mac
            ? ui.environment.needsInstall && infoBar('warn', t('note.welcome.mac'), [act(t('note.welcome.install'), () => run('installHub').then(refreshEnvironment), { primary: true })], 'move')
            : infoBar('quiet', t('note.welcome.win'))),
          visible.length ? el('ul', { class: 'group' }, visible.map(id => row(id, context)))
            : el('p', { class: 'empty' }, t('hidden.all')),
          hiddenBlock(hidden, models, context),
          el('ul', { class: 'group hub-group' }, row('hub', context)),
          mac && connected && ui.checkedAt && el('p', { class: 'foot' }, ui.checking ? t('checked.now') : t('checked.at', { time: time(ui.checkedAt) }))))];
    }

    // ---- settings ----

    function openSettings(tab) {
      ui.tab = tab || (ui.view === 'settings' ? ui.tab : 'general');
      ui.view = 'settings';
      render();
      const root = mac ? options.settings : main;
      (root.querySelector('[data-key="tab-' + ui.tab + '"]') || root).focus();
    }
    function closeSettings() {
      ui.view = 'main';
      render();
      (main.querySelector('[data-key="settings"]') || main.querySelector('[data-key="check"]'))?.focus();
    }

    function setting(label, text, control, need) {
      return el('li', { class: 'setting' }, el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, label), text && el('span', { class: 'muted' }, text), devNote(need)),
        control && el('div', { class: 'setting-control' }, control));
    }
    // Marks for the approval only: what the host can do today. Not part of the product.
    const devNote = need => (need && options.notes && options.notes() ? el('span', { class: 'dev-note' }, options.notes()(need, language())) : null);

    function select(key, value, choices, label) {
      return el('span', { class: 'select' },
        el('select', { 'aria-label': label, 'data-key': 'set-' + key, onchange: event => saveSettings({ [key]: event.target.value }) },
          choices.map(([id, text]) => el('option', { value: id, selected: id === value }, text))),
        icon(mac ? 'updown' : 'chevron'));
    }
    function toggleSwitch(checked, label, change, key) {
      return el('label', { class: 'switch' }, mac ? null : el('span', { class: 'switch-text', 'aria-hidden': 'true' }, t(checked ? 'switch.on' : 'switch.off')),
        el('input', { type: 'checkbox', role: 'switch', checked, 'aria-label': label, 'data-key': key, onchange: event => change(event.target.checked) }));
    }

    const PAGES = {
      general: () => [el('ul', { class: 'group' },
        setting(t('set.language'), null, select('language', ui.settings.language, ['system', 'ru', 'en'].map(id => [id, t('set.language.' + id)]), t('set.language')), 'language'),
        setting(t('set.theme'), null, select('theme', ui.settings.theme, ['system', 'light', 'dark'].map(id => [id, t('set.theme.' + id)]), t('set.theme')), 'theme'),
        setting(t('set.browser'), t('set.browser.text'), select('browser', ui.settings.browser, [['chrome', 'Google Chrome'], ['edge', 'Microsoft Edge']], t('set.browser')), 'browser'))],

      components: () => {
        const ids = componentIds();
        const changed = ui.settings.hidden.length || ids.join() !== [...ids].sort((a, b) => DEFAULTS.order.indexOf(a) - DEFAULTS.order.indexOf(b)).join();
        return [el('p', { class: 'muted page-text' }, t('set.components.text')),
          el('ul', { class: 'group sortable' }, ids.map((id, index) => {
            const model = describe(id);
            return el('li', { class: 'setting', draggable: 'true', 'data-id': id,
              ondragstart: event => { ui.dragged = id; event.dataTransfer.effectAllowed = 'move'; event.dataTransfer.setData('text/plain', id); event.currentTarget.classList.add('dragged'); },
              ondragend: () => { ui.dragged = null; render(); },
              ondragover: event => { if (ui.dragged) { event.preventDefault(); event.currentTarget.classList.toggle('drop-after', ids.indexOf(ui.dragged) < index); event.currentTarget.classList.toggle('drop-before', ids.indexOf(ui.dragged) > index); } },
              ondragleave: event => event.currentTarget.classList.remove('drop-after', 'drop-before'),
              ondrop: event => { event.preventDefault(); if (!ui.dragged || ui.dragged === id) return; const order = ids.filter(item => item !== ui.dragged); order.splice(index, 0, ui.dragged); ui.dragged = null; saveSettings({ order }); } },
              el('span', { class: 'grip', title: t('set.drag') }, icon('grip')), mark(id),
              el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, model.name), el('span', { class: 'muted' }, model.line)),
              el('div', { class: 'setting-control' },
                iconButton('up', `${t('menu.up')}: ${model.name}`, () => move(id, -1), 'up-' + id, { disabled: index === 0 }),
                iconButton('down', `${t('menu.down')}: ${model.name}`, () => move(id, 1), 'down-' + id, { disabled: index === ids.length - 1 }),
                toggleSwitch(!isHidden(id), t('set.components.show', { name: nameIn(id) }), on => (on ? unhide(id) : saveSettings({ hidden: [...ui.settings.hidden, id] })), 'show-' + id)));
          })),
          devNote('components'),
          el('div', { class: 'page-foot' }, el('p', { class: 'muted' }, t('set.components.hub')),
            button(act(t('set.components.reset'), () => saveSettings({ hidden: [], order: [...DEFAULTS.order] })), { key: 'reset', kind: changed ? '' : 'idle' }))];
      },

      folders: () => [el('p', { class: 'muted page-text' }, t('set.folders.text')),
        el('ul', { class: 'group' }, componentIds().map(id => {
          const model = describe(id);
          const path = id === 'player' ? model.player.installPath : model.product.path;
          return el('li', { class: 'setting folder' }, mark(id),
            el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, model.name, formerOf(id) && ' ', formerOf(id) && el('span', { class: 'former' }, t('name.former', { former: formerOf(id) }))), path ? pathLine(id, path) : el('span', { class: 'muted' }, model.line)),
            id === 'player' ? null : el('div', { class: 'setting-control' }, path
              ? button(act(t('folder.changeShort'), () => changeFolder(id)), { key: 'folder-' + id })
              : button(act(t('action.install'), () => openInstall(id)), { key: 'folder-' + id })));
        })), devNote('folders')],

      updates: () => {
        const ids = componentIds().filter(id => describe(id).installed);
        const hub = describe('hub');
        return [el('p', { class: 'muted page-text' }, t('set.auto.text')),
          ids.length ? el('h2', { class: 'group-title' }, t('set.auto')) : null,
          el('ul', { class: 'group' }, ids.map(id => {
            const on = ui.settings.autoUpdate[id] !== false;
            return el('li', { class: 'setting' }, mark(id), el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, nameOf(id)), el('span', { class: 'muted' }, t(on ? 'set.auto.on' : 'set.auto.off'))),
              el('div', { class: 'setting-control' }, toggleSwitch(on, `${t('set.auto')}: ${nameOf(id)}`, value => saveSettings({ autoUpdate: { ...ui.settings.autoUpdate, [id]: value } }), 'auto-' + id)));
          }), el('li', { class: 'setting' }, mark('hub'), el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, hub.name), el('span', { class: 'muted' }, t('set.auto.hub'))))),
          devNote('auto'),
          el('div', { class: 'page-foot' }, el('p', { class: 'muted' }, ui.checking ? t('checked.now') : ui.checkedAt ? t('checked.at', { time: time(ui.checkedAt) }) : ''),
            button(act(t('set.check'), () => load(true)), { key: 'check-now' }))];
      },

      about: () => {
        const hub = describe('hub');
        return [el('div', { class: 'about' }, mark('hub'), el('div', { class: 'about-text' }, el('span', { class: 'about-name' }, 'Extension Hub'),
          el('span', { class: 'muted' }, `${t('about.version', { version: ui.status.hub.version })}. ${hub.line}`)),
          hub.action && button(hub.action, { key: 'about-update', kind: 'primary' })),
        el('ul', { class: 'group' },
          setting(t('about.report'), t('about.report.text'), button(act(t('about.report.button'), () => run('copyReport', {}, t('done.report'))), { key: 'report' }), 'report'),
          setting(t('about.logs'), t('about.logs.text'), button(act(t('about.logs.button'), () => run('openFolder', { target: 'logs' })), { key: 'logs' }), 'logs'),
          setting(t('about.releases'), t('about.releases.text'), button(act(t('about.releases.button'), () => run('openReleases')), { key: 'releases' }), 'releases')),
        el('ul', { class: 'group' }, setting(t('about.remove'), t('about.remove.text'), button(act(t('about.remove.button'), openRemove), { key: 'remove', kind: 'danger' }), 'remove'))];
      },
    };

    function settingsView() {
      const tabs = el('div', { class: 'tabs', role: 'tablist', 'aria-orientation': mac ? 'horizontal' : 'vertical', 'aria-label': t('settings.title'), onkeydown: event => {
        const step = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[event.key];
        if (!step) return;
        event.preventDefault();
        openSettings(TABS[(TABS.indexOf(ui.tab) + step + TABS.length) % TABS.length]);
      } }, TABS.map(id => el('button', { class: 'tab', type: 'button', role: 'tab', id: 'tab-' + id, 'data-key': 'tab-' + id, 'aria-selected': String(id === ui.tab), 'aria-controls': 'settings-page', tabindex: id === ui.tab ? '0' : '-1', onclick: () => openSettings(id) },
        icon(TAB_ICONS[id]), el('span', {}, t('settings.' + id)))));
      return [
        el('header', { class: 'head settings-head', 'data-drag': true },
          !mac && iconButton('back', t('settings.back'), closeSettings, 'back'),
          el('h1', {}, mac ? t('settings.' + ui.tab) : t('settings.title'))),
        el('div', { class: 'settings-body' }, tabs,
          el('div', { class: 'scroll' }, el('div', { class: 'content page', role: 'tabpanel', id: 'settings-page', 'aria-labelledby': 'tab-' + ui.tab },
            !mac && el('h2', { class: 'page-title' }, t('settings.' + ui.tab)), PAGES[ui.tab]()))),
      ];
    }

    // ---- dialogs ----

    function openInstall(id) { ui.dialog = { kind: 'install', id, folder: null, error: null, root: ui.view === 'settings' ? 'settings' : 'main' }; render(); }
    function openRollback(id) { ui.dialog = { kind: 'rollback', id, root: 'main' }; render(); }
    function openRemove() { ui.dialog = { kind: 'remove', root: 'settings' }; render(); }
    function closeDialog() { const back = ui.dialog && ui.dialog.back; ui.dialog = null; render(); if (back) focusKey(back); }

    const DIALOGS = {
      install(dialog) {
        const product = ui.status.products.find(item => item.id === dialog.id);
        const name = nameIn(dialog.id), former = formerOf(dialog.id), place = dialog.folder || product.defaultPath;
        const choose = async () => {
          const picked = await host.call('chooseFolder', { title: t('host.pick.install', { name }), purpose: 'install' });
          if (!picked.success) return;
          const target = await host.call('installTarget', { productId: dialog.id, folder: picked.path });
          if (target.success) Object.assign(dialog, { folder: target.path, error: null });
          else dialog.error = sentence(reason(target.errorCode, { productId: dialog.id, ...target }));
          render();
        };
        return {
          title: t('install.title', { name }),
          body: [el('p', {}, product.latestVersion ? t('install.text', { version: product.latestVersion }) : t('install.text.noVersion')),
            el('div', { class: 'path-field' }, el('span', { class: 'path' }, breakable(place)), button(act(t('install.change'), choose), { key: 'choose' })),
            former && place.includes(former) && el('p', { class: 'muted' }, t('install.former', { former })),
            dialog.folder && link(t('install.reset'), () => { dialog.folder = null; render(); }, 'install-reset'),
            dialog.error && infoBar('bad', dialog.error),
            product.feedError && !product.latestVersion && infoBar('warn', t('note.feed', { reason: reason(product.feedError) })),
            product.foreignState && infoBar('warn', t('note.foreign')),
            el('p', { class: 'muted' }, t('install.next')),
            link(t('install.connect'), async () => { closeDialog(); await changeFolder(dialog.id); }, 'install-connect')],
          primary: act(t('install.button'), async () => { const { id, folder } = dialog; closeDialog(); if (ui.view === 'settings' && !mac) closeSettings(); await run('installProduct', { productId: id, folder: folder || '' }); }),
        };
      },
      rollback(dialog) {
        const model = describe(dialog.id);
        return {
          alert: true, title: t('rollback.title', { name: nameIn(model.id), version: model.rollback }),
          body: [el('p', {}, t('rollback.text', { current: model.version }))],
          primary: act(t('rollback.button'), () => { const version = model.rollback; closeDialog(); run('rollback', { productId: dialog.id }, t('done.rolledback', { version })); }),
        };
      },
      remove() {
        return {
          alert: true, title: t('remove.title'), danger: true,
          body: [el('p', {}, t('remove.text')), ui.status.player && ui.status.player.installed && !mac && el('p', { class: 'muted' }, t('remove.player'))],
          primary: act(t('remove.button'), () => { closeDialog(); run('removeHub', {}, t('remove.done')); }),
        };
      },
    };

    function dialogView() {
      const dialog = DIALOGS[ui.dialog.kind](ui.dialog);
      const primary = button(dialog.primary, { kind: dialog.danger ? 'primary danger' : 'primary', key: 'dialog-primary' });
      const cancel = button(act(t('action.cancel'), closeDialog), { key: 'dialog-cancel' });
      return el('div', { class: 'scrim' + (ui.dialog.shown ? '' : ' enter'), 'data-kind': dialog.alert ? 'alert' : 'sheet' },
        el('div', { class: 'dialog', role: dialog.alert ? 'alertdialog' : 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'dialog-title', onkeydown: trapFocus },
          el('div', { class: 'dialog-body' }, mac && dialog.alert && mark('hub'), el('h2', { id: 'dialog-title' }, dialog.title), dialog.body),
          // Windows puts the action first, macOS puts it last.
          el('div', { class: 'dialog-actions' }, mac ? [cancel, primary] : [primary, cancel])));
    }
    function trapFocus(event) {
      if (event.key !== 'Tab') return;
      const items = [...event.currentTarget.querySelectorAll('button:not(:disabled), select, input')];
      const edge = event.shiftKey ? items[0] : items.at(-1);
      if (document.activeElement === edge) { event.preventDefault(); (event.shiftKey ? items.at(-1) : items[0]).focus(); }
    }

    // ---- menus ----

    function openMenu(items, anchor, backKey, root) {
      closeMenu();
      const layer = root || (anchor instanceof Element ? anchor.closest('[data-window]') : null) || main;
      const node = el('div', { class: 'menu', role: 'menu', tabindex: '-1' }, items.map(item => item === '-' ? el('div', { class: 'menu-line', role: 'separator' })
        : el('button', { class: 'menu-item', role: 'menuitem', type: 'button', tabindex: '-1', disabled: item.disabled, onclick: () => { closeMenu(true); item.run(); } },
          mac && !item.keepIcon ? null : el('span', { class: 'menu-icon' }, item.iconName && icon(item.iconName)), el('span', { class: 'menu-label' }, item.label), item.hint && el('span', { class: 'menu-hint' }, item.hint))));
      layer.append(node);
      const area = layer.getBoundingClientRect(), size = node.getBoundingClientRect();
      const box = anchor instanceof Element ? anchor.getBoundingClientRect() : null;
      let left = box ? (items.alignStart ? box.left : box.right - size.width) : anchor.x;
      let top = box ? box.bottom + (items.alignStart ? 0 : 4) : anchor.y;
      if (top + size.height > area.bottom - 8) top = box ? Math.max(area.top + 8, box.top - size.height - 4) : area.bottom - 8 - size.height;
      left = Math.min(Math.max(left, area.left + 8), area.right - 8 - size.width);
      node.style.left = left - area.left + 'px';
      node.style.top = Math.max(top, area.top + 4) - area.top + 'px';
      ui.menu = { node, backKey };
      const enabled = () => [...node.querySelectorAll('.menu-item:not(:disabled)')];
      node.addEventListener('keydown', event => {
        const list = enabled(), at = list.indexOf(document.activeElement);
        const next = { ArrowDown: list[(at + 1) % list.length], ArrowUp: list[(at - 1 + list.length) % list.length], Home: list[0], End: list.at(-1) }[event.key];
        if (next) { event.preventDefault(); next.focus(); }
        if (event.key === 'Escape' || event.key === 'Tab') { event.preventDefault(); event.stopPropagation(); closeMenu(true); }
      });
      node.addEventListener('pointermove', event => { const item = event.target.closest('.menu-item:not(:disabled)'); if (item && item !== document.activeElement) item.focus({ preventScroll: true }); });
      const byKeyboard = anchor instanceof Element && anchor.matches(':focus-visible');
      (byKeyboard && enabled()[0] || node).focus({ preventScroll: true });
      return node;
    }
    function closeMenu(restore) {
      if (!ui.menu) return;
      const { node, backKey } = ui.menu;
      ui.menu = null;
      node.remove();
      if (options.onMenuClosed) options.onMenuClosed();
      if (restore && backKey) focusKey(backKey);
    }
    document.addEventListener('pointerdown', event => { if (ui.menu && !ui.menu.node.contains(event.target)) closeMenu(); }, { signal: options.signal });

    // ---- painting ----

    const roots = () => (mac ? [main, options.settings] : [main]);
    function focusKey(key) { for (const root of roots()) { const node = root.querySelector(`[data-key="${CSS.escape(key)}"]`); if (node) { node.focus({ preventScroll: true }); return; } } }

    function fill(root, content, dialog) {
      const scrolls = [...root.querySelectorAll('.scroll')].map(node => node.scrollTop);
      const view = el('div', { class: 'view' }, content);
      if (dialog) view.inert = true;
      root.replaceChildren(view, ...(dialog ? [dialog] : []),
        el('div', { class: 'toast-place', role: 'status', 'aria-live': 'polite' }));
      if (ui.toast && (mac ? (ui.view === 'settings') === (root === options.settings) : true)) {
        root.lastChild.append(el('div', { class: 'toast' + (ui.toast.bad ? ' bad' : '') }, icon(ui.toast.bad ? 'error' : 'check'), el('span', {}, ui.toast.text),
          ui.toast.undo && link(t('action.undo'), () => { const undo = ui.toast.undo; ui.toast = null; undo(); }, 'undo')));
      }
      [...root.querySelectorAll('.scroll')].forEach((node, index) => { if (root.dataset.page === pageKey(root)) node.scrollTop = scrolls[index] || 0; });
      root.dataset.page = pageKey(root);
    }
    const pageKey = root => (root === options.settings || ui.view === 'settings' ? ui.tab : 'main');

    function render() {
      if (!ui.status) return;
      closeMenu();
      const key = document.activeElement && roots().some(root => root.contains(document.activeElement)) ? document.activeElement.dataset.key : null;
      const visible = Boolean(key && document.activeElement.matches(':focus-visible'));
      const dialog = ui.dialog ? dialogView() : null;
      const inSettings = ui.dialog && ui.dialog.root === 'settings';
      if (mac) {
        fill(main, mainView(), !inSettings && dialog);
        options.settings.hidden = ui.view !== 'settings';
        if (ui.view === 'settings') fill(options.settings, settingsView(), inSettings && dialog);
      } else fill(main, ui.view === 'settings' ? settingsView() : mainView(), dialog);
      if (ui.dialog && !ui.dialog.shown) { ui.dialog.shown = true; ui.dialog.back = key; focusKey(ui.dialog.kind === 'remove' ? 'dialog-cancel' : 'dialog-primary'); }
      else if (key) { focusKey(key); if (visible) document.activeElement?.classList.add('keep-focus'); }
      if (options.onRender) options.onRender(api);
    }

    async function refreshEnvironment() {
      const environment = await host.call('environment', {});
      if (environment.success) ui.environment = environment;
      render();
    }

    let timer = 0, loading = false;
    async function load(refresh) {
      if (loading) return;
      loading = true;
      clearTimeout(timer);
      if (refresh) { ui.checking = true; render(); }
      let delay = 15000;
      try {
        const status = await host.call('status', { refresh });
        if (status.success) {
          ui.status = status;
          if (status.checkedAt) ui.checkedAt = new Date(status.checkedAt);
          if ([...componentIds(), 'hub'].some(id => describe(id).busy) || ui.queue.length) delay = options.poll || 1500;
        }
      } finally {
        loading = false;
        if (refresh) ui.checking = false;
        render();
        timer = setTimeout(() => { if (!options.signal?.aborted) load(false); }, delay);
      }
      advance();
    }

    function keys(event) {
      const command = mac ? event.metaKey || event.ctrlKey : event.ctrlKey;
      if (event.key === 'F5' || (command && event.code === 'KeyR')) { event.preventDefault(); load(true); return; }
      if (command && event.code === 'Comma') { event.preventDefault(); openSettings(); return; }
      if (event.key === 'Escape') {
        if (ui.dialog) closeDialog();
        else if (ui.view === 'settings') closeSettings();
        return;
      }
      if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && document.activeElement?.closest('.row-main')) {
        const rows = [...main.querySelectorAll('.row')].map(item => item.querySelector('button.row-head, .row-actions button'));
        const at = [...main.querySelectorAll('.row')].indexOf(document.activeElement.closest('.row'));
        const next = rows[at + (event.key === 'ArrowDown' ? 1 : -1)];
        if (next) { event.preventDefault(); next.focus(); }
      }
    }
    document.addEventListener('keydown', keys, { signal: options.signal });

    const api = { ui, t, render, load, openSettings, closeSettings, openMenu, closeMenu, language, updateAll, updatable, icon, el, toggle, nameIn };
    api.ready = (async () => {
      const saved = await host.call('readSettings', {});
      if (saved.success) ui.settings = { ...DEFAULTS, ...saved.settings };
      if (options.onSettings) options.onSettings(ui.settings);
      await refreshEnvironment();
      await load(false);
    })();
    return api;
  }

  window.HubApp = { create };
})();
