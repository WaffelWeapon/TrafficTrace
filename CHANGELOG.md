# Änderungsprotokoll (Changelog)

Alle wesentlichen Änderungen an **TrafficTrace** werden in dieser Datei dokumentiert.  
Das Format orientiert sich an [Keep a Changelog](https://keepachangelog.com/de/1.1.0/) und [Semantic Versioning](https://semver.org/).

## [1.1.0] — 2027-01-01

### Sicherheit
- **Browserstart sicher de-elevated (`Services/WindowLauncher.cs`):** Läuft TrafficTrace mit Administratorrechten, werden sowohl Edge-/Chrome-App-Fenster (`--app`) als auch der Standardbrowser-Fallback ausschließlich über das verifizierte, nicht erhöhte Win32-Token der interaktiven Desktop-Shell (`GetShellWindow`, Sitzungs-, `TokenElevation`- und Medium-Integrity-Prüfung, `DuplicateTokenEx`, `CreateEnvironmentBlock`, `CreateProcessWithTokenW`) gestartet. Kein unsicherer Fallback auf einen erhöhten `Process.Start()`-Aufruf; strikte URL- und lokale `.exe`-Pfadvalidierung (lehnt UNC-, relative und manipulierte Pfade ab).
- **Gehärtete Kestrel-Loopback-Bindung (`Services/NetworkBindingGuard.cs`, `Program.cs`):** Validiert sämtliche Bindungsquellen (`--urls` inkl. Semikolon-Listen und Mehrfachangaben, `--port`, `ASPNETCORE_URLS`, `DOTNET_URLS`, `HTTP_PORTS`/`HTTPS_PORTS` sowie `Kestrel:Endpoints` aus `IConfiguration`) strikt auf `localhost`, `127.0.0.1` und `[::1]`. Wildcards (`0.0.0.0`, `*`, `+`, `[::]`), LAN-IPs und gemischte lokale/externe Konfigurationen werden vor dem Öffnen eines Sockets abgelehnt.
- **GitHub-Actions-Härtung (`.github/workflows/build.yml`):** Globale Workflow-Rechte auf `contents: read` reduziert, Release-Veröffentlichung in einen eigenen `release`-Job (`contents: write`, ohne Repo-Checkout) ausgelagert, Actions auf verifizierte offizielle Commit-SHAs gepinnt und einen automatisierten NuGet-Vulnerability-Check (`dotnet list package --vulnerable --include-transitive --format json`) ergänzt.

### Hinzugefügt
- **Optionale Reverse-DNS-Auflösung (PTR):** Neue dauerhafte Einstellung in `SettingsService`, API (`/api/settings`) und Einstellungs-Modal (`UI v11`), um aktive PTR-Abfragen bei unbekannten IPs jederzeit zu deaktivieren, während lokale Cache-Quellen (OS-DNS-Cache mit `DNS_QUERY_NO_WIRE_QUERY`, SQLite-`dns_cache` und passives DNS-ETW) uneingeschränkt aktiv bleiben.
- **Präzisere Dokumentation (`README.md`, `SECURITY.md`):** Klare Trennung zwischen fehlender Telemetrie, optionaler Reverse-DNS-Auflösung (PTR), Windows-eigenem Systemverkehr und normalem Anwendungsverkehr sowie Dokumentation der verbleibenden Grenze gegenüber anderen lokalen Prozessen desselben Benutzers.

### Geändert & Optimiert
- **Datenbank-Bereinigung & Streaming-Restore (`Data/TrafficDatabase*.cs`, `Program.cs`, `wwwroot/js/app.js`):**
  - Automatische Migration (`DROP INDEX IF EXISTS`) entfernt die vier redundanten Alt-Indizes ohne `COLLATE NOCASE`.
  - `CompactOldData()` speichert in `traffic_hour.app_path` künftig `''` (bei Beibehaltung der Spalte und zentraler Pfadauflösung über `app_metadata`).
  - `/api/database/restore` streamt hochgeladene Backups direkt über einen 64-KB-Puffer in eine temporäre Staging-Datei ohne RAM-Pufferung im `MemoryStream` (inkrementelles 250-MB-Limit, Header-Frühprüfung, `PRAGMA quick_check`, Schema-Prüfung, `.pre_restore.bak` und zuverlässiges Aufräumen).

## [1.0.0] — 2026-12-31

### Hinzugefügt
- **Windows-ETW-Datenerfassung (`TraceEvent`):** Echtzeit-Erfassung von TCP & UDP (IPv4 & IPv6) über eine dedizierte Kernel-Session (`NetworkTCPIP | Process`) inkl. selbstheilendem Auto-Reconnect nach Standby/Hibernate, `svchost.exe`-Dienstauflösung über den Service Control Manager und dreistufigem DNS-Cache (OS-Resolver-Cache, SQLite, ETW `Microsoft-Windows-DNS-Client`, asynchrones Reverse-DNS).
- **Lokal (LAN) vs. Extern (Internet):** Automatische Erkennung privater IPv4-Bereiche, aktiver IPv6-`/64`-Heimnetz-Präfixe, Tailscale/CGNAT und lokaler Hostnamen (`.local`, `fritz.box`, `.home.arpa`) inkl. Sofort-Filter **`Alle` | `Extern` | `Lokal`**.
- **SQLite-WAL-Speicherschicht:** Dauerhafte Minuten-Historie (`traffic_minute`), automatische 30-Tage-Stundenverdichtung (`traffic_hour`), Bereinigung abgelaufener DNS-Cache-Einträge, RAM-gecachte Abfragen, 1-Klick-`VACUUM` sowie konsistentes Online-Backup & Restore (`.db`) mit Schema- und Integritätsprüfung.
- **Native System-Tray-Integration (`WinExe`):** Dynamisches Live-Aktivitäts-Icon (überlebt `explorer.exe`-Neustarts), Taskleisten-Mini-Flyout mit Live-Raten je App, verschiebbares Multi-Monitor-Desktop-Speed-Widget, optionaler Edge/Chrome-App-Fenster-Modus (`--app`) und stiller Windows-Autostart über die Aufgabenplanung.
- **Hintergrund- & Datenbudget-Wächter:** Abwesenheits-Tracking („Was lief, als ich weg war?“ via `GetLastInputInfo`), 5-Minuten-Upload-Spike-Warnung sowie Internet-Datenbudget (zählt strikt externen Traffic).
- **4 interaktive D3.js-v7-Ansichten (Light & Dark Mode, 100 % offline):**
  - 2-Spalten-Listenansicht mit Cross-Filtering, 16-Slot-Sparklines, Basis-Domain-Gruppierung, Host-Aliasen sowie App- und Host-Inspektor.
  - Interaktives D3-Sankey-Flussdiagramm (`Apps → Hosts`).
  - 30-Tage-/12-Monats-Chronik & kumulative Monats-Prognose mit `±18 %`-Korridor.
  - Grafische Tiefenanalyse (`7×24`-Aktivitäts-Heatmap, interaktive Volumen-Treemap, logarithmischer Upload-/Download-Quadrant).
  - Unteres Live-Dock mit Halbkreis-Tacho, Vorperioden-Delta, Area-Timeline (`Down/Up` ↔ `Top-Apps`), `d3.brushX()` und Tastatur-Shortcuts.
- **Sicherheit & Auslieferung:** Loopback-Bindung, globaler DNS-Rebinding-Schutz (`HostSecurityGuard`, IPv4 & IPv6 `[::1]`), CSRF-Schutz (`X-TrafficTrace: 1`), automatisierte Test-Suite, Self-Contained `win-x64` Portable-ZIP sowie Inno-Setup-6-Windows-Installer mit SHA-256-Prüfsummen.
