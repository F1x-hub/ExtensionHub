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
| `tests/Hub.Tests` | `LegacyChecks.cs` (the checks of 1.2.2) and `HubTests.cs` (hub 2) |
| `contracts/movielist-v1` | answers of the released 1.2.2 hub, recorded case by case |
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

Do not start a development build of the hub with no arguments or with `--setup` on
a machine that has a released hub: the window installs the build over it.

## Not there yet

- The hub's own signing key and Binder's key do not exist. Without a hub key the
  hub does not ask for its feed and does not update itself; without a Binder key
  no Binder release verifies.
- Nothing is published: no hub release, no `hub.json`, no Binder release feed.
- Binder has no mirror address.
