'use strict';

// Mockup only: a pretend host. It answers the actions of HubWindow.RunAction
// (and the new ones listed in docs/design/README.md) and plays the updates out
// with timers, so the window can be clicked through. Nothing touches the disk.
(() => {
  const PATHS = {
    win: { movielist: 'C:\\Users\\user\\AppData\\Local\\MovieList\\Extension', binder: 'C:\\Users\\user\\AppData\\Local\\Binder\\Extension', player: 'C:\\Program Files\\MediaPlayer Suite', own: 'D:\\Programs\\Browser\\MovieList', },
    mac: { movielist: '/Users/user/Extension Hub/MovieList', binder: '/Users/user/Extension Hub/Binder', own: '/Users/user/Extensions/MovieList' },
  };
  const NOTES = {
    movielist: null,
    binder: { ru: 'Колода открывается быстрее, подсказки больше не закрывают карты, исправлен перенос длинных названий.', en: 'The deck opens faster, hints no longer cover the cards, and long names wrap correctly.' },
  };

  const STATES = [
    ['idle', 'Всё обновлено'],
    ['firstrun', 'Первый запуск'],
    ['first', 'Второе расширение не установлено'],
    ['loadsteps', 'Установлено, осталось загрузить'],
    ['updates', 'Есть обновления'],
    ['working', 'Идёт обновление'],
    ['trouble', 'Сбои: прервалось, не установилось'],
    ['expired', 'Новая версия не запускалась'],
    ['rolledback', 'Откат, пустая папка, новое окно хаба'],
    ['player', 'Плеер повреждён'],
    ['noplayer', 'Плеер не установлен'],
    ['selfupdate', 'Хаб обновляет себя'],
    ['offline', 'Нет интернета'],
    ['empty', 'Первый запуск без интернета'],
    ['hidden', 'Скрытый Binder в порядке'],
    ['hiddentrouble', 'Скрытый Binder со сбоем'],
    ['hiddenall', 'Скрыто всё'],
  ];

  function build(name, os) {
    const paths = PATHS[os];
    const base = { connected: true, configured: true, registered: true, updateAvailable: false, feedError: null, requiredHubVersion: null, bindingVerified: true, skippedVersion: null, foreignState: false, notes: null, operation: null, canRollback: false, rollbackVersion: null };
    const movieList = { ...base, id: 'movielist', folderName: 'MovieList', path: paths.movielist, defaultPath: paths.movielist, installedVersion: '1.8.4', latestVersion: '1.8.4', hasPlayer: true };
    const binder = { ...base, id: 'binder', folderName: 'Binder', path: paths.binder, defaultPath: paths.binder, installedVersion: '0.3.2', latestVersion: '0.3.2', hasPlayer: false };
    const hub = { version: '2.1.1', installedVersion: '2.1.1', latestVersion: '2.1.1', updateAvailable: false, feedError: null, restartNeeded: false, operation: null };
    const player = os === 'mac' ? null : { installed: true, installPath: paths.player, version: '1.4.0', status: 'installed', running: true, ready: true, port: 8765, latestVersion: '1.4.0', needsFullSetup: false, catalogError: null, operation: null };
    const world = { products: [movieList, binder], hub, player, settings: {}, environment: { installBusy: false, firstRun: false, needsInstall: false }, offline: false };
    const operation = (status, version, more) => ({ operationId: 'a1', status, version, errorCode: null, manual: false, fresh: false, ...more });
    const absent = product => Object.assign(product, { connected: false, configured: false, registered: false, path: null, installedVersion: null, bindingVerified: false });
    const older = (product, latest) => Object.assign(product, { latestVersion: latest, updateAvailable: true, notes: NOTES[product.id] });
    const noPlayer = () => player && Object.assign(player, { installed: false, version: null, installPath: null, status: 'not_installed', running: undefined, ready: false, needsFullSetup: true });
    const cut = product => Object.assign(product, { latestVersion: null, feedError: 'NETWORK_UNAVAILABLE' });

    switch (name) {
      case 'firstrun': absent(movieList); absent(binder); noPlayer(); world.environment = { installBusy: false, firstRun: true, needsInstall: os === 'mac' }; break;
      case 'first': absent(binder); break;
      case 'loadsteps':
        Object.assign(binder, { bindingVerified: false, operation: operation('succeeded', '0.3.2', { fresh: true }) }); break;
      case 'updates':
        older(movieList, '1.9.0'); older(binder, '0.4.0'); if (player) player.latestVersion = '1.5.0';
        Object.assign(hub, { latestVersion: '2.2.0', updateAvailable: true }); break;
      case 'working':
        Object.assign(movieList, { installedVersion: '1.9.0', latestVersion: '1.9.0', operation: operation('awaiting_confirmation', '1.9.0'), canRollback: true, rollbackVersion: '1.8.4' });
        older(binder, '0.4.0').operation = operation('downloading', '0.4.0');
        if (player) Object.assign(player, { latestVersion: '1.5.0', operation: { operationId: 'p1', status: 'downloading', version: '1.5.0', totalBytes: 100, downloadedBytes: 42 } }); break;
      case 'trouble':
        movieList.operation = operation('recovery_required', '1.9.0', { manual: true });
        Object.assign(older(binder, '0.4.0'), { operation: operation('failed', '0.4.0', { errorCode: 'EXECUTION_FAILED' }), requiredHubVersion: '2.2.0', registered: false });
        if (player) Object.assign(player, { latestVersion: '1.5.0', operation: { operationId: 'p1', status: 'failed', version: '1.5.0', errorCode: 'ELEVATION_DECLINED' } });
        Object.assign(hub, { latestVersion: '2.2.0', updateAvailable: true, operation: { operationId: 'h1', status: 'failed', version: '2.2.0', errorCode: 'HUB_UPDATE_INTERRUPTED' } });
        world.environment.installBusy = true; break;
      case 'expired':
        Object.assign(binder, { installedVersion: '0.4.0', latestVersion: '0.4.0', operation: operation('failed', '0.4.0', { errorCode: 'CONFIRMATION_EXPIRED' }), canRollback: true, rollbackVersion: '0.3.2' }); break;
      case 'rolledback':
        Object.assign(movieList, { configured: false, installedVersion: null, latestVersion: '1.9.0' });
        Object.assign(older(binder, '0.4.0'), { skippedVersion: '0.4.0', operation: operation('failed', '0.4.0', { errorCode: 'ROLLED_BACK' }) });
        Object.assign(hub, { installedVersion: '2.2.0', latestVersion: '2.2.0', restartNeeded: true }); break;
      case 'player': if (player) Object.assign(player, { status: 'installation_invalid', needsFullSetup: true, running: false, ready: false, latestVersion: '1.5.0' }); break;
      case 'noplayer': noPlayer(); break;
      case 'selfupdate': Object.assign(hub, { latestVersion: '2.2.0', updateAvailable: true, operation: { operationId: 'h1', status: 'downloading', version: '2.2.0', errorCode: null } }); break;
      case 'offline': cut(movieList); cut(binder); if (player) Object.assign(player, { latestVersion: null, catalogError: 'NETWORK_UNAVAILABLE' }); Object.assign(hub, { latestVersion: null, feedError: 'NETWORK_UNAVAILABLE' }); world.offline = true; break;
      case 'empty':
        cut(absent(movieList)); cut(absent(binder)).foreignState = true; noPlayer(); if (player) player.latestVersion = null;
        Object.assign(hub, { latestVersion: null, feedError: 'NETWORK_UNAVAILABLE' }); world.offline = true; world.environment.firstRun = true; break;
      case 'hidden': older(binder, '0.4.0'); world.settings.hidden = ['binder']; break;
      case 'hiddentrouble': older(binder, '0.4.0').operation = operation('failed', '0.4.0', { errorCode: 'EXECUTION_FAILED' }); world.settings.hidden = ['binder']; break;
      case 'hiddenall': world.settings.hidden = ['movielist', 'player', 'binder']; break;
    }
    return world;
  }

  // frozen: nothing moves on its own (for screenshots).
  function createHost({ os, state, settings, frozen, pickFolder, changed }) {
    const world = build(state, os);
    const checkedAt = new Date(); checkedAt.setMinutes(checkedAt.getMinutes() - (world.offline ? 185 : 4));
    if (frozen) checkedAt.setHours(14, 20);
    let saved = { ...settings, ...world.settings };
    let last = state === 'empty' ? null : checkedAt;
    const wait = (ms, next) => setTimeout(() => { next(); changed(); }, ms);
    const find = id => world.products.find(product => product.id === id);

    function startProduct(product, fresh) {
      const version = product.latestVersion, previous = product.installedVersion;
      const operation = product.operation = { operationId: 'n' + Date.now(), status: 'downloading', version, errorCode: null, manual: false, fresh };
      wait(2200, () => {
        operation.status = 'replacing';
        wait(1200, () => {
          Object.assign(product, { connected: true, configured: true, registered: true, installedVersion: version, updateAvailable: false, skippedVersion: null, requiredHubVersion: null });
          if (fresh) { Object.assign(product, { bindingVerified: false }); operation.status = 'succeeded'; return; }
          Object.assign(product, { canRollback: Boolean(previous), rollbackVersion: previous });
          operation.status = 'awaiting_confirmation';
          wait(3200, () => { if (operation.status === 'awaiting_confirmation') { operation.status = 'succeeded'; product.bindingVerified = true; } });
        });
      });
    }
    function startPlayer() {
      const player = world.player;
      const operation = player.operation = { operationId: 'p' + Date.now(), status: 'downloading', version: player.latestVersion, totalBytes: 100, downloadedBytes: 0 };
      const step = () => {
        operation.downloadedBytes += 13;
        if (operation.downloadedBytes < 100) { wait(300, step); return; }
        operation.status = 'installing';
        wait(1500, () => Object.assign(player, { operation: null, installed: true, status: 'installed', version: player.latestVersion, needsFullSetup: false, running: true, ready: true, port: 8765, installPath: PATHS.win.player }));
      };
      wait(300, step);
    }

    function answer(action, args) {
      const product = find(args.productId);
      const fail = (errorCode, more) => ({ success: false, errorCode, ...more });
      const ok = { success: true };
      const offline = world.offline && fail('FEED_UNAVAILABLE');
      switch (action) {
        case 'readSettings': return { success: true, settings: saved };
        case 'saveSettings': saved = args; return ok;
        case 'environment': return { success: true, ...world.environment };
        case 'status': if (args.refresh && !world.offline && !frozen) last = new Date(); return { success: true, hub: world.hub, products: world.products, player: world.player, checkedAt: last };
        case 'installTarget': return /Program Files|\/Applications/.test(args.folder) ? fail('FOLDER_PROTECTED', { path: args.folder })
          : os === 'mac' && /\/(Desktop|Documents|Downloads)/.test(args.folder) ? fail('FOLDER_CONSENT')
          : { success: true, path: args.folder + (os === 'mac' ? '/' : '\\') + product.folderName };
        case 'connectFolder':
          if (/Downloads|Extensions$/.test(args.folder)) return fail('FOLDER_NO_MANIFEST');
          Object.assign(product, { connected: true, configured: true, registered: true, path: args.folder, installedVersion: product.installedVersion || product.latestVersion || '0.3.2', bindingVerified: false }); return ok;
        case 'installProduct': if (offline) return offline; product.path = args.folder || product.defaultPath; product.connected = true; startProduct(product, true); return ok;
        case 'updateProduct': if (offline) return offline; startProduct(product, false); return ok;
        case 'rollback': Object.assign(product, { operation: { operationId: 'r1', status: 'failed', version: product.installedVersion, errorCode: 'ROLLED_BACK' }, skippedVersion: product.installedVersion, latestVersion: product.installedVersion, installedVersion: product.rollbackVersion, updateAvailable: true, canRollback: false, rollbackVersion: null }); return ok;
        case 'resolveRecovery': product.operation = { operationId: 'c1', status: 'failed', version: '', errorCode: args.restore ? 'RECOVERED_AFTER_INTERRUPTION' : 'RECOVERY_DISMISSED' }; if (product.installedVersion !== '1.9.0') Object.assign(product, { latestVersion: '1.9.0', updateAvailable: true }); return ok;
        case 'installPlayer': case 'updatePlayer': if (offline) return offline; startPlayer(); return ok;
        case 'updateHub': if (offline) return offline; if (world.products.some(item => item.operation && ['downloading', 'replacing'].includes(item.operation.status))) return fail('PRODUCT_BUSY');
          world.hub.operation = { operationId: 'h2', status: 'downloading', version: world.hub.latestVersion, errorCode: null };
          wait(3200, () => { Object.assign(world.hub, { operation: null, version: world.hub.latestVersion, installedVersion: world.hub.latestVersion, updateAvailable: false }); world.products.forEach(item => { item.requiredHubVersion = null; }); }); return ok;
        case 'restartHub': Object.assign(world.hub, { restartNeeded: false, version: world.hub.installedVersion }); return ok;
        case 'dismissComponent': if (world.hub.operation) world.hub.operation = null; else if (world.player) world.player.operation = null; return ok;
        case 'installHub': world.environment.needsInstall = false; return ok;
        default: return ok;
      }
    }
    return {
      world,
      call: async (action, args) => {
        if (action === 'chooseFolder') return pickFolder(args);
        await new Promise(resolve => setTimeout(resolve, frozen ? 0 : action === 'status' && args.refresh ? 900 : 40));
        return structuredClone(answer(action, args || {}));
      },
    };
  }

  window.HUB_MOCK = { STATES, PATHS, createHost };
})();
