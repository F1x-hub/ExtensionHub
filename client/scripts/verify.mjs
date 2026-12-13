// Builds dist/ and checks what a product will actually receive:
//   - the ES module and the script export the same names and carry the hub's version;
//   - both load where there is no extension API (a page that only imports them must not break);
//   - the declarations stand alone and the example product compiles against them.

import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import vm from 'node:vm';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const dist = join(root, 'dist');
const { hubVersion } = await import('./build.mjs');
const version = hubVersion();

const EXPORTS = [
  'HUB_CLIENT_VERSION', 'HUB_STATE_KEY', 'compareVersions', 'createHubClient', 'pageBusyReasons',
  'readHubState', 'reportBusyReasons', 'sendHubCommand', 'watchHubState',
];

function checkSurface(surface, what) {
  assert.deepEqual(Object.keys(surface).sort(), EXPORTS, `${what}: exported names`);
  assert.equal(surface.HUB_CLIENT_VERSION, version, `${what}: version`);
  assert.equal(surface.HUB_STATE_KEY, 'extensionHub.state', `${what}: state key`);
  assert.ok(surface.compareVersions('0.10.0', '0.9.9') > 0, `${what}: compareVersions`);
  // Outside an extension the client says so instead of failing somewhere inside.
  assert.throws(() => surface.createHubClient({ productId: 'binder', hostName: 'com.binder.updater', enabled: true }),
    /extension API is not available/, `${what}: createHubClient without the extension API`);
}

const moduleSurface = await import(pathToFileURL(join(dist, 'hub-client.mjs')).href);
checkSurface(moduleSurface, 'hub-client.mjs');

const script = readFileSync(join(dist, 'hub-client.js'), 'utf8');
const sandbox = vm.createContext({});
vm.runInContext(script, sandbox, { filename: 'hub-client.js' });
assert.deepEqual(Object.keys(sandbox), ['ExtensionHubClient'], 'hub-client.js: one global');
// Values made in another context have other prototypes: compare by content.
checkSurface(vm.runInContext(`(() => { const api = ExtensionHubClient; return {
  ...api, createHubClient: (options) => { try { return api.createHubClient(options); } catch (error) { throw new Error(error.message); } } }; })()`,
  sandbox), 'hub-client.js');

for (const name of ['hub-client.mjs', 'hub-client.js', 'hub-client.d.ts', 'hub-client.d.mts']) {
  const text = readFileSync(join(dist, name), 'utf8');
  assert.ok(text.startsWith(`/* Extension Hub client ${version}.`), `${name}: banner`);
  assert.ok(!/\bfrom\s+['"]\.|\brequire\s*\(/.test(text), `${name}: refers to another file`);
}
assert.equal(readFileSync(join(dist, 'hub-client.d.mts'), 'utf8'), readFileSync(join(dist, 'hub-client.d.ts'), 'utf8'), 'the two declaration files differ');

execFileSync(process.execPath, [join(root, 'node_modules', 'typescript', 'bin', 'tsc'), '-p', join(root, 'example', 'tsconfig.json')], { stdio: 'inherit' });

console.log(`hub-client ${version}: the module, the script and the declarations are consistent; the example compiles.`);
