// Checks on a real macOS what docs/macos.md assumes about it.
//
//   node tools/mac-probe/run.mjs --out <folder> [--cross <file published on Windows>]
//
// Prints one line per check: PASS, FAIL or INFO, an id, a fact. PASS means the
// system behaves the way docs/macos.md counts on. INFO is a fact with no right
// answer. Ends with 1 when something failed. Screenshots and results.json go to
// --out. Meant for a throwaway GitHub runner: it types on the keyboard,
// starts and closes Chrome and Edge and writes into the home folder (only names
// with "HubMacProbe"), so elsewhere it asks for --on-my-own-mac.

import { execFile } from 'node:child_process';
import { appendFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir, userInfo } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Browser } from './browser.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const option = name => { const at = process.argv.indexOf(name); return at < 0 ? null : process.argv[at + 1]; };
if (process.platform !== 'darwin') fail('This probe runs on macOS only.');
if (!process.env.GITHUB_ACTIONS && !process.argv.includes('--on-my-own-mac')) fail('Not a GitHub runner. Add --on-my-own-mac to run it here.');
const out = resolve(option('--out') ?? fail('--out <folder> is missing.'));
const cross = option('--cross');

const NAME = 'HubMacProbe';
const HOST = 'dev.hubmacprobe.host';
const AGENT = 'dev.hubmacprobe.resume';
const home = homedir();
const work = realpathSync(mkdtempSync(join(tmpdir(), 'hubmacprobe-'))); // /var is a link on macOS
const applications = join(home, 'Applications');
const installed = join(applications, `${NAME}.app`);
const incoming = join(applications, `.${NAME}.incoming.app`);
const support = join(home, 'Library', 'Application Support');
const agentFile = join(home, 'Library', 'LaunchAgents', `${AGENT}.plist`);
const userFolder = join(home, NAME);
const BROWSERS = [
  { id: 'chrome', app: 'Google Chrome', bundle: 'com.google.Chrome', data: join(support, 'Google', 'Chrome') },
  { id: 'chrome-for-testing', app: 'Google Chrome for Testing' },
  { id: 'edge', app: 'Microsoft Edge', bundle: 'com.microsoft.edgemac', data: join(support, 'Microsoft Edge') }
];
const results = [];

function fail(text) { console.error(text); process.exit(2); }
const pause = ms => new Promise(done => setTimeout(done, ms));
const executableOf = app => join(app, 'Contents', 'MacOS', NAME);

/** Runs a program; never throws, a hung one is killed. */
function run(file, args, { timeout = 60_000, cwd } = {}) {
  return new Promise(done => execFile(file, args, { timeout, killSignal: 'SIGKILL', cwd, maxBuffer: 32 * 1024 * 1024 }, (error, stdout, stderr) =>
    done({ code: error ? (typeof error.code === 'number' ? error.code : -1) : 0, killed: !!error?.killed, text: `${stdout}${stderr}`.trim(), stdout: stdout.trim() })));
}

function record(status, id, text) {
  const line = String(text ?? '').replace(/\s+/g, ' ').trim();
  results.push({ status, id, text: line });
  console.log(`${status} ${id} - ${line}`);
}

/** A check returns [passed, text]; an exception is a failure. */
async function check(id, action) {
  try {
    const [passed, text] = await action();
    record(passed ? 'PASS' : 'FAIL', id, text);
    return passed;
  } catch (error) { record('FAIL', id, error.message); return false; }
}

async function inform(id, action) {
  try { record('INFO', id, await action()); } catch (error) { record('INFO', id, error.message); }
}

async function until(action, timeout = 15_000) {
  for (const end = Date.now() + timeout; Date.now() < end; await pause(200)) {
    const value = await action();
    if (value) return value;
  }
  return null;
}

const screenshot = name => run('/usr/sbin/screencapture', ['-x', join(out, `${name}.png`)], { timeout: 20_000 });
const readable = file => existsSync(file) ? readFileSync(file, 'utf8') : '';

/** True while the long job behind the file still counts. */
async function stillCounting(file) {
  await until(() => existsSync(file));
  const first = readable(file);
  await pause(1500);
  return first !== '' && readable(file) !== first;
}

function endJob(file) {
  const pid = Number(readable(file).split(' ')[0]);
  if (pid > 1) try { process.kill(pid, 'SIGKILL'); } catch { /* already gone */ }
}

// ---- building ----

async function publish(version) {
  const folder = join(work, `publish-${version}`);
  const rid = process.arch === 'arm64' ? 'osx-arm64' : 'osx-x64';
  const result = await run('dotnet', ['publish', join(here, 'MacProbe.csproj'), '-c', 'Release', '-r', rid, `-p:Version=${version}`,
    '--artifacts-path', join(work, 'artifacts'), '-o', folder, '--nologo', '-v', 'q'], { timeout: 600_000 });
  if (result.code !== 0) throw new Error(`dotnet publish: ${result.text.slice(-2000)}`);
  return join(folder, NAME);
}

async function makeBundle(binary, app, version) {
  mkdirSync(join(app, 'Contents', 'MacOS'), { recursive: true });
  cpSync(binary, executableOf(app));
  writeFileSync(join(app, 'Contents', 'Info.plist'), `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>dev.hubmacprobe.app</string>
  <key>CFBundleName</key><string>${NAME}</string>
  <key>CFBundleExecutable</key><string>${NAME}</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>${version}</string>
  <key>CFBundleVersion</key><string>${version}</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
`);
  const signed = await run('/usr/bin/codesign', ['--force', '--sign', '-', app]);
  if (signed.code !== 0) throw new Error(`codesign: ${signed.text}`);
  return app;
}

const copyBundle = (from, to) => run('/usr/bin/ditto', [from, to]);
const quarantine = (app, flags) => run('/usr/bin/xattr', ['-r', '-w', 'com.apple.quarantine', `${flags};${Math.floor(Date.now() / 1000).toString(16)};Safari;`, app]);

let requests = 0;
/** Starts the app the way Finder does and lets it act for itself, not for this script. */
async function asApp(app, actions, timeout = 60_000) {
  const request = join(work, `request-${++requests}.json`), answer = join(work, `answer-${requests}.json`);
  writeFileSync(request, JSON.stringify(actions));
  const opened = await run('/usr/bin/open', ['-n', app, '--args', 'act', request, answer], { timeout: 30_000 });
  const text = opened.code === 0 ? await until(() => readable(answer), timeout) : null;
  return text ? JSON.parse(text) : actions.map(({ action }) => ({ action, ok: false, error: `the app did not answer: ${opened.text || 'no answer'}` }));
}

const said = answer => answer.ok ? 'done' : answer.error;

/** Keeps what a system service logged about the probe; returns the number of lines. */
async function keepLog(name, service, minutes = 2) {
  const { stdout } = await run('/usr/bin/log', ['show', '--last', `${minutes}m`, '--style', 'compact', '--info', '--predicate', `process == "${service}"`], { timeout: 120_000 });
  const lines = stdout.split('\n').filter(line => /hubmacprobe/i.test(line));
  writeFileSync(join(out, `${name}.log`), lines.join('\n'));
  return lines.length;
}

// ---- the checks ----

/**
 * Whether macOS guards private data from this app at all. Runner images turn
 * System Integrity Protection off; where the guard is off too, a PASS of the
 * folders, manifest and update checks says nothing about a real Mac.
 */
async function guard(app) {
  await inform('guard.full-disk-access', async () => {
    const answers = await asApp(app, [
      { action: 'list', path: '~/Library/Application Support/com.apple.TCC' }, { action: 'list', path: '~/Library/Safari' }, { action: 'list', path: '~/Library/Mail' }], 40_000);
    return `folders no app may read without Full Disk Access: TCC ${said(answers[0])}; Safari ${said(answers[1])}; Mail ${said(answers[2])}`;
  });
  await inform('guard.log', async () => `${await keepLog('guard-tccd', 'tccd')} lines of tccd about the probe, see guard-tccd.log`);
}

/** On a runner the browsers were never opened by a person; do what "Open" in that dialog does. */
async function acceptBrowsers() {
  if (!process.env.GITHUB_ACTIONS) return;
  for (const { app } of BROWSERS) await run('/usr/bin/sudo', ['-n', '/usr/bin/xattr', '-dr', 'com.apple.quarantine', `/Applications/${app}.app`]);
}

async function signing(app, binary) {
  await inform('system', async () => `macOS ${(await run('/usr/bin/sw_vers', ['-productVersion'])).stdout} ${process.arch}, SIP: ${(await run('/usr/bin/csrutil', ['status'])).stdout}, ${(await run('/usr/sbin/spctl', ['--status'])).text}`);
  await check('sign.dotnet-signs-itself', async () => {
    const text = (await run('/usr/bin/codesign', ['-dv', binary])).text;
    return [/Signature=adhoc/.test(text), `dotnet publish left: ${/flags=\S+/.exec(text)?.[0] ?? text}`];
  });
  if (cross) await check('sign.built-on-windows-runs', async () => {
    const copy = join(work, 'from-windows');
    cpSync(cross, copy);
    await run('/bin/chmod', ['+x', copy]);
    const [signature, version] = [await run('/usr/bin/codesign', ['--verify', '--strict', '-v', copy]), await run(copy, ['version'])];
    return [signature.code === 0 && version.code === 0, `${signature.text}; prints ${version.text || `nothing, code ${version.code}`}`];
  });
  await check('sign.bundle-is-sealed', async () => {
    const verified = await run('/usr/bin/codesign', ['--verify', '--deep', '--strict', '-v', app]);
    return [verified.code === 0, verified.text];
  });
  await check('sign.identity-is-the-build', async () => {
    const text = (await run('/usr/bin/codesign', ['-d', '-r-', app])).text;
    return [/designated => cdhash/.test(text), /designated => .*/.exec(text)?.[0] ?? text];
  });
  await check('sign.damage-is-noticed', async () => {
    const copy = join(work, 'damaged.app');
    await copyBundle(app, copy);
    appendFileSync(join(copy, 'Contents', 'Info.plist'), '<!-- changed -->');
    const verified = await run('/usr/bin/codesign', ['--verify', '--strict', copy]);
    return [verified.code !== 0, verified.text];
  });
  await check('sign.worker-copy-runs', async () => {
    const bare = join(work, 'worker');
    cpSync(executableOf(app), bare);
    const result = await run(bare, ['version']);
    return [result.stdout === '1.0.0', `the executable copied out of its bundle: ${result.text || result.code}`];
  });
}

async function runtime(app) {
  const result = await run(executableOf(app), ['runtime', join(work, 'runtime')], { timeout: 180_000 });
  const lines = result.stdout.split('\n').map(line => /^CHECK (\S+) (PASS|FAIL|INFO) (.*)$/.exec(line)).filter(Boolean);
  for (const [, id, status, text] of lines) record(status, id, text);
  if (lines.length === 0 || ![0, 1].includes(result.code)) record('FAIL', 'rt.finished', `code ${result.code}: ${result.text.slice(-600)}`);
}

/** What a process that is still running does when its own file is replaced. */
async function replacedWhileRunning(app, next) {
  await inform('update.running-process-after-replacement', async () => {
    const copy = join(work, 'victim.app'), signal = join(work, 'victim.go'), answer = join(work, 'victim.txt');
    await copyBundle(app, copy);
    await copyBundle(next, join(work, 'victim-next.app'));
    const job = run(executableOf(copy), ['victim', signal, answer], { timeout: 30_000 });
    await until(() => existsSync(`${answer}.ready`));
    await run('/bin/mv', [copy, join(work, 'victim-old.app')]);
    await run('/bin/mv', [join(work, 'victim-next.app'), copy]);
    writeFileSync(signal, '');
    const ended = await job;
    return readable(answer) || `the process ended with code ${ended.code}: ${ended.text.slice(0, 300)}`;
  });
}

async function installAndUpdate(first, second) {
  await inform('install.from-approved-download', async () => {
    // 00c3: a browser download the user has already allowed. Close to a real first launch, not the same.
    const downloaded = join(work, 'downloaded.app');
    await copyBundle(first, downloaded);
    await quarantine(downloaded, '00c3');
    const [answer] = await asApp(downloaded, [{ action: 'selfInstall', target: join(work, 'self-installed.app') }], 25_000);
    return answer.ok ? `ran from ${answer.source} (quarantine ${answer.sourceQuarantine}), installed copy has quarantine ${answer.targetQuarantine}` : said(answer);
  });
  await check('install.app-creates-app', async () => {
    const [answer] = await asApp(first, [{ action: 'selfInstall', target: installed }]);
    const verified = await run('/usr/bin/codesign', ['--verify', '--strict', installed]);
    return [answer.ok && verified.code === 0, `${said(answer)}; ~/Applications, signature ${verified.code === 0 ? 'valid' : verified.text}`];
  });
  // The updater is a copy of the installed version in the data folder.
  const worker = join(support, NAME, 'worker.app');
  mkdirSync(dirname(worker), { recursive: true });
  await copyBundle(installed, worker);
  await check('update.worker-replaces-app', async () => {
    await copyBundle(second, incoming);
    const [answer] = await asApp(worker, [{ action: 'swap', incoming, target: installed }]);
    const version = await run(executableOf(installed), ['version']);
    return [answer.ok && version.stdout === '2.0.0', `${said(answer)}; now ${version.text}`];
  });
  await check('update.replaced-app-starts', async () => {
    const [answer] = await asApp(installed, [{ action: 'facts' }]);
    return [answer.ok && answer.version === '2.0.0', answer.ok ? `opened without a question, ${answer.version}` : said(answer)];
  });
  await check('update.worker-rolls-back', async () => {
    const [answer] = await asApp(worker, [{ action: 'swap', incoming, target: installed }]);
    const version = await run(executableOf(installed), ['version']);
    return [answer.ok && version.stdout === '1.0.0', `${said(answer)}; now ${version.text}`];
  });
}

/** The way not taken: the app swaps its own bundle and goes on running. Last, because a crash leaves a dialog. */
async function swapItself(first, second) {
  await inform('update.app-swaps-itself', async () => {
    const own = join(applications, `${NAME}.own.app`), next = join(applications, `.${NAME}.next.app`);
    await copyBundle(first, own);
    await copyBundle(second, next);
    const [answer] = await asApp(own, [{ action: 'swap', incoming: next, target: own }], 15_000);
    const version = await run(executableOf(own), ['version']);
    await pause(5000);
    const reports = join(home, 'Library', 'Logs', 'DiagnosticReports');
    const crashes = existsSync(reports) ? readdirSync(reports).filter(name => name.startsWith(NAME)) : [];
    for (const name of crashes) cpSync(join(reports, name), join(out, name));
    return `the bundle is now ${version.text}; the process that did it: ${said(answer)}; crash reports: ${crashes.length}`;
  });
}

async function folders(app) {
  await check('folders.home-folder-needs-no-permission', async () => {
    const [answer] = await asApp(app, [{ action: 'write', path: join(userFolder, 'MovieList', 'manifest.json'), createFolder: true }]);
    return [answer.ok, `${userFolder}/MovieList: ${said(answer)}`];
  });
  for (const folder of ['Desktop', 'Documents', 'Downloads'])
    await inform(`folders.${folder.toLowerCase()}`, async () => said((await asApp(app, [{ action: 'list', path: `~/${folder}` }], 20_000))[0]));
  await screenshot('permission-dialog');

  // macOS 27 guards the data folders of browsers; the manifest folders are said to be left open.
  for (const browser of BROWSERS.filter(({ data, app: name }) => data && existsSync(`/Applications/${name}.app`))) {
    const manifest = join(browser.data, 'NativeMessagingHosts', `${HOST}.json`);
    const write = { action: 'write', path: manifest, createFolder: true, text: manifestText(app, 'a'.repeat(32)) };
    const attempt = async () => (await asApp(app, [write, { action: 'list', path: browser.data }, { action: 'delete', path: manifest }]));
    if (!existsSync(browser.data)) {
      await inform(`manifest.${browser.id}.never-started`, async () => `no data folder yet; ${said((await attempt())[0])}`);
      rmSync(browser.data, { recursive: true, force: true }); // the browser must make its folder itself
    }
    await run('/usr/bin/open', ['-g', '-a', browser.app], { timeout: 30_000 });
    const started = await until(() => existsSync(join(browser.data, 'Local State')), 45_000);
    await pause(3000);
    await run('/usr/bin/pkill', ['-x', browser.app]);
    await pause(2000);
    await check(`manifest.${browser.id}.app-can-register`, async () => {
      const [written, listed, deleted] = await attempt();
      return [!!started && written.ok && deleted.ok, `${started ? 'the browser made its folder' : 'the browser did not start'}; write ${said(written)}, remove ${said(deleted)}; listing the folder above: ${said(listed)}`];
    });
  }
}

const manifestText = (app, extension) => JSON.stringify({
  name: HOST, description: 'Extension Hub macOS probe', path: executableOf(app), type: 'stdio', allowed_origins: [`chrome-extension://${extension}/`]
}, null, 2);

/** After a call without an answer: is the host there, where does it stand, does the page still live. */
async function whoHangs(id, browser) {
  const processes = (await run('/bin/ps', ['-axo', 'pid,ppid,stat,etime,command'])).stdout.split('\n').filter(line => line.includes(executableOf(installed)) && !line.includes('ps -axo'));
  writeFileSync(join(out, `hang-${id}-processes.txt`), processes.join('\n'));
  const host = processes.find(line => line.includes('chrome-extension://'));
  if (host) await run('/usr/bin/sudo', ['-n', '/usr/bin/sample', host.trim().split(/\s+/)[0], '3', '-file', join(out, `hang-${id}-host.txt`)], { timeout: 40_000 });
  await run('/usr/bin/sudo', ['-n', '/usr/bin/sample', String(browser.pid), '3', '-file', join(out, `hang-${id}-browser.txt`)], { timeout: 60_000 });
  await screenshot(`hang-${id}`);
  const page = await browser.evaluate('1 + 1', 10_000).then(() => 'answers', () => 'does not answer');
  return `the page ${page}; the host ${host ? `runs: ${host.trim().slice(0, 60)}` : 'is not running'}`;
}

async function nativeMessaging({ id, app }, next) {
  const binary = `/Applications/${app}.app/Contents/MacOS/${app}`;
  if (!existsSync(binary)) { record(id === 'chrome' ? 'FAIL' : 'INFO', `nm.${id}`, `${binary} is not on this machine`); return; }
  const browser = new Browser(binary, join(work, `profile-${id}`));
  const manifest = join(browser.hostFolder, `${HOST}.json`);
  const job = join(work, `job-${id}`);
  try {
    let extension;
    if (!await check(`nm.${id}.extension-loads`, async () => [extension = await browser.load(join(here, 'extension')), extension])) return;
    await check(`nm.${id}.missing-host`, async () => {
      const { error, answer } = await browser.call(HOST, { action: 'facts' });
      return [/host not found/i.test(error ?? ''), error ?? JSON.stringify(answer)];
    });
    mkdirSync(browser.hostFolder, { recursive: true });
    writeFileSync(manifest, manifestText(installed, extension));
    await check(`nm.${id}.call-without-restart`, async () => {
      const { error, answer, ms } = await browser.call(HOST, { action: 'facts', echo: 'Привет' })
        .catch(async problem => ({ error: `${problem.message}; ${await whoHangs(id, browser)}` }));
      return [answer?.ok && answer.echo === 'Привет' && ms < 20_000, error ?? `${ms} ms, in ${answer.directory}, arguments ${JSON.stringify(answer.args)}`];
    });
    await inform(`nm.${id}.second-call`, async () => { const { ms, error } = await browser.call(HOST, { action: 'facts' }); return error ?? `${ms} ms`; });
    await check(`nm.${id}.twenty-calls`, async () => {
      const times = [];
      for (let number = 1; number <= 20; number++) {
        const result = await browser.call(HOST, { action: 'facts' }, 25_000).catch(error => ({ error: error.message }));
        if (!result.answer?.ok) return [false, `call ${number}: ${result.error}; ${await whoHangs(id, browser)}`];
        times.push(result.ms);
      }
      return [true, `${Math.min(...times)} to ${Math.max(...times)} ms`];
    });
    await inform(`nm.${id}.desktop`, async () => { const { answer, error } = await browser.call(HOST, { action: 'list', path: '~/Desktop' }); return error ?? said(answer); });
    if (id === 'chrome') {
      await check('nm.chrome.call-after-update', async () => {
        await copyBundle(next, `${incoming}.3`);
        await run('/bin/mv', [installed, join(work, 'before-update.app')]);
        await run('/bin/mv', [`${incoming}.3`, installed]);
        const { error, answer } = await browser.call(HOST, { action: 'facts' });
        return [answer?.version === '2.0.0', error ?? `a different build at the same path answers: ${answer.version}`];
      });
    }
    await check(`nm.${id}.job-outlives-browser`, async () => {
      const { error } = await browser.call(HOST, { action: 'spawn', file: job });
      if (error) return [false, error];
      await until(() => existsSync(job));
      await browser.close();
      return [await stillCounting(job), 'the detached job after the browser has ended'];
    });
  } finally {
    await browser.close();
    endJob(job);
  }
}

/** Chrome starts a host the user never approved. Last: a waiting question can hold up every later start. */
async function quarantinedHost(next) {
  await inform('nm.chrome.quarantined-host', async () => {
    const blocked = join(work, 'never-approved.app');
    await copyBundle(next, blocked);
    // Another identifier makes another code hash: a build this system has never seen.
    await run('/usr/bin/codesign', ['--force', '--sign', '-', '--identifier', 'dev.hubmacprobe.never-seen', blocked]);
    await quarantine(blocked, '0083');
    const browser = new Browser('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', join(work, 'profile-quarantine'));
    try {
      const extension = await browser.load(join(here, 'extension'));
      mkdirSync(browser.hostFolder, { recursive: true });
      writeFileSync(join(browser.hostFolder, `${HOST}.json`), manifestText(blocked, extension));
      const shot = pause(8000).then(() => screenshot('quarantined-host'));
      const result = await browser.call(HOST, { action: 'facts' }, 40_000).catch(error => ({ error: error.message }));
      await shot;
      const alive = await browser.evaluate('1 + 1', 10_000).then(() => 'answers', () => 'hangs');
      const lines = await keepLog('quarantined-host-syspolicyd', 'syspolicyd');
      const direct = await run(executableOf(blocked), ['version'], { timeout: 15_000 });
      return `started by Chrome: ${result.error ? `no, ${result.error}` : `it ran, ${result.ms} ms`}; the page then ${alive}; started by a script: ${direct.stdout || `no, ${direct.code}`}; ${lines} log lines of syspolicyd`;
    } finally { await browser.close(); }
  });
}

async function launchAgent() {
  const domain = `gui/${userInfo().uid}`, job = join(work, 'job-agent');
  mkdirSync(dirname(agentFile), { recursive: true });
  writeFileSync(agentFile, `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>${AGENT}</string>
  <key>ProgramArguments</key><array><string>${executableOf(installed)}</string><string>spawn</string><string>${job}</string><string>detached</string></array>
  <key>RunAtLoad</key><true/>
  <key>LimitLoadToSessionType</key><string>Aqua</string>
</dict></plist>
`);
  await check('agent.runs-at-load', async () => {
    const loaded = await run('/bin/launchctl', ['bootstrap', domain, agentFile]);
    return [loaded.code === 0 && !!await until(() => existsSync(job)), loaded.text || 'launchctl bootstrap started it'];
  });
  await screenshot('launch-agent-notice');
  await check('agent.detached-job-survives', async () => {
    await pause(3000);
    const alive = await stillCounting(job);
    await run('/bin/launchctl', ['bootout', `${domain}/${AGENT}`]);
    return [alive && await stillCounting(job), 'after the agent ended and after bootout'];
  });
  endJob(job);
}

async function window(app) {
  const start = async name => {
    const folder = join(work, name), file = join(folder, 'events.jsonl');
    mkdirSync(folder, { recursive: true });
    await run('/usr/bin/open', ['-n', app, '--args', 'window', folder], { timeout: 30_000 });
    const events = () => readable(file).split('\n').filter(Boolean).map(line => JSON.parse(line));
    let commands = 0;
    return {
      events,
      event: (test, timeout) => until(() => events().find(test), timeout),
      command: data => { const target = join(folder, 'commands', `${++commands}`); writeFileSync(`${target}.part`, JSON.stringify(data)); return run('/bin/mv', [`${target}.part`, `${target}.json`]); }
    };
  };
  const page = (action, test = () => true) => ({ event, data }) => event === 'page' && data.action === action && test(data.args);
  const type = async script => {
    const result = await run('/usr/bin/osascript', ['-e', `tell application "System Events" to ${script}`], { timeout: 20_000 });
    if (result.code !== 0) throw new Error(`osascript: ${result.text}`);
  };
  const running = async pid => (await run('/bin/ps', ['-p', String(pid)])).code === 0;

  const first = await start('window');
  const begun = await first.event(({ event }) => event === 'started');
  if (!await check('window.opens', async () => [!!begun, begun ? `pid ${begun.data.pid}` : 'the app did not start'])) { await screenshot('window-failed'); return; }
  const hello = await first.event(page('hello'));
  await check('window.page-loads', async () => [!!hello, hello ? `${hello.data.args.origin}, ${hello.data.args.agent}` : JSON.stringify(first.events())]);
  await check('window.messages-both-ways', async () => {
    const echo = await first.event(page('echo'));
    return [echo?.data.args.text === 'Кириллица \u2028 </script> "\'\\ \u{1F4E6}', JSON.stringify(echo?.data.args ?? null)];
  });
  await screenshot('window');
  await check('window.cmd-c', async () => {
    await type('keystroke "a" using command down');
    await type('keystroke "c" using command down');
    await pause(500);
    const copied = (await run('/usr/bin/pbpaste', [])).stdout;
    return [copied === 'copied by the menu', `clipboard: ${copied}`];
  });
  await check('window.cmd-v', async () => {
    await run('/bin/bash', ['-c', 'printf "pasted by the menu" | /usr/bin/pbcopy']);
    await type('keystroke "v" using command down');
    const typed = await first.event(page('typed', args => args.value.includes('pasted by the menu')), 5000);
    return [!!typed, JSON.stringify(typed?.data.args ?? null)];
  });
  await check('window.dark-and-light', async () => {
    const other = !hello?.data.args.dark;
    await first.command({ command: 'appearance', name: other ? 'NSAppearanceNameDarkAqua' : 'NSAppearanceNameAqua' });
    const changed = await first.event(page('scheme', args => args.dark === other), 5000);
    return [!!changed, `the page followed the change to ${other ? 'dark' : 'light'}: ${!!changed}`];
  });
  await check('window.folder-dialog', async () => {
    const folder = join(userFolder, 'MovieList');
    mkdirSync(folder, { recursive: true });
    await first.command({ command: 'chooseFolder', path: folder });
    await first.event(({ event }) => event === 'panel');
    await pause(6000);
    await screenshot('folder-dialog');
    let chosen;
    for (let attempt = 0; attempt < 5 && !chosen; attempt++) {
      await type('key code 36'); // Return: the default button
      chosen = await first.event(({ event }) => event === 'folder', 6000);
    }
    return [chosen?.data.path === folder, `chosen: ${chosen?.data.path}`];
  });
  await check('window.hub-page-unchanged', async () => {
    const before = first.events().length;
    await first.command({ command: 'navigate', path: 'hub/index.html' });
    const asked = await until(() => first.events().slice(before).find(({ event, data }) => event === 'page' && data.action !== 'pageError'), 10_000);
    await pause(1500);
    await screenshot('hub-page');
    const drawn = join(out, 'hub-page-by-webkit.png');
    await first.command({ command: 'snapshot', path: drawn });
    await first.event(({ event }) => event === 'snapshot', 10_000);
    record('INFO', 'window.drawn-by-webkit', existsSync(drawn) ? `hub-page-by-webkit.png, ${readFileSync(drawn).length} bytes` : 'no snapshot');
    return [!!asked, asked ? `hub.js asked the host for "${asked.data.action}"` : JSON.stringify(first.events().slice(before))];
  });
  await check('window.no-errors', async () => {
    const errors = first.events().filter(({ event, data }) => event === 'error' || data.action === 'pageError');
    return [errors.length === 0, errors.length ? JSON.stringify(errors) : 'no page, policy or host errors'];
  });
  await check('window.cmd-q', async () => {
    await type('keystroke "q" using command down');
    return [!!await until(async () => !await running(begun.data.pid), 10_000), 'the process ended'];
  });
  await check('window.cmd-w', async () => {
    const second = await start('window-close');
    const again = await second.event(({ event }) => event === 'started');
    await second.event(page('echo'));
    await type('keystroke "w" using command down');
    return [!!await until(async () => !await running(again.data.pid), 10_000), 'closing the last window ended the process'];
  });
  await run('/usr/bin/pkill', ['-f', `${executableOf(app)} window`]);
}

async function firstLaunch(app) {
  await inform('control.safari', async () => {
    // Apple's own WebKit window: if it is blank on the screenshot too, the screenshot is to blame.
    const page = join(work, 'control.html');
    writeFileSync(page, '<h1>Control page in Safari</h1>');
    await run('/usr/bin/open', ['-a', 'Safari', page], { timeout: 30_000 });
    await pause(8000);
    await screenshot('control-safari');
    await run('/usr/bin/pkill', ['-x', 'Safari']);
    return 'see control-safari.png';
  });
  await inform('browser.opens-extensions-page', async () => {
    const opened = await run('/usr/bin/open', ['-a', 'Google Chrome', 'chrome://extensions'], { timeout: 30_000 });
    await pause(6000);
    await screenshot('extensions-page');
    await run('/usr/bin/pkill', ['-x', 'Google Chrome']);
    return `open ended with ${opened.code} ${opened.text}; see extensions-page.png`;
  });
  const downloaded = join(work, 'first-launch.app');
  await copyBundle(app, downloaded);
  await quarantine(downloaded, '0083');
  await inform('first-launch.assessment', async () => (await run('/usr/sbin/spctl', ['--assess', '--type', 'execute', '-vv', downloaded])).text);
  // The button in System Settings needs a person; this shows only that the app waits for it.
  await check('first-launch.is-blocked', async () => {
    const [answer] = await asApp(downloaded, [{ action: 'facts' }], 12_000);
    await screenshot('first-launch');
    return [!answer.ok, answer.ok ? `it ran from ${answer.executable}` : 'the app did not start; see first-launch.png for the words the user reads'];
  });
}

// ---- the order ----

mkdirSync(out, { recursive: true });
try {
  const binary = await publish('1.0.0');
  const first = await makeBundle(binary, join(work, 'first', `${NAME}.app`), '1.0.0');
  const second = await makeBundle(await publish('2.0.0'), join(work, 'second', `${NAME}.app`), '2.0.0');
  await signing(first, binary);
  await runtime(first);
  await replacedWhileRunning(first, second);
  await acceptBrowsers();
  await installAndUpdate(first, second);
  await guard(installed);
  await window(installed);
  await folders(installed);
  for (const browser of BROWSERS) await nativeMessaging(browser, second);
  await launchAgent();
  await firstLaunch(first);
  await swapItself(first, second);
  await quarantinedHost(second);
} catch (error) {
  record('FAIL', 'probe', error.stack);
} finally {
  await run('/bin/launchctl', ['bootout', `gui/${userInfo().uid}/${AGENT}`]);
  const left = existsSync(applications) ? readdirSync(applications).filter(name => name.includes(NAME)).map(name => join(applications, name)) : [];
  for (const path of [...left, agentFile, userFolder, join(support, NAME)]) rmSync(path, { recursive: true, force: true });
}

const failed = results.filter(({ status }) => status === 'FAIL');
writeFileSync(join(out, 'results.json'), JSON.stringify(results, null, 2));
if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY,
  `| | check | what was seen |\n|---|---|---|\n${results.map(({ status, id, text }) => `| ${status} | ${id} | ${text.replaceAll('|', '\\|').slice(0, 400)} |`).join('\n')}\n`);
console.log(`\n${results.filter(({ status }) => status === 'PASS').length} passed, ${failed.length} failed${failed.length ? `: ${failed.map(({ id }) => id).join(', ')}` : ''}.`);
process.exit(failed.length ? 1 : 0);
