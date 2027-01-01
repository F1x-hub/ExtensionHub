// The test app for macOS from end to end, used the way a person uses it:
// install from a download, connect, native call from Chrome and Edge, update
// by the extension, rollback, an updater killed at different moments, a
// refused and a successful self-update.
//
//   node tools/mac-test/run.mjs --kit <folder of kit.mjs> --out <new folder>
//
// One line per check, PASS or FAIL; ends with 1 when something failed. Pictures
// of the window, the hub's log and results.json go to --out. For a throwaway
// GitHub runner: it starts and closes Chrome and Edge, changes the rights of
// ~/Applications and leaves the test hub installed.
//
// Runners do not guard private data. A green run says that the code is right,
// not that an ordinary Mac allows it: see docs/macos.md, section 10.

import { execFile, spawn } from 'node:child_process';
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { Browser } from '../mac-probe/browser.mjs';
import { need, readArguments } from '../release/lib.mjs';
import { products, sha256 } from '../test-channel/lib.mjs';

if (process.platform !== 'darwin' || !process.env.GITHUB_ACTIONS) throw new Error('This is for a macOS runner of GitHub only.');
const options = readArguments(process.argv.slice(2), ['kit', 'out']);
const kit = resolve(need(options, 'kit')), out = resolve(need(options, 'out'));
mkdirSync(out, { recursive: true });

const APP = 'Extension Hub (Test).app';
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

let scripts = 0;
/** Runs a script in the page of the open window and returns its value. */
async function page(script, timeout = 30_000) {
  const name = `s${++scripts}`;
  writeFileSync(join(drive, `${name}.part`), script);
  renameSync(join(drive, `${name}.part`), join(drive, `${name}.js`));
  const answer = await until(`the window answers ${script.slice(0, 80)}`, () => existsSync(join(drive, `${name}.json`)) && json(join(drive, `${name}.json`)), timeout);
  if (answer.error) throw new Error(answer.error);
  return answer.value;
}

/** A window that is about to be replaced may swallow a question: ask again. */
async function ask(script) {
  for (let attempt = 0; ; attempt++) {
    try { return await page(script, 10_000); } catch (error) { if (attempt === 5) throw error; }
  }
}

const status = (refresh = false) => ask(`return call('status', { refresh: ${refresh} })`);
const binderOf = (answer) => answer.products.find((product) => product.id === 'binder');
const click = (id) => until(`the button ${id}`, () => page(`
  const button = document.getElementById(${JSON.stringify(id)});
  if (!button || button.disabled) return false;
  button.click();
  return true;`));
const message = () => ask(`return document.getElementById('message').textContent`);

async function picture(name) {
  writeFileSync(join(drive, `${name}.shot`), '');
  await until('a picture', () => existsSync(join(drive, `${name}.png`)) && statSync(join(drive, `${name}.png`)).size > 0).catch(() => {});
  if (existsSync(join(drive, `${name}.png`))) cpSync(join(drive, `${name}.png`), join(out, `${name}.png`));
}

/** The processes whose executable has this text in its path. */
async function processes(text) {
  const { stdout } = await run('/bin/ps', ['-axo', 'pid=,state=,command=']);
  return stdout.split('\n').map((line) => /^\s*(\d+)\s+(\S+)\s+(.*)$/.exec(line)).filter((found) => found && !found[2].startsWith('Z') && found[3].includes(text))
    .map((found) => ({ pid: Number(found[1]), command: found[3] }));
}
const windows = async () => (await processes(`${executable} --setup`));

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
  const environment = await ask(`return call('environment')`);
  const [first] = await processes('ExtensionHub');
  expect(environment.needsInstall === true, 'install.window-offers-it', `started as ${first?.command.replace(home, '~')}`);
  await picture('1-install');
  await click('install');
  await until('the installed hub opens', async () => (await windows()).length === 1);
  await until('the downloaded one ends', async () => (await processes('Contents/MacOS/ExtensionHub')).length === 1);
  const marks = await marksIn(installed);
  expect(await sealOf(installed) === 'valid' && marks === 0, 'install.app-in-home-applications', `seal ${await sealOf(installed)}, ${marks} quarantine marks`);
  const answer = await status(true);
  expect(answer.hub.version === '2.1.1' && answer.hub.updateAvailable === false, 'install.window-of-2.1.1', answer.hub);
}

async function connect() {
  await click('binder-install');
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

async function callDirectly() {
  const started = Date.now();
  const answer = await native('hello');
  expect(answer.ok && answer.connected && answer.hubVersion === '2.1.1', 'call.without-a-browser', `hub ${answer.hubVersion}, ${Date.now() - started} ms`);
}

async function confirmFirstInstall() {
  const operation = await until('the client confirms', async () => {
    const { operation } = binderOf(await status());
    return operation?.status === 'succeeded' && operation;
  });
  expect(operation.version === '0.1.0', 'connect.client-confirmed', operation.status);
}

/** The nearest thing to a refusal by macOS that a runner can do. */
async function withoutPermission(action) {
  chmodSync(applications, 0o555);
  try { await action(); } finally { chmodSync(applications, 0o755); }
}

// The client updates the hub first. The system refuses that here, and the
// extension is updated all the same.
async function updateByExtension() {
  await click('kit-next');
  const answer = await until('release 2 is seen', async () => {
    const now = await status();
    return now.hub.latestVersion === '2.1.2' && binderOf(now).latestVersion === '0.1.1' && now;
  });
  expect(answer.hub.updateAvailable && binderOf(answer).updateAvailable, 'update.offered', `hub ${answer.hub.latestVersion}, extension ${binderOf(answer).latestVersion}`);
  await picture('2-updates-offered');
  const browser = await open(BROWSERS[0]);
  try {
    await browser.evaluate(`document.getElementById('check').click()`);
    await until('the client sees 0.1.1', () => browser.evaluate(`document.getElementById('state').textContent.includes('0.1.1')`));
    await browser.evaluate(`document.getElementById('update').click()`);
    // The client reloads the extension from the new folder and confirms by itself.
    const operation = await until('the new version confirms itself', async () => {
      const { operation } = binderOf(await status());
      return operation?.version === '0.1.1' && operation.status === 'succeeded' && operation;
    }, 90_000);
    expect(wholeRelease() === '0.1.1', 'update.by-the-extension', `${operation.status}: ${wholeRelease()}`);
    const { hub } = await status();
    expect(hub.version === '2.1.1' && hub.operation?.errorCode === 'HUB_REPLACE_DENIED', 'update.hub-refused-meanwhile', `${hub.version}, ${hub.operation?.status} ${hub.operation?.errorCode}`);
  } catch (error) {
    await diagnose('update');
    throw error;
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
  await click('binder-update');
  await until('the folder is replaced', async () => binderOf(await status()).canRollback);
  const updated = wholeRelease();
  await picture('3-rollback-offered');
  await click('binder-rollback');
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
    await until('the button binder-update', () => page(`return document.getElementById('binder-update')?.disabled === false`));
    const clicked = page(`document.getElementById('binder-update').click(); return true;`);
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
      await click('binder-rollback');
      await until('0.1.0 is back', async () => binderOf(await status()).installedVersion === '0.1.0');
    }
  }
  expect(['queued', 'downloading', 'replacing'].filter((status) => ends.includes(status)).length >= 2, 'interrupted.really', `the updater died while: ${ends.join(', ')}`);
}

async function selfUpdateRefused() {
  const [before] = await windows();
  const earlier = json(join(hubRoot, 'selfupdate', 'operation.json')).operationId;
  await click('hub-update');
  await until('the window is open again', async () => { const now = await windows(); return now.length === 1 && now[0].pid !== before.pid; }, 120_000);
  const { hub } = await status();
  expect(json(join(hubRoot, 'selfupdate', 'operation.json')).operationId !== earlier, 'self-update.the-button-tries-again', hub.operation.errorCode);
  expect(hub.version === '2.1.1' && await sealOf(installed) === 'valid', 'self-update.refused-keeps-2.1.1', `${hub.operation.status} ${hub.operation.errorCode}, seal ${await sealOf(installed)}`);
  const kept = join(hubRoot, 'selfupdate', json(join(hubRoot, 'selfupdate', 'operation.json')).operationId, APP);
  expect(await sealOf(kept) === 'valid', 'self-update.refused-keeps-the-new-app', `for "Show in Finder": seal ${await sealOf(kept)}`);
  const answer = await native('status');
  expect(answer.ok && answer.hubVersion === '2.1.1', 'self-update.refused-still-serves', `hub ${answer.hubVersion}, extension ${answer.installedVersion}`);
  await picture('4-replacement-refused');
}

async function selfUpdate() {
  const [before] = await windows();
  await click('hub-update');
  await until('hub 2.1.2 opens', async () => {
    const now = await windows();
    return now.length === 1 && now[0].pid !== before.pid && (await status()).hub.version === '2.1.2';
  }, 120_000);
  const { hub } = await status(true);
  expect(hub.operation.status === 'succeeded' && hub.updateAvailable === false, 'self-update.window-of-2.1.2', `${hub.version}, ${hub.operation.status}`);
  const marks = await marksIn(installed);
  expect(await sealOf(installed) === 'valid' && marks === 0, 'self-update.app-is-whole', `seal ${await sealOf(installed)}, ${marks} quarantine marks`);
  await until('the worker ends', async () => (await processes('worker.app')).length === 0);
  const product = binderOf(await status());
  expect(product.browsers.every((link) => link.state === 'registered'), 'self-update.still-connected', product.browsers);
  await picture('5-hub-updated');
}

setTimeout(async () => {
  expect(false, 'run.in-time', 'not finished in 15 minutes');
  await diagnose('end');
  finish();
}, 15 * 60_000).unref();

/** Back to hub 2.1.1, then the button of the extension: the worker descends from Chrome. */
async function selfUpdateByExtension() {
  for (const { pid } of await windows()) process.kill(pid);
  renameSync(installed, join(work, 'hub-2.1.2.app'));
  await run('/usr/bin/ditto', [join(kit, 'parts', 'first', APP), installed]);
  renameSync(join(hubRoot, 'selfupdate', 'operation.json'), join(work, 'operation.json'));
  const browser = await open(BROWSERS[0]);
  try {
    await browser.evaluate(`document.getElementById('check').click()`);
    await until('the client sees hub 2.1.2', () => browser.evaluate(`document.getElementById('state').textContent.includes('2.1.2')`));
    await browser.evaluate(`document.getElementById('updateHub').click()`);
    await until('the self-update ends', () => existsSync(join(hubRoot, 'selfupdate', 'operation.json')) && ['succeeded', 'failed'].includes(json(join(hubRoot, 'selfupdate', 'operation.json')).status));
    const { status: end, errorCode } = json(join(hubRoot, 'selfupdate', 'operation.json'));
    const { answer, error } = await browser.call(HOST, hello, 30_000);
    const marks = await marksIn(installed);
    expect(end === 'succeeded' && answer?.hubVersion === '2.1.2' && marks === 0 && await sealOf(installed) === 'valid', 'self-update.by-the-extension',
      `${end} ${errorCode ?? ''}, ${error ?? `hub ${answer.hubVersion}`}, ${marks} quarantine marks, seal ${await sealOf(installed)}`);
  } finally { await browser.close(); }
}

// A later scenario builds on the earlier ones, so the first surprise ends the run.
try {
  for (const { app } of BROWSERS) // never opened by a person here: do what "Open" in the dialog does
    await run('/usr/bin/sudo', ['-n', '/usr/bin/xattr', '-dr', 'com.apple.quarantine', `/Applications/${app}.app`]);
  console.log(`macOS ${(await run('/usr/bin/sw_vers', ['-productVersion'])).stdout}, ${process.arch}`);
  await install();
  await connect();
  await callDirectly();
  await callFromBrowsers('2.1.1');
  await confirmFirstInstall();
  await withoutPermission(updateByExtension);
  await rollback();
  await interrupted();
  await withoutPermission(selfUpdateRefused);
  await selfUpdate();
  await callFromBrowsers('2.1.2');
  await selfUpdateByExtension();
} catch (error) {
  expect(false, 'run.finished', error.message);
  await picture('failed').catch(() => {});
  console.log(`The window said: ${await message().catch((problem) => problem.message)}`);
  await run('/usr/sbin/screencapture', ['-x', join(out, 'screen.png')], 20_000);
}
for (const { pid } of await processes('Contents/MacOS/ExtensionHub')) try { process.kill(pid); } catch { /* ended by itself */ }
finish();

function finish() {
  if (existsSync(join(hubRoot, 'logs'))) cpSync(join(hubRoot, 'logs'), join(out, 'logs'), { recursive: true });
  writeFileSync(join(out, 'results.json'), JSON.stringify(results, null, 2));
  const failed = results.filter(({ ok }) => !ok);
  console.log(`${results.length} checks, ${failed.length} failed.`);
  process.exit(failed.length === 0 ? 0 : 1);
}
