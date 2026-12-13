// Publishes a test release where a test hub will find it: the files the
// product's (or the hub's) release workflow would attach to a GitHub release,
// signed with the test keys and laid out for feed-server.mjs.
//
//   node tools/test-channel/publish.mjs product --product binder --from <extension folder>
//        [--notes <text>] [--min-hub 2.0.0] [--feeds <folder>]
//   node tools/test-channel/publish.mjs hub --exe <ExtensionHub.exe of the test channel> [--feeds <folder>]
//
// "product" takes the version from the folder's manifest.json; the manifest
// must carry the product's test key. "hub" takes the version from the file's
// own answer and refuses a hub that was not built for the test channel.

import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { HUB_ASSET, documentText, feedProblems, isStableVersion, need, readArguments, signText } from '../release/lib.mjs';
import { feedOf } from '../release/make-feed.mjs';
import { HUB_ID, HUB_REPOSITORY, defaultFeeds, feedFile, productOf, putFeedFile, readPrivateKey, sha256, zip } from './lib.mjs';

const RELEASE_MARK = 'hub-product.json';

function filesOf(folder, prefix = '') {
  const result = [];
  for (const entry of readdirSync(join(folder, prefix), { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1))) {
    const name = prefix === '' ? entry.name : `${prefix}/${entry.name}`;
    if (entry.isDirectory()) result.push(...filesOf(folder, name));
    // The hub's own files in a connected folder are not part of a release.
    else if (entry.isFile() && name !== RELEASE_MARK && !/^hub-proof-[0-9a-f]{16}\.json$/.test(name)) result.push(name);
  }
  return result;
}

/** update.json of a product release, the way the hub's ParseAndValidateMetadata wants it. */
export function productMetadata(product, { version, archive, notes, minHubVersion = '2.0.0', publishedAt = new Date().toISOString() }) {
  const assetName = `${product.archivePrefix}${version}.zip`;
  const common = {
    schemaVersion: product.legacy ? 1 : 2,
    extensionId: product.extensionId,
    version,
    assetName,
    assetUrl: `https://github.com/${product.repository}/releases/download/v${version}/${assetName}`,
    sha256: sha256(archive),
    size: archive.length,
    publishedAt,
  };
  return product.legacy
    ? { ...common, minUpdaterVersion: '1.0.0' }
    : { ...common, productId: product.id, keyId: product.keyId, minHubVersion, notes: notes ?? `Test release ${version}` };
}

export function publishProduct({ productId, from, feeds = defaultFeeds, notes, minHubVersion, privateKeyPem, change }) {
  const product = productOf(productId);
  const manifest = JSON.parse(readFileSync(join(from, 'manifest.json'), 'utf8'));
  if (!isStableVersion(manifest.version)) throw new Error(`manifest.json has version ${manifest.version}; a release needs X.Y.Z.`);
  if (manifest.key !== product.manifestKey)
    throw new Error(`manifest.json does not carry the test key of ${product.name} (tools/test-channel/extension-keys.json): a test hub would refuse the archive.`);
  const entries = filesOf(from).map((name) => [name, readFileSync(join(from, ...name.split('/')))]);
  // Written by the release workflow, never kept in the sources: the hub takes
  // an archive without it for a hand-made one.
  if (!product.legacy) entries.push([RELEASE_MARK, JSON.stringify({ productId: product.id, version: manifest.version })]);
  const archive = zip(entries);
  const metadata = productMetadata(product, { version: manifest.version, archive, notes, minHubVersion });
  change?.(metadata);
  const text = documentText(metadata);
  const latest = `https://github.com/${product.repository}/releases/latest/download/`;
  putFeedFile(feeds, metadata.assetUrl, archive);
  putFeedFile(feeds, `${latest}update.json`, text);
  putFeedFile(feeds, `${latest}update.json.sig`, `${signText(privateKeyPem ?? readPrivateKey(product.keyId), text)}\n`);
  return metadata;
}

export function publishHub({ exe, version, feeds = defaultFeeds, hubId = HUB_ID, privateKeyPem }) {
  const latest = `https://github.com/${HUB_REPOSITORY}/releases/latest/download/`;
  const known = feedFile(feeds, `${latest}hub.json`);
  // The list of published files is carried on, as the release workflow does.
  const previous = existsSync(known) ? JSON.parse(readFileSync(known, 'utf8')).releases : [];
  const feed = feedOf({ exe: { sha256: sha256(exe), size: exe.length }, version, keyId: 'hub-1', previous, hubId, repository: HUB_REPOSITORY });
  const problems = feedProblems(feed, { hubId, repository: HUB_REPOSITORY });
  if (problems.length > 0) throw new Error(problems.join('\n'));
  const text = documentText(feed);
  putFeedFile(feeds, feed.assetUrl, exe);
  putFeedFile(feeds, `${latest}hub.json`, text);
  putFeedFile(feeds, `${latest}hub.json.sig`, `${signText(privateKeyPem ?? readPrivateKey('hub-1'), text)}\n`);
  return feed;
}

/** Who the executable says it is; --component-probe touches nothing. */
export function probe(exePath) {
  return JSON.parse(execFileSync(exePath, ['--component-probe'], { encoding: 'utf8', timeout: 30000, windowsHide: true }));
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [kind, ...rest] = process.argv.slice(2);
  if (kind === 'product') {
    const options = readArguments(rest, ['product', 'from', 'notes', 'min-hub', 'feeds']);
    const metadata = publishProduct({
      productId: need(options, 'product'), from: need(options, 'from'),
      feeds: typeof options.feeds === 'string' ? options.feeds : undefined,
      notes: typeof options.notes === 'string' ? options.notes : undefined,
      minHubVersion: typeof options['min-hub'] === 'string' ? options['min-hub'] : undefined,
    });
    console.log(`Test release ${metadata.version} of ${options.product}: ${metadata.assetName}, ${metadata.size} bytes.`);
  } else if (kind === 'hub') {
    const options = readArguments(rest, ['exe', 'feeds']);
    const exePath = need(options, 'exe');
    const answer = probe(exePath);
    if (answer.hubId !== HUB_ID) throw new Error(`This hub answers hubId ${answer.hubId}: only a hub built with -p:HubChannel=test goes to the test feeds.`);
    const feed = publishHub({ exe: readFileSync(exePath), version: answer.version, feeds: typeof options.feeds === 'string' ? options.feeds : undefined });
    console.log(`Test hub ${feed.version} published as ${HUB_ASSET}; ${feed.releases.length} file(s) listed.`);
  } else {
    throw new Error('Usage: node tools/test-channel/publish.mjs product|hub ... (see the head of the file).');
  }
}
