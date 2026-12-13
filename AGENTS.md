# Extension Hub: working rules

Extension Hub updates the unpacked browser extensions Binder and MovieList on
Windows. `README.md` describes how it works; this file is what must not be
broken while changing it.

## One version everywhere

The hub and the client for extensions live only in this repository. Binder and
MovieList hold identical `hub/hub.lock.json` and `hub/hub.lock.json.sig`, byte
for byte the files of the latest hub release, and the client files with the
hashes from the lock. They change only through `npm run hub:sync` in the
extension, never by hand. The CI of an extension does not build a release with
a stale lock. Extension repositories hold no hub sources. When a new hub is
released, both extensions are synchronized the same day.

What follows from it here:

- A release is immutable. A mistake in a released client or hub is fixed by the
  next version, never by replacing files of a release.
- The lock lists five files in a fixed order (`tools/release/lib.mjs`). Adding
  or renaming a client file changes what both extensions sync: change
  `hub:sync` and `hub:check` in both in the same day.
- The release workflow ends with `repository_dispatch` to both extension
  repositories; each opens its own sync pull request.

## Compatibility that cannot be taken back

- Hubs 1.2.x in the field replace themselves with whatever a MovieList release
  lists as `updater`. Protocol v1, the probe answer (`--component-probe`) and
  `ProductVersion` must stay what `contracts/movielist-v1` records; the only
  allowed differences are listed with reasons in `hub2-differences.json`.
- The hub never installs a version lower than the installed one, so a broken
  release cannot be withdrawn: only a higher version fixes it.
- Product ids, host names, extension ids and key ids in `src/Hub/Core` are
  permanent. A new signing key gets the next number (`hub-2`); an existing key
  file is never replaced (`tools/release/make-key.mjs` refuses).

## Keys

- `src/Hub/Keys/*.pem` are public keys and are built into the hub. Private
  halves live outside every repository (`../ExtensionHub-secrets/`,
  `../Binder-secrets/`, the MovieList secrets folder) and in GitHub secrets of
  the `release` environment. Never read, print or copy a private key; pass it
  as a file path.
- `src/Hub/Keys.Test` and `artifacts/test-channel/keys` are the test channel's
  own keys, made by `tools/test-channel/setup.mjs`, and are not in git.

## Running the hub on a developer machine

- The release build installs itself over the hub of this machine when started
  without arguments or with `--setup`. Do not start it that way unless that is
  the intent. Tests never start a hub process; `tools/record-v1.mjs` and
  `tools/test-channel/smoke.mjs` start it with the user profile replaced by a
  temporary folder.
- Everything that needs a window, a browser or the registry is checked with the
  test channel (`-p:HubChannel=test`, see README): it shares no name with the
  release hub and lives in `%LOCALAPPDATA%\ExtensionHub-Test`. Remove it with
  `ExtensionHub.exe --uninstall` of the test build when done.

## Commands

```
node tools/release/build.mjs --out <new folder>     the whole release build with every check
dotnet run --project tests/Hub.Tests/Hub.Tests.csproj --configuration Release
npm test            in client/
npm run verify      in client/: builds client/dist and checks it against the example
```

Changes to the hub or the client go through `build.mjs` before a commit. A
release is a tag `vX.Y.Z` on `main` equal to `<Version>` in
`src/Hub/ExtensionHub.csproj`; signing happens only in the `release`
environment of the workflow.

## Writing

Code comments, documents and commit messages in this repository are in English.
The window of the hub speaks Russian.
