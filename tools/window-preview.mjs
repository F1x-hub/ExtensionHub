// Shows the page of the hub window in an ordinary browser, without starting
// the hub: the page's files are served as the hub holds them and under the same
// content policy, and the host is the pretend one of the approved mockup
// (docs/design/mockup/states.js) with a few states it does not have.
//
//   node tools/window-preview.mjs [port]
//   http://127.0.0.1:3291/                      a list of every state
//   http://127.0.0.1:3291/index.html?state=trouble&os=mac&lang=en&theme=dark
//     page=settings&tab=updates   the settings window of a Mac
//     frozen=1                    nothing moves by itself
//
// Nothing here touches the registry, the profile or the network.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const repository = join(dirname(fileURLToPath(import.meta.url)), '..');
const pages = join(repository, 'src', 'Hub', 'Hub');
const states = join(repository, 'docs', 'design', 'mockup', 'states.js');
const port = Number(process.argv[2]) || 3291;
const types = { html: 'text/html; charset=utf-8', css: 'text/css; charset=utf-8', js: 'text/javascript; charset=utf-8' };
// As in HubWindow.cs and MacWindow.cs.
const policy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self' data:; connect-src 'none'; base-uri 'none'; form-action 'none'";

// Runs in the page before its own scripts, after states.js.
function bridge() {
  const query = new URLSearchParams(location.search);
  const mac = query.get('os') === 'mac';
  // name: [the state of the mockup it starts from, what is different, title]
  const MORE = {
    denied: ['idle', world => { Object.assign(world.hub, { latestVersion: '2.2.0', updateAvailable: true, operation: { operationId: 'h1', status: 'failed', version: '2.2.0', errorCode: 'HUB_REPLACE_DENIED' } }); }, 'Mac: хабу не дали заменить себя'],
    linkrefused: ['idle', world => link(world, 'refused'), 'Mac: нет доступа к папке браузера'],
    neveropened: ['idle', world => link(world, 'never_opened'), 'Mac: браузер не открывали'],
    nobrowser: ['idle', world => link(world, 'absent'), 'Mac: браузера нет'],
    linkunknown: ['idle', world => link(world, 'unknown'), 'Mac: связь не проверить'],
    notinstalled: ['updates', world => { world.environment.needsInstall = true; }, 'Mac: хаб не установлен, расширения есть'],
    justinstalled: ['idle', world => {
      const binder = world.products.find(product => product.id === 'binder');
      Object.assign(binder, { bindingVerified: false, operation: { operationId: 'f1', status: 'awaiting_confirmation', version: binder.installedVersion, fresh: true } });
    }, 'Binder только что установлен, в браузере его ещё нет'],
    oldclients: ['idle', () => {}, 'Расширения, которые ещё не слушаются переключателя'],
    yesterday: ['idle', () => {}, 'Проверено не сегодня'],
    failed: ['idle', () => {}, 'Хаб не ответил на запрос состояния'],
  };
  const link = (world, state) => { world.products[1].registered = false; world.products[1].browsers = [{ browser: 'chrome', state }]; };

  const name = query.get('state') || 'idle';
  const [base, change] = MORE[name] || [name, () => {}];
  const listeners = [];
  const send = data => listeners.forEach(listener => listener({ data }));
  const host = window.HUB_MOCK.createHost({
    os: mac ? 'mac' : 'win', state: base, settings: {}, frozen: query.get('frozen') === '1', changed: () => send({ event: 'changed' }),
    pickFolder: () => {
      const path = prompt('Folder', mac ? '/Users/user/Extensions' : 'D:\\Programs');
      return path ? { success: true, path } : { success: false, errorCode: 'CANCELLED' };
    },
  });
  for (const product of host.world.products) {
    product.browsers = [{ browser: 'chrome', state: product.registered ? 'registered' : 'missing' }];
    product.notes = product.notes?.[query.get('lang') === 'en' ? 'en' : 'ru'];
  }
  // The mockup kept the choice among its settings; the hub sends it with the status.
  const switches = { movielist: true, player: true, binder: false };
  if (mac) delete switches.player;
  if (name === 'oldclients') for (const id of Object.keys(switches)) delete switches[id];
  change(host.world);
  window.previewCalls = [];
  window.previewHost = host;
  window.previewSend = send;
  window.HUB_START = {
    os: mac ? 'macos' : 'windows', page: query.get('page') || 'main', tab: query.get('tab'), systemLanguage: 'ru', environment: host.world.environment,
    settings: { language: query.get('lang') || 'ru', theme: query.get('theme') || 'system', browser: 'chrome', hidden: host.world.settings.hidden || [], order: [] },
  };
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    addEventListener: (_, listener) => listeners.push(listener),
    postMessage: async ({ id, action, args }) => {
      window.previewCalls.push({ action, args });
      let result = await host.call(action, args);
      if (action === 'setAutoUpdate') { switches[args.id] = args.value; result = { success: true }; }
      if (action === 'status') result.autoUpdates = switches;
      if (action === 'openSettings') location.href = `?${new URLSearchParams({ ...Object.fromEntries(query), page: 'settings', tab: args.tab || 'general' })}`;
      if (action === 'status' && name === 'failed') result = { success: false, errorCode: 'HUB_ACTION_FAILED' };
      if (action === 'status' && name === 'yesterday') result.checkedAt = new Date(Date.now() - 86400000);
      send({ id, result });
    },
  };
  if (location.pathname === '/list.html') {
    const all = [...window.HUB_MOCK.STATES, ...Object.entries(MORE).map(([id, [, , title]]) => [id, title])];
    document.getElementById('states').innerHTML = all.map(([id, title]) => `<tr><td>${title}</td>${['win', 'mac'].flatMap(os => ['ru', 'en'].map(lang => `<td><a href="index.html?state=${id}&os=${os}&lang=${lang}">${os} ${lang}</a></td>`)).join('')}</tr>`).join('');
  }
}

createServer(async (request, response) => {
  const path = new URL(request.url, 'http://localhost').pathname;
  const name = path === '/' ? 'list.html' : path.slice(1);
  const reply = (body, type) => response.writeHead(200, { 'content-type': types[type], 'content-security-policy': policy, 'cache-control': 'no-store' }).end(body);
  if (path === '/') { response.writeHead(302, { location: '/list.html' }).end(); return; }
  if (name === 'list.html') { reply('<!DOCTYPE html><meta charset="utf-8"><title>Extension Hub</title><table id="states"></table><script src="states.js"></script><script src="bridge.js"></script>', 'html'); return; }
  if (name === 'bridge.js') { reply(`(${bridge})();`, 'js'); return; }
  const file = /^(index\.html|hub\.css|(texts|icons|hub)\.js)$/.test(name) ? join(pages, name) : name === 'states.js' ? states : null;
  if (!file) { response.writeHead(404).end(); return; }
  const body = await readFile(file, 'utf8');
  reply(name === 'index.html' ? body.replace('<script', '<script src="states.js"></script>\n  <script src="bridge.js"></script>\n  <script') : body, name.split('.').at(-1));
}).listen(port, '127.0.0.1', () => console.log(`Hub window preview: http://127.0.0.1:${port}/`));
