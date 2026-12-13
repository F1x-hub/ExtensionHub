// Builds the files a product takes from a hub release:
//   dist/hub-client.mjs    ES module (Binder)
//   dist/hub-client.js     script, global ExtensionHubClient (MovieList)
//   dist/hub-client.d.mts  types of the module: TypeScript looks for this name
//                          next to an import of "./hub-client.mjs"
//   dist/hub-client.d.ts   the same types for an import without the extension
// The client carries the hub's version number.

import { build } from 'esbuild';
import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const dist = join(root, 'dist');
const typesOut = join(root, '.test-build', 'types');

export function hubVersion() {
  const project = readFileSync(join(root, '..', 'src', 'Hub', 'ExtensionHub.csproj'), 'utf8');
  const match = /<Version>(\d+\.\d+\.\d+)<\/Version>/.exec(project);
  if (!match) throw new Error('No <Version> in src/Hub/ExtensionHub.csproj.');
  return match[1];
}

const version = hubVersion();
const banner = `/* Extension Hub client ${version}. Built from client/ of F1x-hub/ExtensionHub; do not edit. */`;
const shared = {
  entryPoints: [join(root, 'src', 'index.ts')],
  bundle: true,
  target: 'es2022',
  charset: 'utf8',
  legalComments: 'none',
  define: { __HUB_CLIENT_VERSION__: JSON.stringify(version) },
  banner: { js: banner },
  logLevel: 'warning',
};

rmSync(dist, { recursive: true, force: true });
mkdirSync(dist, { recursive: true });

await build({ ...shared, format: 'esm', outfile: join(dist, 'hub-client.mjs') });
await build({ ...shared, format: 'iife', globalName: 'ExtensionHubClient', outfile: join(dist, 'hub-client.js') });

// Types: every public type lives in src/types.ts and src/index.ts refers to
// nothing else, so the single file is the two declarations put together.
rmSync(typesOut, { recursive: true, force: true });
execFileSync(process.execPath, [
  join(root, 'node_modules', 'typescript', 'bin', 'tsc'),
  '-p', join(root, 'tsconfig.json'),
  '--noEmit', 'false', '--declaration', '--emitDeclarationOnly', '--removeComments', 'false',
  '--rootDir', root, '--outDir', typesOut,
], { stdio: 'inherit' });

const fromTypes = /^\s*(import|export)\s+(type\s+)?(\*|\{[^}]*\})\s+from\s+['"]\.\/types(\.js)?['"];?\s*$/gm;
const types = readFileSync(join(typesOut, 'src', 'types.d.ts'), 'utf8');
const index = readFileSync(join(typesOut, 'src', 'index.d.ts'), 'utf8').replace(fromTypes, '');
const declarations = `${banner}\n\n${types.trim()}\n\n${index.trim()}\n`;
if (/\bfrom\s+['"]|\bimport\s*\(|\brequire\s*\(/.test(declarations))
  throw new Error('hub-client.d.ts would refer to another file: keep public types in src/types.ts.');
writeFileSync(join(dist, 'hub-client.d.ts'), declarations);
writeFileSync(join(dist, 'hub-client.d.mts'), declarations);

console.log(`hub-client ${version}: dist/hub-client.mjs, dist/hub-client.js, dist/hub-client.d.mts, dist/hub-client.d.ts`);
