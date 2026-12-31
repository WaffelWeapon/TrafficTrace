using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Entwicklungs- und Demo-Dienst (--mock oder automatischer Fallback ohne Admin-Rechte):
/// Erzeugt eine realistische 30-Tage-SQLite-Historie (inkl. Tagesverlauf, Bursts, lokalem LAN und
/// Abwesenheits-Sitzungen) sowie kontinuierliche Live-Simulations-Events.
/// </summary>
public sealed class MockTrafficService : BackgroundService
{
    private readonly AppConfig _config;
    private readonly TrafficDatabase _db;
    private readonly TrafficAggregator _aggregator;
    private readonly ILogger<MockTrafficService> _logger;

    private sealed record MockHostProfile(
        string Host,
        double Weight,
        double DownloadRatio,
        double AvgBytesPerMin,
        bool IsLocal = false
    );

    private sealed record MockAppProfile(
        string AppName,
        string[] CandidatePaths,
        double ActiveProbability,
        MockHostProfile[] Hosts
    );

    private static readonly MockAppProfile[] Profiles = CreateProfiles();

    public MockTrafficService(
        AppConfig config,
        TrafficDatabase db,
        TrafficAggregator aggregator,
        ILogger<MockTrafficService> logger)
    {
        _config = config;
        _db = db;
        _aggregator = aggregator;
        _logger = logger;
    }

    /// <summary>
    /// Stellt sicher, dass im Demo-Modus eine aktuelle 30-Tage-Historie samt Beispiel-Abwesenheitsphasen vorliegt.
    /// </summary>
    public void EnsureMockHistorySeeded()
    {
        if (!_config.IsMock) return;

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nowMinute = nowUnix - (nowUnix % 60);
        var existingRows = _db.GetTotalMinuteRows();

        if (existingRows == 0)
        {
            _logger.LogInformation("Erzeuge 30 Tage realistische Mock-Historie (Extern & Lokal) in SQLite...");
            SeedRange(nowMinute - (30L * 86400L), nowMinute, localOnly: false);
            EnsureMockIdleSessions(nowMinute);
            return;
        }

        // Bestehende ältere Mock-Datenbanken nachträglich um realistischen lokalen Heimnetz-Traffic ergänzen
        if (!_db.HasAnyLocalTraffic())
        {
            _logger.LogInformation("Ergänze realistischen lokalen Heimnetz-Traffic in bestehender Mock-Datenbank...");
            SeedRange(nowMinute - (30L * 86400L), nowMinute, localOnly: true);
        }

        var (_, maxTs) = _db.GetTimeBounds();
        if (nowMinute - maxTs >= 120)
        {
            var topUpFrom = Math.Max(maxTs + 60, nowMinute - 48L * 3600L);
            _logger.LogInformation("Aktualisiere Mock-Historie bis zur aktuellen Minute ({GapSec}s Lücke)...", nowMinute - topUpFrom);
            SeedRange(topUpFrom, nowMinute, localOnly: false);
        }

        EnsureMockIdleSessions(nowMinute);
    }

    private void EnsureMockIdleSessions(long nowMinute)
    {
        if (_db.HasAnyIdleSessions()) return;

        var todayLocal = DateTimeOffset.Now.Date;
        var offset = TimeZoneInfo.Local.GetUtcOffset(todayLocal);
        long LocalAt(DateTime dt) => new DateTimeOffset(dt, offset).ToUnixTimeSeconds();

        var candidates = new (long Start, long End)[]
        {
            (LocalAt(todayLocal.AddDays(-1).AddHours(12).AddMinutes(25)), LocalAt(todayLocal.AddDays(-1).AddHours(13).AddMinutes(20))),
            (LocalAt(todayLocal.AddHours(1).AddMinutes(15)), LocalAt(todayLocal.AddHours(6).AddMinutes(55))),
            (nowMinute - 3 * 3600, nowMinute - 2 * 3600 - 15 * 60)
        };

        foreach (var (start, end) in candidates)
        {
            if (end <= start + 120 || end > nowMinute) continue;
            var quick = _db.GetWindowQuickTotals(start, end, null);
            _db.RecordIdleSession(start, end, quick.BytesIn, quick.BytesOut, quick.TopApp);
        }
    }

    private void SeedRange(long fromTs, long toTs, bool localOnly)
    {
        var rng = new Random(localOnly ? 77_2026 : 42_2026);
        var resolvedPaths = Profiles.ToDictionary(
            p => p.AppName,
            p => ResolveExistingPath(p.CandidatePaths),
            StringComparer.OrdinalIgnoreCase);

        var rows = new List<TrafficWriteRow>(localOnly ? 18_000 : 75_000);
        var highResCutoff = toTs - (48L * 3600L);

        long ts = fromTs - (fromTs % 60);
        while (ts <= toTs)
        {
            var isHighRes = ts >= highResCutoff;
            var step = isHighRes ? 60L : 600L;
            var scaleMultiplier = isHighRes ? 1.0 : 10.0;

            var localTime = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
            var hour = localTime.Hour + localTime.Minute / 60.0;
            var diurnal = ComputeDiurnalFactor(hour, localTime.DayOfWeek);

            var isSteamBurst = rng.NextDouble() < (isHighRes ? 0.008 : 0.035) && hour is >= 17 and <= 23;
            var isOneDriveSync = rng.NextDouble() < (isHighRes ? 0.015 : 0.05) && hour is >= 9 and <= 21;
            var isNasBackup = rng.NextDouble() < (isHighRes ? 0.012 : 0.04) && hour is >= 10 and <= 22;

            foreach (var app in Profiles)
            {
                if (localOnly && !app.Hosts.Any(h => h.IsLocal)) continue;

                var appProb = app.ActiveProbability * diurnal;
                if (isHighRes && (toTs - ts) <= 7200)
                {
                    appProb = Math.Max(appProb, app.ActiveProbability * 0.85);
                }

                if (rng.NextDouble() > appProb
                    && !(app.AppName == "Steam" && isSteamBurst)
                    && !(app.AppName == "OneDrive" && isOneDriveSync)
                    && !(app.AppName == "Windows Explorer" && isNasBackup))
                {
                    continue;
                }

                var appPath = resolvedPaths[app.AppName];

                foreach (var host in app.Hosts)
                {
                    if (localOnly && !host.IsLocal) continue;
                    if (rng.NextDouble() > host.Weight * Math.Min(1.25, diurnal + 0.35)) continue;

                    var jitter = 0.35 + rng.NextDouble() * 1.45;
                    var totalBytes = host.AvgBytesPerMin * scaleMultiplier * diurnal * jitter;

                    if (app.AppName == "Steam" && isSteamBurst && host.Host.Contains("steamcontent"))
                        totalBytes *= (12.0 + rng.NextDouble() * 18.0);
                    else if (app.AppName == "OneDrive" && isOneDriveSync && host.Host.Contains("storage.live"))
                        totalBytes *= (4.5 + rng.NextDouble() * 6.5);
                    else if (app.AppName == "Windows Explorer" && isNasBackup && host.Host.Contains("synology-nas"))
                        totalBytes *= (6.0 + rng.NextDouble() * 10.0);

                    var dlRatio = Math.Clamp(host.DownloadRatio + (rng.NextDouble() - 0.5) * 0.14, 0.05, 0.97);
                    var bytesIn = (long)Math.Round(totalBytes * dlRatio);
                    var bytesOut = (long)Math.Round(totalBytes * (1.0 - dlRatio));

                    if (bytesIn > 0 || bytesOut > 0)
                    {
                        rows.Add(new TrafficWriteRow(ts, app.AppName, appPath, host.Host, bytesIn, bytesOut, host.IsLocal));
                    }
                }
            }

            ts += step;
        }

        var inserted = _db.UpsertMinuteBatch(rows, notifyNewApps: false);
        _logger.LogInformation("Mock-Historie generiert: {Rows} Einträge in SQLite geschrieben.", inserted);
    }

    /// <summary>
    /// Simuliert im 1-Sekunden-Takt realistischen Live-Traffic für das Dashboard und den System-Tray.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.IsMock) return;

        var rng = new Random();
        var resolvedPaths = Profiles.ToDictionary(
            p => p.AppName,
            p => ResolveExistingPath(p.CandidatePaths),
            StringComparer.OrdinalIgnoreCase);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var wavePhase = 0.0;

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (_aggregator.IsPaused) continue;

                wavePhase += 0.22;
                var wave = 0.65 + 0.35 * Math.Sin(wavePhase) + (rng.NextDouble() < 0.12 ? rng.NextDouble() * 1.8 : 0.0);

                var activeCount = rng.Next(2, 6);
                for (int i = 0; i < activeCount; i++)
                {
                    var app = Profiles[rng.Next(Profiles.Length)];
                    var host = app.Hosts[rng.Next(app.Hosts.Length)];
                    var perSecBase = (host.AvgBytesPerMin / 60.0) * (0.4 + rng.NextDouble() * 1.8) * wave;
                    var dlRatio = Math.Clamp(host.DownloadRatio + (rng.NextDouble() - 0.5) * 0.15, 0.06, 0.96);

                    var bytesIn = Math.Max(512L, (long)(perSecBase * dlRatio));
                    var bytesOut = Math.Max(128L, (long)(perSecBase * (1.0 - dlRatio)));

                    _aggregator.RecordTraffic(
                        app.AppName,
                        resolvedPaths[app.AppName],
                        host.Host,
                        bytesIn,
                        bytesOut,
                        isLocal: host.IsLocal,
                        isLocalVerified: true
                    );
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static double ComputeDiurnalFactor(double hour, DayOfWeek day)
    {
        var isWeekend = day is DayOfWeek.Saturday or DayOfWeek.Sunday;
        return hour switch
        {
            >= 0 and < 6.5 => 0.12,
            >= 6.5 and < 9 => 0.55,
            >= 9 and < 12.5 => isWeekend ? 0.85 : 1.05,
            >= 12.5 and < 14 => 0.72,
            >= 14 and < 18 => isWeekend ? 0.95 : 1.12,
            >= 18 and < 22.5 => 1.38,
            _ => 0.65
        };
    }

    private static string ResolveExistingPath(string[] candidates)
    {
        foreach (var raw in candidates)
        {
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (File.Exists(expanded)) return expanded;
        }
        return string.Empty;
    }

    private static MockAppProfile[] CreateProfiles() =>
    [
        new MockAppProfile(
            "Chrome",
            [
                @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
                @"%LocalAppData%\Google\Chrome\Application\chrome.exe"
            ],
            0.88,
            [
                new MockHostProfile("rr2---sn-4g5e6ns7.googlevideo.com", 0.55, 0.96, 6_800_000),
                new MockHostProfile("www.youtube.com", 0.68, 0.91, 1_150_000),
                new MockHostProfile("github.com", 0.52, 0.84, 580_000),
                new MockHostProfile("api.github.com", 0.35, 0.78, 210_000),
                new MockHostProfile("chatgpt.com", 0.45, 0.80, 420_000),
                new MockHostProfile("mail.google.com", 0.50, 0.74, 310_000),
                new MockHostProfile("cloudflare.com", 0.38, 0.88, 390_000),
                new MockHostProfile("heise.de", 0.32, 0.92, 480_000),
                new MockHostProfile("fritz.box", 0.28, 0.82, 145_000, IsLocal: true),
                new MockHostProfile("homeassistant.local", 0.34, 0.76, 260_000, IsLocal: true)
            ]
        ),
        new MockAppProfile(
            "Windows Explorer",
            [
                @"%SystemRoot%\explorer.exe"
            ],
            0.50,
            [
                new MockHostProfile("synology-nas.local", 0.72, 0.54, 4_200_000, IsLocal: true),
                new MockHostProfile("192.168.178.25", 0.48, 0.62, 1_350_000, IsLocal: true)
            ]
        ),
        new MockAppProfile(
            "Steam",
            [
                @"%ProgramFiles(x86)%\Steam\steam.exe",
                @"%ProgramFiles%\Steam\steam.exe"
            ],
            0.42,
            [
                new MockHostProfile("lancache.steamcontent.com", 0.48, 0.98, 9_200_000),
                new MockHostProfile("cdn.cloudflare.steamstatic.com", 0.62, 0.95, 2_100_000),
                new MockHostProfile("store.steampowered.com", 0.45, 0.90, 640_000),
                new MockHostProfile("cm.steampowered.com", 0.75, 0.62, 95_000)
            ]
        ),
        new MockAppProfile(
            "Spotify",
            [
                @"%AppData%\Spotify\Spotify.exe",
                @"%LocalAppData%\Microsoft\WindowsApps\Spotify.exe"
            ],
            0.70,
            [
                new MockHostProfile("audio-ak-spotify-com.akamaized.net", 0.86, 0.97, 2_350_000),
                new MockHostProfile("spclient.wg.spotify.com", 0.68, 0.76, 260_000),
                new MockHostProfile("i.scdn.co", 0.42, 0.94, 410_000),
                new MockHostProfile("192.168.178.62", 0.36, 0.18, 290_000, IsLocal: true)
            ]
        ),
        new MockAppProfile(
            "Discord",
            [
                @"%LocalAppData%\Discord\Update.exe"
            ],
            0.76,
            [
                new MockHostProfile("rotterdam1421.discord.media", 0.56, 0.52, 1_450_000),
                new MockHostProfile("cdn.discordapp.com", 0.64, 0.92, 1_120_000),
                new MockHostProfile("gateway.discord.gg", 0.92, 0.58, 185_000),
                new MockHostProfile("media.discordapp.net", 0.40, 0.90, 740_000)
            ]
        ),
        new MockAppProfile(
            "OneDrive",
            [
                @"%LocalAppData%\Microsoft\OneDrive\OneDrive.exe",
                @"%ProgramFiles%\Microsoft OneDrive\OneDrive.exe"
            ],
            0.58,
            [
                new MockHostProfile("storage.live.com", 0.72, 0.24, 2_650_000),
                new MockHostProfile("skyapi.onedrive.live.com", 0.65, 0.36, 520_000),
                new MockHostProfile("graph.microsoft.com", 0.44, 0.48, 190_000)
            ]
        ),
        new MockAppProfile(
            "VS Code",
            [
                @"%LocalAppData%\Programs\Microsoft VS Code\Code.exe",
                @"%ProgramFiles%\Microsoft VS Code\Code.exe"
            ],
            0.66,
            [
                new MockHostProfile("api.github.com", 0.74, 0.72, 380_000),
                new MockHostProfile("github.com", 0.56, 0.64, 620_000),
                new MockHostProfile("copilot-proxy.githubusercontent.com", 0.68, 0.68, 340_000),
                new MockHostProfile("marketplace.visualstudio.com", 0.34, 0.91, 490_000),
                new MockHostProfile("registry.npmjs.org", 0.38, 0.94, 880_000),
                new MockHostProfile("192.168.178.40", 0.40, 0.45, 410_000, IsLocal: true)
            ]
        ),
        new MockAppProfile(
            "Firefox",
            [
                @"%ProgramFiles%\Mozilla Firefox\firefox.exe",
                @"%ProgramFiles(x86)%\Mozilla Firefox\firefox.exe"
            ],
            0.52,
            [
                new MockHostProfile("developer.mozilla.org", 0.58, 0.90, 490_000),
                new MockHostProfile("news.ycombinator.com", 0.62, 0.88, 220_000),
                new MockHostProfile("cloudflare.com", 0.44, 0.87, 360_000),
                new MockHostProfile("heise.de", 0.48, 0.91, 450_000),
                new MockHostProfile("duckduckgo.com", 0.55, 0.84, 180_000)
            ]
        ),
        new MockAppProfile(
            "Telegram",
            [
                @"%AppData%\Telegram Desktop\Telegram.exe",
                @"%LocalAppData%\Telegram Desktop\Telegram.exe"
            ],
            0.64,
            [
                new MockHostProfile("149.154.167.91", 0.82, 0.68, 520_000),
                new MockHostProfile("149.154.167.50", 0.55, 0.62, 340_000),
                new MockHostProfile("cdn4.telegram-cdn.org", 0.48, 0.89, 1_150_000)
            ]
        )
    ];
}
