using System.Collections.Immutable;
using System.Globalization;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Thread-sicherer Konfigurationsdienst mit unveränderlichem Snapshot (<see cref="SettingsSnapshot"/>)
/// für lock-freie Lesezugriffe auf dem ETW-Hotpath (Ignorierliste, Datenbudget, Host-Aliase und Desktop-Optionen).
/// </summary>
public sealed class SettingsService
{
    private const string KeyShowMulticast = "show_multicast";
    private const string KeyNotifyNewApps = "notify_new_apps";
    private const string KeyBudgetGb = "budget_gb";
    private const string KeyBudgetPeriod = "budget_period";
    private const string KeyBudgetWarnPercent = "budget_warn_pct";
    private const string KeyTrayLeftClickFlyout = "tray_flyout";
    private const string KeyShowSpeedOverlay = "speed_overlay";
    private const string KeyOverlayX = "overlay_x";
    private const string KeyOverlayY = "overlay_y";
    private const string KeyOpenInAppWindow = "open_app_window";
    private const string KeyIdleThresholdMin = "idle_threshold_min";
    private const string KeyUploadAlertMb = "upload_alert_mb";
    private const string KeyEnableReverseDns = "enable_reverse_dns";

    private sealed record SettingsSnapshot(
        bool ShowMulticast,
        bool NotifyNewApps,
        double BudgetGb,
        string BudgetPeriod,
        int BudgetWarnPercent,
        bool TrayLeftClickFlyout,
        bool ShowSpeedOverlay,
        int OverlayX,
        int OverlayY,
        bool OpenInAppWindow,
        int IdleMinutesThreshold,
        int UploadAlertMb,
        bool EnableReverseDns,
        ImmutableHashSet<string> IgnoredApps,
        ImmutableHashSet<string> IgnoredHosts,
        ImmutableDictionary<string, string> HostAliases
    );

    private readonly TrafficDatabase _db;
    private readonly object _sync = new();
    private volatile SettingsSnapshot _snapshot = new(
        ShowMulticast: false,
        NotifyNewApps: false,
        BudgetGb: 0,
        BudgetPeriod: "month",
        BudgetWarnPercent: 80,
        TrayLeftClickFlyout: true,
        ShowSpeedOverlay: false,
        OverlayX: int.MinValue,
        OverlayY: int.MinValue,
        OpenInAppWindow: false,
        IdleMinutesThreshold: 10,
        UploadAlertMb: 0,
        EnableReverseDns: true,
        IgnoredApps: ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase),
        IgnoredHosts: ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase),
        HostAliases: ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
    );

    /// <summary>Wird ausgelöst, sobald die Reverse-DNS-Einstellung (PTR) zur Laufzeit umgeschaltet wird.</summary>
    public event Action<bool>? ReverseDnsChanged;

    public SettingsService(TrafficDatabase db)
    {
        _db = db;
    }

    public bool ShowMulticast => _snapshot.ShowMulticast;
    public bool NotifyNewApps => _snapshot.NotifyNewApps;
    public double BudgetGb => _snapshot.BudgetGb;
    public string BudgetPeriod => _snapshot.BudgetPeriod;
    public int BudgetWarnPercent => _snapshot.BudgetWarnPercent;
    public bool TrayLeftClickFlyout => _snapshot.TrayLeftClickFlyout;
    public bool ShowSpeedOverlay => _snapshot.ShowSpeedOverlay;
    public int OverlayX => _snapshot.OverlayX;
    public int OverlayY => _snapshot.OverlayY;
    public bool OpenInAppWindow => _snapshot.OpenInAppWindow;
    public int IdleMinutesThreshold => _snapshot.IdleMinutesThreshold;
    public int UploadAlertMb => _snapshot.UploadAlertMb;
    public bool EnableReverseDns => _snapshot.EnableReverseDns;
    public ImmutableHashSet<string> IgnoredApps => _snapshot.IgnoredApps;
    public ImmutableHashSet<string> IgnoredHosts => _snapshot.IgnoredHosts;
    public ImmutableDictionary<string, string> HostAliases => _snapshot.HostAliases;

    /// <summary>Lädt sämtliche Einstellungen, Ignorierregeln und Host-Aliase aus SQLite in den RAM-Snapshot.</summary>
    public void LoadFromDatabase()
    {
        lock (_sync)
        {
            var settings = _db.LoadSettings();
            var rules = _db.LoadIgnoredRules();
            var aliases = _db.LoadHostAliases();

            bool showMulticast = settings.TryGetValue(KeyShowMulticast, out var sm)
                                 && bool.TryParse(sm, out var parsedSm) && parsedSm;
            bool notifyNewApps = settings.TryGetValue(KeyNotifyNewApps, out var nn)
                                 && bool.TryParse(nn, out var parsedNn) && parsedNn;

            double budgetGb = 0;
            if (settings.TryGetValue(KeyBudgetGb, out var bg)
                && double.TryParse(bg, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedBg)
                && !double.IsNaN(parsedBg) && !double.IsInfinity(parsedBg))
            {
                budgetGb = Math.Clamp(parsedBg, 0, 1_000_000);
            }

            string budgetPeriod = settings.TryGetValue(KeyBudgetPeriod, out var bp)
                                  && bp.Equals("day", StringComparison.OrdinalIgnoreCase)
                ? "day"
                : "month";

            int budgetWarnPct = 80;
            if (settings.TryGetValue(KeyBudgetWarnPercent, out var bw)
                && int.TryParse(bw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
            {
                budgetWarnPct = Math.Clamp(parsedBw, 50, 99);
            }

            bool trayFlyout = !settings.TryGetValue(KeyTrayLeftClickFlyout, out var tf)
                              || !bool.TryParse(tf, out var parsedTf) || parsedTf;
            bool speedOverlay = settings.TryGetValue(KeyShowSpeedOverlay, out var so)
                                && bool.TryParse(so, out var parsedSo) && parsedSo;
            int overlayX = settings.TryGetValue(KeyOverlayX, out var ox) && int.TryParse(ox, NumberStyles.Integer, CultureInfo.InvariantCulture, out var px) ? px : int.MinValue;
            int overlayY = settings.TryGetValue(KeyOverlayY, out var oy) && int.TryParse(oy, NumberStyles.Integer, CultureInfo.InvariantCulture, out var py) ? py : int.MinValue;
            bool openAppWindow = settings.TryGetValue(KeyOpenInAppWindow, out var oaw)
                                 && bool.TryParse(oaw, out var parsedOaw) && parsedOaw;
            int idleThresholdMin = settings.TryGetValue(KeyIdleThresholdMin, out var itm)
                                   && int.TryParse(itm, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedItm)
                ? Math.Clamp(parsedItm, 2, 240)
                : 10;
            int uploadAlertMb = settings.TryGetValue(KeyUploadAlertMb, out var uam)
                                && int.TryParse(uam, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedUam)
                ? Math.Clamp(parsedUam, 0, 100_000)
                : 0;
            bool enableReverseDns = !settings.TryGetValue(KeyEnableReverseDns, out var erd)
                                    || !bool.TryParse(erd, out var parsedErd) || parsedErd;

            var apps = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            var hosts = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in rules)
            {
                if (r.Kind.Equals("app", StringComparison.OrdinalIgnoreCase))
                    apps.Add(r.Pattern);
                else if (r.Kind.Equals("host", StringComparison.OrdinalIgnoreCase))
                    hosts.Add(r.Pattern);
            }

            var aliasBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in aliases)
            {
                if (!string.IsNullOrWhiteSpace(a.Host) && !string.IsNullOrWhiteSpace(a.Alias))
                {
                    aliasBuilder[a.Host.Trim()] = a.Alias.Trim();
                }
            }

            _snapshot = new SettingsSnapshot(
                showMulticast,
                notifyNewApps,
                budgetGb,
                budgetPeriod,
                budgetWarnPct,
                trayFlyout,
                speedOverlay,
                overlayX,
                overlayY,
                openAppWindow,
                idleThresholdMin,
                uploadAlertMb,
                enableReverseDns,
                apps.ToImmutable(),
                hosts.ToImmutable(),
                aliasBuilder.ToImmutable()
            );
        }
    }

    /// <summary>
    /// O(1) In-Memory-Prüfung auf dem ETW-Hotpath mit sofortigem Fast-Path-Exit.
    /// </summary>
    public bool IsIgnored(string appName, string host)
    {
        var snap = _snapshot;
        if (snap.IgnoredApps.Count == 0 && snap.IgnoredHosts.Count == 0)
            return false;

        if (snap.IgnoredApps.Count > 0 && snap.IgnoredApps.Contains(appName))
        {
            return true;
        }

        if (snap.IgnoredHosts.Count > 0)
        {
            if (snap.IgnoredHosts.Contains(host)) return true;
            var baseDomain = DomainGroupingHelper.GetBaseDomain(host);
            if (!baseDomain.Equals(host, StringComparison.OrdinalIgnoreCase) && snap.IgnoredHosts.Contains(baseDomain))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Liefert den benutzerdefinierten Alias eines Hosts oder null, falls keiner hinterlegt ist.</summary>
    public string? GetHostAlias(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        return _snapshot.HostAliases.TryGetValue(host.Trim(), out var alias) ? alias : null;
    }

    /// <summary>Speichert oder entfernt (bei leerem Alias) einen benutzerdefinierten Anzeigenamen für einen Host.</summary>
    public bool SetHostAlias(string host, string? alias)
    {
        var normHost = host?.Trim();
        if (string.IsNullOrWhiteSpace(normHost)) return false;

        var normAlias = alias?.Trim();
        if (string.IsNullOrWhiteSpace(normAlias))
        {
            return RemoveHostAlias(normHost);
        }

        if (normAlias.Length > 64)
        {
            normAlias = normAlias[..64].Trim();
        }

        lock (_sync)
        {
            _db.SetHostAlias(normHost, normAlias);
            var cur = _snapshot;
            _snapshot = cur with { HostAliases = cur.HostAliases.SetItem(normHost, normAlias) };
            return true;
        }
    }

    public bool RemoveHostAlias(string host)
    {
        var normHost = host?.Trim();
        if (string.IsNullOrWhiteSpace(normHost)) return false;

        lock (_sync)
        {
            _db.RemoveHostAlias(normHost);
            var cur = _snapshot;
            _snapshot = cur with { HostAliases = cur.HostAliases.Remove(normHost) };
            return true;
        }
    }

    public IReadOnlyList<HostAliasDto> GetAllHostAliases()
    {
        var aliases = _snapshot.HostAliases;
        if (aliases.Count == 0) return Array.Empty<HostAliasDto>();

        var list = new List<HostAliasDto>(aliases.Count);
        foreach (var kv in aliases.OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(new HostAliasDto(kv.Key, kv.Value));
        }
        return list;
    }

    /// <summary>Speichert die letzte Bildschirmposition des verschiebbaren Desktop-Speed-Widgets.</summary>
    public void SaveOverlayPosition(int x, int y)
    {
        lock (_sync)
        {
            _db.SaveSetting(KeyOverlayX, x.ToString(CultureInfo.InvariantCulture));
            _db.SaveSetting(KeyOverlayY, y.ToString(CultureInfo.InvariantCulture));
            _snapshot = _snapshot with { OverlayX = x, OverlayY = y };
        }
    }

    /// <summary>Aktualisiert die angegebenen Benutzereinstellungen atomar in SQLite und im RAM-Snapshot.</summary>
    public void UpdatePreferences(
        bool? showMulticast,
        bool? notifyNewApps,
        double? budgetGb = null,
        string? budgetPeriod = null,
        int? budgetWarnPercent = null,
        bool? trayLeftClickFlyout = null,
        bool? showSpeedOverlay = null,
        bool? openInAppWindow = null,
        int? idleMinutesThreshold = null,
        int? uploadAlertMb = null,
        bool? enableReverseDns = null)
    {
        bool reverseDnsToggled = false;
        bool newEnableReverseDnsValue;

        lock (_sync)
        {
            var cur = _snapshot;
            var newShowMulticast = showMulticast ?? cur.ShowMulticast;
            var newNotifyNewApps = notifyNewApps ?? cur.NotifyNewApps;
            var newBudgetGb = budgetGb.HasValue
                ? (double.IsNaN(budgetGb.Value) || double.IsInfinity(budgetGb.Value) ? 0 : Math.Clamp(Math.Round(budgetGb.Value, 2), 0, 1_000_000))
                : cur.BudgetGb;
            var newBudgetPeriod = budgetPeriod is not null
                ? (budgetPeriod.Equals("day", StringComparison.OrdinalIgnoreCase) ? "day" : "month")
                : cur.BudgetPeriod;
            var newBudgetWarnPct = budgetWarnPercent.HasValue
                ? Math.Clamp(budgetWarnPercent.Value, 50, 99)
                : cur.BudgetWarnPercent;
            var newTrayFlyout = trayLeftClickFlyout ?? cur.TrayLeftClickFlyout;
            var newSpeedOverlay = showSpeedOverlay ?? cur.ShowSpeedOverlay;
            var newOpenAppWindow = openInAppWindow ?? cur.OpenInAppWindow;
            var newIdleThreshold = idleMinutesThreshold.HasValue
                ? Math.Clamp(idleMinutesThreshold.Value, 2, 240)
                : cur.IdleMinutesThreshold;
            var newUploadAlert = uploadAlertMb.HasValue
                ? Math.Clamp(uploadAlertMb.Value, 0, 100_000)
                : cur.UploadAlertMb;
            newEnableReverseDnsValue = enableReverseDns ?? cur.EnableReverseDns;
            reverseDnsToggled = newEnableReverseDnsValue != cur.EnableReverseDns;

            if (showMulticast.HasValue)
                _db.SaveSetting(KeyShowMulticast, newShowMulticast ? "true" : "false");
            if (notifyNewApps.HasValue)
                _db.SaveSetting(KeyNotifyNewApps, newNotifyNewApps ? "true" : "false");
            if (budgetGb.HasValue)
                _db.SaveSetting(KeyBudgetGb, newBudgetGb.ToString("0.##", CultureInfo.InvariantCulture));
            if (budgetPeriod is not null)
                _db.SaveSetting(KeyBudgetPeriod, newBudgetPeriod);
            if (budgetWarnPercent.HasValue)
                _db.SaveSetting(KeyBudgetWarnPercent, newBudgetWarnPct.ToString(CultureInfo.InvariantCulture));
            if (trayLeftClickFlyout.HasValue)
                _db.SaveSetting(KeyTrayLeftClickFlyout, newTrayFlyout ? "true" : "false");
            if (showSpeedOverlay.HasValue)
                _db.SaveSetting(KeyShowSpeedOverlay, newSpeedOverlay ? "true" : "false");
            if (openInAppWindow.HasValue)
                _db.SaveSetting(KeyOpenInAppWindow, newOpenAppWindow ? "true" : "false");
            if (idleMinutesThreshold.HasValue)
                _db.SaveSetting(KeyIdleThresholdMin, newIdleThreshold.ToString(CultureInfo.InvariantCulture));
            if (uploadAlertMb.HasValue)
                _db.SaveSetting(KeyUploadAlertMb, newUploadAlert.ToString(CultureInfo.InvariantCulture));
            if (enableReverseDns.HasValue)
                _db.SaveSetting(KeyEnableReverseDns, newEnableReverseDnsValue ? "true" : "false");

            _snapshot = cur with
            {
                ShowMulticast = newShowMulticast,
                NotifyNewApps = newNotifyNewApps,
                BudgetGb = newBudgetGb,
                BudgetPeriod = newBudgetPeriod,
                BudgetWarnPercent = newBudgetWarnPct,
                TrayLeftClickFlyout = newTrayFlyout,
                ShowSpeedOverlay = newSpeedOverlay,
                OpenInAppWindow = newOpenAppWindow,
                IdleMinutesThreshold = newIdleThreshold,
                UploadAlertMb = newUploadAlert,
                EnableReverseDns = newEnableReverseDnsValue
            };
        }

        if (reverseDnsToggled)
        {
            try { ReverseDnsChanged?.Invoke(newEnableReverseDnsValue); } catch { }
        }
    }

    /// <summary>Fügt eine neue Ignorierregel (Kind: "app" oder "host") dauerhaft hinzu.</summary>
    public bool AddIgnoredRule(string kind, string pattern)
    {
        var normKind = NormalizeKind(kind);
        var normPattern = pattern?.Trim();
        if (normKind is null || string.IsNullOrWhiteSpace(normPattern)) return false;

        lock (_sync)
        {
            _db.AddIgnoredRule(normKind, normPattern);
            var cur = _snapshot;
            _snapshot = normKind == "app"
                ? cur with { IgnoredApps = cur.IgnoredApps.Add(normPattern) }
                : cur with { IgnoredHosts = cur.IgnoredHosts.Add(normPattern) };
            return true;
        }
    }

    /// <summary>Entfernt eine bestehende Ignorierregel aus SQLite und dem RAM-Snapshot.</summary>
    public bool RemoveIgnoredRule(string kind, string pattern)
    {
        var normKind = NormalizeKind(kind);
        var normPattern = pattern?.Trim();
        if (normKind is null || string.IsNullOrWhiteSpace(normPattern)) return false;

        lock (_sync)
        {
            _db.RemoveIgnoredRule(normKind, normPattern);
            var cur = _snapshot;
            _snapshot = normKind == "app"
                ? cur with { IgnoredApps = cur.IgnoredApps.Remove(normPattern) }
                : cur with { IgnoredHosts = cur.IgnoredHosts.Remove(normPattern) };
            return true;
        }
    }

    public IReadOnlyList<IgnoredRuleDto> GetAllRules()
    {
        var snap = _snapshot;
        var list = new List<IgnoredRuleDto>(snap.IgnoredApps.Count + snap.IgnoredHosts.Count);
        foreach (var a in snap.IgnoredApps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            list.Add(new IgnoredRuleDto("app", a));
        foreach (var h in snap.IgnoredHosts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            list.Add(new IgnoredRuleDto("host", h));
        return list;
    }

    private static string? NormalizeKind(string? kind)
    {
        if (string.Equals(kind, "app", StringComparison.OrdinalIgnoreCase)) return "app";
        if (string.Equals(kind, "host", StringComparison.OrdinalIgnoreCase)) return "host";
        return null;
    }
}
