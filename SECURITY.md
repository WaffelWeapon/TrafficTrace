# Sicherheitsrichtlinie (Security Policy)

## Sicherheits- und Datenschutzarchitektur

**TrafficTrace** ist als lokales, ressourcenschonendes Windows-Desktop-Werkzeug konzipiert. Die folgende Übersicht beschreibt präzise, welche Netzwerkaktivitäten TrafficTrace selbst auslösen kann und welche Schutzmechanismen greifen.

### Netzwerkaktivität & klare Abgrenzung

- **Direkte Telemetrie, Cloud-Dienste & CDNs (keine vorhanden):** TrafficTrace sendet keinerlei Telemetrie-, Diagnose-, Nutzungs- oder Absturzdaten, führt keine automatischen Update-Abfragen durch und lädt keine externen Skripte oder Schriftarten. D3.js v7 und `d3-sankey` sind vollständig lokal in `wwwroot/lib/` gebündelt.
- **Optionale Reverse-DNS-Auflösung (PTR):** TrafficTrace kann — sofern in den Einstellungen die Option **Reverse-DNS-Auflösung (PTR)** aktiviert ist (Standard: aktiv) — für bisher unbekannte IP-Adressen asynchrone Reverse-DNS-Abfragen (`Dns.GetHostEntryAsync`) über den im Betriebssystem konfigurierten DNS-Resolver anstoßen, um IP-Adressen auf Hostnamen abzubilden. Wird diese Einstellung deaktiviert, initiiert TrafficTrace selbst keine ausgehenden Reverse-DNS-Abfragen mehr; alle rein lokalen Quellen (SQLite-`dns_cache`, Windows-DNS-Resolver-Cache mit `DNS_QUERY_NO_WIRE_QUERY` und passives ETW `Microsoft-Windows-DNS-Client`) werden weiterhin verwendet.
- **Windows-eigene Netzwerkaktivitäten:** Betriebssystemkomponenten von Windows (z. B. DNS-Client-Dienst, Windows Update, NCSI-Verbindungsprüfung, SmartScreen/Defender oder Zertifikatsprüfungen) können unabhängig von TrafficTrace eigene Netzwerkverbindungen aufbauen.
- **Normaler Netzwerkverkehr anderer Anwendungen:** Sämtlicher regulärer Datenverkehr laufender Programme auf dem Rechner wird von TrafficTrace ausschließlich passiv über Windows-ETW (`NetworkTCPIP`) beobachtet und lokal in SQLite gespeichert.

### Schutzmaßnahmen der Anwendung

- **Gehärtete Kestrel-Loopback-Bindung (`NetworkBindingGuard`):** Beim Start werden sämtliche möglichen Konfigurationsquellen (`--urls` inklusive mehrerer URLs und Mehrfachangaben, `--port`, `ASPNETCORE_URLS`, `DOTNET_URLS`, `ASPNETCORE_HTTP_PORTS`/`HTTPS_PORTS` sowie `Kestrel:Endpoints` aus `IConfiguration`) vollständig validiert. Zugelassen sind ausschließlich lokale Loopback-Adressen (`localhost`, `127.0.0.1` und `[::1]`). Wildcard-Bindungen (`0.0.0.0`, `*`, `+`, `[::]`), LAN-IPs und gemischte lokale/externe Listen werden mit einer eindeutigen Fehlermeldung vor dem Öffnen eines Sockets abgelehnt.
- **De-Elevation beim Browserstart (`WindowLauncher`):** Läuft TrafficTrace mit Administratorrechten (für Windows-ETW), wird beim Öffnen des Dashboards — sowohl im Edge-/Chrome-App-Modus (`--app`) als auch beim Standardbrowser-Fallback — **niemals** ein Browserprozess mit erhöhten Rechten gestartet. Stattdessen prüft TrafficTrace das Token des interaktiven Windows-Desktop-Shell-Prozesses (`GetShellWindow`, Sitzungs-Abgleich, `TokenElevation == 0`, Medium-Integrity-Level) und startet den Browser über `CreateProcessWithTokenW` im normalen Benutzerkontext. Ist kein verifizierter nicht erhöhter Shell-Kontext verfügbar (z. B. Explorer nicht aktiv), wird der Start ohne unsicheren Fallback abgebrochen.
- **Globaler DNS-Rebinding-Schutz (`HostSecurityGuard`):** Jede eingehende HTTP-Anfrage (GET, POST, DELETE und statische Dateien) wird darauf geprüft, dass sowohl die Remote-IP-Adresse als auch der HTTP-`Host`-Header zwingend auf Loopback zeigen. Fremde `Host`-Header werden mit `HTTP 403 Forbidden` abgewiesen.
- **Browser-CSRF- & Cross-Origin-Schutz:** Alle zustandsverändernden Endpunkte (`POST` / `DELETE` unter `/api/*`) prüfen zusätzlich `Sec-Fetch-Site`, `Origin` (nur lokale Herkunft erlaubt) sowie den Pflicht-Header `X-TrafficTrace: 1`, sodass fremde Websites im Browser keine Aktionen (wie Löschen, Backup-Restore oder Shutdown) auslösen können.
- **Privilegien-, Daten- und Restore-Härtung:** Administratorrechte werden ausschließlich für die Windows-ETW-Kernel-Sitzung (`NetworkTCPIP | Process`) benötigt. Bei installierten Builds liegen alle Benutzerdaten isoliert in `%LocalAppData%\TrafficTrace\storage`. Datenbank-Backups werden beim Restore inkrementell mit striktem 250-MB-Limit in eine temporäre Staging-Datei gestreamt (ohne RAM-Pufferung im `MemoryStream`), auf SQLite-Header, `PRAGMA quick_check` sowie Pflichtschema geprüft und erst nach einer automatischen `.pre_restore.bak`-Sicherung eingespielt.

### Bekannte Grenze des lokalen Sicherheitsmodells

Der bestehende API-Schutz (`NetworkBindingGuard`, `HostSecurityGuard`, Loopback-Bindung, `Origin`, `Sec-Fetch-Site`, `X-TrafficTrace: 1`) schützt wirksam gegen Zugriffe aus dem Netzwerk und gegen browserbasierte Angriffe fremder Websites (CSRF, CORS, DNS-Rebinding).

**Bewusste Abgrenzung in Version 1.1.x:** Gegenüber *anderen nativen Prozessen, die bereits lokal auf demselben Windows-Rechner im selben Benutzerkontext laufen*, erzwingt die lokale HTTP-API auf `localhost:5180` derzeit **keine** kryptografische Prozess- oder Sitzungs-Authentifizierung. Ein lokal ausgeführter Prozess desselben Benutzers kann eigene HTTP-Header (wie `X-TrafficTrace: 1`) setzen und damit lokale Endpunkte (z. B. `/api/summary`, `/api/shutdown` oder `/api/database/restore`) ansprechen. Diese Grenze ist in v1.1.0 bewusst dokumentiert, um lokale Übergaben (`--replace`, sauberes Beenden beim Inno-Setup-Update, `publish-local.ps1`, Tray-Integration und SSE) ohne Bruch zu erhalten; eine optionale Authentifizierungsschicht gegen lokale Drittprozesse ist Gegenstand einer eigenständigen Architekturentscheidung für künftige Versionen.

## Unterstützte Versionen

Sicherheitskorrekturen werden jeweils für den aktuellen Release-Stand bereitgestellt:

| Version | Unterstützt |
| :--- | :---: |
| `1.1.x` | Ja |
| `1.0.x` | Upgrade auf `1.1.x` empfohlen |

## Sicherheitslücken melden

Bitte melde mögliche Sicherheitslücken **nicht** über öffentliche Issues, sondern verantwortungsvoll über **GitHub Security Advisories** (*Private Vulnerability Reporting* im Tab **Security** dieses Repositories).

Hilfreiche Angaben für eine schnelle Prüfung:
- Betroffene TrafficTrace-Version und Windows-Version
- Kurze Beschreibung der Sicherheitslücke und der möglichen Auswirkung
- Schritte zur Reproduktion (möglichst minimal)

Wir prüfen Meldungen schnellstmöglich und koordinieren einen Fix vor einer Veröffentlichung.
