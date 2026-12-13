// Tests of the test channel's tools: node --test tools/test-channel/test/tools.test.mjs
// No hub is started here; smoke.mjs does that.

import assert from 'node:assert/strict';
import { createPublicKey } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { crc32, inflateRawSync } from 'node:zlib';
import { feedProblems, verifyText } from '../../release/lib.mjs';
import { startFeedServer } from '../feed-server.mjs';
import { HUB_ID, KEY_IDS, feedFile, isInside, products, putFeedFile, sha256, zip } from '../lib.mjs';
import { productMetadata, publishHub, publishProduct } from '../publish.mjs';
import { setupKeys } from '../setup.mjs';

const root = mkdtempSync(join(tmpdir(), 'hub-test-channel-'));
after(() => rmSync(root, { recursive: true, force: true }));

/** Reads an archive back by its central directory, checking sizes and checksums. */
function unzip(archive) {
  const end = archive.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  const count = archive.readUInt16LE(end + 10);
  let at = archive.readUInt32LE(end + 16);
  const files = new Map();
  for (let index = 0; index < count; index += 1) {
    assert.equal(archive.readUInt32LE(at), 0x02014b50);
    const packedSize = archive.readUInt32LE(at + 20);
    const size = archive.readUInt32LE(at + 24);
    const nameLength = archive.readUInt16LE(at + 28);
    const local = archive.readUInt32LE(at + 42);
    const name = archive.toString('utf8', at + 46, at + 46 + nameLength);
    assert.equal(archive.readUInt32LE(local), 0x04034b50);
    const data = local + 30 + archive.readUInt16LE(local + 26) + archive.readUInt16LE(local + 28);
    const content = inflateRawSync(archive.subarray(data, data + packedSize));
    assert.equal(content.length, size, name);
    assert.equal(crc32(content), archive.readUInt32LE(at + 16), name);
    files.set(name, content);
    at += 46 + nameLength;
  }
  return files;
}

test('an archive is read back as it was written', () => {
  const big = Buffer.alloc(300000, 'abc');
  const files = unzip(zip([['manifest.json', '{"version":"1.0.0"}'], ['assets/app.js', big], ['файл.txt', 'текст'], ['empty.txt', '']]));
  assert.deepEqual([...files.keys()], ['manifest.json', 'assets/app.js', 'файл.txt', 'empty.txt']);
  assert.ok(files.get('assets/app.js').equals(big));
  assert.equal(files.get('файл.txt').toString(), 'текст');
  for (const name of ['/manifest.json', 'a\\b.js', '../up.js', 'a//b.js', 'a/./b.js']) assert.throws(() => zip([[name, 'x']]), /Not a name/);
});

test('an https address has one place among the feed files', () => {
  const feeds = join(root, 'place');
  assert.equal(feedFile(feeds, 'https://github.com/F1x-hub/Binder/releases/latest/download/update.json'),
    join(feeds, 'github.com', 'F1x-hub', 'Binder', 'releases', 'latest', 'download', 'update.json'));
  for (const url of ['http://github.com/a', 'https://github.com/../a', 'https://github.com//a', 'https://github.com/a/', 'https://github.com/a:b', 'file:///c:/x'])
    assert.throws(() => feedFile(feeds, url), /address/);
  assert.equal(isInside(feeds, join(feeds, 'a', 'b')), true);
  assert.equal(isInside(feeds, `${feeds}-other`), false);
  assert.equal(isInside(feeds, join(feeds, '..', 'x')), false);
});

test('the test keys are made in pairs and the public half follows the private one', () => {
  const publicFolder = join(root, 'keys-public');
  const privateFolder = join(root, 'keys-private');
  assert.deepEqual(setupKeys({ publicFolder, privateFolder }), KEY_IDS);
  assert.deepEqual(setupKeys({ publicFolder, privateFolder }), []);
  const publicPem = readFileSync(join(publicFolder, 'hub-1.pem'), 'utf8');
  assert.equal(createPublicKey(readFileSync(join(privateFolder, 'hub-1.private.pem'), 'utf8')).export({ type: 'spki', format: 'pem' }), publicPem);

  writeFileSync(join(publicFolder, 'hub-1.pem'), readFileSync(join(publicFolder, 'binder-1.pem')));
  rmSync(join(publicFolder, 'movielist-1.pem'));
  assert.deepEqual(setupKeys({ publicFolder, privateFolder }), ['hub-1 (public half restored)', 'movielist-1 (public half restored)']);
  assert.equal(readFileSync(join(publicFolder, 'hub-1.pem'), 'utf8'), publicPem);

  assert.deepEqual(setupKeys({ publicFolder, privateFolder, renew: true }), KEY_IDS);
  assert.notEqual(readFileSync(join(publicFolder, 'hub-1.pem'), 'utf8'), publicPem);
});

test('a product release is laid out where a test hub asks for it', () => {
  const publicFolder = join(root, 'publish-public');
  const privateFolder = join(root, 'publish-private');
  setupKeys({ publicFolder, privateFolder });
  const key = (id) => readFileSync(join(privateFolder, `${id}.private.pem`), 'utf8');
  const feeds = join(root, 'publish-feeds');
  const extension = join(root, 'publish-extension');
  mkdirSync(join(extension, 'assets'), { recursive: true });
  writeFileSync(join(extension, 'manifest.json'), JSON.stringify({ manifest_version: 3, name: 'x', version: '3.4.5', key: products.binder.manifestKey }));
  writeFileSync(join(extension, 'assets', 'app.js'), '// app');
  // Files the hub itself keeps in a connected folder never go into a release.
  writeFileSync(join(extension, 'hub-proof-0123456789abcdef.json'), '{}');
  writeFileSync(join(extension, 'hub-product.json'), '{"productId":"binder","version":"0.0.1"}');

  const metadata = publishProduct({ productId: 'binder', from: extension, feeds, privateKeyPem: key('binder-1') });
  assert.equal(metadata.assetUrl, 'https://github.com/F1x-hub/Binder/releases/download/v3.4.5/Binder-extension-3.4.5.zip');
  assert.deepEqual(Object.keys(metadata), ['schemaVersion', 'extensionId', 'version', 'assetName', 'assetUrl', 'sha256', 'size', 'publishedAt', 'productId', 'keyId', 'minHubVersion', 'notes']);
  assert.equal(metadata.schemaVersion, 2);
  assert.equal(metadata.extensionId, products.binder.extensionId);

  const latest = join(feeds, 'github.com', 'F1x-hub', 'Binder', 'releases', 'latest', 'download');
  const text = readFileSync(join(latest, 'update.json'), 'utf8');
  assert.deepEqual(JSON.parse(text), metadata);
  assert.equal(verifyText(readFileSync(join(publicFolder, 'binder-1.pem'), 'utf8'), text, readFileSync(join(latest, 'update.json.sig'), 'utf8')), true);
  assert.equal(verifyText(readFileSync(join(publicFolder, 'movielist-1.pem'), 'utf8'), text, readFileSync(join(latest, 'update.json.sig'), 'utf8')), false);

  const archive = readFileSync(join(feeds, 'github.com', 'F1x-hub', 'Binder', 'releases', 'download', 'v3.4.5', 'Binder-extension-3.4.5.zip'));
  assert.equal(sha256(archive), metadata.sha256);
  assert.equal(archive.length, metadata.size);
  const files = unzip(archive);
  assert.deepEqual([...files.keys()], ['assets/app.js', 'manifest.json', 'hub-product.json']);
  assert.deepEqual(JSON.parse(files.get('hub-product.json').toString()), { productId: 'binder', version: '3.4.5' });

  // The key of another product, or of the release build, is not this product's test build.
  writeFileSync(join(extension, 'manifest.json'), JSON.stringify({ manifest_version: 3, name: 'x', version: '3.4.6', key: products.movielist.manifestKey }));
  assert.throws(() => publishProduct({ productId: 'binder', from: extension, feeds, privateKeyPem: key('binder-1') }), /does not carry the test key of Binder/);
  writeFileSync(join(extension, 'manifest.json'), JSON.stringify({ manifest_version: 3, name: 'x', version: '3.4', key: products.binder.manifestKey }));
  assert.throws(() => publishProduct({ productId: 'binder', from: extension, feeds, privateKeyPem: key('binder-1') }), /needs X\.Y\.Z/);
  assert.throws(() => publishProduct({ productId: 'other', from: extension, feeds }), /Unknown product other/);

  // MovieList keeps the feed of hubs 1.x: schema 1 and no release mark.
  const legacy = productMetadata(products.movielist, { version: '1.7.0', archive: Buffer.from('zip') });
  assert.deepEqual(Object.keys(legacy), ['schemaVersion', 'extensionId', 'version', 'assetName', 'assetUrl', 'sha256', 'size', 'publishedAt', 'minUpdaterVersion']);
  assert.equal(legacy.schemaVersion, 1);
  assert.equal(legacy.assetUrl, 'https://github.com/F1x-hub/MovieListExtension/releases/download/v1.7.0/MovieList-extension-1.7.0.zip');
});

test('a test hub release continues the list of published files', () => {
  const publicFolder = join(root, 'hub-public');
  const privateFolder = join(root, 'hub-private');
  setupKeys({ publicFolder, privateFolder });
  const privateKeyPem = readFileSync(join(privateFolder, 'hub-1.private.pem'), 'utf8');
  const feeds = join(root, 'hub-feeds');

  publishHub({ exe: Buffer.from('hub one'), version: '2.0.0', feeds, privateKeyPem });
  const feed = publishHub({ exe: Buffer.from('hub two'), version: '2.1.0', feeds, privateKeyPem });
  assert.equal(feed.hubId, HUB_ID);
  assert.deepEqual(feed.releases.map((release) => release.version), ['2.0.0', '2.1.0']);
  assert.deepEqual(feedProblems(feed, { hubId: HUB_ID }), []);
  assert.throws(() => publishHub({ exe: Buffer.from('another hub two'), version: '2.1.0', feeds, privateKeyPem }), /already published with another file/);

  const latest = join(feeds, 'github.com', 'F1x-hub', 'ExtensionHub', 'releases', 'latest', 'download');
  const text = readFileSync(join(latest, 'hub.json'), 'utf8');
  assert.equal(verifyText(readFileSync(join(publicFolder, 'hub-1.pem'), 'utf8'), text, readFileSync(join(latest, 'hub.json.sig'), 'utf8')), true);
  assert.equal(readFileSync(join(feeds, 'github.com', 'F1x-hub', 'ExtensionHub', 'releases', 'download', 'v2.1.0', 'ExtensionHubSetup.exe'), 'utf8'), 'hub two');
});

test('the feed server gives the published files and nothing else', async () => {
  const feeds = join(root, 'served');
  putFeedFile(feeds, 'https://github.com/F1x-hub/Binder/releases/latest/download/update.json', '{"ok":true}');
  writeFileSync(join(root, 'outside.txt'), 'not published');
  const server = await startFeedServer({ feeds, port: 0 });
  try {
    const get = (path, init) => fetch(`http://127.0.0.1:${server.port}${path}`, init);
    const good = await get('/github.com/F1x-hub/Binder/releases/latest/download/update.json');
    assert.equal(good.status, 200);
    assert.equal(await good.text(), '{"ok":true}');
    assert.equal((await get('/github.com/F1x-hub/Binder/releases/latest/download/update.json.sig')).status, 404);
    assert.equal((await get('/github.com/F1x-hub/Binder')).status, 404);
    assert.equal((await get('/')).status, 400);
    assert.equal((await get('/..%2Foutside.txt')).status, 400);
    // The address parser itself folds this one into /outside.txt, a file of the feeds that does not exist.
    assert.equal((await get('/%2e%2e/outside.txt')).status, 404);
    assert.equal((await get('/github.com%5C..%5C..%5Coutside.txt')).status, 400);
    assert.equal((await get('/github.com/F1x-hub/Binder/releases/latest/download/update.json', { method: 'POST', body: 'x' })).status, 405);
    assert.equal(existsSync(join(root, 'outside.txt')), true);
  } finally {
    await server.close();
  }
});
