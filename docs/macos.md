# Extension Hub on macOS: research and decisions

Written on 1 January 2027 for hub 2.1.1, for the sessions that build the Mac version, before any of it existed; what has been
built since is in the next section, and the sections it changed are corrected. A small probe, `tools/mac-probe/`, has: on GitHub's macOS 27.0.1 (Apple silicon), 26.7.3 (Apple silicon) and
26.7.3 (Intel), in runs [1](https://github.com/F1x-hub/ExtensionHub/actions/runs/53149934000),
[2](https://github.com/F1x-hub/ExtensionHub/actions/runs/53151746598) and
[3](https://github.com/F1x-hub/ExtensionHub/actions/runs/53153792379).

**Those machines do not guard private data.** GitHub switches System Integrity Protection off, and there the probe could read the
folders of Safari and Mail, which a normal Mac refuses. So everything about privacy permissions and App Management is
**still unknown**, although the checks that touch it passed. It is called "not testable on a runner" below.

Every statement about the outside world carries a mark:

- **[M]** confirmed on macOS by the probe; the id after it, such as `window.cmd-c`, is the check.
- **[S]** confirmed by a source, linked. "[S2]" is a second-hand source: a bug report, a blog.
- **[R]** confirmed by running something on the owner's Windows PC.
- **[C]** read in the code of this repository or of the extensions.
- **[A]** an assumption: nobody has seen it yet.

Given by the owner: no Apple Developer Program, MediaPlayer stays out of scope on the Mac, the hub must
update itself, nobody here has a Mac.

## What is built

The platform layer, the core, the approved window, and since 2.2.0 the release: the icon, `tools/release/build-mac.mjs`, the Mac feed and its
signature, the Mac job of `release.yml`, the permanent checks in `mac.yml` and the links of both extensions. The bundle identifier is
`io.github.f1x-hub.extension-hub` and never changes. No release carries the Mac file yet; the whole
way to it was rehearsed on GitHub with a key made for that run, without publishing.

Seen in run [53217000184](https://github.com/F1x-hub/ExtensionHub/actions/runs/53217000184), on macOS 27.0.1, 26.7.3 and 15.8.3 (62 checks each) with
Apple silicon, with the app used as a person uses it, besides the hub tests of both channels (39 groups; 1974 and 1983 checks).:

- install from a marked and translocated download, manifests for Chrome and Edge and calls from both;
- an update started by the extension and confirmed by it, rollback, an updater killed eight times while queued, downloading and replacing;
- a self-update refused by a read-only `~/Applications` and the same one allowed, started by the window and by the extension;
- automatic updates switched off in the window and on in the extension;
- the settings window, as high as each of its pages; both languages and both themes changing in both windows and in the menu bar; the report
  in the clipboard; Close Window, Copy, Check for updates, Zoom and Quit from the menu; a button under the transparent title bar;
  the window coming back as large as it was; a component hidden by the menu, updated while hidden and shown again by the switch;
- the removal: the app in the Trash, no manifests, no leftovers, the extension and what the hub knows about it in place;
- no crash report of the hub during the whole run.

On Intel the hub tests, the install and a call without a browser pass; the browsers of that runner hang before they load the
extension, so everything after that is **not checked on Intel**. The pictures of a run are in its artifacts for 14 days. The alert after the
removal is on none of them: a dialog of the runner itself covers it.

What it taught that the probe had not:

- A hub started by a browser marks its own files with quarantine, section 5.
- A browser drops an unpacked extension that reloads itself when developer mode is off. People who used Load unpacked have it on; a test has to switch it on.
- An updater replaces an extension folder in about a third of a second, so "killed in the middle" needs a test that watches the journal without a pause.
- **The client up to 2.1.1 can miss an update.** In one pass it read the version in its folder first and asked the hub second. When the folder
  was replaced between the two, it saw the old version and a finished operation, stopped following it, and loaded the new files only
  at its next check, up to 6 hours later. This happened in 3 of 8 updates on the runners. Nothing in it is special to a Mac. The client
  2.2.0 reads the folder after every answer (`lookAtFolder` in `client/src/client.ts`), and the run makes six updates in a row without helping.
- **A hub that a browser starts while the hub replaces itself can crash.** .NET reads its parts from the program's file while it starts, and finds
  another file there. Seen once on macOS 26 and then repeated on Windows, where 11 of 20 self-updates under constant calls lost one and the
  person could be asked to install .NET. The replacement now waits for the hubs that run (`WaitForRunningHubs`): none of 20.
- macOS once said "ExtensionHub quit unexpectedly", in a run that stopped the hub with SIGTERM. Since the run uses Quit, and looks for crash
  reports, there was none. Probably the signal was the reason; the report of that run was not kept.

Nothing here says that an ordinary Mac allows it: see section 10.

## Decisions

| Topic | Decision |
|---|---|
| System | macOS 15, 26 and 27. Apple silicon first; Intel as a second file only if a friend has an Intel Mac |
| Shape | One `Extension Hub.app` holding one .NET single-file executable: window, native host and updater, as on Windows |
| Package | A `.zip` with the app, one per processor. No `.dmg`, no `.pkg` |
| Signature | Ad-hoc, over the whole bundle, made by `codesign` on a macOS runner |
| Install | The downloaded app copies itself **byte by byte** to `~/Applications/Extension Hub.app` and registers that copy |
| Hub data | `~/Library/Application Support/ExtensionHub` |
| Extension folders | `~/Extension Hub/Screening`, `~/Extension Hub/Binder`. Not `~/Library`, not Documents |
| Registration | One manifest per installed browser, written straight into its `NativeMessagingHosts` folder, and only when its text has to change |
| Locks | Lock files held with `FileShare.None` (flock), not named mutexes |
| Replacing | `renamex_np(RENAME_SWAP)` for extension folders and for the app; the app is always swapped by a separate copy of itself |
| Refusals | Registration and self-update have a path for "macOS said no" from the first version, section 6 |
| Recovery | The next start of the hub, by an extension or by hand. No LaunchAgent |
| Window | WKWebView from C# through the Objective-C runtime, same page as on Windows. Fallback: Avalonia |
| Windows window | Stays WinForms + WebView2 |
| Release | Same tag and version; new files `ExtensionHub-mac-arm64.zip`, `hub-mac.json`, `hub-mac.json.sig`. `hub.json` and `hub.lock.json` keep their shape |

## Risks, most dangerous first

| # | Risk | Why it is dangerous | Answer | State |
|---|---|---|---|---|
| 1 | macOS 27 guards the data folders of Chrome and Edge. Only the exact `NativeMessagingHosts` subfolders are said to be open | Registration fails with "Operation not permitted", and no extension ever sees the hub. Apple can change the list without a system update | Section 6: each browser separately, no listing of the parent, a clear message, a way to repeat | **Not testable on a runner** |
| 2 | App Management stops an ad-hoc app from replacing itself | The hub stays on its version | Section 6: the old app stays whole, no retries behind the user's back, a way by hand | **Not testable on a runner.** The swap itself works [M] |
| 3 | The friend cannot get past the first launch | Nothing works until they press Open Anyway | Sign the whole bundle, verify the finished zip in CI, ship pictures of the steps | The block is confirmed [M]; the way through needs a person |
| 4 | A program breaks when its own file is replaced | An updater that replaces itself dies in the middle | The worker runs from its own copy of the app | **Confirmed** [M]: crash in 7 of 8 tries |
| 5 | `File.Copy` carries the quarantine mark into the installed copy | The installed app is then a "downloaded" one | Copy by reading and writing bytes | **Confirmed** [M], the answer too |
| 6 | A mistake in the Objective-C calls crashes the process without a .NET exception | A missing window that nobody here can debug | Few calls, exact signatures, the probe's window checks in CI | The base works on all three systems [M] |
| 7 | Windows calls that fail quietly | Wrong folder rules, no version, no error | The table below; every "quiet" row needs a test | Confirmed where the probe looks [M] |
| 8 | The detached updater is stopped or announced as background activity | An update is cut short, or the friend is alarmed | New session, streams on `/dev/null`, short jobs | It survives the browser [M]; notices are not testable on a runner |
| 9 | A Mac file breaks Windows hubs or the locks of the extensions | It would hit everyone who already has the hub | Separate feed; `hub.json`, the lock and `components.json` stay | Release tests here |
| 10 | The links in the extensions download the Windows `.exe` | A friend on a Mac gets a useless file | Choose the link by `chrome.runtime.getPlatformInfo()` | Extension tests |

## 1. Windows dependencies of `src/Hub`

This is how the code looked before `src/Hub/Platform` existed: line numbers and files are those of hub 2.1.1. Everything in the table
is now behind `IPlatform`.

"Compile" is a build error, "throws" is an exception at run time, "quiet" is a wrong result without an error.
.NET behaviour is taken from the `release/10.0` sources
([file system](https://github.com/dotnet/runtime/blob/release/10.0/src/libraries/System.Private.CoreLib/src/System/IO/FileSystem.Unix.cs),
[special folders](https://github.com/dotnet/runtime/tree/release/10.0/src/libraries/System.Private.CoreLib/src/System),
[native layer](https://github.com/dotnet/runtime/blob/release/10.0/src/native/libs/System.Native/pal_io.c)) [S].

| Where | What it does | On macOS | Replacement |
|---|---|---|---|
| `ExtensionHub.csproj:3-12,31,38` | WinExe, `net10.0-windows`, WinForms, `win-x64`, WebView2 | compile | Target `net10.0` and `net10.0-windows`; Windows-only files and packages conditional |
| `Program.cs:9,58,86,98-100` | STA thread, `MessageBox`, `Application.Run`, the windows | compile (all 13 errors of the earlier trial) | `IPlatform`: message, run window |
| `Program.cs:115` | Starts the installed copy | works, but leaves a child of a closing app | `/usr/bin/open` with the app path |
| `Core/Env.cs:60` | `WindowsIdentity` in a field initializer | **throws in every mode**, the probe included, because `Program.Env` is static | `getuid()`; on Windows keep the SID |
| `Core/Env.cs:62-66` | Registry | `Registry.CurrentUser` is `null`, so the next call is a `NullReferenceException`; `OpenBaseKey` throws `PlatformNotSupportedException` [M] | Only behind the Windows platform |
| `Core/Env.cs:11` | `LocalApplicationData` | works: `~/Library/Application Support` | keep |
| `Core/Env.cs:17,23,24` | Programs, Program Files x86, Windows | quiet: empty strings | Absent on the Mac; an empty root must never enter the folder rules |
| `Core/Env.cs:21`, `FolderRules.cs:326-336,382` | Downloads through shell32 | **quiet**: the missing DLL is caught, the Downloads rule disappears | `~/Downloads` |
| `Core/Env.cs:49,58` | `ExtensionHub.exe` in the hub folder | quiet | `~/Applications/Extension Hub.app/Contents/MacOS/ExtensionHub` |
| `Core/Env.cs:75-83`, `ExtensionUpdates.cs:32-46`, `SelfUpdate.cs:313` | Finds a worker by pid and start time | works; macOS reports the kernel's start time | keep |
| `Core/Locks.cs:19,59-60` | Named `Global\` mutexes, abandoned-mutex recovery | works, but on files in a shared temporary folder; owned by a thread | Lock files, see below |
| `Core/Storage.cs:64,87-89` | `MoveFileEx` for every journal and config | **throws** on the first save | `Flush(true)`, then `File.Move(tmp, path, overwrite: true)` |
| `Core/Storage.cs:61`, `SelfUpdate.cs:140`, `ComponentUpdates.cs:265,703,723` (also used by `Install.cs:207`) | `File.Copy` | **quiet**: clones the file with its quarantine mark | Byte copy for anything executable |
| `Core/Storage.cs:134` | `Directory.Move` with retries for busy files | works; open files do not block a rename on macOS | One `renamex_np(RENAME_SWAP)` |
| `Core/Storage.cs:181-195` | Version from the PE resource | **quiet**: empty for a Mac executable | Ask the program itself (`--component-probe`) or read `Info.plist` |
| `Core/FolderRules.cs:53-57` | Root and length rules made for `C:\` | **quiet: refuses every Mac path** as too short a root | Own rules, section 4 |
| `Core/FolderRules.cs:58,319,379` | `subst` drives | throws | Drop |
| `Core/FolderRules.cs:62` | Network drive by drive type | unreliable | `statfs`: refuse anything without `MNT_LOCAL` |
| `Core/FolderRules.cs:75-80`, `ComponentUpdates.cs:805-808` | Refuses links in any ancestor | quiet: refuses everything under `/tmp` and `/var`, which are links | Resolve the path once, then work with the real one; refuse links only inside the folder |
| `Core/FolderRules.cs:294-313,364-375` | Folder identity through a file handle | throws | `stat`: inode, plus the volume UUID. `st_dev` must not be stored: it is not promised to survive a reboot [A] |
| `Core/FolderRules.cs:109-113,246-266` | OneDrive from variables and the registry | throws | iCloud Drive and `~/Library/CloudStorage` |
| `Core/Archives.cs:17-66` | Name rules of Windows | too weak in two places | Add: 255 UTF-8 bytes per name; no two names equal after Unicode normalization. Keep the Windows rules, the archives are shared |
| `Core/Archives.cs:117` | `ExtractToDirectory` | works; Unix modes come from the archive | keep |
| `Core/Feeds.cs:10,192-201` | Asset name and address of the hub | would offer the `.exe` | Platform value: feed name, asset name, address |
| `Engine/ExtensionUpdates.cs:147,782-813` and all `RunOnce` calls, `SelfUpdate.cs:150,187`, `ComponentUpdates.cs:268` | `RunOnce` after a crash | throws | Nothing, section 5 |
| `Engine/ExtensionUpdates.cs:153`, `NativeHost.cs:149,188`, `SelfUpdate.cs:150` | Starts the detached worker | **quiet**: the child keeps the pipes of Chrome and the session of its parent | `posix_spawn` with a new session and `/dev/null`; working code in `tools/mac-probe/Native.cs` |
| `Engine/ExtensionUpdates.cs:428-447` | Moves the old folder away, then the new one in | works, with a moment when the folder is missing | One swap: the folder is never missing |
| `Protocol/V1.cs`, `V2.cs` → `ComponentUpdates.cs:130` | Reads the player's registry entry on `hello`, `check`, `status` | **throws on every MovieList call** | No components on the Mac: an explicit "not supported", before any registry call |
| `Self/Install.cs:7,21-66` | Registers the host in the registry | throws | Section 3 |
| `Self/Install.cs:37-41`, `HubService.cs:37` | "Registered" means registered in **every** browser | quiet: a Mac without Edge would always be "not connected" | Every browser that is installed |
| `Self/Install.cs:8-9,329-354` | Start menu shortcut through `WScript.Shell` | quiet, skipped for an empty folder | Nothing: the app is in `~/Applications` |
| `Self/Install.cs:72-148` | Migration from hub 1.x | not needed | Skip: no 1.x on the Mac |
| `Self/Install.cs:360-406` | Uninstall | throws | Remove manifests, data and the app |
| `Self/SelfUpdate.cs:130-150,206-278`, `ComponentUpdates.cs:697-738` | Protected folder, worker, `File.Replace` of one file | throws; `File.Replace` refuses folders, and an app is a folder | Section 5; folder mode 0700 instead of an ACL |
| `ComponentUpdates.cs:792-803`, `SuiteRuntimeConfiguration.cs:63`, `WindowsServiceInspector.cs`, `ComponentUpdates.cs:418,482,776`, `ComponentWorkCache.cs:15` | The player: ACL, services, installer, pipe | throws | Out of scope, compiled only for Windows |
| `Window/SingleInstance.cs:10-13,28,53` | `Local\` mutex and a named pipe | the pipe becomes a socket in the temporary folder; the path limit is 104 bytes | Lock file and an absolute socket path in the hub's data folder |
| `Window/HubService.cs:125,131-147` | `explorer.exe`, browser path from the registry | throws | `/usr/bin/open <folder>`; `open -a "Google Chrome" chrome://extensions` opens the page [M] `browser.opens-extensions-page`. At the very first start of Chrome it is a tab behind "What's New" |
| `Window/HubWindow.cs` | The whole window, theme, icon, DWM | compile | Section 7 |
| `Hub/hub.js:6` | `window.chrome.webview` | no such object | A small script injected by the window; the page does not change |
| `Hub/hub.js:58,147-150,185`, `hub.css:42` | "Windows", "Ctrl+V", "при входе в Windows", Segoe UI | wrong words | Texts by platform; `system-ui` is already in the list |

**Locks.** `new FileStream(path, OpenOrCreate, ReadWrite, FileShare.None)` takes an exclusive `flock` without
waiting and throws `IOException` when another process holds it [S]. The system drops it when the process dies,
so there is no abandoned state to handle [M] `lock.exclusive-across-processes`. Keep the lock files in the hub's data folder and never delete them:
deleting a held lock file lets a second process lock a new one. Keep today's order, gate first, then products
by id. Every lock must live as long as the stream, so hold the object.

**Durability.** `FileStream.Flush(true)` already asks for `F_FULLFSYNC` and falls back to `fsync` [S]. A rename
over an existing file always leaves one complete version
([rename(2)](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/man/man2/rename.2)) [S].

**Names.** APFS as Macs ship it ignores case and Unicode form [M], so the current case-insensitive comparisons stay
right; on a case-sensitive volume they only refuse too much. For "is this the same folder" use identity, not text.

**Environment.** A host started by Chrome or Finder has no useful `PATH`. Call system tools by full path.

## 2. An unsigned app in practice

Current is macOS 27 (27.3.1), Apple silicon only; macOS 26 is the last one for Intel Macs
([Wikipedia](https://en.wikipedia.org/wiki/MacOS_Golden_Gate)) [S2].
.NET 10 supports macOS 15, 26 and 27 on both processors
([list](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)) [S].

- `dotnet publish` signs the executable ad-hoc by itself, also when it runs on Windows. Checked here: both Mac
  files built on this PC carry a complete ad-hoc signature (flags 0x2) up to the last byte [R], and they run [M] `sign.built-on-windows-runs`.
- That is not enough for an app. The bundle needs a seal over `Info.plist` and the icon, which only
  `codesign --force --sign - "Extension Hub.app"` makes. With a broken seal, readers of
  [this article](https://eclecticlight.co/2024/10/01/living-without-notarization/) report no Open Anyway button, and since macOS 15.1 a
  refusal even for an app without the quarantine mark [S2]. So nothing may write into the bundle after it is signed.
- Do not turn on the hardened runtime: it is for notarization, and .NET needs exceptions from it.
- A browser marks the download with `com.apple.quarantine`, and unzipping passes the mark to the app. Marked
  and not notarized means blocked at the first launch. Control-click → Open no longer helps since macOS 15 [S2].
- A marked app started from Downloads runs from a random read-only path (translocation) until it is moved in
  Finder; Apple gives no supported way to learn the real path
  ([Apple engineer](https://developer.apple.com/forums/thread/724969)) [S]. The probe installed itself correctly from there [M]
  `install.from-approved-download`. So the app must never record the path it runs from. It records only the path of its installed copy.

**What the friend does** ([Apple, 102445](https://support.apple.com/en-us/102445),
[Mac User Guide](https://support.apple.com/guide/mac-help/mh40616/mac)) [S]:

1. Open the downloaded zip, then open Extension Hub. macOS refuses. Press Done, not Move to Trash.
2. System Settings → Privacy & Security, scroll down, Open Anyway next to Extension Hub. The button stays for
   about an hour after the refusal.
3. Confirm with Open Anyway and the Mac password or Touch ID.
4. In the hub's window press Install.

**Why zip.** The app installs itself, so a disk image adds only a step. An unsigned `.pkg` meets the same
refusal and asks for an administrator. A zip with one executable, a plist and an icon has no links or odd
attributes, and the self-update can use the same file. Make it with `ditto -c -k --norsrc --keepParent` and check that it holds
only the app: a stray `__MACOSX` folder would be unpacked by the hub as content [A].

**When Chrome starts a file that is still marked** and was never approved, it ran on all three runners, both from Chrome and from a
script, while the same mark stopped a launch through Finder's route [M] `nm.chrome.quarantined-host`, `first-launch.is-blocked`. My
expectation of a refusal is **refuted for the runner only**: with protection off this says nothing about a normal Mac, where an
Apple engineer describes a [refusal without a dialog](https://developer.apple.com/forums/thread/812323) for a sandboxed app [S]. Rely on neither.
Chrome only ever gets the installed copy, which has no mark.

## 3. Native messaging

From Chromium's source
([launch_context_posix.cc](https://github.com/chromium/chromium/blob/main/chrome/browser/extensions/api/messaging/launch_context_posix.cc),
[chrome_paths.cc](https://github.com/chromium/chromium/blob/main/chrome/common/chrome_paths.cc)) and the
[Chrome](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging) and
[Edge](https://learn.microsoft.com/en-us/microsoft-edge/extensions/developer-guide/native-messaging) documentation [S]:

- Chrome: `~/Library/Application Support/Google/Chrome/NativeMessagingHosts/<host>.json`.
  Edge: `~/Library/Application Support/Microsoft Edge/NativeMessagingHosts/<host>.json`.
- The file is looked up at every call, so **Chrome does not have to restart** [M] `nm.*.call-without-restart`. A call takes 0.13 to 0.9
  seconds, the first one up to 2.6, far below the client's limit of 20.
- `path` must be absolute. An executable inside an `.app` is fine. The working folder is the executable's folder.
- No `--parent-window` on macOS. The first argument is the origin, as the hub expects.
- Chrome gives up responsibility for the host: privacy questions name Extension Hub, not Chrome.
- When the port closes, Chrome ends that one process, not its children [M] `nm.*.job-outlives-browser`.
- A new build at the same path is used from the next call on [M] `nm.chrome.call-after-update`.
- With `--user-data-dir` the manifest is looked up in that folder. This matters for tests only.

**macOS 27 changes the picture.** Its [release notes](https://developer.apple.com/documentation/macos-release-notes/macos-27-release-notes)
say that access to files of other developers' apps may be denied by default [S]. One
[analysis](https://wojciechregula.blog/post/golden-gate-appdata-protection/) lists the guarded folders, Chrome's and
Edge's among them, and their `NativeMessagingHosts` as exempt [S2]. Reports agree:
in one, [a program could not read a file of Chrome's folder and its manifest was never written](https://github.com/openai/codex/issues/45449);
in another, [creating `Google/Chrome` was refused where that folder did not exist](https://github.com/JaceThings/DiaTweaks/issues/546) [S2]. Therefore:

- Find browsers by their app (`/Applications`, `~/Applications`), never by their data folder.
- Skip a browser that is not installed. One refusal must not stop the other browser.
- Write a temporary file and rename it inside `NativeMessagingHosts`.
- If the browser was never opened, its data folder may be missing. Say "open Chrome once, then press Connect".
- At a window start write a manifest that is missing or differs, and leave a correct one alone. Permissions of an ad-hoc app end
  with each update (section 4), while the path in the manifest never changes: a needless write could only lose what works.
- What to do after a refusal is in section 6.

## 4. Folders and permissions

Apps need consent for Desktop, Documents, Downloads, iCloud Drive and network volumes
([Apple Platform Security](https://support.apple.com/guide/security/secddd1d86a6/web)) [S]. An ad-hoc build is a new
identity each time, and Apple says consent cannot be tracked across its versions
([TN3127](https://developer.apple.com/documentation/technotes/tn3127-inside-code-signing-requirements)) [S]: every
hub update would ask again. So the hub must work without any consent at all.

**Default folder: `~/Extension Hub/<name people see>`.** The home folder itself is not on Apple's list [S]
(no dialog seen on a runner, which proves little), it is the first place the Load unpacked dialog can reach, and a person
can find it. `~/Library` is hidden in that dialog. MovieList is shown to people as «Сеанс» / Screening, and the Mac has no
older installations, so its folder is `Screening` from the start. The Mac needs its own value next to `DefaultFolder` in
`Products.cs:58`; the id `movielist`, the host name, the extension id and the archive names stay.

Folder rules for the Mac:

| Refuse | Reason |
|---|---|
| `/`, `/Users`, `~`, `~/Extension Hub` itself | Too wide, as the drive root and profile today |
| Desktop, Documents, Downloads and **everything inside** | Consent is asked again after each update. Stricter than on Windows |
| `~/Library/Mobile Documents`, `~/Library/CloudStorage` | Cloud sync, like OneDrive today |
| Other parts of `~/Library`; `/Library`, `/System`, `/Applications`, `~/Applications` | System and app folders |
| `/Volumes/*` that is not local, or is removable | Consent, and the folder can vanish. `statfs` calls a USB disk fixed, so the volume's own property "internal" decides |
| Inside any `.app`, or a folder with `.git` | As today for repositories |

Compare resolved real paths, so `/tmp` and `/private/tmp` are one folder.

## 5. Install and self-update

**Install** (the button of a window that runs from elsewhere): copy the bundle byte by byte into a work folder in the hub's
data, check `codesign --verify --strict` and that no quarantine mark exists, run its probe, move it into
`~/Applications` or swap it with what is there, start it with `/usr/bin/open`, quit. The home folder is one volume, so no
hidden neighbour in `~/Applications` is needed. A newer installed hub that works is left alone.

**Update:**

1. The hub copies its own bundle into `…/ExtensionHub/selfupdate/<operation>/worker.app` and starts that copy detached.
2. The worker downloads the zip, checks the signed feed, hash and size, unpacks it beside itself and takes the
   quarantine mark off. **A hub that a browser started marks every file it writes**, and so does the worker it
   starts [M] (run [53172134385](https://github.com/F1x-hub/ExtensionHub/actions/runs/53172134385)): without that step the new app was refused as quarantined, and macOS could refuse the worker too. A worker that the window
   started writes no marks [M] `quarantine.http-download-has-none`, which is why the probe did not see it. The mark goes only
   after the signed feed has vouched for the bytes.
3. It checks the seal, runs the probe answer, asks the window to quit, swaps the two bundles.
4. It probes the installed app again. On failure it swaps back. On success the old bundle stays in the work folder until the
   next clean-up, and the window opens through `/usr/bin/open`. After a refusal the window opens too, if it was open: it tells what to allow.

Why a separate worker: .NET reads the single file by path, so after a replacement the next library it needs is missing or wrong. A
process that swapped its own app crashed on the first code it had not used yet; macOS then shows "quit unexpectedly" [M]
`update.app-swaps-itself`. Once, on macOS 27, it survived: do not take that as permission. A worker in its own copy replaced the app and
brought the old one back on all three systems [M] `update.worker-replaces-app`, `update.worker-rolls-back`.
The same can hit a host that Chrome started just before the swap: it may fail once, and the next call gets the new version. Keep host
calls short. (The Windows hub replaces its file while hosts may run too, so it has the same small window.)

**Gatekeeper after an update.** The new app has no quarantine mark and opened without a question [M] `update.replaced-app-starts`.

**App Management.** macOS lets an app change a bundle of the same Team ID
([Apple](https://developer.apple.com/documentation/bundleresources/information-property-list/nsupdatesecuritypolicy)) [S].
An ad-hoc app has no Team ID, and no source says what happens when it replaces itself. The runners did not object, but they
guard nothing. Build section 6 with the updater, not after it.

**After a crash or power loss.** With one atomic swap both the app and the extension folder are always whole, so
nothing must run at login. The journal is finished by the next start of the hub, and the extensions call it on their own.
This is why there is no LaunchAgent: macOS announces new background items, and a plist with a quarantine mark is not
loaded at all since macOS 27 (release notes above) [S]. One would work if the design ever needs it [M] `agent.*`.

**Detached work.** Apple tells apps to end their processes when they quit, and macOS may notify about those that stay
([Apple](https://developer.apple.com/documentation/appkit/managing-ongoing-background-processes-in-your-mac)) [S]. Keep the
window open while it started an update. Work started by an extension takes seconds and ends; whether macOS says
anything about it is [A] and needs eyes.

## 6. When a real Mac refuses

Nobody knows yet whether these refusals happen. The hub has to live with them from its first version. .NET reports both
error numbers macOS may use, EPERM and EACCES, as `UnauthorizedAccessException`; the swap in `Native.cs` gives the number itself.

**Registration.** The result is kept per browser:

| Result | How it is seen | What the hub does |
|---|---|---|
| done | the manifest is written | nothing |
| no browser | no app in `/Applications` or `~/Applications` | skips it, not an error |
| missing | no manifest, or another text in it | writes it at the next Connect |
| never opened | the browser's folder is missing and cannot be made | asks to open the browser once, then Connect |
| refused | EPERM or EACCES | the text with the setting, then Connect |

- The installation still succeeds. The row says "the browser cannot reach the hub" and its button repeats the attempt
  (`note.unregistered@mac` in the design already has the words).
- A manifest that cannot be read is "unknown", not "missing". A call that arrived from the extension proves that the registration works,
  so an unreadable manifest then counts as registered. A manifest that is certainly absent does not: somebody removed it since.
- The setting may take effect only after the app is opened again [A], so Connect should also offer to reopen the hub.
- A last resort, **not** to be built now: the folder for all users, `/Library/Google/Chrome/NativeMessagingHosts`, which Chrome documents [S]. It
  needs an administrator's password.

**Self-update.**

1. The swap is one call, so after a refusal the old app is whole and keeps serving the extensions. Updates of the extensions go on.
2. The result is `HUB_REPLACE_DENIED`, stored with the version. The hub does **not** try this version again by itself: the client asks every 6
   hours, and each attempt may show a system notice. Only the button tries again.
3. The downloaded and verified app is kept. Besides "Try again" the window needs "Show in Finder": the person drags it into
   `~/Applications` and agrees to replace; the hub quits first, because Finder does not replace a running app. The path stays the same, so the registration survives.
4. An extension that needs a newer hub already gets `HUB_TOO_OLD`; it must not count as a failure of the extension.
5. If a friend's Mac shows that refusal is the normal case, change the shape instead of asking each time: a small launcher in
   `~/Applications` that never changes, with the versions in the hub's data folder. So keep "where the installed app is" and "which file runs" apart in the code.
6. Removing the hub may be refused in the same way. Then show the app in Finder and ask to move it to the Trash.

**What one friend should try, in this order.** They need a build that can install, register and update itself; the full
window is not necessary. Every unexpected dialog: a picture of it.

1. Download the zip with Chrome, unpack it in Finder, open the app. What does macOS say? Is Open Anyway in System Settings?
2. Press Install. Is the app in the Applications folder of the home folder? Did macOS ask for anything?
3. Does the window say that Chrome is connected? If not, allow it in Privacy & Security, press Connect, and note whether the hub had to be reopened.
   With a browser that is installed but was never opened: what does the window say, and does Connect work after opening it?
4. Install an extension, load it with Load unpacked. Does the extension see the hub?
5. Update the hub to the next test version. Did macOS object or show a notice? Does the extension still see the hub?
6. Restart the Mac, open Chrome. Does everything still work? Are there notices about background items?

## 7. The window

| | Objective-C runtime from C# | Photino | Avalonia | Swift shell |
|---|---|---|---|---|
| State on 1 Jan 2027 | Part of the system and .NET | 4.0 of January 2025; [5.0 alpha](https://github.com/tryphotino/photino.Native/releases) three days old [S] | [12.2.2](https://github.com/AvaloniaUI/Avalonia/releases), active; [WebView](https://github.com/AvaloniaUI/Avalonia.Controls.WebView/releases) 12.1.2, free since 12 [S] | Part of Xcode |
| Adds to the app | nothing | about 1 MB | about 10 MB packed: Skia and native parts | a second program and a protocol between them |
| Messages both ways, own scheme | yes [M] | yes | messages yes; own scheme not confirmed | yes |
| Menu with Cmd+C, V, Q, W | yes [M] | its own; no Cmd+W or Undo found in [its source](https://github.com/tryphotino/photino.Native/blob/master/Photino.Native/Photino.Mac.mm) | yes | yes |
| Folder dialog, dark mode | yes [M] | yes | yes | yes |
| Title bar merged with the page | yes | not found | yes | yes |
| Build without a Mac | yes [R] | yes | yes | **no** |
| Main danger | crash on a wrong signature | timing of a major version | a second UI framework around one web page | every change needs a runner |

**Built with the Objective-C runtime**, `src/Hub/Platform/Mac/MacWindow.cs` and `MacMenu.cs`. The window is one web page, a folder dialog, a clipboard and a menu.
`tools/mac-probe/MacWindow.cs` is a working base, 355 lines: on all three systems it opened,
loaded the present hub page unchanged, passed messages both ways, obeyed Cmd+C, V, Q and W, followed the dark theme and returned a
folder from the system dialog [M] `window.*`. **Confirmed**; Avalonia stays a plan for the case that something unforeseen appears.

The same shell for Windows makes no sense: WinForms and WebView2 work there, and everything worth sharing (the page,
the actions in `HubService.cs`) does not depend on the shell.

What the implementer needs to know:

- The page keeps `window.chrome.webview`. A user script gives WKWebView that object.
- Serve the page through `WKURLSchemeHandler` from embedded resources with today's Content-Security-Policy.
- All AppKit calls belong on the main thread; results of background work return through `performSelectorOnMainThread`.
- No exception may leave a callback. Catch and log inside each one.
- WKWebView covers the merged title bar, so the page header must ask the host to drag the window
  (`performWindowDragWithEvent:`), and its left side must leave room for the three buttons.
- Cmd+C, V, X, A, Z work only when an Edit menu owns them.
- On the macOS 27 runner a screenshot leaves out every WebKit page, Safari's too [M] `control.safari`; it is a
  [known fault of the image](https://github.com/actions/runner-images/issues/15565) [S2]. In CI take the picture with `takeSnapshotWithConfiguration`, as the probe does.
- Closing the main window quits, as on Windows, and closes the settings window with it. A second start reaches the first through the socket.

### The approved design

[docs/design/README.md](design/README.md) fits this document. What the host has to learn for a Mac (its items 5, 9 and 10) means here:

- `needsInstall` is true when the running bundle is not `~/Applications/Extension Hub.app`. A translocated app gives a random path, so compare the real path, not the name.
- `installHub` is the install of section 5. It ends with `/usr/bin/open` and the exit of the downloaded app.
- `HUB_REPLACE_DENIED` and `FOLDER_CONSENT` are the refusals of sections 6 and 4.
- The choice "update automatically" (item 9) does not lift the rule that a refused version waits for the button.

Where the two differ, and what was built:

| Design | Here | Built |
|---|---|---|
| Item 11: `DefaultFolder` stays and the new name never reaches the disk | On a Mac the folder is `Screening` | The design on Windows, this document on a Mac. `install.former` must then not appear on a Mac, or only for a folder that is really called MovieList |
| The Edit menu has Copy and Select All only | The whole standard menu | This document: the folder dialog of the hub has a field for a path (⇧⌘G), and whether paste works there without our menu is not known |
| `HUB_REPLACE_DENIED` names the setting only | There is also a way by hand | This document: add the button "Show in Finder" and a sentence |
| Removal moves the hub to the Trash | macOS may refuse, and a running app must not lose its files | It is the last step and runs from the worker copy; after a refusal Finder shows the app |
| No text for a removable drive | Refused, section 4 | A new sentence; `FOLDER_PROTECTED` would give a wrong reason |
| Settings are a second window | The probe had one window | The design: two windows in one process, closing the main one closes both |

## 8. Releases

**Files.** Add to each release: `ExtensionHub-mac-arm64.zip`, if needed `ExtensionHub-mac-x64.zip`, `hub-mac.json`,
`hub-mac.json.sig`. The feed has the fields of `hub.json` plus `platform: "macos"` and one entry per processor.

**Why this breaks nothing** [C]: hubs 2.x read only `hub.json` and demand `ExtensionHubSetup.exe` in it
(`Feeds.cs:192-201`); hubs 1.x read only MovieList's `components.json`, where an unknown entry makes the whole catalog
invalid (`ComponentCatalog.cs:63`), so **nothing about the Mac goes there**. The lock is checked for exactly five files
in this repository, and both extensions compare it byte for byte. The Mac file is not in the lock.

**The renamed repository.** `F1x-hub/MovieListExtension` is now `F1x-hub/Screening`; GitHub redirects the old address [R].
The signed feed of 1.8.5 still names the old one, and it has to: a hub compares the archive's address with the old one
character by character (`Feeds.cs:26,35-39`, `ComponentCatalog.cs:17,64`) [C]. Two consequences:

- **Never create a new repository named `MovieListExtension`.** It would take over the address and end the redirect, and
  with it the updates of every installed hub.
- The cheapest choice is to leave the feed as it is: the redirect has no end date. If the new address is wanted anyway:

1. A hub release that knows two repositories for MovieList: an archive address is valid under either prefix, with the same
   version and file name; the feed is asked at the new address first and at the old one second. `ComponentCatalog` gets the
   same pair. The signature check does not change, so the second address adds no trust.
2. Both extensions take the new lock, as after every hub release. The feeds still name the old address.
3. When the hubs in use are new enough, an extension release whose feed names the new address, with `minUpdaterVersion` set
   to the hub of step 1. Do not expect that field to explain the problem to older hubs: they check the address first
   (`Feeds.cs:31-60`) and report a damaged feed instead of "the hub is too old". They still update themselves, because
   `hub.json` lives in this repository.
4. `components.json` keeps the old address for as long as a hub 1.x may exist: it is the only way such a hub updates itself.

The reverse order, the extension first, stops the extension's updates in every installed hub. The Mac hub has no past, so it should
accept both addresses from its first version. The release workflow sends its `repository_dispatch` to the new name.

**What changes in the tooling:** `tools/release/lib.mjs:13` lists exactly nine files and refuses others; `make-feed`,
`sign`, `verify-release`, `release.yml` and its feed hash pass between jobs must learn the new ones. The Mac hub must check
`platform`, so a feed of one system can never be taken for the other. The same key `hub-1` is enough.

**Order matters.** Extensions open `releases/latest/download/…`, so from the first Mac release on, every release must
carry the Mac files. A release without them breaks the Mac link and self-update.

**One file or two.** .NET single files are specific to one processor
([Microsoft](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)) [S], and a pair glued with `lipo`
[failed on part of the launches](https://github.com/dotnet/runtime/issues/69010) [S2]. Two zips, and the extension picks by
`getPlatformInfo().arch`. The Intel file is no substitute for both: on
Apple silicon it needs Rosetta, which macOS 27 is the last to offer in full [S2]. Size here: 36 MB for arm64, 39 MB for
Intel [R].

**Where it is built.** The executable can come from Windows [R]. The seal, the icon and the zip need macOS, and so do the
tests, so the whole Mac build goes into one job on `macos-26`, before the signing job. Signing of the feed stays where it is.

## 9. Client and extensions

- `client/src` has no Windows assumption [C]. It recognises a missing host by Chrome's text "host not found"
  (`bridge.ts:46`), which comes from shared Chromium code. A call waits 20 seconds (`bridge.ts:7`), and the first start
  of a new build fits: 0.2 to 2.6 seconds on the runners [M].
- **MovieList:** `src/shared/services/HubUpdateView.js:9` links the `.exe`; `:83` shows the full-page prompt only on
  Windows; `src/shared/i18n/locales.js:295,2027,2028,5091,6823,6824` name `ExtensionHubSetup.exe`; the player texts and
  `src/pages/settings/MediaPlayerPane.js` must be hidden on the Mac; `src/pages/downloads/downloads.js:994` reads a drive
  letter and falls back cleanly.
- **Binder:** `src/lib/hub-config.ts:38` links the `.exe`, used in `src/settings/UpdatesField.tsx:138`;
  `src/lib/update-view.ts:61` says "Windows".
- The release scripts of both stay as they are: they read the lock and `MovieListSetup.exe`, and neither changes.
- Neither repository has names that differ only in case, and neither has names outside ASCII [C].

## 10. What a GitHub runner can prove

Labels: `xcode-27` is macOS 27.0.1, `macos-26` is 26.7.3, `macos-26-intel` is the same on Intel
([images](https://github.com/actions/runner-images)) [S]. They have Chrome 159, Chrome for Testing, Edge and .NET 10.

| A runner can show | Only a friend's Mac can show |
|---|---|
| The mechanics: install, registration, calls from Chrome and Edge, swap, rollback, update with a test feed | Whether macOS **allows** them: app data protection and App Management |
| The window: keyboard, folder dialog, dark mode, the drawn page | How it feels: dragging, several screens, trackpad |
| That a marked app is blocked, and the words | The way through System Settings with Open Anyway |
| Behaviour of the system calls | Background notices, a restart, weeks of use, a macOS update |

What to know before relying on a green run:

- SIP is off and the guarded folders are open [M] `guard.full-disk-access`. A green registration or self-update means "the code is right", not "a Mac allows it".
- Chrome and Edge are preinstalled with a quarantine mark and wait in a dialog; the probe removes the mark from them.
- Branded Chrome ignores `--load-extension`; the probe uses `Extensions.loadUnpacked` over the debugging pipe.
- On the Intel runner Chrome for Testing hung by itself in every run, with no host process alive; Chrome and Edge passed there in runs 2 and 3. Test with those two.
- Screenshots on macOS 27 miss WebKit pages, section 7. Apple silicon runners are sometimes not available: one job of run 3 never started.
- The image has macOS 27.0.1, people have 27.3.1, and Apple can change the list of guarded folders in between.

**What cannot be promised without a real Mac:** the first launch by a person, registration on macOS 27, replacing an ad-hoc app, and the
wording and number of notices.

## The probe

`tools/mac-probe/` is a small program, an empty extension and a script. It shares no name or folder with the hub.
Each check prints `PASS`, `FAIL` or `INFO`, an id and what was seen; screenshots and `results.json` become artifacts of the run.
It ran on pushes to the branch `mac-probe`; that branch now holds the workflow of `tools/mac-test` instead. No secrets, no publishing; the log is public.

| Question | Answer | Seen in |
|---|---|---|
| A file built on Windows runs; the ad-hoc seal of the bundle is valid; the identity is the build | confirmed | all runs |
| Install from a translocated download, without the mark in the copy | confirmed | runs 2, 3 |
| A new app opens without a question after the swap; the worker can go back | confirmed | runs 2, 3 |
| An app can swap itself and go on | **refuted**: crashed in 7 of 8 tries | all runs |
| Locks, durable save, swap, folder identity, byte copy, executable bit | confirmed | all runs |
| Registration without a browser restart, in Chrome and Edge | confirmed | all runs; Intel Edge in 2, 3 |
| A detached job survives the browser | confirmed in Chrome and Edge | runs 2, 3 |
| Chrome's start of a marked host is refused | **refuted on a runner**, unknown on a normal Mac | all runs on Apple silicon; 2, 3 on Intel |
| The window from C#, with the hub's page | confirmed | runs 2, 3 |
| A marked app is blocked: "Not Opened", buttons Move to Trash and Done | confirmed | all runs |
| macOS 27 allows the registration | **not testable on a runner** | |
| macOS allows an ad-hoc app to replace itself | **not testable on a runner** | |
| The home folder needs no permission | **not testable on a runner** | |
| Open Anyway, background notices, a restart | **not testable on a runner** | |

Run 2 is complete: 169 checks passed on the three systems and 2 failed, both Chrome for Testing on Intel. Run 3 repeated it on macOS 27 and on Intel,
with the same kind of failure; its macOS 26 job on Apple silicon got no machine. Another run would not change a decision.

## Checklist for the implementers

First of all:

- [x] Build the thinnest app that installs, registers and replaces itself: `tools/mac-test/kit.mjs`.
- [ ] Give it to one friend with the list of section 6. Only refusal as the normal case of self-update would change the shape, by adding the launcher.

Platform layer and Mac core:

- [x] Put the Windows calls of section 1 behind one interface. Windows behaviour and its tests stay the same.
- [x] Remove `WindowsIdentity` from the field initializer first: nothing starts on a Mac before that.
- [x] Lock files, durable save, swap, folder identity, detached start. Take the calls from `Native.cs`.
- [x] Byte copy for executables, with a test that the result has no quarantine mark.
- [x] Folder rules of section 4, with tests for `/tmp`, iCloud, Desktop and a short path such as `/Users/a/x`.
- [x] Archive rules: UTF-8 length and Unicode form.
- [x] Components answer "not supported" on the Mac without touching the registry.
- [x] Manifests per browser with separate results, section 6. "Registered" means every installed browser.
- [x] Self-update with its refusal path, section 6. Test the refusal by making the app's parent folder read-only.
- [x] Run the hub's tests on a macOS runner.

Window:

- [x] `MacWindow.cs` as the base, every action of `HubService.cs`, texts by platform, drag area, room for the buttons.
- [x] The settings window; closing the main one closes both.
- [x] Window checks in `tools/mac-test/run.mjs`, with pages drawn by `takeSnapshot` kept as an artifact. `mac.yml` runs them.

Packaging, CI, extensions:

- [x] `Info.plist`: identifier (permanent, choose once), version, `LSMinimumSystemVersion` 15.0, icon.
- [x] Mac job: publish, bundle, `codesign`, `ditto`; then unzip the result and verify that copy.
- [x] Mac feed in the signing and verification scripts, tests for both feeds, `hub.json` byte-compatible.
- [x] Update from a test version to the next one in CI; a hub that does not answer is taken back (`MacReplaceHub` in the hub tests).
- [x] Test channel for the Mac with its own name, folders and hosts.
- [x] Links and texts in both extensions. They go out with the releases that follow the hub.
- [x] Instruction with pictures for the first launch, in the repository of Screening. The two windows of macOS itself are described in words: nobody here has a Mac.
- [ ] One friend tries it.

## Still open

| Question | State | How it closes |
|---|---|---|
| Does registration work on macOS 27.3, and in a browser that was never opened? | not testable on a runner | A friend's Mac, steps 3 and 4 of section 6 |
| May an ad-hoc app replace its own bundle on macOS 26 and 27? | not testable on a runner | A friend's Mac, step 5 |
| Does the registration survive an update of the hub, which is a new identity for macOS? | not testable on a runner | A friend's Mac, step 5 |
| Does the home folder really cause no question? | not testable on a runner | A friend's Mac, step 4 |
| Does macOS announce the detached updater? | not testable on a runner | A friend's Mac, steps 5 and 6 |
| What happens when Chrome starts a marked file on a normal Mac? | seen only on a runner: it ran | Nothing depends on it |
| Is the device number of a volume stable across a restart? | not tested | Compare the inode and the volume UUID |
| Does any friend have an Intel Mac? | | The owner |
