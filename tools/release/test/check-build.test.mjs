// Tests of the parts of check-build.mjs that need no built hub. The whole
// check runs against the real executable in CI and in the release workflow.

import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { deflateRawSync } from 'node:zlib';
import { TEST_FEED_ADDRESS, bundleFiles, embeddedKeys, probeProblems, testChannelWords, versionStrings, wordsFound } from '../check-build.mjs';

const MARK = Buffer.from('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae', 'hex');

/** A file laid out like a single-file .NET executable: host, files, header. */
function bundle(entries, { major = 6 } = {}) {
  const host = Buffer.alloc(64);
  MARK.copy(host, 16);
  const parts = [host];
  let offset = host.length;
  const placed = entries.map(({ name, content, compress }) => {
    const stored = compress ? deflateRawSync(content) : content;
    parts.push(stored);
    const entry = { name, offset, size: content.length, compressed: compress ? stored.length : 0 };
    offset += stored.length;
    return entry;
  });
  const text = (value) => Buffer.concat([Buffer.from([Buffer.byteLength(value)]), Buffer.from(value)]);
  const u32 = (value) => { const bytes = Buffer.alloc(4); bytes.writeUInt32LE(value); return bytes; };
  const i64 = (value) => { const bytes = Buffer.alloc(8); bytes.writeBigInt64LE(BigInt(value)); return bytes; };
  const header = [u32(major), u32(0), u32(placed.length), text('bundle-id'), Buffer.alloc(40)];
  for (const entry of placed) header.push(i64(entry.offset), i64(entry.size), i64(entry.compressed), Buffer.from([1]), text(entry.name));
  const file = Buffer.concat([...parts, ...header]);
  file.writeBigInt64LE(BigInt(offset), 8);
  return file;
}

test('files are taken out of a single-file executable', () => {
  const assembly = Buffer.from('assembly '.repeat(200));
  const files = bundleFiles(bundle([
    { name: 'ExtensionHub.dll', content: assembly, compress: true },
    { name: 'runtimes\\native.dll', content: Buffer.from('native'), compress: false },
  ]));
  assert.deepEqual([...files.keys()], ['ExtensionHub.dll', 'runtimes/native.dll']);
  assert.ok(files.get('ExtensionHub.dll').equals(assembly));
  assert.equal(files.get('runtimes/native.dll').toString(), 'native');
});

test('a file that is not such an executable is refused', () => {
  assert.throws(() => bundleFiles(Buffer.from('just some bytes')), /bundle mark is missing/);
  const twice = Buffer.concat([bundle([{ name: 'a', content: Buffer.from('a') }]), MARK]);
  assert.throws(() => bundleFiles(twice), /missing or repeated/);
  const empty = Buffer.alloc(64);
  MARK.copy(empty, 16);
  assert.throws(() => bundleFiles(empty), /no bundle in it/);
  assert.throws(() => bundleFiles(bundle([{ name: 'a', content: Buffer.from('a') }], { major: 2 })), /unknown bundle format/);
  const cut = bundle([{ name: 'a', content: Buffer.from('aaaa'), compress: false }]);
  cut.writeBigInt64LE(BigInt(cut.length * 2), Number(cut.readBigInt64LE(8)) + 12 + 10 + 40);
  assert.throws(() => bundleFiles(cut), /points outside the file/);
});

test('text is found in both encodings', () => {
  const bytes = Buffer.concat([Buffer.from('one http://127.0.0.1:47613/ two', 'utf8'), Buffer.from('com.binder.updater.test', 'utf16le')]);
  assert.deepEqual(wordsFound(bytes, [TEST_FEED_ADDRESS, 'updater.test', 'extension-hub-test']), [TEST_FEED_ADDRESS, 'updater.test']);
  // The release hub's own local address is not the test feed.
  assert.deepEqual(wordsFound(Buffer.from('http://127.0.0.1:', 'utf16le'), [TEST_FEED_ADDRESS]), []);
});

test('the words of the test channel come from its own files', () => {
  const words = testChannelWords();
  for (const word of [TEST_FEED_ADDRESS, 'updater.test', 'extension-hub-test', 'Extension Hub (Test)', 'bheapicpgfeplgbnegngjchaipihndch', 'gdihjhjjcjcfneoahgfjghjbbkchjfoa'])
    assert.ok(words.includes(word), word);
  assert.equal(words.length, 8);
  assert.ok(words.every((word) => typeof word === 'string' && word.length >= 12));
});

test('built-in keys are read as they were written', () => {
  const pem = '-----BEGIN PUBLIC KEY-----\nMIIBIjANBgkq\nhkiG9w0BAQEF\n-----END PUBLIC KEY-----\n';
  const bytes = Buffer.concat([Buffer.from([0, 1, 2]), Buffer.from(pem), Buffer.from([0xff, 0xfe]), Buffer.from(pem.replaceAll('\n', '\r\n').replace('MIIB', 'MIIC'))]);
  assert.deepEqual(embeddedKeys(bytes), ['MIIBIjANBgkqhkiG9w0BAQEF', 'MIICIjANBgkqhkiG9w0BAQEF']);
  assert.deepEqual(embeddedKeys(Buffer.from('no keys here')), []);
});

test('the probe answer is held to what hubs 1.2.x require', () => {
  const good = { productId: 'movielist', componentId: 'updater', version: '2.0.0', protocolVersion: 1, componentProtocolVersion: 1, hubId: 'extension-hub' };
  assert.deepEqual(probeProblems(JSON.stringify(good), '2.0.0'), []);
  assert.equal(probeProblems(JSON.stringify({ ...good, version: '2.0.1' }), '2.0.0').length, 1);
  assert.equal(probeProblems(JSON.stringify({ ...good, hubId: 'extension-hub-test' }), '2.0.0').length, 1);
  assert.equal(probeProblems(JSON.stringify({ ...good, hubId: undefined }), '2.0.0').length, 1);
  assert.equal(probeProblems(JSON.stringify({ ...good, productId: 'binder' }), '2.0.0').length, 1);
  assert.equal(probeProblems(JSON.stringify({ ...good, componentProtocolVersion: 2 }), '2.0.0').length, 1);
  assert.deepEqual(probeProblems('', '2.0.0'), ['the probe answer is not JSON']);
});

test('file properties are read from the resource Windows shows', { skip: process.platform !== 'win32' }, () => {
  // node.exe is a real signed executable with a version resource.
  const strings = versionStrings(readFileSync(process.execPath));
  assert.equal(strings.ProductName, 'Node.js');
  assert.equal(strings.ProductVersion, process.versions.node);
  assert.throws(() => versionStrings(Buffer.alloc(256)), /Not a Windows executable/);
});
