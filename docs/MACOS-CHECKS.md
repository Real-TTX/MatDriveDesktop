# What to check on a Mac

macOS cannot be run on the development PC; CI builds and tests it (macos-15-intel). The owner checks the unsigned fallback build (CI artefact
`MatDrive-macOS-arm64.dmg`) – the signed build with the File Provider (`scripts/release-macos.sh`, mac-mini) has its own checks.

1. **Start:** open the dmg, drag MatDrive into "Programme", open it (right click › Öffnen once: ad-hoc signature). The window opens on Einstellungen › Konto.
2. **Sign-in:** "Im Browser anmelden" with `https://matcloud.info` (or a MatDrive) – the browser opens, the same code shows there; after confirming, the folder
   `~/MatDrive` fills.
3. **Menu bar:** the template icon (black, the system colours it) with the sign of the state; the arrows turn while syncing; the menu: MatDrive-Ordner öffnen
   (Finder), Im Browser öffnen, the last 5 changes, Pausieren …, Einstellungen …, Beenden. No Dock icon while the window is closed.
4. **Sync:** a file saved in Finder goes up within seconds; one changed in the browser comes down within seconds; a file deleted on the server lands in the
   Trash (Finder can put it back); a name with `:` or a trailing dot shows under Aktivität and is not renamed.
5. **Keychain:** the secret is the generic password `info.schmoldt.matdrive.desktop.cloud`; signing out removes it, the folder stays.
6. **Autostart:** Einstellungen › Allgemein › "Beim Anmelden starten" writes `~/Library/LaunchAgents/info.schmoldt.matdrive.desktop.plist` with `--autostart`;
   after a new sign-in MatDrive is in the menu bar only.
7. **Update:** Einstellungen › Updates finds a newer nightly, installs it and MatDrive comes back in the menu bar.
8. **Dateien – drag & drop (15.12.2026):** files and a folder dragged from Finder onto the list, onto a folder row (it lights up) and onto a crumb of the path go
   into that folder (the strip: Datei n von m, Abbrechen); rows dragged onto a folder row move (⌥: copy, the pill says „Hierher kopieren“), a folder onto
   itself shows the forbidden cursor; rows dragged out of the window onto the desktop / a Finder window arrive as **copies** (a file only online is downloaded
   first – a short wait cursor –; check that Finder does not *move* a file out of `~/MatDrive` – if it does, the drag must offer copy only on macOS);
   ⌘+X / ⌘+V move, ⌘+V after ⌘+C in Finder uploads; the side buttons of a mouse and ⌥+←/→ go back / forward.

## The signed build with the File Provider (`scripts/release-macos.sh` on mac-mini)

1. **Mode:** the log (`~/Library/Application Support/MatDrive/logs`) says `File Provider mode (…/matdrive-fpctl)`; no `~/MatDrive` is filled.
2. **Sign-in:** after the browser sign-in `matdrive-fpctl info` says `signedIn: true` (account.json in the app group container, mode 0600) and
   `matdrive-fpctl list` shows the domain `<account key>` with the display name = the account (e-mail).
3. **Switched off (macOS 15+):** Übersicht shows the card "MatDrive im Finder einschalten" with "Systemeinstellungen öffnen" (opens Login Items &
   Extensions); the menu bar has "MatDrive im Finder einschalten …" and the error sign. After switching it on the card goes within ~15 s, the state is
   "Aktuell", Einstellungen › Einbindung shows `~/Library/CloudStorage/MatDrive-<account>`, "Öffnen" opens it in Finder.
4. **Push:** a file changed in the browser shows in Finder within seconds (MatDrive calls `signal` after the wait says `changed`); Aktivität lists it with
   its path ("Geändert …"); a file saved in Finder shows as "Aus dem Finder hochgeladen".
5. **Auswahl** explains Finder's "Herunterladen" / "Download entfernen"; there are no ticks.
6. **Sign-out** removes the domain (Finder's "Orte" entry goes) and account.json; changes not uploaded yet are kept by macOS in the folder it names (log).
7. **Normaler Ordner** (Einstellungen › Einbindung, 15.12.2026): the dialog says the Finder entry goes; afterwards `matdrive-fpctl list` shows no domain,
   Finder's "Orte" entry is gone, the log says `Integration: Integrated → PlainFolder` and `Sync started in /Users/<you>/MatDrive`, and the selection is
   downloaded into `~/MatDrive`. Back to "Im Finder (empfohlen)": the domain is there again, `~/MatDrive` stays as a plain folder (no longer synced).
8. **Nur in der App:** the domain goes, no folder is synced, the menu bar has no "MatDrive-Ordner öffnen" and no pause, the state reads "Nur in der App".
9. **Dateien** (both builds): the page lists the drive, Öffnen opens a file with its program (File Provider: the file of the domain when it is there,
   else a copy in the cache), dropping a file from Finder onto the page uploads it, Freigeben … / Versionen … open their dialogs.
10. **Finder's actions** (signed build, 15.12.2026): right-click on a file in `~/Library/CloudStorage/MatDrive-<account>` › MatDrive's entries
    "Freigeben …", "Link kopieren", "Versionen …", "Im Browser öffnen" (macOS may show them under a submenu of the app). Each brings MatDrive forward
    with its dialog (or copies the link with a notification, or opens the browser) – also when MatDrive was not running (the `matdrive://` address starts
    it). The log of the extension (`log stream --predicate 'subsystem == "info.schmoldt.matdrive.desktop.fileprovider"'`, category `actions`) says
    whether the address was opened; when the sandbox refused it, the request file did the work (MatDrive's log: `Command …`).
