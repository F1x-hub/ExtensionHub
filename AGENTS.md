# Extension Hub: working rules

Extension Hub updates the unpacked browser extensions Binder and MovieList on
Windows and, since 2.2.0, on macOS.
`README.md` describes how it works, `docs/macos.md` what macOS changes; this
file is what must not be broken while changing it.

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
- Nothing about the Mac goes into `hub.json`, the lock or MovieList's
  `components.json`: released hubs refuse what they do not know there. The Mac has
  `hub-mac.json`, and every release since 2.2.0 must carry it and the Mac file.
- The release workflow ends with `repository_dispatch` to both extension
  repositories; each checks the new files, opens its own sync pull request and merges it at once.
- What is new is written in `docs/releases/X.Y.Z.md`, in Russian and English,
  before the tag.

## Compatibility that cannot be taken back

- Hubs 1.2.x in the field replace themselves with whatever a MovieList release
  lists as `updater`. Protocol v1, the probe answer (`--component-probe`) and
  `ProductVersion` must stay what `contracts/movielist-v1` records; the only
  allowed differences are listed with reasons in `hub2-differences.json`.
- The hub never installs a version lower than the installed one, so a broken
  release cannot be withdrawn: only a higher version fixes it.
- Product ids, host names, extension ids and key ids in `src/Hub/Core` are
  permanent, and so is the bundle identifier of the Mac app
  (`tools/release/mac-app.mjs`). A new signing key gets the next number (`hub-2`); an existing key
  file is never replaced (`tools/release/make-key.mjs` refuses).

## Two systems

- What Windows and macOS do differently is behind `IPlatform`
  (`src/Hub/Platform`): `Windows/` or `Mac/` goes into a build, never both.
  The rest of the hub does not call a system and does not ask which one it is.
- On a Mac the hub may be refused anything (App Management, private data). A
  refusal is a result with its own code and a way out, not an exception, and a
  refused version is not tried again without the button.
- Every copy of the hub's app on a Mac goes through `MacPlatform.CopyFolder` or
  `UnpackHub`: a hub started by a browser puts a quarantine mark on every file
  it writes, and macOS does not run a marked app.
- A green run on a GitHub Mac says that the code is right. It never proves that
  an ordinary Mac allows a registration or a self-update: those machines guard
  nothing.

## The window

- `src/Hub/Hub` is one page for both systems, without a framework or anything from
  the network. `docs/design/README.md` is what the owner approved: a change of
  how it looks or works starts there.
- Every word a person reads is in `texts.js`, in Russian and English, also the
  words of the native dialogs and menus (`Window/Texts.cs` reads that file). The
  host answers the page with codes and values, never with sentences.
- Protocols v1 and v2 keep their Russian sentences (`Problems.Russian`): released
  extensions show them.
- No setting is shown before it does something. A component has a switch for
  automatic updates only while the client in its installed extension says that it
  obeys it (`src/Hub/Engine/AutoUpdates.cs`). The hub keeps that choice: one for the
  window and every browser, and the switch of an extension writes to the hub.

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
- On a Mac the same: `tools/mac-test/kit.mjs` builds a test app with its own
  name, folders, hosts and keys made on that machine.

## Commands

```
node tools/release/build.mjs --out <new folder>     the whole release build with every check
node tools/release/build-mac.mjs --out <new folder>     the Mac file of a release, on a Mac only
dotnet run --project tests/Hub.Tests/Hub.Tests.csproj --configuration Release
dotnet build tests/Hub.Tests/Hub.Tests.csproj -c Release -p:HubRuntime=osx-arm64     compiles the Mac hub and its tests anywhere
npm test            in client/
npm run verify      in client/: builds client/dist and checks it against the example
```

Changes to the hub or the client go through `build.mjs` before a commit. A
release is a tag `vX.Y.Z` on `main` equal to `<Version>` in
`src/Hub/ExtensionHub.csproj`; signing happens only in the `release`
environment of the workflow.

## Writing

Code comments, documents and commit messages in this repository are in English.
The window of the hub speaks Russian and English.
