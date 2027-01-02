# The Extension Hub window: design

The design of the hub window, one page for Windows and macOS. The owner approved it
on 1 January 2027, and it is built: `src/Hub/Hub`. This folder keeps what was approved;
where the window differs is in "As built".

- `mockup.html` is the clickable mockup in one file. Open it with a double
  click; it needs no server and no network.
- `mockup/` holds its sources. `texts.js`, `icons.js`, `hub.css` and `hub.js`
  are the page as it was approved; the hub has its own, which went on from there.
  `index.html`, `stage.*` and `states.js` are the desk around it (window frames,
  the macOS menu bar, the switcher, a pretend host). `tools/window-preview.mjs`
  shows the hub's page with the same pretend host.
- `node docs/design/mockup/bundle.mjs` makes `mockup.html` again and rewrites the
  table of texts below from the hub's `texts.js`. Run it after a change of either.

The address keeps the switcher's choices: `?os=mac&lang=en&theme=dark&state=trouble`,
plus `view=settings&tab=updates`, `bare=1` (no switcher), `frozen=1` (nothing moves
by itself), `w=440&h=420`.

What the mockup cannot show: on a Mac the text is in San Francisco and the
traffic lights, the menu bar and lists of choices are drawn by the system; here
they are imitated. It was looked at in Chrome on Windows, not in WKWebView or
WebView2.

## The idea

The window answers one question: is everything in order, or is something needed
from me? The answer is a sentence at the top. Below it every component is one
row with its version, its state and at most one action. Everything else waits
inside the row.

Compared with the window of hubs 2.0 and 2.1:

| Before | Here | Why |
| --- | --- | --- |
| Product name at the top, state found by reading every card | The state is the heading | One glance is enough |
| A card shows its path and two folder buttons all the time | The path is in the details, the actions in the row's menu | They are needed once a year and took most of the height |
| The player is a part of the extension's card | The player is a component of its own | It has its own version, state and failures, and can be hidden by itself |
| Several blue buttons, up to four | One blue button: "Update all", or the action of the worst row | It is clear what to press |
| "Install" starts at once from an unfolded card | "Install" asks for the place first | The choice of folder is seen before the download |
| Rolling back starts at once | A question says what it does | The removed version will not install by itself again |
| Codes such as `RECOVERED_AFTER_INTERRUPTION` under "could not install" | Every code a user can meet has a sentence; codes of broken requests keep a general one with the code | After a successful restore the old window reported a failure |
| 980 × 760, at least 720 × 540 | 680 × 560, at least 440 × 420 | Four rows need no more |

## Structure

```
Main view
  Head        state, last check · Update all · Check · Settings (Windows)
  Messages    only those about the whole window
  Rows        Screening, Media Player (Windows), Binder, in the user's order
  Hidden      one line, unfolds into the same rows
  Hub row     always last, cannot be hidden
Settings
  General     language, theme, browser
  Components  visibility, order
  Folders     path, open, copy, change
  Updates     automatic updates, check now
  About       version, report, logs, releases, removal
```

### The heading

The first that applies: the hub is updating itself; something is being installed
or updated; N components need attention; nothing is installed yet; no connection;
a step is left in the browser; N updates; everything is up to date. Hidden
components count here as well.

### A row

One state at a time, the most urgent first. All of them are in the details.

| Order | State | Tone | Action |
| --- | --- | --- | --- |
| | queued, downloading, replacing | busy | none |
| 1 | update interrupted, two folders on the disk | bad | the row opens by itself with both choices |
| 2 | update interrupted | bad | Restore |
| 3 | the folder has no extension | bad | Reinstall |
| 4 | the browser cannot reach the hub | bad | Connect |
| 5 | the new version needs a newer hub | warning | Update hub |
| 6 | could not install | bad | Try again |
| 7 | the new version never started in the browser | warning | Open extensions |
| 8 | waiting for a restart in the browser | info | Open extensions |
| 9 | not loaded into the browser yet | info | Show how; opens by itself after an install. Right after the first install this stands in place of 8: there is nothing to restart |
| 10 | rolled back | quiet | Update |
| 11 | update available | info | Update |
| 12 | updates not checked | quiet | none |
| 13 | up to date | ok | none |

`describe()` in `hub.js` is this table. The player and the hub have their own
short lists there. Progress in percent exists only for the player: the host does
not report bytes for extensions, so their bar only moves.

"Update all" goes one by one in the page: the next starts when nothing runs. The
hub goes last, because replacing it closes the window, or first when an extension
waits for a newer hub. A component with a failure is not in the queue; its row has
"Try again". Closing the window stops the queue, not the update that runs.

## Two systems

The same elements in the same order. The differences are in `hub.css` under "as on
Windows 11" and "as on macOS", and in a few lines of `hub.js` marked with `mac`.

| | Windows 11 | macOS |
| --- | --- | --- |
| Title bar | the system's, tinted with the page colour; the heading below it | traffic lights over the page's toolbar: name, state under it |
| Rows | separate cards, chevron on the right | one grouped box with hairlines, disclosure on the left |
| Settings | a page in the same window, back arrow, sections on the left | a separate window, ⌘, and the app menu, sections as toolbar tabs |
| Button to settings | a gear in the head | none: Apple asks not to put it in the toolbar |
| Dialogs | action first, both buttons of equal width | action last; questions are narrow, with the app's icon |
| Menus | icons, 32 px items | no icons, 24 px items, the chosen one in the accent colour |
| Size of text and controls | 14 px, 32 px | 13 px, 26 px |
| Focus | a 2 px line in the text colour | a 3 px ring in the accent colour |
| Words | Параметры, Открыть папку | Настройки, Показать в Finder |
| Media player | a component | not offered |

Folders, the installation of the hub and the permissions on a Mac follow `docs/macos.md`:
extensions go to `~/Extension Hub/<folder>`; Desktop, Documents and Downloads are refused; the
hub installs itself from its own window; nothing is promised to happen at login. Still
assumptions until someone sees them on a Mac: the words of the browser's folder dialog
(⇧⌘G, "Select") and of the System Settings sections the texts name.

Allowing the first launch in macOS settings happens before the hub runs, so it is
not in this window. It belongs to the page people download the hub from.

## Names

The extension with the id `movielist` is called «Сеанс» in Russian and Screening in
English, as in its own `_locales`. Binder is Binder in both. The name follows the language
of the window.

- `name.X` stands alone: a row, a setting. `name.X.in` goes into a sentence: «Сеанс» in
  quotes, «медиаплеер» with a small letter. Sentences keep the name in the nominative after
  a word that takes the case ("В этой папке нет расширения «Сеанс»"), so one text fits
  every component and nothing has to be declined.
- People knew it as MovieList, and the folder on the disk is still called that. The old name
  is shown quietly where a path or a folder is at hand: "Former name" in the details of the
  row, next to the name in Settings → Folders, in the title of the dialog that connects a
  folder, and under the path when installing. It is not in the list itself.
- The hub does not rename folders, and a new installation keeps the folder name too.

## Components

| Component | In `hub.css` | Notes |
| --- | --- | --- |
| Head | `.head` | carries the window drag area (`data-drag`) |
| Row | `.row`, `.row-main`, `.row-details` | the whole row toggles; the name is the button for the keyboard |
| Mark | `.mark` | dark tile in the light theme, light tile in the dark one |
| Message | `.info` | tones quiet, info, warn, bad; always an icon and words |
| Button | `.button`, `.primary`, `.danger`, `.icon-button`, `.link` | no pills |
| Setting | `.setting` | a label, a hint and a control |
| Switch, select | `.switch`, `.select` | native inputs, so the system opens its own list |
| Menu | `.menu` | the row's "…" and the right click open the same one |
| Dialog | `.scrim`, `.dialog` | the view behind is `inert`, Esc cancels, focus returns |
| Short message | `.toast` | 4 s; 7 s with "Undo"; 9 s for an error |

The page keeps to the policy of the real window (`style-src 'self'; script-src
'self'`): no inline styles, widths are set through the CSSOM. The sources were
opened under that policy.

## Tokens

Set on `:root` by `data-os` and `data-theme` at the top of `hub.css`.

| Token | Windows light | Windows dark | macOS light | macOS dark |
| --- | --- | --- | --- | --- |
| `--base` window | `#f3f3f3` | `#202020` | `#f2f2f2` | `#1f1f20` |
| `--card` row | `#fbfbfb` | `#2b2b2b` | `#fcfcfc` | `#2a2a2c` |
| `--card-line` | `#e3e3e3` | `#3a3a3a` | `#dfdfe1` | `#3b3b3e` |
| `--text` | `#1b1b1b` | `#ffffff` | `#1d1d1f` | `#f2f2f4` |
| `--muted` | `#5c5c5c` | `#c4c4c4` | `#62626a` | `#a9a9b0` |
| `--accent` | `#005fb8` | `#60cdff` | `#0066d6` | `#0a69de` |
| `--bad` | `#b3261e` | `#ff99a4` | `#b3261e` | `#ffa59e` |
| `--warn` | `#7a4f00` | `#fce100` | `#7d4b00` | `#ffc65c` |

Radius: 4 px controls and cards, 8 px floating on Windows; 6, 10 and 10 px on macOS.
Colour never stands alone: a state always has an icon of its own shape and words.
Green is not used; "up to date" is quiet on purpose. The accent is the system's
default blue. Following the accent the user chose in the system is possible later
(the host would send the colour) but needs a contrast check for every colour.

## Hiding

Hiding changes what the window shows and nothing else. The host does not know
about it except for storing it.

- Hide: the row's menu → "Hide from this window". A short message says that updates
  continue and offers "Undo". Or the switch in Settings → Components; on a Mac also
  the View menu.
- Hidden rows turn into one line, "Hidden: Binder". It unfolds into the same rows
  with the same actions, so nothing becomes unreachable. Bring back: the row's menu
  there → "Show in the list again", or the settings.
- "Update all" and the heading include hidden components.
- A failure of a hidden component does not bring its row back, because that would undo
  the user's choice. The line takes the tone and the words of the failure ("Binder
  (hidden): could not install 0.4.0"), and the heading counts it.
- All hidden: the window says so, and the hub's row stays.
- The hub's row cannot be hidden: a failed hub stops the updates of the others.

## Settings

"Show what the hub can do" in the switcher puts the same notes next to the settings.

| Setting | Before | What it needed |
| --- | --- | --- |
| Language: system, Russian, English | no | store it; the host's Russian sentences become codes with values (item 2) |
| Theme: system, light, dark | the page follows the system | store it; tint the title bar; react when the system theme changes |
| Browser: Chrome, Edge | `openExtensionsPage` takes both | store it; another way to open the page on a Mac |
| Visible components, order | no | store only |
| Folders | `connectFolder`, `openFolder`, `copyText` | nothing |
| Automatic updates, per component | each extension owned its own switch (`setAutoUpdate`, `setComponentAutoUpdate` in `client/src`); the hub did not know it | item 9 |
| Check now | `status` with `refresh` | the time of the last check |
| Copy report | no | a new action |
| Logs | the files exist, kept 7 days | allow the folder in `openFolder` |
| Hub releases | no | a new action with one fixed address |
| Remove the hub | `--uninstall` removes registrations and the shortcut and leaves the hub's files | call it from the window; remove the files; on a Mac move the app to the Trash |

Considered and left out, because they would do nothing or do harm:

- Turning off updates of the hub: a new extension may need a new hub. The client
  updates the hub only while its own automatic updates are on, and the page says so.
- Notifications and a tray icon: the hub does not run in the background, the browser
  starts it. A switch would have nothing to switch.
- How often to check: the client checks every 6 hours; a choice there saves nothing.
- A folder for future installs: there are two extensions, and each install asks.

## As built

What the window does otherwise than the mockup, and why:

- **A switch for automatic updates only where it works**, item 9 below: an extension
  with an older client has no row on the Updates page and keeps its own switch.
  Without any row the heading is not shown either.
- **States only a real Mac has**: the browser was never opened, is not there, or macOS
  refused its folder. Each has its own line, sentence and button in place of one
  "cannot reach the hub".
- **`HUB_REPLACE_DENIED`** opens the hub's row by itself and adds the way by hand with
  "Show in Finder".
- **A hub that is not installed but has extensions** (a Mac, a second download) also asks
  to be installed. "Remove" is not shown before there is something to remove.
- **The former name on a Mac** appears only for a folder that is really called MovieList:
  new ones are called Screening there.
- **The last check** has a date when it was not today. On a Mac it stands under the list.
- **A row says "One moment…"** between the click and the first news from the updater.
- **If the first answer of the host fails**, the window says so and offers to try again.
- **Menus**: the host builds the whole menu bar of the Mac from `texts.js`, and the page does
  not send labels. The Edit menu is the standard one.
- **Removal** runs from a copy after the window has closed, and says in a system dialog
  how it went and what stayed.

## What the host has to learn

Written before the window was built. Everything is done.

1. **Settings.** `readSettings` and `saveSettings`: one file in the hub's state folder,
   unknown values dropped. On a Mac the two windows are two pages, so a change is sent
   to both. Language and theme are read before the window opens.
2. **Codes instead of sentences.** `FolderRefusal` and `ErrorResponse` return the code
   and its values (`path`, `productId`); the page has the text and the name. Today `FolderRules` writes
   Russian only, and one code covers several sentences (`FOLDER_PROTECTED`,
   `FOLDER_PATH_INVALID`, `FOLDER_DEV_BUILD`).
3. **Native texts** in both languages: `SetupForm`, "already open", the message after
   `--uninstall`, errors before the page loads. Keys `host.*` below.
4. **`status`**: add `checkedAt`. The feeds already keep it (`CheckedAt`).
5. **`environment`**: add `firstRun`, `os`, `systemLanguage`, and on a Mac
   `needsInstall` (this window is not the installed copy).
6. **`openFolder`** accepts `logs`. New: `copyReport`, `openReleases`, `removeHub`.
7. **Title bar on Windows**: caption colour equal to `--base` (`DWMWA_CAPTION_COLOR`,
   Windows 11; Windows 10 keeps the dark or light one), and again when the theme changes.
8. **Window**: 680 × 560 at first, at least 440 × 420, size and place remembered.
   `ServeResource` and the project file list the new files of the page.
9. **Automatic updates.** The hub stores the choice per component and sends it with the
   answers to `hello`, `status` and `check`. The client obeys it, and its own switch
   writes to the hub, so there is one truth. This is an addition to protocol v2, a new
   client version and a sync of both extensions. An older client ignores the field:
   the page shows the switch only for an extension that has said it understands it.
   How it was built: README, "Automatic updates".
10. **macOS**: a second window for settings, the app's menu (the page sends its labels,
    so the texts stay in one table, and the menu sends commands back), drag by the head,
    `installHub` (copies the app to `~/Applications` and opens it from there), showing a file
    in Finder, opening the extensions page. New codes: `FOLDER_CONSENT` for Desktop, Documents
    and Downloads, `HUB_REPLACE_DENIED` when App Management stops the hub's own update.
11. **The display name is a localized value, separate from the id.** Today it is
    `Product.Name` in `src/Hub/Core/Products.cs`, one string for every language. It is put
    into sentences in `FolderRules.cs`, `ExtensionUpdates.cs`, `Install.cs` and
    `HubWindow.cs` (`SetupForm`), sent to the page by `HubService.cs`, and read by
    `TestWorld.cs` for the test manifests. The page takes the name from its texts by id; the
    native dialogs take it in the language of the window. `ExtensionUpdates.cs` also has an
    English message to the extension that says "MovieList Hub".
    Unchanged: the id `movielist`, host names, extension ids, state and work folders, mutexes,
    archive names, release addresses, and `DefaultFolder`. `InstallTarget` names a new folder
    after `DefaultFolder`, not after `Name`, so the new name never reaches the disk; it must
    stay that way.

Already sent and not used by the old window: `notes` of a release. The details show
them when the feed has them; they are in the language the author wrote.

## Keyboard

| Keys | What |
| --- | --- |
| Tab | head, then each row: name, action, menu |
| ↑ ↓ | from row to row; inside menus and settings sections too |
| Enter, Space | unfold a row, press a button |
| Shift+F10, Menu key | the row's menu |
| F5, Ctrl+R / ⌘R | check for updates |
| Ctrl+, / ⌘, | settings |
| Esc | close a menu, a dialog, the settings |

WebView2 keeps browser keys off (`AreBrowserAcceleratorKeysEnabled = false`), so F5 and
Ctrl+R reach the page. On a Mac ⌘R and ⌘, belong to the menu bar.

## Checked

The mockup; the built window is in the main README ("Checked live") and in
`docs/macos.md` ("What is built").

- 432 views in Chrome: both systems, languages and themes, 440 × 420 and 680 × 560, every
  state with every row unfolded, every settings section. Nothing leaves the window or is
  cut, no untranslated text, text contrast at least 4.5:1.
- By clicks and keys: update all, rollback, install with a refused and an accepted
  folder, hide and undo, order by menu and by dragging, settings, language and theme
  live, the macOS menu and settings window.
- Not checked: a real Mac, a screen reader.

## Texts

`@mac` marks the text used on macOS in place of the plain one. A text that begins with a
small letter continues a sentence; on its own it gets a capital.

<!-- texts:start -->
| Key | Russian | English |
| --- | --- | --- |
| `name.movielist` | Сеанс | Screening |
| `name.movielist.in` | «Сеанс» | Screening |
| `name.movielist.former` | MovieList | MovieList |
| `name.binder` | Binder | Binder |
| `name.player` | Медиаплеер | Media Player |
| `name.player.in` | медиаплеер | Media Player |
| `name.former` | раньше {former} | formerly {former} |
| `name.hub` | Extension Hub | Extension Hub |
| `summary.ok` | Всё обновлено | Everything is up to date |
| `summary.updates` | Есть обновления: {count} | Updates available: {count} |
| `summary.working` | Идёт обновление | Updating |
| `summary.installing` | Идёт установка | Installing |
| `summary.problems` | Нужно ваше внимание: {count} | Needs your attention: {count} |
| `summary.browser` | Остался шаг в браузере | One step left in the browser |
| `summary.offline` | Нет связи с сервером | No connection to the server |
| `summary.none` | Выберите, что установить | Choose what to install |
| `summary.selfupdate` | Хаб обновляет себя | The hub is updating itself |
| `checked.at` | Проверено в {time} | Checked at {time} |
| `checked.at.on` | Проверено {date} в {time} | Checked on {date} at {time} |
| `checked.now` | Проверяю обновления… | Checking for updates… |
| `checked.offline` | Установленное работает. Последняя проверка в {time} | What is installed keeps working. Last checked at {time} |
| `checked.offline.on` | Установленное работает. Последняя проверка {date} в {time} | What is installed keeps working. Last checked on {date} at {time} |
| `checked.never` | Установить можно, когда появится интернет | You can install once you are online |
| `checked.first` | Дальше расширения обновляются сами | After that, extensions update themselves |
| `action.check` | Проверить обновления | Check for updates |
| `action.updateAll` | Обновить всё | Update all |
| `action.settings` | Параметры | Settings |
| `action.settings@mac` | Настройки… | Settings… |
| `state.ok` | Последняя версия | Up to date |
| `state.ok.running` | Последняя версия, работает | Up to date, running |
| `state.ok.stopped` | Последняя версия, остановлен | Up to date, stopped |
| `state.unchecked` | Обновления не проверены | Updates not checked |
| `state.update` | Доступна версия {version} | Version {version} is available |
| `state.queued` | Обновится следующим | Next in line |
| `state.starting` | Подождите… | One moment… |
| `state.downloading` | Скачивается версия {version}… | Downloading version {version}… |
| `state.downloading.percent` | Скачивается версия {version}: {percent} % | Downloading version {version}: {percent}% |
| `state.replacing` | Заменяются файлы… | Replacing files… |
| `state.installing` | Устанавливается… | Installing… |
| `state.verifying` | Проверяется после установки… | Checking the installation… |
| `state.awaiting` | Версия {version} ждёт перезапуска в браузере | Version {version} is waiting for a restart in the browser |
| `state.load` | Осталось загрузить в браузер | Load it into the browser to finish |
| `state.absent` | Не установлено | Not installed |
| `state.absent.player` | Не установлен | Not installed |
| `state.absent.offline` | Не установлено, сведений о версии нет | Not installed, no version information |
| `state.recovery.manual` | Обновление прервалось, выберите версию | Update was interrupted, choose a version |
| `state.recovery.auto` | Обновление прервалось | Update was interrupted |
| `state.failed` | Не удалось установить {version} | Could not install {version} |
| `state.rolledback` | Вы вернули {version} | You went back to {version} |
| `state.expired` | Версия {version} не запускалась в браузере | Version {version} has not started in the browser |
| `state.folder` | В папке нет расширения | The folder has no extension |
| `state.unregistered` | Браузер не может вызвать хаб | The browser cannot reach the hub |
| `state.neverOpened` | Сначала откройте {browser} | Open {browser} first |
| `state.noBrowser` | {browser} не найден | {browser} was not found |
| `state.hubRequired` | Версии {version} нужен хаб {hub} | Version {version} needs hub {hub} |
| `state.player.damaged` | Установка повреждена | The installation is damaged |
| `state.player.old` | Старая сборка без номера версии | Old build without a version number |
| `state.player.failed` | Не обновился | Could not update |
| `state.hub.running` | Обновляется до {version} | Updating to {version} |
| `state.hub.restart` | Обновлён, окно ещё прежнее | Updated, this window is still the old one |
| `state.hub.failed` | Не обновился до {version} | Could not update to {version} |
| `state.hub.denied` | macOS не дала обновить хаб | macOS did not let the hub update |
| `version.unknown` | версия не определена | version unknown |
| `action.install` | Установить… | Install… |
| `action.installPlayer` | Установить | Install |
| `action.update` | Обновить | Update |
| `action.retry` | Повторить | Try again |
| `action.choose` | Выбрать | Choose |
| `action.recover` | Восстановить | Restore |
| `action.reinstall` | Установить заново | Reinstall |
| `action.reconnect` | Подключить | Connect |
| `action.chooseBrowser` | Выбрать браузер | Choose browser |
| `action.updateHub` | Обновить хаб | Update hub |
| `action.openExtensions` | Открыть расширения | Open extensions |
| `action.howto` | Как загрузить | Show how |
| `action.restart` | Открыть новое окно | Open new window |
| `action.cancel` | Отмена | Cancel |
| `action.undo` | Отменить | Undo |
| `action.dismiss` | Убрать сообщение | Dismiss |
| `more.label` | Действия: {name} | Actions: {name} |
| `details.folder` | Папка | Folder |
| `details.former` | Прежнее имя | Former name |
| `details.notes` | Что нового в {version} | What’s new in {version} |
| `details.previous` | Прежняя версия | Previous version |
| `details.previous.text` | Сохранена копия {version} | A copy of {version} is kept |
| `details.service` | Служба | Service |
| `details.service.running` | Работает, порт {port} | Running, port {port} |
| `details.service.stopped` | Остановлена | Stopped |
| `folder.open` | Открыть папку | Open folder |
| `folder.open@mac` | Показать в Finder | Show in Finder |
| `folder.copy` | Скопировать путь | Copy path |
| `folder.change` | Сменить папку… | Change folder… |
| `folder.changeShort` | Сменить… | Change… |
| `folder.connect` | Подключить имеющуюся папку… | Connect an existing folder… |
| `menu.rollback` | Вернуть версию {version}… | Go back to version {version}… |
| `menu.extensions` | Открыть страницу расширений | Open the extensions page |
| `menu.howto` | Как загрузить в браузер | How to load into the browser |
| `menu.up` | Переместить выше | Move up |
| `menu.down` | Переместить ниже | Move down |
| `menu.hide` | Скрыть из окна | Hide from this window |
| `menu.unhide` | Вернуть в список | Show in the list again |
| `menu.about` | О программе | About |
| `note.recovery.manual` | На диске лежат и текущая папка расширения, и копия прежней версии, и хаб не знает, какая из них рабочая. Версия, которую вы не выберете, удалится. | Both the current extension folder and a copy of the previous version are on the disk, and the hub cannot tell which one works. The one you do not choose will be deleted. |
| `note.recovery.restore` | Вернуть прежнюю версию | Restore the previous version |
| `note.recovery.keep` | Оставить текущую папку | Keep the current folder |
| `note.recovery.auto` | Хаб вернёт прежнюю версию сам при следующей проверке или при входе в Windows. Можно не ждать и восстановить сейчас. | The hub will restore the previous version at the next check or when you sign in to Windows. You can also restore it now. |
| `note.recovery.auto@mac` | Хаб вернёт прежнюю версию сам при следующей проверке. Можно не ждать и восстановить сейчас. | The hub will restore the previous version at the next check. You can also restore it now. |
| `note.recovered` | Прошлое обновление прервалось, хаб вернул прежнюю версию. | The last update was interrupted and the hub restored the previous version. |
| `note.failed` | Версия {version} не установилась, прежняя на месте и работает. Причина: {reason} | Version {version} was not installed; the previous one is in place and works. Reason: {reason} |
| `note.rolledback` | Версия {version} сама больше не установится. Когда захотите её вернуть, нажмите «Обновить». | Version {version} will not install by itself again. Press Update when you want it back. |
| `note.awaiting` | Файлы версии {version} уже в папке. Обычно расширение перезапускается само. Если этого не произошло, нажмите значок обновления у расширения на странице расширений. | The files of version {version} are already in the folder. The extension usually restarts by itself. If it does not, press the reload icon next to it on the extensions page. |
| `note.expired` | Файлы версии {version} лежат в папке, но расширение так и не запустилось с ними. Нажмите значок обновления у расширения на странице расширений. | The files of version {version} are in the folder, but the extension never started with them. Press the reload icon next to it on the extensions page. |
| `note.folder` | В папке нет расширения {name}. Установите его туда заново или подключите другую папку. | The {name} extension is not in this folder. Reinstall it here or connect another folder. |
| `note.unregistered` | Запись, по которой браузер находит хаб, пропала. Пока её нет, расширение не обновляется само. | The record the browser uses to find the hub is missing. Until it is back, the extension does not update itself. |
| `note.refused` | macOS не дала хабу доступ к папке браузера, поэтому расширение не обновляется само. Разрешите доступ: Системные настройки → Конфиденциальность и безопасность → Файлы и папки → Extension Hub. Потом нажмите «Подключить», а если не поможет, закройте и снова откройте хаб. | macOS did not give the hub access to the browser’s folder, so the extension does not update itself. Allow it in System Settings → Privacy & Security → Files & Folders → Extension Hub. Then press Connect; if that does not help, close the hub and open it again. |
| `note.neverOpened` | {browser} ещё ни разу не открывали, и хабу некуда записать, как его вызывать. Откройте браузер один раз и нажмите «Подключить». | {browser} has never been opened, so the hub has nowhere to put its record. Open the browser once and press Connect. |
| `note.noBrowser` | Хаб искал его в папках «Программы». Установите этот браузер или выберите в настройках другой. | The hub looked for it in the Applications folders. Install it or choose another browser in Settings. |
| `note.linkUnknown` | macOS не даёт проверить, знает ли браузер о хабе. Если расширение видит хаб, всё в порядке. | macOS does not let the hub check its record in the browser. If the extension sees the hub, everything is fine. |
| `note.hubRequired` | Версии {version} нужен хаб не ниже {hub}. Сначала обновите хаб. | Version {version} needs hub {hub} or later. Update the hub first. |
| `note.feed` | Не удалось проверить обновления: {reason}. | Could not check for updates: {reason}. |
| `note.unverified` | Обновления начнутся, когда расширение первый раз запустится в браузере из этой папки. | Updates start once the extension has run in the browser from this folder. |
| `note.foreign` | Старые настройки в папке хаба принадлежали другому расширению. Хаб их отложил и не использует. | Old settings in the hub folder belonged to another extension. The hub put them aside and does not use them. |
| `note.player.absent` | Отдельная программа для расширения {name}. Откроется её установщик, MediaPlayer Suite, и Windows спросит разрешение. | A separate program for {name}. Its installer, MediaPlayer Suite, will open and Windows will ask for permission. |
| `note.player.damaged` | Файлы плеера повреждены. Установка поверх исправит их, Windows спросит разрешение. | The player’s files are damaged. Installing over them fixes this; Windows will ask for permission. |
| `note.player.old` | Эта сборка не обновляется сама. Установите текущую версию один раз, дальше плеер будет обновляться без вопросов. | This build cannot update itself. Install the current version once and the player will then update silently. |
| `note.player.failed` | Версия {version} не установилась. Причина: {reason} | Version {version} was not installed. Reason: {reason} |
| `note.hub.running` | Окно закроется и откроется снова. | This window will close and open again. |
| `note.hub.restart` | Хаб {version} уже установлен. Это окно осталось от прежней версии, откройте новое. | Hub {version} is already installed. This window belongs to the previous version; open a new one. |
| `note.hub.failed` | Прежняя версия хаба работает. Причина: {reason} | The previous version of the hub works. Reason: {reason} |
| `note.hub.byHand` | Не получается разрешить? Нажмите «Показать в Finder», закройте хаб и перетащите новую программу в папку «Программы» в своей личной папке. | Cannot allow it? Press Show in Finder, close the hub and drag the new app into the Applications folder inside your home folder. |
| `note.busyInstall` | Сейчас идёт обновление, поэтому хаб не смог заменить свои файлы. Закройте окно и откройте его, когда обновление закончится. | An update is running, so the hub could not replace its own files. Close this window and open it again when the update is done. |
| `note.welcome.win` | Хаб установлен и есть в меню «Пуск». Скачанный файл больше не нужен. | The hub is installed and is in the Start menu. You no longer need the downloaded file. |
| `note.welcome.mac` | Хаб ещё не установлен. Он скопирует себя в вашу папку «Программы» и откроется оттуда. Без этого браузер не сможет его вызывать. | The hub is not installed yet. It will copy itself to your Applications folder and reopen from there. Without this the browser cannot reach it. |
| `note.install.mac` | Этот хаб открыт не из папки «Программы», и браузер не сможет его вызывать. Установите его: он скопирует себя туда и откроется заново. | This hub does not run from your Applications folder, so the browser cannot reach it. Install it: it will copy itself there and reopen. |
| `note.welcome.install` | Установить хаб | Install the hub |
| `note.installing` | Хаб копирует себя в папку «Программы»… | The hub is copying itself to Applications… |
| `steps.title` | Как загрузить {name} в {browser} | How to load {name} into {browser} |
| `steps.copy` | Скопируйте путь к папке. | Copy the path to the folder. |
| `steps.open` | Откройте страницу расширений. | Open the extensions page. |
| `steps.dev` | Включите «Режим разработчика». | Turn on Developer mode. |
| `steps.load` | Нажмите «Загрузить распакованное расширение», вставьте путь в строку «Папка» (Ctrl+V) и нажмите «Выбор папки». | Press Load unpacked, paste the path into the Folder box (Ctrl+V) and press Select Folder. |
| `steps.load@mac` | Нажмите «Загрузить распакованное расширение», затем ⇧⌘G, вставьте путь (⌘V), нажмите Return и «Выбрать». | Press Load unpacked, then ⇧⌘G, paste the path (⌘V), press Return and then Select. |
| `steps.manifest` | Браузер пишет, что нет файла манифеста? Значит, выбрана другая папка. Повторите шаги 1 и 4. | Does the browser say the manifest file is missing? Then another folder was selected. Repeat steps 1 and 4. |
| `steps.copyButton` | Скопировать | Copy |
| `steps.openButton` | Открыть | Open |
| `hidden.title` | Скрыто: {names} | Hidden: {names} |
| `hidden.updates` | Скрыто: {names}. Есть обновление | Hidden: {names}. Update available |
| `hidden.working` | Скрыто: {names}. Обновляется | Hidden: {names}. Updating |
| `hidden.problem` | Скрытый {name}: {state} | {name} (hidden): {state} |
| `hidden.all` | Все компоненты скрыты. Они продолжают обновляться. | All components are hidden. They keep updating. |
| `hidden.toast` | {name} больше не в списке. Обновления продолжаются. | {name} is off the list. Updates continue. |
| `install.title` | Установить {name} | Install {name} |
| `install.text` | Хаб скачает версию {version}, проверит подпись и положит расширение сюда: | The hub will download version {version}, check its signature and put the extension here: |
| `install.text.noVersion` | Хаб скачает последнюю версию, проверит подпись и положит расширение сюда: | The hub will download the latest version, check its signature and put the extension here: |
| `install.former` | Папка {former} названа по прежнему имени расширения. | The folder {former} keeps the extension’s former name. |
| `install.change` | Другая папка… | Other folder… |
| `install.reset` | Вернуть обычную папку | Use the default folder |
| `install.next` | После этого расширение нужно один раз загрузить в браузер. Хаб покажет, как. | Then the extension has to be loaded into the browser once. The hub will show you how. |
| `install.connect` | Уже загружено в браузер? Подключить его папку… | Already loaded in the browser? Connect its folder… |
| `install.button` | Установить | Install |
| `rollback.title` | Вернуть {name} {version}? | Go back to {name} {version}? |
| `rollback.text` | Версия {current} удалится из папки и сама больше не установится. Поставить её снова можно кнопкой «Обновить». | Version {current} will be removed from the folder and will not install by itself again. You can install it later with Update. |
| `rollback.button` | Вернуть | Go back |
| `remove.title` | Удалить Extension Hub? | Remove Extension Hub? |
| `remove.text` | Расширения останутся в своих папках и продолжат работать в браузере, но обновляться больше не будут. Хаб удалит себя, свою запись для браузера и ярлык. | Extensions stay in their folders and keep working in the browser, but they will no longer update. The hub removes itself, its browser records and its shortcut. |
| `remove.text@mac` | Расширения останутся в своих папках и продолжат работать в браузере, но обновляться больше не будут. Хаб удалит свою запись для браузера и переместит себя в Корзину. | Extensions stay in their folders and keep working in the browser, but they will no longer update. The hub removes its browser records and moves itself to the Trash. |
| `remove.player` | Медиаплеер удаляется отдельно, в «Параметры → Приложения». | The media player is removed separately, in Settings → Apps. |
| `remove.button` | Удалить | Remove |
| `settings.title` | Параметры | Settings |
| `settings.back` | Назад | Back |
| `settings.general` | Общие | General |
| `settings.components` | Компоненты | Components |
| `settings.folders` | Папки | Folders |
| `settings.updates` | Обновления | Updates |
| `settings.about` | О программе | About |
| `set.language` | Язык | Language |
| `set.language.system` | Как в системе | System |
| `set.language.ru` | Русский | Русский |
| `set.language.en` | English | English |
| `set.theme` | Тема | Theme |
| `set.theme@mac` | Оформление | Appearance |
| `set.theme.system` | Как в системе | System |
| `set.theme.light` | Светлая | Light |
| `set.theme.dark` | Тёмная | Dark |
| `set.browser` | Браузер с расширениями | Browser with the extensions |
| `set.browser.text` | В нём открывается страница расширений, под него написаны подсказки | The extensions page opens in it and the instructions match it |
| `set.components.text` | Скрытый компонент обновляется как прежде. Если с ним что-то случится, под списком появится сообщение. | A hidden component keeps updating. If something goes wrong with it, a message appears below the list. |
| `set.components.show` | Показывать {name} | Show {name} |
| `set.components.hub` | Строка самого хаба видна всегда: от него зависят остальные. | The hub’s own row is always shown: the rest depends on it. |
| `set.components.reset` | Вернуть обычный вид | Restore defaults |
| `set.drag` | Перетащите, чтобы изменить порядок | Drag to reorder |
| `set.folders.text` | Браузер загружает расширения из этих папок. Если сменить папку здесь, загрузите расширение из неё и в браузере. | The browser loads extensions from these folders. If you change a folder here, load the extension from it in the browser too. |
| `set.auto` | Обновлять автоматически | Update automatically |
| `set.auto.on` | Новые версии ставятся сами | New versions install by themselves |
| `set.auto.off` | Новые версии ставятся только кнопкой «Обновить» | New versions install only when you press Update |
| `set.auto.text` | Расширения проверяют обновления раз в 6 часов, пока открыт браузер, и не перезапускаются, когда вы ими заняты. | Extensions check for updates every 6 hours while the browser is open and do not restart while you are using them. |
| `set.auto.hub` | Обновляется вместе с расширениями: новой версии расширения может понадобиться новый хаб. Если автообновление выключено у всех расширений, обновляйте хаб кнопкой. | Updates along with the extensions: a new extension may need a new hub. If automatic updates are off for every extension, update the hub with the button. |
| `set.check` | Проверить сейчас | Check now |
| `about.version` | Версия {version} | Version {version} |
| `about.report` | Отчёт о состоянии | Status report |
| `about.report.text` | Версии, состояния и последние записи журнала, без паролей и ключей | Versions, states and the latest log entries, without passwords or keys |
| `about.report.button` | Скопировать отчёт | Copy report |
| `about.logs` | Журналы работы | Logs |
| `about.logs.text` | Хранятся 7 дней | Kept for 7 days |
| `about.logs.button` | Открыть папку | Open folder |
| `about.logs.button@mac` | Показать в Finder | Show in Finder |
| `about.releases` | Выпуски хаба | Hub releases |
| `about.releases.text` | Список версий на GitHub | List of versions on GitHub |
| `about.releases.button` | Открыть | Open |
| `about.remove` | Удаление | Remove |
| `about.remove.text` | Расширения останутся на месте, но перестанут обновляться | Extensions stay in place but stop updating |
| `about.remove.button` | Удалить хаб… | Remove hub… |
| `switch.on` | Вкл. | On |
| `switch.off` | Выкл. | Off |
| `mac.about` | Об Extension Hub | About Extension Hub |
| `mac.hideApp` | Скрыть Extension Hub | Hide Extension Hub |
| `mac.hideOthers` | Скрыть остальные | Hide Others |
| `mac.showAll` | Показать все | Show All |
| `mac.quit` | Завершить Extension Hub | Quit Extension Hub |
| `mac.file` | Файл | File |
| `mac.closeWindow` | Закрыть окно | Close Window |
| `mac.edit` | Правка | Edit |
| `mac.undo` | Отменить | Undo |
| `mac.redo` | Повторить | Redo |
| `mac.cut` | Вырезать | Cut |
| `mac.copy` | Скопировать | Copy |
| `mac.paste` | Вставить | Paste |
| `mac.pastePlain` | Вставить и согласовать стиль | Paste and Match Style |
| `mac.delete` | Удалить | Delete |
| `mac.selectAll` | Выбрать все | Select All |
| `mac.view` | Вид | View |
| `mac.window` | Окно | Window |
| `mac.minimize` | Убрать в Dock | Minimize |
| `mac.zoom` | Изменить масштаб | Zoom |
| `mac.front` | Все окна — на передний план | Bring All to Front |
| `mac.help` | Справка | Help |
| `done.copied` | Путь скопирован. | Path copied. |
| `done.report` | Отчёт скопирован. | Report copied. |
| `done.connected` | Папка подключена. | Folder connected. |
| `done.linked` | Браузер снова видит хаб. | The browser can reach the hub again. |
| `done.rolledback` | Версия {version} возвращена. | Version {version} is back. |
| `done.recovered` | Папка восстановлена. | The folder is restored. |
| `done.kept` | Текущая папка оставлена. | The current folder is kept. |
| `error.unknown` | не получилось ({code}). | it did not work ({code}). |
| `error.HTTP` | сервер ответил ошибкой {code} | the server answered with error {code} |
| `error.NETWORK_UNAVAILABLE` | нет связи с сервером | no connection to the server |
| `error.NETWORK_SLOW` | сервер отвечает слишком долго | the server takes too long to answer |
| `error.FEED_INVALID` | сервер прислал непонятные сведения о выпуске | the server sent unreadable release information |
| `error.HUB_BUSY` | Хаб ещё выполняет прошлое действие. Подождите немного. | The hub is still busy with the previous action. Wait a moment. |
| `error.UPDATE_IN_PROGRESS` | Сейчас идёт другое обновление. Повторите, когда оно закончится. | Another update is running. Try again when it is done. |
| `error.UPDATE_IN_PROGRESS.folder` | Во время обновления папку сменить нельзя. Повторите, когда оно закончится. | The folder cannot be changed during an update. Try again when it is done. |
| `error.HUB_UPDATING` | Хаб обновляет себя. Повторите через минуту. | The hub is updating itself. Try again in a minute. |
| `error.PRODUCT_BUSY` | Сейчас обновляется расширение или плеер. Повторите, когда обновление закончится. | An extension or the player is updating. Try again when it is done. |
| `error.PRODUCT_BUSY.product` | Расширение {name} ещё обновляется или ждёт восстановления. Сначала завершите это. | The {name} extension is still updating or has to be restored. Finish that first. |
| `error.FEED_UNAVAILABLE` | Не удалось получить сведения о выпуске. Проверьте интернет и повторите. | Could not get release information. Check your connection and try again. |
| `error.HUB_FEED_UNAVAILABLE` | Не удалось получить сведения о новой версии хаба. | Could not get information about the new hub version. |
| `error.HUB_TOO_OLD` | Этой версии расширения нужен более новый хаб. Сначала обновите хаб. | This extension version needs a newer hub. Update the hub first. |
| `error.HUB_UP_TO_DATE` | У вас уже последняя версия хаба. | You already have the latest hub. |
| `error.HUB_RELEASE_NOT_LISTED` | Этого файла нет в списке выпусков хаба, он не установлен. | This file is not in the list of hub releases and was not installed. |
| `error.HUB_UPDATE_FAILED` | новый файл хаба не прошёл проверку или не записался. | the new hub file failed the check or could not be written. |
| `error.HUB_UPDATE_INTERRUPTED` | обновление хаба прервалось. | the hub update was interrupted. |
| `error.HUB_UPDATE_START_FAILED` | Не удалось запустить обновление хаба. | Could not start the hub update. |
| `error.HUB_REPLACE_DENIED` | macOS не дала хабу заменить себя. Разрешите это: Системные настройки → Конфиденциальность и безопасность → Управление приложениями → Extension Hub. | macOS did not let the hub replace itself. Allow it in System Settings → Privacy & Security → App Management → Extension Hub. |
| `error.HUB_NOT_INSTALLED` | Сначала установите хаб: кнопка «Установить хаб» вверху окна. | Install the hub first: press Install the hub at the top of the window. |
| `error.HUB_INSTALL_FAILED` | Не удалось установить хаб: {reason} | Could not install the hub: {reason} |
| `error.HUB_SEAL_BROKEN` | файлы программы повреждены. Скачайте хаб заново. | the app’s files are damaged. Download the hub again. |
| `error.HUB_QUARANTINED` | macOS считает новую копию непроверенной и не даст её запустить. | macOS treats the new copy as unchecked and will not run it. |
| `error.HUB_ACTION_FAILED` | Не получилось. Причина записана в журнал: «Параметры», раздел «О программе». | It did not work. The reason is in the logs: Settings, About. |
| `error.HUB_ACTION_FAILED@mac` | Не получилось. Причина записана в журнал: «Настройки», раздел «О программе». | It did not work. The reason is in the logs: Settings, About. |
| `error.HUB_NOT_UPDATED` | Установленный хаб не новее этого окна. | The installed hub is not newer than this window. |
| `error.EXECUTION_FAILED` | архив не скачался или не прошёл проверку. | the archive did not download or failed the check. |
| `error.EXECUTOR_START_FAILED` | Не удалось запустить обновление. | Could not start the update. |
| `error.EXECUTABLE_PATH_UNKNOWN` | Хаб не нашёл свой файл. Закройте окно и откройте хаб снова. | The hub could not find its own file. Close this window and open the hub again. |
| `error.JOURNAL_UNREADABLE` | запись об обновлении не читается. | the update record cannot be read. |
| `error.ROLLBACK_FAILED` | Не удалось вернуть прежнюю версию: файлы заняты. Закройте браузер и повторите. | Could not go back: the files are in use. Close the browser and try again. |
| `error.ROLLBACK_UNAVAILABLE` | Копии прежней версии нет или она повреждена. | The copy of the previous version is missing or damaged. |
| `error.RECOVERY_REQUIRED` | Сначала нужно завершить восстановление папки. | The folder has to be restored first. |
| `error.RECOVERY_REQUIRED.folder` | Прежняя папка ждёт восстановления. Сначала завершите его. | The previous folder has to be restored first. |
| `error.RECOVERY_REQUIRED.damaged` | Текущая папка повреждена, оставить её нельзя. Верните прежнюю версию. | The current folder is damaged and cannot be kept. Restore the previous version. |
| `error.RECOVERY_REQUIRED.failed` | Восстановить папку не удалось: файлы заняты. Закройте браузер и повторите. | Could not restore the folder: the files are in use. Close the browser and try again. |
| `error.RECOVERY_NOT_NEEDED` | Восстановление уже не нужно. | There is nothing to restore any more. |
| `error.CLEANUP_PENDING` | Хаб ещё убирает временные файлы прошлого обновления. Повторите через минуту. | The hub is still cleaning up after the last update. Try again in a minute. |
| `error.UPDATE_NOT_NEWER` | Установленная версия не старше последнего выпуска. | The installed version is not older than the latest release. |
| `error.NOT_CONNECTED` | Расширение не подключено. | The extension is not connected. |
| `error.CONNECT_FAILED` | Не удалось подключить папку. | Could not connect the folder. |
| `error.EXTENSION_FOLDER_INVALID` | В подключённой папке нет расширения. Подключите папку заново. | The connected folder has no extension. Connect the folder again. |
| `error.CATALOG_NOT_PUBLISHED` | Сведения о плеере ещё не опубликованы. | Player information is not published yet. |
| `error.COMPONENT_CATALOG_INVALID` | сведения о плеере не прошли проверку. | the player information failed the check. |
| `error.COMPONENT_NOT_AVAILABLE` | Для плеера сейчас нет выпуска. | There is no player release right now. |
| `error.DISMISS_INVALID` | Этого сообщения уже нет. | This message is already gone. |
| `error.BROWSER_NOT_FOUND` | Браузер не найден. Откройте страницу расширений вручную. | The browser was not found. Open the extensions page yourself. |
| `error.FOLDER_UNAVAILABLE` | Папки нет на диске. | The folder is not on the disk. |
| `error.CLIPBOARD_BUSY` | Буфер обмена занят. Повторите. | The clipboard is busy. Try again. |
| `error.COPY_INVALID` | Копировать нечего. | There is nothing to copy. |
| `error.COMPONENT_NOT_NEWER` | Установленный плеер не старше последнего выпуска. | The installed player is not older than the latest release. |
| `error.SUITE_NOT_INSTALLED` | Плеер не установлен. | The player is not installed. |
| `error.ELEVATION_DECLINED` | Windows не получила разрешение на установку. | Windows was not given permission to install. |
| `error.SUITE_INSTALL_CANCELLED` | установка плеера отменена. | the player installation was cancelled. |
| `error.SUITE_INSTALL_TIMEOUT` | установщик плеера не закончил вовремя. | the player installer did not finish in time. |
| `error.SUITE_BROKER_TIMEOUT` | служба плеера не отвечает. | the player service does not respond. |
| `error.UPDATE_REPLACEMENT_FAILED` | файлы расширения были заняты. | the extension files were in use. |
| `error.COMPONENT_EXECUTION_FAILED` | файл не скачался или не прошёл проверку. | the file did not download or failed the check. |
| `error.SUITE_INSTALLER_START_FAILED` | не удалось запустить установщик плеера. | the player installer could not be started. |
| `error.SUITE_BROKER_REJECTED` | служба плеера отклонила обновление. | the player service rejected the update. |
| `error.SUITE_ACTIVATION_NOT_CONFIRMED` | плеер не запустился после установки. | the player did not start after installation. |
| `error.SUITE_RECOVERY_REQUIRED` | установка плеера прервалась. | the player installation was interrupted. |
| `error.SUITE_INSTALL_FAILED` | установщик плеера завершился с ошибкой. | the player installer ended with an error. |
| `error.SUITE_INSTALLATION_INVALID` | установка плеера повреждена, его нужно установить заново. | the player installation is damaged and has to be reinstalled. |
| `error.SUITE_MIGRATION_REQUIRED` | плеер слишком старый, его нужно установить заново. | the player is too old and has to be reinstalled. |
| `error.SUITE_API_UNSUPPORTED` | этой версии плеера нужен более новый хаб. | this player version needs a newer hub. |
| `error.UPDATER_UPGRADE_REQUIRED` | сначала обновите хаб. | update the hub first. |
| `error.COMPONENT_RECOVERY_REQUIRED` | обновление прервалось. | the update was interrupted. |
| `error.COMPONENT_WORKER_MISSING` | обновление прервалось: пропал его временный файл. | the update was interrupted: its temporary file is missing. |
| `error.COMPONENT_REQUEST_REJECTED` | не удалось начать обновление. | the update could not be started. |
| `error.UPDATER_PROBE_FAILED` | новый хаб не запустился, остался прежний. | the new hub did not start, the previous one stays. |
| `error.UPDATER_RECOVERY_REQUIRED` | новый хаб не запустился, и прежний не удалось вернуть. Скачайте хаб заново. | the new hub did not start and the previous one could not be restored. Download the hub again. |
| `error.SUITE_VERSION_MISMATCH` | после установки плеер остался прежней версии. | the player is still the old version after installation. |
| `error.FOLDER_PATH_INVALID` | Папка недоступна, или путь к ней записан неверно. | The folder is unavailable or its path is not valid. |
| `error.FOLDER_PATH_INVALID.is_file` | Это файл, а нужна папка. | This is a file; choose a folder. |
| `error.FOLDER_PATH_INVALID.cannot_read` | Папку не удалось прочитать целиком: {reason} | The folder could not be read completely: {reason} |
| `error.FOLDER_MISSING` | Папка не найдена. | The folder was not found. |
| `error.FOLDER_NETWORK` | Папка на сетевом диске не подходит: хаб не может надёжно заменить её при обновлении. | A network folder will not work: the hub cannot replace it reliably during an update. |
| `error.FOLDER_REMOVABLE` | Папка на съёмном диске не подходит: без диска расширение пропадёт из браузера. Выберите папку на этом компьютере. | A folder on a removable drive will not work: without the drive the extension disappears from the browser. Choose a folder on this computer. |
| `error.FOLDER_SUBST` | Диск создан командой subst. Укажите настоящий путь к папке. | This drive was made with subst. Choose the real path to the folder. |
| `error.FOLDER_REPARSE` | В пути к папке есть ссылка ({path}). Укажите настоящую папку. | There is a link in the path ({path}). Choose the real folder. |
| `error.FOLDER_REPARSE.inside` | Внутри папки есть ссылка на другое место ({path}). Такую папку хаб заменить не может. | There is a link to another place inside the folder ({path}). The hub cannot replace such a folder. |
| `error.FOLDER_PROTECTED` | Сюда установить нельзя: {path} нужна системе или другим программам, а хаб при обновлении заменяет папку целиком. | This place will not work: {path} is used by the system or other apps, and the hub replaces the whole folder during an update. |
| `error.FOLDER_PROTECTED.whole` | Папка {path} целиком не подходит: при обновлении хаб заменяет папку со всем, что в ней есть. Выберите отдельную папку расширения. | The whole folder {path} will not work: during an update the hub replaces a folder with everything in it. Choose a folder that holds only the extension. |
| `error.FOLDER_PROTECTED.hub` | Папка расширения не может лежать в папке хаба. | The extension folder cannot be inside the hub’s own folder. |
| `error.FOLDER_PROTECTED.app` | Папка расширения не может лежать внутри программы ({path}). | The extension folder cannot be inside an app ({path}). |
| `error.FOLDER_ONEDRIVE` | Папка лежит в OneDrive. Синхронизация держит файлы, и обновление сломается. Выберите обычную папку. | The folder is in OneDrive. Syncing locks files and would break updates. Choose an ordinary folder. |
| `error.FOLDER_ONEDRIVE@mac` | Папка лежит в iCloud Drive или другом облаке. Синхронизация держит файлы, и обновление сломается. Выберите обычную папку. | The folder is in iCloud Drive or another cloud. Syncing locks files and would break updates. Choose an ordinary folder. |
| `error.FOLDER_CONSENT` | Рабочий стол, «Документы» и «Загрузки» не подходят: macOS спрашивала бы доступ к ним после каждого обновления хаба. Выберите папку рядом с ними, в личной папке. | Desktop, Documents and Downloads will not work: macOS would ask for access to them after every hub update. Choose a folder next to them, in your home folder. |
| `error.FOLDER_OTHER_PRODUCT` | Эта папка пересекается с папкой расширения {other}. У каждого расширения должна быть своя папка. | This folder overlaps the folder of the {other} extension. Each extension needs a folder of its own. |
| `error.FOLDER_GIT` | Папка лежит в репозитории Git ({path}). Хаб не трогает рабочие копии. Подключите папку с выпуском. | The folder is in a Git repository ({path}). The hub does not touch working copies. Connect a folder with a release. |
| `error.FOLDER_DEV_BUILD` | Это сборка для разработки. Хаб обновляет только выпуски. | This is a development build. The hub updates releases only. |
| `error.FOLDER_NOT_EMPTY` | Папка не пуста, и расширения {name} в ней нет. Выберите пустую папку. | The folder is not empty and the {name} extension is not in it. Choose an empty folder. |
| `error.FOLDER_NO_MANIFEST` | В этой папке нет расширения {name}. Подключить можно только папку, где оно уже лежит. | The {name} extension is not in this folder. Only a folder that already holds it can be connected. |
| `error.FOLDER_NO_MANIFEST.unreadable` | Файл manifest.json в этой папке не читается. | The manifest.json file in this folder cannot be read. |
| `error.FOLDER_WRONG_EXTENSION` | В этой папке другое расширение, не {name}. | This folder holds another extension, not {name}. |
| `error.FOLDER_WRONG_EXTENSION.other` | В этой папке {other}, а не {name}. Подключите её в строке {other}. | This folder holds {other}, not {name}. Connect it in the row of {other}. |
| `error.FOLDER_NO_KEY` | Это не выпуск расширения {name}: в manifest.json нет его ключа. | This is not a release of the {name} extension: its key is missing from manifest.json. |
| `error.FOLDER_TOO_LARGE` | В папке слишком много файлов. Проверьте, что выбрана папка расширения, а не папка выше. | The folder has too many files. Check that you chose the extension folder and not the one above it. |
| `error.FOLDER_NESTED_EXTENSION` | Внутри папки лежит ещё одно расширение ({path}). При обновлении оно пропало бы. Вынесите его в отдельную папку. | There is another extension inside ({path}). An update would delete it. Move it to a separate folder. |
| `host.pick.install` | Куда положить расширение {name} | Where to put the {name} extension |
| `host.pick.connect` | Папка, из которой браузер загружает {name} | The folder your browser uses for {name} |
| `host.running` | Extension Hub уже открыт. | Extension Hub is already open. |
| `host.webview` | Для окна нужен Microsoft Edge WebView2 Runtime. Без него здесь можно только подключить папку расширения. | The window needs Microsoft Edge WebView2 Runtime. Without it you can only connect an extension folder here. |
| `host.setup.choose` | Выберите расширение и папку, которую загрузили в браузер. | Choose an extension and the folder you loaded into the browser. |
| `host.setup.browse` | Обзор… | Browse… |
| `host.setup.connect` | Подключить | Connect |
| `host.setup.done` | Расширение {name} подключено. Откройте его в браузере один раз. | The {name} extension is connected. Open it in the browser once. |
| `host.windowFailed` | Не удалось открыть окно Extension Hub: {reason} | Could not open the Extension Hub window: {reason} |
| `host.uninstalled` | Браузер больше не запускает Extension Hub. Папки расширений и их настройки остались на месте. | The browser no longer starts Extension Hub. Extension folders and their settings stayed in place. |
| `host.removed` | Extension Hub удалён. Расширения остались в своих папках и работают, но больше не обновляются. | Extension Hub has been removed. Extensions stay in their folders and keep working, but they no longer update. |
| `host.removed.partly` | Браузер больше не запускает Extension Hub, но некоторые его файлы заняты. Их можно удалить позже: {path} | The browser no longer starts Extension Hub, but some of its files are in use. You can delete them later: {path} |
| `host.removed.byHand` | Браузер больше не запускает Extension Hub, но macOS не дала убрать саму программу. Перетащите её в Корзину: Finder сейчас покажет, где она лежит. | The browser no longer starts Extension Hub, but macOS did not let the app be moved. Drag it to the Trash: Finder will show you where it is. |
| `host.removeFailed` | Extension Hub не удалён. {reason} | Extension Hub was not removed. {reason} |
<!-- texts:end -->
