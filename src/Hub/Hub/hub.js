'use strict';

// The page of the hub window, one for both systems. It knows nothing about
// files or addresses: it asks the host for the state and sends it the user's
// choices. The platform changes the stylesheet, a few texts (key@mac), the
// order of dialog buttons and where settings open; everything else is shared.
//
// The host puts window.HUB_START here before the page runs:
//   { os, page, tab, systemLanguage, settings, environment }
// page is "main" or "settings": on Windows settings are a view of the one
// window, on a Mac they are a second window with this same page.
// Questions go out as { id, action, args } and come back as { id, result };
// what the host says on its own comes as { event, ... }, see onEvent.
(() => {
  const TEXTS = window.HUB_TEXTS, ICONS = window.HUB_ICONS, MARKS = window.HUB_MARKS;
  const start = window.HUB_START || {};
  const mac = start.os === 'macos';
  const settingsPage = start.page === 'settings';
  const root = document.getElementById('app');
  const RUNNING = ['queued', 'downloading', 'replacing', 'installing', 'verifying'];
  const TABS = ['general', 'components', 'folders', 'updates', 'about'];
  const TAB_ICONS = { general: 'settings', components: 'list', folders: 'folder', updates: 'refresh', about: 'info' };
  const DEFAULT_ORDER = ['movielist', 'player', 'binder'];
  const WHOLE_FOLDERS = ['drive_root', 'profile', 'desktop', 'documents', 'downloads', 'extensions_root'];

  // How a finished operation is read. The files are in the folder but the browser
  // never ran them; the operation left nothing to do; anything else failed.
  const NOT_STARTED = ['CONFIRMATION_EXPIRED', 'CONFIRMATION_ABANDONED', 'RELOAD_VERSION_MISMATCH'];
  const CLOSED = ['RECOVERY_DISMISSED', 'SETUP_PATH_CHANGED', 'RECOVERED_AFTER_INTERRUPTION', 'SUITE_MANUAL_REPAIR_CONFIRMED'];

  // ---- the host ----

  const bridge = window.chrome.webview;
  const pending = new Map();
  let sequence = 0;
  function call(action, args) {
    return new Promise(resolve => {
      const id = String(++sequence);
      pending.set(id, resolve);
      bridge.postMessage({ id, action, args: args || {} });
    });
  }
  bridge.addEventListener('message', ({ data }) => {
    if (data.event) { onEvent(data); return; }
    const resolve = pending.get(data.id);
    pending.delete(data.id);
    if (resolve) resolve(data.result || { success: false, errorCode: 'HUB_ACTION_FAILED' });
  });

  function onEvent(data) {
    // Another window of the hub changed something, or the menu bar did.
    if (data.event === 'settings') { ui.settings = data.settings; repaint(); }
    else if (data.event === 'changed') load(false);
    else if (data.event === 'tab') openSettings(data.tab);
    else if (data.event === 'check') load(true);
    else if (data.event === 'updateAll') updateAll();
  }

  // ---- small tools ----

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

  // ---- what the page remembers ----

  const ui = {
    status: null, settings: start.settings, environment: start.environment, checking: false, checkedAt: null,
    expanded: new Set(), autoExpanded: new Set(), hiddenOpen: false, queue: [],
    // Rows whose action the host is still starting: asking a server may take long.
    starting: new Set(),
    view: settingsPage ? 'settings' : 'main', tab: start.tab || 'general', dialog: null, menu: null, fresh: null, stepsFor: null,
  };

  // ---- texts ----

  const language = () => (ui.settings.language !== 'system' ? ui.settings.language : start.systemLanguage === 'ru' ? 'ru' : 'en');
  const has = key => Object.hasOwn(TEXTS, key);
  function t(key, values) {
    const entry = (mac && TEXTS[key + '@mac']) || TEXTS[key];
    if (!entry) return key;
    return entry[language() === 'ru' ? 0 : 1].replace(/\{(\w+)\}/g, (_, name) => values?.[name] ?? '');
  }
  // A component's name as a title, inside a sentence, and the name people knew
  // before. On a Mac only a folder brought from elsewhere still has the old one.
  const nameOf = id => t('name.' + id);
  const nameIn = id => t(has(`name.${id}.in`) ? `name.${id}.in` : 'name.' + id);
  function formerOf(id, path) {
    const former = has(`name.${id}.former`) ? t(`name.${id}.former`) : null;
    return former && (!mac || path?.includes(former)) ? former : null;
  }
  const browserName = () => (ui.settings.browser === 'edge' ? 'Microsoft Edge' : 'Google Chrome');

  // "Checked at 14:20"; with the date when that was not today.
  function when(key, date) {
    const time = new Intl.DateTimeFormat(language(), { hour: 'numeric', minute: '2-digit' }).format(date);
    if (date.toDateString() === new Date().toDateString()) return t(key, { time });
    return t(key + '.on', { time, date: new Intl.DateTimeFormat(language(), { day: 'numeric', month: 'long' }).format(date) });
  }

  // What went wrong, in words. values are those of the host's answer: it names
  // components by their ids, and the page knows what they are called.
  function reason(code, values = {}) {
    if (/^HTTP_\d+$/.test(code || '')) return t('error.HTTP', { code: code.slice(5) });
    const detail = WHOLE_FOLDERS.includes(values.detail) ? 'whole' : values.detail
      || (code === 'FOLDER_WRONG_EXTENSION' && values.otherProductId ? 'other' : null);
    const key = [`error.${code}.${detail}`, 'error.' + code].find(has);
    if (!key) return t('error.unknown', { code: code || '?' });
    return t(key, {
      ...values, name: values.productId && nameIn(values.productId), other: values.otherProductId && nameIn(values.otherProductId),
      reason: has('error.' + values.reason) ? reason(values.reason) : values.reason,
    });
  }
  // A refusal on its own is a sentence, whatever case its text starts with.
  const sentence = text => (text.charAt(0).toUpperCase() + text.slice(1)).replace(/([^.!?…])$/, '$1.');
  const feedNote = code => note('quiet', t('note.feed', { reason: reason(code).replace(/\.$/, '') }));

  // ---- the state of a component: what a row, its details and the head show ----

  // tone: ok, quiet, info, busy, warn, bad. problem counts in the head.
  function describe(id) {
    const model = { id, name: nameOf(id), version: null, tone: 'ok', icon: 'check', line: '', action: null, notes: [], busy: false, progress: null, problem: false, update: false, installed: true };
    if (id === 'hub') describeHub(model);
    else if (id === 'player') describePlayer(model);
    else describeProduct(model);
    if (ui.starting.has(id) && !model.busy) Object.assign(model, { tone: 'busy', line: t('state.starting'), action: null, notes: [], busy: true, problem: false, update: false });
    return model;
  }

  const act = (label, run, extra) => ({ label, run, ...extra });
  const note = (tone, text, actions) => ({ tone, text, actions: actions || [] });
  const productOf = id => ui.status.products.find(product => product.id === id);

  // Windows writes the record for both browsers at once; on a Mac only the
  // browser chosen in the settings matters.
  const linkOf = product => (mac ? product.browsers?.find(link => link.browser === ui.settings.browser)?.state || 'missing'
    : product.registered ? 'registered' : 'missing');

  function describeProduct(model) {
    const id = model.id;
    const product = model.product = productOf(id);
    const operation = product.operation;
    const openExtensions = act(t('action.openExtensions'), () => run('openExtensionsPage', { browser: ui.settings.browser }));
    const update = act(t('action.update'), () => runRow(id, 'updateProduct', { productId: id }));
    const recover = (restore, done) => () => runRow(id, 'resolveRecovery', { productId: id, restore }, t(done));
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
          act(t('note.recovery.restore'), recover(true, 'done.recovered'), { primary: true }),
          act(t('note.recovery.keep'), recover(false, 'done.kept'))], { open: true });
      } else {
        push(0, 'bad', 'error', t('state.recovery.auto'), act(t('action.recover'), recover(true, 'done.recovered')), t('note.recovery.auto'));
      }
    }
    if (!product.configured) {
      const reinstall = act(t('action.reinstall'), () => runRow(id, 'installProduct', { productId: id, folder: product.path }));
      push(1, 'bad', 'error', t('state.folder'), reinstall, t('note.folder', { name: nameIn(id) }), [act(t('folder.change'), () => changeFolder(id))]);
    } else if (!ui.environment.needsInstall) {
      const connect = act(t('action.reconnect'), () => reconnect(product));
      const browser = browserName();
      switch (linkOf(product)) {
        case 'missing': push(2, 'bad', 'error', t('state.unregistered'), connect, t('note.unregistered')); break;
        case 'refused': push(2, 'bad', 'error', t('state.unregistered'), connect, t('note.refused')); break;
        case 'never_opened': push(2, 'warn', 'warning', t('state.neverOpened', { browser }), connect, t('note.neverOpened', { browser })); break;
        case 'absent': push(2, 'warn', 'warning', t('state.noBrowser', { browser }), act(t('action.chooseBrowser'), () => openSettings('general')), t('note.noBrowser')); break;
        case 'unknown': model.notes.push(note('quiet', t('note.linkUnknown'))); break;
      }
    }
    if (product.requiredHubVersion) {
      push(3, 'warn', 'warning', t('state.hubRequired', { version: product.latestVersion, hub: product.requiredHubVersion }),
        act(t('action.updateHub'), () => runRow('hub', 'updateHub')), t('note.hubRequired', { version: product.latestVersion, hub: product.requiredHubVersion }));
    }
    // After a first install the browser has nothing to restart yet: the steps come instead.
    const restarts = operation?.status === 'awaiting_confirmation' && !operation.fresh;
    if (restarts) {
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
    // MovieList does not tell the hub which folder its browser loads, so its
    // steps are shown only right after an install.
    const load = product.configured && !product.bindingVerified && !restarts
      && (id !== 'movielist' || Boolean(operation?.fresh && operation.status === 'succeeded'));
    if (load) {
      model.steps = true;
      push(6, 'info', 'browser', t('state.load'), act(t('action.howto'), () => toggle(id, true), { opens: true }), null, [], { browserStep: true, open: Boolean(operation && operation.fresh) });
    }
    states.sort((a, b) => a.order - b.order);
    model.notes.unshift(...states.filter(state => state.text).map(state => note(state.tone, state.text, state.actions)));
    if (operation && operation.errorCode === 'RECOVERED_AFTER_INTERRUPTION') model.notes.push(note('quiet', t('note.recovered')));
    if (product.feedError && product.feedError !== 'HUB_TOO_OLD') model.notes.push(feedNote(product.feedError));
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
    const install = act(t('action.installPlayer'), () => runRow('player', 'installPlayer'));
    const update = act(t('action.update'), () => runRow('player', 'updatePlayer'));
    model.version = player.version;
    model.update = Boolean(player.latestVersion && player.version && !player.needsFullSetup && compareVersions(player.latestVersion, player.version) > 0);
    if (isRunning(operation)) {
      const percent = operation.totalBytes ? Math.floor(100 * (operation.downloadedBytes || 0) / operation.totalBytes) : null;
      const version = operation.version || player.latestVersion;
      const line = operation.status === 'downloading' || operation.status === 'queued'
        ? t(percent === null ? 'state.downloading' : 'state.downloading.percent', { version, percent })
        : operation.status === 'verifying' ? t('state.verifying') : t('state.installing');
      return set('busy', 'refresh', line, null, { busy: true, progress: operation.status === 'downloading' ? percent : null, update: false, installed: player.installed });
    }
    if (operation && (operation.status === 'failed' || operation.status === 'recovery_required') && !CLOSED.includes(operation.errorCode)) {
      model.notes.push(note('bad', t('note.player.failed', { version: operation.version || player.latestVersion, reason: reason(operation.errorCode) }),
        [act(t('action.dismiss'), () => run('dismissComponent', { operationId: operation.operationId }))]));
      return set('bad', 'error', t('state.player.failed'), { ...(player.needsFullSetup ? install : update), label: t('action.retry') }, { problem: true, installed: player.installed });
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
    if (player.catalogError && player.catalogError !== 'CATALOG_NOT_PUBLISHED') model.notes.push(feedNote(player.catalogError));
    if (model.update) return set('info', 'update', t('state.update', { version: player.latestVersion }), update);
    if (!player.latestVersion) return set('quiet', 'offline', t('state.unchecked'), null);
    return set('ok', 'check', t(player.ready ? 'state.ok.running' : player.running === false ? 'state.ok.stopped' : 'state.ok'), null);
  }

  function describeHub(model) {
    const hub = model.hub = ui.status.hub;
    // A failure is over once that version is installed some other way.
    const operation = hub.operation && compareVersions(hub.operation.version, hub.installedVersion) > 0 ? hub.operation : null;
    const set = (tone, iconName, line, action, extra) => Object.assign(model, { tone, icon: iconName, line, action }, extra);
    const update = act(t('action.update'), () => runRow('hub', 'updateHub'));
    model.version = hub.installedVersion;
    model.update = hub.updateAvailable;
    if (isRunning(operation)) return set('busy', 'refresh', `${t('state.hub.running', { version: operation.version })}. ${t('note.hub.running')}`, null, { busy: true, update: false });
    if (hub.restartNeeded) {
      model.notes.push(note('info', t('note.hub.restart', { version: hub.installedVersion })));
      return set('info', 'info', t('state.hub.restart'), act(t('action.restart'), () => run('restartHub')), { update: false });
    }
    if (operation && (operation.status === 'failed' || operation.status === 'recovery_required')) {
      const retry = { ...update, label: t('action.retry') };
      const dismiss = act(t('action.dismiss'), () => run('dismissComponent', { operationId: operation.operationId }));
      if (operation.errorCode === 'HUB_REPLACE_DENIED') {
        model.notes.push(note('bad', reason('HUB_REPLACE_DENIED')), note('quiet', t('note.hub.byHand'), [act(t('folder.open'), () => run('showRefusedHub')), dismiss]));
        return set('bad', 'error', t('state.hub.denied'), retry, { problem: true, open: true });
      }
      model.notes.push(note('bad', t('note.hub.failed', { reason: reason(operation.errorCode) }), [dismiss]));
      return set('bad', 'error', t('state.hub.failed', { version: operation.version }), retry, { problem: true });
    }
    if (hub.updateAvailable) return set('info', 'update', t('state.update', { version: hub.latestVersion }), update);
    if (hub.feedError && hub.feedError !== 'HUB_KEY_MISSING') {
      model.notes.push(feedNote(hub.feedError));
      return set('quiet', 'offline', t('state.unchecked'), null);
    }
    return hub.latestVersion ? set('ok', 'check', t('state.ok'), null) : set('quiet', 'info', t('state.unchecked'), null);
  }

  // The host gives a player only where there is one for this system; it
  // matters only next to MovieList.
  function componentIds() {
    const known = ui.status.products.map(product => product.id);
    if (ui.status.player && (productOf('movielist')?.connected || ui.status.player.installed)) known.push('player');
    const order = [...ui.settings.order, ...DEFAULT_ORDER];
    return known.sort((a, b) => order.indexOf(a) - order.indexOf(b));
  }
  const isHidden = id => ui.settings.hidden.includes(id);

  // ---- actions ----

  function refused(code, values) { toast(sentence(reason(code, values)), { bad: true }); }

  async function run(action, args, done) {
    const result = await call(action, args);
    if (!result.success) refused(result.errorCode, result);
    else if (done) toast(done);
    load(false);
  }

  // An action of a row: the row says that it has begun, and until the answer
  // comes it takes no other. The rest of the window stays usable.
  async function runRow(id, action, args, done) {
    if (ui.starting.has(id)) return { success: false };
    if (ui.environment.needsInstall) { refused('HUB_NOT_INSTALLED'); return { success: false }; }
    ui.starting.add(id);
    render();
    const result = await call(action, args);
    ui.starting.delete(id);
    await load(false);
    render();
    if (!result.success) refused(result.errorCode, { productId: args?.productId, ...result });
    else if (done) toast(done);
    return result;
  }

  // One after another: the hub first when an extension waits for it,
  // otherwise last, because replacing the hub closes this window.
  function updatable() {
    const ids = [...componentIds(), 'hub'].filter(id => { const model = describe(id); return model.update && !model.problem && !model.busy; });
    const hubFirst = ids.includes('hub') && ui.status.products.some(product => product.requiredHubVersion);
    return hubFirst ? ['hub', ...ids.filter(id => id !== 'hub')] : ids;
  }
  function updateAll() {
    if (!ui.status || ui.queue.length) return;
    if (ui.environment.needsInstall) { refused('HUB_NOT_INSTALLED'); return; }
    ui.queue = updatable();
    advance();
    render();
  }
  async function advance() {
    while (ui.queue.length && ![...componentIds(), 'hub'].some(id => describe(id).busy)) {
      const id = ui.queue.shift();
      if (!describe(id).update) continue;
      const result = await runRow(id, id === 'hub' ? 'updateHub' : id === 'player' ? 'updatePlayer' : 'updateProduct', { productId: id });
      if (!result.success) ui.queue = [];
    }
  }

  async function changeFolder(id) {
    if (ui.environment.needsInstall) { refused('HUB_NOT_INSTALLED'); return; }
    const { path } = productOf(id);
    const former = formerOf(id, path);
    const name = nameIn(id) + (former ? ` (${t('name.former', { former })})` : '');
    const result = await call('chooseFolder', { title: t('host.pick.connect', { name }), initial: path || '' });
    if (result.success) await runRow(id, 'connectFolder', { productId: id, folder: result.path }, t('done.connected'));
  }

  // The hub writes its record again, and the system may refuse it again.
  async function reconnect(product) {
    const result = await runRow(product.id, 'connectFolder', { productId: product.id, folder: product.path });
    if (!result.success) return;
    if (['registered', 'unknown'].includes(linkOf(productOf(product.id)))) toast(t('done.linked'));
    else { toast(t('state.unregistered') + '.', { bad: true }); toggle(product.id, true); }
  }

  async function installHub() {
    if (ui.starting.has('app')) return;
    ui.starting.add('app');
    render();
    const result = await call('installHub');
    // On success the installed hub opens and this window closes.
    if (result.success) return;
    ui.starting.delete('app');
    render();
    refused(result.errorCode, result);
  }

  function toggle(id, open) {
    const next = open === undefined ? !ui.expanded.has(id) : open;
    if (next) { ui.expanded.add(id); ui.fresh = id; }
    else { ui.expanded.delete(id); if (ui.stepsFor === id) ui.stepsFor = null; }
    render();
    ui.fresh = null;
  }

  // Only what changed goes to the host: the other window may change the rest.
  function saveSettings(change) {
    ui.settings = { ...ui.settings, ...change };
    render();
    return call('saveSettings', change);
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

  // ---- short messages ----

  // It stays out of the painting below: a repaint must not read it aloud again.
  const toastPlace = el('div', { class: 'toast-place', role: 'status', 'aria-live': 'polite' });
  let toastTimer = 0;
  function toast(text, { bad, undo } = {}) {
    clearTimeout(toastTimer);
    const close = () => toastPlace.replaceChildren();
    toastPlace.replaceChildren(el('div', { class: 'toast' + (bad ? ' bad' : '') }, icon(bad ? 'error' : 'check'), el('span', {}, text),
      undo && link(t('action.undo'), () => { close(); undo(); }, 'undo')));
    toastTimer = setTimeout(close, bad ? 9000 : undo ? 7000 : 4000);
  }

  // ---- small parts ----

  function button(action, { kind, key } = {}) {
    return el('button', { class: 'button' + (kind ? ' ' + kind : ''), type: 'button', 'data-key': key, onclick: action.run }, action.label);
  }
  const iconButton = (iconName, label, run, key, extra) =>
    el('button', { class: 'icon-button', type: 'button', 'aria-label': label, title: label, 'data-key': key, onclick: run, ...extra }, icon(iconName));
  const link = (label, run, key) => el('button', { class: 'link', type: 'button', onclick: run, 'data-key': key }, label);
  // A repaint makes new nodes; the negative delay lets a turning one turn on.
  function inStep(node, period) { node.style.animationDelay = -(performance.now() % period) + 'ms'; return node; }
  const spinner = () => inStep(el('span', { class: 'spinner', 'aria-hidden': 'true' }), 900);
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
    return el('div', { class: 'path-line' },
      el('span', { class: 'path', title: path }, breakable(path)),
      el('span', { class: 'path-actions' },
        iconButton('copy', t('folder.copy'), () => run('copyText', { text: path }, t('done.copied')), 'copy-' + id),
        iconButton('folder', t('folder.open'), () => run('openFolder', { target: id }), 'open-' + id)));
  }

  // ---- rows ----

  function rowMenu(model) {
    const { id, product } = model;
    const items = [];
    const add = (label, iconName, run, extra) => items.push({ label, iconName, run, ...extra });
    if (id === 'hub') {
      add(t('about.report.button'), 'copy', copyReport);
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
      if (!model.busy) add(t('menu.howto'), 'help', () => { ui.stepsFor = id; toggle(id, true); });
      add(t('menu.extensions'), 'browser', () => run('openExtensionsPage', { browser: ui.settings.browser }));
      if (model.rollback && !model.busy) add(t('menu.rollback', { version: model.rollback }), 'rollback', () => openRollback(id));
    }
    if (product && !product.connected && !model.busy) add(t('folder.connect'), 'folder', () => changeFolder(id));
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
  const copyReport = () => run('copyReport', {}, t('done.report'));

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
    if (product && product.connected) {
      fact(t('details.folder'), pathLine(id, product.path));
      if (formerOf(id, product.path)) fact(t('details.former'), formerOf(id, product.path));
    }
    if (id === 'player' && model.player.installPath) {
      fact(t('details.folder'), pathLine(id, model.player.installPath));
      fact(t('details.service'), model.player.running ? t('details.service.running', { port: model.player.port }) : t('details.service.stopped'));
    }
    if (model.rollback && !model.busy) {
      fact(t('details.previous'), el('div', { class: 'path-line' }, el('span', {}, t('details.previous.text', { version: model.rollback })),
        button(act(t('menu.rollback', { version: model.rollback }), () => openRollback(id)), { kind: 'small', key: 'rollback-' + id })));
    }
    if (product?.notes && (product.updateAvailable || product.operation?.status === 'awaiting_confirmation' && !product.operation.fresh))
      fact(t('details.notes', { version: product.latestVersion }), el('p', { class: 'release-notes' }, product.notes));
    if (facts.length) parts.push(el('dl', { class: 'facts' }, facts));
    return parts;
  }

  function row(id, context) {
    const model = context.models.get(id);
    if (ui.queue.includes(id) && !model.busy) Object.assign(model, { line: t('state.queued'), tone: 'quiet', icon: 'update', action: null });
    // A decision and the steps after an install open by themselves, once.
    const openKey = `${id}:${model.line}`;
    if (model.open && !ui.autoExpanded.has(openKey)) { ui.autoExpanded.add(openKey); ui.expanded.add(id); }
    const content = details(model);
    const expandable = content.length > 0;
    const open = expandable && ui.expanded.has(id);
    const panel = `details-${id}`;
    const menu = event => { event.preventDefault(); openMenu(rowMenu(model), event.type === 'contextmenu' && event.clientX ? { x: event.clientX, y: event.clientY } : event.currentTarget, 'more-' + id); };
    const primary = model.action && (context.primaryId === id || (context.welcome && !model.installed));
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
    if (percent === null) return inStep(fill, 1500);
    fill.style.inlineSize = percent + '%';
    return fill;
  }

  // ---- main view ----

  const checkedText = () => (ui.checking ? t('checked.now') : ui.checkedAt ? when('checked.at', ui.checkedAt) : '');

  function summary(models) {
    const all = [...models.values()];
    const problems = all.filter(model => model.problem).length;
    const updates = updatable().length;
    const connected = ui.status.products.some(product => product.connected);
    const offline = ui.status.products.every(product => product.feedError && product.feedError !== 'HUB_TOO_OLD');
    const checked = checkedText();
    if (isRunning(ui.status.hub.operation)) return [t('summary.selfupdate'), t('note.hub.running')];
    if (all.some(model => model.busy)) return [t(all.some(model => model.busy && !model.installed) ? 'summary.installing' : 'summary.working'), checked];
    if (problems) return [t('summary.problems', { count: problems }), checked];
    if (!connected) return [t('summary.none'), offline ? (ui.checking ? checked : t('checked.never')) : t('checked.first')];
    if (offline) return [t('summary.offline'), ui.checking || !ui.checkedAt ? checked : when('checked.offline', ui.checkedAt)];
    if (all.some(model => model.browserStep)) return [t('summary.browser'), checked];
    if (updates) return [t('summary.updates', { count: updates }), checked];
    return [t('summary.ok'), checked];
  }

  function head(models) {
    const [title, sub] = summary(models);
    const many = updatable().length > 1 && ![...models.values()].some(model => model.busy) && !ui.queue.length;
    const check = iconButton('refresh', `${t('action.check')} (${mac ? '⌘R' : 'F5'})`, () => load(true), 'check', { disabled: ui.checking });
    if (ui.checking) { check.classList.add('spinning'); inStep(check.firstChild, 1000); }
    if (announcer.textContent !== title) announcer.textContent = title;
    return el('header', { class: 'head', 'data-drag': mac },
      el('div', { class: 'head-text' },
        // The title bar of Windows already carries the name; macOS shows the name and the state together.
        mac ? [el('h1', {}, 'Extension Hub'), el('p', {}, title)] : [el('h1', {}, title), el('p', {}, sub)]),
      el('div', { class: 'head-actions' },
        many && button(act(t('action.updateAll'), updateAll), { kind: 'primary', key: 'all' }),
        check,
        !mac && iconButton('settings', `${t('action.settings')} (Ctrl+,)`, () => openSettings(), 'settings')));
  }

  function hiddenBlock(hidden, context) {
    if (!hidden.length) return null;
    const names = hidden.map(nameIn).join(', ');
    const models = hidden.map(id => context.models.get(id));
    const bad = models.find(model => model.problem);
    const text = bad ? t('hidden.problem', { name: nameIn(bad.id), state: bad.line.charAt(0).toLowerCase() + bad.line.slice(1) })
      : models.some(model => model.busy) ? t('hidden.working', { names })
        : models.some(model => model.update) ? t('hidden.updates', { names }) : t('hidden.title', { names });
    return el('section', { class: 'hidden' + (ui.hiddenOpen ? ' open' : '') },
      el('button', { class: 'hidden-head', type: 'button', 'aria-expanded': String(ui.hiddenOpen), 'data-key': 'hidden', 'data-tone': bad ? bad.tone : 'quiet', onclick: () => { ui.hiddenOpen = !ui.hiddenOpen; render(); } },
        icon(bad ? TONE_ICONS[bad.tone] : 'eyeOff'), el('span', {}, text), icon('chevron', 'chevron')),
      ui.hiddenOpen && el('ul', { class: 'group' }, hidden.map(id => row(id, context))));
  }

  function mainView() {
    const ids = componentIds();
    const models = new Map([...ids, 'hub'].map(id => [id, describe(id)]));
    const visible = ids.filter(id => !isHidden(id)), hidden = ids.filter(isHidden);
    const { needsInstall, installBusy, firstRun } = ui.environment;
    const connected = ui.status.products.some(product => product.connected);
    // One primary button in the window: "update all" when it is shown, otherwise
    // the worst row that has an action. At the start both extensions are equal,
    // and a move to Applications comes before everything.
    const rank = { bad: 0, warn: 1, info: 2 };
    const acting = [...visible, 'hub'].map(id => models.get(id)).filter(model => model.action && model.tone in rank);
    acting.sort((a, b) => rank[a.tone] - rank[b.tone]);
    const ownButton = acting.some(model => model.open && model.action.opens && ui.expanded.has(model.id));
    const context = { models, primaryId: needsInstall || updatable().length > 1 || ownButton || !connected ? null : acting[0]?.id, welcome: !connected && !needsInstall };
    return [head(models),
      el('div', { class: 'scroll' }, el('div', { class: 'content' },
        !mac || connected ? null : el('p', { class: 'lead' }, summary(models)[1]),
        installBusy && infoBar('warn', t('note.busyInstall')),
        needsInstall && (ui.starting.has('app') ? el('div', { class: 'info' }, spinner(), el('p', { class: 'info-text' }, t('note.installing')))
          : infoBar('warn', t(connected ? 'note.install.mac' : 'note.welcome.mac'), [act(t('note.welcome.install'), installHub, { primary: true })], 'move')),
        !mac && firstRun && !connected && infoBar('quiet', t('note.welcome.win')),
        visible.length ? el('ul', { class: 'group' }, visible.map(id => row(id, context)))
          : el('p', { class: 'empty' }, t('hidden.all')),
        hiddenBlock(hidden, context),
        el('ul', { class: 'group hub-group' }, row('hub', context)),
        mac && connected && el('p', { class: 'foot' }, checkedText())))];
  }

  // ---- settings ----

  function openSettings(tab) {
    if (mac && !settingsPage) { call('openSettings', { tab: tab || null }); return; }
    ui.tab = tab || (ui.view === 'settings' ? ui.tab : 'general');
    ui.view = 'settings';
    render();
    focusKey('tab-' + ui.tab);
  }
  function closeSettings() {
    if (settingsPage) { call('closeSettings'); return; }
    ui.view = 'main';
    render();
    focusKey('settings');
  }

  function setting(label, text, control) {
    return el('li', { class: 'setting' }, el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, label), text && el('span', { class: 'muted' }, text)),
      el('div', { class: 'setting-control' }, control));
  }
  function select(key, choices, label) {
    return el('span', { class: 'select' },
      el('select', { 'aria-label': label, 'data-key': 'set-' + key, onchange: event => saveSettings({ [key]: event.target.value }) },
        choices.map(([id, text]) => el('option', { value: id, selected: id === ui.settings[key] }, text))),
      icon(mac ? 'updown' : 'chevron'));
  }
  function toggleSwitch(checked, label, change, key) {
    return el('label', { class: 'switch' }, mac ? null : el('span', { class: 'switch-text', 'aria-hidden': 'true' }, t(checked ? 'switch.on' : 'switch.off')),
      el('input', { type: 'checkbox', role: 'switch', checked, 'aria-label': label, 'data-key': key, onchange: event => change(event.target.checked) }));
  }

  // Where a dragged row would land is shown by a line before or after the one under it.
  function draggable(id, index, ids) {
    const at = () => ids.indexOf(ui.dragged);
    return {
      draggable: 'true', 'data-id': id,
      ondragstart: event => { ui.dragged = id; event.dataTransfer.effectAllowed = 'move'; event.dataTransfer.setData('text/plain', id); event.currentTarget.classList.add('dragged'); },
      ondragend: () => { ui.dragged = null; render(); },
      ondragover: event => {
        if (!ui.dragged) return;
        event.preventDefault();
        event.currentTarget.classList.toggle('drop-after', at() < index);
        event.currentTarget.classList.toggle('drop-before', at() > index);
      },
      ondragleave: event => event.currentTarget.classList.remove('drop-after', 'drop-before'),
      ondrop: event => {
        event.preventDefault();
        if (!ui.dragged || ui.dragged === id) return;
        const order = ids.filter(item => item !== ui.dragged);
        order.splice(index, 0, ui.dragged);
        ui.dragged = null;
        saveSettings({ order });
      },
    };
  }

  const PAGES = {
    general: () => [el('ul', { class: 'group' },
      setting(t('set.language'), null, select('language', ['system', 'ru', 'en'].map(id => [id, t('set.language.' + id)]), t('set.language'))),
      setting(t('set.theme'), null, select('theme', ['system', 'light', 'dark'].map(id => [id, t('set.theme.' + id)]), t('set.theme'))),
      setting(t('set.browser'), t('set.browser.text'), select('browser', [['chrome', 'Google Chrome'], ['edge', 'Microsoft Edge']], t('set.browser'))))],

    components: () => {
      const ids = componentIds();
      const changed = ui.settings.hidden.length || ids.join() !== DEFAULT_ORDER.filter(id => ids.includes(id)).join();
      return [el('p', { class: 'muted page-text' }, t('set.components.text')),
        el('ul', { class: 'group sortable' }, ids.map((id, index) => {
          const model = describe(id);
          return el('li', { class: 'setting', ...draggable(id, index, ids) },
            el('span', { class: 'grip', title: t('set.drag') }, icon('grip')), mark(id),
            el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, model.name), el('span', { class: 'muted' }, model.line)),
            el('div', { class: 'setting-control' },
              iconButton('up', `${t('menu.up')}: ${model.name}`, () => move(id, -1), 'up-' + id, { disabled: index === 0 }),
              iconButton('down', `${t('menu.down')}: ${model.name}`, () => move(id, 1), 'down-' + id, { disabled: index === ids.length - 1 }),
              toggleSwitch(!isHidden(id), t('set.components.show', { name: nameIn(id) }), on => (on ? unhide(id) : saveSettings({ hidden: [...ui.settings.hidden, id] })), 'show-' + id)));
        })),
        el('div', { class: 'page-foot' }, el('p', { class: 'muted' }, t('set.components.hub')),
          button(act(t('set.components.reset'), () => saveSettings({ hidden: [], order: [] })), { key: 'reset', kind: changed ? '' : 'idle' }))];
    },

    folders: () => [el('p', { class: 'muted page-text' }, t('set.folders.text')),
      el('ul', { class: 'group' }, componentIds().map(id => {
        const model = describe(id);
        const path = id === 'player' ? model.player.installPath : model.product.path;
        const former = formerOf(id, path);
        return el('li', { class: 'setting folder' }, mark(id),
          el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, model.name, former && ' ', former && el('span', { class: 'former' }, t('name.former', { former }))), path ? pathLine(id, path) : el('span', { class: 'muted' }, model.line)),
          id === 'player' || model.busy ? null : el('div', { class: 'setting-control' }, path
            ? button(act(t('folder.changeShort'), () => changeFolder(id)), { key: 'folder-' + id })
            : button(act(t('action.install'), () => openInstall(id)), { key: 'folder-' + id })));
      }))],

    updates: () => {
      // Only what obeys the switch has one: an extension says so itself (Engine/AutoUpdates.cs).
      const switches = ui.status.autoUpdates;
      const ids = componentIds().filter(id => id in switches && describe(id).installed);
      return [el('p', { class: 'muted page-text' }, t('set.auto.text')),
        ids.length > 0 && el('h2', { class: 'group-title' }, t('set.auto')),
        el('ul', { class: 'group' }, ids.map(id => el('li', { class: 'setting' }, mark(id),
          el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, nameOf(id)), el('span', { class: 'muted' }, t(switches[id] ? 'set.auto.on' : 'set.auto.off'))),
          el('div', { class: 'setting-control' }, toggleSwitch(switches[id], `${t('set.auto')}: ${nameOf(id)}`, value => run('setAutoUpdate', { id, value }), 'auto-' + id)))),
        el('li', { class: 'setting' }, mark('hub'), el('div', { class: 'setting-text' }, el('span', { class: 'setting-label' }, nameOf('hub')), el('span', { class: 'muted' }, t('set.auto.hub'))))),
        el('div', { class: 'page-foot' }, el('p', { class: 'muted' }, checkedText()),
          button(act(t('set.check'), () => load(true)), { key: 'check-now' }))];
    },

    about: () => {
      const hub = describe('hub');
      return [el('div', { class: 'about' }, mark('hub'), el('div', { class: 'about-text' }, el('span', { class: 'about-name' }, 'Extension Hub'),
        el('span', { class: 'muted' }, `${t('about.version', { version: ui.status.hub.version })}. ${hub.line}`)),
        hub.action && button(hub.action, { key: 'about-update', kind: 'primary' })),
      el('ul', { class: 'group' },
        setting(t('about.report'), t('about.report.text'), button(act(t('about.report.button'), copyReport), { key: 'report' })),
        setting(t('about.logs'), t('about.logs.text'), button(act(t('about.logs.button'), () => run('openFolder', { target: 'logs' })), { key: 'logs' })),
        setting(t('about.releases'), t('about.releases.text'), button(act(t('about.releases.button'), () => run('openReleases')), { key: 'releases' }))),
      // There is nothing to remove before it is installed.
      !ui.environment.needsInstall && el('ul', { class: 'group' }, setting(t('about.remove'), t('about.remove.text'), button(act(t('about.remove.button'), openRemove), { key: 'remove', kind: 'danger' })))];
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
      el('header', { class: 'head settings-head', 'data-drag': mac },
        !mac && iconButton('back', t('settings.back'), closeSettings, 'back'),
        el('h1', {}, mac ? t('settings.' + ui.tab) : t('settings.title'))),
      el('div', { class: 'settings-body' }, tabs,
        el('div', { class: 'scroll' }, el('div', { class: 'content page', role: 'tabpanel', id: 'settings-page', 'aria-labelledby': 'tab-' + ui.tab },
          !mac && el('h2', { class: 'page-title' }, t('settings.' + ui.tab)), PAGES[ui.tab]()))),
    ];
  }

  // ---- dialogs ----

  function openInstall(id) {
    if (ui.environment.needsInstall) { refused('HUB_NOT_INSTALLED'); return; }
    openDialog({ kind: 'install', id, folder: null, error: null });
  }
  const openRollback = id => openDialog({ kind: 'rollback', id });
  const openRemove = () => openDialog({ kind: 'remove' });
  function openDialog(dialog) { ui.dialog = dialog; render(); }
  function closeDialog() { const { back } = ui.dialog; ui.dialog = null; render(); if (back) focusKey(back); }

  const DIALOGS = {
    install(dialog) {
      const { id } = dialog;
      const product = productOf(id);
      const name = nameIn(id), place = dialog.folder || product.defaultPath, former = formerOf(id, place);
      const choose = async () => {
        const picked = await call('chooseFolder', { title: t('host.pick.install', { name }) });
        if (!picked.success) return;
        const target = await call('installTarget', { productId: id, folder: picked.path });
        if (target.success) Object.assign(dialog, { folder: target.path, error: null });
        else dialog.error = sentence(reason(target.errorCode, { productId: id, ...target }));
        render();
      };
      return {
        title: t('install.title', { name }),
        body: [el('p', {}, product.latestVersion ? t('install.text', { version: product.latestVersion }) : t('install.text.noVersion')),
          el('div', { class: 'path-field' }, el('span', { class: 'path' }, breakable(place)), button(act(t('install.change'), choose), { key: 'choose' })),
          former && place.includes(former) && el('p', { class: 'muted' }, t('install.former', { former })),
          dialog.folder && link(t('install.reset'), () => { Object.assign(dialog, { folder: null, error: null }); render(); }, 'install-reset'),
          dialog.error && infoBar('bad', dialog.error),
          product.feedError && !product.latestVersion && infoBar('warn', feedNote(product.feedError).text),
          product.foreignState && infoBar('warn', t('note.foreign')),
          el('p', { class: 'muted' }, t('install.next')),
          link(t('install.connect'), () => { closeDialog(); changeFolder(id); }, 'install-connect')],
        primary: act(t('install.button'), () => {
          closeDialog();
          if (ui.view === 'settings' && !mac) closeSettings();
          runRow(id, 'installProduct', { productId: id, folder: dialog.folder || '' });
        }),
      };
    },
    rollback({ id }) {
      const { rollback: version, version: current } = describe(id);
      return {
        alert: true, title: t('rollback.title', { name: nameIn(id), version }),
        body: [el('p', {}, t('rollback.text', { current }))],
        primary: act(t('rollback.button'), () => { closeDialog(); runRow(id, 'rollback', { productId: id }, t('done.rolledback', { version })); }),
      };
    },
    remove() {
      return {
        alert: true, title: t('remove.title'), danger: true,
        body: [el('p', {}, t('remove.text')), ui.status.player?.installed && el('p', { class: 'muted' }, t('remove.player'))],
        // The hub closes this window and says itself how it went.
        primary: act(t('remove.button'), () => { closeDialog(); run('removeHub'); }),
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
    const items = [...event.currentTarget.querySelectorAll('button')];
    const edge = event.shiftKey ? items[0] : items.at(-1);
    if (document.activeElement === edge) { event.preventDefault(); (event.shiftKey ? items.at(-1) : items[0]).focus(); }
  }

  // ---- menus ----

  function openMenu(items, anchor, backKey) {
    closeMenu();
    const node = el('div', { class: 'menu', role: 'menu', tabindex: '-1' }, items.map(item => item === '-' ? el('div', { class: 'menu-line', role: 'separator' })
      : el('button', { class: 'menu-item', role: 'menuitem', type: 'button', tabindex: '-1', disabled: item.disabled, onclick: () => { closeMenu(true); item.run(); } },
        mac ? null : el('span', { class: 'menu-icon' }, item.iconName && icon(item.iconName)), el('span', { class: 'menu-label' }, item.label))));
    root.append(node);
    const size = node.getBoundingClientRect();
    const box = anchor instanceof Element ? anchor.getBoundingClientRect() : null;
    const left = box ? box.right - size.width : anchor.x;
    let top = box ? box.bottom + 4 : anchor.y;
    if (top + size.height > innerHeight - 8) top = box ? box.top - size.height - 4 : innerHeight - 8 - size.height;
    node.style.left = Math.max(8, Math.min(left, innerWidth - 8 - size.width)) + 'px';
    node.style.top = Math.max(4, Math.min(top, innerHeight - 4 - size.height)) + 'px';
    ui.menu = { node, backKey };
    const enabled = [...node.querySelectorAll('.menu-item:not(:disabled)')];
    node.addEventListener('keydown', event => {
      const at = enabled.indexOf(document.activeElement);
      const next = { ArrowDown: enabled[(at + 1) % enabled.length], ArrowUp: enabled.at(at < 1 ? -1 : at - 1), Home: enabled[0], End: enabled.at(-1) }[event.key];
      if (next) { event.preventDefault(); next.focus(); }
      if (event.key === 'Escape' || event.key === 'Tab') { event.preventDefault(); event.stopPropagation(); closeMenu(true); }
    });
    node.addEventListener('pointermove', event => { const item = event.target.closest('.menu-item:not(:disabled)'); if (item && item !== document.activeElement) item.focus({ preventScroll: true }); });
    const byKeyboard = box && anchor.matches(':focus-visible');
    (byKeyboard ? enabled[0] : node).focus({ preventScroll: true });
  }
  function closeMenu(restore) {
    if (!ui.menu) return;
    const { node, backKey } = ui.menu;
    ui.menu = null;
    node.remove();
    if (restore) focusKey(backKey);
    if (late) render();
  }

  // ---- painting ----

  const announcer = el('p', { class: 'aside', role: 'status' });
  root.append(announcer, toastPlace);
  const dark = matchMedia('(prefers-color-scheme: dark)');

  function paintFrame() {
    const html = document.documentElement;
    const theme = ui.settings.theme !== 'system' ? ui.settings.theme : dark.matches ? 'dark' : 'light';
    html.dataset.os = mac ? 'mac' : 'win';
    html.dataset.theme = theme;
    html.style.colorScheme = theme;
    html.lang = language();
  }

  const focused = () => (root.contains(document.activeElement) ? document.activeElement : null);
  function focusKey(key) { root.querySelector(`[data-key="${CSS.escape(key)}"]`)?.focus({ preventScroll: true }); }

  // What the person is in the middle of must not be painted over by news from
  // the host: an open menu, a list of choices, a row being dragged.
  let late = false;
  const inHand = () => Boolean(ui.menu || ui.dragged || focused()?.tagName === 'SELECT');
  function repaint() { if (inHand()) late = true; else render(); }

  function render() {
    paintFrame();
    if (!ui.status) return;
    late = false;
    closeMenu();
    const key = focused()?.dataset.key;
    const visible = Boolean(key && document.activeElement.matches(':focus-visible'));
    const place = ui.view === 'settings' ? ui.tab : 'main';
    const scroll = root.dataset.page === place ? root.querySelector('.scroll')?.scrollTop : 0;
    const view = el('div', { class: 'view' }, ui.view === 'settings' ? settingsView() : mainView());
    const dialog = ui.dialog && dialogView();
    view.inert = Boolean(dialog);
    root.querySelectorAll(':scope > :is(.view, .scrim)').forEach(node => node.remove());
    root.prepend(...[view, dialog].filter(Boolean));
    root.dataset.page = place;
    root.querySelector('.scroll').scrollTop = scroll;
    if (ui.dialog && !ui.dialog.shown) {
      Object.assign(ui.dialog, { shown: true, back: key });
      focusKey(ui.dialog.kind === 'remove' ? 'dialog-cancel' : 'dialog-primary');
    } else if (key) {
      focusKey(key);
      if (visible) focused()?.classList.add('keep-focus');
    }
    tellHost();
  }

  // The settings window of a Mac is as high as its page; "Update all" in the
  // menu bar works only when there is something to update.
  let told = '';
  function tellHost() {
    if (!mac) return;
    const message = settingsPage
      ? ['resizeSettings', { height: Math.ceil(Math.max(root.querySelector('.content').getBoundingClientRect().bottom + root.querySelector('.scroll').scrollTop, ui.dialog ? root.querySelector('.dialog').offsetHeight + 48 : 0)) }]
      : ['updatable', { count: ui.queue.length ? 0 : updatable().length }];
    const text = JSON.stringify(message);
    if (text !== told) call(...message);
    told = text;
  }

  // ---- the state from the host ----

  // Answers may overtake each other: a check of the servers takes long, and a
  // row's button must not wait for it. Only a newer answer replaces what is shown.
  let timer = 0, asked = 0, shown = 0, seen = '';
  async function load(refresh) {
    if (refresh && ui.checking) return;
    clearTimeout(timer);
    if (refresh) { ui.checking = true; repaint(); }
    const ticket = ++asked;
    const status = await call('status', { refresh });
    if (refresh) ui.checking = false;
    if (ticket < shown) { if (refresh) { seen = ''; await load(false); } return; }
    shown = ticket;
    if (status.success) {
      ui.status = status;
      if (status.checkedAt) ui.checkedAt = new Date(status.checkedAt);
    } else if (!ui.status) {
      root.querySelector(':scope > .view')?.remove();
      root.prepend(el('div', { class: 'view' }, el('div', { class: 'content failed' }, infoBar('bad', reason(status.errorCode), [act(t('action.retry'), () => load(false))]))));
    }
    const text = JSON.stringify(status);
    if (text !== seen || refresh) repaint();
    seen = text;
    clearTimeout(timer);
    const busy = ui.status && (ui.queue.length || [...componentIds(), 'hub'].some(id => describe(id).busy));
    timer = setTimeout(() => load(false), busy ? 1500 : 15000);
    if (ui.queue.length) advance();
  }

  // ---- keyboard and mouse ----

  document.addEventListener('keydown', event => {
    // On a Mac ⌘R and ⌘, belong to the menu bar.
    if (event.key === 'F5' || (!mac && event.ctrlKey && event.code === 'KeyR')) { event.preventDefault(); load(true); return; }
    if (!mac && event.ctrlKey && event.code === 'Comma') { event.preventDefault(); if (!ui.dialog) openSettings(); return; }
    if (event.key === 'Escape') {
      if (ui.dialog) closeDialog();
      else if (ui.view === 'settings') closeSettings();
      return;
    }
    if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && focused()?.closest('.row-main')) {
      const rows = [...root.querySelectorAll('.row')];
      const next = rows[rows.indexOf(focused().closest('.row')) + (event.key === 'ArrowDown' ? 1 : -1)];
      if (next) { event.preventDefault(); next.querySelector('button.row-head, .row-actions button').focus(); }
    }
  });
  document.addEventListener('pointerdown', event => { if (ui.menu && !ui.menu.node.contains(event.target)) closeMenu(); });
  // The browser's own menu (Reload, Back) has no place here.
  document.addEventListener('contextmenu', event => event.preventDefault());
  // A list that was open while news came is painted again once it is closed.
  for (const name of ['change', 'focusout']) document.addEventListener(name, () => setTimeout(() => { if (late && !inHand()) render(); }));
  if (mac) {
    // The window can be moved by its head under a question too, as with a sheet.
    const onHead = event => event.button === 0 && (event.target.closest('[data-drag]') && !event.target.closest('button') || event.target.matches('.scrim') && event.clientY < 52);
    document.addEventListener('mousedown', event => { if (onHead(event)) call(event.detail === 2 ? 'zoomWindow' : 'dragWindow'); });
  }
  dark.addEventListener('change', paintFrame);
  window.addEventListener('focus', () => { if (ui.status) load(false); });

  paintFrame();
  // What is on the disk at once, then what the servers say.
  load(false).then(() => { if (!settingsPage) load(true); });
})();
