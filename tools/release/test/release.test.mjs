// Tests of the release scripts: node --test tools/release/test/
// The keys here are made for the test run and never leave memory or the
// temporary folder.

import assert from 'node:assert/strict';
import { generateKeyPairSync } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import {
  CLIENT_FILES, FEED, HUB_ASSET, LOCK, MAC_ASSET, MAC_FEED, RELEASE_FILES, assetUrl, documentText, feedProblems, fileEntry, lockProblems,
  macFeedProblems, readArguments, releaseProblems, signText, verifyText,
} from '../lib.mjs';
import { MAC_APP, MAC_TEST_APP, plist } from '../mac-app.mjs';
import { makeFeed, previousReleases } from '../make-feed.mjs';
import { signRelease } from '../sign.mjs';

const root = mkdtempSync(join(tmpdir(), 'hub-release-test-'));
after(() => rmSync(root, { recursive: true, force: true }));

function keyPair() {
  const pair = generateKeyPairSync('rsa', { modulusLength: 2048 });
  return {
    publicPem: pair.publicKey.export({ type: 'spki', format: 'pem' }),
    privatePem: pair.privateKey.export({ type: 'pkcs8', format: 'pem' }),
  };
}

const hubKey = keyPair();
const otherKey = keyPair();
const keysFolder = join(root, 'keys');
mkdirSync(keysFolder);
writeFileSync(join(keysFolder, 'hub-1.pem'), hubKey.publicPem);
writeFileSync(join(keysFolder, 'binder-1.pem'), otherKey.publicPem);

let folders = 0;
/** A folder as the build jobs leave it: the hub for each system and the four client files. */
function builtFolder(version, exeText = `hub ${version}`) {
  folders += 1;
  const folder = join(root, `release-${folders}`);
  mkdirSync(folder);
  writeFileSync(join(folder, HUB_ASSET), exeText);
  writeFileSync(join(folder, MAC_ASSET), `${exeText} for macOS`);
  for (const name of CLIENT_FILES)
    writeFileSync(join(folder, name), `/* Extension Hub client ${version}. Built from client/ of F1x-hub/ExtensionHub; do not edit. */\n// ${name}\n`);
  return folder;
}

function signedFolder(version, previous = [], previousMac = []) {
  const folder = builtFolder(version);
  makeFeed({ folder, version, keyId: 'hub-1', previous, previousMac, publishedAt: '2026-12-13T10:00:00.000Z' });
  signRelease({ folder, version, keysFolder, privateKeyPem: hubKey.privatePem });
  return folder;
}

const check = (folder, version, extra = {}) => releaseProblems(folder, { version, keysFolder, ...extra });
const has = (problems, text) => assert.ok(problems.some((problem) => problem.includes(text)), `expected "${text}" in:\n${problems.join('\n') || '(no problems)'}`);

test('a signature verifies only with its key and its text', () => {
  const signature = signText(hubKey.privatePem, 'text\n');
  assert.equal(verifyText(hubKey.publicPem, 'text\n', signature), true);
  assert.equal(verifyText(hubKey.publicPem, 'text\n', `${signature}\n`), true);
  assert.equal(verifyText(otherKey.publicPem, 'text\n', signature), false);
  assert.equal(verifyText(hubKey.publicPem, 'text', signature), false);
  assert.equal(verifyText(hubKey.publicPem, 'text\n', 'not base64 at all'), false);
  assert.equal(verifyText('not a key', 'text\n', signature), false);
  // PSS is salted: the same text signs differently each time.
  assert.notEqual(signText(hubKey.privatePem, 'text\n'), signature);
});

test('a built folder becomes a release that verifies', () => {
  const folder = builtFolder('2.0.0');
  const { feed, macFeed, lock } = makeFeed({ folder, version: '2.0.0', keyId: 'hub-1', publishedAt: '2026-12-13T10:00:00.000Z' });
  assert.deepEqual(check(folder, '2.0.0', { signed: false }), []);
  has(check(folder, '2.0.0'), 'hub.json.sig: missing');

  assert.equal(signRelease({ folder, version: '2.0.0', keysFolder, privateKeyPem: hubKey.privatePem }), 'hub-1');
  assert.deepEqual(check(folder, '2.0.0'), []);

  const exe = fileEntry(join(folder, HUB_ASSET));
  assert.deepEqual(feed, {
    schemaVersion: 1, hubId: 'extension-hub', keyId: 'hub-1', version: '2.0.0', assetName: 'ExtensionHubSetup.exe',
    assetUrl: 'https://github.com/F1x-hub/ExtensionHub/releases/download/v2.0.0/ExtensionHubSetup.exe',
    sha256: exe.sha256, size: exe.size, publishedAt: '2026-12-13T10:00:00.000Z',
    releases: [{ version: '2.0.0', sha256: exe.sha256, size: exe.size }],
  });
  const zip = fileEntry(join(folder, MAC_ASSET));
  assert.deepEqual(macFeed, {
    schemaVersion: 1, hubId: 'extension-hub', keyId: 'hub-1', platform: 'macos', version: '2.0.0',
    assets: [{
      arch: 'arm64', assetName: 'ExtensionHub-mac-arm64.zip',
      assetUrl: 'https://github.com/F1x-hub/ExtensionHub/releases/download/v2.0.0/ExtensionHub-mac-arm64.zip', sha256: zip.sha256, size: zip.size,
    }],
    publishedAt: '2026-12-13T10:00:00.000Z',
    releases: [{ version: '2.0.0', sha256: zip.sha256, size: zip.size }],
  });
  // Both extensions compare the lock byte for byte: nothing about the Mac is in it.
  assert.deepEqual(Object.keys(lock.files), [HUB_ASSET, ...CLIENT_FILES]);
  assert.equal(lock.protocolVersion, 2);
  assert.equal(readFileSync(join(folder, FEED), 'utf8'), documentText(feed));
  assert.equal(RELEASE_FILES.length, 12);
});

test('any change to a signed release is noticed', () => {
  const cases = [
    ['the hub file', (folder) => writeFileSync(join(folder, HUB_ASSET), 'hub 2.0.0 '), 'does not match'],
    ['a client file', (folder) => writeFileSync(join(folder, 'hub-client.mjs'), `${readFileSync(join(folder, 'hub-client.mjs'), 'utf8')}x`), 'hub-client.mjs does not match the file'],
    ['the Mac file', (folder) => writeFileSync(join(folder, MAC_ASSET), 'another'), 'hub-mac.json: sha256 or size does not match ExtensionHub-mac-arm64.zip'],
    ['no Mac file', (folder) => rmSync(join(folder, MAC_ASSET)), 'ExtensionHub-mac-arm64.zip: missing'],
    ['hub.json', (folder) => writeFileSync(join(folder, FEED), readFileSync(join(folder, FEED), 'utf8').replace('T10:00', 'T11:00')), 'publishedAt differs'],
    ['hub-mac.json of another day', (folder) => writeFileSync(join(folder, MAC_FEED), readFileSync(join(folder, MAC_FEED), 'utf8').replace('T10:00', 'T11:00')), 'hub-mac.json: publishedAt differs'],
    ['a space in hub-mac.json', (folder) => writeFileSync(join(folder, MAC_FEED), `${readFileSync(join(folder, MAC_FEED), 'utf8')} `), 'hub-mac.json.sig: does not verify'],
    ['the feed of Windows for the Mac', (folder) => { for (const end of ['', '.sig']) writeFileSync(join(folder, MAC_FEED + end), readFileSync(join(folder, FEED + end))); }, 'platform must be macos'],
    ['a space in hub.json', (folder) => writeFileSync(join(folder, FEED), `${readFileSync(join(folder, FEED), 'utf8')} `), 'hub.json.sig: does not verify'],
    ['the lock', (folder) => writeFileSync(join(folder, LOCK), readFileSync(join(folder, LOCK), 'utf8').replace('"protocolVersion": 2', '"protocolVersion": 3')), 'protocolVersion must be 2'],
    ['a signature', (folder) => writeFileSync(join(folder, `${LOCK}.sig`), readFileSync(join(folder, `${FEED}.sig`))), 'hub.lock.json.sig: does not verify'],
    ['Windows line ends', (folder) => writeFileSync(join(folder, FEED), readFileSync(join(folder, FEED), 'utf8').replaceAll('\n', '\r\n')), 'CR line ends'],
    ['an extra file', (folder) => writeFileSync(join(folder, 'notes.txt'), 'x'), 'notes.txt: not a file of a hub release'],
    ['a missing file', (folder) => rmSync(join(folder, 'hub-client.d.mts')), 'hub-client.d.mts: missing'],
    ['an empty file', (folder) => writeFileSync(join(folder, 'hub-client.js'), ''), 'hub-client.js: empty'],
  ];
  for (const [name, change, expected] of cases) {
    const folder = signedFolder('2.0.0');
    assert.deepEqual(check(folder, '2.0.0'), [], name);
    change(folder);
    has(check(folder, '2.0.0'), expected);
  }
  const folder = signedFolder('2.0.0');
  has(check(folder, '2.0.1'), 'version 2.0.0, expected 2.0.1');
  has(check(folder, '2.0.0', { hubId: 'extension-hub-test' }), 'hubId must be extension-hub-test');
  has(check(folder, '2.0.0', { repository: 'someone/else' }), 'assetUrl must be the release address');
  has(releaseProblems(folder, { version: '2.0.0', keysFolder: join(root, 'no-such-keys') }), 'no public key hub-1');
});

test('a client of another version is not released with the hub', () => {
  const folder = builtFolder('2.0.1');
  writeFileSync(join(folder, 'hub-client.js'), '/* Extension Hub client 2.0.0. Built from client/ of F1x-hub/ExtensionHub; do not edit. */\n');
  makeFeed({ folder, version: '2.0.1', keyId: 'hub-1' });
  has(check(folder, '2.0.1', { signed: false }), 'hub-client.js: is not the client of hub 2.0.1');
  assert.throws(() => signRelease({ folder, version: '2.0.1', keysFolder, privateKeyPem: hubKey.privatePem }), /not ready to be signed/);
  assert.equal(existsSync(join(folder, `${FEED}.sig`)), false);
});

test('a key the hub does not know signs nothing', () => {
  const folder = builtFolder('2.0.0');
  makeFeed({ folder, version: '2.0.0', keyId: 'hub-1' });
  assert.throws(() => signRelease({ folder, version: '2.0.0', keysFolder, privateKeyPem: otherKey.privatePem }), /does not match the public key hub-1/);
  assert.equal(existsSync(join(folder, `${FEED}.sig`)), false);
  assert.equal(existsSync(join(folder, `${LOCK}.sig`)), false);

  const unknown = builtFolder('2.0.0');
  makeFeed({ folder: unknown, version: '2.0.0', keyId: 'hub-2' });
  assert.throws(() => signRelease({ folder: unknown, version: '2.0.0', keysFolder, privateKeyPem: hubKey.privatePem }), /No public key hub-2/);
  // A product's key is not a hub key, whatever its number.
  const product = builtFolder('2.0.0');
  makeFeed({ folder: product, version: '2.0.0', keyId: 'binder-1' });
  assert.throws(() => signRelease({ folder: product, version: '2.0.0', keysFolder, privateKeyPem: otherKey.privatePem }), /No public key binder-1/);
  assert.throws(() => signRelease({ folder, version: '2.0.1', keysFolder, privateKeyPem: hubKey.privatePem }), /version 2.0.0, expected 2.0.1/);
});

test('the list of published files is carried from release to release', () => {
  const first = signedFolder('2.0.0');
  const options = { hubId: 'extension-hub', repository: 'F1x-hub/ExtensionHub' };
  const carried = previousReleases(join(first, FEED), keysFolder, options);
  assert.equal(carried.length, 1);

  const second = signedFolder('2.1.0', carried);
  const feed = JSON.parse(readFileSync(join(second, FEED), 'utf8'));
  assert.deepEqual(feed.releases.map((release) => release.version), ['2.0.0', '2.1.0']);
  assert.equal(feed.releases[0].sha256, fileEntry(join(first, HUB_ASSET)).sha256);

  const third = signedFolder('2.0.5', carried);
  assert.deepEqual(JSON.parse(readFileSync(join(third, FEED), 'utf8')).releases.map((release) => release.version), ['2.0.0', '2.0.5']);

  // The same version again is the same file or nothing.
  const again = builtFolder('2.1.0');
  const twoReleases = previousReleases(join(second, FEED), keysFolder, options);
  assert.equal(makeFeed({ folder: again, version: '2.1.0', keyId: 'hub-1', previous: twoReleases }).feed.releases.length, 2);
  const changed = builtFolder('2.1.0', 'another build of 2.1.0');
  assert.throws(() => makeFeed({ folder: changed, version: '2.1.0', keyId: 'hub-1', previous: twoReleases }), /already published with another file/);
  const back = builtFolder('2.0.9');
  assert.throws(() => makeFeed({ folder: back, version: '2.0.9', keyId: 'hub-1', previous: twoReleases }), /would be a step back/);
  assert.throws(() => makeFeed({ folder: back, version: '2.0', keyId: 'hub-1' }), /must be X\.Y\.Z/);
});

test('each system has a list of its own', () => {
  const options = { hubId: 'extension-hub', repository: 'F1x-hub/ExtensionHub' };
  // The first release with a Mac file: Windows goes on with its list, the Mac starts one.
  const first = signedFolder('2.2.0', [{ version: '2.1.1', sha256: 'a'.repeat(64), size: 1 }]);
  assert.equal(previousReleases(join(first, FEED), keysFolder, options).length, 2);
  const carried = previousReleases(join(first, MAC_FEED), keysFolder, options, macFeedProblems);
  assert.deepEqual(carried.map((release) => release.version), ['2.2.0']);

  const second = signedFolder('2.2.1', [], carried);
  const feed = JSON.parse(readFileSync(join(second, MAC_FEED), 'utf8'));
  assert.deepEqual(feed.releases.map((release) => release.version), ['2.2.0', '2.2.1']);
  assert.equal(feed.releases[0].sha256, fileEntry(join(first, MAC_ASSET)).sha256);

  // One feed never continues as the other.
  assert.throws(() => previousReleases(join(first, FEED), keysFolder, options, macFeedProblems), /previous feed is invalid/);
  assert.throws(() => previousReleases(join(first, MAC_FEED), keysFolder, options), /previous feed is invalid/);
});

test('hub-mac.json follows the rules the Mac hub checks', () => {
  const good = JSON.parse(readFileSync(join(signedFolder('2.2.0'), MAC_FEED), 'utf8'));
  assert.deepEqual(macFeedProblems(good), []);
  const broken = (change, expected) => {
    const feed = structuredClone(good);
    change(feed);
    has(macFeedProblems(feed), expected);
  };
  broken((feed) => { feed.platform = 'windows'; }, 'platform must be macos');
  broken((feed) => { feed.assets = []; }, 'assets must be one file');
  broken((feed) => { feed.assets[0].arch = 'x64'; }, 'assets must be one file, for arm64');
  broken((feed) => { feed.assets[0].assetName = HUB_ASSET; }, 'assetName must be ExtensionHub-mac-arm64.zip');
  broken((feed) => { feed.assets[0].assetUrl = assetUrl('F1x-hub/ExtensionHub', '2.2.0'); }, 'assetUrl must be');
  broken((feed) => { feed.assets[0].sha256 = 'b'.repeat(64); }, 'releases must list the current file');
  has(macFeedProblems(null), 'platform must be macos');
});

test('the app of a release and the test app never share an identifier', () => {
  assert.equal(MAC_APP.id, 'io.github.f1x-hub.extension-hub');
  const text = plist(MAC_APP, '2.2.0');
  // ReadHubVersion of the Mac hub finds the version this way.
  assert.equal(/<key>CFBundleShortVersionString<\/key>\s*<string>([^<]+)<\/string>/.exec(text)[1], '2.2.0');
  assert.ok(text.includes('<string>io.github.f1x-hub.extension-hub</string>'));
  assert.ok(!text.toLowerCase().includes('test') && plist(MAC_TEST_APP, '2.2.0').includes('extension-hub.test'));
});

test('the previous feed is believed only with its signature', () => {
  const folder = signedFolder('2.0.0');
  const options = { hubId: 'extension-hub', repository: 'F1x-hub/ExtensionHub' };
  const feedPath = join(folder, FEED);

  assert.throws(() => previousReleases(feedPath, keysFolder, { ...options, hubId: 'extension-hub-test' }), /previous feed is invalid/);
  const text = readFileSync(feedPath, 'utf8');
  writeFileSync(feedPath, text.replace('"size": ', '"size": 1'));
  assert.throws(() => previousReleases(feedPath, keysFolder, options), /does not verify/);
  writeFileSync(feedPath, text);
  assert.equal(previousReleases(feedPath, keysFolder, options).length, 1);
  rmSync(`${feedPath}.sig`);
  assert.throws(() => previousReleases(feedPath, keysFolder, options), /cannot be trusted/);
});

test('hub.json follows the rules the hub checks', () => {
  const folder = signedFolder('2.0.0');
  const good = JSON.parse(readFileSync(join(folder, FEED), 'utf8'));
  assert.deepEqual(feedProblems(good), []);
  const broken = (change, expected) => {
    const feed = structuredClone(good);
    change(feed);
    has(feedProblems(feed), expected);
  };
  broken((feed) => { feed.schemaVersion = 2; }, 'schemaVersion must be 1');
  broken((feed) => { feed.version = '2.0.0-beta'; }, 'version must be X.Y.Z');
  broken((feed) => { feed.version = '02.0.0'; }, 'version must be X.Y.Z');
  broken((feed) => { feed.assetName = 'ExtensionHub.exe'; }, 'assetName must be');
  broken((feed) => { feed.assetUrl = assetUrl('F1x-hub/ExtensionHub', '2.0.1'); }, 'assetUrl must be');
  broken((feed) => { feed.assetUrl = feed.assetUrl.replace('https://github.com', 'http://127.0.0.1:47613/github.com'); }, 'assetUrl must be');
  broken((feed) => { feed.sha256 = feed.sha256.toUpperCase(); }, 'sha256 must be');
  broken((feed) => { feed.size = 0; }, 'size is out of range');
  broken((feed) => { feed.publishedAt = 'yesterday'; }, 'publishedAt is not a date');
  broken((feed) => { feed.releases = []; }, 'releases must list the current file');
  broken((feed) => { feed.releases[0].sha256 = 'a'.repeat(64); }, 'releases must list the current file');
  broken((feed) => { feed.releases.push({ ...feed.releases[0] }); }, 'listed twice');
  broken((feed) => { feed.releases.push({ version: '3.0.0', sha256: 'a'.repeat(64), size: 1 }); }, 'newer than the current one');
  broken((feed) => { feed.releases.push({ version: '1.0', sha256: 'a'.repeat(64), size: 1 }); }, 'a release entry is invalid');
  assert.deepEqual(feedProblems(null), ['hub.json: not an object']);

  const lock = JSON.parse(readFileSync(join(folder, LOCK), 'utf8'));
  assert.deepEqual(lockProblems(lock), []);
  const { 'hub-client.d.ts': dropped, ...fewer } = lock.files;
  has(lockProblems({ ...lock, files: fewer }), 'files must be exactly');
  has(lockProblems({ ...lock, files: { ...lock.files, 'extra.js': dropped } }), 'files must be exactly');
});

test('command lines are read strictly', () => {
  assert.deepEqual(readArguments(['--dir', 'out', '--no-probe', '--version', '2.0.0'], ['dir', 'version', 'no-probe']), { dir: 'out', 'no-probe': true, version: '2.0.0' });
  assert.throws(() => readArguments(['--dri', 'out'], ['dir']), /Unknown argument --dri/);
  assert.throws(() => readArguments(['out'], ['dir']), /Unknown argument out/);
});
