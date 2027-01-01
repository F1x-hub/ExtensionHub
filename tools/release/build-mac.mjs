// Builds the Mac file of a hub release and proves it: the hub's tests, publish,
// the app with its seal, the zip, and then the check of what comes out of the
// zip. Runs on a Mac with Apple silicon; build.mjs makes the rest of a release.
//
//   node tools/release/build-mac.mjs --out <new folder> [--expect-version 2.2.0]
//
// Nothing is signed with a key or published here. What makes an app installed
// on a Mac update itself is checked by tools/mac-test/run.mjs.

import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { MAC_ASSET, fileEntry, isStableVersion, need, readArguments } from './lib.mjs';
import { MAC_APP, macBuildProblems, makeApp, pack, repo, seal } from './mac-app.mjs';

if (process.platform !== 'darwin' || process.arch !== 'arm64') throw new Error(`${MAC_ASSET} is built on a Mac with Apple silicon.`);
const options = readArguments(process.argv.slice(2), ['out', 'expect-version']);
const out = resolve(need(options, 'out'));
if (existsSync(out) && readdirSync(out).length > 0) throw new Error(`${out} is not empty: name a new folder.`);
const version = /<Version>([^<]+)<\/Version>/.exec(readFileSync(join(repo, 'src', 'Hub', 'ExtensionHub.csproj'), 'utf8'))?.[1];
if (!isStableVersion(version)) throw new Error('src/Hub/ExtensionHub.csproj has no <Version>X.Y.Z</Version>.');
if (typeof options['expect-version'] === 'string' && options['expect-version'] !== version)
  throw new Error(`The tag says ${options['expect-version']}, src/Hub/ExtensionHub.csproj says ${version}.`);

execFileSync('dotnet', ['run', '--project', 'tests/Hub.Tests/Hub.Tests.csproj', '--configuration', 'Release'], { cwd: repo, stdio: 'inherit' });

const work = join(repo, 'artifacts', 'mac-release', 'release', String(Date.now()));
const app = makeApp(MAC_APP, version, work, join(work, 'publish'));
seal(app);
mkdirSync(out, { recursive: true });
const zip = join(out, MAC_ASSET);
pack(app, zip);

const problems = macBuildProblems({ zip, version, keysFolder: join(repo, 'src', 'Hub', 'Keys'), arch: 'arm64' });
if (problems.length > 0) {
  console.error(`This file must not be released:\n${problems.join('\n')}`);
  process.exit(1);
}
const { sha256, size } = fileEntry(zip);
console.log(`Hub ${version} for macOS: seal, names, probe answer and built-in keys are those of a release; nothing of the test channel is inside.\n  ${sha256}  ${size}  ${MAC_ASSET}`);
