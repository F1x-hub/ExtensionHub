// Shows the page of the hub window in an ordinary browser, without starting
// the hub: the page's files are served as they are and the host bridge
// (window.chrome.webview) is replaced by canned answers.
//
//   node tools/window-preview.mjs [port]
//   http://127.0.0.1:3291/?state=<name>        names: see STATES below
//
// Nothing here touches the registry, the profile or the network.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', 'src', 'Hub', 'Hub');
const port = Number(process.argv[2]) || 3291;
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8' };

// Runs in the page before hub.js.
function mock() {
  const movieList = {
    id: 'movielist', name: 'MovieList', connected: true, configured: true, registered: true,
    path: 'C:\\Users\\user\\Documents\\MovieList\\Extension', defaultPath: 'C:\\Users\\user\\Documents\\MovieList\\Extension',
    installedVersion: '1.6.1', latestVersion: '1.6.1', updateAvailable: false, feedError: null, stale: false,
    requiredHubVersion: null, bindingVerified: false, skippedVersion: null, foreignState: false, hasPlayer: true,
    operation: null, canRollback: false, rollbackVersion: null
  };
  const binder = {
    id: 'binder', name: 'Binder', connected: true, configured: true, registered: true,
    path: 'C:\\Users\\user\\Documents\\Binder\\Extension', defaultPath: 'C:\\Users\\user\\Documents\\Binder\\Extension',
    installedVersion: '0.2.0', latestVersion: '0.2.0', updateAvailable: false, feedError: null, stale: false,
    requiredHubVersion: null, bindingVerified: true, skippedVersion: null, foreignState: false, hasPlayer: false,
    operation: null, canRollback: false, rollbackVersion: null
  };
  const hub = { version: '2.0.0', installedVersion: '2.0.0', latestVersion: '2.0.0', updateAvailable: false, feedError: null, restartNeeded: false, operation: null };
  const player = {
    installed: true, layoutValid: true, installPath: 'C:\\Program Files\\MovieList Media Player', version: '1.4.0', status: 'installed',
    brokerAvailable: true, running: true, ready: true, serviceStatus: 'running', port: 8765,
    latestVersion: '1.4.0', needsFullSetup: false, catalogError: null, operation: null
  };
  const operation = (status, version, more) => Object.assign({ operationId: 'a1', status, version, errorCode: null, manual: false, fresh: false }, more || {});
  const status = (products, more) => Object.assign({ success: true, hub, products, player }, more || {});

  const STATES = {
    // Both extensions connected, nothing to do.
    idle: () => status([movieList, binder]),
    // A new hub: only MovieList came over from 1.x, Binder can be installed.
    first: () => status([movieList, Object.assign({}, binder, { connected: false, configured: false, registered: false, path: null, installedVersion: null, latestVersion: '0.2.1', bindingVerified: false })]),
    // Nothing connected and no release information.
    empty: () => status([
      Object.assign({}, movieList, { connected: false, configured: false, path: null, installedVersion: null, latestVersion: null, feedError: 'NETWORK_UNAVAILABLE' }),
      Object.assign({}, binder, { connected: false, configured: false, path: null, installedVersion: null, latestVersion: null, feedError: 'HTTP_404', foreignState: true })
    ], { hub: Object.assign({}, hub, { latestVersion: null, feedError: 'HUB_KEY_MISSING' }), player: Object.assign({}, player, { installed: false, version: null, installPath: null, latestVersion: null, catalogError: 'CATALOG_NOT_PUBLISHED' }) }),
    // Updates for everything at once.
    updates: () => status([
      Object.assign({}, movieList, { latestVersion: '1.7.0', updateAvailable: true }),
      Object.assign({}, binder, { latestVersion: '0.2.1', updateAvailable: true })
    ], { hub: Object.assign({}, hub, { latestVersion: '2.1.0', updateAvailable: true }), player: Object.assign({}, player, { latestVersion: '1.5.0' }) }),
    // Binder is being replaced, MovieList waits for the browser.
    working: () => status([
      Object.assign({}, movieList, { installedVersion: '1.7.0', latestVersion: '1.7.0', operation: operation('awaiting_confirmation', '1.7.0'), canRollback: true, rollbackVersion: '1.6.1' }),
      Object.assign({}, binder, { latestVersion: '0.2.1', updateAvailable: true, operation: operation('downloading', '0.2.1') })
    ], { player: Object.assign({}, player, { latestVersion: '1.5.0', operation: { operationId: 'p1', status: 'downloading', totalBytes: 100, downloadedBytes: 42 } }) }),
    // An interrupted update, a failed one and a hub that could not update itself.
    trouble: () => status([
      Object.assign({}, movieList, { operation: operation('recovery_required', '1.7.0', { manual: true }) }),
      Object.assign({}, binder, { latestVersion: '0.2.1', updateAvailable: true, operation: operation('failed', '0.2.1', { errorCode: 'EXECUTION_FAILED' }), requiredHubVersion: '2.1.0', registered: false })
    ], { hub: Object.assign({}, hub, { latestVersion: '2.1.0', updateAvailable: true, operation: { operationId: 'h1', status: 'failed', version: '2.1.0', errorCode: 'HUB_UPDATE_INTERRUPTED' } }) }),
    // A rolled back version, a folder without the extension, a hub window of the old version.
    // The browser never loaded the new build within a day.
    expired: () => status([movieList, Object.assign({}, binder, { installedVersion: '0.2.1', latestVersion: '0.2.1', operation: operation('failed', '0.2.1', { errorCode: 'CONFIRMATION_EXPIRED' }), canRollback: true, rollbackVersion: '0.2.0' })]),
    rolledback: () => status([
      Object.assign({}, movieList, { configured: false, installedVersion: null, latestVersion: '1.7.0' }),
      Object.assign({}, binder, { latestVersion: '0.2.1', updateAvailable: true, skippedVersion: '0.2.1', bindingVerified: false, operation: operation('failed', '0.2.1', { errorCode: 'ROLLED_BACK' }) })
    ], { hub: Object.assign({}, hub, { installedVersion: '2.1.0', latestVersion: '2.1.0', restartNeeded: true }) }),
    // The hub replaces itself.
    selfupdate: () => status([movieList, binder], { hub: Object.assign({}, hub, { latestVersion: '2.1.0', updateAvailable: true, operation: { operationId: 'h1', status: 'downloading', version: '2.1.0', errorCode: null } }) })
  };

  const name = new URLSearchParams(location.search).get('state') || 'idle';
  const listeners = [];
  const calls = [];
  window.previewCalls = calls;
  const answer = message => {
    calls.push({ action: message.action, args: message.args });
    switch (message.action) {
      case 'status': return (STATES[name] || STATES.idle)();
      case 'environment': return { success: true, installBusy: name === 'trouble' };
      case 'chooseFolder': return { success: false, errorCode: 'CANCELLED' };
      case 'installProduct': return { success: false, errorCode: 'FOLDER_NOT_EMPTY', error: 'В этой папке уже есть файлы. Выберите пустую папку.' };
      case 'updateHub': return { success: false, errorCode: 'PRODUCT_BUSY' };
      default: return { success: true };
    }
  };
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener: (_, listener) => listeners.push(listener),
    postMessage: message => setTimeout(() => listeners.forEach(listener => listener({ data: { id: message.id, result: answer(message) } })), 60)
  };
}

createServer(async (request, response) => {
  const path = new URL(request.url, 'http://localhost').pathname;
  const name = path === '/' ? 'index.html' : path.slice(1);
  if (!/^[a-z.]+\.(html|css|js)$/.test(name)) { response.writeHead(404).end(); return; }
  try {
    let body = await readFile(join(root, name), 'utf8');
    if (name === 'index.html') body = body.replace('<script src="hub.js">', `<script>(${mock.toString()})();</script>\n  <script src="hub.js">`);
    response.writeHead(200, { 'content-type': types[name.slice(name.lastIndexOf('.'))], 'cache-control': 'no-store' }).end(body);
  } catch {
    response.writeHead(404).end();
  }
}).listen(port, '127.0.0.1', () => console.log(`Hub window preview: http://127.0.0.1:${port}/?state=idle`));
