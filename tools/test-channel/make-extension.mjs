// Builds the hub's test extension: a folder to load with "Load unpacked" and
// to publish as a test release of Binder.
//
//   node tools/test-channel/make-extension.mjs --version 0.1.0 [--out <folder>]
//
// The folder gets the manifest with the test key of Binder (so the browser
// gives it the id a test hub knows), the built client (client/dist: run
// `npm run build` in client/ first) and the files of tools/test-channel/extension.
// Existing files of the same names are replaced; nothing is deleted.

import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { isStableVersion, need, readArguments } from '../release/lib.mjs';
import { products, repo, work } from './lib.mjs';

const SOURCES = ['background.js', 'page.html', 'page.js'];

export function makeExtension({ version, out = join(work, 'extension') }) {
  if (!isStableVersion(version)) throw new Error(`The version must be X.Y.Z, not ${version}.`);
  const client = join(repo, 'client', 'dist', 'hub-client.mjs');
  if (!existsSync(client)) throw new Error('client/dist/hub-client.mjs is missing: run `npm run build` in client/ first.');
  mkdirSync(out, { recursive: true });
  const manifest = {
    manifest_version: 3,
    name: 'Hub test extension',
    description: 'Stands in for Binder on the test channel of Extension Hub.',
    version,
    key: products.binder.manifestKey,
    minimum_chrome_version: '120',
    background: { service_worker: 'background.js', type: 'module' },
    action: { default_title: 'Hub test extension', default_popup: 'page.html' },
    permissions: ['nativeMessaging', 'alarms', 'storage'],
  };
  writeFileSync(join(out, 'manifest.json'), `${JSON.stringify(manifest, null, 2)}\n`);
  for (const name of SOURCES) writeFileSync(join(out, name), readFileSync(join(repo, 'tools', 'test-channel', 'extension', name)));
  writeFileSync(join(out, 'hub-client.mjs'), readFileSync(client));
  return out;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const options = readArguments(process.argv.slice(2), ['version', 'out']);
  const out = makeExtension({ version: need(options, 'version'), out: typeof options.out === 'string' ? options.out : undefined });
  console.log(`Hub test extension ${options.version} in ${out} (id ${products.binder.extensionId}).`);
}
