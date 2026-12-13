// Records the movielist-v1 contract fixtures from a released hub executable.
//
//   node tools/record-v1.mjs --exe <MovieListUpdater.exe> --work <empty temp folder>
//   node tools/record-v1.mjs --exe <hub exe> --work <empty temp folder> --check
//
// With --check nothing is written: the answers of the given executable are
// compared with the recorded fixtures and every case that differs is listed.
//
// The executable runs with USERPROFILE, LOCALAPPDATA and APPDATA pointed at the
// work folder, so its data root, journals and the extension folder are all
// temporary. The registry is not redirected: every case here stays on paths
// that never write HKCU RunOnce and never start an executor or a worker.
// See contracts/movielist-v1/README.md for what is and is not recorded.

import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { groups } from './v1-cases.mjs';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const outDir = path.join(repo, 'contracts', 'movielist-v1');
const inputsDir = path.join(outDir, 'inputs');

const isoPattern = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/;
const args = parseArgs(process.argv.slice(2));
if (args['import-catalog'] || args['import-manifest']) {
  importInputs();
  process.exit(0);
}
if (!args.exe || !args.work) {
  console.error('Usage: node tools/record-v1.mjs --exe <hub exe> --work <empty temp folder> [--only <group>] [--check [--accept-differences]]');
  process.exit(2);
}

const product = JSON.parse(fs.readFileSync(path.join(inputsDir, 'movielist.json'), 'utf8'));
const work = path.resolve(args.work);
const marker = path.join(work, '.hub-record-work');
prepareWork();

const profile = path.join(work, 'p');
const local = path.join(profile, 'AppData', 'Local');
const roaming = path.join(profile, 'AppData', 'Roaming');
const data = path.join(local, 'MovieListExtensionUpdater');
const exe = path.join(data, 'MovieListUpdater.exe');
const extParent = path.join(work, 'x');
const ext = path.join(extParent, 'ext');
const env = { ...process.env, USERPROFILE: profile, LOCALAPPDATA: local, APPDATA: roaming };

fs.mkdirSync(data, { recursive: true });
fs.mkdirSync(roaming, { recursive: true });
fs.copyFileSync(path.resolve(args.exe), exe);

const probe = await run(['--component-probe'], null);
const hubVersion = JSON.parse(probe.stdout.toString('utf8')).version;
const catalog = JSON.parse(fs.readFileSync(path.join(inputsDir, 'components.json'), 'utf8'));
// apply_component cases rely on the catalog not being newer than this hub:
// a newer catalog would start a real component update.
const catalogSafe = compareVersions(catalog.components.updater.version, hubVersion) <= 0;
// apply cases with the signed update.json keep the extension folder at that
// version or newer, so a request that passes every check ends in
// UPDATE_NOT_NEWER. Metadata of another release would start a real update.
const release = JSON.parse(fs.readFileSync(path.join(inputsDir, 'update.json'), 'utf8'));

// Hub 2 answers a v1 client like hub 1.2.2 except for the differences listed,
// each with its reason, in hub2-differences.json. Fixtures stay as recorded
// from 1.2.2; a case named there is compared with its "hub2" answer instead.
const hub2 = args.check && compareVersions(hubVersion, '2.0.0') >= 0;
const differencesFile = path.join(outDir, 'hub2-differences.json');
const differences = hub2 ? JSON.parse(fs.readFileSync(differencesFile, 'utf8')) : { cases: {} };
const answerFields = ['exitCode', 'stderr', 'responses', 'after'];
const seenDifferences = new Set();
let differencesChanged = false;
for (const [id, entry] of Object.entries(differences.cases)) {
  if (typeof entry.why !== 'string' || entry.why.trim().length < 20) {
    console.error(`hub2-differences.json: ${id} has no reason`);
    process.exit(2);
  }
}

const machineFields = {};
let failed = 0;
for (const group of groups) {
  if (args.only && args.only !== group.name) continue;
  if (group.needsCatalogAtHubVersion && !catalogSafe) {
    console.error(`SKIPPED ${group.name}: catalog updater ${catalog.components.updater.version} is newer than hub ${hubVersion}`);
    failed++;
    continue;
  }
  if (group.releaseVersion && group.releaseVersion !== release.version) {
    console.error(`SKIPPED ${group.name}: update.json is ${release.version}, the cases are written for ${group.releaseVersion}`);
    failed++;
    continue;
  }
  const recorded = [];
  for (const spec of group.cases) {
    try {
      recorded.push(await recordCase(spec));
      console.log(`ok   ${group.name}/${spec.name}`);
    } catch (error) {
      failed++;
      console.error(`FAIL ${group.name}/${spec.name}: ${error.message}`);
    }
  }
  if (args.check) {
    const expected = JSON.parse(fs.readFileSync(path.join(outDir, `${group.name}.json`), 'utf8')).cases;
    for (const name of new Set([...expected.map((item) => item.name), ...recorded.map((item) => item.name)])) {
      const id = `${group.name}/${name}`;
      let wanted = expected.find((item) => item.name === name);
      let got = recorded.find((item) => item.name === name);
      const declared = hub2 ? differences.cases[id] : undefined;
      if (hub2 && wanted && got) {
        wanted = forHub2(wanted);
        got = forHub2(got);
        if (declared) {
          seenDifferences.add(id);
          const answer = Object.fromEntries(answerFields.filter((key) => key in got).map((key) => [key, got[key]]));
          if (args['accept-differences']) {
            declared.hub2 = answer;
            differencesChanged = true;
            continue;
          }
          if (firstDifference(wanted, got, '') === null) {
            failed++;
            console.error(`STALE ${id}: listed in hub2-differences.json, but the answer equals the v1 recording`);
            continue;
          }
          wanted = { ...wanted, ...(declared.hub2 ?? {}) };
          for (const key of answerFields) if (!(key in (declared.hub2 ?? {}))) delete wanted[key];
        }
      }
      const difference = firstDifference(wanted, got, '');
      if (difference === null) continue;
      failed++;
      console.error(`DIFF ${id} at ${difference}`);
    }
    continue;
  }
  writeJson(path.join(outDir, `${group.name}.json`), {
    contract: 'movielist-v1',
    recordedFrom: { hubVersion, executable: 'MovieListUpdater.exe' },
    group: group.name,
    about: group.about,
    cases: recorded,
  });
}
if (!args.check && Object.keys(machineFields).length) writeJson(path.join(outDir, 'machine-fields.json'), {
  about: 'Field names and JSON types of components.mediaPlayerSuite in a status response. '
    + 'Values depend on the machine (HKLM, the Suite service, its broker) and are recorded as "<machine>".',
  mediaPlayerSuite: machineFields,
});
if (hub2 && !args.only) {
  for (const id of Object.keys(differences.cases)) {
    if (seenDifferences.has(id)) continue;
    failed++;
    console.error(`UNKNOWN ${id}: listed in hub2-differences.json, but there is no such case`);
  }
}
if (differencesChanged) writeJson(differencesFile, differences);
process.exit(failed ? 1 : 0);

// The differences of hub 2 that apply to every case: its own version number
// in the three places a v1 answer carries it, the hub id the probe now names,
// and the backup copy kept next to each journal.
function forHub2(recorded) {
  const copy = structuredClone(recorded);
  const probe = copy.args?.[0] === '--component-probe';
  for (const response of copy.responses ?? []) {
    if (!response || typeof response !== 'object') continue;
    if ('updaterVersion' in response) response.updaterVersion = '<HUB_VERSION>';
    if ('hubVersion' in response) response.hubVersion = '<HUB_VERSION>';
    if (response.components?.updater && 'version' in response.components.updater) {
      response.components.updater.version = '<HUB_VERSION>';
    }
    if (probe) {
      response.version = '<HUB_VERSION>';
      delete response.hubId;
    }
  }
  if (copy.after?.dataFiles) copy.after.dataFiles = copy.after.dataFiles.filter((name) => !name.endsWith('.bak'));
  return copy;
}

// ---------------------------------------------------------------- recording

async function recordCase(spec) {
  resetWork();
  const stamps = new Map();
  const setup = expandSetup(spec.setup ?? {});
  materializeSetup(setup, stamps);
  const requests = (spec.requests ?? []).map((request) => materialize(request, stamps));
  const argv = (spec.args ?? ['<ORIGIN>/', '--parent-window=0']).map((value) => text(value));

  const holder = setup.holdMutex ? await holdMutex() : null;
  const startedAt = Date.now();
  let result;
  try {
    result = await run(argv, spec.rawInput ? Buffer.from(spec.rawInput, 'base64') : frames(requests, spec.rawFrames?.map(text)));
  } finally {
    if (holder) await holder.release();
  }
  const window = [startedAt - 2000, Date.now() + 2000];
  const normalize = (value) => normalizeValue(value, stamps, window);

  const recorded = { name: spec.name, about: spec.about };
  if (spec.volatile) recorded.volatile = spec.volatile;
  recorded.setup = setup;
  recorded.args = spec.args ?? ['<ORIGIN>/', '--parent-window=0'];
  if (spec.rawInput) recorded.rawInput = spec.rawInput;
  else {
    recorded.requests = spec.requests ?? [];
    if (spec.rawFrames) recorded.rawFrames = spec.rawFrames;
  }
  recorded.exitCode = result.code;
  recorded.stderr = normalize(result.stderr.toString('utf8').trim());
  recorded.responses = spec.stdoutIsJson
    ? [normalize(JSON.parse(result.stdout.toString('utf8')))]
    : readFrames(result.stdout).map(normalize);
  if (!spec.stdoutIsJson) recorded.after = normalize(snapshot());
  return recorded;
}

function expandSetup(setup) {
  const expanded = {};
  expanded.install = setup.install === undefined
    ? { extensionPath: '<EXT>', extensionId: '<EXTENSION_ID>', setupVersion: '1.2.2', hostVersion: '1.2.2' }
    : setup.install;
  expanded.extensionFolder = setup.extensionFolder ?? true;
  expanded.manifest = setup.manifest === undefined
    ? { manifest_version: 3, name: 'MovieList', version: '1.6.1', key: '<KEY>' }
    : setup.manifest;
  if (setup.journal) expanded.journal = setup.journal;
  if (setup.componentJournal) expanded.componentJournal = setup.componentJournal;
  if (setup.files) expanded.files = setup.files;
  if (setup.readOnly) expanded.readOnly = setup.readOnly;
  if (setup.holdMutex) expanded.holdMutex = true;
  return expanded;
}

function materializeSetup(setup, stamps) {
  if (setup.install !== null) {
    fs.writeFileSync(path.join(data, 'install.json'),
      typeof setup.install === 'string' ? setup.install : JSON.stringify(materialize(setup.install, stamps), null, 2));
  }
  if (setup.extensionFolder) {
    fs.mkdirSync(ext, { recursive: true });
    if (setup.manifest !== null) {
      fs.writeFileSync(path.join(ext, 'manifest.json'),
        typeof setup.manifest === 'string' ? setup.manifest : JSON.stringify(materialize(setup.manifest, stamps), null, 2));
    }
  }
  if (setup.journal) {
    fs.writeFileSync(path.join(data, 'operation.json'), JSON.stringify(materialize(setup.journal, stamps), null, 2));
  }
  if (setup.componentJournal) {
    fs.mkdirSync(path.join(data, 'components'), { recursive: true });
    fs.writeFileSync(path.join(data, 'components', 'operation.json'),
      JSON.stringify(materialize(setup.componentJournal, stamps), null, 2));
  }
  for (const [name, content] of Object.entries(setup.files ?? {})) {
    const target = text(name);
    assertInsideWork(target);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, typeof content === 'string' ? text(content) : JSON.stringify(materialize(content, stamps), null, 2));
  }
  for (const name of setup.readOnly ?? []) {
    const target = text(name);
    assertInsideWork(target);
    fs.chmodSync(target, 0o444);
  }
}

// Replaces placeholders with real values for this run.
function materialize(value, stamps) {
  if (typeof value === 'string') return text(value);
  if (Array.isArray(value)) return value.map((item) => materialize(item, stamps));
  if (value && typeof value === 'object') {
    if (typeof value.$now === 'number') {
      const instant = Math.floor(Date.now() / 1000) * 1000 + value.$now * 1000;
      stamps.set(instant, value.$now);
      return new Date(instant).toISOString();
    }
    if (value.$pid === 'live') return process.pid;
    if (typeof value.$file === 'string') {
      const content = fs.readFileSync(path.join(outDir, value.$file), 'utf8');
      return value.$trim ? content.trim() : content + (value.$append ?? '');
    }
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, materialize(item, stamps)]));
  }
  return value;
}

function text(value) {
  return value
    .replaceAll('<EXT_PARENT>', extParent)
    .replaceAll('<EXT>', ext)
    .replaceAll('<DATA>', data)
    .replaceAll('<ORIGIN>', `chrome-extension://${product.extensionId}`)
    .replaceAll('<EXTENSION_ID>', product.extensionId)
    .replaceAll('<KEY>', product.manifestKey);
}


// Replaces run-specific values with placeholders.
function normalizeValue(value, stamps, window, key) {
  if (typeof value === 'string') {
    if (isoPattern.test(value)) {
      const instant = Date.parse(value);
      if (stamps.has(instant)) return { $now: stamps.get(instant) };
      if (instant >= window[0] && instant <= window[1]) return '<now>';
      return value;
    }
    return value
      .replaceAll(ext, '<EXT>')
      .replaceAll(extParent, '<EXT_PARENT>')
      .replaceAll(data, '<DATA>')
      .replaceAll(work, '<WORK>');
  }
  if (typeof value === 'number' && key === 'executorPid' && value === process.pid) return { $pid: 'live' };
  if (Array.isArray(value)) return value.map((item) => normalizeValue(item, stamps, window));
  if (value && typeof value === 'object') {
    const result = {};
    for (const [name, item] of Object.entries(value)) {
      if (name === 'mediaPlayerSuite' && key === 'components' && item && typeof item === 'object' && 'installed' in item) {
        for (const [field, fieldValue] of Object.entries(item)) {
          machineFields[field] = fieldValue === null ? 'null' : typeof fieldValue;
        }
        result[name] = '<machine>';
      } else {
        result[name] = normalizeValue(item, stamps, window, name);
      }
    }
    return result;
  }
  return value;
}

function snapshot() {
  const after = {};
  const journal = readJsonIfExists(path.join(data, 'operation.json'));
  if (journal !== undefined) after.journal = journal;
  const componentJournal = readJsonIfExists(path.join(data, 'components', 'operation.json'));
  if (componentJournal !== undefined) after.componentJournal = componentJournal;
  after.dataFiles = listFiles(data).filter((name) => name !== 'MovieListUpdater.exe');
  after.extensionManifest = readJsonIfExists(path.join(ext, 'manifest.json')) ?? null;
  after.updaterFolder = listFiles(path.join(extParent, '.movielist-updater'));
  if (after.extensionManifest?.key === product.manifestKey) after.extensionManifest.key = '<KEY>';
  return after;
}

// ------------------------------------------------------------------ process

function run(argv, input) {
  return new Promise((resolve, reject) => {
    const child = spawn(exe, argv, { env, windowsHide: true });
    const stdout = [];
    const stderr = [];
    const timer = setTimeout(() => { child.kill(); reject(new Error('timed out')); }, 90_000);
    child.stdout.on('data', (chunk) => stdout.push(chunk));
    child.stderr.on('data', (chunk) => stderr.push(chunk));
    child.on('error', (error) => { clearTimeout(timer); reject(error); });
    child.on('close', (code) => {
      clearTimeout(timer);
      resolve({ code, stdout: Buffer.concat(stdout), stderr: Buffer.concat(stderr) });
    });
    child.stdin.on('error', () => {});
    if (input && input.length) child.stdin.write(input);
    child.stdin.end();
  });
}

function frames(requests, rawFrames) {
  const bodies = rawFrames
    ? rawFrames.map((frame) => Buffer.from(frame, 'utf8'))
    : requests.map((request) => Buffer.from(JSON.stringify(request), 'utf8'));
  return Buffer.concat(bodies.flatMap((body) => {
    const header = Buffer.alloc(4);
    header.writeUInt32LE(body.length);
    return [header, body];
  }));
}

function readFrames(buffer) {
  const result = [];
  let offset = 0;
  while (offset + 4 <= buffer.length) {
    const length = buffer.readUInt32LE(offset);
    result.push(JSON.parse(buffer.subarray(offset + 4, offset + 4 + length).toString('utf8')));
    offset += 4 + length;
  }
  if (offset !== buffer.length) throw new Error('stdout is not a sequence of native-messaging frames');
  return result;
}

// Holds the hub's per-user apply mutex in another process for one case.
function holdMutex() {
  return new Promise((resolve, reject) => {
    const script = path.join(repo, 'tools', 'hold-apply-mutex.ps1');
    const child = spawn('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', script], { windowsHide: true });
    const timer = setTimeout(() => { child.kill(); reject(new Error('mutex holder did not start')); }, 30_000);
    let output = '';
    child.stdout.on('data', (chunk) => {
      output += chunk.toString('utf8');
      if (!output.includes('held')) return;
      clearTimeout(timer);
      resolve({
        release: () => new Promise((done) => {
          child.on('close', done);
          child.stdin.write('\n');
          child.stdin.end();
        }),
      });
    });
    child.on('error', (error) => { clearTimeout(timer); reject(error); });
  });
}

// ---------------------------------------------------------------- work area

function prepareWork() {
  if (!path.isAbsolute(work) || work.length < 10) throw new Error('--work must be an absolute temp folder');
  const realLocal = process.env.LOCALAPPDATA ?? '';
  if (realLocal && work.toLowerCase().startsWith(realLocal.toLowerCase()) && !work.toLowerCase().includes('temp')) {
    throw new Error('--work must not be inside the real LocalAppData');
  }
  fs.mkdirSync(work, { recursive: true });
  if (!fs.existsSync(marker)) {
    if (fs.readdirSync(work).length) throw new Error('--work must be empty or a previous work folder of this tool');
    fs.writeFileSync(marker, 'record-v1 work folder\n');
  }
}

function assertInsideWork(target) {
  const resolved = path.resolve(target);
  if (!resolved.toLowerCase().startsWith(work.toLowerCase() + path.sep)) throw new Error(`outside work folder: ${resolved}`);
}

function resetWork() {
  for (const name of fs.readdirSync(data)) {
    if (name === 'MovieListUpdater.exe') continue;
    const target = path.join(data, name);
    assertInsideWork(target);
    fs.rmSync(target, { recursive: true, force: true });
  }
  assertInsideWork(extParent);
  makeWritable(extParent);
  fs.rmSync(extParent, { recursive: true, force: true });
  fs.mkdirSync(extParent, { recursive: true });
}

// Clears the read-only attribute a case may have set.
function makeWritable(root) {
  if (!fs.existsSync(root)) return;
  for (const entry of fs.readdirSync(root, { withFileTypes: true })) {
    const target = path.join(root, entry.name);
    if (entry.isDirectory()) makeWritable(target);
    else fs.chmodSync(target, 0o666);
  }
}

function listFiles(root) {
  if (!fs.existsSync(root)) return [];
  const result = [];
  const walk = (folder, prefix) => {
    for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
      const name = prefix ? `${prefix}/${entry.name}` : entry.name;
      if (entry.isDirectory()) {
        const before = result.length;
        walk(path.join(folder, entry.name), name);
        if (result.length === before) result.push(`${name}/`);
      } else {
        result.push(name);
      }
    }
  };
  walk(root, '');
  return result.sort();
}

function readJsonIfExists(file) {
  if (!fs.existsSync(file)) return undefined;
  try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return '<unreadable>'; }
}

function writeJson(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, JSON.stringify(value, null, 2) + '\n');
}

function parseArgs(list) {
  const result = {};
  for (let index = 0; index < list.length; index++) {
    const name = list[index].replace(/^--/, '');
    const value = list[index + 1];
    if (value === undefined || value.startsWith('--')) result[name] = true;
    else { result[name] = value; index++; }
  }
  return result;
}

function compareVersions(first, second) {
  const a = first.split('.').map(Number);
  const b = second.split('.').map(Number);
  for (let index = 0; index < 4; index++) {
    const difference = (a[index] ?? 0) - (b[index] ?? 0);
    if (difference) return difference;
  }
  return 0;
}

// Path of the first value that differs, or null when both are equal.
function firstDifference(expected, actual, where) {
  if (expected === actual) return null;
  const bothObjects = expected && actual && typeof expected === 'object' && typeof actual === 'object'
    && Array.isArray(expected) === Array.isArray(actual);
  if (!bothObjects) return `${where || '(case)'}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`;
  for (const key of new Set([...Object.keys(expected), ...Object.keys(actual)])) {
    const difference = firstDifference(expected[key], actual[key], where ? `${where}.${key}` : key);
    if (difference !== null) return difference;
  }
  return null;
}

// Copies the signed catalog out of a component input the hub kept on disk and
// the public manifest key out of an extension manifest.
function importInputs() {
  fs.mkdirSync(inputsDir, { recursive: true });
  if (args['import-catalog']) {
    const input = JSON.parse(fs.readFileSync(args['import-catalog'], 'utf8'));
    fs.writeFileSync(path.join(inputsDir, 'components.json'), input.metadataText);
    fs.writeFileSync(path.join(inputsDir, 'components.json.sig'), input.signature);
  }
  if (args['import-manifest']) {
    const manifest = JSON.parse(fs.readFileSync(args['import-manifest'], 'utf8'));
    writeJson(path.join(inputsDir, 'movielist.json'), {
      extensionId: args['extension-id'],
      manifestKey: manifest.key,
    });
  }
}

