// The hub as a macOS app: how it is put together, sealed and packed, and the
// check of the packed file. Used for the release (build-mac.mjs) and for the
// test kit (tools/mac-test/kit.mjs). Everything but plist() needs macOS.

import { execFileSync } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { insideProblems, probeOf } from './check-build.mjs';

export const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');

/** macOS keeps settings and permissions under the identifier: it never changes. */
export const MAC_APP = { name: 'Extension Hub', id: 'io.github.f1x-hub.extension-hub' };
export const MAC_TEST_APP = { name: 'Extension Hub (Test)', id: `${MAC_APP.id}.test` };

const run = (file, ...args) => execFileSync(file, args, { cwd: repo, stdio: 'inherit' });

export function plist({ name, id }, version) {
  const values = {
    CFBundleIdentifier: id, CFBundleName: name, CFBundleExecutable: 'ExtensionHub', CFBundleIconFile: 'icon', CFBundlePackageType: 'APPL',
    CFBundleShortVersionString: version, CFBundleVersion: version, CFBundleInfoDictionaryVersion: '6.0', CFBundleDevelopmentRegion: 'ru',
    LSMinimumSystemVersion: '15.0', LSApplicationCategoryType: 'public.app-category.utilities',
  };
  return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
${Object.entries(values).map(([key, value]) => `  <key>${key}</key><string>${value}</string>\n`).join('')}  <key>CFBundleLocalizations</key><array><string>ru</string><string>en</string></array>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
`;
}

/** Publishes the hub and puts the app together in `folder`. It is not sealed yet. */
export function makeApp(what, version, folder, published, ...properties) {
  run('dotnet', 'publish', 'src/Hub/ExtensionHub.csproj', '-c', 'Release', ...properties, '-o', published, '--nologo', '-v', 'q');
  const app = join(folder, `${what.name}.app`);
  for (const name of ['MacOS', 'Resources']) mkdirSync(join(app, 'Contents', name), { recursive: true });
  cpSync(join(published, 'ExtensionHub'), join(app, 'Contents', 'MacOS', 'ExtensionHub'));
  cpSync(join(repo, 'src', 'Hub', 'Platform', 'Mac', 'icon.icns'), join(app, 'Contents', 'Resources', 'icon.icns'));
  writeFileSync(join(app, 'Contents', 'Info.plist'), plist(what, version));
  return app;
}

/** The seal comes last: nothing may be written into the app after it. There is no Apple signature in it. */
export const seal = (app) => run('/usr/bin/codesign', '--force', '--sign', '-', app);

export const pack = (app, zip) => run('/usr/bin/ditto', '-c', '-k', '--norsrc', '--keepParent', app, zip);

/** Unpacks the release file as a person would and looks at what comes out. */
export function macBuildProblems({ zip, version, keysFolder, arch }) {
  const work = mkdtempSync(join(tmpdir(), 'hub-mac-check-'));
  const text = (file, ...args) => execFileSync(file, args, { encoding: 'utf8' }).trim();
  text('/usr/bin/ditto', '-x', '-k', zip, work);
  const found = readdirSync(work);
  if (found.length !== 1 || found[0] !== `${MAC_APP.name}.app`) return [`the archive holds ${found.join(', ')}, not only ${MAC_APP.name}.app`];

  const problems = [];
  const app = join(work, found[0]), executable = join(app, 'Contents', 'MacOS', 'ExtensionHub');
  try { execFileSync('/usr/bin/codesign', ['--verify', '--strict', app], { stdio: 'pipe' }); } catch (error) { problems.push(`the seal is broken: ${error.stderr}`); }
  const actual = JSON.parse(text('/usr/bin/plutil', '-convert', 'json', '-o', '-', join(app, 'Contents', 'Info.plist')));
  for (const [key, value] of Object.entries({ CFBundleIdentifier: MAC_APP.id, CFBundleName: MAC_APP.name, CFBundleShortVersionString: version, CFBundleVersion: version }))
    if (actual[key] !== value) problems.push(`${key} is "${actual[key]}", expected "${value}"`);
  const archs = text('/usr/bin/lipo', '-archs', executable);
  if (archs !== arch) problems.push(`the executable is for ${archs}, expected ${arch}`);
  return [...problems, ...insideProblems(readFileSync(executable), keysFolder), ...probeOf(executable, version)];
}
