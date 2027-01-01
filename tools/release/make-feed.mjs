// Writes hub.json and hub-mac.json (the hub's own update feeds, one for each
// system) and hub.lock.json (what the extensions pin) into a release folder that
// already holds ExtensionHubSetup.exe, ExtensionHub-mac-arm64.zip and the client
// files. Signs nothing: see sign.mjs.
//
//   node tools/release/make-feed.mjs --dir <release folder> --version 2.0.0 --key-id hub-1
//     --keys src/Hub/Keys [--previous <hub.json of the last release>]
//     [--previous-mac <hub-mac.json of the last release that has one>]
//     [--published-at <ISO time>] [--hub-id ...] [--repository owner/name]
//
// A feed lists every hub file ever published for its system, so the list of the
// previous release is carried over. It is taken only from a feed whose signature
// verifies (<previous>.sig next to it), never from an unsigned file.

import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import {
  CLIENT_FILES, DEFAULTS, FEED, HUB_ASSET, LOCK, MAC_ASSET, MAC_FEED, assetUrl, compareVersions, documentText, feedProblems, fileEntry,
  isStableVersion, macFeedProblems, need, readArguments, readKeys, verifyText,
} from './lib.mjs';

export function previousReleases(previousPath, keysFolder, { hubId, repository }, check = feedProblems) {
  const text = readFileSync(previousPath, 'utf8');
  const signaturePath = `${previousPath}.sig`;
  if (!existsSync(signaturePath)) throw new Error(`${signaturePath} is missing: the previous feed cannot be trusted.`);
  const feed = JSON.parse(text);
  const key = readKeys(keysFolder, 'hub').find((item) => item.keyId === feed.keyId);
  if (!key || !verifyText(key.pem, text, readFileSync(signaturePath, 'utf8')))
    throw new Error(`The signature of ${previousPath} does not verify.`);
  const problems = check(feed, { hubId, repository });
  if (problems.length > 0) throw new Error(`The previous feed is invalid:\n${problems.join('\n')}`);
  return feed.releases;
}

/** The published files of one system, the one of this version included. */
function releasesWith(file, version, previous) {
  if (!isStableVersion(version)) throw new Error(`The version must be X.Y.Z, not ${version}.`);
  const releases = [];
  for (const release of previous) {
    if (release.version === version) {
      // A published file never changes: the same version again must be the same file.
      if (release.sha256 !== file.sha256 || release.size !== file.size)
        throw new Error(`Hub ${version} was already published with another file. Publish a new version instead.`);
      continue;
    }
    if (compareVersions(release.version, version) > 0)
      throw new Error(`Hub ${release.version} is already published: ${version} would be a step back.`);
    releases.push({ version: release.version, sha256: release.sha256, size: release.size });
  }
  releases.push({ version, sha256: file.sha256, size: file.size });
  return releases.sort((first, second) => compareVersions(first.version, second.version));
}

/** hub.json of a version whose file has this hash and size, after the releases published before it. */
export function feedOf({ exe, version, keyId, previous = [], publishedAt = new Date().toISOString(), hubId = DEFAULTS.hubId, repository = DEFAULTS.repository }) {
  const releases = releasesWith(exe, version, previous);
  return {
    schemaVersion: 1,
    hubId,
    keyId,
    version,
    assetName: HUB_ASSET,
    assetUrl: assetUrl(repository, version),
    sha256: exe.sha256,
    size: exe.size,
    publishedAt,
    releases,
  };
}

/** hub-mac.json: the fields of hub.json, the platform and one entry per processor. */
export function macFeedOf({
  zip, version, keyId, previous = [], publishedAt = new Date().toISOString(), hubId = DEFAULTS.hubId, repository = DEFAULTS.repository, arch = 'arm64', asset = MAC_ASSET,
}) {
  const releases = releasesWith(zip, version, previous);
  return {
    schemaVersion: 1,
    hubId,
    keyId,
    platform: 'macos',
    version,
    assets: [{ arch, assetName: asset, assetUrl: assetUrl(repository, version, asset), sha256: zip.sha256, size: zip.size }],
    publishedAt,
    releases,
  };
}

export function makeFeed({
  folder, version, keyId, previous = [], previousMac = [], publishedAt = new Date().toISOString(), hubId = DEFAULTS.hubId, repository = DEFAULTS.repository,
}) {
  const feed = feedOf({ exe: fileEntry(join(folder, HUB_ASSET)), version, keyId, previous, publishedAt, hubId, repository });
  const macFeed = macFeedOf({ zip: fileEntry(join(folder, MAC_ASSET)), version, keyId, previous: previousMac, publishedAt, hubId, repository });
  const lock = {
    schemaVersion: 1,
    hubId,
    keyId,
    version,
    protocolVersion: DEFAULTS.protocolVersion,
    publishedAt,
    files: Object.fromEntries([HUB_ASSET, ...CLIENT_FILES].map((name) => [name, fileEntry(join(folder, name))])),
  };
  writeFileSync(join(folder, FEED), documentText(feed));
  writeFileSync(join(folder, MAC_FEED), documentText(macFeed));
  writeFileSync(join(folder, LOCK), documentText(lock));
  return { feed, macFeed, lock };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const options = readArguments(process.argv.slice(2), ['dir', 'version', 'key-id', 'previous', 'previous-mac', 'keys', 'published-at', 'hub-id', 'repository']);
  const hubId = typeof options['hub-id'] === 'string' ? options['hub-id'] : DEFAULTS.hubId;
  const repository = typeof options.repository === 'string' ? options.repository : DEFAULTS.repository;
  // A release signed with a key the hub was not built with would be refused
  // by every hub, this one included: stop before anything is built on it.
  const keysFolder = need(options, 'keys');
  if (!readKeys(keysFolder, 'hub').some((key) => key.keyId === need(options, 'key-id')))
    throw new Error(`No public key ${options['key-id']} in ${keysFolder}: hubs could not verify this release.`);
  const previous = typeof options.previous === 'string'
    ? previousReleases(options.previous, keysFolder, { hubId, repository })
    : [];
  const previousMac = typeof options['previous-mac'] === 'string'
    ? previousReleases(options['previous-mac'], keysFolder, { hubId, repository }, macFeedProblems)
    : [];
  const { feed, macFeed } = makeFeed({
    folder: need(options, 'dir'), version: need(options, 'version'), keyId: need(options, 'key-id'), previous, previousMac, hubId, repository,
    publishedAt: typeof options['published-at'] === 'string' ? new Date(options['published-at']).toISOString() : undefined,
  });
  console.log(`hub.json, hub-mac.json and hub.lock.json for ${feed.version}: ${feed.releases.length} published file(s) listed for Windows, ${macFeed.releases.length} for macOS.`);
}
