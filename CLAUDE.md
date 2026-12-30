# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What MatDrive Desktop is

A **Dropbox-like sync client** for **MatDrive** for Windows, macOS and Linux: a folder on the computer (`%USERPROFILE%\MatDrive`, `~/MatDrive`) that is always the same
as the person's **My Drive**, on a **MatCloud** (`https://matcloud.info` or self-hosted; the Drive module there is MatDrive, app id `drive`) or on a **standalone
MatDrive** (sibling repository `../MatDrive`). **Tray-first**: started at sign-in with `--autostart`, hidden in the tray / menu bar; the window (Übersicht,
Dateien, Aktivität, Auswahl, Einstellungen, Info) is opened from there. Sharing (links, people), old versions and the whole drive are in the app ("Dateien")
and – Windows "Im Explorer", macOS File Provider – in the Explorer's / Finder's context menu. The spec is [docs/DESIGN.md](docs/DESIGN.md) (owner, 14.12.2026). Product name in the UI:
**MatDrive** ("MatDrive Desktop" only under Info). UI in **German and English** (MatDesign docs/LANGUAGES.md): the system decides, the setting Sprache/Language
(Einstellungen › Allgemein) overrides it at the next start; code, comments and identifiers English.

Stack: **.NET 10**, C#. Desktop: **Avalonia 11.3** with **MatDesktop** (the desktop toolkit of MatDesign), SQLite (Microsoft.Data.Sqlite, the state database).
The app follows MatDesign's rules DESK, TRAY and SETUP. The scaffolding (setup, updates, autostart, tray, self test, snapshots, CI, branding pipeline) comes from
ThixGlide. Accent **#8e24aa** (MatDrive's violet); the logo is MatDrive's (`branding/` = copies of `../MatDrive/docs/logo`).

The **macOS File Provider** (`macos/`: the Swift extension and the helper `matdrive-fpctl`, `scripts/release-macos.sh`, the signed release built on `mac-mini`)
is used by the app when the bundle carries a signed helper (**File Provider mode**, below); the CI's macOS build is the unsigned fallback that syncs the
plain folder `~/MatDrive` with this engine. Never edit `macos/` Swift code from the Windows side without the Mac to build it.

## How it works

- **Servers and sign-in** (`Business/AccountService`): one API, `/api/v1/drive` (`Drive/DriveClient`; MatCloud's `DriveContract` = MatDrive's AppApi). `DetectAsync`
  asks the address what it is: `/api/health` says `matcloud` → MatCloud; `/api/v1/drive/info` (`product: MatDrive`) → a standalone MatDrive (with `deviceSignIn`);
  `/api/health` says `matdrive` without the info → an older MatDrive (app password by hand). **Sign-in in the browser** for both: MatCloud's device link
  (`Infrastructure/CloudClient`, app `drive` – the token is a Bearer token), MatDrive's `device/start` + `device/poll` (→ an app password "MatDrive · <computer>",
  HTTP Basic with the e-mail, headers `X-Device-Name` and `X-App: matdrive`). The secret is kept by `SecretService` (DPAPI in settings.json / Keychain), key
  `account:<AccountSettings.Key>`. MatLauncher's hand-over (`CloudHandoff`, app `drive`) signs in without the browser. Signing out keeps the folder, removes
  the secret and the state database (and logs a MatCloud device out). **Signing in again** ("Neu anmelden" after the sign-in expired) does NOT sign out: the same account keeps folder,
  selection, setup, state database and cloud folder (`AccountService.CompleteAsync`); another account signs the previous one out first.
- **The sync engine** (`Sync/`, one `SyncEngine` per account and folder, an object – the tests run two against one server): `StateDb` (`<data>/sync-<key>.db`:
  `Item` = the **base** of the three-way comparison, `Remote` = the mirror of the server, `Upload` = uploads in pieces to resume, `Meta` = the cursor),
  `RemoteTree` (paths from the mirror; orphans = removed; ignored, refused and case-colliding names left out with an error; folders not selected excluded),
  `SyncPass` (one pass, see below), `SyncRules` (`IgnoreRules`, `NameRules` incl. `ConflictName`, `SyncPath` – '/' paths, NFC, case-insensitive on Windows/macOS).
  - **Remote side:** the feed (`DriveContract.Changes`, contract 1.33.0) from the stored cursor into the mirror (a reset empties the mirror and lists from
    the start); a server without the feed (404) is listed recursively every 5 minutes (`ListInterval`). The **push**: one `changes/wait` request open all the
    time (`RunWaiterAsync`) – a change kicks a pass.
  - **Local side** = `ILocalReplica` (see below): a full scan every pass (metadata only; SHA-256 only when needed), the watcher (debounced 1.5 s; its renames are
    hints for move detection), a pass every 30 minutes anyway.
  - **A pass:** (1) feed → mirror, quota (2) moves on the server applied here by id (folders first, the subtree along) (3) moves here found (watcher hints, a
    folder by its set of children names, a file by size + SHA-256 of a vanished base file) and applied there (rename/move by id; missing parent folders made)
    (4) per base item: changed only there → download; only here → upload with `If-Match: <base ETag>`; both → equal SHA-256 = adopt, else **conflict copy**
    (the local file is renamed `Name (Konflikt von <Computer> <yyyy-MM-dd HHmm>).ext` and uploaded as new, the server's version takes the name); gone here →
    trash on the server (unless it changed there: downloaded again); gone there → `Recycle` here (unless changed here: uploaded again as new); new on either
    side → download / upload / adopt when the bytes are equal (5) the **mass-delete guard** (more than 50 deletions, or ≥ 10 and more than 25 % of the files):
    deletions are held, `Status.MassDelete` asks, `AnswerMassDelete(true)` deletes in the next pass, `false` restores (downloads / re-uploads) (6) folders, conflict
    copies, transfers (4 at once, small first), deletions last. A pause ends a running pass and one just starting
    (`SyncEngine.BeginPass` and `SetPaused` in one lock: saving the setting kicks a pass right before the pause) and no further transfer begins.
  - **Transfers:** downloads go to `name.<etag>.matdrive-part` (resumed with a range when a part of the same version is there), checked against the SHA-256,
    then replace the target at once (mtime = the server's); a target changed meanwhile → `LocalChangedException` → conflict copy. Uploads ≤ `SimpleUploadLimit`
    (64 MB) in one request (`POST files` / `PUT content` with If-Match), larger ones through `uploads` in the server's chunk size, the upload id kept in the
    state database (resumed after a broken connection or a restart). A file written less than 2 s ago (`StableFor`) or locked by another program waits.
  - **Errors:** an item error is noted (`Problems`, a line in Aktivität once) and skipped; 412 → conflict copy; 409 on a new file → retried after a listing; 507 →
    uploads paused until the quota has room again (`QuotaRecheck`); 401 → confirmed by a fresh request (`GetQuotaAsync`), then `SignedOut` (the app marks the
    account `IsExpired`; the secret is only removed when the person signs out); network errors → state Offline, retry with back-off (5 … 60 s).
  - **Selective sync:** `AccountSettings.Selection` (`Models/SyncSelection`) in one of two models – the switch **"Neue Ordner automatisch synchronisieren"**
    (`AccountSettings.SelectionMode`): **on** (`Exclude`, the default and every setting of 0.1.6 and older – the migration is the default value) =
    `ExcludedFolderIds`, the **minimal set of excluded folders** (the top-most unticked ones): everything else syncs, also folders that appear later anywhere
    outside an excluded folder (like Dropbox); **off** (`Include`) = `IncludedFolderIds`, the minimal set of fully ticked folders: the folders above them are
    partial (synced, their loose files too), a folder that appears later inside a ticked folder syncs, one beside them (at the top, in a partial folder) does not.
    Loose files at the top are always synced. `RemoteTree` honours both at any depth (a folder *holds* Decide / Everything / Nothing); a folder made or moved
    here at the top or into a partial folder while the switch is off is included by the engine (`SyncOptions.IncludeFolder` → `SettingsService.IncludeFolder`,
    kept in memory by the engine until the settings name it), so it is not deselected right after its upload. A deselected folder's unchanged copies are
    removed here (they are on the server), changed and new files stay (not synced any more; `SyncEngine.UnsyncedLocalFiles(selection)` names them, Auswahl asks
    first); ticking it again downloads it. The tri-state tree: `Business/FolderSelection` (the same ticks in both models: unticking drops the ids below and marks
    the folder; ticking a folder inside an unticked one – exclusion model – or unticking one inside a ticked one – inclusion model – makes the marked folder
    above partial and marks the siblings on the way down instead, so "only `Projekte/A`" = `[other top folders, Projekte/B, Projekte/C]` or `[Projekte/A]`; a
    click on a partial folder ticks it fully; `SetMode` turns one model into the other with the same ticks after `FoldersToLoadForModeChange` – the folders
    inside every partial folder – are loaded; `Controls/FolderTree` has the switch under the tree, `SetModeAsync` loads them), loaded lazily by `IFolderSource` (`ServerFolderSource`: `GET /items?parentId=` folders first, page by page; `GET /items/{id}` ancestors
    so stored ids show as partial ticks at once; `ListFolderSource` for the sample), sizes by `FolderSizes` (`SelectedBytes(selection)`; the engine's mirror, else one listing
    of the feed from 0 / folder by folder).
  - **Bandwidth:** `BandwidthLimiter` (token bucket) per direction, shared by all transfers, from `AppSettings.Upload/DownloadLimitKilobytes`.
- **The local side is an interface: `Sync/ILocalReplica`**. `FullSyncReplica` keeps every file (plain folder, `FileSystemWatcher`, `.matdrive-part` downloads,
  `IRecycleBin` = `Platform/SystemRecycleBin`: SHFileOperation with undo / NSFileManager trashItemAtURL). **`PlaceholderReplica`** = the **Windows files on
  demand** (Cloud Files API, own interop in `Platform/Windows/CloudFiles/CldApi.cs`, no NuGet; docs/DESIGN.md "as built"): the folder is a cloud sync root
  (`CloudSyncRoot.Register`: `StorageProviderSyncRootManager` – works unpackaged –, fallback `CfRegisterSyncRoot`), `CfConnectSyncRoot` with FETCH_DATA (streams
  `/content` with a range into TRANSFER_DATA, 4 KB-aligned 1 MB pieces, progress, CANCEL_FETCH_DATA), NOTIFY_DELETE/RENAME (acknowledged, the engine decides);
  `PutFileAsync` makes/updates a placeholder (identity `v1|f|<id>|<sha256>|<etag>`, `PlaceholderIdentity`; dehydrated on a remote change with VERIFY_IN_SYNC,
  pinned files hydrated), `Scan` reports `LocalEntry.IsPlaceholder` (dehydrated – never uploaded) and `NeedsCommit` (a plain item in the root) and acts on
  Explorer's pins (pinned → download, unpinned → `CfDehydratePlaceholder`), **`Commit(path, base)`** (a no-op for the full sync; the engine calls it after uploads,
  adoptions, folders, moves and for `NeedsCommit`) converts/updates the placeholder and marks it in sync. The choice: `Business/FilesOnDemand.CreateReplica`
  (from `SyncService.Start`): `AppSettings.FilesOnDemand` (default on) = "Dateien bei Bedarf", off = "Alle Dateien herunterladen" (the root pinned); the full
  sync with a note (`CloudFilesRules.Decide`: Windows < 1809, not NTFS, network drive, or the registration throws). `FilesOnDemand.Release` at sign-out and
  folder change, `ReleaseAll` in `InstallService.Uninstall`: files only online deleted, the rest reverted to plain files, the sync root unregistered
  (`AccountSettings.SyncRootPath` remembers it). Tests never register a sync root (`FilesOnDemand.DisabledForTests`) except `CloudFilesTests` behind
  `MATDRIVE_TEST_CFAPI=1` (a temp folder, unregistered in `finally`).
- **macOS File Provider mode** (`Business/FileProviderMode` + `FileProviderSession`, `Platform/Mac/FileProviderControl` = the helper's CLI, macos/README.md):
  when `MatDrive.app/Contents/MacOS/matdrive-fpctl` exists and `info` succeeds (signed with the app group), `SyncService.Start` runs no engine: the session
  writes `account.json` (`set-account` on stdin), `add-domain <account key> <user>`, lists the feed once, keeps `changes/wait` open and calls `signal` on
  `changed` (activity from the feed, kind `Changed`), asks `list` while `userEnabled` is false (`SyncService.FinderNeedsEnabling`: Übersicht card + tray item
  opening `FileProviderMode.SettingsUrl`); `SyncService.Folder` = the domain's folder; sign-out → `remove-domain` + `clear-account`. Tests use `FakeFpctl`
  (`FileProviderMode.ControlForTests`), never the real helper.
- **How MatDrive appears ("So erscheint MatDrive auf diesem Computer", `AppSettings.Integration`, `Business/IntegrationService`):** **`Integrated`** "Im
  Explorer / Finder (empfohlen)" (the default: Windows' cloud folder – files on demand or every file –, macOS' File Provider when the signed app has it, else the
  plain folder), **`PlainFolder`** "Normaler Ordner" (the full sync into a plain folder, no shell integration: `FilesOnDemand.CreateReplica` registers no sync
  root, `SyncService.Start` adds no File Provider domain even when the helper exists), **`AppOnly`** "Nur in der App" (no local folder, no engine: only
  `AppFiles`). Chosen in the setup's first step and in Einstellungen › **Einbindung** (the tab was "Ordner"); `SettingsService.Update` never changes it –
  only `IntegrationService.ChangeAsync` (after `Describe`: the confirm dialog's words, what is downloaded, a space warning, files not uploaded) and the setup.
  Switching: Explorer → Normaler Ordner downloads what was only online first (the sync root stays with the root pinned while `FilesOnDemand.ReleasePending`;
  `SyncService` looks every 15 s / at "Aktuell" with `PlaceholderReplica.CountOnlineOnly` and restarts, then `CreateReplica` releases it; a release that
  removed files resets the state database, else they would look deleted here); File Provider → Normaler Ordner removes the domain and syncs the account's
  folder from scratch; Normaler Ordner → Explorer converts (`PlaceholderReplica` commits the plain files), on macOS the domain is added and the plain folder
  stays; anything → Nur in der App asks what happens to the folder (`FolderAfterAppOnly`: keep – Windows: released, what was only online goes – or the system's
  trash), deletes the state database; Nur in der App → a folder opens the setup with the choice preset (`SetupCoordinator.Show(owner, integration)`: folder,
  selection), `ChangeAsync` checks the account's folder (merged) and starts from scratch. Another folder in the settings (`SyncService.ChangeFolderAsync`) also
  starts from scratch (the base of the old folder means nothing in the new one).
- **Files in the app (`Business/AppFiles`, `SyncService.Files`, every mode while signed in and set up – the "Dateien" page uses it):** `ListAsync(folderId)`,
  `OpenAsync(itemId | DriveItem)` → `OpenedFile(Path, ItemId, FromCache, IsOffline)` = downloaded into `<data>/cache/<account key>/<item id>/<name>` (a part file
  `name.<etag hash>.matdrive-part` resumed with a range, SHA-256 checked; the copy is used again while the server has that version or while it has a change
  here; offline the last copy), `UploadNewAsync(localFile, folderId)` (a free name), `Files`/`CacheBytes`/`PendingChanges`, `Cleanup()` (LRU above
  `AppSettings.AppCacheLimitMegabytes`, default 5 GB; never a changed file or one opened in the last 10 minutes), `Clear()` ("Leeren"), `Discard` at
  sign-out (changes not uploaded go into the trash). A watcher + a look every 30 s (`SyncOnceAsync`): a file saved there goes up with `If-Match` of its
  version (in pieces above 64 MB); 412 → the person's version goes up as `Name (Konflikt von <PC> …).ext` next to the original and the file follows the copy;
  404 → up again under its name (its folder or the top); 507/errors wait; offline → `Offline – n Änderungen warten`; 401 confirmed → signed out; a file a
  program wrote back after a clean-up (not in `index.json`) goes up as a conflict copy. In "Nur in der App" its status is MatDrive's ("Nur in der App – nichts
  wird abgeglichen", the space every 10 minutes), its activity joins Aktivität; there is no pause (`SyncService.IsPaused` is false).
- **"Dateien", "Freigeben", "Versionen" (`Business/FilesService`, docs/DESIGN.md "Dateien, Freigeben, Versionen"):** the page `Pages/FilesPage` (every mode;
  the first page in "Nur in der App") browses My Drive (path links, folders first, icons by type, "Hier" = `SyncService.LocalStates` → `SyncEngine.LocalStates`
  in the folder modes), searches (`/search`), Zuletzt / Mit Stern / Papierkorb, and acts: Öffnen (the local file when it is here, else `AppFiles.OpenAsync`),
  Hochladen (picker and drag & drop, folders too), Neuer Ordner, Freigeben …, Link kopieren (`FilesService.LinkAsync`: the first link or a plain new one),
  Versionen …, Mehr (Herunterladen, Umbenennen, Verschieben – `Dialogs/FolderPickerDialog` –, Stern, Im Ordner zeigen, Im Browser öffnen = `webUrl`), In den
  Papierkorb; trash: Wiederherstellen, Endgültig löschen; the right-click menu (`MenuEntries`), keys Enter/F2/Entf/Strg+C/Rücktaste. **Smooth** (docs/DESIGN.md
  "A smooth explorer"): the list is `Controls/FileList` (virtualized `ListBox` + `VirtualizingStackPanel`, recycled `FileRowView`s, no pager; `FileRow` per item id,
  `SetRows` updates in place; sortable headers – no sort in the toolbar, "Sortieren nach" in the right-click menu; the thin loading line; drop highlight/pill; rename in place;
  `Density` Kompakt (default, flat 32 px rows with hairlines, `CompactRowTheme` on MatCardRow's states) | Normal (the cards) from `AppSettings.FileListDensity`
  = Einstellungen › Allgemein › Dichte; the wheel: a notch = `WheelSettings.ScrollLines()` rows (SPI_GETWHEELSCROLLLINES, else 3) gliding on animation frames,
  a fraction (touchpad) at once in proportion) – `DataTable` stays for Aktivität and the dialogs; messages: results float in `Controls/Snackbar` over the foot
  of the list (8 s, Rückgängig, never moving the rows), errors in the `InfoBar` (`FilesPage.Notify`); the toolbar `ListToolbar(oneLine: true)` (the search gives
  way, the count never cut);
  `Business/FolderCache` (stale-while-revalidate per account, `FolderView` with the "Hier" states, invalidated by `FilesService`'s actions and
  `SyncService.ActivityAdded`, cleared at sign-out), `FilesService.LoadFolderAsync`/`CachedFolder`/`PrefetchAsync` (subfolders' first page), `FileListRules`
  (sort, type-ahead, `DropProblem`, `NavigationHistory`); back/forward (Alt+←/→, XButton1/2), Strg+A, Strg+X/V (cut/paste; files of the system's clipboard →
  upload, `Ui.ClipboardFilesAsync`), F2 inline. Drag & drop: in (list / folder row / crumb → `PlanUpload` + `UploadAsync(plan, …, progress, uploaded, ct)`, the
  `UploadStrip` with Abbrechen, `AppFiles.UploadNewAsync` names a renamed upload in the activity), inside (rows → folder row / crumb: move with "Rückgängig" =
  `MoveBackAsync`, Strg/⌥ copy = `CopyAsync` → `DriveClient.CopyAsync`; the format `matdrive-rows`), out (`PrepareExportAsync`: local file, the cache, folders
  downloaded into `<data>/cache/export`; ≤ 200 MB; Windows `Preferred DropEffect = Copy`). `Dialogs/ShareDialog`
  (Link | Personen; `FilesService.LinkRequest` checks password ≥ 6, the day, upload for folders, the note; the address label by `ServerKind`), `Dialogs/VersionsDialog`
  (open a read-only copy "Name (Version 3).ext" in `<cache>/versions`, Speichern unter, Wiederherstellen), `Dialogs/InputDialog` (a name with its error).
  The snapshots and the sample use `SampleDrive` (Anna's drive as an `HttpMessageHandler`, `SampleView.Drive`). Pickers and the clipboard have test seams in `Ui`.
- **Commands from the Explorer and Finder (`Business/AppCommands`):** `--share|--copy-link|--versions|--open-web "<path>"` and `matdrive://<action>?id=<item>`.
  Windows: `Platform/Windows/ShellMenu` writes classic verbs (`HKCU\Software\Classes\*\shell\MatDrive` and `Directory\shell\MatDrive`, a cascading menu,
  `AppliesTo` = `System.ItemPathDisplay:~<"<folder>\"`) through `IClassesRegistry`; `Business/ShellIntegration` registers it from `SyncService.Start` (Windows +
  Integrated + engine), removes it in other modes, at sign-out and uninstall (tests: `ShellIntegration.RegistryForTests` = `FakeRegistry`; never the real registry;
  a run with `MATDRIVE_DATA_DIR` skips it). `MatSingleInstance.SecondStart` hands the arguments to `App.HandleCommandAsync`, which finds the item by its path
  (`SyncService.ItemAt` → `StateDb.FindBaseByPath`) and opens the dialog / copies the link with a notification / opens the browser. macOS: the extension's
  `FinderActions.swift` writes `requests/<id>.json` into the app group container and opens `matdrive://…` (`CFBundleURLTypes` from the mac scripts); the app
  handles the address (`IActivatableLifetime`, `ProtocolActivatedEventArgs`) or the file (`Business/FinderRequests`, polled every second in File Provider mode),
  whichever comes first, once.
- **The setup ("Einrichtung", `Business/SetupService`, `Setup/SyncSetupWindow`, `Setup/SetupCoordinator`):** after the first sign-in and after signing in to
  another account (`AccountService.Complete` sets `AccountSettings.SetupCompleted = false`; the same account signed in again keeps its value) **nothing
  syncs** until it is done: `SyncService.Start` refuses, the state is `SyncState.SetupRequired` ("Einrichtung nicht abgeschlossen": title bar, Übersicht
  card "Einrichtung fortsetzen", tray item and a ring-with-dot tray picture). `null` = settings of 0.1.4 and older → counts as done (updates never
  interrupt a running installation). Steps in MatDesktop's setup-window look (header, Schritt n von m, footer: primary, Zurück, Später), following the first choice: **So erscheint MatDrive** (`IntegrationService.Options`; "Nur in der App" leaves only the summary), **Ordner**
  (`FolderRules.Check`: full path, not a drive, not the data folder, not a system folder – Windows, programs, ProgramData, AppData, ~/Library, /System …,
  inside or around –, not the home or the folder of all homes itself, not inside or around another cloud's folder – OneDrive env vars, Dropbox, iCloud,
  Google Drive, `CloudSyncRoot.ForeignRoots` –; a folder that is not empty is merged (equal files adopted by SHA-256, the rest uploaded); Windows: the
  note when the drive cannot do files on demand), **Was synchronisieren** (Alles / Nur ausgewählte Ordner with `Controls/FolderTree` and its switch "Neue Ordner automatisch
  synchronisieren"), Windows "Im Explorer" only **Dateien bei Bedarf / Alle Dateien herunterladen**, **Zusammenfassung** (folder, "n Ordner: …", `SetupService.Estimate`: what is downloaded –
  0 with placeholders – against `FolderRules.FreeBytes`, a warning when it does not fit) → "Synchronisierung starten" = `SetupService.Complete(plan)`
  (`SettingsService.ApplySetup`; under LockConfiguration only the flag) + `SyncService.RestartAsync`. macOS File Provider: only an explanation step
  ("MatDrive im Finder") and the summary. The installer stays generic (MatLauncher knows only its switches; nobody is signed in at install time).
- **The app's sync** (`Business/SyncService`, static): the engine of the signed-in account (or the File Provider session), `Status`/`Activity`/`RecentChanges`, Pause (30 min / 2 h / bis morgen
  06:00 / until Fortsetzen: `AppSettings.PausedUntil`, a timer resumes), the limits, the answer of the guard, `FolderSource` (the tree of Auswahl and the setup), `FolderSizes`/`FolderSizesAsync`, `UnsyncedLocalFiles`, `IsAppOnly`, `Files` (AppFiles), `ChangeFolderAsync`, `DeleteStateDb`. `SampleForSnapshots`
  shows `SampleData` instead of an engine (snapshots, UI tests, self test).
- **Tray-first** (`App.Start`): `--autostart` (sign-in, `AutostartService`) and `--tray` (after the setup and an update) start hidden – except the very first start
  (`AppSettings.WindowShownOnce`: the window opens once, on the sign-in page when nobody is signed in – the sign-in then opens the setup; a start with the setup still open shows it again) and after an update asked for in the window. The installer
  option **"Beim Anmelden starten" is on by default** (`src/MatDriveDesktop.Core/installer.json` `autostart.default: true`; CI puts it into the update manifest as
  `installer`, MatLauncher's install dialog reads it and passes `--autostart=yes|no`). The tray (`Tray/TrayIcon`, MatDesktop's `MatTray`): TRAY-01 order with
  MatDrive's own items – MatDrive-Ordner öffnen, Im Browser öffnen, (Anmelden …), the last 5 changes (a click shows the file), Pausieren 30 Minuten / 2 Stunden /
  bis morgen or Fortsetzen; "Nur in der App": the state "Nur in der App", no folder item, no pause, a change opens the window (also the Übersicht: "Nur in der
  App" / "Kein Ordner", no Ordner-öffnen, Jetzt-abgleichen or Pause buttons; the title bar opens the Übersicht). The icon (`Tray/TrayIcons`): the mark with the state as a dot at the bottom right with a sign cut out (check, turning arrows – 4
  pictures while syncing –, pause, dash = offline, ! = error, ring = not signed in, ring with a dot = setup not done), coloured on Windows, a template image (black) on macOS, drawn at run time.
  Notifications only for what the person did not cause (TRAY-04): sign-in expired, mass delete waiting, space full, files arrived (opt-in).

## Build / run / test

- `dotnet build MatDriveDesktop.slnx` – expected: 0 warnings, 0 errors. On Windows the projects target `net10.0-windows10.0.19041.0`, elsewhere `net10.0`
  (`DesktopTargetFramework` in `Directory.Build.props`).
- `dotnet test tests/MatDriveDesktop.Tests` – never the real settings, Keychain, registry, network, system trash or a real sync folder: `TestData` gives every
  test its own data folder, a token store in memory, no policies, no browser, system folders of its own (`FolderRules.*ForTests`: the temp folder lies in
  AppData / /var) and `FinishSetup()` (a test that starts `SyncService` after a sign-in must finish the setup first). `EngineTests` run the engine against `FakeDriveServer` (the API in memory: items,
  versions/ETags, If-Match 428/412, 409, uploads in pieces, 507, 401, the feed with reset, the wait, device sign-in) with real folders in the temp folder:
  both ways, adopt equal files, conflicts (also 412 between plan and upload), moves both ways (files, folders), deletes into the trash both ways, the guard
  (restore / delete), ignored and refused names, chunked upload resumed after a break and a restart, a download resumed from its part file, 507, 401, offline,
  feed reset, no feed, selective sync (also without "Neue Ordner automatisch synchronisieren": new folders beside the chosen ones stay away, inside
  them they come, folders made or moved here are included), restart on the state database, the loop picking up changes on its own, pause. `AccountTests` (detection, browser
  sign-in of a MatDrive, app password, SyncService start/pause/sign-out, folder rules, policy), `SetupTests` (the tri-state ticks → exclusions and inclusions: only A, A and B, nested partial, everything,
  nothing, the same ticks when the tree opens again, the switch both ways, sizes of an inclusion, 0.1.6 settings migrated, a setup without new folders end to end; the server's folders page by page and their ancestors; sizes from the feed / folder by folder; the
  estimate; the folder rules; the setup flag: no engine before it is done, 0.1.4 settings count as done, the same account keeps it, LockConfiguration;
  files not uploaded named before a deselection and kept), `SetupUiTests` (the wizard against `FakeDriveServer` step by step: a system folder refused, a
  full folder merged, "only Projekte/A" in the tree, all files, the summary and its warning, then the engine; closed early: title bar, card, tray; every
  step light/dark), `UiTests` (headless pages light/dark, keys, the guard, sign-in,
  Auswahl (the tree, its partial ticks, arrows/space/enter), Aktivität, snapshot, word mark, version, tray menu and pictures, no own colours, the copies unchanged), `PlatformTests` (setup, autostart, updates),
  `FilesTests` (the client's sharing and version calls against `FakeDriveServer` – links, people, versions, trash, star, search –, `FilesService` checks and
  lists, a version opened read-only, uploads of folders, `SyncEngine.ItemAt`/`LocalStates`, `AppCommands`, the single instance forwarding `--share`, Finder request
  files, the context menu against `FakeRegistry` and its registration by mode / sign-out), `FilesUiTests` (the page: list, Enter into a folder, open through the
  cache, files dropped, F2 rename with the error at the name, Entf + confirm, the trash and restore, Strg+C, search, the menu; Freigeben: password too short,
  a link with password + expiry made/copied/changed/deleted, a person added/changed/removed, "Niemand …" at the address; Versionen: open read-only, restore;
  the folder modes' "Hier" column and the Explorer's command through `App.HandleCommandAsync`; the sample light/dark), `FileListTests` (the listing cache:
  kept, invalidated by own actions, a prefetched page never over a complete listing, the oldest going, cleared at sign-out; the prefetch; an upload's progress,
  a name conflict in the activity, cancelled; copies and the move back; the drag out – local, the cache, a folder downloaded, the limit; sort, type-ahead, drop
  rules, back/forward), `FileListUiTests` (5,001 rows: realized containers ≤ 60, the first paint timed, a refresh in place keeping selection and offset, back /
  forward by Alt+←/→, XButton1 and Rücktaste keeping the place; a folder seen before shown at once and updated in place; type-ahead and the headers; files dropped
  onto a folder row, a crumb, the list – with a folder, a name conflict, the strip and Abbrechen; rows dragged onto a folder row / crumb – moved, Rückgängig,
  copied with Strg/⌥, a folder onto itself refused; cut/paste and a paste of the system's files; a wheel notch = the system's rows (3) gliding, a touchpad
  step at once; compact rows 32 px flat / Normal the cards, the selection and drop target in the accent's tokens; a message floating over the list without moving
  it and fading; the toolbar on one line at 880 and 760 px with the count whole; "Sortieren nach" in the right-click menu),
  `AppFilesTests` (open into the cache and again from it, a range resume, an edit up with If-Match, 412 → conflict copy that the file follows, deleted there →
  up again, offline, the cache limit, a stray file, sign-out into the trash, a new file with a free name), `IntegrationTests` (→ Nur in der App kept / trashed,
  back to a folder merged, Explorer ↔ Normaler Ordner, the policy, the setup with Nur in der App, another folder from scratch), `IntegrationUiTests` (the
  switch in Auswahl, Nur in der App in Übersicht/title bar/tray/Einbindung, the setup with Nur in der App and a plain folder),
  `UpdateChannelTests`, `FileProviderTests` (the macOS File Provider mode with a fake `matdrive-fpctl` against `FakeDriveServer`), `CloudFilesTests` (identity, mode decision, pins, callback paths, 4 KB pieces, settings words; with **`MATDRIVE_TEST_CFAPI=1`** on
  Windows four tests against the real Cloud Files API in `%TEMP%`: WinRT and Cf registration, hydration/pins/dehydration/uploads/deletes/renames, the app's
  conversion of a full-sync folder, "Alle Dateien herunterladen" and the release at sign-out, Explorer → Normaler Ordner (what was only online downloaded
  first, then released) → Explorer → Nur in der App – run it locally after touching `PlaceholderReplica`).
  `MATDRIVE_SCREENSHOTS=<folder>` keeps screenshots of the UI tests.
- **UI tests** (`[AvaloniaFact]`) run on the UI thread, so the app goes on only when the test lets it: through `Settle`, `WaitUntil` and `RunFor` of `UiLoop`
  (`using static MatDriveDesktop.Tests.UiLoop;`), never through a pump of their own. `Dispatcher.RunJobs` looks at the timers only after a job it ran: in a
  window at rest no `DispatcherTimer` fired. `TestData` begins and ends every test: it waits until the app of the UI test before is gone, and closes the windows
  a test left (`UiTestApp`; `UiTestAppTests` holds both). Every step that runs tests has `timeout-minutes` and `--blame-hang-timeout` (`WorkflowTests`): a test
  that hangs is named and ends the job.
- **End-to-end check** (`LiveServerTests`, skipped unless `MATDRIVE_E2E_URL`, `MATDRIVE_E2E_EMAIL`, `MATDRIVE_E2E_PASSWORD` (an app password or the account's
  password) and for the browser sign-in `MATDRIVE_E2E_ACCOUNT_PASSWORD` are set): two engines against a real standalone MatDrive in a folder of their own
  (selective sync keeps the rest of the account away), the wait as push, the browser sign-in confirmed on `/Account/Apps/Link`. Never against Docker Desktop on the
  owner's PC: run MatDrive natively (`git archive` of `../MatDrive` dev into a scratch folder, `dotnet run --project src/MatDrive` with
  `ASPNETCORE_ENVIRONMENT=Development`, `ConnectionStrings__Default`, `DataDirectory`) against a throwaway Postgres on ve-docker-2
  (`docker run -d --name mddesk-e2e-pg … -p 10.10.238.204:15562:5432 postgres:17`, removed afterwards); account `admin@example.com` / `Start12345` (the first
  registration). Passed on 14.12.2026 against MatDrive dev `ead9c7e` (feed, wait, device sign-in).
- **Snapshots:** `dotnet run --project src/MatDriveDesktop -- --snapshot docs/images [--language en]` draws every window headless (light, dark, 1x) from `SampleData` (Anna at
  matcloud.info, two transfers, the last changes, one refused name) with the clock 30.11.2026 14:32, version 1.0.0, computer ANNA-PC: `setup-*`,
  `main-{overview,files,files-drop,files-upload,activity,selection,account,folder,settings,about,folded,massdelete,apponly,apponly-settings,signin,signin-code,setuprequired}`,
  `wizard-{integration,folder,selection,files,summary,summary-apponly}`, `dialog-{share,share-people,versions}` (`SampleDrive`)
  (`files` Windows only; the free space pinned to 200 GB), `toast`, `tray-<state>-{windows,macos}`. A new page:
  add it to `Snapshot.cs` – and look at the pictures.
- `MatDrive.exe --self-test <report>` checks the published (trimmed) program: JSON (settings, manifest, drive API with enums by name, link requests, roles),
  SQLite (state database), the local side (scan, SHA-256, a download through a part file), install options, the commands (`--share`, `matdrive://`), token store,
  the Explorer menu written and removed in a registry key of its own (`HKCU\Software\MatDriveSelfTest`), COM shortcut, every window (Dateien with the sample
  drive, Freigeben, Versionen) and the tray pictures. CI runs it.
- `MATDRIVE_DATA_DIR=<folder>` runs an own instance with its own data (settings, state database). Set the folder in Einstellungen › Einbindung first.
- **The MatCloud contract** (`src/MatDriveDesktop.Core/MatCloud/`, 1.34.0: sharing, `webUrl`, versions with origin) is a COPY: never edit it here. Change it in MatCloud and copy it again with
  `node ../MatCloud/tools/contract-copy.js src/MatDriveDesktop.Core`; `UiTests.The_copy_of_the_MatCloud_contract_is_unchanged` holds it. Only the routes a
  standalone MatDrive has alone (device sign-in, info) are MatDrive Desktop's own (`Drive/DriveModels.cs`).
- **Texts: German and English.** Every text a person reads is a pair, German first: `T("Speichern", "Save")` / `F("{0} Dateien", "{0} files", n)` in
  `src/MatDriveDesktop` (global static using of `MatDesktop.MatLanguage`; `MatLanguage.T` in a generic class with a type parameter `T`), the same in
  `src/MatDriveDesktop.Core` (`CoreLanguage`; `CoreLanguage.T` in a generic method), `{mat:T Speichern, Save}` in AXAML, `Texts.Count(n, de1, deN, en1, enN)` for
  plurals. `App.ApplyLanguage` (in `App.Initialize`, from `AppSettings.Language`; `App.LanguageForTests` first) sets the cultures of the process; `Program.Main`
  starts with `MatRestart.WaitForPrevious`; "Jetzt neu starten" = `App.Restart`. Data stays as it is: the person's files and folders (also Anna's sample drive),
  the conflict-copy name on the disk and the server (`Name (Konflikt von <PC> yyyy-MM-dd HHmm).ext`), version copies `Name (Version n).ext`, part files,
  Cloud Files / File Provider identities, registry keys, the device name sent to the server, `installer.json`, logs and problem reports. The Explorer's context
  menu labels (MUIVerb) follow the language (written at each start); a new folder made in the app is "Neuer Ordner" / "New folder". The notification "Speicherplatz
  voll" reads `SyncStatus.QuotaFull`, never the message. Never change the German text of a pair without the tests (they read German: `GermanTexts` pins the words
  and de-DE formats; `MATDRIVE_TEST_SYSTEM_CULTURE=en-US` plays an English CI runner – run the tests once with it before a push); `LanguageTests` opens every
  page, settings tab, the setup's steps, Freigeben, Versionen, the sign-in and the tray menu in English and fails for a German word. Snapshots: `--language en`
  draws them in English (German without it); the self test runs in German.
- **MatDesktop** (`src/MatDriveDesktop/MatDesktop/`) is a COPY from MatDesign (0.6.8, `node ../MatDesign/tools/matdesktop-copy.js src/MatDriveDesktop` from its dev):
  never edit it here; `UiTests.The_copy_of_MatDesktop_is_unchanged`. The macOS menu of the program is MatDesktop's (`MatAppMenu.Install` in `App.Initialize`).
- Icons: `cd tools && npm install && node render-icons.js` renders `branding/*.svg` (copies of `../MatDrive/docs/logo`: `icon.svg` = matdrive-mark,
  `icon-bleed.svg` = maskable, `icon-tray.svg` = mono, `logo-full.svg`) into `branding/png` and `src/MatDriveDesktop/Assets` with Playwright's headless shell
  (never Edge/Chrome). The icon belongs to MatDrive (Matthix.Apps `docs/ICONS.md`): change it there, copy it here, render again.
- `scripts/package-macos.sh` builds the unsigned fallback `MatDrive.app`, the update zip and the dmg (ad-hoc signature). macOS cannot be run here:
  `docs/MACOS-CHECKS.md` lists what the owner checks on a Mac.
- **Linux** (x86-64): `scripts/package-linux.sh` builds `MatDrive-linux-x64.tar.gz` with its `install.sh` (no root, `~/.local/opt/MatDrive`; the
  app's own values in `scripts/linux-app.conf`), `scripts/smoke-linux.sh` installs and starts it on an empty desktop in the CI job `linux`.
  MatDrive is a plain folder there, every file lies on the computer: no placeholders, and "Normaler Ordner" is not offered a second time
  (`IntegrationOption.IsOffered`). The three scripts and `LinuxApp.cs` are COPIES from MatLauncher (`tools/linux`; package, places and limits: its
  docs/LINUX.md): never edit them here, change them there and run `node tools/linux/copy.mjs ../MatDriveDesktop`.

## Map

```
src/MatDriveDesktop.Core       (no UI) models, business layer (static classes), the drive client, the sync engine, infrastructure, platform code
  MatCloud/                    COPY of MatCloud's contract 1.34.0 (DriveContract incl. the feed, sharing, versions; MatCloudClient, device sign-in, CloudHandoff)
  Models/                      AppSettings (+ Integration, AppCacheLimitMegabytes; IntegrationMode; AccountSettings: kind, server, user, device, folder, SelectionMode,
                               Excluded/IncludedFolderIds, Selection, SetupCompleted, IsExpired; ServerKind), SyncSelection (+ FolderSelectionMode), BusinessException, InstallerConfig
  Drive/                       DriveClient (HTTP of /api/v1/drive, Bearer or Basic, ranges, If-Match, uploads, feed, wait, search/recent/starred/trash, star,
                               restore, delete, shares/links/people, versions; device sign-in, info; BandwidthLimiter),
                               DriveModels (DriveRoutes, standalone sign-in records, DriveCredentials, DriveApiException)
  Sync/                        SyncEngine (+ SyncOptions, PassResult, the loop, the waiter, status, activity), SyncPass (one pass), RemoteTree, StateDb,
                               ILocalReplica (+ IRecycleBin), FullSyncReplica, PlaceholderReplica (Windows files on demand), CloudFilesRules (+ PlaceholderIdentity,
                               LocalMode, the pure rules), SyncRules (IgnoreRules, NameRules, SyncPath), SyncModels (+ RemoteContent)
  Business/                    AccountService, SyncService, IntegrationService (+ IntegrationOption, IntegrationChange, FolderAfterAppOnly), AppFiles (+ AppFilesOptions,
                               CachedFile, OpenedFile), FilesService (+ FolderListing, LinkOptions, OpenResult, UploadPlan/Entry/Progress/Result, UploadedFile,
                               ExportResult), FolderCache (+ FolderView), FileListRules (+ FileSort, FileSortColumn, NavigationHistory), AppCommands (+ AppCommand), ShellIntegration,
                               FinderRequests, SampleDrive, SetupService (+ SetupPlan, SpaceEstimate), FolderRules, FolderSelection, FolderSource
                               (IFolderSource, ServerFolderSource, ListFolderSource), FolderSizes, FilesOnDemand (+ LocalModeText), FileProviderMode + FileProviderSession (macOS), SettingsService, SecretService, SampleData, AccessPolicy (LockConfiguration,
                               DisableCloud, DisableUpdates), AutostartService, InstallService, InstallerOptions, UpdateService, MacAppBundle
  Infrastructure/              CloudClient (MatCloud sign-in), SettingsStore, TokenStore (DPAPI / Keychain), AppPaths, AppInfo, AppClock, Log, ProblemReports, ProcessRunner
  Platform/                    SystemRecycleBin, FileSystemActions (+ Reveal), WindowActivation, WheelSettings, Windows/ShellLink, Windows/ShellMenu (+ IClassesRegistry,
                               CurrentUserClasses), Windows/CloudFiles (CldApi interop,
                               CloudSyncRoot registration), Mac/ObjC, Mac/MacTrash, Mac/FileProviderControl (matdrive-fpctl)
src/MatDriveDesktop            (Avalonia app, MatDrive.exe)
  App / Program                start-up, setup mode, single instance, tray-first, notifications, the sync started
  MainWindow                   MatTitleBar (the state in the middle: pause / resume / sign in), MatNav: Übersicht, Dateien, Aktivität, Auswahl; Einstellungen; foot: the
                               account, version = Info; Ctrl/Cmd+1…4, +, settings, +B fold; closing goes through CloseToTrayOrExit
  Pages/                       OverviewPage (tiles: state, space, account, folder; on its way; last changes; the guard's question; welcome; "Einrichtung fortsetzen"),
                               FilesPage (Dateien: the server's drive, actions, drag & drop in/inside/out, right-click menu, + UploadStrip), ActivityPage (DataTable,
                               filter), SelectionPage (the folder tree), SettingsPage (Konto | Einbindung | Bandbreite | Allgemein | Updates | Erweitert), AboutPage (Info)
  Tray/                        TrayIcon (MatTray, the menu), TrayIcons (the pictures of the states)
  Controls/ Dialogs/ Setup/    from ThixGlide: PageLayout, DataTable (Aktivität, dialogs), FileList (+ FileRow, FileRowView: the virtualized list of Dateien), ListToolbar, InfoBar, Snackbar, StatTile, TilePanel, ActionBar, IconLabel, FormErrors; ConfirmDialog,
                               ProblemReportDialog; MatDriveSetup (the Windows installer). Own: FolderTree (+ FolderTreeRow, TriStateCheckBox), ShareDialog (+ LinkRow,
                               PersonRow), VersionsDialog, FolderPickerDialog, InputDialog,
                               SyncSetupWindow (the setup after the sign-in) and SetupCoordinator (one at a time)
  TrayBehavior, UpdateCoordinator, UiWatchdog, Ui, Texts, Snapshot, SelfTest
tests/MatDriveDesktop.Tests    EngineTests, AccountTests, SetupTests, SetupUiTests, AppFilesTests, FilesTests, FilesUiTests, FileListTests, FileListUiTests, IntegrationTests, IntegrationUiTests, UiTests, PlatformTests, UpdateChannelTests, CloudFilesTests, FileProviderTests (+ FakeFpctl), LanguageTests, GermanTexts,
                               LiveServerTests; FakeDriveServer (+ shares, links, people, versions, trash, star, search), TestData (+ TestComputer, FolderRecycleBin,
                               FakeRegistry)
```

## Conventions

- **Microsoft C# coding conventions**, file-scoped namespaces, `_camelCase` fields, human-readable names, early returns, little nesting.
- **Models + business layer + frontend** (owner's rule): the UI never touches the state database, HTTP, files or the registry; every check (values, policies,
  the folder) lives in the business layer. Errors are `BusinessException(message, field)`; forms show them at the `MatFormField` whose `FormErrors.Field` is that
  field. Services are static classes; the engine is an object so that tests can run two computers.
- **Never log or sync a secret** (token, app password) or the content of a file; the log names paths and sizes.
- **Never lose data:** never a hard delete of something only the person has (the system's trash, the server's trash), never overwrite a local change (conflict
  copy), never rename silently.
- **Relational rules** (SQLite): PascalCase tables/columns; the state database is a cache of the sync (no sync ids, no tombstones): deleting it compares both
  sides from scratch and adopts equal files by SHA-256.
- **UI rules:** toolbar above lists, tables with `DataTable` (the files of "Dateien": the virtualized `FileList` in the same look), actions below, positive to negative; **colours only from MatDesktop's theme** (`Mat.*`); the one value
  MatDrive gives is its accent `#8e24aa` (`UiTests.No_window_writes_a_colour_of_its_own`). German texts in `Texts.cs` / the pages.
- **Platforms:** one code base; differences behind `OperatingSystem.IsWindows()/IsMacOS()`.
- Edit text files with the editor tools (UTF-8): Windows PowerShell 5.1 `Get-Content`/`Set-Content` double-encode umlauts.

## Versioning, branches, CI

- `Directory.Build.props` holds major/minor (**0.1**). CI sets `Channel`, `BuildNumber` (GitHub run number), `BuildDate`: release `0.1.42-20261215` (main),
  nightly `nightly-43-20261215` (dev), local `local-20261215` (everything else).
- Branches: `main` = release, `dev` = nightly. **Commits are authored by Matthias Schmoldt only – no co-author trailers, no other names, no "generated with" lines.**
- `.github/workflows/desktop.yml`: Windows (test, publish win-x64 single file = `MatDriveSetup.exe`, self test), macOS (test, publish osx-arm64 + osx-x64,
  `package-macos.sh` → the unsigned fallback dmg/zip), Linux (test, publish linux-x64, `package-linux.sh` → tar.gz, `smoke-linux.sh`), publish (manifest `matdrive-update.json` with `installer`, rolling releases `release-channel` /
  `nightly-channel`, versioned release `v<version>` on main). GitHub Actions must be enabled for the repository before the first push builds anything;
  `gh workflow run desktop.yml --ref dev` works before that.
- MatLauncher: catalog entry `matdrive` (`shortName` `drive`, repository `Real-TTX/MatDriveDesktop`, manifest `matdrive-update.json`, `cloud: true`); MatCloud app id
  `drive`; Matthix.Apps variant `MatDriveDesktop` (docs/DESIGN.md "Releases and the launcher").
