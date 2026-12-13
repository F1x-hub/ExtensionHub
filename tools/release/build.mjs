// Builds what a hub release is made of and proves it first. CI and the release
// workflow run exactly this, and so can anyone on their machine:
//
//   node tools/release/build.mjs --out <new folder> [--expect-version 2.0.0] [--install]
//
//   1. the hub's tests, the client's checks and tests, the tests of these scripts;
//   2. dotnet publish of the release channel;
//   3. the published file is checked (check-build.mjs) and answers the MovieList
//      v1 contract like hub 1.2.2 (record-v1.mjs --check);
//   4. the client is built and checked against its example (npm run verify);
//   5. --out gets ExtensionHubSetup.exe and the four client files.
//
// Nothing is signed or published here. --expect-version is the version of the
// tag being released: it must be the one in src/Hub/ExtensionHub.csproj.
// --install runs `npm ci --ignore-scripts` in client/ first (a fresh checkout).

import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildProblems } from './check-build.mjs';
import { CLIENT_FILES, HUB_ASSET, fileEntry, isStableVersion, need, readArguments } from './lib.mjs';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const options = readArguments(process.argv.slice(2), ['out', 'expect-version', 'install']);
const out = resolve(need(options, 'out'));
if (existsSync(out) && readdirSync(out).length > 0) throw new Error(`${out} is not empty: a release is assembled in a new folder.`);

const project = readFileSync(join(repo, 'src', 'Hub', 'ExtensionHub.csproj'), 'utf8');
const version = /<Version>([^<]+)<\/Version>/.exec(project)?.[1];
if (!isStableVersion(version)) throw new Error('src/Hub/ExtensionHub.csproj has no <Version>X.Y.Z</Version>.');
if (typeof options['expect-version'] === 'string' && options['expect-version'] !== version)
  throw new Error(`The tag says ${options['expect-version']}, src/Hub/ExtensionHub.csproj says ${version}.`);

function run(title, command, args, cwd = repo) {
  console.log(`\n== ${title}`);
  // npm is a .cmd file on Windows and needs the shell; the arguments are fixed.
  const result = spawnSync(command, args, { cwd, stdio: 'inherit', shell: command === 'npm', windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) {
    console.error(`\n${title}: failed (exit ${result.status}).`);
    process.exit(1);
  }
}

const tests = join('tests', 'Hub.Tests', 'Hub.Tests.csproj');
const client = join(repo, 'client');
run('Hub tests', 'dotnet', ['run', '--project', tests, '--configuration', 'Release']);
if (options.install === true) run('Client packages', 'npm', ['ci', '--ignore-scripts'], client);
run('Client types', 'npm', ['run', 'check'], client);
run('Client tests', 'npm', ['test'], client);
run('Client build and example', 'npm', ['run', 'verify'], client);
run('Release script tests', process.execPath, ['--test', 'tools/release/test/release.test.mjs', 'tools/release/test/check-build.test.mjs']);

const published = join(repo, 'artifacts', 'release', 'publish');
run('Publish', 'dotnet', ['publish', join('src', 'Hub', 'ExtensionHub.csproj'), '-c', 'Release', '-o', published, '--nologo']);
const exe = join(published, 'ExtensionHub.exe');

console.log('\n== The published file');
const problems = buildProblems({ exePath: exe, version, keysFolder: join(repo, 'src', 'Hub', 'Keys') });
if (problems.length > 0) {
  console.error(`This file must not be released:\n${problems.join('\n')}`);
  process.exit(1);
}
console.log(`Hub ${version}: file properties, probe answer and built-in keys are those of a release; nothing of the test channel is inside.`);

const contractWork = mkdtempSync(join(tmpdir(), 'hub-v1-contract-'));
try {
  run('MovieList v1 contract', process.execPath, [join('tools', 'record-v1.mjs'), '--exe', exe, '--work', contractWork, '--check']);
} finally {
  rmSync(contractWork, { recursive: true, force: true });
}

mkdirSync(out, { recursive: true });
copyFileSync(exe, join(out, HUB_ASSET));
for (const name of CLIENT_FILES) copyFileSync(join(client, 'dist', name), join(out, name));

console.log(`\nHub ${version} in ${out}:`);
for (const name of [HUB_ASSET, ...CLIENT_FILES]) {
  const entry = fileEntry(join(out, name));
  console.log(`  ${entry.sha256}  ${String(entry.size).padStart(9)}  ${name}`);
}
