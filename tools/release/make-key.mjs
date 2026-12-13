// Makes one signing key pair of the release channel.
//
//   node tools/release/make-key.mjs --id hub-1 --private-dir ../ExtensionHub-secrets [--public-dir src/Hub/Keys]
//
// The private half goes to <private-dir>/<id>.private.pem and never into a
// repository; the public half goes to <public-dir>/<id>.pem and is built into
// the hub. An existing key is never replaced: a hub in the field trusts the
// public half it was built with, and a new pair under the same id would make
// every release unverifiable. A new key gets the next number (hub-2).

import { createPublicKey, generateKeyPairSync } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { need, readArguments } from './lib.mjs';

const KEY_ID = /^[a-z][a-z0-9]*-[1-9][0-9]*$/;

export function makeKey({ id, privateFolder, publicFolder }) {
  if (!KEY_ID.test(id)) throw new Error(`A key id looks like hub-1 or binder-2, not ${id}.`);
  const privateFile = join(privateFolder, `${id}.private.pem`);
  const publicFile = join(publicFolder, `${id}.pem`);
  if (existsSync(privateFile)) {
    // The pair exists: only put the public half back where the build expects it.
    const expected = createPublicKey(readFileSync(privateFile, 'utf8')).export({ type: 'spki', format: 'pem' });
    if (existsSync(publicFile)) {
      if (readFileSync(publicFile, 'utf8') !== expected) throw new Error(`${publicFile} is not the public half of ${privateFile}.`);
      return { made: false, privateFile, publicFile };
    }
    mkdirSync(publicFolder, { recursive: true });
    writeFileSync(publicFile, expected);
    return { made: false, privateFile, publicFile };
  }
  if (existsSync(publicFile)) throw new Error(`${publicFile} exists but its private half is not in ${privateFolder}. Use the next key number.`);
  mkdirSync(privateFolder, { recursive: true });
  mkdirSync(publicFolder, { recursive: true });
  const pair = generateKeyPairSync('rsa', { modulusLength: 3072 });
  writeFileSync(privateFile, pair.privateKey.export({ type: 'pkcs8', format: 'pem' }), { flag: 'wx' });
  writeFileSync(publicFile, pair.publicKey.export({ type: 'spki', format: 'pem' }), { flag: 'wx' });
  return { made: true, privateFile, publicFile };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const options = readArguments(process.argv.slice(2), ['id', 'private-dir', 'public-dir']);
  const result = makeKey({
    id: need(options, 'id'),
    privateFolder: resolve(need(options, 'private-dir')),
    publicFolder: resolve(typeof options['public-dir'] === 'string' ? options['public-dir'] : join('src', 'Hub', 'Keys')),
  });
  console.log(`${result.made ? 'Made' : 'Already there'}: private ${result.privateFile}, public ${result.publicFile}.`);
}
