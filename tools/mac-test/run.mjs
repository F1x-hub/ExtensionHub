// The test app for macOS from end to end, used the way a person uses it:
// install from a download, connect, native call from Chrome and Edge, the
// settings window, the menu bar, both languages and themes, hiding, update by
// the extension, rollback, an updater killed at different moments, a refused
// and a successful self-update, and the removal of the hub at the end.
//
//   node tools/mac-test/run.mjs --kit <folder of kit.mjs> --out <new folder>
//
// One line per check, PASS or FAIL; ends with 1 when something failed. Pictures
// of the window, the hub's log and results.json go to --out. For a throwaway
// GitHub runner: it starts and closes Chrome and Edge, changes the rights of
// ~/Applications and uses the clipboard.
//
// Runners do not guard private data. A green run says that the code is right,
// not that an ordinary Mac allows it: see docs/macos.md, section 10.

import { execFile, spawn } from 'node:child_process';
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { runInNewContext } from 'node:vm';
import { Browser } from '../mac-probe/browser.mjs';
import { need, readArguments } from '../release/lib.mjs';
import { MAC_TEST_APP } from '../release/mac-app.mjs';
import { products, repo, sha256 } from '../test-channel/lib.mjs';

if (process.platform !== 'darwin' || !process.env.GITHUB_ACTIONS) throw new Error('This is for a macOS runner of GitHub only.');
const options = readArguments(process.argv.slice(2), ['kit', 'out']);
const kit = resolve(need(options, 'kit')), out = resolve(need(options, 'out'));
mkdirSync(out, { recursive: true });

const APP = `${MAC_TEST_APP.name}.app`;
const HOST = 'com.binder.updater.test';
const ID = products.binder.extensionId;
const home = homedir();
const applications = join(home, 'Applications');
const installed = join(applications, APP);
const executable = join(installed, 'Contents', 'MacOS', 'ExtensionHub');
const support = join(home, 'Library', 'Application Support');
const hubRoot = join(support, 'ExtensionHub-Test', 'ExtensionHub');
const drive = join(hubRoot, 'drive');
const binder = join(home, 'Extension Hub (Test)', 'Binder');
const journal = join(hubRoot, 'products', 'binder', 'operation.json');
const BROWSERS = [
  { id: 'chrome', app: 'Google Chrome', data: join(support, 'Google', 'Chrome') },
  { id: 'edge', app: 'Microsoft Edge', data: join(support, 'Microsoft Edge') },
];
const work = realpathSync(mkdtempSync(join(tmpdir(), 'hub-mac-test-')));
const results = [];
const pause = (ms) => new Promise((done) => setTimeout(done, ms));
const json = (file) => JSON.parse(readFileSync(file, 'utf8'));
const { version: HUB, next: NEXT } = json(join(kit, 'parts', 'versions.json'));

function run(file, args, timeout = 60_000) {
  return new Promise((done) => execFile(file, args, { timeout, killSignal: 'SIGKILL', maxBuffer: 1 << 26 }, (error, stdout, stderr) =>
    done({ code: error ? (typeof error.code === 'number' ? error.code : -1) : 0, text: `${stdout}${stderr}`.trim(), stdout: stdout.trim() })));
}

function expect(ok, id, text) {
  const line = (typeof text === 'string' ? text : JSON.stringify(text) ?? '').replace(/\s+/g, ' ');
  results.push({ ok, id, text: line });
  console.log(`${ok ? 'PASS' : 'FAIL'} ${id} - ${line}`);
  return ok;
}

/** Waits for a value; the last one that was not enough goes into the error. */
async function until(what, action, timeout = 60_000) {
  let last;
  for (const end = Date.now() + timeout; Date.now() < end; await pause(250)) {
    try {
      last = await action();
      if (last) return last;
    } catch (error) { last = error.message; }
  }
  throw new Error(`waited ${timeout / 1000} s for: ${what}${last ? ` (${last})` : ''}`);
}

// ---- the window ----

let orders = 0;
/** Gives the window an order (see TestKit.cs) without waiting for what comes of it. */
function give(kind, text, { settings = false, name = `o${++orders}` } = {}) {
  const order = name + (settings ? '-settings' : '');
  writeFileSync(join(drive, `${order}.part`), text);
  renameSync(join(drive, `${order}.part`), join(drive, `${order}.${kind}`));
  return order;
}
async function order(kind, text, options = {}) {
  const answer = join(drive, `${give(kind, text, options)}.json`);
  const { value, error } = await until(`the window answers ${text.slice(0, 80)}`, () => existsSync(answer) && json(answer), options.timeout ?? 30_000);
  if (error) throw new Error(error);
  return value;
}
/** Runs a script in the page of a window and returns its value. */
const page = (script, options) => order('js', script, options);

/** A window that is about to be replaced may swallow a question: ask again. */
async function ask(script) {
  for (let attempt = 0; ; attempt++) {
    try { return await page(script, { timeout: 10_000 }); } catch (error) { if (attempt === 5) throw error; }
  }
}
/** What the host answers to the page. */
const host = (action, args = {}) => ask(`return new Promise(done => {
  const id = 'test' + Math.random();
  chrome.webview.addEventListener('message', ({ data }) => { if (data.id === id) done(data.result); });
  chrome.webview.postMessage({ id, action: ${JSON.stringify(action)}, args: ${JSON.stringify(args)} });
});`);
const status = (refresh = false) => host('status', { refresh });
const binderOf = (answer) => answer.products.find((product) => product.id === 'binder');

const TEXTS = runInNewContext(`const window = {}; ${readFileSync(join(repo, 'src', 'Hub', 'Hub', 'texts.js'), 'utf8')}; window.HUB_TEXTS`);
let language = 'en';
const t = (key, values = {}) => (TEXTS[`${key}@mac`] ?? TEXTS[key])[language === 'ru' ? 0 : 1].replace(/\{(\w+)\}/g, (_, name) => values[name]);

/**
 * Presses a button by its data-key. With labels, only once it says one of them:
 * one place shows what the row needs now. The window reads the state again when
 * the person comes back to it, and so it does here.
 */
const press = (key, { labels, ...options } = {}) => until(`the button ${key}`, () => page(`
  const button = document.querySelector('[data-key="${key}"]');
  if (!button || button.disabled || ${JSON.stringify(labels ?? null)}?.includes(button.textContent) === false) { window.dispatchEvent(new Event('focus')); return false; }
  button.click();
  return true;`, options));
const shown = (selector, options) => page(`return document.querySelector(${JSON.stringify(selector)})?.innerText ?? null;`, options);
const menu = (path) => order('menu', path);
const clipboard = async () => (await run('/usr/bin/pbpaste', [])).stdout;
const updateLabels = () => [t('action.update'), t('action.retry')];
async function goBack() {
  await until('the details of Binder', () => page(`
    if (document.querySelector('[data-key="rollback-binder"]')) return true;
    document.querySelector('[data-key="row-binder"][aria-expanded="false"]')?.click();
    window.dispatchEvent(new Event('focus'));
    return false;`));
  await press('rollback-binder');
  await press('dialog-primary');
}

async function picture(name, settings = false) {
  const file = join(drive, `${give('shot', '', { settings, name })}.png`);
  await until('a picture', () => existsSync(file) && statSync(file).size > 0).catch(() => {});
  await pause(200);
  if (existsSync(file)) cpSync(file, join(out, `${name}.png`));
}

/** The processes whose executable has this text in its path. */
async function processes(text) {
  const { stdout } = await run('/bin/ps', ['-axo', 'pid=,state=,command=']);
  return stdout.split('\n').map((line) => /^\s*(\d+)\s+(\S+)\s+(.*)$/.exec(line)).filter((found) => found && !found[2].startsWith('Z') && found[3].includes(text))
    .map((found) => ({ pid: Number(found[1]), command: found[3] }));
}
// A start by hand has no argument, a start by the hub has --setup, a call from a browser has an address.
const windows = async () => (await processes(executable)).filter(({ command }) => /^( --setup.*)?$/.test(command.slice(executable.length)));

// ---- the host ----

/** One native message, sent the way a browser does, without a browser. */
function native(action, extra = {}) {
  return new Promise((done, fail) => {
    const child = spawn(executable, [`chrome-extension://${ID}/`], { stdio: ['pipe', 'pipe', 'ignore'] });
    const timer = setTimeout(() => child.kill('SIGKILL'), 60_000);
    const chunks = [];
    child.stdout.on('data', (chunk) => chunks.push(chunk));
    child.on('error', fail);
    child.on('close', (code) => {
      clearTimeout(timer);
      const bytes = Buffer.concat(chunks);
      if (bytes.length < 4) fail(new Error(`the host answered nothing, code ${code}`));
      else done(JSON.parse(bytes.toString('utf8', 4, 4 + bytes.readUInt32LE(0))));
    });
    const body = Buffer.from(JSON.stringify({ protocolVersion: 2, productId: 'binder', requestId: action, action, ...extra }));
    const length = Buffer.alloc(4);
    length.writeUInt32LE(body.length);
    child.stdin.on('error', () => {});
    child.stdin.end(Buffer.concat([length, body]));
  });
}

async function sealOf(app) {
  const verified = await run('/usr/bin/codesign', ['--verify', '--strict', app]);
  return verified.code === 0 ? 'valid' : verified.text;
}
const marksIn = async (app) => (await run('/usr/bin/xattr', ['-lr', app])).stdout.split('\n').filter((line) => line.includes('com.apple.quarantine')).length;

/** The extension folder holds exactly one release; returns its version or what is wrong. */
function wholeRelease() {
  if (!existsSync(binder)) return 'the folder is missing';
  const { version } = json(join(binder, 'manifest.json'));
  const source = join(kit, 'parts', `extension-${version}`);
  const names = readdirSync(binder).filter((name) => name !== 'hub-product.json' && !name.startsWith('hub-proof-') && name !== '.DS_Store').sort();
  if (JSON.stringify(names) !== JSON.stringify(readdirSync(source).sort())) return `${version} with the files ${names}`;
  const changed = names.find((name) => sha256(readFileSync(join(binder, name))) !== sha256(readFileSync(join(source, name))));
  return changed ? `${version} with another ${changed}` : version;
}

// ---- the scenarios ----

async function install() {
  const downloads = join(work, 'download');
  const unpacked = await run('/usr/bin/ditto', ['-x', '-k', join(kit, readdirSync(kit).find((name) => name.endsWith('.zip'))), downloads]);
  const app = join(downloads, 'Extension Hub Test', APP);
  expect(unpacked.code === 0 && await sealOf(app) === 'valid', 'kit.app-is-sealed', await sealOf(app));
  // 00c3: a download the person has already allowed. Before that macOS blocks it.
  await run('/usr/bin/xattr', ['-r', '-w', 'com.apple.quarantine', `00c3;${Math.floor(Date.now() / 1000).toString(16)};Safari;`, join(downloads, 'Extension Hub Test')]);
  mkdirSync(drive, { recursive: true });
  await run('/usr/bin/open', ['-n', app]);
  const environment = await ask('return HUB_START.environment');
  const [first] = await processes('ExtensionHub');
  expect(environment.needsInstall === true, 'install.window-offers-it', `started as ${first?.command.replace(home, '~')}`);
  await picture('1-install');
  await press('move-0');
  await until('the installed hub opens', async () => (await windows()).length === 1);
  await until('the downloaded one ends', async () => (await processes('Contents/MacOS/ExtensionHub')).length === 1);
  const marks = await marksIn(installed);
  expect(await sealOf(installed) === 'valid' && marks === 0, 'install.app-in-home-applications', `seal ${await sealOf(installed)}, ${marks} quarantine marks`);
  const answer = await status(true);
  expect(answer.hub.version === HUB && answer.hub.updateAvailable === false, 'install.window-of-this-hub', answer.hub);
}

async function connect() {
  await press('main-binder');
  await picture('2-install-binder');
  await press('dialog-primary');
  await until('the extension is installed', async () => binderOf(await status()).installedVersion === '0.1.0');
  const product = binderOf(await status());
  expect(wholeRelease() === '0.1.0', 'connect.extension-folder', `${product.path.replace(home, '~')}: ${wholeRelease()}`);
  expect(product.browsers.every((link) => link.state === 'registered') && product.browsers.length === 2, 'connect.both-browsers', product.browsers);
  for (const { id, data } of BROWSERS) {
    const manifest = json(join(data, 'NativeMessagingHosts', `${HOST}.json`));
    expect(manifest.path === executable && manifest.allowed_origins[0] === `chrome-extension://${ID}/`, `connect.manifest-${id}`, manifest.path.replace(home, '~'));
  }
}

/** A browser with a profile of its own, which looks for the manifest in that profile. */
async function open({ id, app, data }) {
  const browser = new Browser(join('/Applications', `${app}.app`, 'Contents', 'MacOS', app), join(work, `profile-${id}`));
  mkdirSync(browser.hostFolder, { recursive: true });
  cpSync(join(data, 'NativeMessagingHosts', `${HOST}.json`), join(browser.hostFolder, `${HOST}.json`));
  await developerMode(browser);
  const loaded = await browser.load(binder);
  if (loaded !== ID) throw new Error(`${app} gave the extension the id ${loaded}`);
  return browser;
}

/** What the friend does on the extensions page. Without it a browser drops the extension when it reloads itself. */
async function developerMode(browser) {
  const { targetId } = await browser.send('Target.createTarget', { url: 'chrome://extensions/' });
  const { sessionId } = await browser.send('Target.attachToTarget', { targetId, flatten: true });
  await until('developer mode', async () => (await browser.send('Runtime.evaluate', {
    expression: '(async () => { await chrome.developerPrivate.updateProfileConfiguration({ inDeveloperMode: true }); return (await chrome.developerPrivate.getProfileConfiguration()).inDeveloperMode; })()',
    awaitPromise: true, returnByValue: true,
  }, sessionId, 5_000)).result.value === true, 20_000);
  await browser.send('Target.closeTarget', { targetId });
}

const hello = { protocolVersion: 2, productId: 'binder', requestId: 'hello', action: 'hello' };

async function callFromBrowsers(version) {
  for (const item of BROWSERS) {
    let browser;
    try {
      browser = await open(item);
      const { ms, answer, error } = await browser.call(HOST, hello, 30_000);
      expect(answer?.ok === true && answer.hubVersion === version && answer.connected === true, `call.${item.id}-${version}`,
        error ?? `hub ${answer.hubVersion}, extension ${answer.installedVersion}, ${ms} ms`);
    } catch (error) {
      expect(false, `call.${item.id}-${version}`, error.message);
      await diagnose(item.id);
    } finally { await browser?.close(); }
  }
}

/** What hangs: the hub's own processes, each with its stacks, and the list of all. */
async function diagnose(name) {
  const { stdout } = await run('/bin/ps', ['-axo', 'pid,ppid,state,etime,%cpu,command']);
  writeFileSync(join(out, `hang-${name}-processes.txt`), stdout);
  for (const { pid } of (await processes('chrome-extension://')).slice(0, 3))
    writeFileSync(join(out, `hang-${name}-${pid}.txt`), (await run('/usr/bin/sample', [String(pid), '2'], 30_000)).text);
  writeFileSync(join(out, `hang-${name}-folder.txt`), existsSync(binder) ? readdirSync(binder).join('\n') : 'no folder');
  await run('/usr/sbin/screencapture', ['-x', join(out, `hang-${name}.png`)], 20_000);
}

/** What the browser thinks of the extension and what the client in it says. */
async function clientSays(browser) {
  const seen = {};
  for (const [name, url, script] of [
    ['browser', 'chrome://extensions/', `chrome.developerPrivate.getExtensionInfo('${ID}').then(({ state, version, disableReasons, runtimeErrors, manifestErrors }) => ({ state, version, disableReasons, runtimeErrors, manifestErrors }))`],
    ['client', `chrome-extension://${ID}/page.html`, `chrome.storage.local.get()`],
  ]) {
    try {
      const { targetId } = await browser.send('Target.createTarget', { url });
      const { sessionId } = await browser.send('Target.attachToTarget', { targetId, flatten: true });
      await pause(3000);
      const { result, exceptionDetails } = await browser.send('Runtime.evaluate', { expression: script, awaitPromise: true, returnByValue: true }, sessionId, 10_000);
      seen[name] = exceptionDetails?.exception?.description ?? result.value;
    } catch (error) { seen[name] = error.message; }
  }
  return JSON.stringify(seen, null, 2);
}

async function callDirectly() {
  const started = Date.now();
  const answer = await native('hello');
  expect(answer.ok && answer.connected && answer.hubVersion === HUB, 'call.without-a-browser', `hub ${answer.hubVersion}, ${Date.now() - started} ms`);
}

async function confirmFirstInstall() {
  const operation = await until('the client confirms', async () => {
    const { operation } = binderOf(await status());
    return operation?.status === 'succeeded' && operation;
  });
  expect(operation.version === '0.1.0', 'connect.client-confirmed', operation.status);
}

// ---- the window itself ----

const choose = async (key, value) => {
  await press('tab-general', { settings: true });
  await page(`
  const list = document.querySelector('[data-key="${key}"]');
  list.value = '${value}';
  list.dispatchEvent(new Event('change', { bubbles: true }));`, { settings: true });
};
const look = () => page(`return { language: document.documentElement.lang, theme: document.documentElement.dataset.theme, system: matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light', row: document.querySelector('[data-id="hub"] .row-line').innerText }`);

async function settingsWindow() {
  language = (await look()).language;
  await menu(`Extension Hub/${t('action.settings')}`);
  const title = await until('the settings window', () => shown('h1', { settings: true }));
  expect(title === t('settings.general'), 'settings.opened-by-the-menu', `"${title}" in a system that speaks ${language}`);
  const heights = {};
  for (const tab of ['components', 'folders', 'updates', 'about', 'general']) {
    await press(`tab-${tab}`, { settings: true });
    await pause(400);
    heights[tab] = await page(`return [innerHeight, document.querySelector('.scroll').scrollHeight - document.querySelector('.scroll').clientHeight]`, { settings: true });
  }
  expect(new Set(Object.values(heights).map(([height]) => height)).size > 1 && Object.values(heights).every(([, hidden]) => hidden <= 0), 'settings.as-high-as-each-page', heights);

  for (const wanted of ['ru', 'en']) {
    await choose('set-language', wanted);
    language = wanted;
    const now = await until(`the main window speaks ${wanted}`, async () => { const now = await look(); return now.language === wanted && now; });
    const close = await menu(`?${t('mac.file')}/${t('mac.closeWindow')}`);
    expect(now.row.includes(t('state.ok')) && close.enabled, `language.${wanted}-everywhere`, `"${now.row}", menu "${t('mac.file')}", settings "${await shown('h1', { settings: true })}"`);
  }
  for (const wanted of ['dark', 'light']) {
    await choose('set-theme', wanted);
    const now = await until(`the main window is ${wanted}`, async () => { const now = await look(); return now.theme === wanted && now.system === wanted && now; });
    expect(true, `theme.${wanted}-everywhere`, `page ${now.theme}, window ${now.system}`);
  }
  for (const wanted of ['ru', 'en']) for (const theme of ['light', 'dark']) {
    await choose('set-language', wanted);
    await choose('set-theme', theme);
    await pause(600);
    await picture(`main-${wanted}-${theme}`);
    for (const tab of ['general', 'components', 'folders', 'updates', 'about']) {
      await press(`tab-${tab}`, { settings: true });
      await pause(400);
      await picture(`settings-${wanted}-${theme}-${tab}`, true);
    }
  }
  await choose('set-theme', 'system');
  await press('tab-about', { settings: true });
  await press('report', { settings: true });
  const report = await until('the report', async () => { const text = await clipboard(); return text.startsWith('Extension Hub') && text; });
  expect(report.includes('"installedVersion": "0.1.0"') && !report.includes(home), 'settings.copies-the-report', report.split('\n')[0]);
}

/** The Edit menu has to work although WKWebView has no menu of its own. */
async function menuBar() {
  // The settings window is in front: that is what Close Window closes, and the program goes on.
  await menu(`${t('mac.file')}/${t('mac.closeWindow')}`);
  await pause(1000);
  expect((await windows()).length === 1 && (await status()).success, 'menu.closes-only-the-settings', 'the main window still answers');
  await until('the details of Binder', () => page(`
    const path = document.querySelector('[data-id="binder"] .path');
    if (!path) { document.querySelector('[data-key="row-binder"]').click(); return false; }
    getSelection().selectAllChildren(path);
    return true;`));
  await menu(`${t('mac.edit')}/${t('mac.copy')}`);
  const copied = await until('the clipboard', async () => { const text = await clipboard(); return !text.startsWith('Extension Hub') && text; }, 10_000).catch((error) => error.message);
  expect(copied.replace(/\s/g, '') === binder.replace(/\s/g, ''), 'menu.edit-copy', copied.replace(home, '~'));
  const all = {};
  for (const key of ['mac.undo', 'mac.redo', 'mac.cut', 'mac.copy', 'mac.paste', 'mac.pastePlain', 'mac.delete', 'mac.selectAll'])
    all[t(key)] = (await menu(`?${t('mac.edit')}/${t(key)}`)).enabled;
  expect(all[t('mac.copy')] && all[t('mac.selectAll')], 'menu.edit-is-whole', all);
  await page(`getSelection().removeAllRanges()`);

  // The kit has no releases of Screening, so only Binder has a time of its check.
  const before = binderOf(await status()).checkedAt;
  await menu(`Extension Hub/${t('action.check')}`);
  const checked = await until('a check', async () => { const now = binderOf(await status()).checkedAt; return now !== before && now; });
  expect(Boolean(checked), 'menu.check', `${before} -> ${checked}`);
  expect((await menu(`?${t('mac.file')}/${t('action.updateAll')}`)).enabled === false, 'menu.update-all-waits', 'off while there is nothing to update');

  // The head of the page lies under the title bar: a click there must reach the page.
  const at = await page(`
    const button = document.querySelector('[data-key="check"]');
    button.addEventListener('mousedown', () => { window.pressedInHead = true; });
    const box = button.getBoundingClientRect();
    return [box.x + box.width / 2, box.y + box.height / 2];`);
  await order('click', at.join(' '));
  await pause(500);
  expect(await page('return window.pressedInHead === true') && at[1] < 52, 'window.click-under-the-title-bar', `at ${at}`);
}

/** Hidden here, Binder is updated all the same by the scenario that follows. */
async function hide() {
  const item = `${t('mac.view')}/${t('set.components.show', { name: t('name.binder') })}`;
  const before = await menu(`?${item}`);
  await menu(item);
  const text = await until('Binder is hidden', () => page(`return !document.querySelector('.group:not(.hub-group) [data-id="binder"]') && document.querySelector('.hidden')?.innerText`));
  const after = await menu(`?${item}`);
  expect(before.on && !after.on && text.includes('Binder'), 'hide.by-the-menu', text);
  await picture('3-hidden');
}
async function showAgain() {
  await menu(`Extension Hub/${t('action.settings')}`);
  await press('tab-components', { settings: true });
  await press('show-binder', { settings: true });
  await until('Binder is back', () => page(`return Boolean(document.querySelector('.group [data-id="binder"]')) && !document.querySelector('.hidden')`));
  expect((await host('status')).success && (await menu(`?${t('mac.view')}/${t('set.components.show', { name: t('name.binder') })}`)).on, 'hide.and-back-by-the-switch', 'in the list and in the menu');
  await menu(`${t('mac.file')}/${t('mac.closeWindow')}`);
}

/** Quit in the menu, if the hub is open. */
async function quit() {
  if ((await windows()).length === 0) return;
  give('menu', `Extension Hub/${t('mac.quit')}`);
  await until('the hub ends', async () => (await windows()).length === 0);
}

/** The window comes back as large as it was, after Quit in the menu. */
async function quitAndOpen() {
  const size = () => page('return [innerWidth, innerHeight]');
  const first = await size();
  await menu(`${t('mac.window')}/${t('mac.zoom')}`);
  const zoomed = await until('another size', async () => { const now = await size(); return String(now) !== String(first) && now; });
  await pause(1000);
  await quit();
  await run('/usr/bin/open', ['-n', installed]);
  await until('the hub is open', async () => (await status()).success);
  const again = await size();
  const now = await look();
  expect(String(again) === String(zoomed) && now.language === language, 'window.comes-back-as-it-was', `${first} -> ${zoomed}, again ${again}, language ${now.language}`);
}

/** The nearest thing to a refusal by macOS that a runner can do. */
async function withoutPermission(action) {
  chmodSync(applications, 0o555);
  try { await action(); } finally { chmodSync(applications, 0o755); }
}

// The client updates the hub first. The system refuses that here, and the
// extension is updated all the same.
async function updateByExtension() {
  await menu('Проверка/Показать второй выпуск');
  const answer = await until('release 2 is seen', async () => {
    const now = await status();
    return now.hub.latestVersion === NEXT && binderOf(now).latestVersion === '0.1.1' && now;
  });
  expect(answer.hub.updateAvailable && binderOf(answer).updateAvailable, 'update.offered', `hub ${answer.hub.latestVersion}, extension ${binderOf(answer).latestVersion}`);
  await picture('4-updates-offered');
  await automaticUpdates();
  // The client reloads the extension from the new folder and confirms by itself. Clients up to 2.1.1 missed the new
  // folder in 3 of 8 updates here, so one update proves nothing: every one of these has to end without help.
  const took = [];
  for (let round = 1; round <= 6; round++) {
    putBack();
    const before = json(journal).operationId;
    const browser = await open(BROWSERS[0]);
    try {
      // The client still remembers the last round, where 0.1.1 was installed. Only a check tells it that there is an update
      // again, and a click before the page is ready is lost. With automatic updates on the update may start at once.
      await until('the client is offered 0.1.1', async () => json(journal).operationId !== before || browser.evaluate(`(() => {
        let state; try { state = JSON.parse(document.getElementById('state').textContent); } catch { return false; }
        if (state.updateAvailable || state.phase !== 'idle') return true;
        if (!document.getElementById('answer').textContent.endsWith('...')) document.getElementById('check').click();
        return false;
      })()`), 30_000);
      if (json(journal).operationId === before) await browser.evaluate(`document.getElementById('update').click()`);
      let replaced;
      await until(`update ${round}: the new version confirms itself`, () => {
        const now = json(journal);
        if (now.operationId === before) return false;
        if (now.status === 'awaiting_confirmation') replaced ??= Date.now();
        return now.status === 'succeeded';
      }, 30_000);
      took.push(Date.now() - (replaced ?? Date.now()));
      if (wholeRelease() !== '0.1.1') throw new Error(`update ${round} left ${wholeRelease()}`);
      // The next round is the same pair of versions. A client that could not write down its success before the browser
      // closes would take it for one more reload that did not help, and stop after the second.
      await until(`update ${round}: the client has written it down`, async () => {
        const { client } = JSON.parse(await clientSays(browser));
        return client['extensionHub.state']?.runningVersion === '0.1.1' && client['extensionHub.internal']?.reload === null;
      }, 30_000);
      await pause(1000);
    } catch (error) {
      await diagnose('update');
      writeFileSync(join(out, 'hang-update-client.json'), await clientSays(browser));
      throw error;
    } finally { await browser.close(); }
  }
  expect(took.length === 6, 'update.by-the-extension', `6 of 6 confirmed without help, ${took.map((ms) => `${(ms / 1000).toFixed(1)} s`).join(', ')} after the folder was replaced`);
  const { hub } = await status();
  expect(hub.version === HUB && hub.operation?.errorCode === 'HUB_REPLACE_DENIED', 'update.hub-refused-meanwhile', `${hub.version}, ${hub.operation?.status} ${hub.operation?.errorCode}`);
}

/** Off in the window: nothing is installed by itself. On in the extension: the window knows, and the update comes. */
async function automaticUpdates() {
  const choice = async () => (await status()).autoUpdates.binder;
  const before = json(journal).operationId;
  await until('the extension has said that it obeys the switch', async () => await choice() === true);
  await menu(`Extension Hub/${t('action.settings')}`);
  await press('tab-updates', { settings: true });
  await press('auto-binder', { settings: true });
  await until('the hub keeps the choice', async () => await choice() === false);
  await picture('4-automatic-off', true);
  // Now: the hub's own refused update will open the main window anew and in front.
  await menu(`${t('mac.file')}/${t('mac.closeWindow')}`);
  const browser = await open(BROWSERS[0]);
  try {
    const state = (text) => browser.evaluate(`document.getElementById('state').textContent.includes(${JSON.stringify(text)})`);
    await browser.evaluate(`document.getElementById('check').click()`);
    await until('the client sees 0.1.1', () => state('0.1.1'));
    const told = await until('the client takes the choice', () => state('"autoUpdate": false'));
    await pause(8000);
    expect(told && json(journal).operationId === before && wholeRelease() === '0.1.0', 'automatic.off-in-the-window', `0.1.1 is offered, the folder holds ${wholeRelease()}`);
    await browser.evaluate(`document.getElementById('auto').click()`);
    await until('the window knows', async () => await choice() === true);
    await until('the update comes by itself', () => { const now = json(journal); return now.operationId !== before && now.status === 'succeeded'; });
    expect(wholeRelease() === '0.1.1', 'automatic.on-in-the-extension', `${wholeRelease()} without a button`);
  } finally { await browser.close(); }
}

/** Starts over with extension 0.1.0: only the folder changes, as if the person had put it there. */
function putBack() {
  const old = join(work, `old-${Date.now()}`);
  renameSync(binder, old);
  cpSync(join(kit, 'parts', 'extension-0.1.0'), binder, { recursive: true });
}

async function rollback() {
  putBack();
  await press('main-binder', { labels: updateLabels() });
  await until('the folder is replaced', async () => binderOf(await status()).canRollback);
  const updated = wholeRelease();
  await picture('5-rollback-offered');
  await goBack();
  await until('0.1.0 is back', async () => binderOf(await status()).installedVersion === '0.1.0');
  expect(updated === '0.1.1' && wholeRelease() === '0.1.0', 'rollback.by-the-window', `${updated} -> ${wholeRelease()}`);
}

/** The updater needs a third of a second, so its journal is read without a pause. */
function catchUpdater(before, moment) {
  for (const end = Date.now() + 30_000; Date.now() < end;) {
    let now;
    try { now = json(journal); } catch { continue; }
    if (now.operationId !== before && now.executorPid && (now.status === moment || !['queued', 'downloading'].includes(now.status))) return now.executorPid;
  }
  throw new Error(`the updater never reached ${moment}`);
}

/** Kills the updater at different moments and lets the next call put things right. */
async function interrupted() {
  const ends = [];
  const moments = ['queued', 'downloading', 'downloading', 'replacing', 'replacing', 'replacing', 'replacing', 'replacing'];
  for (const [index, moment] of moments.entries()) {
    const before = json(journal).operationId;
    await until('the button of Binder', () => page(`
      if (${JSON.stringify(updateLabels())}.includes(document.querySelector('[data-key="main-binder"]')?.textContent)) return true;
      window.dispatchEvent(new Event('focus'));
      return false;`));
    const clicked = page(`document.querySelector('[data-key="main-binder"]').click(); return true;`);
    const pid = catchUpdater(before, moment);
    let alive = true;
    try { process.kill(pid, 'SIGKILL'); } catch { alive = false; }
    await clicked;
    await pause(300);
    const found = json(journal);
    const folder = wholeRelease();
    // The hub waits 15 minutes before it calls an update dead: make it that old.
    const old = new Date(Date.now() - 3_600_000).toISOString();
    if (['queued', 'downloading', 'replacing'].includes(found.status)) writeFileSync(journal, JSON.stringify({ ...found, startedAt: old, lastProgressAt: old }));
    const { operation } = await native('status');
    const after = wholeRelease();
    const right = ['0.1.0', '0.1.1'].includes(folder) && (after === '0.1.0' ? operation.status === 'failed' && operation.errorCode === 'RECOVERED_AFTER_INTERRUPTION'
      : after === '0.1.1' && operation.status === 'awaiting_confirmation' && operation.canRollback === true);
    ends.push(found.status);
    expect(right, `interrupted.${index + 1}-${moment}`, `${alive ? 'killed' : 'had ended'} while ${found.status}, folder ${folder}; then ${after}, ${operation.status} ${operation.errorCode ?? ''}`);
    if (after === '0.1.1') {
      await goBack();
      await until('0.1.0 is back', async () => binderOf(await status()).installedVersion === '0.1.0');
    }
  }
  expect(['queued', 'downloading', 'replacing'].filter((status) => ends.includes(status)).length >= 2, 'interrupted.really', `the updater died while: ${ends.join(', ')}`);
}

async function selfUpdateRefused() {
  const [before] = await windows();
  const earlier = json(join(hubRoot, 'selfupdate', 'operation.json')).operationId;
  await press('main-hub', { labels: updateLabels() });
  await until('the window is open again', async () => { const now = await windows(); return now.length === 1 && now[0].pid !== before.pid; }, 120_000);
  const { hub } = await status();
  expect(json(join(hubRoot, 'selfupdate', 'operation.json')).operationId !== earlier, 'self-update.the-button-tries-again', hub.operation.errorCode);
  expect(hub.version === HUB && await sealOf(installed) === 'valid', 'self-update.refused-keeps-the-old', `${hub.operation.status} ${hub.operation.errorCode}, seal ${await sealOf(installed)}`);
  const kept = join(hubRoot, 'selfupdate', json(join(hubRoot, 'selfupdate', 'operation.json')).operationId, APP);
  expect(await sealOf(kept) === 'valid', 'self-update.refused-keeps-the-new-app', `for "Show in Finder": seal ${await sealOf(kept)}`);
  const answer = await native('status');
  expect(answer.ok && answer.hubVersion === HUB, 'self-update.refused-still-serves', `hub ${answer.hubVersion}, extension ${answer.installedVersion}`);
  const said = await shown('[data-id="hub"]');
  expect(said.includes(t('state.hub.denied')) && said.includes(t('folder.open')), 'self-update.refused-says-what-to-do', said);
  await picture('6-replacement-refused');
}

async function selfUpdate() {
  const [before] = await windows();
  await press('main-hub', { labels: updateLabels() });
  await until(`hub ${NEXT} opens`, async () => {
    const now = await windows();
    return now.length === 1 && now[0].pid !== before.pid && (await status()).hub.version === NEXT;
  }, 120_000);
  const { hub } = await status(true);
  expect(hub.operation.status === 'succeeded' && hub.updateAvailable === false, 'self-update.window-of-the-next', `${hub.version}, ${hub.operation.status}`);
  const marks = await marksIn(installed);
  expect(await sealOf(installed) === 'valid' && marks === 0, 'self-update.app-is-whole', `seal ${await sealOf(installed)}, ${marks} quarantine marks`);
  await until('the worker ends', async () => (await processes('/worker.app/')).length === 0);
  const product = binderOf(await status());
  expect(product.browsers.every((link) => link.state === 'registered'), 'self-update.still-connected', product.browsers);
  await picture('7-hub-updated');
}

setTimeout(async () => {
  expect(false, 'run.in-time', 'not finished in 20 minutes');
  await diagnose('end');
  finish();
}, 20 * 60_000).unref();

/** Back to the first hub, then the button of the extension: the worker descends from Chrome. */
async function selfUpdateByExtension() {
  await quit();
  renameSync(installed, join(work, 'hub-next.app'));
  await run('/usr/bin/ditto', [join(kit, 'parts', 'first', APP), installed]);
  renameSync(join(hubRoot, 'selfupdate', 'operation.json'), join(work, 'operation.json'));
  const browser = await open(BROWSERS[0]);
  try {
    await browser.evaluate(`document.getElementById('check').click()`);
    await until('the client sees the next hub', () => browser.evaluate(`document.getElementById('state').textContent.includes('${NEXT}')`));
    await browser.evaluate(`document.getElementById('updateHub').click()`);
    await until('the self-update ends', () => existsSync(join(hubRoot, 'selfupdate', 'operation.json')) && ['succeeded', 'failed'].includes(json(join(hubRoot, 'selfupdate', 'operation.json')).status));
    const { status: end, errorCode } = json(join(hubRoot, 'selfupdate', 'operation.json'));
    const { answer, error } = await browser.call(HOST, hello, 30_000);
    const marks = await marksIn(installed);
    expect(end === 'succeeded' && answer?.hubVersion === NEXT && marks === 0 && await sealOf(installed) === 'valid', 'self-update.by-the-extension',
      `${end} ${errorCode ?? ''}, ${error ?? `hub ${answer.hubVersion}`}, ${marks} quarantine marks, seal ${await sealOf(installed)}`);
  } finally { await browser.close(); }
}

/** Removing comes last: a copy of the hub does it after the window has closed. */
async function remove() {
  await quit();
  await run('/usr/bin/open', ['-n', installed]);
  await until('the hub is open', async () => (await status()).success);
  const release = wholeRelease();
  // Not what stays: unfinished copies of the journal, left by the updaters killed above, and the proof for one confirmation.
  const state = () => readdirSync(join(hubRoot, 'products', 'binder')).filter((name) => !name.includes('.tmp-') && name !== 'proof.json').sort();
  const known = state();
  await menu(`Extension Hub/${t('mac.about')}`);
  await press('remove', { settings: true });
  await pause(500);
  await picture('8-remove', true);
  const asks = await shown('.dialog', { settings: true });
  expect(asks.includes(t('remove.text')), 'remove.asks-first', asks);
  // The logs go with the hub.
  cpSync(join(hubRoot, 'logs'), join(out, 'logs'), { recursive: true });
  await press('dialog-primary', { settings: true });
  await until('the window closes', async () => (await windows()).length === 0);
  await until('the app is gone', () => !existsSync(installed));
  await until('the folder of the hub is cleared', () => readdirSync(hubRoot).join() === 'products');
  await pause(1500);
  await run('/usr/sbin/screencapture', ['-x', join(out, '9-removed.png')], 20_000);
  const [worker] = await processes('--remove');
  // The alert waits for the person. Return is its button.
  const key = await run('/usr/bin/osascript', ['-e', `tell application "System Events" to set frontmost of (first process whose unix id is ${worker?.pid}) to true`, '-e', 'delay 0.5', '-e', 'tell application "System Events" to key code 36'], 20_000);
  const ended = await until('the alert is closed', async () => (await processes('--remove')).length === 0, 20_000).catch(() => false);
  expect(Boolean(worker) && ended === true, 'remove.says-how-it-went', worker ? `alert closed by Return: ${ended === true} ${key.text}` : 'no alert');
  const trash = join(home, '.Trash', APP);
  expect(existsSync(trash) || !existsSync(installed), 'remove.app-in-the-trash', existsSync(trash) ? `~/.Trash/${APP}` : 'gone; the Trash cannot be read from here');
  const manifests = BROWSERS.filter(({ data }) => existsSync(join(data, 'NativeMessagingHosts', `${HOST}.json`)));
  expect(manifests.length === 0, 'remove.browsers-forget-it', `${manifests.length} manifests left`);
  expect(wholeRelease() === release, 'remove.extension-stays', `${binder.replace(home, '~')}: ${wholeRelease()}`);
  expect(JSON.stringify(state()) === JSON.stringify(known), 'remove.state-stays', { known, now: state() });
  const copies = () => readdirSync(realpathSync(tmpdir())).filter((name) => name.startsWith('ExtensionHub-remove-'));
  await until('the copy deletes itself', () => copies().length === 0, 15_000).catch(() => {});
  expect(copies().length === 0, 'remove.leaves-no-copy', copies());
}

// A later scenario builds on the earlier ones, so the first surprise ends the run.
try {
  for (const { app } of BROWSERS) // never opened by a person here: do what "Open" in the dialog does
    await run('/usr/bin/sudo', ['-n', '/usr/bin/xattr', '-dr', 'com.apple.quarantine', `/Applications/${app}.app`]);
  console.log(`macOS ${(await run('/usr/bin/sw_vers', ['-productVersion'])).stdout}, ${process.arch}`);
  await install();
  await connect();
  await callDirectly();
  await callFromBrowsers(HUB);
  await confirmFirstInstall();
  await settingsWindow();
  await menuBar();
  await quitAndOpen();
  await hide();
  await withoutPermission(updateByExtension);
  await showAgain();
  await rollback();
  await interrupted();
  await withoutPermission(selfUpdateRefused);
  await selfUpdate();
  await callFromBrowsers(NEXT);
  await selfUpdateByExtension();
  await remove();
} catch (error) {
  expect(false, 'run.finished', error.message);
  await picture('failed').catch(() => {});
  console.log(`The window said: ${await shown('#app').catch((problem) => problem.message)}`);
  await run('/usr/sbin/screencapture', ['-x', join(out, 'screen.png')], 20_000);
}
await crashes();
for (const { pid } of await processes('Contents/MacOS/ExtensionHub')) try { process.kill(pid); } catch { /* ended by itself */ }
finish();

/** macOS writes a report about every program that ended by itself in a wrong way. */
async function crashes() {
  await pause(5000);
  const folder = join(home, 'Library', 'Logs', 'DiagnosticReports');
  const reports = existsSync(folder) ? readdirSync(folder).filter((name) => /^(ExtensionHub|worker)/.test(name) && name.endsWith('.ips')) : [];
  const stories = reports.map((name) => {
    cpSync(join(folder, name), join(out, name));
    const text = readFileSync(join(folder, name), 'utf8');
    const report = JSON.parse(text.slice(text.indexOf('\n')));
    const frames = (report.threads?.[report.faultingThread]?.frames ?? []).slice(0, 14).map(({ imageIndex, symbol }) => `${report.usedImages[imageIndex]?.name}!${symbol ?? '?'}`);
    return `${report.captureTime} started ${report.procLaunch}: ${report.exception?.type} ${report.termination?.indicator}; ${frames.join(' < ')}`;
  });
  expect(stories.length === 0, 'run.nothing-crashed', stories.join('\n'));
}

function finish() {
  if (existsSync(join(hubRoot, 'logs'))) cpSync(join(hubRoot, 'logs'), join(out, 'logs'), { recursive: true });
  writeFileSync(join(out, 'results.json'), JSON.stringify(results, null, 2));
  const failed = results.filter(({ ok }) => !ok);
  console.log(`${results.length} checks, ${failed.length} failed.`);
  process.exit(failed.length === 0 ? 0 : 1);
}
