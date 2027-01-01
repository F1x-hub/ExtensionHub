// Signs hub.json, hub-mac.json and hub.lock.json of a release folder and proves the result:
// the folder is checked before signing, and the signatures are verified with
// the public key that is built into the hub (src/Hub/Keys/<key id>.pem). A
// private key that does not match that public key signs nothing.
//
//   node tools/release/sign.mjs --dir <release folder> --version 2.0.0 --keys src/Hub/Keys
//
// The private key is read from the environment variable HUB_SIGNING_KEY (PEM
// text) or, for local work, from --key-file. It is never written anywhere.

import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { DEFAULTS, FEED, SIGNED, need, readArguments, readKeys, releaseProblems, signText, verifyText } from './lib.mjs';

export function signRelease({ folder, version, keysFolder, privateKeyPem, hubId = DEFAULTS.hubId, repository = DEFAULTS.repository }) {
  const before = releaseProblems(folder, { version, keysFolder, hubId, repository, signed: false });
  if (before.length > 0) throw new Error(`The release folder is not ready to be signed:\n${before.join('\n')}`);
  const keyId = JSON.parse(readFileSync(join(folder, FEED), 'utf8')).keyId;
  const publicKey = readKeys(keysFolder, 'hub').find((item) => item.keyId === keyId);
  if (!publicKey) throw new Error(`No public key ${keyId} in ${keysFolder}: a hub could not verify this release.`);

  const signatures = [];
  for (const name of SIGNED) {
    const text = readFileSync(join(folder, name), 'utf8');
    const signature = signText(privateKeyPem, text);
    if (!verifyText(publicKey.pem, text, signature))
      throw new Error(`The private key does not match the public key ${keyId} built into the hub.`);
    signatures.push([name, signature]);
  }
  // Written only when all verified: a folder is either unsigned or whole.
  for (const [name, signature] of signatures) writeFileSync(join(folder, `${name}.sig`), `${signature}\n`);

  const after = releaseProblems(folder, { version, keysFolder, hubId, repository, signed: true });
  if (after.length > 0) throw new Error(`The signed release does not verify:\n${after.join('\n')}`);
  return keyId;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const options = readArguments(process.argv.slice(2), ['dir', 'version', 'keys', 'key-file', 'hub-id', 'repository']);
  const privateKeyPem = typeof options['key-file'] === 'string' ? readFileSync(options['key-file'], 'utf8') : process.env.HUB_SIGNING_KEY;
  if (!privateKeyPem || !privateKeyPem.includes('PRIVATE KEY')) throw new Error('No private key: set HUB_SIGNING_KEY or pass --key-file.');
  const keyId = signRelease({
    folder: need(options, 'dir'), version: need(options, 'version'), keysFolder: need(options, 'keys'), privateKeyPem,
    hubId: typeof options['hub-id'] === 'string' ? options['hub-id'] : DEFAULTS.hubId,
    repository: typeof options.repository === 'string' ? options.repository : DEFAULTS.repository,
  });
  console.log(`Signed ${SIGNED.join(', ')} with ${keyId}; the signatures verify with the key built into the hub.`);
}
