// Builds the test app for macOS and the kit one friend can try it with.
//
//   node tools/mac-test/kit.mjs --out <new folder>
//
// Runs on a Mac with the .NET 10 SDK, after `npm ci` and `npm run build` in
// client/. Everything is of the test channel: its own name, folders, hosts and
// keys. The app carries two signed test releases (Contents/Resources/kit, see
// src/Hub/Platform/Mac/TestKit.cs), so updates can be tried on a Mac that
// reaches nothing of ours:
//   release 1   the hub 2.1.1 itself and test extension 0.1.0
//   release 2   hub 2.1.2 and test extension 0.1.1
// Hub 2.1.2 is the same code with another number. --out gets the zip for the
// friend, the steps in Russian beside it and, in parts/, what run.mjs needs.

import { execFileSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { documentText, need, readArguments, signText } from '../release/lib.mjs';
import { HUB_ID, HUB_REPOSITORY, putFeedFile, readPrivateKey, repo, sha256 } from '../test-channel/lib.mjs';
import { makeExtension } from '../test-channel/make-extension.mjs';
import { publishProduct } from '../test-channel/publish.mjs';
import { setupKeys } from '../test-channel/setup.mjs';

if (process.platform !== 'darwin') throw new Error('The kit is built on macOS: codesign and ditto are there only.');
const out = resolve(need(readArguments(process.argv.slice(2), ['out']), 'out'));
if (existsSync(out)) throw new Error(`${out} exists: name a new folder.`);

const APP = 'Extension Hub (Test).app';
const arch = process.arch === 'arm64' ? 'arm64' : 'x64';
const asset = `ExtensionHub-mac-${arch}.zip`;
const parts = join(out, 'parts');
const run = (file, ...args) => execFileSync(file, args, { cwd: repo, stdio: 'inherit' });

function plist(version) {
  const text = (key, value) => `  <key>${key}</key><string>${value}</string>\n`;
  return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
${text('CFBundleIdentifier', 'io.github.f1x-hub.extension-hub.test')}${text('CFBundleName', 'Extension Hub (Test)')}${text('CFBundleExecutable', 'ExtensionHub')}${text('CFBundlePackageType', 'APPL')}${text('CFBundleShortVersionString', version)}${text('CFBundleVersion', version)}${text('CFBundleDevelopmentRegion', 'ru')}${text('LSMinimumSystemVersion', '15.0')}  <key>CFBundleLocalizations</key><array><string>ru</string><string>en</string></array>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
`;
}

function makeApp(version, folder) {
  const published = join(parts, `publish-${version}`);
  run('dotnet', 'publish', 'src/Hub/ExtensionHub.csproj', '-c', 'Release', '-p:HubChannel=test', `-p:Version=${version}`, '-o', published, '--nologo', '-v', 'q');
  const app = join(folder, APP);
  mkdirSync(join(app, 'Contents', 'MacOS'), { recursive: true });
  cpSync(join(published, 'ExtensionHub'), join(app, 'Contents', 'MacOS', 'ExtensionHub'));
  writeFileSync(join(app, 'Contents', 'Info.plist'), plist(version));
  return app;
}

/** The seal comes last: nothing may be written into the app after it. */
const seal = (app) => run('/usr/bin/codesign', '--force', '--sign', '-', app);

function pack(app, zip) {
  run('/usr/bin/ditto', '-c', '-k', '--norsrc', '--keepParent', app, zip);
  return readFileSync(zip);
}

/** hub-mac.json: the fields of hub.json, the platform and one file per processor. */
function publishHub(version, zip, feeds, { withFile }) {
  const assetUrl = `https://github.com/${HUB_REPOSITORY}/releases/download/v${version}/${asset}`;
  const text = documentText({
    schemaVersion: 1, hubId: HUB_ID, keyId: 'hub-1', platform: 'macos', version,
    assets: [{ arch, assetName: asset, assetUrl, sha256: sha256(zip), size: zip.length }],
    publishedAt: new Date().toISOString(),
    releases: [{ version, sha256: sha256(zip), size: zip.length }],
  });
  const latest = `https://github.com/${HUB_REPOSITORY}/releases/latest/download/`;
  putFeedFile(feeds, `${latest}hub-mac.json`, text);
  putFeedFile(feeds, `${latest}hub-mac.json.sig`, `${signText(readPrivateKey('hub-1'), text)}\n`);
  if (withFile) putFeedFile(feeds, assetUrl, zip);
}

// The private halves stay on this machine and go nowhere: whoever has the kit
// can check its two releases, and nobody can add a third.
setupKeys();
mkdirSync(parts, { recursive: true });
const first = makeApp('2.1.1', join(parts, 'first'));
const second = makeApp('2.1.2', join(parts, 'second'));
seal(first);
seal(second);

const kit = join(parts, 'kit');
// An installed 2.1.1 never downloads 2.1.1, so the kit has only its feed.
publishHub('2.1.1', pack(first, join(parts, 'first.zip')), join(kit, '1'), { withFile: false });
publishHub('2.1.2', pack(second, join(parts, 'second.zip')), join(kit, '2'), { withFile: true });
for (const [release, version] of [['1', '0.1.0'], ['2', '0.1.1']])
  publishProduct({ productId: 'binder', from: makeExtension({ version, out: join(parts, `extension-${version}`) }), feeds: join(kit, release) });

const folder = join(out, 'Extension Hub Test');
mkdirSync(folder);
cpSync(first, join(folder, APP), { recursive: true });
cpSync(kit, join(folder, APP, 'Contents', 'Resources', 'kit'), { recursive: true });
seal(join(folder, APP));
const steps = join(dirname(fileURLToPath(import.meta.url)), 'steps.ru.txt');
cpSync(steps, join(folder, 'Как проверить.txt'));
cpSync(steps, join(out, 'steps.ru.txt'));
const zip = join(out, `ExtensionHub-Test-mac-${arch}.zip`);
pack(folder, zip);
console.log(`${zip}: ${readFileSync(zip).length} bytes, sha256 ${sha256(readFileSync(zip))}`);
