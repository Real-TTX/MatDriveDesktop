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
  Einstellungen › Einbindung **„Alle Dateien herunterladen“**. Kann das Laufwerk keine Platzhalter (FAT/exFAT, Netzlaufwerk, Windows vor 1809),
  liegt jede Datei im Ordner – die Einstellungen sagen warum.
- **Im Finder (Mac):** die signierte Mac-App überlässt die Dateien dem File Provider von macOS – MatDrive steht im Finder unter „Orte“
  (`~/Library/CloudStorage/MatDrive-<Konto>`), Dateien kommen beim Öffnen, Rechtsklick › „Herunterladen“ / „Download entfernen“. MatDrive sagt
  dem Finder sofort Bescheid, wenn sich auf dem Server etwas ändert. Ist MatDrive in den Systemeinstellungen noch ausgeschaltet (macOS 15),
  zeigen Übersicht und Menüleiste den Weg dorthin (Allgemein › Anmeldeobjekte & Erweiterungen › Datei-Anbieter).
- **So erscheint MatDrive – du entscheidest:** **im Explorer / Finder** (empfohlen, wie oben), als **normaler Ordner** (jede ausgewählte Datei in
  einem gewöhnlichen Ordner, ohne Explorer- oder Finder-Einbindung) oder **nur in der App** – dann gibt es keinen MatDrive-Ordner, nichts wird
  abgeglichen, und du öffnest deine Dateien in MatDrive selbst. Eine geöffnete Datei liegt im Zwischenspeicher (höchstens 5 GB, einstellbar); was du
  speicherst, geht gleich hoch – wurde sie inzwischen auf dem Server geändert, kommt deine Fassung als `… (Konflikt von PC …)` daneben, nichts geht
  verloren. Umschalten geht jederzeit in Einstellungen › **Einbindung**: zum normalen Ordner lädt MatDrive erst alles herunter, was nur online war;
  zu „nur in der App“ fragt es, ob der Ordner bleiben (Standard) oder in den Papierkorb soll.
- **Dateien – alles in der App:** die Seite **Dateien** zeigt deinen Drive auf dem Server, Ordner für Ordner (auch was nicht auf diesem Computer liegt;
  in den Ordner-Arten steht bei jedem Element, ob es hier ist, nur online oder nicht ausgewählt), dazu die **Suche** im ganzen Drive und die Ansichten
  **Zuletzt**, **Mit Stern** und **Papierkorb** (Wiederherstellen, endgültig löschen). Öffnen (mit dem Programm, das das System dafür hat),
  **Hochladen** – auch per Drag & Drop von Dateien und ganzen Ordnern auf die Liste, auf einen Ordner oder auf einen Teil des Pfads, mit Fortschritt und
  „Abbrechen“ –, Neuer Ordner, Umbenennen direkt in der Zeile (F2), Verschieben (auch per Ziehen auf einen Ordner, mit „Rückgängig“; mit Strg bzw. ⌥ kopieren;
  Strg/⌘+X und Strg/⌘+V), Stern, Herunterladen (auch per Ziehen in den Explorer, den Finder oder auf den Schreibtisch), Im Ordner zeigen, Im Browser öffnen,
  In den Papierkorb (Entf) – über die Knöpfe und mit der rechten Maustaste. Die Liste ist flüssig auch mit Tausenden Dateien: ein schon gesehener Ordner steht
  sofort da und wird im Hintergrund aufgefrischt, Unterordner werden vorab geladen, Zurück/Vor (Alt+←/→, Maustasten) behält die Stelle, Buchstaben springen zum
  Namen, die Spaltenköpfe sortieren (auch Rechtsklick › „Sortieren nach“). Eine Raste des Mausrads rollt drei Zeilen wie im Explorer (oder so viele, wie Windows
  eingestellt hat), das Touchpad fein. Die Zeilen stehen **kompakt** wie im Explorer – Einstellungen › Allgemein › **Dichte** „Normal“ zeigt sie als Karten.
  Meldungen („… verschoben. Rückgängig“) erscheinen unten über der Liste und verschwinden nach ein paar Sekunden – die Zeilen bleiben, wo sie sind.
  In „nur in der App“ ist sie die Startseite.
- **Freigeben:** ein **Link** für jeden, der ihn hat – mit Passwort, bis zu einem Tag, mit „Hochladen erlauben“ (Ordner) oder ohne Download, mit einer Notiz –,
  ändern, kopieren, löschen; oder an **Personen** mit Konto auf dem Server, als **Leser** oder **Bearbeiter** (MatCloud: E-Mail-Adresse oder Benutzername).
  **Link kopieren** legt beim ersten Mal einen einfachen Link an und kopiert ihn.
- **Alte Versionen:** **Versionen …** zeigt jede gespeicherte Fassung einer Datei (wann, wie groß, von welchem Gerät und wem, woher), öffnet eine alte
  schreibgeschützt („Angebot (Version 3).pdf“), speichert sie woanders oder **stellt sie wieder her** – als neue Version, nichts geht verloren.
- **Im Explorer (Windows) und im Finder (Mac):** Rechtsklick auf eine Datei oder einen Ordner im MatDrive-Ordner › **MatDrive** › **Freigeben …**,
  **Link kopieren**, **Versionen …**, **Im Browser öffnen** – MatDrive öffnet den Dialog (oder kopiert den Link und sagt Bescheid). Unter Windows 11
  stehen die Einträge unter „Weitere Optionen anzeigen“; im Finder braucht es die signierte Mac-App mit dem File Provider.
- **Einrichtung nach der Anmeldung:** bevor irgendetwas abgeglichen wird, fragt MatDrive **wie** es erscheinen soll (Explorer/Finder, normaler
  Ordner, nur in der App), **wo** der MatDrive-Ordner liegt
  (Standard `~/MatDrive`; ein Ordner, der nicht leer ist, wird zusammengeführt – Systemordner, ganze Laufwerke und Ordner anderer Cloud-Programme
  lehnt MatDrive ab), **was** auf diesen Computer kommt („Alles in MatDrive“ oder „Nur ausgewählte Ordner“), unter Windows **Dateien bei
  Bedarf** oder **alle Dateien**, und zeigt zum Schluss, wie viel heruntergeladen wird und ob es auf das Laufwerk passt. Erst „Synchronisierung
  starten“ legt los. „Später“ lässt dich angemeldet – Übersicht und Infobereich führen zurück („Einrichtung fortsetzen“). Mit dem File Provider
  (Mac) entscheidet der Finder, die Einrichtung erklärt das nur; „nur in der App“ braucht weder Ordner noch Auswahl.
- **Auswahl:** ein Ordnerbaum mit Haken – bis in jede Tiefe, z. B. nur `Projekte/A` oder `Projekte/A` und `Projekte/B`. Ein gefülltes Kästchen heißt:
  nur ein Teil des Ordners liegt hier. Darunter der Schalter **„Neue Ordner automatisch synchronisieren“**: neue Ordner in einem ausgewählten
  Ordner kommen immer mit; neue Ordner daneben – ganz oben oder in einem nur teilweise ausgewählten Ordner – nur, wenn der Schalter an ist (Standard,
  wie bei Dropbox). Ist er aus, bleibt es bei genau den gewählten Ordnern. Dateien direkt in MatDrive sind immer hier. Die Größe jedes Ordners steht daneben. Wer Ordner abwählt, in denen noch nicht hochgeladene Dateien liegen, wird
  gefragt – sie bleiben auf dem Computer, werden aber nicht mehr abgeglichen.
- **Pausieren** für 30 Minuten, 2 Stunden oder bis morgen – im Infobereich, in der Titelleiste oder in der Übersicht.
- **Ehrlich bei Problemen:** Namen, die Windows oder der Server nicht erlauben (`< > : " / \ | ? *`, Punkt oder Leerzeichen am Ende), werden
  nie still umbenannt, sondern unter **Aktivität** gemeldet; ein voller Speicher hält nur das Hochladen an; eine abgelaufene Anmeldung meldet sich.
- **Anmelden im Browser:** mit deinem Konto der MatCloud oder deines MatDrive – auch über MatIdentity. Ein MatDrive legt dafür das App-Passwort
  „MatDrive · &lt;Computer&gt;“ an; ältere MatDrive-Server gehen mit E-Mail und App-Passwort. Der Schlüssel liegt geschützt auf diesem Computer
  (Windows DPAPI, macOS-Schlüsselbund).
- **Im Infobereich / in der Menüleiste:** das Symbol zeigt den Zustand (aktuell, synchronisiert, pausiert, offline, Fehler, nicht angemeldet);
  das Menü öffnet den Ordner (bzw. „nur in der App“ das Fenster) oder den Browser, zeigt die letzten fünf Änderungen und pausiert. Aktualisiert sich selbst (auf Wunsch vollautomatisch).

![Übersicht: Zustand, Speicherplatz, Konto und Ordner, was gerade unterwegs ist](docs/images/main-overview-light.png)

## Screenshots

| Dateien | Freigeben: ein Link mit Passwort und Ablaufdatum |
|---|---|
| ![Der Drive auf dem Server: Ordner, wo jedes Element liegt, wer es wann geändert hat](docs/images/main-files-light.png) | ![Link, Passwort, gültig bis, Hochladen erlauben, Aufrufe](docs/images/dialog-share-light.png) |
| Dateien: auf einen Ordner ziehen | Dateien: Hochladen mit Fortschritt |
| ![Dateien vom Computer auf den Ordner „Projekte“ gezogen – er leuchtet, „Hier ablegen“](docs/images/main-files-drop-light.png) | ![Datei 3 von 8, die Bytes und Abbrechen](docs/images/main-files-upload-dark.png) |

| Versionen | Freigeben: Personen |
|---|---|
| ![Jede Fassung mit Datum, Größe, Gerät, Person und Herkunft – öffnen, speichern, wiederherstellen](docs/images/dialog-versions-light.png) | ![Mit Bert als Bearbeiter und Carla als Leserin geteilt](docs/images/dialog-share-people-dark.png) |

| Aktivität | Auswahl |
|---|---|
| ![Was hin- und herging, mit Fehlern und Konflikten](docs/images/main-activity-light.png) | ![Der Ordnerbaum: Fotos nur teilweise, ohne das Archiv](docs/images/main-selection-dark.png) |

| Einrichtung: so erscheint MatDrive | Einstellungen › Einbindung |
|---|---|
| ![Im Explorer, als normaler Ordner oder nur in der App](docs/images/wizard-integration-light.png) | ![So erscheint MatDrive, der Ordner, Dateien bei Bedarf und der Zwischenspeicher](docs/images/main-folder-light.png) |

| Nur in der App: Übersicht | Nur in der App: Zusammenfassung der Einrichtung |
|---|---|
| ![Kein Ordner, nichts wird abgeglichen – der Speicherplatz und was zuletzt hochging](docs/images/main-apponly-light.png) | ![Kein Ordner, Dateien kommen beim Öffnen in den Zwischenspeicher](docs/images/wizard-summary-apponly-dark.png) |

| Einrichtung: der Ordner | Einrichtung: was synchronisiert wird |
|---|---|
| ![Wo der MatDrive-Ordner liegt](docs/images/wizard-folder-light.png) | ![Alles oder nur ausgewählte Ordner, im Baum gewählt – mit dem Schalter „Neue Ordner automatisch synchronisieren“](docs/images/wizard-selection-light.png) |

| Einrichtung: Dateien bei Bedarf (Windows) | Einrichtung: Zusammenfassung |
|---|---|
| ![Dateien bei Bedarf oder alle Dateien](docs/images/wizard-files-light.png) | ![Ordner, Auswahl, Größe und freier Platz – dann geht es los](docs/images/wizard-summary-dark.png) |

| Anmelden | Der Code im Browser |
|---|---|
| ![Adresse des Servers und Name dieses Geräts](docs/images/main-signin-light.png) | ![Derselbe Code im Browser bestätigen](docs/images/main-signin-code-light.png) |

| Viele Löschungen | Konto |
|---|---|
| ![MatDrive fragt, bevor es sehr viele Dateien löscht](docs/images/main-massdelete-light.png) | ![Server, Konto, Gerät und Zustand](docs/images/main-account-dark.png) |

Das Symbol im Infobereich (Windows) und in der Menüleiste (macOS):
![aktuell](docs/images/tray-uptodate-windows.png) ![synchronisiert](docs/images/tray-syncing-windows.png) ![pausiert](docs/images/tray-paused-windows.png)
![offline](docs/images/tray-offline-windows.png) ![Fehler](docs/images/tray-error-windows.png) ![nicht angemeldet](docs/images/tray-signedout-windows.png)
![nicht eingerichtet](docs/images/tray-setuprequired-windows.png)
&nbsp;
![aktuell](docs/images/tray-uptodate-macos.png) ![synchronisiert](docs/images/tray-syncing-macos.png) ![pausiert](docs/images/tray-paused-macos.png)
![offline](docs/images/tray-offline-macos.png) ![Fehler](docs/images/tray-error-macos.png) ![nicht angemeldet](docs/images/tray-signedout-macos.png)
![nicht eingerichtet](docs/images/tray-setuprequired-macos.png)

## Installieren

- **Windows:** über den **MatLauncher** – oder `MatDriveSetup.exe` aus den [Releases](https://github.com/Real-TTX/MatDriveDesktop/releases). Für dein
  Benutzerkonto, ohne Administratorrechte; „Beim Anmelden starten“ ist an.
- **macOS:** `MatDrive-macOS-arm64.dmg` (Apple Silicon) bzw. `-x64.dmg` (Intel), MatDrive nach „Programme“ ziehen.
- **Linux** (x64): `MatDrive-linux-x64.tar.gz` entpacken und `./install.sh` starten – ohne Root-Rechte; `./install.sh --remove` entfernt es wieder. Der Ordner ist ein gewöhnlicher Ordner: alles darin liegt ganz auf dem Computer.

Beim ersten Start öffnet sich das Fenster zum Anmelden, danach die Einrichtung (so erscheint MatDrive, Ordner, Auswahl, Dateien bei Bedarf); danach lebt MatDrive im
Infobereich. Die Installation selbst fragt nur das Übliche (Autostart, Verknüpfung, Updates): beim Installieren ist noch niemand angemeldet,
die Ordner des Servers lassen sich erst danach wählen. Später änderbar: Einstellungen › Einbindung (dort auch „Dateien bei Bedarf“ / „Alle Dateien
herunterladen“) und Auswahl.

## Grenzen (erste Version)

- Der Mac-Build aus der CI ist nicht signiert und gleicht `~/MatDrive` mit jeder Datei ab; nur die signierte Fassung nutzt den File Provider.
- Beim **Abmelden** (und Deinstallieren) unter Windows wird der Cloud-Ordner wieder ein normaler Ordner: heruntergeladene Dateien bleiben,
  Dateien, die nur online waren, verschwinden aus ihm (sie bleiben auf dem Server).
- Die Einträge im Kontextmenü gibt es nur „im Explorer / Finder“. Unter Windows 11 stehen sie unter „Weitere Optionen anzeigen“: ins neue, kurze Menü
  kommen nur Programme mit einer Paket-Identität (MSIX) – MatDrive wird ohne installiert. Im Finder bietet „Versionen …“ auch Ordner an; MatDrive sagt
  dann, dass nur Dateien Versionen haben.
- Als **normaler Ordner** auf dem Mac gibt es keine Einträge im Finder (dafür bräuchte es eine eigene Finder-Sync-Erweiterung) – dort geht alles über
  „Dateien“ in der App.
- Ein Konto zur Zeit; geteilte Laufwerke (Shared Drives) noch nicht, nur „Meine Ablage“.
- Eine Umbenennung nur der Groß-/Kleinschreibung auf diesem Computer wird unter Windows und macOS nicht erkannt.

## Entwickeln

Siehe [CLAUDE.md](CLAUDE.md): Aufbau, Build, Tests, Snapshots, Versionen und CI. Das Konzept steht in [docs/DESIGN.md](docs/DESIGN.md).

```
dotnet build MatDriveDesktop.slnx
dotnet test tests/MatDriveDesktop.Tests
dotnet run --project src/MatDriveDesktop
```
