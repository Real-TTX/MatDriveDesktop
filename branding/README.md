# MatDrive – Logo

Das Logo gehört dem Produkt **MatDrive** (Quell-Repository `MatDrive`, `docs/logo`; Icon-System von Matthix.Apps, `docs/ICONS.md`): ein Ordner mit zwei
Dateizeilen und einem Punkt auf der violetten Kachel. Hier liegen nur **Kopien** – nie hier zeichnen, sondern dort ändern und neu kopieren.

| Datei | Kopie von | Einsatz |
|---|---|---|
| `icon.svg` | `matdrive-mark.svg` | App-Icon in allen Größen (Windows-.ico, macOS-.icns), Fenster, Info, die Marke des Tray-Symbols unter Windows |
| `icon-bleed.svg` | `matdrive-maskable.svg` | randlose Kachel (`png/matdrive-bleed-*.png`) |
| `icon-tray.svg` | `matdrive-mono.svg` (schwarz) | Menüleiste von macOS (Template-Bild, das System färbt es) |
| `logo-full.svg` | `matdrive-logo.svg` | Icon mit Wortmarke „Mat**Drive**“ (README) |

Akzent **#8e24aa** (MatDrives Violett). Die Zustände des Tray-Symbols (aktuell, synchronisiert, pausiert, offline, Fehler, nicht angemeldet) werden zur Laufzeit
aus der Marke gezeichnet (`src/MatDriveDesktop/Tray/TrayIcons.cs`), kein eigenes Bild pro Zustand.

Nach jeder Änderung neu erzeugen (Playwrights Headless-Shell, nie Edge oder Chrome):

```
cd tools && npm install && node render-icons.js
```

Das schreibt `png/*` (alle Größen, die macOS-Varianten mit Apples Rand für das `.icns` von `scripts/package-macos.sh`) und `src/MatDriveDesktop/Assets/*`
(`matdrive.ico`, die Logos, die Tray-Marken).
