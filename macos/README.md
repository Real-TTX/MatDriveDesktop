# MatDrive for macOS: File Provider

The part of MatDrive Desktop that only exists on macOS (docs/DESIGN.md, "macOS: File Provider"): the system's File Provider shows the person's
My Drive in Finder (`~/Library/CloudStorage/MatDrive-<name>`, files on demand, Finder's sync badges), and a tiny helper lets the .NET app manage it.
Built with Xcode on the Mac (`mac-mini`); the project is generated from `project.yml` with XcodeGen and not committed.

| Path | What |
| --- | --- |
| `FileProvider/` | `MatDriveFileProvider.appex` – an `NSFileProviderReplicatedExtension` (sandboxed, network client, app group) that speaks `/api/v1/drive` itself; `FinderActions.swift` = MatDrive's entries in Finder's context menu |
| `fpctl/` | `matdrive-fpctl` – the command-line helper the .NET app calls (domains, signal, folder URL, account file) |
| `Shared/` | the app group and `account.json` (used by both) |
| `HostApp/` | a minimal `MatDrive.app` that only embeds the two for tests; the release embeds them into the .NET app instead |
| `Tests/` | the extension's code without fileproviderd: pure tests, and a live round trip against a throwaway server |
| `tools/asc.swift` | a tiny App Store Connect API client used by `scripts/release-macos.sh` |

## How it works

- **Items** are the drive's items; the identifier is the drive id as a string, the top of My Drive (`parentId: null`) is `.rootContainer`.
  `itemVersion`: content = `<ETag>|<sha256>|<size>` (merged saves keep the ETag but change the bytes; the ETag part is `If-Match`, and the same ETag with
  another sha256 than the edit was based on counts as a conflict too), metadata = content + name + parent + trash state.
- **Folders** are listed with `GET /items?parentId=&offset=&limit=500`, page by page.
- **Working set** = the change feed (`GET /changes?cursor=`): listing walks the feed from `0`, changes walk it from the sync anchor, which is the feed's
  cursor. `reset: true` → `NSFileProviderError(.syncAnchorExpired)` (the system lists again). A server without the feed (an older MatDrive answers 404, or
  its web page with 401) has an empty working set without changes.
- **Contents**: `fetchContents` downloads `GET /items/{id}/content` into the domain's temporary folder (and checks the ETag of the bytes against the item).
  `createItem`: folder → `POST /folders`, file → `POST /files?parentId=&name=&onConflict=rename` (≤ 64 MB) or `/uploads` in 8 MB pieces.
  `modifyItem`: moved → `/move` (to the trash → `/trash`, out of it → `/restore`), renamed → `/rename`, content → `PUT /content` with
  `If-Match: <ETag the edit was based on>`; **412** → this Mac's bytes go up as `Name (Konflikt von <Gerät> <yyyy-MM-dd HHmm>).ext` and the server's version
  keeps the name (the system fetches it again). `deleteItem` → `/trash`; deleting an item that is already in the trash deletes it for good.
- **Errors**: 401/403 → `.notAuthenticated`, 404 → `.noSuchItem`, 409 → `.filenameCollision`, 507 → `.insufficientQuota`, 400/413 → a refused name,
  5xx/429/network → `.serverUnreachable` (the system tries again).
- Ignored names (never uploaded): `.DS_Store`, `Thumbs.db`, `desktop.ini`, `~$*`, `.~lock.*`, `*.tmp`, `*.matdrive-part`.
- Logs: `log stream --predicate 'subsystem == "info.schmoldt.matdrive.desktop.fileprovider"'`.

## Actions (Finder's context menu)

Right-click on an item of the domain › **Freigeben …**, **Link kopieren**, **Versionen …**, **Im Browser öffnen** (`NSExtensionFileProviderActions` in
`project.yml` → `FileProvider/Info.plist`; identifiers `info.schmoldt.matdrive.desktop.action.<share|copy-link|versions|open-web>`; the activation rule
allows exactly one item that is not the top of the domain – Finder's predicate keys of the content type are not documented, so "Versionen …" is offered for
folders too and the app answers that only files have versions). The work belongs to the .NET app (its dialogs, the clipboard, the browser), and a sandboxed
extension cannot be sure to reach it, so `performAction(identifier:onItemsWithIdentifiers:completionHandler:)` (`FinderActions.swift`) does two things:

1. writes `requests/<request id>.json` into the app group container (`{ "id", "action", "itemId", "createdAt" }`, atomically) – the running app looks there
   every second while it is in File Provider mode (`Business/FinderRequests`), handles and removes it; requests older than 5 minutes are dropped;
2. opens `matdrive://<action>?id=<item id>&request=<request id>` with `NSWorkspace` – the .NET app registers the scheme (`CFBundleURLTypes` from
   `scripts/package-macos.sh`, added by `scripts/release-macos.sh` when a bundle lacks it) and gets it through Avalonia's URL activation
   (`IActivatableLifetime` / `ProtocolActivatedEventArgs`); this also starts MatDrive when it is not running.

Whichever arrives first is handled, the other is recognised by the request id and ignored. When the sandbox refuses the address the file still works
(MatDrive must be running then); when there is no container the address alone is used. The unit test `testFinderActionsWriteARequestAndOpenTheAddress`
checks the request file and the address; the menu itself in Finder needs the signed app (docs/MACOS-CHECKS.md).

## The contract with the .NET app

### `account.json`

The .NET app writes it into the app group container `~/Library/Group Containers/<TEAM_ID>.info.schmoldt.matdrive/account.json` with mode 0600 –
directly, or with `matdrive-fpctl set-account` (stdin), which checks it and writes it atomically. The extension reads it for every request.

```json
{ "server": "https://matcloud.info", "kind": "matcloud", "token": "<device token>", "deviceName": "MacBook von Anna" }
{ "server": "https://drive.example.com", "kind": "matdrive", "email": "anna@example.com", "appPassword": "<app password>", "deviceName": "MacBook von Anna" }
```

- `kind: "matcloud"` → `Authorization: Bearer <token>` + `X-MatCloud-Protocol: 1` (as MatCloud's `MatCloudClient`); `kind: "matdrive"` → HTTP Basic.
- Every request also carries `X-App: matdrive` and `X-Device-Name: <deviceName>`; `deviceName` also names conflict copies.
- No file (or `clear-account`) = signed out: every operation fails with `.notAuthenticated`.

### `matdrive-fpctl`

Lives in `MatDrive.app/Contents/MacOS/` (the system finds the extension of the bundle it is in). Prints one JSON object on stdout, always with `ok`;
on failure also `error` (and the message on stderr). Exit codes: **0** done, **1** failed, **2** bad usage, **3** no such domain.

| Command | Output (besides `ok`) |
| --- | --- |
| `add-domain <id> <displayName>` | `id`, `displayName`, `userEnabled`, `disconnected`, `url` (when the folder exists already) |
| `remove-domain <id> [--all]` | `id`, `preservedUrl` (default: changes not yet uploaded are kept there; `--all` removes everything) |
| `signal <id>` | `id` – the server changed: the system asks the extension for the working set's changes (call it when `/changes/wait` says `changed`) |
| `url <id>` | `id`, `url` – the folder the person sees, e.g. `/Users/anna/Library/CloudStorage/MatDrive-anna@example.com` |
| `list` | `domains: [{ id, displayName, userEnabled, disconnected, url }]` |
| `info` | `appGroup`, `container`, `accountFile`, `signedIn` |
| `set-account` | reads `account.json` from stdin → `accountFile` (exit 2 when it is not valid) |
| `clear-account` | `accountFile` |

The folder name is the extension's name + the domain's display name without spaces: `add-domain test "MatDrive Test"` gave
`~/Library/CloudStorage/MatDrive-MatDriveTest` – so pass the account as display name (`add-domain <accountId> "anna@example.com"` →
`MatDrive-anna@example.com`); Finder's sidebar shows "MatDrive" with the display name.

**`userEnabled: false`**: macOS (15 and later) adds a third-party File Provider switched off until the person turns it on in
System Settings → General → Login Items & Extensions → File Providers (or the prompt Finder shows). The app should say so and offer the settings
(`open "x-apple.systempreferences:com.apple.LoginItems-Settings.extension"`); `list` tells when it is on.

## Build and test (on the Mac)

```sh
cd macos && ~/bin/xcodegen generate
xcodebuild -project MatDriveMac.xcodeproj -scheme MatDriveHost -derivedDataPath build/dd build      # ad hoc signed test host
open build/dd/Build/Products/Debug/MatDrive.app                                                    # registers the extension (pluginkit -m -i …)
build/dd/Build/Products/Debug/MatDrive.app/Contents/MacOS/matdrive-fpctl add-domain test "MatDrive Test"

# the extension's code against a throwaway MatDrive (never a production server); a server in the LAN needs a tunnel to 127.0.0.1,
# because macOS's local network privacy blocks the test runner
TEST_RUNNER_MATDRIVE_TEST_SERVER=http://127.0.0.1:14873 TEST_RUNNER_MATDRIVE_TEST_EMAIL=admin@matdrive.local TEST_RUNNER_MATDRIVE_TEST_PASSWORD=… \
  xcodebuild -project MatDriveMac.xcodeproj -scheme MatDriveFileProviderTests -derivedDataPath build/dd test
```

Only one copy of the extension may be registered, or the system picks another one and `matdrive-fpctl` answers "provider not found" (-2001):
`pluginkit -m -v -D -i info.schmoldt.matdrive.desktop.fileprovider`, remove extra copies with `pluginkit -r <appex>` and `lsregister -u <app>`.

## Release

`scripts/release-macos.sh` (on the Mac) takes the .NET app's build(s) – `MatDrive.app`, `MatDrive-macOS-<arch>.zip` or `.dmg` from `scripts/package-macos.sh`,
one per architecture or one universal app – embeds the extension and the helper (Release, universal), signs inside out with Developer ID
(hardened runtime; the .NET binary gets `allow-jit`, `allow-unsigned-executable-memory`, `disable-library-validation` and the app group), notarizes, staples
and writes `MatDrive-macOS-arm64.{zip,dmg}` / `MatDrive-macOS-x64.{zip,dmg}`:

```sh
scripts/release-macos.sh --out ~/matdrive-release MatDrive-macOS-arm64.zip MatDrive-macOS-x64.zip [--upload v0.1.5]
scripts/release-macos.sh --adhoc …    # a local test build without Developer ID and notarization
```

The CFBundleIdentifier of the .NET app must be `info.schmoldt.matdrive.desktop` (the extension's id starts with it). `--upload` needs `gh` on the Mac.

**Developer ID needs the Account Holder once.** The team's App Store Connect API key may neither create a Developer ID certificate (403 "This operation can
only be performed by the Account Holder") nor use cloud-managed Developer ID signing (Xcode: "You haven't been given access to cloud-managed distribution
certificates"). The script therefore makes a key and a CSR on the Mac (`~/.appstoreconnect/developer-id/`), prints what to do, and exits with 3: the
Account Holder uploads the CSR at developer.apple.com → Certificates → + → Developer ID Application, copies the certificate to
`~/.appstoreconnect/developer-id/developer-id.cer`, and the next run imports it into the build keychain (and keeps a backup `developer-id.p12`).
