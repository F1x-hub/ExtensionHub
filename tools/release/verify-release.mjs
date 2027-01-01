// Checks a signed release folder the way its users will: the twelve files
// and nothing else, both feeds by the hub's own rules, the hashes in hub.lock.json,
// the three signatures with the public keys built into the hub.
//
//   node tools/release/verify-release.mjs --dir <release folder> --version 2.0.0 --keys src/Hub/Keys

import { DEFAULTS, RELEASE_FILES, need, readArguments, releaseProblems } from './lib.mjs';

const options = readArguments(process.argv.slice(2), ['dir', 'version', 'keys', 'hub-id', 'repository']);
const problems = releaseProblems(need(options, 'dir'), {
  version: need(options, 'version'),
  keysFolder: need(options, 'keys'),
  hubId: typeof options['hub-id'] === 'string' ? options['hub-id'] : DEFAULTS.hubId,
  repository: typeof options.repository === 'string' ? options.repository : DEFAULTS.repository,
});
if (problems.length > 0) {
  console.error(`The release does not verify:\n${problems.join('\n')}`);
  process.exit(1);
}
console.log(`Hub ${options.version}: ${RELEASE_FILES.length} files, hashes and signatures verify.`);
