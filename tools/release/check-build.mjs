// Checks a published ExtensionHub.exe before it may become a release:
//   - its file properties name the release product and exactly the version;
//   - it answers --component-probe the way hubs 1.2.x expect of a new hub;
//   - the assembly inside it holds nothing of the test channel: no address of
//     the test feeds (127.0.0.1:47613), no test host names, ids or hub id, and
//     no private key;
//   - the public keys built into it are exactly the files of src/Hub/Keys.
//
//   node tools/release/check-build.mjs --exe <ExtensionHub.exe> --version 2.0.0 --keys src/Hub/Keys
//
// The strings are looked for in the hub's own assembly taken out of the
// single-file exe, so what is checked is what is shipped. Node built-ins only.

import { execFileSync } from 'node:child_process';
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { inflateRawSync } from 'node:zlib';
import { DEFAULTS, isStableVersion, need, readArguments } from './lib.mjs';

export const PRODUCT_NAME = 'Extension Hub';
export const HUB_ASSEMBLY = 'ExtensionHub.dll';
// Where a test hub reads its feeds. A release hub also names 127.0.0.1 (the
// media player suite answers on a local port), but never with this port.
export const TEST_FEED_ADDRESS = '127.0.0.1:47613';

// SHA-256 of ".net core bundle": the single-file host keeps the offset of the
// bundle header in the 8 bytes before this mark.
const BUNDLE_MARK = Buffer.from('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae', 'hex');

/** The files packed into a single-file .NET executable, by relative path. */
export function bundleFiles(exe) {
  const mark = exe.indexOf(BUNDLE_MARK);
  if (mark < 8 || exe.indexOf(BUNDLE_MARK, mark + 1) !== -1) throw new Error('Not a single-file .NET executable: the bundle mark is missing or repeated.');
  const header = Number(exe.readBigInt64LE(mark - 8));
  if (!(header > 0 && header < exe.length - 16)) throw new Error('Not a single-file .NET executable: there is no bundle in it.');

  let at = header;
  const u32 = () => { const value = exe.readUInt32LE(at); at += 4; return value; };
  const i64 = () => { const value = Number(exe.readBigInt64LE(at)); at += 8; return value; };
  const text = () => {
    let length = 0;
    for (let shift = 0; ; shift += 7) {
      const byte = exe[at]; at += 1;
      length |= (byte & 0x7f) << shift;
      if ((byte & 0x80) === 0) break;
      if (shift > 21) throw new Error('The bundle header is damaged.');
    }
    const value = exe.toString('utf8', at, at + length); at += length;
    return value;
  };

  const major = u32();
  u32();
  const count = u32();
  if (major < 6 || major > 20 || count < 1 || count > 5000) throw new Error(`An unknown bundle format (version ${major}, ${count} files).`);
  text();
  at += 8 * 4 + 8; // deps.json and runtimeconfig.json places, flags
  const files = new Map();
  for (let index = 0; index < count; index += 1) {
    const offset = i64();
    const size = i64();
    const compressed = i64();
    at += 1; // file type
    const name = text();
    const stored = compressed > 0 ? compressed : size;
    if (offset <= 0 || size < 0 || offset + stored > exe.length) throw new Error(`The bundle entry ${name} points outside the file.`);
    const bytes = exe.subarray(offset, offset + stored);
    const content = compressed > 0 ? inflateRawSync(bytes) : bytes;
    if (content.length !== size) throw new Error(`The bundle entry ${name} has the wrong size.`);
    files.set(name.replaceAll('\\', '/'), content);
  }
  return files;
}

// The version resource Windows shows for the file: the first RT_VERSION entry
// of the resource table. A single-file host carries other version blocks too
// (the runtime's own), so the file is not simply searched for the names.
function versionResource(exe) {
  const pe = exe.readUInt32LE(0x3c);
  if (exe.toString('latin1', pe, pe + 4) !== 'PE\0\0') throw new Error('Not a Windows executable.');
  const sections = exe.readUInt16LE(pe + 6);
  const optional = pe + 24;
  const magic = exe.readUInt16LE(optional);
  if (magic !== 0x20b) throw new Error('Not a 64-bit Windows executable.');
  const resourceRva = exe.readUInt32LE(optional + 112 + 2 * 8);
  const table = optional + exe.readUInt16LE(pe + 20);
  const offsetOf = (rva) => {
    for (let index = 0; index < sections; index += 1) {
      const section = table + index * 40;
      const virtual = exe.readUInt32LE(section + 12);
      const size = Math.max(exe.readUInt32LE(section + 8), exe.readUInt32LE(section + 16));
      if (rva >= virtual && rva < virtual + size) return rva - virtual + exe.readUInt32LE(section + 20);
    }
    throw new Error('The resource table points outside the sections.');
  };
  if (resourceRva === 0) throw new Error('The executable has no resources.');
  const root = offsetOf(resourceRva);
  // Three levels: type, name, language. Each entry is an id and a place.
  const entries = (directory) => {
    const count = exe.readUInt16LE(directory + 12) + exe.readUInt16LE(directory + 14);
    return Array.from({ length: count }, (_, index) => ({
      id: exe.readUInt32LE(directory + 16 + index * 8),
      place: exe.readUInt32LE(directory + 20 + index * 8),
    }));
  };
  const down = (entry) => {
    if (!entry || (entry.place & 0x80000000) === 0) throw new Error('The version resource is missing.');
    return root + (entry.place & 0x7fffffff);
  };
  const names = entries(down(entries(root).find((entry) => entry.id === 16)));
  const languages = entries(down(names[0]));
  if (languages.length === 0 || (languages[0].place & 0x80000000) !== 0) throw new Error('The version resource is missing.');
  const data = root + languages[0].place;
  const at = offsetOf(exe.readUInt32LE(data));
  return exe.subarray(at, at + exe.readUInt32LE(data + 4));
}

/** String values of the file's version resource (ProductName, ProductVersion, ...). */
export function versionStrings(exe, names = ['ProductName', 'ProductVersion', 'FileVersion', 'FileDescription']) {
  const resource = versionResource(exe);
  const result = {};
  for (const name of names) {
    const key = Buffer.from(`${name}\0`, 'utf16le');
    const found = resource.indexOf(key);
    // wLength, wValueLength (in characters, with the final zero) and wType
    // come before the key; the value starts on the next 4-byte boundary.
    if (found < 6 || resource.indexOf(key, found + 2) !== -1 || resource.readUInt16LE(found - 2) !== 1) continue;
    const words = resource.readUInt16LE(found - 4);
    const value = Math.ceil((found + key.length) / 4) * 4;
    if (words < 1 || value + words * 2 > resource.length) continue;
    result[name] = resource.toString('utf16le', value, value + (words - 1) * 2);
  }
  return result;
}

/** Which of the words occur in the bytes, as UTF-8 or UTF-16 text. */
export function wordsFound(bytes, words) {
  return words.filter((word) => bytes.includes(Buffer.from(word, 'utf8')) || bytes.includes(Buffer.from(word, 'utf16le')));
}

function keyBody(pem) {
  return pem.replace(/-----(BEGIN|END) PUBLIC KEY-----/g, '').replace(/\s+/g, '');
}

/** Public keys kept in the bytes as PEM text, without line breaks. */
export function embeddedKeys(bytes) {
  const text = bytes.toString('latin1');
  return [...text.matchAll(/-----BEGIN PUBLIC KEY-----[A-Za-z0-9+/=\s]+?-----END PUBLIC KEY-----/g)].map((match) => keyBody(match[0]));
}

/** What a test hub carries and a release must not. */
export function testChannelWords() {
  const file = join(dirname(fileURLToPath(import.meta.url)), '..', 'test-channel', 'extension-keys.json');
  const products = Object.values(JSON.parse(readFileSync(file, 'utf8')).products);
  return [
    TEST_FEED_ADDRESS, 'updater.test', 'extension-hub-test', `${PRODUCT_NAME} (Test)`,
    ...products.flatMap((product) => [product.extensionId, product.manifestKey]),
  ];
}

export function probeProblems(answer, version, hubId = DEFAULTS.hubId) {
  let json;
  try { json = JSON.parse(answer); } catch { return ['the probe answer is not JSON']; }
  const problems = [];
  // The first four are what ProbeUpdater of hubs 1.2.x requires of a new hub.
  if (json.productId !== 'movielist') problems.push('the probe must answer productId "movielist"');
  if (json.componentId !== 'updater') problems.push('the probe must answer componentId "updater"');
  if (json.version !== version) problems.push(`the probe answers version ${json.version}, expected ${version}`);
  if (json.componentProtocolVersion !== 1) problems.push('the probe must answer componentProtocolVersion 1');
  if (json.hubId !== hubId) problems.push(`the probe answers hubId ${json.hubId}, expected ${hubId}`);
  return problems;
}

/** What is built into the hub, whatever system it is for. */
export function insideProblems(exe, keysFolder) {
  const problems = [];
  let assembly = null;
  try {
    assembly = bundleFiles(exe).get(HUB_ASSEMBLY) ?? null;
    if (!assembly) problems.push(`${HUB_ASSEMBLY} is not in the executable`);
  } catch (error) {
    problems.push(error.message);
  }
  if (!assembly) return problems;
  for (const word of wordsFound(assembly, [...testChannelWords(), 'PRIVATE KEY'])) problems.push(`the hub holds "${word.length > 40 ? `${word.slice(0, 40)}...` : word}"`);
  const expected = readdirSync(keysFolder).filter((name) => name.endsWith('.pem')).sort()
    .map((name) => keyBody(readFileSync(join(keysFolder, name), 'utf8')));
  const actual = embeddedKeys(assembly);
  if (expected.length === 0) problems.push(`no public keys in ${keysFolder}`);
  if (actual.length !== expected.length || actual.some((key) => !expected.includes(key)) || expected.some((key) => !actual.includes(key)))
    problems.push(`the keys built into the hub (${actual.length}) are not exactly the files of ${keysFolder} (${expected.length})`);
  return problems;
}

/** Runs the hub for its own answer about itself; that touches nothing. */
export function probeOf(exePath, version) {
  try {
    return probeProblems(execFileSync(exePath, ['--component-probe'], { encoding: 'utf8', timeout: 30000, windowsHide: true }), version);
  } catch (error) {
    return [`the probe did not run: ${error.message}`];
  }
}

export function buildProblems({ exePath, version, keysFolder, runProbe = true }) {
  if (!isStableVersion(version)) return [`the version must be X.Y.Z, not ${version}`];
  const problems = [];
  const exe = readFileSync(exePath);

  let strings = {};
  try { strings = versionStrings(exe); } catch (error) { problems.push(error.message); }
  if (strings.ProductName !== PRODUCT_NAME) problems.push(`ProductName is "${strings.ProductName}", expected "${PRODUCT_NAME}"`);
  // Hubs 1.2.x read ProductVersion, drop what follows "+" and want X.Y.Z. A
  // release keeps it exact, with nothing to drop.
  if (strings.ProductVersion !== version) problems.push(`ProductVersion is "${strings.ProductVersion}", expected "${version}"`);

  problems.push(...insideProblems(exe, keysFolder));
  if (runProbe) problems.push(...probeOf(exePath, version));
  return problems;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const options = readArguments(process.argv.slice(2), ['exe', 'version', 'keys', 'no-probe']);
  const problems = buildProblems({
    exePath: need(options, 'exe'), version: need(options, 'version'), keysFolder: need(options, 'keys'), runProbe: options['no-probe'] !== true,
  });
  if (problems.length > 0) {
    console.error(`This file must not be released:\n${problems.join('\n')}`);
    process.exit(1);
  }
  console.log(`Hub ${options.version}: file properties${options['no-probe'] === true ? '' : ', probe answer'} and built-in keys are those of a release; nothing of the test channel is inside.`);
}
