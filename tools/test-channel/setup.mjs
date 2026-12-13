// Makes the signing keys of the test channel on this machine:
//   src/Hub/Keys.Test/<key id>.pem                        public, built into a test hub
//   artifacts/test-channel/keys/<key id>.private.pem      private, signs test feeds
// Neither folder is in git. The keys sign nothing that a release hub accepts:
// a release hub is built with src/Hub/Keys only.
//
//   node tools/test-channel/setup.mjs           make the keys that are missing
//   node tools/test-channel/setup.mjs --renew   make all of them anew
//
// A test hub built before --renew no longer accepts new test feeds: build it again.

import { createPublicKey, generateKeyPairSync } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { KEY_IDS, privateKeys, publicKeys } from './lib.mjs';

function publicOf(privatePem) {
  return createPublicKey(privatePem).export({ type: 'spki', format: 'pem' });
}

export function setupKeys({ renew = false, publicFolder = publicKeys, privateFolder = privateKeys } = {}) {
  mkdirSync(publicFolder, { recursive: true });
  mkdirSync(privateFolder, { recursive: true });
  const made = [];
  for (const keyId of KEY_IDS) {
    const privateFile = join(privateFolder, `${keyId}.private.pem`);
    const publicFile = join(publicFolder, `${keyId}.pem`);
    if (!renew && existsSync(privateFile)) {
      // The public half always follows the private one: a hub built with a
      // public key that lost its pair would accept nothing.
      const expected = publicOf(readFileSync(privateFile, 'utf8'));
      if (!existsSync(publicFile) || readFileSync(publicFile, 'utf8') !== expected) {
        writeFileSync(publicFile, expected);
        made.push(`${keyId} (public half restored)`);
      }
      continue;
    }
    const pair = generateKeyPairSync('rsa', { modulusLength: 3072 });
    writeFileSync(privateFile, pair.privateKey.export({ type: 'pkcs8', format: 'pem' }));
    writeFileSync(publicFile, pair.publicKey.export({ type: 'spki', format: 'pem' }));
    made.push(keyId);
  }
  return made;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const unknown = process.argv.slice(2).filter((argument) => argument !== '--renew');
  if (unknown.length > 0) throw new Error(`Unknown argument ${unknown[0]}. Known: --renew.`);
  const made = setupKeys({ renew: process.argv.includes('--renew') });
  console.log(made.length > 0 ? `Test keys made: ${made.join(', ')}. Build the test hub again.` : 'The test keys are already there.');
}
