# Änderungsprotokoll (Changelog)

Alle wesentlichen Änderungen an **TrafficTrace** werden in dieser Datei dokumentiert.  
Das Format orientiert sich an [Keep a Changelog](https://keepachangelog.com/de/1.1.0/) und [Semantic Versioning](https://semver.org/).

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
