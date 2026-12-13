# movielist-v1 contract fixtures

What MovieList Hub 1.2.2 answers over native messaging, recorded from the released
executable. MovieList clients that are already installed speak this protocol and are
never updated in step with the hub, so every later hub has to keep these answers for
the `com.movielist.updater` host.

119 cases in ten files:

| File | Cases | What it covers |
| --- | --- | --- |
| `process.json` | 10 | caller origin, framing, exit codes, `--component-probe` |
| `request.json` | 6 | `protocolVersion`, `extensionId`, unknown action |
| `status.json` | 30 | every state of the extension journal and of the component journal |
| `confirm.json` | 11 | |
| `abandon.json` | 7 | |
| `dismiss-component.json` | 8 | |
| `validate-component-catalog.json` | 7 | |
| `apply-component.json` | 11 | every answer short of starting a worker |
| `apply.json` | 22 | every answer short of starting an executor |
| `mutex-busy.json` | 7 | answers while another hub process holds the apply mutex |

`inputs/` holds what the cases need: the MovieList extension id and manifest key
(`movielist.json`), a real signed component catalog (`components.json` and its
signature, the catalog of MovieList 1.5.15, which offers updater 1.2.2) and real
signed release metadata (`update.json` and `update.json.sig` of MovieList 1.6.1).
The `signed-*` cases of `apply.json` send that release to a folder that already holds
1.6.1 or newer, so nothing is installed.
`machine-fields.json` lists the fields of the Suite inventory, see below.

## A case

```json
{
  "name": "awaiting-confirmation",
  "about": "The normal confirmation: ...",
  "setup": { "install": {}, "extensionFolder": true, "manifest": {}, "journal": {}, "files": {} },
  "args": ["<ORIGIN>/", "--parent-window=0"],
  "requests": [{ "protocolVersion": 1, "extensionId": "<EXTENSION_ID>", "action": "confirm" }],
  "exitCode": 0,
  "stderr": "",
  "responses": [{ "success": true, "status": "succeeded", "version": "1.6.2" }],
  "after": { "journal": {}, "dataFiles": [], "extensionManifest": {}, "updaterFolder": [] }
}
```

`setup` is the state before the hub starts: `install.json`, the extension folder and
its manifest, `operation.json` (`journal`), `components/operation.json`
(`componentJournal`), extra files, `readOnly` for files that get the read-only
attribute, and `holdMutex` when another process holds the apply mutex. `after` is the state when the hub has exited: both journals, the files
in the data root, the manifest in the extension folder and what is left in
`.movielist-updater` next to it.

Placeholders:

| Placeholder | Meaning |
| --- | --- |
| `<EXT>` | the connected extension folder |
| `<EXT_PARENT>` | its parent; recovery and staging live in `<EXT_PARENT>\.movielist-updater` |
| `<DATA>` | the hub data root, `%LOCALAPPDATA%\MovieListExtensionUpdater` |
| `<EXTENSION_ID>`, `<ORIGIN>`, `<KEY>` | the MovieList identity from `inputs/movielist.json` |
| `{"$now": n}` | a timestamp `n` seconds from the moment the case runs |
| `"<now>"` | a timestamp the hub wrote during the case |
| `{"$pid": "live"}` | the id of a running process |
| `{"$file": "inputs/..."}` | the text of that file; `$append` adds text, `$trim` removes outer whitespace |
| `"<machine>"` | `components.mediaPlayerSuite` in a `status` answer |

`volatile` names fields whose text comes from the .NET runtime (the `error` of
`HOST_REQUEST_FAILED`). Only `errorCode` is part of the contract there.

`updaterVersion` and `components.updater.version` are `1.2.2` in every `status`
answer because that is the recorded hub. A later hub reports its own version; see
"A hub 2 and later" below for what else may differ.

## What status does

`status` is not read-only, and the fixtures record its side effects in `after`:

- an update that waited for confirmation longer than 24 hours becomes `failed` with
  `CONFIRMATION_EXPIRED`;
- an update without progress for 15 minutes whose executor is gone is rolled back
  (`RECOVERED_AFTER_INTERRUPTION`), or moved to `awaiting_confirmation` when the new
  version is already on disk;
- a `recovery_required` journal is treated the same way, so with the extension
  folder in place `status` closes it as `failed`;
- cleanup of a finished update is retried, and `operation-<guid>.json` inputs of
  other operations are deleted;
- a component journal that stopped long ago without its worker becomes
  `recovery_required`.

None of this happens while another hub process holds the apply mutex
(`mutex-busy.json`): `status` then shows the journal as it is, and `confirm`,
`abandon`, `dismiss_component` and `apply_component` answer `UPDATE_IN_PROGRESS`.

## Not recorded

The hub data root follows `%LOCALAPPDATA%`, the registry does not. Cases that would
write `HKCU\...\RunOnce`, start an executor or a worker, or download a release are
left out:

- a successful `apply` and a successful `apply_component`, including `apply` to a
  folder whose manifest is missing or unreadable (the hub cannot tell the installed
  version and starts the update);
- `status` for a `replacing` or `recovery_required` journal whose extension folder is
  missing (the hub registers a recovery at logon);
- `status` for a stale component journal that still has its `worker.exe` (the hub
  restarts the worker);
- `apply_component` for `mediaPlayerSuite` with a valid catalog, and the Suite
  inventory itself: both depend on the Suite installed on the machine.
  `components.mediaPlayerSuite` is recorded as `"<machine>"`, its field names and
  types are in `machine-fields.json`;
- the hub window (`--setup` or no arguments), `--execute`, `--recover` and
  `--component-worker`.

Every `status` reads the Suite inventory (HKLM, the Suite service, its broker, its
ready endpoint); nothing is written there. Two cases also ask the broker about their
own operation (`status/component-suite-recovery-required-stale` and
`dismiss-component/suite-recovery-required`). The broker cannot know the operation id
of the case, so the answer is the same with and without a Suite.

## Recording and checking

```
node tools/record-v1.mjs --exe <MovieListUpdater.exe> --work <empty temp folder>
node tools/record-v1.mjs --exe <hub exe> --work <empty temp folder> --check
```

The first form rewrites the fixtures and is only for a released MovieList Hub 1.2.2.
The second writes nothing: it runs the same cases against any hub executable and
lists every case whose answer or `after` state differs. The executable has to be a
single file (the `dotnet publish` output).

## A hub 2 and later

The fixtures stay those of 1.2.2 and are never re-recorded from a newer hub. When
the checked executable reports version 2.0.0 or later, `--check` allows it two
kinds of difference.

Everywhere, without a list:

- `updaterVersion`, `hubVersion`, `components.updater.version` and the `version` of
  the `--component-probe` answer are the hub's own version;
- the probe answer has no `hubId`;
- every journal has a backup copy next to it (`operation.json.bak`).

Case by case, in `hub2-differences.json`: each entry names a case, says why a hub 2
answers differently (`why`, a sentence a reader can judge) and holds the answer a
hub 2 gives (`hub2`: any of `exitCode`, `stderr`, `responses`, `after`). The check
compares such a case with the recorded answer overlaid by `hub2`. Seven cases are
listed:

- an origin in another letter case is refused instead of being accepted;
- `protocolVersion: 2` gets a v2 answer (two cases);
- an update whose confirmation expired, or was abandoned, keeps the copy of the
  previous version for a rollback, so the journal names it (two cases);
- a leftover journal of an `updater` component update is closed, because the hub
  no longer updates itself through that journal (two cases).

A released client never sends the first three. In the next two the answer it reads
is the same and only the journal differs. In the last two it reads `succeeded`
instead of `recovery_required` for a hub update that had in fact finished.

```
node tools/record-v1.mjs --exe <hub 2 exe> --work <empty temp folder> --check --accept-differences
```

rewrites the `hub2` answers of the cases already listed, and of no other case. A
new difference is added by hand, with its reason, before that command will accept
it. The check also reports `STALE` for a listed case that answers like 1.2.2 again
and `UNKNOWN` for a listed case that does not exist.

The tool runs the hub with `USERPROFILE`, `LOCALAPPDATA` and `APPDATA` pointed into
the work folder, so the data root, the journals and the extension folder are
temporary. The cases live in `tools/v1-cases.mjs`; the rules for adding one are at
the top of that file.
