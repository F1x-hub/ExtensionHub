// What the tools of the test channel share: where things are kept, the
// products as a test hub knows them, and a zip writer. Node built-ins only.
//
// Everything made here stays in artifacts/test-channel (not in git), except
// the public halves of the test signing keys, which the test hub is built
// with: src/Hub/Keys.Test (not in git either).

import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { crc32, deflateRawSync } from 'node:zlib';

export const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
export const work = join(repo, 'artifacts', 'test-channel');
export const privateKeys = join(work, 'keys');
export const publicKeys = join(repo, 'src', 'Hub', 'Keys.Test');
export const defaultFeeds = join(work, 'feeds');
export const hubExe = join(work, 'publish', 'ExtensionHub.exe');

export const HUB_ID = 'extension-hub-test';
export const HUB_REPOSITORY = 'F1x-hub/ExtensionHub';
export const FEED_PORT = 47613;
export const KEY_IDS = ['hub-1', 'binder-1', 'movielist-1'];

const extensionKeys = JSON.parse(readFileSync(join(repo, 'tools', 'test-channel', 'extension-keys.json'), 'utf8')).products;

/** The rows of the hub's product table that a release needs, with the test ids. */
export const products = {
  binder: {
    id: 'binder', name: 'Binder', repository: 'F1x-hub/Binder', archivePrefix: 'Binder-extension-', legacy: false, keyId: 'binder-1',
    ...extensionKeys.binder,
  },
  movielist: {
    id: 'movielist', name: 'MovieList', repository: 'F1x-hub/MovieListExtension', archivePrefix: 'MovieList-extension-', legacy: true, keyId: 'movielist-1',
    ...extensionKeys.movielist,
  },
};

export function productOf(id) {
  const product = products[id];
  if (!product) throw new Error(`Unknown product ${id}. Known: ${Object.keys(products).join(', ')}.`);
  return product;
}

export function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex');
}

/**
 * Where the feed server keeps what a hub asks at an https address: a test hub
 * asks https://host/path as http://127.0.0.1:47613/host/path.
 */
export function feedFile(feeds, url) {
  if (!url.startsWith('https://')) throw new Error(`Not an https address: ${url}`);
  const parts = url.slice('https://'.length).split('/');
  if (parts.some((part) => part === '' || part === '.' || part === '..' || /[\\:*?"<>|]/.test(part))) throw new Error(`An address that cannot be a file: ${url}`);
  return join(feeds, ...parts);
}

export function putFeedFile(feeds, url, content) {
  const file = feedFile(feeds, url);
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, content);
  return file;
}

export function readPrivateKey(keyId) {
  const file = join(privateKeys, `${keyId}.private.pem`);
  if (!existsSync(file)) throw new Error(`No test key ${keyId}: run node tools/test-channel/setup.mjs first.`);
  return readFileSync(file, 'utf8');
}

/** True when the path is the folder or lies inside it. */
export function isInside(folder, path) {
  const base = resolve(folder);
  const target = resolve(path);
  return target === base || target.startsWith(base + sep);
}

/** A zip archive of [name, bytes] entries, names with forward slashes. */
export function zip(entries) {
  const local = [];
  const central = [];
  let offset = 0;
  for (const [name, content] of entries) {
    if (name.startsWith('/') || name.includes('\\') || name.split('/').some((part) => part === '' || part === '.' || part === '..'))
      throw new Error(`Not a name for an archive entry: ${name}`);
    const bytes = Buffer.isBuffer(content) ? content : Buffer.from(content);
    const packed = deflateRawSync(bytes);
    const nameBytes = Buffer.from(name, 'utf8');
    const shared = Buffer.alloc(26);
    shared.writeUInt16LE(20, 0); // version needed
    shared.writeUInt16LE(0x0800, 2); // UTF-8 names
    shared.writeUInt16LE(8, 4); // deflate
    shared.writeUInt16LE(0, 6); // time
    shared.writeUInt16LE(0x21, 8); // date: 1980-01-01
    shared.writeUInt32LE(crc32(bytes), 10);
    shared.writeUInt32LE(packed.length, 14);
    shared.writeUInt32LE(bytes.length, 18);
    shared.writeUInt16LE(nameBytes.length, 22);
    shared.writeUInt16LE(0, 24); // no extra field

    const header = Buffer.concat([Buffer.from([0x50, 0x4b, 0x03, 0x04]), shared, nameBytes]);
    const record = Buffer.alloc(46);
    record.writeUInt32LE(0x02014b50, 0);
    record.writeUInt16LE(20, 4); // made by
    shared.copy(record, 6);
    record.writeUInt32LE(offset, 42);
    central.push(record, nameBytes);
    local.push(header, packed);
    offset += header.length + packed.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, directory, end]);
}
