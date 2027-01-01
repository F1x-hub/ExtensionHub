// Builds the test app for macOS and the kit one friend can try it with.
//
//   node tools/mac-test/kit.mjs --out <new folder>
//
// Runs on a Mac with the .NET 10 SDK, after `npm ci` and `npm run build` in
// client/. Everything is of the test channel: its own name, folders, hosts and
// keys. The app carries two signed test releases (Contents/Resources/kit, see
// src/Hub/Platform/Mac/TestKit.cs), so updates can be tried on a Mac that
// reaches nothing of ours:
//   release 1   this hub itself and test extension 0.1.0
//   release 2   the hub of the next number and test extension 0.1.1
// The next hub is the same code with another number. --out gets the zip for the
// friend, the steps in Russian beside it and, in parts/, what run.mjs needs.

import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { MAC_FEED, documentText, fileEntry, need, readArguments, signText } from '../release/lib.mjs';
import { MAC_TEST_APP, makeApp, pack, repo, seal } from '../release/mac-app.mjs';
import { macFeedOf } from '../release/make-feed.mjs';
import { HUB_ID, HUB_REPOSITORY, putFeedFile, readPrivateKey } from '../test-channel/lib.mjs';
import { makeExtension } from '../test-channel/make-extension.mjs';
import { publishProduct } from '../test-channel/publish.mjs';
import { setupKeys } from '../test-channel/setup.mjs';

if (process.platform !== 'darwin') throw new Error('The kit is built on macOS: codesign and ditto are there only.');
const out = resolve(need(readArguments(process.argv.slice(2), ['out']), 'out'));
if (existsSync(out)) throw new Error(`${out} exists: name a new folder.`);

const APP = `${MAC_TEST_APP.name}.app`;
const arch = process.arch === 'arm64' ? 'arm64' : 'x64';
const asset = `ExtensionHub-mac-${arch}.zip`;
const parts = join(out, 'parts');
const version = /<Version>(\d+\.\d+\.\d+)<\/Version>/.exec(readFileSync(join(repo, 'src', 'Hub', 'ExtensionHub.csproj'), 'utf8'))[1];
const next = version.replace(/\d+$/, (patch) => Number(patch) + 1);

/** Publishes the feed of a test hub, signed with the test key. */
function publishHub(version, app, feeds, { withFile }) {
  const zip = `${dirname(app)}.zip`;
  pack(app, zip);
  const feed = macFeedOf({ zip: fileEntry(zip), version, keyId: 'hub-1', hubId: HUB_ID, repository: HUB_REPOSITORY, arch, asset });
  const text = documentText(feed);
  const latest = `https://github.com/${HUB_REPOSITORY}/releases/latest/download/`;
  putFeedFile(feeds, `${latest}${MAC_FEED}`, text);
  putFeedFile(feeds, `${latest}${MAC_FEED}.sig`, `${signText(readPrivateKey('hub-1'), text)}\n`);
  if (withFile) putFeedFile(feeds, feed.assets[0].assetUrl, readFileSync(zip));
}

// The private halves stay on this machine and go nowhere: whoever has the kit
// can check its two releases, and nobody can add a third.
setupKeys();
mkdirSync(parts, { recursive: true });
writeFileSync(join(parts, 'versions.json'), JSON.stringify({ version, next }));
const [first, second] = [[version, 'first'], [next, 'second']].map(([number, name]) => {
  const app = makeApp(MAC_TEST_APP, number, join(parts, name), join(parts, `publish-${number}`), '-p:HubChannel=test', `-p:Version=${number}`);
  seal(app);
  return app;
});

const kit = join(parts, 'kit');
// An installed hub never downloads its own version, so the kit has only the feed of it.
publishHub(version, first, join(kit, '1'), { withFile: false });
publishHub(next, second, join(kit, '2'), { withFile: true });
for (const [release, number] of [['1', '0.1.0'], ['2', '0.1.1']])
  publishProduct({ productId: 'binder', from: makeExtension({ version: number, out: join(parts, `extension-${number}`) }), feeds: join(kit, release) });

const folder = join(out, 'Extension Hub Test');
mkdirSync(folder);
cpSync(first, join(folder, APP), { recursive: true });
cpSync(kit, join(folder, APP, 'Contents', 'Resources', 'kit'), { recursive: true });
seal(join(folder, APP));
const steps = join(dirname(fileURLToPath(import.meta.url)), 'steps.ru.txt');
const text = readFileSync(steps, 'utf8').replaceAll('{version}', version).replaceAll('{next}', next);
for (const file of [join(folder, 'Как проверить.txt'), join(out, 'steps.ru.txt')]) writeFileSync(file, text);
const zip = join(out, `ExtensionHub-Test-mac-${arch}.zip`);
pack(folder, zip);
const { sha256, size } = fileEntry(zip);
console.log(`${zip}: ${size} bytes, sha256 ${sha256}`);
