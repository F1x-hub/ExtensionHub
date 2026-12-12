# Extension Hub

A Windows updater for Chrome extensions that are installed unpacked. It replaces
the extension folder with a signed release, rolls back when the replacement is
interrupted, and updates itself.

Today the code is MovieList Hub 1.2.2, moved here from the MovieList repository
with its history and without behaviour changes. It still builds as
`MovieListUpdater.exe` and still serves one extension. The hub that serves several
extensions is built from this starting point.

## Layout

| Path | What |
| --- | --- |
| `src/Updater` | the hub: native-messaging host, executor, self-update, hub window |
| `src/Updater/Hub/movielist` | MovieList theme files and icons embedded into the hub window |
| `tests/Updater.Tests` | tests of folder replacement, recovery, the signed catalog and self-update |
| `contracts/movielist-v1` | answers of the released 1.2.2 hub, recorded case by case |
| `tools` | the recorder and checker of those fixtures |

## Commands

.NET 10 SDK, Windows.

```
dotnet run --project tests/Updater.Tests/Updater.Tests.csproj --configuration Release
dotnet publish src/Updater/MovieListUpdater.csproj -c Release -o <folder>
node tools/record-v1.mjs --exe <folder>\MovieListUpdater.exe --work <empty temp folder> --check
```

The last command compares a built hub with the released 1.2.2 on every recorded
case. See `contracts/movielist-v1/README.md`.
