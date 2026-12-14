<p align="center"><img src="branding/png/matdrive-full.png" alt="MatDrive" width="420"></p>

# MatDrive (Desktop)

**Dein MatDrive als Ordner auf diesem Computer** – Windows und Mac (C#, Avalonia mit MatDesktop). Ein Ordner `MatDrive` in deinem Benutzerordner ist
immer gleich mit deinem Drive: in der **MatCloud** (matcloud.info oder deine eigene) oder auf deinem eigenen **MatDrive**-Server. Was du hier
speicherst, ist auf allen deinen Geräten und im Browser – und umgekehrt. MatDrive startet mit der Anmeldung unsichtbar im Infobereich bzw. in der
Menüleiste und gleicht im Hintergrund ab, wie Dropbox oder OneDrive.

- **Beide Richtungen, sofort:** eine Änderung hier geht nach wenigen Sekunden hoch, eine Änderung auf dem Server kommt dank des Änderungs-Feeds und
  einer offenen Warteleitung in Sekunden herunter. Eine Datei wird erst abgeglichen, wenn sie fertig geschrieben ist.
- **Nichts geht verloren:** wurde eine Datei hier **und** dort geändert, bleiben beide – die Fassung des Servers behält den Namen, deine heißt
  `Name (Konflikt von PC-TERMINAL 2026-12-14 1530).ext` und geht ebenfalls hoch. Gelöschtes landet im **Papierkorb** – hier Gelöschtes im
  Papierkorb des Servers, dort Gelöschtes im Papierkorb von Windows bzw. macOS, nie endgültig. Sollen auf einmal sehr viele Dateien weg (über 50
  oder ein Viertel), **fragt MatDrive erst nach** – „Wiederherstellen“ holt alles zurück.
- **Verschieben und Umbenennen** bleiben das, was sie sind: eine verschobene Datei oder ein ganzer Ordner wird auf der anderen Seite verschoben,
  nicht neu hochgeladen; Versionen und Freigaben bleiben am Element.
- **Große Dateien** gehen in Stücken von 8 MB und setzen nach einem Abbruch (oder einem Neustart) dort fort, wo sie waren; Downloads ebenso.
  Höchstens vier Übertragungen zugleich, kleine zuerst; eine **Bandbreitengrenze** für Hoch- und Herunterladen (Einstellungen › Bandbreite).
- **Dateien bei Bedarf (Windows):** der Ordner ist ein Cloud-Ordner im Explorer (mit eigenem Eintrag im Navigationsbereich und dem Status jeder
  Datei). Dateien liegen als Platzhalter da und werden erst beim Öffnen geladen; Rechtsklick › **„Immer auf diesem Gerät behalten“** lädt eine
  Datei oder einen Ordner herunter, **„Speicherplatz freigeben“** entfernt die Kopie hier wieder. Wer lieber alles hier hat, wählt in
  Einstellungen › Ordner **„Alle Dateien herunterladen“**. Kann das Laufwerk keine Platzhalter (FAT/exFAT, Netzlaufwerk, Windows vor 1809),
  liegt jede Datei im Ordner – die Einstellungen sagen warum.
- **Im Finder (Mac):** die signierte Mac-App überlässt die Dateien dem File Provider von macOS – MatDrive steht im Finder unter „Orte“
  (`~/Library/CloudStorage/MatDrive-<Konto>`), Dateien kommen beim Öffnen, Rechtsklick › „Herunterladen“ / „Download entfernen“. MatDrive sagt
  dem Finder sofort Bescheid, wenn sich auf dem Server etwas ändert. Ist MatDrive in den Systemeinstellungen noch ausgeschaltet (macOS 15),
  zeigen Übersicht und Menüleiste den Weg dorthin (Allgemein › Anmeldeobjekte & Erweiterungen › Datei-Anbieter).
- **Auswahl:** Ordner, die nur auf dem Server bleiben sollen, einfach abhaken – Platz gespart, im Browser weiter da.
- **Pausieren** für 30 Minuten, 2 Stunden oder bis morgen – im Infobereich, in der Titelleiste oder in der Übersicht.
- **Ehrlich bei Problemen:** Namen, die Windows oder der Server nicht erlauben (`< > : " / \ | ? *`, Punkt oder Leerzeichen am Ende), werden
  nie still umbenannt, sondern unter **Aktivität** gemeldet; ein voller Speicher hält nur das Hochladen an; eine abgelaufene Anmeldung meldet sich.
- **Anmelden im Browser:** mit deinem Konto der MatCloud oder deines MatDrive – auch über MatIdentity. Ein MatDrive legt dafür das App-Passwort
  „MatDrive · &lt;Computer&gt;“ an; ältere MatDrive-Server gehen mit E-Mail und App-Passwort. Der Schlüssel liegt geschützt auf diesem Computer
  (Windows DPAPI, macOS-Schlüsselbund).
- **Im Infobereich / in der Menüleiste:** das Symbol zeigt den Zustand (aktuell, synchronisiert, pausiert, offline, Fehler, nicht angemeldet);
  das Menü öffnet den Ordner oder den Browser, zeigt die letzten fünf Änderungen und pausiert. Aktualisiert sich selbst (auf Wunsch vollautomatisch).

![Übersicht: Zustand, Speicherplatz, Konto und Ordner, was gerade unterwegs ist](docs/images/main-overview-light.png)

## Screenshots

| Aktivität | Auswahl |
|---|---|
| ![Was hin- und herging, mit Fehlern und Konflikten](docs/images/main-activity-light.png) | ![Welche Ordner auf diesem Computer liegen](docs/images/main-selection-dark.png) |

| Anmelden | Der Code im Browser |
|---|---|
| ![Adresse des Servers und Name dieses Geräts](docs/images/main-signin-light.png) | ![Derselbe Code im Browser bestätigen](docs/images/main-signin-code-light.png) |

| Viele Löschungen | Konto |
|---|---|
| ![MatDrive fragt, bevor es sehr viele Dateien löscht](docs/images/main-massdelete-light.png) | ![Server, Konto, Gerät und Zustand](docs/images/main-account-dark.png) |

Das Symbol im Infobereich (Windows) und in der Menüleiste (macOS):
![aktuell](docs/images/tray-uptodate-windows.png) ![synchronisiert](docs/images/tray-syncing-windows.png) ![pausiert](docs/images/tray-paused-windows.png)
![offline](docs/images/tray-offline-windows.png) ![Fehler](docs/images/tray-error-windows.png) ![nicht angemeldet](docs/images/tray-signedout-windows.png)
&nbsp;
![aktuell](docs/images/tray-uptodate-macos.png) ![synchronisiert](docs/images/tray-syncing-macos.png) ![pausiert](docs/images/tray-paused-macos.png)
![offline](docs/images/tray-offline-macos.png) ![Fehler](docs/images/tray-error-macos.png) ![nicht angemeldet](docs/images/tray-signedout-macos.png)

## Installieren

- **Windows:** über den **MatLauncher** – oder `MatDriveSetup.exe` aus den [Releases](https://github.com/Real-TTX/MatDriveDesktop/releases). Für dein
  Benutzerkonto, ohne Administratorrechte; „Beim Anmelden starten“ ist an.
- **macOS:** `MatDrive-macOS-arm64.dmg` (Apple Silicon) bzw. `-x64.dmg` (Intel), MatDrive nach „Programme“ ziehen.

Beim ersten Start öffnet sich das Fenster zum Anmelden; danach lebt MatDrive im Infobereich. Der Ordner ist `%USERPROFILE%\MatDrive` bzw.
`~/MatDrive` (Einstellungen › Ordner; dort auch „Dateien bei Bedarf“ / „Alle Dateien herunterladen“).

## Grenzen (erste Version)

- Der Mac-Build aus der CI ist nicht signiert und gleicht `~/MatDrive` mit jeder Datei ab; nur die signierte Fassung nutzt den File Provider.
- Beim **Abmelden** (und Deinstallieren) unter Windows wird der Cloud-Ordner wieder ein normaler Ordner: heruntergeladene Dateien bleiben,
  Dateien, die nur online waren, verschwinden aus ihm (sie bleiben auf dem Server).
- Im Explorer gibt es noch keine Einträge „Link kopieren“ / „Im Browser öffnen“.
- Ein Konto zur Zeit; geteilte Laufwerke (Shared Drives) noch nicht, nur „Meine Ablage“.
- Eine Umbenennung nur der Groß-/Kleinschreibung auf diesem Computer wird unter Windows und macOS nicht erkannt.

## Entwickeln

Siehe [CLAUDE.md](CLAUDE.md): Aufbau, Build, Tests, Snapshots, Versionen und CI. Das Konzept steht in [docs/DESIGN.md](docs/DESIGN.md).

```
dotnet build MatDriveDesktop.slnx
dotnet test tests/MatDriveDesktop.Tests
dotnet run --project src/MatDriveDesktop
```
