# Extension Hub

An updater for Chrome extensions that are installed unpacked, for Windows and
macOS. One program serves several extensions: it replaces an extension folder with
a signed release, rolls back when the replacement is interrupted or when the user
asks, and updates itself.

Download from the [latest release](https://github.com/F1x-hub/ExtensionHub/releases/latest):
`ExtensionHubSetup.exe` for Windows, `ExtensionHub-mac-arm64.zip` for a Mac with
Apple silicon and macOS 15 or later. The notes of the release say how to open the
Mac app the first time: it has no Apple signature, so macOS blocks it until
"Open Anyway" in System Settings. **The Mac version was checked only on GitHub's
Macs**, which guard less than an ordinary one; what is not known is in
[docs/macos.md](docs/macos.md).

The code is hub 2.2.0. It grew out of MovieList Hub 1.2.2, which served one
extension. Hub 2.0.0 was released on 13 December 2026; 2.0.1 adds the Binder
mirror; 2.1.0 tells MovieList about its media player over protocol v2, so
MovieList can move to the shared client, and removes what hubs 1.x left in
their old folder (`webview\`, `setup-previous.exe`); 2.1.1 lets the user pick
any place for an extension before the install starts; 2.2.0 has a new window in two
languages, one choice of automatic updates for the window and the extensions, a
client that no longer misses an update, and the first version for macOS.

## Products

The extensions the hub knows are rows of one table, `src/Hub/Core/Products.cs`:

| | MovieList | Binder |
| --- | --- | --- |
| native messaging host | `com.movielist.updater` | `com.binder.updater` |
| protocol | v1 (as hub 1.2.2 spoke it) and v2 | v2 |
| state | `%LOCALAPPDATA%\MovieListExtensionUpdater` | `%LOCALAPPDATA%\ExtensionHub\products\binder` |
| work folder next to the extension | `.movielist-updater` | `.binder-updater` |
| release feed | `update.json`, schema 1 | `update.json`, schema 2 with `productId` and `keyId` |
| mirror of the latest release | `movielistdb-13208-updates.web.app` | `binder-54fb1-updates.web.app` |
| release mark `hub-product.json` in the archive | refused when it names another product | required |

A caller is identified only by the origin Chrome puts on the command line. Each
product has its own host manifest, state folder, lock, signing keys and feed
address; nothing of one product is read or written while serving the other. The
hub's own files live in `%LOCALAPPDATA%\ExtensionHub`, with a copy at the place
where hubs 1.x lived so that their registry entries and shortcuts keep working.

A feed is read from the latest GitHub release of the product and, when GitHub
does not answer, from the product's mirror (Firebase Hosting,
`/updates/latest/`). The archive is taken from the addresses the signed feed
lists in `assetUrls`: the release itself and, at most, the product's own mirror
(`<product>-extension-latest.zip`). A mirror is trusted no more than GitHub: the
signature of the feed and the hash of the archive decide.

What keeps two extensions apart:

- a feed is verified only with the keys of its own product, and names its product;
- an archive must carry the manifest key of its product, and for Binder the
  release mark;
- a folder is accepted only when its `manifest.json` has the product's key, and it
  may not contain, or lie inside, the folder of another product;
- before a folder is replaced through v2 the extension proves that the browser
  loads it from that folder: the hub writes a one-time file into the folder and
  the extension reads it back;
- state left by a hub 1.x for a foreign extension is moved aside, not followed.

## The client

`client/` is the half of protocol v2 that runs inside an extension. It is built
into three forms of one file and carries the hub's version number:

| File | For |
| --- | --- |
| `hub-client.mjs` | an ES module (Binder) |
| `hub-client.js` | a plain script that defines the global `ExtensionHubClient` (MovieList) |
| `hub-client.d.mts`, `hub-client.d.ts` | the types, under the two names TypeScript looks for |

A product copies these files from a hub release and does not edit them.
`client/example/` is a small product that uses them; it is compiled against the
built types by `npm run verify`.

The service worker creates the client while its script is evaluated:

```ts
const hub = createHubClient({
  productId: 'binder',
  hostName: 'com.binder.updater',
  enabled: IS_RELEASE_BUILD,
  busyReasons: pageBusyReasons(),
  beforeReload: saveOpenTabs,
  afterUpdate: reopenTabs,
  releasesRepository: 'F1x-hub/Binder',
});
hub.attach();
```

What it does on its own:

- keeps one state object in `chrome.storage.local` under `extensionHub.state`;
  pages read it with `readHubState` and `watchHubState` and never talk to the hub.
  Both skip a state written by another version of the extension: right after
  an update the storage still holds what the previous version left;
- asks the hub for releases every 6 hours (alarm `extension-hub:check`, created
  only when it is missing, first run at a random point of the second half of the
  period), retries a failed check after 1, 2, 5, 10 and 30 minutes, and polls a
  running update;
- proves to the hub which folder the browser loads (`hello`, then `bind`),
  and stops updating when the hub is connected to another folder;
- starts an update only when nobody is busy. `busyReasons` is asked before the
  update starts and again right before the reload; `pageBusyReasons()` asks every
  open page of the extension, and a page answers with `reportBusyReasons`. A page
  that does not answer counts as busy;
- reloads the extension when the version of `manifest.json` on disk is newer than
  the running one (this is also how a second browser profile picks the update
  up), at most twice for one version, and confirms the update to the hub after
  the reload. If the reload did not bring the new version, it tells the hub to
  close the update (`abandon`);
- holds a version back after a failed update for 30 minutes, then 2, 6 and 24
  hours;
- updates the hub itself when the hub's feed has a newer one;
- for MovieList, keeps the media player current (see Components below);
- when the hub is missing or too old and `releasesRepository` is given, asks
  GitHub once a day whether a newer release exists, so the product can say
  "version X is out, install Extension Hub".

With `enabled: false` (development and local builds) the client only asks
`status` and `check`: it sends no `hello`, `bind`, `apply`, `confirm` or
`abandon` and never reloads.

Pages send commands with `sendHubCommand({ command })`: `state`, `check`,
`update` and `reload` (with `force: true` after the user agreed to lose what the
busy reasons name), `updateHub`, `setAutoUpdate`, `bind`, `dismissLastUpdate`,
`report` (JSON for "copy report": state, settings and the last 200 log lines,
without proofs), and for components `updateComponent`, `dismissComponent`,
`setComponentAutoUpdate`. Commands are accepted only from the extension's own
pages, not from content scripts.

### Automatic updates

Whether the extension and its player update on their own is one choice per
component, and the hub keeps it (`src/Hub/Engine/AutoUpdates.cs`): the Updates page
of its settings, the switch of the extension and every browser show the same.
Nothing chosen means on. With the switch off a release is still offered and can be
started by hand; the hub itself is updated by an extension whose switch is on.

In protocol v2 this is an addition:

- the answers to `hello`, `status` and `check` carry `autoUpdates`, an object with
  what was chosen: `extension`, `mediaPlayerSuite`. Empty: nobody has chosen;
- `auto_update` (`target`, `value`) writes the choice. It changes no file of the
  extension, so it needs no folder proof;
- a client that obeys sends its version in `obeysAutoUpdates` with those three
  questions. The window shows a switch only for such a client, and not after going
  back to a version older than that.

| Hub | Client | What happens |
| --- | --- | --- |
| 2.2 | 2.2 | one choice. "Off" from before is told to the hub once; a switch turned while the hub did not answer is told at the next contact and wins |
| 2.2 | 2.0, 2.1 | the client ignores the field and obeys the switch of its own browser; the window of the hub shows no switch for it |
| 2.0, 2.1 | 2.2 | the switch belongs to its browser, as before; the hub hears of it once it is updated |
| any | protocol v1 | nothing changes |

### Components

MovieList needs a program besides its folder: the media player
(`mediaPlayerSuite`), one per machine, with a maintenance service that installs
its updates silently. The hub reads the latest player from MovieList's signed
`components.json` (GitHub only, cached for 30 minutes) and describes it in
`state.components.mediaPlayerSuite`: installed version, port, whether a silent
update is possible, whether only the interactive full Setup helps
(`needsFullSetup`), the hub version a newer player needs, and the running or
last operation. Binder has no components; its `state.components` is empty.

- A newer player is installed on its own unless the user turned that off
  (see Automatic updates), and only when nothing else updates: the hub
  starts one thing at a time, and the client waits for an extension update, a
  hub update or a confirmation to finish.
- `componentBusyReasons({ componentId })` is asked before a player update;
  without it `busyReasons` is asked. Busy pages postpone it as they postpone an
  extension update.
- A failed player update holds that version back for 30 minutes, then 2, 6 and
  24 hours; `dismissComponent` closes the failure (or an operation that waits
  for repair) in the hub's journal.
- An absent or damaged player, a player that needs a newer hub, and an
  operation that waits for repair are left to the user: `updateComponent` with
  `install: true` runs the interactive full Setup.

Protocol v2 carries this in a `components` field of `hello`, `status` (cached
catalog only) and `check` (catalog read at the same time as the release feed),
and two actions that need the folder proof: `component_apply` (`componentId`,
`operationId`, `version`, `install`) and `component_dismiss` (`componentId`,
`operationId`). A test hub leaves the player to the release hub.

Every use of `chrome.*` goes through one interface, `HubPlatform`
(`client/src/platform.ts`); the tests replace it with a fake browser and a fake
hub. How the fake hub is kept equal to the real one is in
`contracts/client-v2/README.md`.

## The test channel

A hub built with `-p:HubChannel=test` is a second hub for trying the hub, the
client and the release tooling on a machine that has a released hub. The two
share no name, so neither reads, writes, starts or replaces anything of the other.

| | Release | Test |
| --- | --- | --- |
| data | `%LOCALAPPDATA%\ExtensionHub`, `%LOCALAPPDATA%\MovieListExtensionUpdater` | everything under `%LOCALAPPDATA%\ExtensionHub-Test` |
| native messaging hosts | `com.binder.updater`, `com.movielist.updater` | `com.binder.updater.test`, `com.movielist.updater.test` |
| extension ids | of the products | of test builds, `tools/test-channel/extension-keys.json` |
| mutexes, pipes, RunOnce values | | the same names with `.Test` |
| window, shortcut, product name of the file | Extension Hub | Extension Hub (Test) |
| hub id (`hub.json`, `--component-probe`) | `extension-hub` | `extension-hub-test` |
| feeds and downloads | `https://github.com/...` | the same paths at `http://127.0.0.1:47613/` |
| verification keys | `src/Hub/Keys` | `src/Hub/Keys.Test`, made on the machine, not in git |
| MovieList media player | updated | left to the release hub (`COMPONENT_NOT_AVAILABLE`) |

Each hub refuses an extension folder inside the other's data folders, and a hub
never takes a file of the other channel for a new version of itself. The test
values are compiled only under `HUB_TEST_CHANNEL` (`src/Hub/Core/Channel.cs`): a
release file does not contain them, and `tools/release/check-build.mjs` refuses a
file that does. One exception to "no `127.0.0.1` in a release": the release hub
asks the media player on a local port, so the check looks for the address of the
test feeds, `127.0.0.1:47613`.

```
node tools/test-channel/setup.mjs
dotnet publish src/Hub/ExtensionHub.csproj -c Release -p:HubChannel=test -o artifacts/test-channel/publish
node tools/test-channel/smoke.mjs
```

`setup.mjs` makes the three test signing keys (`hub-1`, `binder-1`,
`movielist-1`): public halves into `src/Hub/Keys.Test`, private halves into
`artifacts/test-channel/keys`. `smoke.mjs` starts the published test hub the way a
browser starts a native messaging host, with the profile folders pointed at a
temporary folder, publishes a test release of Binder and a newer test hub on a
local feed server, and expects the hub to accept both and to refuse a feed signed
with another product's key, a feed for a release extension id, a hub feed named
for the release channel and a caller with a release extension id. It asks only
`status` and `check`: nothing is installed, and it fails if RunOnce or the host
registrations of this machine changed while it ran.

To try a test hub by hand with a browser:

```
node tools/test-channel/feed-server.mjs
node tools/test-channel/make-extension.mjs --version 0.1.0
node tools/test-channel/publish.mjs product --product binder --from <folder of a newer build>
node tools/test-channel/publish.mjs hub --exe <a test hub built with a higher -p:Version>
```

`make-extension.mjs` writes the hub's test extension to
`artifacts/test-channel/extension`: the built client, a service worker and a page
that shows the client's state. Its manifest carries the test key of Binder, so a
test hub knows it as Binder. A test build of a real product is the same thing: the
`key` from `tools/test-channel/extension-keys.json` in its manifest and the
`.test` host name in its client options; `publish.mjs product --from` then
publishes its build folder as a test release. Starting the test hub's window
(`artifacts\test-channel\publish\ExtensionHub.exe`) installs the test hub into
`ExtensionHub-Test` and registers its two hosts; `--uninstall` removes them.

### On a Mac

```
npm ci --prefix client && npm run build --prefix client
node tools/mac-test/kit.mjs --out <new folder>
```

builds a test app and a zip for one person who has a Mac and nothing of ours: a
test hub there reads its feeds from files inside the app instead of
`127.0.0.1:47613`. The app carries two signed test releases (this hub with test
extension 0.1.0, then the same hub under the next number with 0.1.1), and the menu «Проверка» of the test
app switches to the second. Only the transport is replaced
(`src/Hub/Platform/Mac/TestKit.cs`, compiled into the test channel only): the
signatures, hashes and addresses are checked as always. The keys are made on the
building machine and only their public halves leave it. `tools/mac-test/run.mjs`
walks the whole way from the install to the removal on a GitHub runner, with
pictures of the windows in both languages and themes; `.github/workflows/mac.yml`
runs it. The release app is built with `tools/release/build-mac.mjs`.

## Releases

A tag `vX.Y.Z` on `main` starts `.github/workflows/release.yml`. What is new is
written before the tag, in `docs/releases/X.Y.Z.md` (Russian and English): that file
becomes the text of the release.

1. **build** (no secrets): the tag must be a commit of `main` and equal
   `<Version>` in `src/Hub/ExtensionHub.csproj`; then
   `node tools/release/build.mjs`, which is the whole release build and runs the
   same on any machine: hub tests, client checks and tests, the tests of the
   release scripts, `dotnet publish`, `check-build.mjs` on the published file
   (product name `Extension Hub`, `ProductVersion` exactly the version, the
   `--component-probe` answer hubs 1.2.x require, built-in keys equal to
   `src/Hub/Keys`, nothing of the test channel, no private key), the MovieList v1
   contract, the client build.
   **build-mac** (no secrets), at the same time on `macos-26`: the hub's tests,
   then `build-mac.mjs` publishes the hub, puts the app together, seals it
   ad hoc with `codesign`, packs it with `ditto`, and checks what comes out of the
   zip: the seal, the names and the version, the processor, the built-in keys, the
   probe answer.
2. **documents** (no secrets): compares the files with the hashes both builds
   reported; `make-feed.mjs` writes `hub.json`, `hub-mac.json` and `hub.lock.json`.
3. **sign**, in the `release` environment: receives the files and the hashes of
   the three documents, compares them, signs with `HUB_SIGNING_KEY` and verifies
   the signatures with the public key built into the hub. It installs and builds
   nothing.
4. **publish**: a draft release with the twelve files, the uploaded files compared
   with the signed ones, then published as the latest release;
   `releases/latest/download/` must give the new feeds.
5. **notify**: `repository_dispatch` (`extension-hub-release`) to `F1x-hub/Binder`
   and `F1x-hub/Screening`.

The twelve files: `ExtensionHubSetup.exe`, `ExtensionHub-mac-arm64.zip`, the four
client files, `hub.json`, `hub-mac.json` and `hub.lock.json` with their `.sig`. A
feed is the hub's own update feed for one system and lists the hash of every hub
file ever published for it; the list is carried over from the previous release,
whose signature is verified first. A version is published once: the same version
with another file is refused. `hub-mac.json` is apart because released hubs on
Windows demand the Windows file in `hub.json`; it has the same fields, `platform`,
and the file in `assets`. Since 2.2.0 every release must carry the Mac files:
without them the Mac link of the extensions and the update of every Mac hub break.

`hub.lock.json` is what an extension repository pins; nothing about the Mac is in it,
because an extension takes only the client:

```json
{
  "schemaVersion": 1,
  "hubId": "extension-hub",
  "keyId": "hub-1",
  "version": "2.0.0",
  "protocolVersion": 2,
  "publishedAt": "...",
  "files": {
    "ExtensionHubSetup.exe": { "sha256": "...", "size": 0 },
    "hub-client.mjs": { "sha256": "...", "size": 0 },
    "hub-client.js": { "sha256": "...", "size": 0 },
    "hub-client.d.mts": { "sha256": "...", "size": 0 },
    "hub-client.d.ts": { "sha256": "...", "size": 0 }
  }
}
```

Signatures are RSA-PSS with SHA-256 over the bytes of the document, in base64.
There is no Authenticode signature and no Apple signature or notarization.

What a release needs in the repository:

- `src/Hub/Keys/hub-1.pem`, the public half of the hub's signing key; a hub built
  without it cannot verify `hub.json`, and `make-feed.mjs` stops.
- An environment `release` whose deployment rule allows only tags `v*`, with the
  secret `HUB_SIGNING_KEY` (the private half, PEM). Kept as an environment
  secret, it is out of reach of any other workflow, branch or pull request.
- Optionally the secret `EXTENSIONS_DISPATCH_TOKEN`, a token that may send
  `repository_dispatch` to the two extension repositories. Without it the notify
  job only warns.

`.github/workflows/ci.yml` runs the same build on every push to `main` and every
pull request, without signing or publishing, and then the test channel: the hub
tests built for it, its tools, a published test hub that `check-build.mjs` must
refuse, and `smoke.mjs`. `.github/workflows/mac.yml` does the Mac half: the Mac file
of a release, the hub tests of both channels, and the test app from the install to
the removal in Chrome and Edge. It also runs on the branch `mac-probe`.

## Layout

| Path | What |
| --- | --- |
| `src/Hub/Core` | product table, build channel, locks, storage, folder rules, archives, feeds, work log |
| `src/Hub/Engine` | journals and the replacement of an extension folder |
| `src/Hub/Protocol` | native messaging: v1 for MovieList, v2 for every product |
| `src/Hub/Self` | installation, migration from hubs 1.x, self-update, uninstall, the removal from the window (`Removal.cs`) |
| `src/Hub/Components` | MovieList media player updates as in 1.2.2, and the catalog and player state for protocol v2 (`ComponentFeed.cs`) |
| `src/Hub/Window`, `src/Hub/Hub` | the hub window and its page; `WindowActions.cs` holds the actions both systems share, `texts.js` every text in Russian and English, which `Texts.cs` reads for native dialogs and menus |
| `src/Hub/Platform` | everything Windows and macOS do differently: `IPlatform.cs`, `Windows/`, `Mac/` |
| `src/Hub/Keys` | public verification keys, `<owner>-<n>.pem`; `src/Hub/Keys.Test` holds those of a test hub and is not in git |
| `tests/Hub.Tests` | `LegacyChecks.cs` (the checks of 1.2.2), `HubTests.cs` (hub 2), `PlayerChecks.cs` (the media player over v2), `ClientContract.cs` (the client scenarios), `ChannelChecks.cs` (the names of each channel), `WindowChecks.cs` (settings, refusal codes and texts), `MacChecks.cs` (macOS only) |
| `client/src` | the client: `client.ts` (schedule and decisions), `bridge.ts` (requests to the hub), `store.ts`, `pages.ts`, `platform.ts`, `types.ts` |
| `client/test` | client tests, the fake browser and the fake hub |
| `client/example` | a sample product, compiled against the built types |
| `contracts/movielist-v1` | answers of the released 1.2.2 hub, recorded case by case |
| `contracts/client-v2` | v2 conversations (an extension, MovieList's media player) that both the hub and the client's fake hub must answer the same way |
| `tools` | the recorder and checker of those fixtures, the window preview |
| `tools/release` | the release build, the check of the published file, `hub.json` and `hub.lock.json`, signing and verification; Node built-ins only |
| `tools/test-channel` | test keys, the feed server, the publisher of test releases, the test extension, the smoke test |
| `tools/mac-probe`, `tools/mac-test` | what was asked of macOS before the Mac hub was written; the test app, the kit and the whole run of the Mac hub |
| `docs` | `macos.md`: research and decisions for macOS; `design/`: the window as it was approved and what differs in the built one; `releases/`: what each release says about itself |
| `.github/workflows` | `ci.yml`, `mac.yml` and `release.yml` |

## Command line

| Arguments | What |
| --- | --- |
| none, `--setup` | the window; it also installs or repairs the hub's own files and registrations |
| `chrome-extension://<id>/ ...` | native messaging host, started by the browser |
| `--execute <product> <id>` | replaces a folder for a journaled update |
| `--recover <product> <id>` | finishes or undoes an interrupted update at logon |
| `--self-update <id>` | replaces the hub's own files; runs from a temporary copy |
| `--remove <id>` | removes the hub after "Remove hub…" in its settings; runs from a temporary copy |
| `--migrate` | moves registrations from a hub 1.x to this hub |
| `--uninstall [--quiet]` | removes registrations, shortcuts and logon entries; extension folders and state stay |

`--execute` and `--recover` with one argument are the form hubs 1.x wrote and mean
MovieList. Work logs are in `%LOCALAPPDATA%\ExtensionHub\logs`, one file a day,
kept for seven days, without signatures, proofs or query strings.

## Commands

.NET 10 SDK, Windows. On a Mac the same projects build the Mac hub;
`-p:HubRuntime=osx-arm64` compiles it on Windows too, but does not run it.

```
node tools/release/build.mjs --out <new folder>
dotnet run --project tests/Hub.Tests/Hub.Tests.csproj --configuration Release
dotnet publish src/Hub/ExtensionHub.csproj -c Release -o <folder>
node tools/record-v1.mjs --exe <folder>\ExtensionHub.exe --work <empty temp folder> --check
node tools/window-preview.mjs
```

The first command is the whole release build with every check the release
workflow makes before signing (see Releases); the others are its parts. Add
`-p:HubChannel=test` to build or test the hub of the test channel.

The tests run in a sandbox: temporary folders, their own registry subtree
(`HKCU\Software\ExtensionHubTests`), their own lock names, test keys and a local
feed server. They start no hub process and open no window.

The third command compares a built hub with the released 1.2.2 on every recorded
v1 case; the differences a hub 2 is allowed are listed with their reasons in
`contracts/movielist-v1/hub2-differences.json`. See
`contracts/movielist-v1/README.md`.

The last command serves the page of the hub window with a pretend host, for
looking at it in a browser. `http://127.0.0.1:3291/` lists every state for both
systems and languages, also those that are hard to reach in a real hub; the
address takes `state`, `os`, `lang` and `theme`.

The client is built and tested with Node.js 24:

```
cd client
npm ci --ignore-scripts
npm run check
npm test
npm run verify
```

`npm test` bundles the tests with esbuild and runs them with `node --test`; no
browser and no hub process are started. `npm run verify` builds `client/dist` and
checks what a product will receive: the module and the script export the same
names, both load where there is no extension API, the declarations refer to no
other file, the example compiles.

The scripts of `tools/release` and `tools/test-channel` have their own tests:

```
node --test tools/release/test/release.test.mjs tools/release/test/check-build.test.mjs
node --test tools/test-channel/test/tools.test.mjs
```

Do not start a release-channel build of the hub with no arguments or with
`--setup` on a machine that has a released hub: the window installs the build
over it. A build of the test channel installs into its own folder instead.

## Checked live, and what was not

Checked on 13 December 2026 with the test channel on a developer machine: the
test hub in `%LOCALAPPDATA%\ExtensionHub-Test`, headless Edge with a temporary
profile, a test build of Binder.

- The window installs the hub, installs Binder from the signed feed into its
  own folder and writes the release mark and the folder proof.
- An unpacked extension reads files that changed in its folder after it was
  loaded; `hello` and `bind` pass; `chrome.runtime.reload()` closes the
  extension's tabs and the new version reports itself.
- Updates: by the alarm, by the button, postponed while a page is busy; with
  auto-update off only the button installs.
- The hub replaced itself (2.0.0 to 2.0.1 from its own feed) while its window
  was open: queued by the extension's check, done in under two seconds.
- `--uninstall` removes the registrations and the shortcut and leaves the files.

Checked on 1 January 2027 the same way, with the files of MovieList 1.8.4 under
the test key and Chrome 159 with a clean profile:

- Choosing a place in the folder dialog (a folder with files, Downloads, a drive)
  shows the folder the hub will make there and downloads nothing until
  «Установить»; Program Files is refused at once.
- The install into the chosen and into the default folder; both load in Chrome
  through its own folder dialog. The folder above them, an empty one and one with
  other files give Chrome's missing manifest error.

The window of `docs/design` was walked through the same day in the real WebView2
window of a test hub at 125 % scaling, with Chrome 159 and a clean profile: the
install with a refused and an accepted folder, the extension that confirms
itself, an update from the window, rollback, hiding, order, every setting,
languages and themes, the keyboard, the smallest size, closing and opening, the
hub's own update, and its removal. Other scalings were looked at in the preview
only.

Checked on 2 January 2027 for 2.2.0, in a separate user profile folder, with test
builds of the code of 2.1.1, 2.2.0 and a next version, and Chromium:

- 2.1.1 replaced itself with 2.2.0 by the call of an extension with the released
  client 2.1.0; the extension stayed connected and the window opened anew. The six
  hours for which a hub remembers its last answer were skipped by changing the
  date of that answer.
- The switch off in the extension of the old client, carried over to the hub by the
  new one; off in the window: a version is offered and only the button installs it;
  on in the extension: the next version comes by itself. Six updates in a row were
  confirmed without help.
- Going back to the previous version before the browser confirmed the new one: the
  removed version is not installed again by itself.
- Binder built with the new client: one switch, in its settings and in the window.
- 20 self-updates while a browser called the hub all the time: before the fix 11
  calls crashed or failed to start the hub, after it none.

Not checked live:

- Everything about hubs 1.x in the field: a 1.2.x hub replacing itself with
  2.0.0 through a MovieList release, the migration that follows, a manual run
  over 1.1.4, installing 2.0.0 for Binder next to a 1.2.2 hub, an old
  `MovieListSetup.exe` after the migration. The test channel cannot repeat
  them (a 1.x hub uses the real names); they are covered by `tests/Hub.Tests`
  and `contracts/movielist-v1` only and need a clean Windows (Windows Sandbox).
- Two profiles with one folder, a power cut in the middle of a replacement,
  two products updating in the same minute, the rollback of a broken build,
  Windows Defender and SmartScreen with the unsigned file.

## Not there yet

- macOS: no ordinary Mac has run it (see `docs/macos.md`, "Still open"), and there
  is no file for Intel Macs.
- The daily check that the lock in each extension repository equals the latest
  hub release is not written; each extension checks itself (`hub:check`) and
  syncs on `repository_dispatch` and once a day.
