// A real test hub against real test feeds, without a browser and without
// installing anything:
//   - the published test hub is started the way a browser starts a native
//     messaging host, with the profile folders pointed at a temporary folder;
//   - a test release of Binder and a newer test hub are published on the feed
//     server with the scripts of this folder and of tools/release;
//   - the hub must find both, which proves the signatures made by the release
//     scripts are the ones the hub verifies, and that it reads 127.0.0.1;
//   - feeds signed with the wrong key, or named for the release channel, must
//     be refused; an extension id of the release channel must not be served.
//
//   node tools/test-channel/smoke.mjs [--exe <ExtensionHub.exe of the test channel>]
//
// Only "status" and "check" are asked: no folder is connected, nothing is
// installed, no RunOnce value and no host registration is written. The script
// reads those registry places before and after and fails if they changed.

import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { readArguments } from '../release/lib.mjs';
import { startFeedServer } from './feed-server.mjs';
import { HUB_ID, feedFile, hubExe, products, readPrivateKey } from './lib.mjs';
import { makeExtension } from './make-extension.mjs';
import { probe, publishHub, publishProduct } from './publish.mjs';

const options = readArguments(process.argv.slice(2), ['exe', 'keep']);
const exe = typeof options.exe === 'string' ? options.exe : hubExe;
if (!existsSync(exe)) throw new Error(`${exe} is missing: publish the test hub first (see README, "The test channel").`);

const RELEASE_BINDER_ID = 'gjbcclblodnhenbfjgfbbjhdmmmpenfh';
const REGISTRY_PLACES = [
  'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\RunOnce',
  'HKCU\\Software\\Google\\Chrome\\NativeMessagingHosts',
  'HKCU\\Software\\Microsoft\\Edge\\NativeMessagingHosts',
];

function registry() {
  return REGISTRY_PLACES.map((place) => {
    try { return execFileSync('reg', ['query', place, '/s'], { encoding: 'latin1', windowsHide: true }); } catch { return '(absent)'; }
  }).join('\n');
}

// Names and sizes of an archive's entries, each read to its end, by .NET's
// ZipArchive: the class the hub opens release archives with.
function dotnetEntries(archive) {
  const script = 'Add-Type -AssemblyName System.IO.Compression.FileSystem; '
    + '$zip = [System.IO.Compression.ZipFile]::OpenRead($env:HUB_SMOKE_ARCHIVE); '
    + 'try { foreach ($entry in $zip.Entries) { $stream = $entry.Open(); $copy = New-Object System.IO.MemoryStream; '
    + '$stream.CopyTo($copy); $stream.Dispose(); [Console]::Out.WriteLine($entry.FullName + "|" + $copy.Length) } } finally { $zip.Dispose() }';
  try {
    return execFileSync('powershell', ['-NoProfile', '-NonInteractive', '-Command', script],
      { env: { ...process.env, HUB_SMOKE_ARCHIVE: archive }, encoding: 'utf8', windowsHide: true }).trim().split(/\r?\n/).sort();
  } catch (error) {
    return [`not readable: ${error.message}`];
  }
}

let failed = 0;
function expect(condition, text, detail) {
  if (condition) console.log(`  ok    ${text}`);
  else {
    failed += 1;
    console.log(`  FAIL  ${text}${detail === undefined ? '' : `\n        ${JSON.stringify(detail)}`}`);
  }
}

const root = mkdtempSync(join(tmpdir(), 'hub-smoke-'));
const feeds = join(root, 'feeds');
mkdirSync(feeds);
let profiles = 0;

/** Starts the hub as a native messaging host of the origin, in a new empty profile. */
function host(origin, requests) {
  profiles += 1;
  const profile = join(root, `profile-${profiles}`);
  const local = join(profile, 'AppData', 'Local');
  const roaming = join(profile, 'AppData', 'Roaming');
  mkdirSync(local, { recursive: true });
  mkdirSync(roaming, { recursive: true });
  const input = Buffer.concat(requests.flatMap((request) => {
    const body = Buffer.from(JSON.stringify(request), 'utf8');
    const header = Buffer.alloc(4);
    header.writeUInt32LE(body.length);
    return [header, body];
  }));
  return new Promise((resolve, reject) => {
    const child = spawn(exe, [origin, '--parent-window=0'], {
      env: { ...process.env, USERPROFILE: profile, LOCALAPPDATA: local, APPDATA: roaming }, windowsHide: true,
    });
    const out = [];
    const timer = setTimeout(() => { child.kill(); reject(new Error('the hub did not answer in 60 seconds')); }, 60000);
    child.stdout.on('data', (chunk) => out.push(chunk));
    child.on('error', (error) => { clearTimeout(timer); reject(error); });
    child.on('close', (code) => {
      clearTimeout(timer);
      const bytes = Buffer.concat(out);
      const answers = [];
      for (let at = 0; at + 4 <= bytes.length;) {
        const length = bytes.readUInt32LE(at);
        answers.push(JSON.parse(bytes.toString('utf8', at + 4, at + 4 + length)));
        at += 4 + length;
      }
      resolve({ code, answers, local });
    });
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

const binder = products.binder;
const origin = (id) => `chrome-extension://${id}/`;
const ask = (action, extra = {}) => ({ protocolVersion: 2, productId: 'binder', requestId: action, action, ...extra });

const before = registry();
const server = await startFeedServer({ feeds });
try {
  console.log('The file');
  const identity = probe(exe);
  expect(identity.hubId === HUB_ID, `it is a hub of the test channel (${identity.hubId} ${identity.version})`, identity);

  console.log('Nothing published');
  const empty = await host(origin(binder.extensionId), [ask('status'), ask('check', { force: true })]);
  const [status, nothing] = empty.answers;
  expect(empty.code === 0 && status?.ok === true && status.connected === false && status.productId === 'binder', 'status is answered for the test id of Binder', status);
  expect(nothing?.ok === true && nothing.latestVersion === undefined && typeof nothing.feedError === 'string', 'check says the feed cannot be read', nothing);
  const kept = existsSync(empty.local) ? readdirSync(empty.local) : [];
  expect(kept.length === 1 && kept[0] === 'ExtensionHub-Test', 'the hub keeps its files only in ExtensionHub-Test', kept);

  console.log('A test release of Binder and a newer test hub');
  const extension = makeExtension({ version: '9.0.1', out: join(root, 'extension') });
  const release = publishProduct({ productId: 'binder', from: extension, feeds, notes: 'Smoke test release' });
  const expected = [...readdirSync(extension).map((name) => `${name}|${statSync(join(extension, name)).size}`),
    `hub-product.json|${JSON.stringify({ productId: 'binder', version: '9.0.1' }).length}`].sort();
  expect(JSON.stringify(dotnetEntries(feedFile(feeds, release.assetUrl))) === JSON.stringify(expected),
    'the archive opens with the .NET library the hub reads archives with', expected);
  publishHub({ exe: Buffer.from('not a real hub: the check only reads the feed'), version: '99.0.0', feeds });
  const found = (await host(origin(binder.extensionId), [ask('check', { force: true })])).answers[0];
  expect(found?.ok === true && found.latestVersion === '9.0.1' && found.notes === 'Smoke test release' && found.feedError === undefined && found.stale !== true,
    'the release signed by the scripts is accepted', found);
  expect(found?.hub?.latestVersion === '99.0.0' && found.hub.updateAvailable === true && found.hub.feedError === undefined,
    'the hub feed signed by the scripts is accepted', found?.hub);
  expect(found?.updateAvailable === false && found.connected === false, 'nothing is offered while no folder is connected', found);

  console.log('Feeds that must be refused');
  publishProduct({ productId: 'binder', from: extension, feeds, privateKeyPem: readPrivateKey('movielist-1') });
  const foreignKey = (await host(origin(binder.extensionId), [ask('check', { force: true })])).answers[0];
  expect(foreignKey?.ok === true && foreignKey.latestVersion === undefined && typeof foreignKey.feedError === 'string',
    'a Binder feed signed with the MovieList key', foreignKey);

  publishProduct({ productId: 'binder', from: extension, feeds, change: (metadata) => { metadata.extensionId = RELEASE_BINDER_ID; } });
  const releaseId = (await host(origin(binder.extensionId), [ask('check', { force: true })])).answers[0];
  expect(releaseId?.latestVersion === undefined && typeof releaseId?.feedError === 'string', 'a feed for the release id of Binder', releaseId);

  rmSync(join(feeds, 'github.com', 'F1x-hub', 'ExtensionHub'), { recursive: true });
  publishHub({ exe: Buffer.from('not a real hub'), version: '99.0.0', feeds, hubId: 'extension-hub' });
  publishProduct({ productId: 'binder', from: extension, feeds });
  const releaseHub = (await host(origin(binder.extensionId), [ask('check', { force: true })])).answers[0];
  expect(releaseHub?.latestVersion === '9.0.1' && releaseHub.hub?.latestVersion === undefined && typeof releaseHub.hub?.feedError === 'string',
    'a hub feed named for the release channel', releaseHub?.hub);

  console.log('Callers');
  const stranger = await host(origin(RELEASE_BINDER_ID), [ask('status')]);
  expect(stranger.code !== 0 && stranger.answers.length === 0, 'the release id of Binder is not served by a test hub', stranger);
  const movielist = (await host(origin(products.movielist.extensionId), [{ ...ask('status'), productId: 'movielist' }])).answers[0];
  expect(movielist?.ok === true && movielist.productId === 'movielist', 'the test id of MovieList is served', movielist);
  const mixed = (await host(origin(products.movielist.extensionId), [ask('status')])).answers[0];
  expect(mixed?.ok === false && mixed.errorCode === 'PRODUCT_MISMATCH', 'MovieList cannot ask as Binder', mixed);

  console.log('This machine');
  expect(registry() === before, 'RunOnce and the host registrations are as they were');
} finally {
  await server.close();
  if (options.keep === true) console.log(`Kept: ${root}`);
  else rmSync(root, { recursive: true, force: true });
}

if (failed > 0) {
  console.error(`\n${failed} check(s) failed.`);
  process.exit(1);
}
console.log('\nThe test hub and the test feeds work together.');
