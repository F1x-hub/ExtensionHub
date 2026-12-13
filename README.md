# Extension Hub

A Windows updater for Chrome extensions that are installed unpacked. One program
serves several extensions: it replaces an extension folder with a signed release,
rolls back when the replacement is interrupted or when the user asks, and updates
itself.

The code is hub 2.0.0. It grew out of MovieList Hub 1.2.2, which served one
extension and is still what MovieList users have installed; no hub 2 has been
released yet.

## Products

The extensions the hub knows are rows of one table, `src/Hub/Core/Products.cs`:

| | MovieList | Binder |
| --- | --- | --- |
| native messaging host | `com.movielist.updater` | `com.binder.updater` |
| protocol | v1 (as hub 1.2.2 spoke it) and v2 | v2 |
| state | `%LOCALAPPDATA%\MovieListExtensionUpdater` | `%LOCALAPPDATA%\ExtensionHub\products\binder` |
| work folder next to the extension | `.movielist-updater` | `.binder-updater` |
| release feed | `update.json`, schema 1 | `update.json`, schema 2 with `productId` and `keyId` |
| release mark `hub-product.json` in the archive | refused when it names another product | required |

A caller is identified only by the origin Chrome puts on the command line. Each
product has its own host manifest, state folder, lock, signing keys and feed
address; nothing of one product is read or written while serving the other. The
hub's own files live in `%LOCALAPPDATA%\ExtensionHub`, with a copy at the place
where hubs 1.x lived so that their registry entries and shortcuts keep working.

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
  pages read it with `readHubState` and `watchHubState` and never talk to the hub;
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
without proofs). Commands are accepted only from the extension's own pages, not
from content scripts.

Every use of `chrome.*` goes through one interface, `HubPlatform`
(`client/src/platform.ts`); the tests replace it with a fake browser and a fake
hub. How the fake hub is kept equal to the real one is in
`contracts/client-v2/README.md`.

## Layout

| Path | What |
| --- | --- |
| `src/Hub/Core` | product table, locks, storage, folder rules, archives, feeds, work log |
| `src/Hub/Engine` | journals and the replacement of an extension folder |
| `src/Hub/Protocol` | native messaging: v1 for MovieList, v2 for every product |
| `src/Hub/Self` | installation, migration from hubs 1.x, self-update, uninstall |
| `src/Hub/Components` | MovieList media player updates, unchanged from 1.2.2 |
| `src/Hub/Window`, `src/Hub/Hub` | the hub window and its page |
| `src/Hub/Keys` | public verification keys, `<owner>-<n>.pem` |
| `tests/Hub.Tests` | `LegacyChecks.cs` (the checks of 1.2.2), `HubTests.cs` (hub 2), `ClientContract.cs` (the client scenario) |
| `client/src` | the client: `client.ts` (schedule and decisions), `bridge.ts` (requests to the hub), `store.ts`, `pages.ts`, `platform.ts`, `types.ts` |
| `client/test` | client tests, the fake browser and the fake hub |
| `client/example` | a sample product, compiled against the built types |
| `contracts/movielist-v1` | answers of the released 1.2.2 hub, recorded case by case |
| `contracts/client-v2` | one v2 conversation that both the hub and the client's fake hub must answer the same way |
| `tools` | the recorder and checker of those fixtures, the window preview |

## Command line

| Arguments | What |
| --- | --- |
| none, `--setup` | the window; it also installs or repairs the hub's own files and registrations |
| `chrome-extension://<id>/ ...` | native messaging host, started by the browser |
| `--execute <product> <id>` | replaces a folder for a journaled update |
| `--recover <product> <id>` | finishes or undoes an interrupted update at logon |
| `--self-update <id>` | replaces the hub's own files; runs from a temporary copy |
| `--migrate` | moves registrations from a hub 1.x to this hub |
| `--uninstall [--quiet]` | removes registrations, shortcuts and logon entries; extension folders and state stay |

`--execute` and `--recover` with one argument are the form hubs 1.x wrote and mean
MovieList. Work logs are in `%LOCALAPPDATA%\ExtensionHub\logs`, one file a day,
kept for seven days, without signatures, proofs or query strings.

## Commands

.NET 10 SDK, Windows.

```
dotnet run --project tests/Hub.Tests/Hub.Tests.csproj --configuration Release
dotnet publish src/Hub/ExtensionHub.csproj -c Release -o <folder>
node tools/record-v1.mjs --exe <folder>\ExtensionHub.exe --work <empty temp folder> --check
node tools/window-preview.mjs
```

The tests run in a sandbox: temporary folders, their own registry subtree
(`HKCU\Software\ExtensionHubTests`), their own lock names, test keys and a local
feed server. They start no hub process and open no window.

The third command compares a built hub with the released 1.2.2 on every recorded
v1 case; the differences a hub 2 is allowed are listed with their reasons in
`contracts/movielist-v1/hub2-differences.json`. See
`contracts/movielist-v1/README.md`.

The last command serves the page of the hub window with canned answers instead of
the host, for looking at it in a browser: `http://127.0.0.1:3291/?state=idle`
(`first`, `empty`, `updates`, `working`, `trouble`, `expired`, `rolledback`,
`selfupdate`).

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

Do not start a development build of the hub with no arguments or with `--setup` on
a machine that has a released hub: the window installs the build over it.

## Not there yet

- The hub's own signing key and Binder's key do not exist. Without a hub key the
  hub does not ask for its feed and does not update itself; without a Binder key
  no Binder release verifies.
- Nothing is published: no hub release, no `hub.json`, no Binder release feed.
- Binder has no mirror address.
- The client has run only against the fake browser and the fake hub. Not tried in
  a real browser: native messaging to a real hub, whether an unpacked extension
  can read a file that appeared in its folder after it was loaded (the folder
  proof and the version on disk depend on it), `chrome.runtime.reload()`.
- No product uses the client yet, and the hub release does not publish its files.
