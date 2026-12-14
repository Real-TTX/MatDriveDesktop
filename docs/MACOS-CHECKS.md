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
