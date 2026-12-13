// Bundles test/*.test.ts and runs them with node --test.
// Arguments are passed on: `npm test -- --test-name-pattern "reload"`.

import { build } from 'esbuild';
import { spawnSync } from 'node:child_process';
import { readdirSync, rmSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const out = join(root, '.test-build', 'tests');
const tests = readdirSync(join(root, 'test')).filter((name) => name.endsWith('.test.ts'));
if (tests.length === 0) throw new Error('No tests in client/test.');

rmSync(out, { recursive: true, force: true });
await build({
  entryPoints: tests.map((name) => join(root, 'test', name)),
  outdir: out,
  outExtension: { '.js': '.mjs' },
  bundle: true,
  format: 'esm',
  platform: 'node',
  target: 'node22',
  sourcemap: 'inline',
  define: { __HUB_CLIENT_VERSION__: JSON.stringify('0.0.0-test') },
  logLevel: 'warning',
});

const files = tests.map((name) => join(out, name.replace(/\.ts$/, '.mjs')));
const result = spawnSync(process.execPath, ['--test', '--enable-source-maps', ...process.argv.slice(2), ...files], { stdio: 'inherit' });
process.exit(result.status ?? 1);
