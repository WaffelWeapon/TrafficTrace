# TrafficTrace

Ein schlanker, rein lokaler und ressourcenschonender Windows-Netzwerk-Monitor zur dauerhaften Echtzeit- und Langzeit-Analyse des Datenverkehrs — mit **Windows-ETW-Erfassung**, dauerhafter **SQLite-WAL-Historie**, stiller **System-Tray-Integration**, **Mini-Flyout**, optionalem **Desktop-Speed-Widget** und flüssigen **D3.js-v7**-Visualisierungen ohne Frontend-Build-Step.

**Bewusst fokussiert:** Apps, Hosts/Domains (inkl. eigener Gerätenamen), Trennung nach **Extern (Internet)** vs. **Lokal (LAN)**, Download vs. Upload, Abwesenheits-/Upload-Überwachung und Langzeit-Analysen. Bewusst *ohne* GeoIP/Länder-Tracking, Port-/Protokoll-Inspektion oder Firewall-Ballast.

---

## Vorschau (Demo-Modus)

![Listen-Ansicht mit Sparklines, Lokal/Extern-Aufteilung und Live-Timeline](docs/screenshots/listen-light.png)

| Analyse-Quadrant & Top-Apps-Timeline (Dark Mode) | 30-Tage-Chronik & Datenbudget (Dark Mode) |
| :---: | :---: |
| ![Analyse-Ansicht im Dark Mode](docs/screenshots/analyse-dark.png) | ![30-Tage-Chronik im Dark Mode](docs/screenshots/chronik-dark.png) |

---

## Features

### Datenerfassung, Desktop-Komfort & System-Integration
- **Stille System-Tray-Integration (`WinExe`, eigenes `.ico`, kein Konsolenfenster):**
  - Dynamisches Live-Aktivitäts-Icon (Blau/Violett bei Traffic, gedimmt im Leerlauf, Pause-Symbol bei Pause) inkl. automatischer Wiederherstellung nach `explorer.exe`-Neustart (`TaskbarCreated`).
  - **Kompaktes Tray-Mini-Flyout (Linksklick):** Zeigt direkt über der Taskleiste Live-Raten (`↓ / ↑`), heutigen Verbrauch (Extern/Lokal), Top-3 aktive Apps der letzten 5 Min. sowie Schnell-Buttons (*Dashboard öffnen*, *Pause*) — in den Einstellungen umschaltbar auf direkten Dashboard-Start.
  - **Optionales Always-on-Top Mini-Speed-Widget:** Frei verschiebbares Desktop-Overlay mit Echtzeit-Raten (`↓ / ↑`), merkt sich seine Bildschirmposition automatisch.
  - **Optionaler App-Fenster-Modus (`--app`):** Öffnet TrafficTrace über Edge/Chrome rahmenlos ohne Browser-Tabs und Adressleiste für echtes Desktop-App-Feeling.
  - Stiller Windows-Autostart über die Windows-Aufgabenplanung (höchste Privilegien ohne UAC-Rückfrage nach Anmeldung).
- **Windows ETW Collector (`TraceEvent`):**
  - Erfasst TCP & UDP (IPv4 & IPv6) über `KernelTraceEventParser.Keywords.NetworkTCPIP | Process` mit Loopback-Filter und umschaltbarem Multicast/Broadcast/Link-Local-Filter.
  - **`svchost.exe`-Dienstauflösung:** Ordnet Windows-Dienste (z. B. *Windows Update*, *Übermittlungsoptimierung*, *BITS*, *DNS-Client*) über den Service Control Manager sauber zu.
  - **Dreistufige DNS-Auflösung:** Vorladung des lokalen Windows-DNS-Resolver-Caches (`dnsapi.dll` mit `DNS_QUERY_NO_WIRE_QUERY`), persistenter SQLite-`dns_cache`, passives ETW `Microsoft-Windows-DNS-Client` sowie optionale asynchrone **Reverse-DNS-Auflösung (PTR)** (in den Einstellungen jederzeit abschaltbar) inkl. nachträglichem Umschreiben im RAM-Puffer.
  - **Echte `.exe`-Icons:** Extrahiert Anwendungssymbole direkt über die Windows Shell (`SHGetFileInfoW`) und cached sie lokal.
- **Hintergrund- & Upload-Wächter:**
  - **Abwesenheits-Traffic („Was lief, als ich weg war?“):** Erkennt Inaktivitäts-Zeiträume ohne Maus/Tastatur (`GetLastInputInfo`, Schwelle konfigurierbar) und ermöglicht per Uhr-Icon im Header den 1-Klick-Sprung in jeden Abwesenheits-Zeitraum.
  - **Upload-Spike-Warnung:** Optionale Windows-Tray-Warnung, wenn eine App innerhalb von 5 Minuten einen konfigurierbaren Upload-Schwellenwert (MB) überschreitet.
- **Lokal (LAN) vs. Extern (Internet):**
  - Klassifiziert zuverlässig IPv4-LAN (`10/8`, `172.16/12`, `192.168/16`, Tailscale, Link-Local), IPv6-Heimnetze (ULA `fc00::/7` sowie das aktive lokale `/64`-Subnetz bei Dual-Stack/FritzBox) und lokale Hostnamen (`.local`, `.lan`, `fritz.box`, `.home.arpa`).
  - Sofort-Filter **`Alle` | `Extern` | `Lokal`** im Header und im unteren Dock sowie `LOKAL`-Kennzeichnung in Listen, Sankey, Analyse und CSV-Export.

### Visualisierungen & 4 Ansichten (D3.js v7, Light & Dark Mode)
- **Listen-Ansicht (Cross-Filtering):**
  - Zwei Spalten (**Apps** & **Hosts/Domains**) mit zweifarbigen Down/Up-Balken, **Inline-16-Slot-Sparklines**, prozentualem Volumenanteil, Echtzeit-Live-Rate-Badges, **`NEU`**-Hinweis bei neuen Apps, **App-Inspektor (`ℹ`)** (`.exe`-Pfad & *„Im Explorer zeigen“*), **Host-Inspektor (`ℹ`)** (erste/letzte Sichtung, Verlaufskurve, aufgelöste DNS-IPs & alle beteiligten Apps mit `%`-Anteil), **Basis-Domain-Gruppierung** und **Host-Aliasen (`✎`)**.
- **Fluss-Diagramm (`Fluss`):**
  - Interaktives **D3-Sankey-Diagramm** (Top-Apps → Top-Hosts/Domains) mit volumenproportionalen Strömen, Hover-Hervorhebung und Klick-Filter.
- **Chronik & Monats-Prognose (`Chronik`):**
  - Gestapelte Balkendiagramme für **30 Kalendertage** oder **12 Kalendermonate** inkl. **Vortags-Delta (`± % ggü. gestern`)** und **1-Klick-Drilldown**.
  - **Monats-Prognose:** Kumulative Ist-Kurve, gewichtete Hochrechnung mit `±18 %`-Korridor bis Monatsende und prognostiziertem Budget-Überschreitungstag.
  - **Optionales Internet-Datenbudget (Monat/Tag):** Zählt ausschließlich externen Internet-Traffic (lokaler LAN-Traffic wird nie angerechnet), inkl. Status-Anzeige im Dock und Tray-Warnung.
- **Grafische Tiefenanalyse (`Analyse`):**
  - **Aktivitäts-Heatmap (`7×24`):** Wochentag × Uhrzeit-Matrix inkl. Peak-Zeitfenster, aktivstem Tag und Nacht-Anteil (`00–06 Uhr`).
  - **Interaktive Volumen-Treemap:** Hierarchische Flächenkacheln (`App → Hosts/Domains`) mit `.exe`-Icons, Farbmodus `Down / Up` ↔ `Extern / Lokal` und 1-Klick-Zoom.
  - **Upload-/Download-Quadrant:** Logarithmischer Bubble-Plot mit 1:1-Diagonale zum sofortigen Erkennen upload-lastiger Anwendungen.
- **Unteres Live-Dock & Tastatur-Workflow:**
  - Halbkreis-Tacho mit Live-Raten über **Server-Sent Events (`/api/live`)**, **Vorperioden-Delta-Badge (`± % ggü. Vorperiode`)**, umschaltbare **Area-Timeline (`Down / Up` ↔ `Top-Apps` gestapelt)**, **`d3.brushX()`** und **1-Klick Peak-Zoom**.
  - **Tastatur-Shortcuts:** `/` oder `Strg+K` (Suche), `1`–`4` (Ansichten), `Leertaste` (Pause), `G` (Domains gruppieren), `Esc` (Modale/Brush/Filter schrittweise zurücksetzen).
  - **Zero-Stale-Cache-Guard:** Erkennt veraltete Browser-Cache-Stände nach Updates automatisch anhand von `data-ui-version` und `/api/status` und lädt einmalig sauber nach.

### Datenbank-Wartung, Online-Backup & Performance
- **SQLite WAL-Modus** (`PRAGMA mmap_size = 64 MB`), `COLLATE NOCASE`-Indizes, automatische 30-Tage-Stundenverdichtung (`traffic_hour`), periodisches WAL-Checkpointing, **1-Klick-Komprimierung (`VACUUM`)**, **CSV-Export** sowie **1-Klick SQLite-Online-Backup & Restore (`.db`)** im laufenden Betrieb.
- Workstation-GC (`ServerGarbageCollection=false`), 250ms ETW-Micro-Buffer-Batching, Generation-Endpoint-Cache, RAM-gecachte Summary-/Sparkline-Scans sowie Idle-Poll-Skip & O(1)-DOM-Updates.

---

## Voraussetzungen

- **Windows 10 / Windows 11** (x64)
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** zum Bauen
- **Administratorrechte** für die echte Windows-ETW-Live-Erfassung (ohne Admin-Rechte startet automatisch der Demo-Modus mit 30 Tagen Beispieldaten)

---

## Schnellstart

### 1. Einfachste Installation über GitHub Releases (empfohlen — kein .NET nötig)
1. Unter **Releases** den fertigen Windows-Installer **`TrafficTrace-Setup-v1.1.0-win-x64.exe`** (bzw. das jeweils aktuelle Release) herunterladen und ausführen *(bei unsignierter Open-Source-`.exe` im SmartScreen „Weitere Informationen → Trotzdem ausführen“ wählen)*.
2. Der Assistent installiert TrafficTrace nach `C:\Program Files\TrafficTrace`, richtet auf Wunsch direkt den stillen Windows-Autostart mit ETW-Rechten ein und speichert deine SQLite-Historie update-sicher unter `%LocalAppData%\TrafficTrace\storage`.
3. Alternativ steht im Release auch ein eigenständiges **`TrafficTrace-v1.1.0-win-x64-portable.zip`** ohne Installation bereit.

### 2. Aus dem Quellcode im Demo-Modus testen (ohne Admin-Rechte)
```powershell
dotnet run -- --mock
```
Erzeugt eine lokale Demo-Datenbank (`storage/traffic_mock.db`) mit 30 Tagen realistischem Traffic, Beispiel-Abwesenheitszeiträumen und simulierten Live-Events unter `http://localhost:5180`.

### 3. Release lokal bauen, Tests ausführen & mit Live-ETW starten
```powershell
dotnet build TrafficTrace.csproj -c Release -warnaserror
dotnet run --project tests/TrafficTrace.Tests/TrafficTrace.Tests.csproj -c Release
.\bin\Release\net10.0-windows\TrafficTrace.exe
```

### 4. Lokale Entwickler-Installation in `%LocalAppData%\TrafficTrace`
Trennt die laufende Hintergrund-Instanz vom Projektordner, übernimmt automatisch die aktuellste SQLite-Datenbank (inkl. WAL-Prüfung) und aktualisiert einen bestehenden Windows-Autostart-Task:

```powershell
powershell -ExecutionPolicy Bypass -File .\publish-local.ps1 -StartAfterPublish
```

---

## CLI-Parameter

| Parameter | Beschreibung |
| :--- | :--- |
| `--mock` | Startet im Simulationsmodus mit 30 Tagen Demo-Historie (`storage/traffic_mock.db`) ohne Admin-Rechte. |
| `--port <Port>` | Legt den lokalen HTTP-Port fest (Standard: `5180`). |
| `--urls <URL>` | Überschreibt die Kestrel-Bindungsadresse(n) (Standard: `http://localhost:5180`; aus Sicherheitsgründen sind ausschließlich lokale Loopback-Adressen wie `localhost`, `127.0.0.1` oder `[::1]` zulässig). |
| `--db <Pfad>` | Verwendet eine benutzerdefinierte SQLite-Datenbankdatei. |
| `--headless` | Startet ohne System-Tray-Icon und ohne automatisches Browser-Öffnen (z. B. für Tests/Automatisierung). |
| `--replace` | Beendet eine bereits auf dem Zielport laufende Instanz sauber und übernimmt sofort. |
| `--autostart` | Interner Flag für stillen Start beim Windows-Login (kein Browser-Popup beim Booten). |
| `--enable-autostart` / `--disable-autostart` | Registriert bzw. entfernt den Windows-Aufgabenplanungs-Task und beendet sich direkt. |

---

## Projektstruktur

```text
TrafficTrace/
├── Program.cs                           # Minimal API, CLI-Routing, Sicherheits-Middleware & Host-Lifecycle
├── TrafficTrace.csproj                # .NET 10 WinExe (net10.0-windows) inkl. nativem app.ico & Determinismus
├── LICENSE                              # MIT-Lizenz (TrafficTrace)
├── THIRD-PARTY-NOTICES.txt              # Vollständige Drittanbieter-Lizenzen (ISC, MIT, Apache-2.0, Public Domain)
├── CHANGELOG.md                         # Versions- und Änderungshistorie
├── SECURITY.md                          # Sicherheitsarchitektur & verantwortungsvolle Schwachstellen-Meldung
├── publish-local.ps1                    # Lokales Build-, Deploy- & DB-Migrationsskript (%LocalAppData%)
├── installer/
│   └── TrafficTrace.iss               # Inno-Setup-6-Skript für den Windows-Setup-Installer (x64)
├── Resources/
│   └── app.ico                          # Mehrstufiges Windows-Anwendungssymbol (16–256 px)
├── Data/
│   ├── TrafficDatabase.cs               # SQLite WAL, Schema, Migrationen, Batch-Writes, DNS/Settings/Aliase
│   ├── TrafficDatabase.Maintenance.cs   # Löschen, 30-Tage-Verdichtung, WAL/VACUUM & Online-Backup/Restore
│   ├── TrafficDatabase.Queries.cs       # Summary, Timeline (Ringpuffer), Sankey, Sparklines & RAM-Scan-Caches
│   └── TrafficDatabase.Analytics.cs     # Datenbudget, Chronik/Prognose, 7×24-Heatmap, Treemap & Host-Inspektor
├── Models/
│   └── ApiModels.cs                     # DTOs, UiContract & interne Datenstrukturen
├── Services/
│   ├── EtwTrafficCollector.cs           # Windows ETW NetworkTCPIP + Process + 250ms-Micro-Buffer
│   ├── TrafficAggregator.cs             # Echtzeit-Aggregation, 360s-Ringpuffer & SSE-Broadcasting
│   ├── DnsCacheService.cs               # 3-stufiger DNS-Cache (OS-Cache, SQLite, ETW, Reverse-DNS, Host→IP)
│   ├── ProcessCacheService.cs           # PID-zu-App-Mapping & svchost-Dienstauflösung
│   ├── IpClassifier.cs                  # LAN / IPv6-/64 / Multicast / Loopback-Klassifikation
│   ├── DomainGroupingHelper.cs          # Basis-Domain-Gruppierung
│   ├── IdleAndAlertService.cs           # Abwesenheits-Tracking (GetLastInputInfo) & Upload-Spike-Wächter
│   ├── IconExtractorService.cs          # Windows .exe-Icon-Extraktion & PNG-Cache
│   ├── SettingsService.cs               # Einstellungen, Ignorierliste, Host-Aliase & Datenbudget
│   ├── WindowLauncher.cs                # De-elevated Browser- & Edge/Chrome --app App-Fenster-Starter (Win32-Token)
│   ├── NetworkBindingGuard.cs           # Strikte Loopback-Validierung aller Kestrel-Bindungsquellen
│   ├── TrayIconService.cs               # Windows System-Tray-Icon, Menü & Benachrichtigungen
│   ├── TrayFlyoutForm.cs                # Kompaktes Taskleisten-Mini-Flyout
│   ├── SpeedOverlayForm.cs              # Verschiebbares Always-on-Top Desktop-Speed-Widget
│   ├── AutostartService.cs              # Windows-Aufgabenplanung (schtasks)
│   └── MockTrafficService.cs            # 30-Tage-Demo-Generator & Live-Simulator
├── tests/
│   └── TrafficTrace.Tests/            # Automatisierte Unit- & Integrations-Test-Suite (auch in CI)
└── wwwroot/
    ├── index.html                       # Single-Page-App (ohne Build-Step, mit Zero-Stale-Cache-Guard)
    ├── favicon.svg                      # Vektor-Favicon für Browser & App-Fenster
    ├── css/styles.css                   # Helles & dunkles Violett/Dunkelblau-Theme
    ├── js/app.js                        # D3.js-Charts, Cross-Filtering, Host-Inspektor, Shortcuts & Modale
    └── lib/                             # Lokal gebündeltes D3.js v7 & d3-sankey (100 % offline)
```

---

## Datenschutz & Sicherheit

Um transparent zu unterscheiden, welche Netzwerkaktivitäten tatsächlich von TrafficTrace ausgehen und welche nur beobachtet werden:

- **Keine direkte Telemetrie & keine Cloud-Verbindungen:** TrafficTrace enthält weder Telemetrie, Analyse-Tracker noch automatische Update-Checks oder externe CDN-Aufrufe — alle Web-Assets inklusive D3.js v7 und `d3-sankey` liegen lokal in `wwwroot/lib/`.
- **Optionale Reverse-DNS-Auflösung (PTR):** Als einzige von TrafficTrace selbst initiierte Netzwerkanfrage kann der Hintergrund-Resolver für unbekannte IP-Adressen PTR-Abfragen über den in Windows konfigurierten DNS-Server auslösen. Diese Funktion lässt sich in den Einstellungen unter **Reverse-DNS-Auflösung (PTR)** jederzeit deaktivieren; lokale Quellen (passives DNS-ETW, Windows-Resolver-Cache mit `DNS_QUERY_NO_WIRE_QUERY` und SQLite-`dns_cache`) bleiben auch dann vollständig aktiv.
- **Windows-eigene Netzwerkaktivitäten & Verkehr anderer Anwendungen:** Verbindungen von Windows-Systemdiensten (z. B. DNS-Client, Windows Update, NCSI, SmartScreen/Defender) sowie der normale Datenverkehr anderer installierter Anwendungen stammen nicht von TrafficTrace, sondern werden lediglich passiv über Windows-ETW erfasst.
- **Strikte Loopback-Bindung & sicherer Browserstart:** Alle Kestrel-Konfigurationsquellen (`--urls`, `ASPNETCORE_URLS`, `DOTNET_URLS`, `Kestrel:Endpoints`) werden beim Start zwingend auf reine Loopback-Adressen (`localhost`, `127.0.0.1`, `[::1]`) geprüft; Wildcards (`0.0.0.0`, `*`, `+`, `[::]`) und LAN-IPs werden abgelehnt. Läuft TrafficTrace erhöht als Administrator, startet es Browser-Fenster über das verifizierte nicht erhöhte Windows-Shell-Token (De-Elevation).
- **Browser-Schutz & Datentrennung:** Ein globaler DNS-Rebinding-Schutz (`HostSecurityGuard`) sowie Loopback-, `Origin`-, `Sec-Fetch-Site`- und `X-TrafficTrace: 1`-Prüfungen schützen die lokale API gegen Cross-Origin-Zugriffe fremder Websites. Alle Laufzeitdaten liegen isoliert in `%LocalAppData%\TrafficTrace\storage` (installiert) bzw. `storage/` (portabel).
- Weitere Details sowie die Abgrenzung des lokalen Sicherheitsmodells stehen in [SECURITY.md](SECURITY.md).

---

## Lizenz

Veröffentlicht unter der [MIT-Lizenz](LICENSE) (`Copyright (c) 2026 Waffel_Weapon`).  
Alle Drittanbieter-Lizenzen (ISC für D3.js / `d3-sankey`, MIT für .NET- & Microsoft-Pakete, Apache-2.0 für `SQLitePCLRaw` und Public Domain für SQLite) sind vollständig in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) dokumentiert und liegen auch dem Installer und der Portable-Version bei.
