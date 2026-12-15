# MatDrive Desktop – design

A Dropbox-like desktop client for **MatDrive**: a folder on the computer that is always the same as the person's drive, a tray / menu bar icon,
started with the sign-in in the background. Windows and macOS. Decided by the owner on 14.12.2026 ("alles auf einmal und live").

## Names (Matthix.Apps `docs/NAMING.md`)

| What | Value |
| --- | --- |
| Product name everywhere in the UI | **MatDrive** ("MatDrive Desktop" only under Info) |
| Repository | `Real-TTX/MatDriveDesktop` (public, like the other desktop clients) |
| Executable / setup | `MatDrive.exe`, `MatDriveSetup.exe`; macOS `MatDrive.app` |
| Namespaces | `MatDriveDesktop`, `MatDriveDesktop.Core` (never `MatDrive.*`: that is the server) |
| Bundle id | `info.schmoldt.matdrive.desktop`; File Provider extension `info.schmoldt.matdrive.desktop.fileprovider` |
| Launcher id / MatCloud app | `matdrive` / `drive` (the app `drive` of MatCloud's contract; its device tokens reach `/api/v1/drive`) |
| Update manifest | `matdrive-update.json` in the GitHub release `release-channel` |
| Data folder | Windows `%LOCALAPPDATA%\MatDrive`, macOS `~/Library/Application Support/MatDrive` |
| Default sync folder | `%USERPROFILE%\MatDrive`, `~/MatDrive` (macOS with File Provider: `~/Library/CloudStorage/MatDrive-<account>`, managed by the system) |
| Accent | `#8e24aa` (MatDrive's violet), logo = MatDrive's (`MatDrive/docs/logo`) |

## Servers

The client speaks one API, `/api/v1/drive` (MatCloud's `DriveContract` = MatDrive's `AppApi`), to two kinds of server:

1. **MatCloud** (`https://matcloud.info`, also any self-hosted MatCloud): MatCloud's device sign-in in the browser (`/api/v1/devices/link` + `/poll`, as every
   Thix/Mat desktop app does – `MatCloudClient`), app `drive`. The Drive module there is MatDrive (`MatDrive.CloudModule`).
2. **A standalone MatDrive** (`https://drive.example.com`): sign-in in the browser too (new, below): MatDrive hands the device an **app password** named
   "MatDrive · <computer>"; the client then calls the API with HTTP Basic (address + app password) and `X-Device-Name` / `X-App: matdrive`.

What is synced: **My Drive** of the person (what `/api/v1/drive/items` lists from the top). Shared drives are not in the API yet (later).

## Server additions (MatDrive repo, `MatDrive.Web/Api`, so both hosts get them; MatCloud contract **1.33.0** mirrors them in `DriveContract`)

### Change feed

`GET /api/v1/drive/changes?cursor=<string>&limit=<1..1000, default 500>` →

```json
{ "cursor": "4711", "hasMore": false, "reset": false,
  "changes": [ { "id": 12, "removed": false, "item": { …AppItem / DriveItem… } },
               { "id": 13, "removed": true,  "item": null } ] }
```

- Every node of the person's drive carries a change number (a database sequence, set on every insert and update of the node – a trigger, so bulk updates and
  WebDAV count too). A change = the node's current state, ordered by number. The same node appears at most once per page (its latest state).
- `cursor` absent or `0`: everything from the start = a full listing of the live tree (trashed and deleted nodes are left out when starting from 0).
- `removed: true` = trashed, deleted forever, moved out of the person's drive, or no longer visible. Deleting forever leaves a **tombstone** (node id, drive,
  number, date) kept 90 days; a cursor older than the oldest tombstone horizon answers `reset: true` with a fresh cursor: the client lists from `0` again and
  removes what it no longer sees.
- Transactions commit out of order: the returned `cursor` never passes a change younger than a few seconds (those are delivered and delivered again next
  time); the client applies changes idempotently (same id + ETag + sha256 = nothing to do).
- Items carry `parentId` (null = the top of My Drive), `kind` (`Folder`/`File`, enums by name as everywhere in the API), `name`, `size`, `eTag`, `sha256`,
  `version`, `modifiedAt`, `modifiedBy` (the full `AppItem` / `DriveItem`; JSON camelCase, nulls left out except `"item": null` of a removed change).

As built (MatDrive.Module 1.4.0, 14.12.2026) – what the client must know beyond the above:

- **The cursor is an opaque string.** Mostly a number (`"4711"`); while the newest changes are younger than the settle time (5 s) it reads
  `"settled:delivered"` (`"4711:4720"`). Store it as it is, send it back as it is (URL-encode it), never parse or compare it.
- **Order:** changes come in the order of their numbers, not parents first: a child can arrive before its (new or renamed) parent, also across pages.
  Keep items whose parent is unknown until `hasMore` is false, then place them; an item whose parent stays unknown is an error of the pass.
- **Reset:** `{ "cursor": "0", "hasMore": true, "reset": true, "changes": [] }` – call again with `"0"`, mark everything known as unseen, apply the pages,
  remove what was not seen when `hasMore` is false.
- **`"0"` (or no cursor)** lists the live tree only; a later cursor (also `"0:<n>"`, a first listing that had not settled) also reports removed items, among them
  ids the client never saw (ignore them).
- **ETag alone is not enough:** saves that are merged into one version (WebDAV and editors within a few minutes) keep the version id (`eTag`) but change
  `sha256`, `size` and `modifiedAt` – compare `sha256` too.
- `limit`: 1 … 1000 (default 500). Wait `timeout`: 0 … 90 s (default 55, 0 = look once); the answer's `cursor` is the cursor the client sent. The wait also
  answers `changed: true` once the young changes of the last page settled, so one more `changes` call moves the cursor on.

### Waiting for changes

`GET /api/v1/drive/changes/wait?cursor=<string>&timeout=<seconds, max 90, default 55>` → `{ "changed": true, "cursor": "4711" }` as soon as a change beyond the
cursor exists, else `{ "changed": false, … }` after the timeout. The server checks the drive's highest change number (an index on drive + number) every ~2 s
(and at once when this process saved a node of that drive). The client keeps one such request open all the time (the "push"); a proxy that cuts it is fine.

### Browser sign-in for a standalone MatDrive

- `POST /api/v1/drive/device/start` `{ "app": "matdrive", "deviceName": "PC-TERMINAL" }` → `{ "deviceCode", "userCode", "verificationUrl", "interval", "expiresIn" }`
  (`verificationUrl` = `<public url>/Account/Apps/Link?code=<userCode>`, 10 minutes).
- The person signs in there (cookie, MatIdentity works) and confirms "MatDrive auf PC-TERMINAL verbinden"; MatDrive creates the app password
  "MatDrive · PC-TERMINAL" (replacing an older one of the same name).
- `POST /api/v1/drive/device/poll` `{ "deviceCode" }` → 202 `{ "status": "pending" }` / 200 `{ "status": "done", "email", "name", "appPassword" }` (once) / 410 expired
  / 403 refused (as built: 410 `{ "status": "expired", "message" }` also for an unknown or already fetched code, 403 `{ "status": "refused", "message" }`;
  400 `{ "message" }` for a body that is no JSON). `interval` is 3 s; both routes are rate limited (40 requests a minute per address, then 429). The page
  also takes the code typed by hand (`/Account/Apps/Link`, case and dash do not matter); *Account → App passwords* has a button "App verbinden".
- `GET /api/v1/drive/info` (anonymous) → `{ "product": "MatDrive", "version", "deviceSignIn": true }` – lets the client tell a MatDrive from a MatCloud
  (a MatCloud answers `/api/v1/info` with its own shape; the client tries MatCloud first).

## Sharing and versions (server)

For "Freigeben" (in the app and in the Explorer/Finder context menu), "Im Browser öffnen" and "Versionen". Built in MatDrive (`MatDrive.Web`:
`AppApiEndpoints.MapDriveAppSharing`, business layer `Services/Files/AppSharing.cs` over `ShareService`), so both hosts serve it: **MatDrive.Module 1.5.0**,
MatCloud contract **1.34.0** (`DriveContract.Shares`, `Links`, `Link`, `People`, `Person`; `DriveShares`, `DriveLink`, `DriveLinkRequest`, `DriveSharePerson`,
`DriveShareRequest`, `DriveShareRoleRequest`, `DriveShareRole`; `MatCloudClient.GetDriveSharesAsync`, `CreateDriveLinkAsync`, `ChangeDriveLinkAsync`,
`DeleteDriveLinkAsync`, `ShareDriveItemAsync`, `ChangeDriveShareAsync`, `RemoveDriveShareAsync`). JSON camelCase, nulls left out, enums by name; errors are
`{ "message", "field" }` in the language of the account (MatCloud: German).

**Who may:** only items of the person's own drive (My Drive) outside the trash – anything else (another person's item, also one shared *with* the person, or an
item in the trash) answers **404**, as the browser does. On MatCloud the sharing routes are for the devices of the app `drive` only: the office apps that are guests
of the Drive (write, calc, show, sync, pdf) get **403** (they open and save, they do not share); other apps 403 as everywhere. A standalone MatDrive allows them for
every app password. Every change is in MatDrive's activity, marked with the device (`… · PC-TERMINAL`; this holds for every route of the API now).

### Sharing of an item

`GET /api/v1/drive/items/{id}/shares` →

```json
{ "webUrl": "https://matcloud.info/Drive/drive/folder/12",
  "links": [ { "id": 5, "url": "https://matcloud.info/Drive/l/4f9c…32 hex…", "hasPassword": true, "expiresAt": "2026-12-31T22:59:59+00:00",
               "allowUpload": true, "allowDownload": true, "note": "Für Bert", "visits": 3, "downloads": 1, "createdAt": "2026-12-15T09:12:00+00:00" } ],
  "people": [ { "id": 9, "email": "bert@example.com", "name": "Bert", "role": "Editor", "createdAt": "2026-12-15T09:13:00+00:00" } ],
  "canShare": true }
```

- `webUrl`: the item in the browser (a folder opens in the explorer `…/drive/folder/{id}`, a file on its page `…/drive/item/{id}`); MatCloud: its public address +
  `/Drive`, standalone: MatDrive's public address. `links` newest first, `people` by name. `canShare` is always true for the person's own items (kept for later).
- The password of a link is never sent back (`hasPassword`). `expiresAt` null = always. `allowUpload` = a folder link that also takes files. `allowDownload` false =
  the link shows and previews but offers no download. `note` is the person's own note (at most 200 characters).

### Links

- `POST /api/v1/drive/items/{id}/links` `{ "password"?, "removePassword": false, "expiresAt"?, "allowUpload": false, "allowDownload": true, "note"? }` → **201** the link.
- `PUT /api/v1/drive/items/{id}/links/{linkId}` with the same body = **the whole state** of the link (send every field as it should be; `expiresAt` left out =
  always): a `password` left out or null **keeps** the one there is, `removePassword: true` takes it away, a `password` sets a new one → 200 the link (same `url`).
- `DELETE /api/v1/drive/items/{id}/links/{linkId}` → **204**; the address stops working at once.
- 400 with `field`: `allowUpload` for a file, `expiresAt` in the past, `password` shorter than 6 characters; a body that is no JSON: 400 without field. A `linkId`
  that is not this item's: 404. The browser's link page asks for the date as a day and stores the end of that day; the app sends an exact time (e.g. 23:59:59
  local time of that day, in UTC).

### People

- `POST /api/v1/drive/items/{id}/people` `{ "email": "bert@example.com", "role": "Viewer" }` (role `Viewer` or `Editor`, default Viewer) → **201**
  `{ "id", "email", "name", "role", "createdAt" }`. `id` names the sharing (not the person): use it for PUT and DELETE. The host finds exactly one person, never a
  list: a standalone MatDrive by the exact e-mail address (case does not matter), **MatCloud by the exact sign-in name** (mostly the e-mail address – name the field
  "E-Mail-Adresse oder Benutzername" on MatCloud). Errors: **404** `field: "email"` "Niemand hat ein Konto mit „…“." (nobody has it), **409** shared with them
  already, **400** the person themselves or an empty address.
- The person gets the browser's mail (who shared what, with the item's address) when the server sends mail (a standalone MatDrive with MatSMTP
  configured; MatCloud's Drive module sends none today) and the person did not switch it off.
- `PUT /api/v1/drive/items/{id}/people/{shareId}` `{ "role": "Editor" }` → 200 the person. `DELETE /api/v1/drive/items/{id}/people/{shareId}` → **204** (the
  sharing ends; the item leaves "Geteilt mit mir" of that person).
- A share holds for the item and everything below a folder; an Editor can save into the person's files (those versions name that person in `createdBy`).

### The item: `webUrl`

`GET /api/v1/drive/items/{id}` also answers `"webUrl"` (the lists do not): "Im Browser öffnen" of a file or folder. An item in the trash: a file still opens on its
page, a folder leads to the trash (`…/drive/trash`). Without the field (an older server) the client opens the top of the drive in the browser.

### Versions (checked, and what was added)

`GET /api/v1/drive/items/{id}/versions` → `{ "itemId", "versions": [ … ] }`, newest first:

```json
{ "id": 4711, "number": 3, "size": 2048, "eTag": "\"4711\"", "sha256": "…", "createdAt": "2026-12-15T09:00:00+00:00", "source": "PC-TERMINAL", "app": "matdrive",
  "isCurrent": true, "modifiedAt": "2026-12-15T09:04:10+00:00", "origin": "app", "createdBy": "Anna", "keepForever": false }
```

- As before: `eTag` = the version id in quotes (the same as `item.eTag` while it is current), `source` = the device that saved it (`X-Device-Name` / the MatCloud
  device name) or `"Web"`, `app` = its app (null in the browser), `size` and `sha256` of exactly that version, `isCurrent`.
- New (1.34.0): `modifiedAt` = when its bytes were written last – saves merged into one version (WebDAV, editors within minutes) keep `id`, `eTag`, `number` and
  `createdAt` but change `size`, `sha256` and `modifiedAt`; `origin` = how it came: `upload` (browser), `app` (the API for apps), `webdav`, `office`, `editor`
  (MatDrive's text editor), `restore`, `copy`; `createdBy` = the name of the person who saved it; `keepForever` = never thinned out (the browser sets it).
- `GET …/versions/{versionId}/content` → the bytes of that version with `ETag` = its eTag and `Last-Modified` = its `modifiedAt` (ranges work) – "Version
  öffnen/speichern unter". A version of a file in the trash is listed but its content answers 404 (restore the file first).
- `POST …/versions/{versionId}/restore` → 200 the item: the old bytes become a **new** version (`origin: "restore"`, `source` = this device); restoring the
  current version changes nothing. 507 when the space is full, 404 for a version of another file. The feed then reports the file with its new eTag, so the engine
  downloads it like any remote change (no special case in the client).
- Older versions are thinned out by the server after the days of its settings (except `keepForever`); the client never caches the list.

## Client architecture

Avalonia 11.3 + **MatDesktop** (DESK, TRAY, SETUP rules of MatDesign), scaffolding (setup, updates, autostart, tray, self test, snapshots, CI) copied from
ThixGlide. Two projects + tests: `src/MatDriveDesktop.Core` (no UI), `src/MatDriveDesktop` (Avalonia), `tests/MatDriveDesktop.Tests`.

### Tray-first

- Installed by the MatLauncher like every app; the installer option **"Beim Anmelden starten" is on by default** and starts `MatDrive --autostart` = hidden in
  the tray / menu bar. The first start after the setup opens the window once (sign-in), later starts stay in the tray.
- Tray icon states: aktuell (check), synchronisiert (arrows, animated), pausiert, offline, Fehler, nicht angemeldet. Tray menu: MatDrive-Ordner öffnen,
  Im Browser öffnen, the last 5 changes, Pause 30 min / 2 h / bis morgen / Fortsetzen, Einstellungen …, Beenden.
- Window pages: Übersicht (state, space used/total, account, folder), Aktivität (list of transfers and changes, errors), Auswahl (selective sync: the folder tree with tri-state ticks, see "First-start setup" below;
  with files on demand a hint that Explorer's "Immer auf diesem Gerät behalten" keeps a folder here), Einstellungen (Konto/Server, Einbindung with
  "So erscheint MatDrive", the folder, "Dateien bei Bedarf" / "Alle Dateien herunterladen" and the cache of the app, Bandbreite, Autostart, Updates, Info).

### Sync engine (`Core/Sync`)

- **State database** (SQLite, `<data>/sync-<accountId>.db`): per item `Id`, `ParentId`, `Name`, `Kind`, `RemoteETag`, `RemoteSha256`, `RemoteModified`, `Size`,
  `LocalPath` (relative), `LocalMtime`, `LocalSize`, `LocalSha256` (when hashed), `State` (synced, placeholder, conflict, error), plus the feed `Cursor`.
  The last synced state of both sides = the **base** of the three-way comparison.
- **Remote side**: initial listing via the feed from `0`; then the wait request → `changes` → remote events. Fallback without the feed (older server): a
  recursive listing every 5 minutes, compared with the base.
- **Local side**: a file system watcher (debounced 1–2 s, a file is synced only when its size/mtime stood still and it can be opened for reading) plus a full
  scan at start and every 30 minutes (watchers miss events).
- **Reconcile** per item against the base: remote only changed → download (to `.matdrive-part`, then atomic replace; mtime = remote modifiedAt); local only
  changed → upload (`If-Match: <base etag>`; ≤ 64 MB PUT, larger in 8 MB pieces through `uploads`, resumable); both changed → if the bytes are equal (sha256)
  nothing, else a **conflict copy** `Name (Konflikt von <Computer> <yyyy-MM-dd HHmm>).ext` that is uploaded too, the remote version wins the original name.
  Renames/moves by id on the remote side and by matching (same size + sha256 of a just-vanished path) on the local side; folder moves move the subtree.
  Deletes: local delete → trash on the server; remote removed → local file into the system trash (Windows recycle bin / macOS Trash), never a hard delete.
  A **mass-delete guard**: more than 50 deletions (or more than 25 % of the files) in one pass → pause and ask in the window/notification.
- Ignored: `desktop.ini`, `Thumbs.db`, `.DS_Store`, `~$*`, `*.tmp`, `.~lock.*`, `*.matdrive-part`, the state folder `.matdrive` (none in the sync folder:
  state lives in the data folder). Names the server or the local file system refuses (`<>:"/\|?*`, trailing dot/space on Windows, too long) → an error in
  Aktivität, the item is skipped, never renamed silently.
- Parallelism: 4 transfers at once, small files first; a bandwidth limit (up/down) in the settings; 507 (space full) pauses uploads with a message;
  401 → "Anmeldung abgelaufen" (state: nicht angemeldet), the token is removed only after a confirmed 401 on a fresh request.
- One account at a time (v1); signing out asks whether the local folder stays (default: stays, just disconnected).

### Windows: files on demand (Cloud Files API)

- Default on Windows: the sync folder is a **cloud sync root** (`CfRegisterSyncRoot` / `StorageProviderSyncRootManager`, display name "MatDrive", MatDrive's icon,
  the folder in the Explorer navigation pane, recycle-bin and "Freigeben"-aware): remote items become **placeholders** (`CfCreatePlaceholders`), hydrated on
  open (`FETCH_DATA` callback streams `/content` with ranges), Explorer's "Immer auf diesem Gerät behalten" / "Speicherplatz freigeben" = pin states, the status
  column/overlays come from the platform (in sync / cloud only / syncing).
- The engine is the same: a placeholder is an item whose content is not local (`State = placeholder`); "upload" triggers on a local change of a hydrated file;
  remote changes update placeholders (`CfUpdatePlaceholder`, dehydrated again when the file was not pinned and not open) or download pinned ones.
- Fallback "Alle Dateien herunterladen" (setting) = the root pinned; when the platform refuses (old Windows, FAT/exFAT, network drive) → plain full sync
  with overlay-less files and a note in the settings.
- Context menu entries (Explorer, `IExplorerCommand` via the sync root's registration or the classic shell verbs): "Link kopieren", "Im Browser öffnen",
  "Versionen …" (opens the browser on the item).

As built (14.12.2026, `Sync/PlaceholderReplica`, `Platform/Windows/CloudFiles`, `Business/FilesOnDemand`):

- **Registration works unpackaged with WinRT.** `StorageProviderSyncRootManager.Register` succeeds for the unpackaged MatDrive (checked on Windows 11
  26300, from a process without package identity): it writes the shell's key `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\
  MatDrive!<SID>!<account key>` with `NamespaceCLSID` (the navigation pane entry), `DisplayNameResource` "MatDrive", `IconResource` `<MatDrive.exe>,0`,
  `RecycleBinUrl` (MatCloud `<server>/Drive/Trash`, MatDrive `<server>/drive/trash`) and `UserSyncRoots\<SID>` = the folder. `CfRegisterSyncRoot` is the fallback
  when WinRT refuses (it works too – tested – but without the shell's extras). `GetCurrentSyncRoots` lists only the caller package's roots (none for us): the
  uninstall reads the SyncRootManager keys instead. Policies: hydration **Full**, population **AlwaysFull** (the engine makes every placeholder, no
  FETCH_PLACEHOLDERS), in-sync tracking of files only (creation/last write/attributes; folders are not tracked, so a new child never marks a folder pending),
  no hard links, pinning allowed.
- **Connect:** `CfConnectSyncRoot` with FETCH_DATA, CANCEL_FETCH_DATA, NOTIFY_DELETE, NOTIFY_RENAME (`[UnmanagedCallersOnly]` callbacks, the replica found through a
  `GCHandle` in the callback context), flags `REQUIRE_FULL_FILE_PATH | BLOCK_SELF_IMPLICIT_HYDRATION` (a read of MatDrive itself – a hash, a scan – never
  downloads by accident). The process sets `RtlSetProcessPlaceholderCompatibilityMode(PHCM_EXPOSE_PLACEHOLDERS)`, and the scan lists with `FindFirstFileExW`, so
  the cloud reparse tag (`0x9000x01A`) tells placeholders from plain files and links.
- **Identity** of a placeholder = UTF-8 `v1|f|<item id>|<sha256>|<etag>` (folders `v1|d|<id>||`), max 4 KB (`PlaceholderIdentity`). A placeholder in sync
  answers `HashAsync` with the identity's SHA-256 (move detection without downloading).
- **FETCH_DATA** copies what it needs and returns; a task streams `GET /content` from the required offset rounded down to 4 KB (a range request) into 1 MB pieces
  of a 4 KB-aligned buffer → `CfExecute(TRANSFER_DATA)` (the last piece may end the file unaligned), `CfReportProviderProgress` after each, CANCEL_FETCH_DATA
  cancels it; a failure answers TRANSFER_DATA with `STATUS_UNSUCCESSFUL`. A response with another ETag than the identity (a newer version) kicks a pass, which
  brings the placeholder to the new version. NOTIFY_DELETE / NOTIFY_RENAME are acknowledged at once (`ACK_DELETE` / `ACK_RENAME`); the rename is a move hint
  for the engine, which decides in its next pass.
- **Engine seam:** `ILocalReplica.Commit(path, base)` (no-op for the full sync) is called after an upload, an adoption (equal SHA-256), a folder made or found,
  a local move applied on the server, and for unchanged items the scan reports with `LocalEntry.NeedsCommit` (a plain file/folder in the sync root – e.g. a
  folder that was synced fully before): `CfConvertToPlaceholder` (MARK_IN_SYNC) or `CfUpdatePlaceholder` with the new identity. Writing over a placeholder (an
  editor's save) replaces it with a plain file: it is uploaded and converted again.
- **Remote change** of a file: `CfUpdatePlaceholder(new size/time, identity, DEHYDRATE | MARK_IN_SYNC | VERIFY_IN_SYNC)` – a hydrated file that changed here
  meanwhile fails the verify → `LocalChangedException` → conflict copy. A pinned file (own pin, a pinned folder above, or "Alle Dateien herunterladen") is
  unpinned for the update, pinned again and hydrated at once (`CfHydratePlaceholder` through our own FETCH_DATA). An open file refuses to be dehydrated: the
  pass notes it and tries again later.
- **Pins** (Explorer): the watcher includes attribute changes; the scan acts – `FILE_ATTRIBUTE_PINNED` on a dehydrated file → downloaded in the background (2 at
  once), `FILE_ATTRIBUTE_UNPINNED` on a hydrated file in sync → `CfDehydratePlaceholder`, then the pin state is set back to unspecified (so opening the file
  later keeps it here instead of being freed again).
- **Removed on the server:** a dehydrated placeholder is deleted (its bytes were never here; the server has its trash), a hydrated one is reverted
  (`CfRevertPlaceholder`) and goes into the recycle bin as a plain file.
- **Modes** (`CloudFilesRules.Decide`): "Dateien bei Bedarf" (default) or "Alle Dateien herunterladen" (= the same sync root with the root pinned recursively;
  switching back unpins it, the files stay). Full sync with a note in Einstellungen › Einbindung when Windows is older than 1809, the volume is not NTFS, the folder
  is on a network drive, or the registration/connection throws.
- **Release** (`FilesOnDemand.Release`, at sign-out, a folder change and the setup's `--uninstall`): files only online are deleted, the rest reverted to plain
  files, then the sync root unregistered (WinRT and Cf) – the folder stays a normal folder with what was on this computer.
- The Explorer entries "Freigeben …", "Link kopieren", "Versionen …", "Im Browser öffnen": built 15.12.2026 as classic shell verbs (below, "Dateien, Freigeben,
  Versionen").
- Tests: `CloudFilesTests` – the rules everywhere; with `MATDRIVE_TEST_CFAPI=1` on Windows a real sync root in `%TEMP%` (WinRT and Cf registration; the
  engine against `FakeDriveServer`: placeholders only, hydration of a 3 MB file in pieces by another process, pin → download, unpin → freed, remote updates,
  an edit uploaded and in sync again, a new file/folder converted, removed there, deleted and renamed here; the app path: a fully synced folder converted,
  "Alle Dateien herunterladen", sign-out releasing it). Passed on 14.12.2026 on Windows 11 26300.

### macOS: File Provider

- A **File Provider extension** (`NSFileProviderReplicatedExtension`, Swift, `macos/FileProvider/`, built with Xcode on `mac-mini`) inside
  `MatDrive.app/Contents/PlugIns/MatDriveFileProvider.appex`, plus a tiny signed helper `MatDrive.app/Contents/MacOS/matdrive-fpctl` (Swift CLI with the
  same app group) that the .NET app calls to add/remove the domain (`NSFileProviderManager.add/remove`), signal the working set
  (`signalEnumerator(for: .workingSet)`) and read the domain's URL.
- The extension speaks the same HTTP API itself (Swift): `enumerateItems` = `items?parentId=`; working-set changes = the feed with the **sync anchor = cursor**;
  `fetchContents` = `/content`; `createItem`/`modifyItem`/`deleteItem` = `files`/`folders`/`content` with If-Match/`rename`/`move`/`trash`. Conflicts:
  412 → keep both (`… (Konflikt …)` as on Windows).
- Credentials: the .NET app writes `account.json` (`server`, `kind` = matcloud/matdrive, `token` or `email`+`appPassword`, `deviceName`) into the app group
  container `~/Library/Group Containers/<TEAM_ID>.info.schmoldt.matdrive/` (mode 0600); the extension reads it. The .NET app keeps the wait request open and
  calls `matdrive-fpctl signal` on a change, so Finder updates within seconds.
- Needs a real signature: Developer ID (cloud-managed via the App Store Connect API key on `mac-mini`, team "Matthias Schmoldt"), sandboxed extension, app group
  `<TEAM_ID>.info.schmoldt.matdrive`, notarized + stapled. The macOS release is therefore built and signed on `mac-mini` (`scripts/release-macos.sh`) and
  uploaded to the same GitHub release as the CI's Windows setup. An ad-hoc signed build (CI artefact, local tests) falls back to the plain synced folder
  `~/MatDrive` with the engine of Windows' full-sync mode.

As built in the .NET app (14.12.2026, `Business/FileProviderMode`, `Business/FileProviderSession`, `Platform/Mac/FileProviderControl`):

- **Decision** (`FileProviderMode.Decide`): macOS + `MatDrive.app/Contents/MacOS/matdrive-fpctl` exists + `matdrive-fpctl info` succeeds (it fails for an
  ad-hoc signature without the app group). Asked once per process. Otherwise the engine syncs `~/MatDrive` as before.
- **Start** (`SyncService.Start`): no engine. A `FileProviderSession` writes the account through `set-account` (stdin JSON: `server`, `kind`
  matcloud/matdrive, `token` or `email` + `appPassword`, `deviceName` – the secret never on a command line or in the log), `add-domain <account key>
  <user name>`, takes the domain's `url` as the folder (until then the predicted `~/Library/CloudStorage/MatDrive-<user without spaces>`), lists the feed from
  `0` once (the cursor and the item paths), then keeps `changes/wait` open; `changed` → the feed pages up to the end (the activity: "Geändert …" for changes
  elsewhere, "Aus dem Finder hochgeladen" when `modifiedBy` is this device, moves, removals) → `signal <id>`. "Jetzt abgleichen" wakes it (pull + signal);
  pausing stops the signals (the extension itself keeps working). The space of the account every 10 minutes. 401 confirmed → signed out, as the engine.
- **`userEnabled: false`** → status Error with `FileProviderMode.EnableHint`, Übersicht's card "MatDrive im Finder einschalten" + "Systemeinstellungen öffnen"
  (`x-apple.systempreferences:com.apple.LoginItems-Settings.extension`), the tray item "MatDrive im Finder einschalten …"; `list` is asked every 15 s until it is
  on. A domain that vanished (exit code 3) is added again; a failing helper shows its error and is retried with back-off.
- **Pages:** Einstellungen › Einbindung shows the Finder folder (no "Ändern …", the text explains Finder's "Herunterladen" / "Download entfernen"); Auswahl has no
  ticks, only that explanation; Aktivität lists the feed's changes.
- **Sign-out:** `remove-domain <id>` (default: macOS keeps changes not uploaded yet in a folder it names – logged) and `clear-account`.
- Tests: `FileProviderTests` (decision, every helper command and answer with a fake runner, account JSON on stdin, the app against `FakeDriveServer` with a fake
  helper: switched off → on, push → signal + activity, kick, pause, domain re-added, sign-out) and a headless UI test of the card, the tray item and Auswahl.
  Not run on a real Mac yet (docs/MACOS-CHECKS.md).

## First-start setup and selective sync (owner, 14.12.2026)

The owner asked for more options at install time ("evtl. Custom?") and for choosing folders selectively, also deep inside ("nur Unterordner A oder A und B").
Decided: the installer keeps its generic switches (MatLauncher only knows desktop shortcut, autostart, automatic updates, tray, file types, and nobody is
signed in at install time, so the server's folders cannot be chosen there). Instead:

- **A setup after the sign-in** ("Einrichtung", MatDesktop's setup-window look, Schritt n von m, Weiter / Zurück / Später), shown after the first sign-in
  and after signing in to another account, **before anything syncs** (`AccountSettings.SetupCompleted`; settings of 0.1.4 and older have no value and
  count as done, so an update never interrupts a running installation):
  1. **Ordner** – default `~/MatDrive`, "Ändern …". Refused: a relative path, a drive, MatDrive's data folder, system folders (Windows, the programs,
     ProgramData, AppData; macOS /System, /Library, /usr …, ~/Library – themselves, inside or around), the home and the folder of all homes, a folder
     inside or around another cloud's (OneDrive, Dropbox, iCloud, Google Drive, every sync root another provider registered with Windows). A folder that
     is not empty is merged (said on the step and in the summary). Windows: a drive without files on demand (FAT/exFAT, network) says so – every file.
  0. **So erscheint MatDrive auf diesem Computer** (15.12.2026) – Im Explorer / Finder, Normaler Ordner or Nur in der App (then only the summary);
     see "How MatDrive appears" below.
  2. **Was synchronisieren** – "Alles in MatDrive" (default) or "Nur ausgewählte Ordner" with the folder tree and the switch "Neue Ordner automatisch
     synchronisieren".
  3. Windows "Im Explorer" only: **Dateien bei Bedarf** (default) or **Alle Dateien herunterladen**.
  4. **Zusammenfassung** – folder, selection ("Alles", "1 Ordner: Projekte/A"), files, and what is downloaded (0 with placeholders) against the free space
     of the folder's drive (a warning when it does not fit, with 10 % / at most 1 GB kept free); "Synchronisierung starten".
  - macOS with the File Provider: Finder decides – the setup only explains it, then the summary.
  - "Später" (or closing): signed in, state "Einrichtung nicht abgeschlossen" (title bar, an Übersicht card and a tray item "Einrichtung fortsetzen …",
    a tray picture of its own); the next start with the window open shows the setup again.
- **The folder tree** (one control for the setup and Auswahl): loaded lazily from the server (`GET /api/v1/drive/items?parentId=`, folders first, page by
  page), so it works before the engine ever ran; tri-state boxes (ticked / not / partly) to any depth; "Alle auswählen" / "Keine"; sizes from the
  engine's mirror or, in the setup, from one listing of the feed from 0; keys ↑ ↓ ← → Space Enter.
- **The model: exclusions or – without "Neue Ordner automatisch synchronisieren" – inclusions** (decided and built 15.12.2026, the owner: "zukünftige
  Ordner syncen" – build the missing things). The switch sits under the tree (in the setup only with "Nur ausgewählte Ordner"; "Alles" brings new folders
  anyway). **On** (the default, and every installation of 0.1.6 and older – no migration needed, the missing value is "on"): the minimal set of excluded
  folder ids, as before – unticking a folder excludes it (and forgets exclusions below it); ticking a folder below an excluded one removes that exclusion and
  excludes its siblings on the way down: "only `Projekte/A`" = all other top folders + `Projekte/B` + `Projekte/C`; new folders appear anywhere outside an
  excluded folder and are synced (as Dropbox does). **Off**: the minimal set of *included* (fully ticked) folder ids – "only `Projekte/A`" = `[Projekte/A]`;
  `Projekte` is partial (synced itself, its loose files too); a new folder inside `Projekte/A` comes, a new `Projekte/D` or a new folder at the top does not.
  Said in the UI: "Neue Ordner in ausgewählten Ordnern kommen immer mit. Neue Ordner daneben – ganz oben in MatDrive oder in einem nur teilweise ausgewählten
  Ordner – kommen nur, wenn dieser Schalter an ist. Dateien direkt in MatDrive sind immer hier." Turning the switch keeps the ticks: the folders inside every
  partial folder are loaded, then the other model's minimal set is written. A folder the person makes (or moves) here at the top or in a partial folder while
  the switch is off is included by the engine at once – it would otherwise be deselected right after its upload.
- **Deselecting** never loses data (the engine removes only unchanged copies; changed and new files stay here, not synced any more). Auswahl names the
  files that are not uploaded yet and asks before it saves.

## How MatDrive appears on this computer (owner, 15.12.2026)

The owner: "Kann man das auch so bauen, dass man alles über die App bedienen kann und keine Explorer-Integration hat? Beides möglich?" – Yes, three ways
(`AppSettings.Integration`), chosen in the setup's first step ("So erscheint MatDrive auf diesem Computer") and in Einstellungen › **Einbindung** (the tab
was "Ordner"):

| Choice | Windows | macOS |
| --- | --- | --- |
| **Im Explorer / Finder (empfohlen)** (default) | cloud sync root: files on demand or every file, navigation pane, status of each file, the context menu "MatDrive" (Freigeben …, Link kopieren, Versionen …, Im Browser öffnen) | the File Provider when the signed app has it, else the plain folder `~/MatDrive` |
| **Normaler Ordner** | full sync into a plain folder, no sync root registered | full sync of `~/MatDrive`, no File Provider domain even when the helper exists |
| **Nur in der App** | no local sync folder, the engine does not run; files are opened, uploaded, shared in the app (the "Dateien" page) | the same |

Switching is safe for the person's files (`IntegrationService`, the confirm dialog says what happens before):

- **Explorer → Normaler Ordner:** everything that was only online is downloaded first (the sync root stays, its root pinned like "Alle Dateien
  herunterladen"; the dialog names how many files and bytes, and warns when they do not fit), then the folder is released – placeholders become plain files,
  the sync root and its navigation pane entry go. Until then Einstellungen › Einbindung says so; after a restart of MatDrive it goes on where it was.
- **Finder (File Provider) → Normaler Ordner:** the domain goes (macOS keeps changes not uploaded yet in a folder it names), then MatDrive downloads the
  selection into the account's folder (default `~/MatDrive`).
- **Normaler Ordner → Explorer:** the folder becomes a cloud folder, its files stay as they are (converted to placeholders in sync). macOS: the domain is
  added, the plain folder stays as it is, no longer connected.
- **A folder → Nur in der App:** asks what happens to the folder – **keep** it (default; plain files, no longer connected – Windows: what was only online goes
  from it, it is on the server) or move it into the system's **trash**; files not uploaded yet are named first. The sync stops, the state database goes.
- **Nur in der App → a folder:** the setup's steps again (folder, selection, Windows' files on demand) with the choice preset; a folder that is not empty is
  merged (equal files adopted).
- **Another folder** in Einbindung starts from scratch too (the state of the old folder means nothing in the new one).

"Nur in der App" in the window and the tray: the state "Nur in der App – nichts wird abgeglichen" (or what the cache does: "Lade 1 Änderung hoch …",
"Offline – 1 Änderung wartet"); no "MatDrive-Ordner öffnen", no "Jetzt abgleichen", no pause (there is nothing to pause: what is saved goes up at once);
"MatDrive öffnen" opens the window; Auswahl explains that there is nothing to choose; the Übersicht shows "Kein Ordner" and the space of the account.

### Files in the app (`Business/AppFiles`, for the "Dateien" page)

The page "Dateien" (built 15.12.2026, below) uses `SyncService.Files` (there whenever an account is signed in and set up, in every mode):

- `ListAsync(folderId)` – every item of a folder, folders first. `OpenAsync(itemId)` / `OpenAsync(DriveItem)` → `OpenedFile(Path, ItemId, FromCache,
  IsOffline)`: the file is downloaded into the cache `<data>/cache/<account key>/<item id>/<name>` (through `<name>.<version>.matdrive-part`, resumed with a
  range after a break, checked against the SHA-256) and its path handed to the program; the copy is used again while the server has that version (or while it
  has a change here waiting); offline the last copy opens (`IsOffline`), a file never opened says "Keine Verbindung …". `UploadNewAsync(file, folderId)` puts a
  file of the computer into a folder (a taken name gets a number).
- A watcher on the cache (and a look every 30 s): what a program saves goes up with `If-Match` of the version it came from. Changed on the server meanwhile
  (412) → the person's version goes up as `Name (Konflikt von <PC> <Datum>).ext` next to the original, and the file follows the copy from then on; deleted on the
  server (404) → up again under its name. A failed upload (space full, offline) waits and is tried again – an edit is never lost; a file a program writes back
  after a clean-up goes up as a conflict copy.
- The cache keeps at most 5 GB (Einbindung: 1 … 50 GB) – the files opened longest ago go first, never a changed one or one opened in the last minutes;
  "Leeren" removes every file in sync. Signing out empties it (changes not uploaded go into the system's trash).

## Dateien, Freigeben, Versionen – in the app, the Explorer and Finder (owner, 15.12.2026; as built)

The owner: "Kann man über das Kontextmenü oder die Anwendung freigeben? … alles über die App bedienen … Kann man alte Versionen anzeigen?" – Yes, all three,
on the server side of "Sharing and versions" above (contract 1.34.0 copied; `Drive/DriveClient`: `SearchAsync`, `RecentAsync`, `StarredAsync`,
`TrashListAsync`, `RestoreAsync`, `DeleteForeverAsync`, `SetStarAsync`, `GetSharesAsync`, `CreateLinkAsync`, `ChangeLinkAsync`, `DeleteLinkAsync`,
`ShareWithAsync`, `ChangeShareAsync`, `RemoveShareAsync`, `GetVersionsAsync`, `DownloadVersionAsync`, `RestoreVersionAsync` – the same routes on both
kinds of server). Every check is `Business/FilesService`'s; the UI only shows.

### The page "Dateien" (`Pages/FilesPage`, every mode; the first page in "Nur in der App")

- Navigation: Übersicht, **Dateien** (Strg/⌘+2), Aktivität, Auswahl. The list is My Drive on the server, folder by folder: the path above as links ("Meine
  Ablage › Projekte › Umbau 2026"), folders first, name with an icon by type (and a star), **Hier** (folder modes only: "Auf diesem Computer", "Nur online" –
  a placeholder –, "Nicht ausgewählt", "Noch nicht hier"; `SyncService.LocalStates` → `SyncEngine.LocalStates` from the base and the selection), Geändert,
  Von (the device, "Browser"), Größe. The toolbar above: the search of the whole drive (`/search`, after a short pause or Enter), the view (**Meine Ablage**,
  **Zuletzt** `/recent`, **Mit Stern** `/starred`, **Papierkorb** `/trash`), the sort, a refresh button (F5).
- Below (MatDesign's order, positive to negative): **Öffnen** (a folder on the page; a file: in the folder modes the local file when it is here – a placeholder
  comes when the program opens it –, else `AppFiles.OpenAsync` into the cache; then the system's program), **Hochladen** (the system's picker; also files and
  whole folders **dropped onto the page**: `FilesService.UploadAsync`, a folder that is there takes the files, a taken file name gets a number, ignored names stay
  away), **Neuer Ordner**, **Freigeben …**, **Link kopieren** (the first link, or a plain new one; "Link kopiert"), **Versionen …**, **Mehr** (Herunterladen …,
  Umbenennen, Verschieben … – a folder picker of the server –, Stern / Stern entfernen, Im Ordner zeigen, Im Browser öffnen – `webUrl` of `GET /items/{id}`, an
  older server: the top of the drive), **In den Papierkorb** (asked first). The Papierkorb view: **Wiederherstellen**, **Endgültig löschen** (asked first: no way
  back). The right-click menu has the same entries (and Ausschneiden / Einfügen). Keys: Enter or a double click opens (a folder: into it), F2 renames in the row,
  Entf → trash (in the trash: delete for good), Strg/⌘+A selects all, Strg/⌘+C copies the link, Strg/⌘+X / Strg/⌘+V move, Rücktaste / Alt+↑ goes up, Alt+← / →
  and the mouse's side buttons go back / forward, Strg/⌘+Umschalt+N makes a folder, letters jump to a name.
- Names are checked here (`FilesService.CheckName`: empty, `NameRules`), 409 stands at the name. The list follows the feed (folder modes) and the cache's uploads
  (`SyncService.ActivityAdded`, after 1.5 s) and every own action.

### A smooth explorer: the list, drag & drop, keys (owner, 15.12.2026: "Den FileExplorer in der Anwendung etwas flüssiger machen, Drag and Drop etc."; as built)

- **The list** is `Controls/FileList` (the look of `DataTable`, which Aktivität and the dialogs keep): a `ListBox` with a `VirtualizingStackPanel` and a recycling
  template (`FileRowView` follows its row) – **no pages**, only the rows in view are realized (5,001 rows: 8 containers; `FileListUiTests`). A row is a `FileRow` per
  item id while the folder is shown: a fresh listing changes the rows **in place** (`FileList.SetRows`: removes and inserts, the same objects – the selection, the
  focus and the scroll position stay; another order refills with the same objects and restores both). The headers **Name**, **Geändert**, **Größe** sort (folders
  always first; a second click turns the direction – `FileListRules.Sort`, `FileSort`; the toolbar has no sort of its own since 15.12.2026, the right-click menu
  of the list has "Sortieren nach" with the column ticked); Zuletzt / Papierkorb keep the server's order until a header is clicked.
- **Density** (owner's check 15.12.2026: "Zeilen sind hohe Karten"): Einstellungen › Allgemein › **Dichte** (`AppSettings.FileListDensity`) – **Kompakt** (the
  default) = flat rows of 32 px without gaps, hairlines (`Mat.Border`) between them, the row under the pointer a step darker, the chosen one the accent's tint with
  its line all around, the drop target the same (the hairline hidden there) – MatCardRow's states on a template of its own (`FileList.CompactRowTheme`, tokens
  only); **Normal** = the cards of `MatCardRow` (49 px a row). Only the file list – Aktivität and the dialogs keep their cards. A change applies at once (the
  selection and the scroll position stay).
- **The wheel** (owner: "ein Rasten rollt genau eine Zeile"): one notch scrolls as many rows as Windows says (Maus › "Mehrere Zeilen gleichzeitig",
  `SPI_GETWHEELSCROLLLINES` → `WheelSettings.ScrollLines`; "eine Bildschirmseite" = a page; 3 elsewhere and by default) and glides there over 140 ms on the
  window's animation frames (notches in a row add up); a fraction of a notch (a precision touchpad, a high-resolution wheel) moves at once and in proportion – on
  Windows by the same measure as the Explorer, on macOS as Avalonia gives it (the trackpad's own pixels). Shift, the scroll bar and the keys are the
  `ScrollViewer`'s.
- **Messages never move the list** (owner: "die Zeilen springen unter dem Zeiger"): results and hints ("2 Elemente nach „Ziel“ verschoben. Rückgängig") float
  over the foot of the list (`Controls/Snackbar`: the state's tint and icon on a card of the surface, the action and a close button; gone after 8 s, not while the
  pointer rests on it; hidden while something is dragged over the list, where the drop's pill stands). Only errors stand in the `InfoBar` above the list.
- **Narrow windows:** the toolbar is search + view + the count on one line (`ListToolbar(oneLine: true)`: the search gives way from 260 down to 140 px before
  anything wraps); the count is never cut (from an 880 px window, content 670 px, down to 760, content 610 px – `FileListUiTests`).
- **Stale-while-revalidate** (`Business/FolderCache`, `FilesService.LoadFolderAsync` / `CachedFolder`): every folder fetched in this session is kept in memory per
  account (at most 300, the oldest used go first; cleared at sign-out) with where its items are (`FolderView.States` – "Hier" is computed in the same background
  step as the listing). Opening a folder seen before shows it **at once** and fetches it again in the background; the list is never blanked – a thin progress line
  under the header (`FileList.IsLoading`); only a folder never seen says "Lädt …" (its path "Meine Ablage › …" until it is there). Own actions invalidate the
  folders they touch (`FilesService`: new folder, rename – the row is updated at once –, move – source and target –, copy, trash, restore = all, upload, restored
  version); the feed and the engine invalidate every folder (`SyncService.ActivityAdded`). After a folder is shown its subfolders are **prefetched**
  (`FilesService.PrefetchAsync`: at most 40, one after another, only the first page of 500, skipped when fetched in the last minute, cancelled when the folder
  changes) – a double click into one is instant.
- **Back / forward** (`NavigationHistory`, the buttons ‹ › ↑ left of the path; Alt+← / →, the mouse's XButton1/2, Rücktaste = up) keep each folder's scroll
  position and selected row. **Type-ahead** (`FileListRules.TypeAhead`): letters typed within a second jump to the first name starting with them; the same letter
  again goes on to the next one.
- **Drag & drop in** (files AND folders of the computer): onto the list → into the folder shown (the accent's frame around the list), onto a **folder row** → into
  it (the row in the accent), onto a **crumb** of the path → into that folder; a pill says "Hier ablegen: in „Projekte“ hochladen" (outside "Meine Ablage": why
  not). The upload is planned first (`FilesService.PlanUpload`: files with their folders, ignored names left out, the bytes) and run by
  `FilesService.UploadAsync(plan, …, progress, uploaded, ct)`: the **strip** above the list says "Lädt hoch nach „X“: Datei 3 von 12 – „Plan.pdf“", the bytes,
  a bar and **Abbrechen** (what is up stays); each new item shows as a row as soon as it is there; a taken name gets a number from the server
  (`onConflict=Rename`) – the activity says "Hochgeladen – „x.txt“ gab es dort schon, darum heißt sie „x (2).txt“", the message counts them. One upload after
  another. Strg/⌘+V of files copied in Explorer / Finder uploads them the same way.
- **Drag & drop inside the app:** rows dragged onto a folder row or a crumb are **moved** (`FilesService.MoveAsync`), with Strg (Windows) / ⌥ (macOS) **copied**
  (`FilesService.CopyAsync` → `POST /items/{id}/copy`, contract 1.34.0: its own name there, a number when taken). A folder never into itself or below itself
  (`FileListRules.DropProblem`): the forbidden cursor (`DragDropEffects.None`) and the pill in the danger colours says why; the folder they are in already says
  "Schon in „X“". A ghost "3 Elemente" follows the pointer inside the window. After a move the message offers **Rückgängig** (`FilesService.MoveBackAsync`).
  A press on a row of a selection keeps the selection (a click without moving selects the row alone on release). Strg/⌘+X fades the rows, Strg/⌘+V in another
  folder moves them (the names go to the clipboard, so a later copy in Explorer wins), Esc forgets the cut.
- **Drag & drop out** (to Explorer, Finder, the desktop; `FilesService.PrepareExportAsync` before the drag starts, a wait cursor meanwhile): in the folder modes an
  item that is here is handed over as its own file or folder; otherwise a file comes from the app's cache (`AppFiles.OpenAsync`, no download when the cache has
  that version) and a folder is downloaded with everything in it into `<data>/cache/export/<time>/` (beside the accounts' caches, never watched; older than a day
  removed). More than **200 MB** to download: the rows still move inside the app, and a drop outside says "Zum Herausziehen zu groß … – nutze „Herunterladen …“".
  The drag carries the files (`DataTransferItem.CreateFile`), the rows (`matdrive-rows`: account + ids) and on Windows `Preferred DropEffect = Copy`, so
  Explorer copies by default and never moves a file out of the MatDrive folder or the cache by accident (Shift still moves, as in Explorer). Avalonia 11.3 has no
  delay-rendered (virtual) files – hence the download before the drag; letting go while it is prepared starts no drag. macOS: the same `NSPasteboard` file URLs
  through Avalonia (docs/MACOS-CHECKS.md).
- **Rename in place** (F2, "Umbenennen"): the name becomes a box in its row with the part before the extension selected; Enter saves (`FilesService.RenameAsync`;
  an error stands under the box, which stays), Esc cancels, clicking elsewhere saves a changed name. The focus goes back to the list after every action.
- The **empty folder** shows an upload icon and "Dieser Ordner ist leer. Ziehe Dateien oder Ordner hierher – oder nutze „Hochladen“."
- Measured (`FileListUiTests`, headless, this PC): 5,001 rows shown 90–110 ms after the listing arrived, a refresh in place 46–52 ms, 8 row containers realized
  at the top and after scrolling to row ~1,200.

### "Freigeben …" (`Dialogs/ShareDialog`, MatDesktop's dialog chrome)

- **Link**: every link of the item (the address with a copy button; Mit/Ohne Passwort, gültig bis, Hochladen erlaubt (folders), Herunterladen / nur ansehen,
  Aufrufe · Downloads, the note) with **Ändern** and **Löschen** (asked first: the address stops working at once). The form below: Passwort (at least 6;
  empty = none; when changing: empty keeps it, "Passwort entfernen"), "Läuft ab" + a date (the link works until 23:59:59 local time of that day –
  `FilesService.LinkRequest` sends it in UTC), "Hochladen erlauben" (folders only), "Herunterladen erlauben", Notiz (≤ 200). A new link is copied at once.
- **Personen**: the address the server expects – MatCloud "E-Mail-Adresse oder Benutzername" (the exact sign-in name), a standalone MatDrive "E-Mail-Adresse"
  (`FilesService.AddressLabel(ServerKind)`) – and the role **Leser** / **Bearbeiter**; the list with the role to change and "Nicht mehr teilen".
- Errors stand at their field (`password`, `expiresAt`, `allowUpload`, `note`, `email` – also 404 "Niemand hat ein Konto mit …" and 409 shared already);
  `canShare: false` → a warning and nothing to change; 404 of the shares → "Freigeben lassen sich nur eigene Dateien und Ordner, die nicht im Papierkorb liegen."

### "Versionen …" (`Dialogs/VersionsDialog`)

The versions, newest first: Nr. (the current one marked "Aktuell"), Gespeichert (`modifiedAt`, else `createdAt`), Größe, Gerät / Person (`source` – "Browser"
for Web – · `createdBy`), Herkunft in words (`origin`: Im Browser hochgeladen, Aus einer App, Über WebDAV, Office im Browser, Texteditor im Browser,
Wiederhergestellt, Kopiert; "· dauerhaft" for `keepForever`). **Öffnen** downloads the version into `<cache>/versions/<item id>/Name (Version 3).ext`, read
only (the same version is not loaded twice), and opens it; **Speichern unter …**; **Wiederherstellen** (asked first; the server makes it a new version,
`origin: restore` – the feed brings it to the folder like any change); **Aktualisieren**. Never cached.

### The Explorer's context menu (Windows, "Im Explorer" only)

- Classic shell verbs of the user, no COM: `HKCU\Software\Classes\*\shell\MatDrive` (files) and `…\Directory\shell\MatDrive` (folders) with `MUIVerb`
  "MatDrive", `Icon` = MatDrive.exe, an empty `SubCommands` (the cascading menu reads the verb's own `shell` key) and
  **`AppliesTo` = `System.ItemPathDisplay:~<"<folder>\"`** (AQS "begins with"; the quotes keep spaces; the trailing backslash keeps the folder itself and
  "MatDrive alt" out). Sub-verbs `01-share` "Freigeben …", `02-copy-link` "Link kopieren", `03-versions` "Versionen …" (files only), then "Im Browser öffnen";
  each `command` = `"<MatDrive.exe>" --share "%1"` (`--copy-link`, `--versions`, `--open-web`). `Platform/Windows/ShellMenu` (the values, `IClassesRegistry` –
  tests: a dictionary), `Business/ShellIntegration` (when: `SyncService.Start` registers it for the engine's folder in Windows + Integrated, anything else
  takes it away; also `AccountService.SignOutAsync`, `IntegrationService.ChangeAsync` away from Explorer, `InstallService.Uninstall`; a run with its own
  `MATDRIVE_DATA_DIR` never touches the registry).
- The command reaches the app: MatDrive.exe starts, `MatSingleInstance` hands the arguments to the running instance (`SecondStart` → `AppCommands.FromArguments`
  → `App.HandleCommandAsync`); when MatDrive was not running, this start becomes the instance, stays in the tray and runs the command. The path becomes the item
  through the engine's state database (`SyncService.ItemAt` → `SyncEngine.ItemAt` → `StateDb.FindBaseByPath`, case-insensitive). Freigeben / Versionen open
  their dialog (in front of the window, or alone and on top when the window is in the tray), Link kopieren copies with a notification "Link kopiert", Im
  Browser öffnen opens `webUrl`; a file not on the server yet, or no engine, is a notification.
- **Windows 11** shows classic verbs under "Weitere Optionen anzeigen" (Shift+F10): the new menu takes `IExplorerCommand`s of a program with a package
  identity (MSIX / sparse package) only – MatDrive is installed without one. Not verified in the real Explorer from the agent's shell (an MSIX-virtualized
  process writes HKCU into a private hive): the values are tested against a fake registry (`FilesTests`), the real registry by the self test (a key of its
  own), the AQS condition's behaviour by the documented syntax.

### Finder (macOS, File Provider mode only)

`NSExtensionFileProviderActions` of the extension + `FinderActions.swift` (macos/README.md "Actions"): a request file in the app group container **and**
`matdrive://<action>?id=<item>&request=<id>` (the app's `CFBundleURLTypes`; Avalonia's URL activation → `AppCommands.FromUrl`). The app takes request files
every second in File Provider mode (`Business/FinderRequests`, dropped after 5 minutes) and handles whichever of the two comes first once. The plain-folder
mode on macOS has no Finder entries (a Finder Sync extension would be needed – not built).

### Windows 11's context menu (owner, 15.12.2026: "Ja, einbauen", signature "Selbst ausgestellt")

The classic verbs stand only under "Weitere Optionen anzeigen": Windows 11's new menu takes commands only from a program with a **package identity**. So:

- **`src/MatDriveShell/MatDriveShell.dll`** (C++, static CRT, ~130 KB): an `IExplorerCommand` "MatDrive" with sub-commands Freigeben …, Link kopieren,
  Versionen … (files only), Im Browser öffnen – shown for ONE item below the folder in `HKCU\Software\MatDrive\Shell\Root`, starting
  `"<Executable>" --share "<path>"` … outside the package (`PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY` breakaway, so MatDrive never runs with its identity).
- **A sparse package** (`package/AppxManifest.xml`, name `MatDrive.Desktop`, `uap10:AllowExternalContent`): only the manifest and pictures; its files are the
  program folder (`%LOCALAPPDATA%\Programs\MatDrive`, the external location): `desktop4:FileExplorerContextMenus` for `*` and `Directory`, the DLL as a
  `com:SurrogateServer` class. `build.ps1` builds DLL and `.msix` on the runner (`shell.yml` alone, `desktop.yml` for the setup).
- **The signature:** MatDrive's own self-signed certificate `CN=Matthias Schmoldt` (= the package's Publisher), 10 years. The owner made it once with
  `new-signing-certificate.ps1` (backup with the key in `%USERPROFILE%\.matdrive-signing`, the key for CI in the secrets `MATDRIVE_SIGNING_PFX` /
  `MATDRIVE_SIGNING_PASSWORD`, the public part `src/MatDriveShell/MatDrive.cer` in the repository). Without the certificate or the secrets (pull requests) the
  program carries no payload and keeps the classic menu.
- **Trust, once per computer:** Einstellungen › Einbindung › "Kontextmenü von Windows 11" › **Einrichten …** starts `MatDrive.exe --trust-certificate`
  elevated (UAC), which adds exactly the certificate the program carries to `LocalMachine\TrustedPeople` – nothing of the command line goes in. Whoever has
  the key can sign packages such a computer accepts: the key never leaves the backup and the secrets.
- **Registration** (`Platform/Windows/ShellPackage`): trusted and not registered in this version → `PackageManager.AddPackageByUriAsync` with the program
  folder as `ExternalLocationUri` (after `MatDriveShell.dll` is written there; a DLL Explorer still holds is written at the next start). `ShellIntegration.Apply`
  does it in the background whenever the menu is applied; registered → the classic verbs go. Sign-out / another mode: the values go (the DLL shows nothing);
  the uninstall removes the package. The trust stays (removing it needs administrator rights again).
- Windows 10 and builds without the payload: the classic verbs only.

## Releases and the launcher

- CI (`.github/workflows/desktop.yml`, from ThixGlide): Windows setup + tests on every push to dev/main, releases `release-channel` (main) / `nightly-channel`
  (dev) and `v<version>`; the macOS job builds the unsigned fallback (and the tests).
- MatLauncher: catalog entry `matdrive` (`shortName` `drive`, repository `Real-TTX/MatDriveDesktop`, manifest above, `cloud: true`, icon
  `src/MatLauncher/Assets/apps/matdrive.png`), autostart default on through the app's installer options.
- Matthix.Apps: variant `{ "platform": "desktop", "repo": "MatDriveDesktop", "target": "MatDriveDesktop", "about": "MatDrive Desktop", "launcherId": "matdrive",
  "bundleId": "info.schmoldt.matdrive.desktop", "cloudApp": "drive" }` + `data/inventory/MatDriveDesktop.json`.
