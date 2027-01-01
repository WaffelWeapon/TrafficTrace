using System.Reflection;

namespace TrafficTrace.Models;

/// <summary>
/// Gemeinsamer UI-/API-Vertrag zur automatischen Erkennung veralteter Browser-Cache-Stände
/// (Zero-Stale-Cache-Guard zwischen index.html und Backend).
/// </summary>
public static class UiContract
{
    /// <summary>Fortlaufende Vertrags-Version, die exakt mit data-ui-version in index.html übereinstimmen muss.</summary>
    public const int Version = 11;

    /// <summary>Anwendungs-Version (SemVer), dynamisch aus den Assembly-Metadaten (inkl. -p:Version) gelesen.</summary>
    public static readonly string AppVersion = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var info = typeof(UiContract).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }
        return typeof(UiContract).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
    }
}

/// <summary>
/// Normalisiert und prüft den Traffic-Geltungsbereich (Scope):
/// "all" (Gesamt), "external" (nur Internet) oder "local" (nur lokales Heimnetz/LAN).
/// </summary>
public static class TrafficScopeHelper
{
    /// <summary>Alle Verbindungen (Extern und Lokal zusammen).</summary>
    public const string All = "all";

    /// <summary>Ausschließlich externer Internet-Traffic (is_local = 0).</summary>
    public const string External = "external";

    /// <summary>Ausschließlich lokaler LAN-/Heimnetz-Traffic (is_local = 1).</summary>
    public const string Local = "local";

    /// <summary>Normalisiert beliebige Eingaben (Groß-/Kleinschreibung, leer) auf einen gültigen Scope-Wert.</summary>
    public static string Normalize(string? scope)
    {
        if (string.Equals(scope, Local, StringComparison.OrdinalIgnoreCase)) return Local;
        if (string.Equals(scope, External, StringComparison.OrdinalIgnoreCase)) return External;
        return All;
    }

    /// <summary>Prüft, ob ein Eintrag mit dem Flag <paramref name="isLocal"/> zum normalisierten Scope passt.</summary>
    public static bool Matches(bool isLocal, string normalizedScope)
    {
        return normalizedScope switch
        {
            Local => isLocal,
            External => !isLocal,
            _ => true
        };
    }
}

/// <summary>
/// Zentrale Laufzeitkonfiguration der Anwendung (Modus, Pfade, Port und Autostart-Kontext).
/// </summary>
public sealed record AppConfig(
    bool IsMock,
    bool IsAdmin,
    bool Headless,
    bool StartedFromAutostart,
    string ModeLabel,
    string? BannerMessage,
    string StorageDir,
    string DatabasePath,
    string IconCacheDir,
    string ListenUrl,
    string ExecutablePath
);

/// <summary>
/// Aktueller Status des optionalen Internet-Datenbudgets (zählt ausschließlich externen Traffic in Bytes).
/// </summary>
public sealed record BudgetStatusDto(
    bool Enabled,
    double LimitGb,
    long LimitBytes,
    string Period,
    int WarnPercent,
    long UsedExternalBytes,
    double UsedPercent,
    bool IsWarning,
    bool IsExceeded
);

/// <summary>
/// Benutzerdefinierter Anzeigename (Alias) für einen Hostnamen oder eine lokale IP-Adresse.
/// </summary>
public sealed record HostAliasDto(
    string Host,
    string Alias
);

/// <summary>
/// Anfrage zum Setzen oder Entfernen (leerer Alias) eines benutzerdefinierten Host-Alias.
/// </summary>
public sealed record SetHostAliasRequest(
    string Host,
    string? Alias
);

/// <summary>
/// System- und Laufzeitstatus für /api/status (Zeitstempel als Unix-Sekunden UTC).
/// </summary>
public sealed record StatusResponse(
    bool IsMock,
    bool IsAdmin,
    bool AutostartEnabled,
    bool IsPaused,
    bool ShowMulticast,
    bool NotifyNewApps,
    string ModeLabel,
    string? BannerMessage,
    long MinTimestamp,
    long MaxTimestamp,
    long ServerTime,
    BudgetStatusDto Budget,
    int UiVersion = UiContract.Version,
    string AppVersion = "1.1.0"
);

/// <summary>Anfrage zum Aktivieren oder Deaktivieren des Windows-Aufgabenplanungs-Autostarts.</summary>
public sealed record AutostartRequest(bool Enabled);

/// <summary>Antwort auf eine Autostart-Änderung inkl. Statusmeldung für die UI.</summary>
public sealed record AutostartResponse(
    bool Enabled,
    bool Success,
    string Message
);

/// <summary>Anfrage zum Pausieren oder Fortsetzen der Traffic-Erfassung.</summary>
public sealed record PauseRequest(bool Paused);

/// <summary>Antwort mit dem aktuellen Pause-Zustand.</summary>
public sealed record PauseResponse(bool IsPaused);

/// <summary>
/// Partielle Aktualisierung der persistierten Benutzereinstellungen (null-Werte bleiben unverändert).
/// </summary>
public sealed record UpdateSettingsRequest(
    bool? ShowMulticast,
    bool? NotifyNewApps,
    double? BudgetGb = null,
    string? BudgetPeriod = null,
    int? BudgetWarnPercent = null,
    bool? TrayLeftClickFlyout = null,
    bool? ShowSpeedOverlay = null,
    bool? OpenInAppWindow = null,
    int? IdleMinutesThreshold = null,
    int? UploadAlertMb = null,
    bool? EnableReverseDns = null
);

/// <summary>Eintrag der Ignorierliste (Kind: "app" oder "host").</summary>
public sealed record IgnoredRuleDto(
    string Kind,
    string Pattern
);

/// <summary>Anfrage zum Hinzufügen einer Ignorierregel, optional inkl. sofortigem Löschen bisheriger Daten.</summary>
public sealed record AddIgnoreRuleRequest(
    string Kind,
    string Pattern,
    bool DeleteExisting = false
);

/// <summary>Anfrage zum Öffnen des Speicherorts einer Anwendung im Windows-Explorer.</summary>
public sealed record ExplorerRequest(string AppName);

/// <summary>Antwort der Explorer-Aktion inkl. aufgelöstem .exe-Pfad.</summary>
public sealed record ExplorerResponse(
    bool Success,
    string? ExePath,
    string Message
);

/// <summary>
/// Dateigrößen- und Zeilenstatistiken der SQLite-Datenbank inkl. WAL-Journal (Größen in Bytes).
/// </summary>
public sealed record DatabaseStatsDto(
    long DbFileBytes,
    long WalFileBytes,
    long TotalBytes,
    long MinuteRows,
    long HourRows,
    long KnownAppsCount,
    long CachedDnsCount
);

/// <summary>Ergebnis einer Datenbank-Verdichtung und VACUUM-Optimierung (Größen in Bytes).</summary>
public sealed record OptimizeDatabaseResponse(
    long BeforeBytes,
    long AfterBytes,
    long SavedBytes,
    int CompactedMinuteRows
);

/// <summary>Vollständige Konfigurationsantwort für das Einstellungs-Modal (/api/settings).</summary>
public sealed record SettingsResponse(
    bool ShowMulticast,
    bool NotifyNewApps,
    bool AutostartEnabled,
    bool IsPaused,
    IReadOnlyList<string> IgnoredApps,
    IReadOnlyList<string> IgnoredHosts,
    DatabaseStatsDto DbStats,
    BudgetStatusDto Budget,
    IReadOnlyList<HostAliasDto> HostAliases,
    bool TrayLeftClickFlyout = true,
    bool ShowSpeedOverlay = false,
    bool OpenInAppWindow = false,
    int IdleMinutesThreshold = 10,
    int UploadAlertMb = 0,
    bool EnableReverseDns = true
);

/// <summary>Antwort nach dem Löschen historischer Traffic-Einträge.</summary>
public sealed record DeleteTrafficResponse(int DeletedRows);

/// <summary>Aktuelle Gesamt-Übertragungsrate in Bytes pro Sekunde.</summary>
public sealed record LiveRateDto(
    long BytesInPerSec,
    long BytesOutPerSec
);

/// <summary>Aktuelle Live-Rate (Bytes/s) je App oder Host, aufgeteilt nach Gesamt und Lokal.</summary>
public sealed record LiveEntryRateDto(
    long BytesInPerSec,
    long BytesOutPerSec,
    long LocalInPerSec,
    long LocalOutPerSec
);

/// <summary>
/// Aggregierte Traffic-Kennzahlen einer Anwendung im gewählten Zeitraum (Volumina in Bytes,
/// FirstSeen/LastSeen in Unix-Sekunden, optionale 16-Slot-Sparkline).
/// </summary>
public sealed record AppTrafficDto(
    string AppName,
    string AppPath,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    long ExternalBytes,
    long LocalBytes,
    bool IsLocalOnly,
    int HostCount,
    long FirstSeen,
    long LastSeen,
    bool IsNew,
    double SharePercent = 0,
    IReadOnlyList<long>? Sparkline = null
);

/// <summary>Einzelne Subdomain innerhalb eines gruppierten Basis-Domain-Eintrags (Volumina in Bytes).</summary>
public sealed record SubhostTrafficDto(
    string Host,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    bool IsLocal,
    string? Alias = null
);

/// <summary>
/// Aggregierter Host- oder Basis-Domain-Eintrag inkl. Haupt-App, Lokal-Kennzeichen und optionalen Subdomains.
/// </summary>
public sealed record HostTrafficDto(
    string Host,
    string PrimaryApp,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    bool IsLocal,
    int AppCount,
    int SubhostCount,
    IReadOnlyList<SubhostTrafficDto>? Subhosts,
    string? Alias = null
);

/// <summary>Gesamtsummen (in Bytes) für den aktiven Zeitraum inkl. Extern-/Lokal-Aufteilung.</summary>
public sealed record TotalsDto(
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    long ExternalBytes,
    long LocalBytes
);

/// <summary>Vergleichswerte der direkt vorausgegangenen gleich langen Vorperiode inkl. prozentualem Delta.</summary>
public sealed record PreviousTotalsDto(
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    double? DeltaPercent
);

/// <summary>
/// Hauptantwort von /api/summary für Listen-Ansicht und Halbkreis-Tacho (From/To in Unix-Sekunden).
/// </summary>
public sealed record SummaryResponse(
    long From,
    long To,
    string Scope,
    TotalsDto Totals,
    LiveRateDto LiveRate,
    IReadOnlyList<AppTrafficDto> Apps,
    IReadOnlyList<HostTrafficDto> Hosts,
    PreviousTotalsDto? PreviousTotals = null
);

/// <summary>Einzelner Datenpunkt der Area-Timeline (Ts in Unix-Sekunden, Download/Upload in Bytes pro Bucket).</summary>
public sealed record TimelinePointDto(
    long Ts,
    long BytesIn,
    long BytesOut
);

/// <summary>Zeitreihe einer einzelnen Top-App (oder "Andere") für den gestapelten Timeline-Modus.</summary>
public sealed record TimelineAppSeriesDto(
    string AppName,
    bool IsOther,
    long TotalBytes,
    IReadOnlyList<long> Values
);

/// <summary>Zeitreihen-Antwort von /api/timeline inkl. Schrittweite in Sekunden und optionalen App-Serien.</summary>
public sealed record TimelineResponse(
    long From,
    long To,
    long StepSeconds,
    IReadOnlyList<TimelinePointDto> Points,
    IReadOnlyList<TimelineAppSeriesDto>? AppSeries = null
);

/// <summary>Knoten im D3-Sankey-Flussdiagramm (Type: "app" oder "host", Volumina in Bytes).</summary>
public sealed record SankeyNodeDto(
    string Id,
    string Name,
    string Type,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    bool IsLocal,
    long LocalBytes,
    string? Alias = null
);

/// <summary>Verbindung (Datenstrom in Bytes) zwischen einer App und einem Host im Sankey-Diagramm.</summary>
public sealed record SankeyLinkDto(
    string Source,
    string Target,
    long Value,
    long BytesIn,
    long BytesOut,
    string AppName,
    string HostName,
    bool IsLocal,
    string? HostAlias = null
);

/// <summary>Antwort von /api/sankey mit allen Knoten und Flüssen im Zeitraum [From, To] (Unix-Sekunden).</summary>
public sealed record SankeyResponse(
    long From,
    long To,
    IReadOnlyList<SankeyNodeDto> Nodes,
    IReadOnlyList<SankeyLinkDto> Links
);

/// <summary>
/// Einzelner Kalender-Bucket (Tag oder Monat) der Chronik-Ansicht inkl. optionaler kumulativer Monatsprognose.
/// </summary>
public sealed record ChronicleBucketDto(
    string Label,
    string FullLabel,
    long From,
    long To,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    long ExternalBytes,
    long LocalBytes,
    string? TopApp,
    bool IsToday = false,
    bool IsFuture = false,
    long CumulativeBytes = 0,
    long? ProjectedCumulativeBytes = null,
    long? ProjectedLowBytes = null,
    long? ProjectedHighBytes = null
);

/// <summary>
/// Antwort von /api/chronicle für 30-Tage-, 12-Monats- und Monats-Prognose-Ansicht (alle Volumina in Bytes).
/// </summary>
public sealed record ChronicleResponse(
    string Mode,
    long TodayExternalBytes,
    long TodayLocalBytes,
    long MonthExternalBytes,
    long MonthLocalBytes,
    long AverageBytesPerBucket,
    string? PeakLabel,
    long PeakBytes,
    BudgetStatusDto Budget,
    IReadOnlyList<ChronicleBucketDto> Buckets,
    long ProjectedMonthEndBytes = 0,
    long ProjectedMonthEndExternalBytes = 0,
    long DailyPaceBytes = 0,
    string? ForecastNote = null,
    long YesterdayBytes = 0,
    double? TodayDeltaPercent = null
);

/// <summary>Anteil einer einzelnen Anwendung am Gesamtvolumen eines bestimmten Hosts.</summary>
public sealed record HostAppShareDto(
    string AppName,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    double SharePercent
);

/// <summary>
/// Detailantwort für den Host-Inspektor (/api/host-details): Sichtung, beteiligte Apps, DNS-IPs und 16-Slot-Trend.
/// </summary>
public sealed record HostDetailsResponse(
    string Host,
    string? Alias,
    bool IsLocal,
    bool GroupDomains,
    long FirstSeen,
    long LastSeen,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    IReadOnlyList<HostAppShareDto> Apps,
    IReadOnlyList<string> ResolvedIps,
    IReadOnlyList<SubhostTrafficDto> Subhosts,
    IReadOnlyList<long> Sparkline
);

/// <summary>
/// Aufgezeichnete oder laufende Abwesenheits-Sitzung ("Was lief, als ich weg war?", Zeitstempel in Unix-Sekunden).
/// </summary>
public sealed record IdleSessionDto(
    long Id,
    long StartTs,
    long EndTs,
    long DurationSeconds,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    string TopApp,
    bool IsOngoing
);

/// <summary>Antwort von /api/idle-sessions mit aktueller Inaktivitäts-Schwelle und Sitzungsliste.</summary>
public sealed record IdleSessionsResponse(
    int ThresholdMinutes,
    bool IsCurrentlyIdle,
    long? CurrentIdleSince,
    IReadOnlyList<IdleSessionDto> Sessions
);

/// <summary>Einzelne Zelle der 7×24-Aktivitäts-Heatmap (DayOfWeek: 0 = Mo bis 6 = So, Hour: 0–23 Ortszeit).</summary>
public sealed record HeatmapCellDto(
    int DayOfWeek,
    int Hour,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    long ExternalBytes,
    long LocalBytes,
    string? TopApp,
    string? TopHost,
    string? TopHostAlias
);

/// <summary>Antwort von /api/heatmap mit allen 168 Zellen sowie Peak-Zeitfenster und Nacht-Anteil (00–06 Uhr).</summary>
public sealed record HeatmapResponse(
    long From,
    long To,
    string Scope,
    long TotalBytes,
    long MaxCellBytes,
    string? PeakSlotLabel,
    long PeakSlotBytes,
    string? PeakDayLabel,
    long PeakDayBytes,
    double NightSharePercent,
    long NightBytes,
    IReadOnlyList<HeatmapCellDto> Cells
);

/// <summary>Host-Kachel innerhalb einer App-Gruppe in der interaktiven Volumen-Treemap.</summary>
public sealed record TreemapHostNodeDto(
    string Host,
    string? Alias,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    bool IsLocal,
    double ShareOfAppPercent
);

/// <summary>App-Kachel der obersten Ebene in der hierarchischen Volumen-Treemap.</summary>
public sealed record TreemapAppNodeDto(
    string AppName,
    bool IsOther,
    long BytesIn,
    long BytesOut,
    long TotalBytes,
    long ExternalBytes,
    long LocalBytes,
    double SharePercent,
    int HostCount,
    IReadOnlyList<TreemapHostNodeDto> Children
);

/// <summary>Antwort von /api/treemap mit hierarchischer App→Host-Aufschlüsselung (Volumina in Bytes).</summary>
public sealed record TreemapResponse(
    long From,
    long To,
    string Scope,
    long TotalBytes,
    IReadOnlyList<TreemapAppNodeDto> Apps
);

/// <summary>
/// Kompakter Werttyp für den 250-ms-ETW-Micro-Buffer zur Reduktion von Lock- und GC-Overhead auf dem Hotpath.
/// </summary>
public readonly record struct TrafficMicroRecord(
    string AppName,
    string AppPath,
    string Host,
    long BytesIn,
    long BytesOut,
    bool IsLocal
);

/// <summary>
/// Sekündliches Echtzeit-Event für den Server-Sent-Events-Stream (/api/live, Raten in Bytes/s).
/// </summary>
public sealed record LiveTickDto(
    long Timestamp,
    bool IsPaused,
    long BytesInPerSec,
    long BytesOutPerSec,
    long ExternalInPerSec,
    long ExternalOutPerSec,
    long LocalInPerSec,
    long LocalOutPerSec,
    Dictionary<string, LiveEntryRateDto> ByApp,
    Dictionary<string, LiveEntryRateDto> ByHost
);

/// <summary>Zusammengesetzter Schlüssel für Minuten-Buckets im RAM-Puffer des Aggregators.</summary>
public readonly record struct TrafficBucketKey(
    long TsMinute,
    string AppName,
    string Host
);

/// <summary>Veränderlicher Akkumulator für ungeschriebene Bytes innerhalb eines Minuten-Buckets im RAM.</summary>
public sealed class TrafficBucketDelta
{
    public string AppPath { get; set; } = string.Empty;
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public bool IsLocal { get; set; }
}

/// <summary>Unveränderlicher Minuten-Datensatz für Batch-UPSERTs in SQLite sowie RAM-Overlay-Merges.</summary>
public sealed record TrafficWriteRow(
    long TsMinute,
    string AppName,
    string AppPath,
    string Host,
    long BytesIn,
    long BytesOut,
    bool IsLocal = false
);

/// <summary>Sekundengenauer Eintrag im 120-Sekunden-Ringpuffer für hochauflösende Live-Timelines (5 Min / 1 Std).</summary>
public readonly record struct SecondTrafficSample(
    long TsSecond,
    string AppName,
    string Host,
    long BytesIn,
    long BytesOut,
    bool IsLocal = false
);
