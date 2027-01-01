using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TrafficTrace.Data;
using TrafficTrace.Models;
using TrafficTrace.Services;

const string ClientSecurityHeader = "X-TrafficTrace";

// =========================================================
// 1. CLI-Parameter auswerten (vor CreateBuilder, damit boolesche Flags den Konfigurations-Provider nicht verwirren)
// =========================================================
bool forceMock = args.Any(a => a.Equals("--mock", StringComparison.OrdinalIgnoreCase))
                 || string.Equals(Environment.GetEnvironmentVariable("TRAFFIC_MOCK"), "1", StringComparison.Ordinal);
bool headless = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));
bool startedFromAutostart = args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
bool replaceExisting = args.Any(a => a.Equals("--replace", StringComparison.OrdinalIgnoreCase));
bool cmdEnableAutostart = args.Any(a => a.Equals("--enable-autostart", StringComparison.OrdinalIgnoreCase));
bool cmdDisableAutostart = args.Any(a => a.Equals("--disable-autostart", StringComparison.OrdinalIgnoreCase));
bool cmdUninstallCleanup = args.Any(a => a.Equals("--uninstall-cleanup", StringComparison.OrdinalIgnoreCase));

bool isAdmin = IsRunningAsAdministrator();
string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TrafficTrace.exe");

string? customDb = GetArgValue(args, "--db");

// Vorab-Prüfung aller CLI- und Umgebungs-Bindungsquellen (strikte Loopback-Bindung)
var preBinding = NetworkBindingGuard.ValidateAndResolve(args);
if (!preBinding.IsValid)
{
    Console.Error.WriteLine($"[TrafficTrace Sicherheitsfehler] {preBinding.ErrorMessage}");
    Environment.Exit(1);
    return;
}

var listenUrl = preBinding.PrimaryListenUrl;

if (cmdUninstallCleanup)
{
    await RunUninstallCleanupAsync(listenUrl, exePath, isAdmin);
    Environment.Exit(0);
    return;
}

if (cmdEnableAutostart || cmdDisableAutostart)
{
    using var loggerFactory = LoggerFactory.Create(_ => { });
    var autostartSvc = new AutostartService(loggerFactory.CreateLogger<AutostartService>());
    var (ok, _) = autostartSvc.SetEnabled(cmdEnableAutostart, exePath, isAdmin);
    Environment.Exit(ok ? 0 : 1);
    return;
}

if (await HandleExistingInstanceAsync(listenUrl, isAdmin, forceMock, replaceExisting, startedFromAutostart, headless))
{
    return;
}

var resolvedContentRoot = ResolveContentRoot();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = resolvedContentRoot,
    WebRootPath = Path.Combine(resolvedContentRoot, "wwwroot")
});

// Vollständige Prüfung inkl. IConfiguration (appsettings*.json / Kestrel:Endpoints / Umgebungsvariablen)
var binding = NetworkBindingGuard.ValidateAndResolve(args, configuration: builder.Configuration);
if (!binding.IsValid)
{
    Console.Error.WriteLine($"[TrafficTrace Sicherheitsfehler] {binding.ErrorMessage}");
    Environment.Exit(1);
    return;
}

listenUrl = binding.PrimaryListenUrl;

bool isMock = forceMock || !isAdmin;

string modeLabel;
string? bannerMessage;
if (forceMock)
{
    modeLabel = "Mock-Modus";
    bannerMessage = "Simulationsmodus aktiv (--mock): Angezeigt werden 30 Tage Demo-Historie und simulierter Live-Traffic.";
}
else if (!isAdmin)
{
    modeLabel = "Demo-Fallback (kein Admin)";
    bannerMessage = "Nicht als Administrator gestartet – automatischer Fallback auf Demo-Daten. Für echte Live-ETW-Erfassung im Tray-Menü „Als Administrator neu starten“ wählen oder Autostart aktivieren.";
}
else
{
    modeLabel = "Live ETW";
    bannerMessage = null;
}

// Laufzeitdaten ("storage/") sauber von schreibgeschütztem Program Files und dem C#-Quellordner ("Data/") trennen
string storageDir = StoragePathResolver.ResolveStorageDirectory(builder.Environment.ContentRootPath, AppContext.BaseDirectory);
MigrateLegacyDataDirectory(builder.Environment.ContentRootPath, storageDir);

string dbPath = !string.IsNullOrWhiteSpace(customDb)
    ? Path.GetFullPath(customDb)
    : Path.Combine(storageDir, isMock ? "traffic_mock.db" : "traffic.db");

string iconCacheDir = Path.Combine(storageDir, "icons");

var appConfig = new AppConfig(
    IsMock: isMock,
    IsAdmin: isAdmin,
    Headless: headless,
    StartedFromAutostart: startedFromAutostart,
    ModeLabel: modeLabel,
    BannerMessage: bannerMessage,
    StorageDir: storageDir,
    DatabasePath: dbPath,
    IconCacheDir: iconCacheDir,
    ListenUrl: listenUrl,
    ExecutablePath: exePath
);

if (!binding.HasOnlyKestrelEndpoints)
{
    builder.WebHost.UseUrls(binding.ListenUrls.ToArray());
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

builder.Services.AddSingleton(appConfig);
builder.Services.AddSingleton<TrafficDatabase>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<TrafficAggregator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TrafficAggregator>());
builder.Services.AddSingleton<ProcessCacheService>();
builder.Services.AddSingleton<DnsCacheService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DnsCacheService>());
builder.Services.AddSingleton<IdleAndAlertService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleAndAlertService>());
builder.Services.AddSingleton<IconExtractorService>();
builder.Services.AddSingleton<AutostartService>();

if (!headless)
{
    builder.Services.AddHostedService<TrayIconService>();
}

if (isMock)
{
    builder.Services.AddSingleton<MockTrafficService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MockTrafficService>());
}
else
{
    builder.Services.AddHostedService<EtwTrafficCollector>();
}

var app = builder.Build();

var db = app.Services.GetRequiredService<TrafficDatabase>();
db.Initialize();

var settingsSvc = app.Services.GetRequiredService<SettingsService>();
settingsSvc.LoadFromDatabase();

// Nachträgliche DNS-Auflösungen (IP → Hostname) direkt mit dem RAM-Puffer des Aggregators verdrahten
var dnsCacheSvc = app.Services.GetRequiredService<DnsCacheService>();
var aggregatorSvc = app.Services.GetRequiredService<TrafficAggregator>();
dnsCacheSvc.HostResolved += aggregatorSvc.UpgradeIpToHost;

if (isMock)
{
    app.Services.GetRequiredService<MockTrafficService>().EnsureMockHistorySeeded();
}

// =========================================================
// 2. Sicherheits-Middleware:
//    a) Globaler DNS-Rebinding- und Loopback-Schutz für ALLE eingehenden HTTP-Anfragen (GET, POST, DELETE, statisch)
//    b) Cross-Origin- und CSRF-Schutz (X-TrafficTrace: 1) für alle zustandsverändernden /api/*-Endpunkte
// =========================================================
string? configuredListenHost = Uri.TryCreate(listenUrl, UriKind.Absolute, out var parsedListenUri) ? parsedListenUri.Host : null;

app.Use(async (ctx, next) =>
{
    if (!HostSecurityGuard.IsAllowedHostHeader(ctx.Request.Host.Host, configuredListenHost))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = "Ungültiger Host-Header (DNS-Rebinding-Schutz)." });
        return;
    }

    var remoteIp = ctx.Connection.RemoteIpAddress;
    if (remoteIp is not null && !IPAddress.IsLoopback(remoteIp))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = "Zugriff nur über Loopback zulässig." });
        return;
    }

    if (ctx.Request.Path.StartsWithSegments("/api") &&
        (HttpMethods.IsPost(ctx.Request.Method) ||
         HttpMethods.IsDelete(ctx.Request.Method) ||
         HttpMethods.IsPut(ctx.Request.Method) ||
         HttpMethods.IsPatch(ctx.Request.Method)))
    {
        if (remoteIp is not null && !IPAddress.IsLoopback(remoteIp))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Zugriff nur über Loopback zulässig." });
            return;
        }

        if (!ctx.Request.Headers.TryGetValue(ClientSecurityHeader, out var hdr) || hdr != "1")
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Fehlender Sicherheits-Header (X-TrafficTrace)." });
            return;
        }

        if (ctx.Request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite) &&
            string.Equals(fetchSite.ToString(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Cross-Site-Anfrage blockiert." });
            return;
        }

        if (ctx.Request.Headers.TryGetValue("Origin", out var originVal) &&
            !string.IsNullOrWhiteSpace(originVal.ToString()) &&
            !HostSecurityGuard.IsAllowedOriginHeader(originVal.ToString(), configuredListenHost))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Fremde oder ungültige Origin blockiert." });
            return;
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "public, max-age=604800";
        }
        else
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, must-revalidate";
        }
    }
});

var sseJsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
};

// =========================================================
// 3. Minimal-API-Endpunkte (Status, Einstellungen, Aliase, Ignorierliste, Datenbank, Analyse & Live-SSE)
// =========================================================
app.MapGet("/api/status", (AppConfig cfg, TrafficDatabase database, AutostartService autostart, TrafficAggregator aggregator, SettingsService settings) =>
{
    var (minTs, maxTs) = database.GetTimeBounds();
    var budget = database.ComputeBudgetStatus(settings, aggregator.GetPendingRows());
    return Results.Ok(new StatusResponse(
        IsMock: cfg.IsMock,
        IsAdmin: cfg.IsAdmin,
        AutostartEnabled: autostart.IsEnabled(),
        IsPaused: aggregator.IsPaused,
        ShowMulticast: settings.ShowMulticast,
        NotifyNewApps: settings.NotifyNewApps,
        ModeLabel: cfg.ModeLabel,
        BannerMessage: cfg.BannerMessage,
        MinTimestamp: minTs,
        MaxTimestamp: maxTs,
        ServerTime: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        Budget: budget,
        UiVersion: UiContract.Version,
        AppVersion: UiContract.AppVersion
    ));
});

app.MapPost("/api/autostart", (AutostartRequest req, AppConfig cfg, AutostartService autostart) =>
{
    var (success, message) = autostart.SetEnabled(req.Enabled, cfg.ExecutablePath, cfg.IsAdmin);
    var actual = autostart.IsEnabled();
    return Results.Ok(new AutostartResponse(actual, success, message));
});

app.MapPost("/api/pause", (PauseRequest req, TrafficAggregator aggregator) =>
{
    aggregator.SetPaused(req.Paused);
    return Results.Ok(new PauseResponse(aggregator.IsPaused));
});

app.MapGet("/api/settings", (SettingsService settings, AutostartService autostart, TrafficAggregator aggregator, TrafficDatabase database) =>
{
    var budget = database.ComputeBudgetStatus(settings, aggregator.GetPendingRows());
    return Results.Ok(new SettingsResponse(
        ShowMulticast: settings.ShowMulticast,
        NotifyNewApps: settings.NotifyNewApps,
        AutostartEnabled: autostart.IsEnabled(),
        IsPaused: aggregator.IsPaused,
        IgnoredApps: settings.IgnoredApps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        IgnoredHosts: settings.IgnoredHosts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        DbStats: database.GetDatabaseStats(),
        Budget: budget,
        HostAliases: settings.GetAllHostAliases(),
        TrayLeftClickFlyout: settings.TrayLeftClickFlyout,
        ShowSpeedOverlay: settings.ShowSpeedOverlay,
        OpenInAppWindow: settings.OpenInAppWindow,
        IdleMinutesThreshold: settings.IdleMinutesThreshold,
        UploadAlertMb: settings.UploadAlertMb,
        EnableReverseDns: settings.EnableReverseDns
    ));
});

app.MapPost("/api/settings", (UpdateSettingsRequest req, SettingsService settings, TrafficDatabase database, TrafficAggregator aggregator) =>
{
    settings.UpdatePreferences(
        req.ShowMulticast,
        req.NotifyNewApps,
        req.BudgetGb,
        req.BudgetPeriod,
        req.BudgetWarnPercent,
        req.TrayLeftClickFlyout,
        req.ShowSpeedOverlay,
        req.OpenInAppWindow,
        req.IdleMinutesThreshold,
        req.UploadAlertMb,
        req.EnableReverseDns);
    var budget = database.ComputeBudgetStatus(settings, aggregator.GetPendingRows());
    return Results.Ok(new
    {
        showMulticast = settings.ShowMulticast,
        notifyNewApps = settings.NotifyNewApps,
        trayLeftClickFlyout = settings.TrayLeftClickFlyout,
        showSpeedOverlay = settings.ShowSpeedOverlay,
        openInAppWindow = settings.OpenInAppWindow,
        idleMinutesThreshold = settings.IdleMinutesThreshold,
        uploadAlertMb = settings.UploadAlertMb,
        enableReverseDns = settings.EnableReverseDns,
        budget
    });
});

app.MapPost("/api/open-app-window", (AppConfig cfg) =>
{
    WindowLauncher.OpenDashboard(cfg.ListenUrl, preferAppWindow: true);
    return Results.Ok(new { opened = true });
});

app.MapPost("/api/aliases", (SetHostAliasRequest req, SettingsService settings) =>
{
    if (string.IsNullOrWhiteSpace(req.Host))
    {
        return Results.BadRequest(new { error = "Host erforderlich." });
    }

    settings.SetHostAlias(req.Host, req.Alias);
    return Results.Ok(new
    {
        host = req.Host.Trim(),
        alias = settings.GetHostAlias(req.Host),
        hostAliases = settings.GetAllHostAliases()
    });
});

app.MapDelete("/api/aliases", (string? host, SettingsService settings) =>
{
    if (string.IsNullOrWhiteSpace(host))
    {
        return Results.BadRequest(new { error = "Host erforderlich." });
    }

    settings.RemoveHostAlias(host);
    return Results.Ok(new
    {
        removed = true,
        hostAliases = settings.GetAllHostAliases()
    });
});

app.MapPost("/api/ignore", (AddIgnoreRuleRequest req, SettingsService settings, TrafficDatabase database, TrafficAggregator aggregator) =>
{
    if (!settings.AddIgnoredRule(req.Kind, req.Pattern))
    {
        return Results.BadRequest(new { error = "Ungültige Regel (kind muss 'app' oder 'host' sein)." });
    }

    int deleted = 0;
    if (req.DeleteExisting)
    {
        bool isApp = req.Kind.Equals("app", StringComparison.OrdinalIgnoreCase);
        var appArg = isApp ? req.Pattern.Trim() : null;
        var hostArg = !isApp ? req.Pattern.Trim() : null;
        aggregator.PurgeMatching(appArg, hostArg, null, null, deleteAll: false, groupDomains: !isApp);
        deleted = database.DeleteTraffic(appArg, hostArg, null, null, deleteAll: false, groupDomains: !isApp);
    }

    return Results.Ok(new
    {
        added = true,
        deletedRows = deleted,
        ignoredApps = settings.IgnoredApps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        ignoredHosts = settings.IgnoredHosts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
    });
});

app.MapDelete("/api/ignore", (string? kind, string? pattern, SettingsService settings) =>
{
    if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(pattern) || !settings.RemoveIgnoredRule(kind, pattern))
    {
        return Results.BadRequest(new { error = "kind und pattern erforderlich." });
    }

    return Results.Ok(new
    {
        removed = true,
        ignoredApps = settings.IgnoredApps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        ignoredHosts = settings.IgnoredHosts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
    });
});

app.MapPost("/api/database/optimize", (TrafficAggregator aggregator, TrafficDatabase database) =>
{
    aggregator.FlushNow(notifyNewApps: false);
    var result = database.OptimizeAndVacuum();
    return Results.Ok(result);
});

app.MapGet("/api/database/backup", (TrafficAggregator aggregator, TrafficDatabase database) =>
{
    aggregator.FlushNow(notifyNewApps: false);
    var bytes = database.CreateConsistentBackupBytes();
    var fileName = $"TrafficTrace_Backup_{DateTime.Now:yyyy-MM-dd_HHmm}.db";
    return Results.File(bytes, "application/octet-stream", fileName);
});

app.MapPost("/api/database/restore", async (
    HttpContext ctx,
    TrafficAggregator aggregator,
    TrafficDatabase database,
    SettingsService settings,
    DnsCacheService dnsCache,
    CancellationToken ct) =>
{
    const long maxRestoreBytes = 250L * 1024 * 1024;
    if (ctx.Request.ContentLength is > maxRestoreBytes)
    {
        return Results.BadRequest(new { success = false, message = "Backup-Datei überschreitet das Limit von 250 MB." });
    }

    // Kestrel-Standardlimit (~28,6 MB) für diesen Endpunkt auf 250 MB anheben; strikte Begrenzung erfolgt im Stream
    var bodySizeFeature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodySizeFeature is { IsReadOnly: false })
    {
        bodySizeFeature.MaxRequestBodySize = maxRestoreBytes + 1024;
    }

    aggregator.FlushNow(notifyNewApps: false);
    var (ok, message) = await database.RestoreFromBackupStreamAsync(ctx.Request.Body, maxRestoreBytes, ct);
    if (!ok)
    {
        return Results.BadRequest(new { success = false, message });
    }

    aggregator.ResetInMemoryState();
    settings.LoadFromDatabase();
    dnsCache.ReloadFromDatabase();
    return Results.Ok(new { success = true, message });
});

app.MapGet("/api/host-details", (
    string? host,
    long? from,
    long? to,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings,
    DnsCacheService dnsCache) =>
{
    if (string.IsNullOrWhiteSpace(host))
    {
        return Results.BadRequest(new { error = "Host erforderlich." });
    }

    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    IReadOnlyList<SecondTrafficSample>? recentSeconds = null;
    if (resolvedTo - resolvedFrom <= 360)
    {
        (recentSeconds, _) = aggregator.GetRecentSecondSamples(resolvedFrom, resolvedTo);
    }

    var resolvedIps = dnsCache.GetIpsForHost(host, grouped);
    var details = database.GetHostDetails(
        host: host,
        from: resolvedFrom,
        to: resolvedTo,
        groupDomains: grouped,
        scope: scope,
        pendingRows: pending,
        recentSeconds: recentSeconds,
        hostAliases: settings.HostAliases,
        resolvedIps: resolvedIps
    );
    return Results.Ok(details);
});

app.MapGet("/api/idle-sessions", (int? limit, IdleAndAlertService idleSvc) =>
{
    return Results.Ok(idleSvc.GetSessionsResponse(limit ?? 10));
});

app.MapPost("/api/explorer", (ExplorerRequest req, IconExtractorService icons) =>
{
    if (string.IsNullOrWhiteSpace(req.AppName))
    {
        return Results.BadRequest(new ExplorerResponse(false, null, "Kein App-Name angegeben."));
    }

    var exePathResolved = icons.ResolveExecutablePath(req.AppName.Trim());
    if (string.IsNullOrWhiteSpace(exePathResolved) || !File.Exists(exePathResolved))
    {
        return Results.Ok(new ExplorerResponse(false, null, "Keine ausführbare Datei (.exe) auf diesem System gefunden."));
    }

    try
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{exePathResolved}\"")
        {
            UseShellExecute = true
        });
        return Results.Ok(new ExplorerResponse(true, exePathResolved, "Im Windows Explorer geöffnet."));
    }
    catch (Exception ex)
    {
        return Results.Ok(new ExplorerResponse(false, exePathResolved, $"Explorer konnte nicht geöffnet werden: {ex.Message}"));
    }
});

app.MapPost("/api/shutdown", (IHostApplicationLifetime lifetime) =>
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(80);
        lifetime.StopApplication();
    });
    return Results.Ok(new { stopping = true });
});

app.MapGet("/api/summary", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    int? limit,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var liveRate = aggregator.GetCurrentLiveRate(app, host, grouped, scope);
    var pending = aggregator.GetPendingRows();

    IReadOnlyList<SecondTrafficSample>? recentSeconds = null;
    if (resolvedTo - resolvedFrom <= 360)
    {
        (recentSeconds, _) = aggregator.GetRecentSecondSamples(resolvedFrom, resolvedTo);
    }

    var summary = database.GetSummary(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        limit: limit ?? 100,
        liveRate: liveRate,
        pendingRows: pending,
        groupDomains: grouped,
        scope: scope,
        hostAliases: settings.HostAliases,
        recentSeconds: recentSeconds
    );
    return Results.Ok(summary);
});

app.MapGet("/api/timeline", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    int? buckets,
    bool? groupDomains,
    string? scope,
    bool? byApp,
    int? topApps,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    IReadOnlyList<SecondTrafficSample>? recentSeconds = null;
    long earliestRingTs = long.MaxValue;
    if (resolvedTo - resolvedFrom <= 360)
    {
        (recentSeconds, earliestRingTs) = aggregator.GetRecentSecondSamples(resolvedFrom, resolvedTo);
    }

    var timeline = database.GetTimeline(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        buckets: buckets ?? 120,
        pendingRows: pending,
        recentSeconds: recentSeconds,
        earliestRingTs: earliestRingTs,
        groupDomains: grouped,
        scope: scope,
        hostAliases: settings.HostAliases,
        byApp: byApp == true,
        topApps: topApps ?? 5
    );
    return Results.Ok(timeline);
});

app.MapGet("/api/sankey", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    int? limit,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    var sankey = database.GetSankey(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        limit: limit ?? 12,
        pendingRows: pending,
        groupDomains: grouped,
        scope: scope,
        hostAliases: settings.HostAliases
    );
    return Results.Ok(sankey);
});

app.MapGet("/api/chronicle", (
    string? mode,
    string? app,
    string? host,
    string? search,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    var chronicle = database.GetChronicle(
        mode: mode,
        app: app,
        host: host,
        search: search,
        groupDomains: grouped,
        scope: scope,
        pendingRows: pending,
        settings: settings
    );
    return Results.Ok(chronicle);
});

app.MapGet("/api/heatmap", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 7 * 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    var heatmap = database.GetHeatmap(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        groupDomains: grouped,
        scope: scope,
        pendingRows: pending,
        hostAliases: settings.HostAliases
    );
    return Results.Ok(heatmap);
});

app.MapGet("/api/treemap", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    bool? groupDomains,
    string? scope,
    int? maxApps,
    int? maxHostsPerApp,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    var treemap = database.GetTreemap(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        groupDomains: grouped,
        scope: scope,
        maxApps: maxApps ?? 18,
        maxHostsPerApp: maxHostsPerApp ?? 12,
        pendingRows: pending,
        hostAliases: settings.HostAliases
    );
    return Results.Ok(treemap);
});

app.MapGet("/api/export/csv", (
    long? from,
    long? to,
    string? app,
    string? host,
    string? search,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator,
    SettingsService settings) =>
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var resolvedTo = to is > 0 ? to.Value : now;
    var resolvedFrom = from is >= 0 ? from.Value : resolvedTo - 86400;
    bool grouped = groupDomains == true;
    var pending = aggregator.GetPendingRows();

    var summary = database.GetSummary(
        from: resolvedFrom,
        to: resolvedTo,
        app: app,
        host: host,
        search: search,
        limit: 250,
        liveRate: new LiveRateDto(0, 0),
        pendingRows: pending,
        groupDomains: grouped,
        scope: scope,
        hostAliases: settings.HostAliases
    );

    var sb = new StringBuilder();
    sb.AppendLine("Typ,Name,Alias,Netzwerk,Detail,Download_Bytes,Upload_Bytes,Gesamt_Bytes,Download_MB,Upload_MB,Gesamt_MB");

    foreach (var a in summary.Apps)
    {
        var netType = a.IsLocalOnly ? "Lokal" : (a.LocalBytes > 0 ? "Gemischt" : "Extern");
        sb.AppendLine(string.Join(',',
            "App",
            CsvEscape(a.AppName),
            CsvEscape(string.Empty),
            netType,
            CsvEscape(a.AppPath),
            a.BytesIn,
            a.BytesOut,
            a.TotalBytes,
            FormatMb(a.BytesIn),
            FormatMb(a.BytesOut),
            FormatMb(a.TotalBytes)));
    }

    foreach (var h in summary.Hosts)
    {
        var netType = h.IsLocal ? "Lokal" : "Extern";
        sb.AppendLine(string.Join(',',
            "Host",
            CsvEscape(h.Host),
            CsvEscape(h.Alias ?? string.Empty),
            netType,
            CsvEscape(h.PrimaryApp),
            h.BytesIn,
            h.BytesOut,
            h.TotalBytes,
            FormatMb(h.BytesIn),
            FormatMb(h.BytesOut),
            FormatMb(h.TotalBytes)));
    }

    var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    var bytes = utf8Bom.GetBytes(sb.ToString());
    var fileName = $"traffic_export_{DateTime.Now:yyyy-MM-dd_HHmm}.csv";
    return Results.File(bytes, "text/csv; charset=utf-8", fileName);
});

app.MapDelete("/api/traffic", (
    string? app,
    string? host,
    long? from,
    long? to,
    bool? all,
    bool? groupDomains,
    string? scope,
    TrafficDatabase database,
    TrafficAggregator aggregator) =>
{
    bool deleteAll = all == true;
    bool grouped = groupDomains == true;
    if (!deleteAll && string.IsNullOrWhiteSpace(app) && string.IsNullOrWhiteSpace(host) && !from.HasValue && !to.HasValue && string.IsNullOrWhiteSpace(scope))
    {
        return Results.BadRequest(new { error = "Bitte app, host, from/to, scope oder all=true angeben." });
    }

    aggregator.PurgeMatching(app, host, from, to, deleteAll, grouped, scope);
    var deleted = database.DeleteTraffic(app, host, from, to, deleteAll, grouped, scope);
    return Results.Ok(new DeleteTrafficResponse(deleted));
});

app.MapGet("/api/icon", (string? name, HttpResponse response, IconExtractorService icons) =>
{
    var (data, contentType) = icons.GetIcon(name);
    response.Headers.CacheControl = "public, max-age=3600";
    return Results.Bytes(data, contentType);
});

app.MapGet("/api/live", async (HttpContext ctx, TrafficAggregator aggregator, IHostApplicationLifetime lifetime, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
    var stopToken = linkedCts.Token;

    var (subId, reader) = aggregator.SubscribeLive();
    try
    {
        await foreach (var tick in reader.ReadAllAsync(stopToken))
        {
            var payload = JsonSerializer.Serialize(tick, sseJsonOptions);
            await ctx.Response.WriteAsync($"data: {payload}\n\n", stopToken);
            await ctx.Response.Body.FlushAsync(stopToken);
        }
    }
    catch (OperationCanceledException)
    {
        // Browser-Client getrennt oder Server fährt regulär herunter
    }
    finally
    {
        aggregator.UnsubscribeLive(subId);
    }
});

// Beim regulären manuellen Start (nicht --autostart und nicht --headless) Dashboard einmalig öffnen
if (!appConfig.StartedFromAutostart && !appConfig.Headless)
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            try { WindowLauncher.OpenDashboard(appConfig.ListenUrl, settingsSvc.OpenInAppWindow); } catch { }
        });
    });
}

app.Run();

static string CsvEscape(string? val)
{
    if (string.IsNullOrEmpty(val)) return "\"\"";
    return $"\"{val.Replace("\"", "\"\"")}\"";
}

static string FormatMb(long bytes)
{
    return (bytes / (1024.0 * 1024.0)).ToString("0.###", CultureInfo.InvariantCulture);
}

static void MigrateLegacyDataDirectory(string contentRoot, string storageDir)
{
    try
    {
        Directory.CreateDirectory(storageDir);
        var legacyDir = Path.Combine(contentRoot, "data");
        if (!Directory.Exists(legacyDir)) return;

        // Bestehende traffic.db* und traffic_mock.db* sicher migrieren (niemals .cs-Quelldateien anfassen)
        foreach (var prefix in new[] { "traffic.db", "traffic_mock.db" })
        {
            var targetMain = Path.Combine(storageDir, prefix);
            var sourceMain = Path.Combine(legacyDir, prefix);
            if (!File.Exists(targetMain) && File.Exists(sourceMain))
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    var src = sourceMain + suffix;
                    var dst = targetMain + suffix;
                    if (File.Exists(src) && !File.Exists(dst))
                    {
                        File.Copy(src, dst, overwrite: false);
                    }
                }
            }
        }

        var legacyIcons = Path.Combine(legacyDir, "icons");
        var targetIcons = Path.Combine(storageDir, "icons");
        if (Directory.Exists(legacyIcons))
        {
            Directory.CreateDirectory(targetIcons);
            foreach (var file in Directory.EnumerateFiles(legacyIcons, "*.png"))
            {
                var dst = Path.Combine(targetIcons, Path.GetFileName(file));
                if (!File.Exists(dst))
                {
                    File.Copy(file, dst, overwrite: false);
                }
            }
        }
    }
    catch
    {
        // Migration im Best-Effort-Modus (bei Zugriffsfehlern Start nicht blockieren)
    }
}

static async Task<bool> HandleExistingInstanceAsync(
    string listenUrl,
    bool isAdmin,
    bool forceMock,
    bool replaceExisting,
    bool startedFromAutostart,
    bool headless)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(450) };
        http.DefaultRequestHeaders.Add("X-TrafficTrace", "1");

        var statusUrl = listenUrl.TrimEnd('/') + "/api/status";
        using var resp = await http.GetAsync(statusUrl);
        if (!resp.IsSuccessStatusCode) return false;

        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        bool existingIsMock = doc.RootElement.TryGetProperty("isMock", out var m) && m.GetBoolean();

        bool shouldTakeOver = replaceExisting || (isAdmin && !forceMock && existingIsMock);
        if (shouldTakeOver)
        {
            try
            {
                await http.PostAsync(listenUrl.TrimEnd('/') + "/api/shutdown", content: null);
            }
            catch { }

            for (int i = 0; i < 25; i++)
            {
                await Task.Delay(120);
                try
                {
                    using var probe = await http.GetAsync(statusUrl);
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        if (!startedFromAutostart && !headless)
        {
            try
            {
                WindowLauncher.OpenDashboard(listenUrl, preferAppWindow: false);
            }
            catch { }
        }
        return true;
    }
    catch
    {
        return false;
    }
}

static async Task RunUninstallCleanupAsync(string listenUrl, string exePath, bool isAdmin)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
        http.DefaultRequestHeaders.Add("X-TrafficTrace", "1");
        await http.PostAsync(listenUrl.TrimEnd('/') + "/api/shutdown", content: null);
        await Task.Delay(700);
    }
    catch { }

    try
    {
        int myPid = Environment.ProcessId;
        foreach (var proc in Process.GetProcessesByName("TrafficTrace"))
        {
            try
            {
                if (proc.Id != myPid)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }
    }
    catch { }

    try
    {
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var autostartSvc = new AutostartService(loggerFactory.CreateLogger<AutostartService>());
        autostartSvc.SetEnabled(false, exePath, isAdmin);
    }
    catch { }
}

static string ResolveContentRoot()
{
    var baseDir = AppContext.BaseDirectory;
    if (File.Exists(Path.Combine(baseDir, "wwwroot", "index.html"))
        && !File.Exists(Path.Combine(baseDir, "TrafficTrace.csproj")))
    {
        return baseDir;
    }

    var cwd = Directory.GetCurrentDirectory();
    if (File.Exists(Path.Combine(cwd, "TrafficTrace.csproj"))
        && Directory.Exists(Path.Combine(cwd, "wwwroot")))
    {
        return cwd;
    }

    var dir = new DirectoryInfo(baseDir);
    for (int i = 0; i < 5 && dir is not null; i++)
    {
        if (File.Exists(Path.Combine(dir.FullName, "TrafficTrace.csproj"))
            && Directory.Exists(Path.Combine(dir.FullName, "wwwroot")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }

    return Directory.Exists(Path.Combine(baseDir, "wwwroot")) ? baseDir : cwd;
}

static bool IsRunningAsAdministrator()
{
    try
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
    catch
    {
        return false;
    }
}

static string? GetArgValue(string[] args, string flag)
{
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            return args[i + 1];
        }
        if (args[i].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
        {
            return args[i][(flag.Length + 1)..];
        }
    }
    return null;
}

/// <summary>
/// Prüft eingehende HTTP-Host-Header strikt gegen Loopback-Adressen und die konfigurierte Bindung,
/// um DNS-Rebinding-Angriffe von fremden Websites auf den lokalen Port abzuwehren.
/// </summary>
internal static class HostSecurityGuard
{
    /// <summary>Gibt true zurück, wenn der Host-Header der Anfrage auf localhost/Loopback oder die konfigurierte Adresse zeigt.</summary>
    public static bool IsAllowedHostHeader(string? requestHostOnly, string? configuredListenHost = null)
    {
        if (string.IsNullOrWhiteSpace(requestHostOnly)) return false;

        var h = requestHostOnly.Trim();
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];

        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || h.Equals("::1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(configuredListenHost))
        {
            var cfg = configuredListenHost.Trim();
            if (cfg.StartsWith('[') && cfg.EndsWith(']')) cfg = cfg[1..^1];
            if (cfg is not ("*" or "+" or "0.0.0.0" or "::")
                && h.Equals(cfg, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Prüft einen HTTP-Origin-Header fail-closed: lehnt "null", ungültige URIs, Nicht-HTTP(S)-Schemata
    /// sowie fremde Hosts ab und erlaubt ausschließlich lokale Loopback-Origins.
    /// </summary>
    public static bool IsAllowedOriginHeader(string? rawOriginHeader, string? configuredListenHost = null)
    {
        if (string.IsNullOrWhiteSpace(rawOriginHeader)) return false;

        var trimmed = rawOriginHeader.Trim();
        if (trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var originUri)) return false;

        if (!string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsAllowedHostHeader(originUri.Host, configuredListenHost);
    }
}

/// <summary>
/// Bestimmt das beschreibbare Speicherverzeichnis für SQLite-Datenbanken und Icon-Cache:
/// installierte Builds (Program Files / installed.mode) isolieren Daten update-sicher in %LocalAppData%,
/// portable Ordner nutzen das lokale Unterverzeichnis ./storage.
/// </summary>
internal static class StoragePathResolver
{
    /// <summary>Ermittelt das passende Speicherverzeichnis anhand von Installationsmarker, Schreibrechten und Pfad.</summary>
    public static string ResolveStorageDirectory(string contentRoot, string baseDir)
    {
        var userStorage = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TrafficTrace",
            "storage");

        // 1. Über Windows-Setup installiert (installed.mode oder Program Files) → Benutzerdaten immer nach %LocalAppData% isolieren
        if (!string.IsNullOrEmpty(baseDir) && File.Exists(Path.Combine(baseDir, "installed.mode")))
        {
            return userStorage;
        }

        if (IsUnderProgramFiles(contentRoot) || IsUnderProgramFiles(baseDir))
        {
            return userStorage;
        }

        // 2. Entwicklungs-Checkout oder portabler Ordner: lokales storage/-Verzeichnis verwenden, sofern beschreibbar
        var localStorage = Path.Combine(contentRoot, "storage");
        if (CanWriteDirectory(localStorage))
        {
            return localStorage;
        }

        return userStorage;
    }

    private static bool IsUnderProgramFiles(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var special in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var pf = Environment.GetFolderPath(special);
                if (string.IsNullOrWhiteSpace(pf)) continue;
                var pfNorm = Path.GetFullPath(pf).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(pfNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool CanWriteDirectory(string dirPath)
    {
        try
        {
            Directory.CreateDirectory(dirPath);
            var probe = Path.Combine(dirPath, $".tt_write_probe_{Environment.ProcessId}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
