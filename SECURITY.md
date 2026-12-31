# Sicherheitsrichtlinie (Security Policy)

## Sicherheits- und Datenschutzarchitektur

**TrafficTrace** ist bewusst als rein lokales, schlankes Desktop-Werkzeug konzipiert:

- **100 % lokal & offline:** Es finden keinerlei ausgehende Verbindungen zu Cloud-Diensten, Update-Servern, Analyse-Plattformen oder externen CDNs statt. Auch D3.js v7 und `d3-sankey` liegen vollständig lokal in `wwwroot/lib/`.
- **Loopback-Bindung:** Der eingebettete ASP.NET-Core-Webserver bindet standardmäßig ausschließlich an die lokale Loopback-Schnittstelle (`http://localhost:5180` / `127.0.0.1` / `::1`) und ist aus dem Netzwerk heraus nicht erreichbar.
- **Globaler DNS-Rebinding-Schutz (`HostSecurityGuard`):** Jede eingehende HTTP-Anfrage (GET, POST, DELETE und statische Dateien) wird darauf geprüft, dass sowohl die Remote-IP-Adresse als auch der HTTP-`Host`-Header zwingend auf Loopback (`localhost`, `127.0.0.1`, `[::1]`) zeigen. Fremde `Host`-Header werden mit `HTTP 403 Forbidden` abgewiesen.
- **CSRF- & Cross-Origin-Schutz:** Alle zustandsverändernden Endpunkte (`POST` / `DELETE` unter `/api/*`) prüfen zusätzlich `Sec-Fetch-Site`, `Origin` (nur lokale Herkunft erlaubt) sowie den Pflicht-Header `X-TrafficTrace: 1`, sodass fremde Websites im Browser keine Aktionen (wie Löschen, Restore oder Shutdown) auslösen können.
- **Privilegien- und Datentrennung:** Administratorrechte werden ausschließlich für die Windows-ETW-Kernel-Sitzung (`NetworkTCPIP | Process`) benötigt. Bei installierten Builds liegen alle Benutzerdaten (SQLite-Datenbank, Backups und gecachte Icons) sauber getrennt vom schreibgeschützten Programmordner in `%LocalAppData%\TrafficTrace\storage`.

## Unterstützte Versionen

Sicherheitskorrekturen werden jeweils für den aktuellen Release-Stand bereitgestellt:

| Version | Unterstützt |
| :--- | :---: |
| `1.0.x` | Ja |

## Sicherheitslücken melden

Bitte melde mögliche Sicherheitslücken **nicht** über öffentliche Issues, sondern verantwortungsvoll über **GitHub Security Advisories** (*Private Vulnerability Reporting* im Tab **Security** dieses Repositories).

Hilfreiche Angaben für eine schnelle Prüfung:
- Betroffene TrafficTrace-Version und Windows-Version
- Kurze Beschreibung der Sicherheitslücke und der möglichen Auswirkung
- Schritte zur Reproduktion (möglichst minimal)

Wir prüfen Meldungen schnellstmöglich und koordinieren einen Fix vor einer Veröffentlichung.
