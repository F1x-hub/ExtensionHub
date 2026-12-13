// What a hub release consists of and how it is checked. Node built-ins only:
// the signing job of the release workflow runs these files and installs nothing.

import { constants, createHash, createPublicKey, sign, verify } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';

export const HUB_ASSET = 'ExtensionHubSetup.exe';
export const CLIENT_FILES = ['hub-client.mjs', 'hub-client.js', 'hub-client.d.mts', 'hub-client.d.ts'];
export const FEED = 'hub.json';
export const LOCK = 'hub.lock.json';
/** Every file of a release, in the order they are listed. */
export const RELEASE_FILES = [HUB_ASSET, ...CLIENT_FILES, FEED, `${FEED}.sig`, LOCK, `${LOCK}.sig`];
export const DEFAULTS = { hubId: 'extension-hub', repository: 'F1x-hub/ExtensionHub', protocolVersion: 2 };

const MAX_HUB_BYTES = 1024 * 1024 * 1024;
const MAX_FEED_BYTES = 128 * 1024;

export function isStableVersion(value) {
  return typeof value === 'string' && /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(value);
}

export function compareVersions(first, second) {
  const a = first.split('.').map(Number);
  const b = second.split('.').map(Number);
  for (let index = 0; index < 3; index += 1) if (a[index] !== b[index]) return a[index] - b[index];
  return 0;
}

export function isSha256(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
}

export function fileEntry(path) {
  const bytes = readFileSync(path);
  return { sha256: createHash('sha256').update(bytes).digest('hex'), size: bytes.length };
}

/** The text of a signed JSON document: what is written is what is signed. */
export function documentText(value) {
  return `${JSON.stringify(value, null, 2)}\n`;
}

// RSA-PSS with SHA-256 and a salt as long as the hash, base64: what the hub
// verifies in VerifyWithKeys (src/Hub/Core/Storage.cs).
const PSS = { padding: constants.RSA_PKCS1_PSS_PADDING, saltLength: constants.RSA_PSS_SALTLEN_DIGEST };

export function signText(privateKeyPem, text) {
  return sign('sha256', Buffer.from(text, 'utf8'), { key: privateKeyPem, ...PSS }).toString('base64');
}

export function verifyText(publicKeyPem, text, signature) {
  try {
    return verify('sha256', Buffer.from(text, 'utf8'), { key: createPublicKey(publicKeyPem), ...PSS }, Buffer.from(signature.trim(), 'base64'));
  } catch {
    return false;
  }
}

/** Public keys of one owner from a Keys folder: `<owner>-<n>.pem`, the file name is the key id. */
export function readKeys(folder, owner) {
  if (!existsSync(folder)) return [];
  return readdirSync(folder)
    .filter((name) => new RegExp(`^${owner}-\\d+\\.pem$`).test(name))
    .sort()
    .map((name) => ({ keyId: name.slice(0, -'.pem'.length), pem: readFileSync(join(folder, name), 'utf8') }));
}

export function assetUrl(repository, version) {
  return `https://github.com/${repository}/releases/download/v${version}/${HUB_ASSET}`;
}

/** The rules of ParseHubFeed (src/Hub/Core/Feeds.cs). Returns the problems found. */
export function feedProblems(feed, { hubId = DEFAULTS.hubId, repository = DEFAULTS.repository } = {}) {
  const problems = [];
  const expect = (condition, text) => { if (!condition) problems.push(`${FEED}: ${text}`); };
  if (typeof feed !== 'object' || feed === null) return [`${FEED}: not an object`];
  expect(feed.schemaVersion === 1, 'schemaVersion must be 1');
  expect(feed.hubId === hubId, `hubId must be ${hubId}`);
  expect(typeof feed.keyId === 'string' && feed.keyId !== '', 'keyId is missing');
  expect(isStableVersion(feed.version), 'version must be X.Y.Z');
  expect(feed.assetName === HUB_ASSET, `assetName must be ${HUB_ASSET}`);
  expect(feed.assetUrl === assetUrl(repository, feed.version), 'assetUrl must be the release address of this version');
  expect(isSha256(feed.sha256), 'sha256 must be 64 lowercase hex digits');
  expect(Number.isInteger(feed.size) && feed.size > 0 && feed.size <= MAX_HUB_BYTES, 'size is out of range');
  expect(typeof feed.publishedAt === 'string' && !Number.isNaN(Date.parse(feed.publishedAt)), 'publishedAt is not a date');
  if (!Array.isArray(feed.releases) || feed.releases.length > 500) {
    problems.push(`${FEED}: releases must be a list of at most 500 entries`);
    return problems;
  }
  const seen = new Set();
  for (const release of feed.releases) {
    const ok = release && isStableVersion(release.version) && isSha256(release.sha256)
      && Number.isInteger(release.size) && release.size > 0 && release.size <= MAX_HUB_BYTES;
    expect(ok, `a release entry is invalid: ${JSON.stringify(release)}`);
    if (ok) {
      expect(!seen.has(release.version), `version ${release.version} is listed twice`);
      seen.add(release.version);
    }
  }
  const current = feed.releases.find((release) => release?.version === feed.version);
  expect(current && current.sha256 === feed.sha256 && current.size === feed.size, 'releases must list the current file');
  expect(feed.releases.every((release) => !isStableVersion(release?.version) || !isStableVersion(feed.version)
    || compareVersions(release.version, feed.version) <= 0), 'releases lists a version newer than the current one');
  return problems;
}

export function lockProblems(lock, { hubId = DEFAULTS.hubId } = {}) {
  const problems = [];
  const expect = (condition, text) => { if (!condition) problems.push(`${LOCK}: ${text}`); };
  if (typeof lock !== 'object' || lock === null) return [`${LOCK}: not an object`];
  expect(lock.schemaVersion === 1, 'schemaVersion must be 1');
  expect(lock.hubId === hubId, `hubId must be ${hubId}`);
  expect(typeof lock.keyId === 'string' && lock.keyId !== '', 'keyId is missing');
  expect(isStableVersion(lock.version), 'version must be X.Y.Z');
  expect(lock.protocolVersion === DEFAULTS.protocolVersion, `protocolVersion must be ${DEFAULTS.protocolVersion}`);
  expect(typeof lock.publishedAt === 'string' && !Number.isNaN(Date.parse(lock.publishedAt)), 'publishedAt is not a date');
  const names = [HUB_ASSET, ...CLIENT_FILES];
  const files = typeof lock.files === 'object' && lock.files !== null ? lock.files : {};
  expect(JSON.stringify(Object.keys(files)) === JSON.stringify(names), `files must be exactly ${names.join(', ')}, in this order`);
  for (const name of names) {
    const entry = files[name];
    expect(entry && isSha256(entry.sha256) && Number.isInteger(entry.size) && entry.size > 0, `the entry of ${name} is invalid`);
  }
  return problems;
}

function readJson(path, problems, name) {
  try {
    const text = readFileSync(path, 'utf8');
    if (Buffer.byteLength(text) > MAX_FEED_BYTES) throw new Error('too large');
    if (text.includes('\r')) throw new Error('has CR line ends');
    return { text, value: JSON.parse(text) };
  } catch (error) {
    problems.push(`${name}: cannot be read (${error.message})`);
    return null;
  }
}

/**
 * Checks a release folder. With `signed: false` the signatures are not there
 * yet and are not looked at. Returns the problems found; none means the folder
 * is what the hub and the extensions will accept.
 */
export function releaseProblems(folder, { version, keysFolder, hubId = DEFAULTS.hubId, repository = DEFAULTS.repository, signed = true } = {}) {
  const problems = [];
  const expected = signed ? RELEASE_FILES : RELEASE_FILES.filter((name) => !name.endsWith('.sig'));
  const present = existsSync(folder) ? readdirSync(folder).sort() : [];
  for (const name of expected) if (!present.includes(name)) problems.push(`${name}: missing`);
  for (const name of present) if (!expected.includes(name)) problems.push(`${name}: not a file of a hub release`);
  if (problems.length > 0) return problems;
  for (const name of expected) if (!statSync(join(folder, name)).isFile() || statSync(join(folder, name)).size === 0) problems.push(`${name}: empty or not a file`);
  if (problems.length > 0) return problems;

  const feed = readJson(join(folder, FEED), problems, FEED);
  const lock = readJson(join(folder, LOCK), problems, LOCK);
  if (!feed || !lock) return problems;
  problems.push(...feedProblems(feed.value, { hubId, repository }), ...lockProblems(lock.value, { hubId }));
  if (problems.length > 0) return problems;

  if (version !== undefined && feed.value.version !== version) problems.push(`${FEED}: version ${feed.value.version}, expected ${version}`);
  if (lock.value.version !== feed.value.version) problems.push(`${LOCK}: version differs from ${FEED}`);
  if (lock.value.keyId !== feed.value.keyId) problems.push(`${LOCK}: keyId differs from ${FEED}`);
  if (lock.value.publishedAt !== feed.value.publishedAt) problems.push(`${LOCK}: publishedAt differs from ${FEED}`);

  for (const name of [HUB_ASSET, ...CLIENT_FILES]) {
    const actual = fileEntry(join(folder, name));
    const listed = lock.value.files[name];
    if (listed.sha256 !== actual.sha256 || listed.size !== actual.size) problems.push(`${LOCK}: the entry of ${name} does not match the file`);
  }
  const exe = fileEntry(join(folder, HUB_ASSET));
  if (feed.value.sha256 !== exe.sha256 || feed.value.size !== exe.size) problems.push(`${FEED}: sha256 or size does not match ${HUB_ASSET}`);

  // The client carries the hub's version in its first line.
  for (const name of CLIENT_FILES) {
    const head = readFileSync(join(folder, name), 'utf8').slice(0, 200);
    if (!head.startsWith(`/* Extension Hub client ${feed.value.version}.`)) problems.push(`${name}: is not the client of hub ${feed.value.version}`);
    if (readFileSync(join(folder, name), 'utf8').includes('\r')) problems.push(`${name}: has CR line ends`);
  }

  if (signed) {
    const keys = readKeys(keysFolder ?? '', 'hub');
    const key = keys.find((item) => item.keyId === feed.value.keyId);
    if (!key) problems.push(`${FEED}: no public key ${feed.value.keyId} in ${keysFolder}`);
    else {
      for (const [name, text] of [[FEED, feed.text], [LOCK, lock.text]]) {
        const signature = readFileSync(join(folder, `${name}.sig`), 'utf8');
        if (!verifyText(key.pem, text, signature)) problems.push(`${name}.sig: does not verify with ${key.keyId}`);
      }
    }
  }
  return problems;
}

/** Command line of the scripts here: --name value pairs; a name without a value is true. */
export function readArguments(argv, known) {
  const options = {};
  for (let index = 0; index < argv.length; index += 1) {
    const name = argv[index];
    if (!name.startsWith('--') || !known.includes(name.slice(2))) throw new Error(`Unknown argument ${name}. Known: ${known.map((item) => `--${item}`).join(', ')}.`);
    const next = argv[index + 1];
    if (next === undefined || next.startsWith('--')) options[name.slice(2)] = true;
    else {
      options[name.slice(2)] = next;
      index += 1;
    }
  }
  return options;
}

export function need(options, name) {
  if (typeof options[name] !== 'string' || options[name] === '') throw new Error(`--${name} is required.`);
  return options[name];
}
