using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TrafficTrace.Data;
using TrafficTrace.Models;
using TrafficTrace.Services;

namespace TrafficTrace.Tests;

/// <summary>
/// Automatisierte Unit- und Integrations-Test-Suite für TrafficTrace (ohne externes Test-Framework, läuft auch in CI).
/// </summary>
public static class TestMain
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Console.WriteLine("=== TrafficTrace Automated Test Suite ===");

        Run("IpClassifier: IPv4 LAN, Loopback, Tailscale, Multicast & Public", TestIpClassifierIpv4);
        Run("IpClassifier: IPv6 Loopback, ULA, IPv4-Mapped & Hostnames", TestIpClassifierIpv6AndHosts);
        Run("DomainGroupingHelper: Base domains, multi-part TLD & IPs", TestDomainGrouping);
        Run("DomainGroupingHelper: MatchesHostFilter grouped vs exact", TestHostFilterMatching);
        Run("TrafficDatabase: Summary, Sparklines & Previous-Period Delta", TestDatabaseSummaryAndDelta);
        Run("TrafficDatabase: SQL LIKE ESCAPE literal matching (_ and %)", TestDatabaseSqlLikeEscaping);
        Run("TrafficDatabase: 30-day compaction into traffic_hour", TestDatabaseCompaction);
        Run("TrafficDatabase: Chronicle & External-only Data Budget", TestDatabaseChronicleAndBudget);
        Run("TrafficDatabase: Host Inspector details & DNS IP cache", TestDatabaseHostDetails);
        Run("TrafficDatabase: Idle sessions persistence & pruning", TestDatabaseIdleSessions);
        Run("TrafficDatabase: Online Backup & Restore roundtrip + corrupt rejection", TestDatabaseBackupAndRestore);
        Run("TrafficAggregator: Batch, UpgradeIpToHost ignore-drop & PurgeMatching", TestAggregatorOperations);
        Run("StoragePathResolver: installed.mode & ProgramFiles route to LocalAppData", TestStoragePathResolver);
        Run("HostSecurityGuard: blocks DNS-rebinding Host headers & allows localhost/127.0.0.1/::1", TestHostSecurityGuard);
        Run("TrafficAggregator: populates ByApp live rates for TrayFlyout without SSE browser clients", TestAggregatorFlyoutRatesWithoutSse);
        Run("SettingsService: preserves negative multi-monitor SpeedOverlay coordinates", TestNegativeMultiMonitorOverlayCoords);
        Run("TrafficDatabase: RestoreFromBackupBytes rejects incompatible traffic_minute schema", TestBackupRestoreRejectsWrongSchema);
        Run("TrafficDatabase: CompactOldData prunes expired dns_cache rows", TestDatabaseDnsCachePruning);

        Console.WriteLine($"=== Ergebnis: {_passed} bestanden, {_failed} fehlgeschlagen ===");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{label}: erwartet '{expected}', erhalten '{actual}'.");
        }
    }

    private static (string Dir, TrafficDatabase Db, SettingsService Settings) CreateTempDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tt_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "test.db");
        var cfg = new AppConfig(
            IsMock: true,
            IsAdmin: false,
            Headless: true,
            StartedFromAutostart: false,
            ModeLabel: "Test",
            BannerMessage: null,
            StorageDir: dir,
            DatabasePath: dbPath,
            IconCacheDir: Path.Combine(dir, "icons"),
            ListenUrl: "http://127.0.0.1:5199",
            ExecutablePath: string.Empty
        );
        var db = new TrafficDatabase(cfg, NullLogger<TrafficDatabase>.Instance);
        db.Initialize();
        var settings = new SettingsService(db);
        settings.LoadFromDatabase();
        return (dir, db, settings);
    }

    private static void CleanupDir(string dir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    /// <summary>Prüft die IPv4-Klassifikation (LAN, Loopback, Tailscale/CGNAT, Multicast und öffentliches Internet).</summary>
    private static void TestIpClassifierIpv4()
    {
        var emptySubnets = System.Collections.Immutable.ImmutableArray<IpSubnetPrefix>.Empty;
        Assert(IpClassifier.IsLoopbackOrUnspecified(IPAddress.Parse("127.0.0.1")), "127.0.0.1 is loopback");
        Assert(IpClassifier.IsMulticastBroadcastOrLinkLocal(IPAddress.Parse("239.255.255.250")), "239.255.255.250 is multicast");
        Assert(!IpClassifier.IsMulticastBroadcastOrLinkLocal(IPAddress.Parse("192.168.178.25")), "192.168.178.25 is not multicast");

        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("192.168.178.25"), emptySubnets), "192.168.178.25 is LAN");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("10.0.0.5"), emptySubnets), "10.0.0.5 is LAN");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("172.20.1.1"), emptySubnets), "172.20.1.1 is LAN");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("100.100.1.2"), emptySubnets), "100.100.1.2 (CGNAT/Tailscale) is local");
        Assert(!IpClassifier.IsLocalNetworkIp(IPAddress.Parse("1.1.1.1"), emptySubnets), "1.1.1.1 is external");
        Assert(!IpClassifier.IsLocalNetworkIp(IPAddress.Parse("142.250.185.78"), emptySubnets), "142.250.185.78 is external");
    }

    /// <summary>Prüft IPv6-Netze (Loopback, ULA, IPv4-Mapped, On-Link-/64) sowie lokale Hostnamen.</summary>
    private static void TestIpClassifierIpv6AndHosts()
    {
        var emptySubnets = System.Collections.Immutable.ImmutableArray<IpSubnetPrefix>.Empty;
        var homeV6Subnets = System.Collections.Immutable.ImmutableArray.Create(
            new IpSubnetPrefix(System.Net.Sockets.AddressFamily.InterNetworkV6, IPAddress.Parse("2001:db8:abcd:1234::1").GetAddressBytes(), 64));

        Assert(IpClassifier.IsLoopbackOrUnspecified(IPAddress.IPv6Loopback), "::1 is loopback");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("fd00::1234"), emptySubnets), "fd00::1234 ULA is local");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("::ffff:192.168.1.10"), emptySubnets), "IPv4-mapped LAN is local");
        Assert(IpClassifier.IsLocalNetworkIp(IPAddress.Parse("2001:db8:abcd:1234::99"), homeV6Subnets), "Active /64 home IPv6 prefix is local");
        Assert(!IpClassifier.IsLocalNetworkIp(IPAddress.Parse("2606:4700:4700::1111"), homeV6Subnets), "Public IPv6 is external");

        Assert(IpClassifier.IsLocalHostNameOrIp("nas.local"), ".local host is local");
        Assert(IpClassifier.IsLocalHostNameOrIp("fritz.box"), "fritz.box is local");
        Assert(IpClassifier.IsLocalHostNameOrIp("printer.home.arpa"), ".home.arpa is local");
        Assert(!IpClassifier.IsLocalHostNameOrIp("github.com"), "github.com is external");
    }

    /// <summary>Prüft die Basis-Domain-Reduktion für Subdomains, zweiteilige TLDs und rohe IPs.</summary>
    private static void TestDomainGrouping()
    {
        AssertEqual("googlevideo.com", DomainGroupingHelper.GetBaseDomain("rr2---sn-4g5e6ns7.googlevideo.com"), "googlevideo subdomain");
        AssertEqual("bbc.co.uk", DomainGroupingHelper.GetBaseDomain("api.media.bbc.co.uk"), "co.uk multi-part TLD");
        AssertEqual("192.168.178.25", DomainGroupingHelper.GetBaseDomain("192.168.178.25"), "IPv4 literal stays unchanged");
        AssertEqual("fd00::1", DomainGroupingHelper.GetBaseDomain("fd00::1"), "IPv6 literal stays unchanged");
        AssertEqual("fritz.box", DomainGroupingHelper.GetBaseDomain("fritz.box"), "2-label local domain");
    }

    /// <summary>Prüft exaktes vs. gruppiertes Host-Filter-Matching inklusive Punkt-Grenze.</summary>
    private static void TestHostFilterMatching()
    {
        Assert(DomainGroupingHelper.MatchesHostFilter("cdn.googlevideo.com", "googlevideo.com", groupDomains: true), "Grouped match");
        Assert(!DomainGroupingHelper.MatchesHostFilter("cdn.googlevideo.com", "googlevideo.com", groupDomains: false), "Exact mismatch");
        Assert(!DomainGroupingHelper.MatchesHostFilter("fakegooglevideo.com", "googlevideo.com", groupDomains: true), "Must require dot boundary");
    }

    /// <summary>Prüft Summary-Abfrage, 16-Slot-Sparklines sowie die Vorperioden-Delta-Berechnung (+50 %).</summary>
    private static void TestDatabaseSummaryAndDelta()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            // Vorperiode (1 Std.): 1.000 Bytes gesamt
            long prevTs = nowMin - 5400;
            // Aktueller Zeitraum (1 Std.): 1.500 Bytes gesamt (+50,0 % Delta)
            long curTs = nowMin - 600;

            db.UpsertMinuteBatch([
                new TrafficWriteRow(prevTs, "Chrome", @"C:\chrome.exe", "github.com", 800, 200, IsLocal: false),
                new TrafficWriteRow(curTs, "Chrome", @"C:\chrome.exe", "github.com", 900, 100, IsLocal: false),
                new TrafficWriteRow(curTs, "Explorer", @"C:\explorer.exe", "nas.local", 400, 100, IsLocal: true)
            ]);

            var summary = db.GetSummary(
                from: nowMin - 3600,
                to: nowMin,
                app: null,
                host: null,
                search: null,
                limit: 50,
                liveRate: new LiveRateDto(0, 0));

            AssertEqual(1500L, summary.Totals.TotalBytes, "Current total bytes");
            AssertEqual(1000L, summary.Totals.ExternalBytes, "Current external bytes");
            AssertEqual(500L, summary.Totals.LocalBytes, "Current local bytes");
            Assert(summary.PreviousTotals is not null, "PreviousTotals populated");
            AssertEqual(1000L, summary.PreviousTotals!.TotalBytes, "Previous window total");
            AssertEqual(50.0, summary.PreviousTotals.DeltaPercent ?? -999, "Delta percent (+50%)");
            AssertEqual(16, summary.Apps[0].Sparkline?.Count ?? 0, "16-slot sparkline length");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Stellt sicher, dass SQL-LIKE-Zeichen (_ und %) bei der Suche wörtlich statt als Wildcard ausgewertet werden.</summary>
    private static void TestDatabaseSqlLikeEscaping()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            db.UpsertMinuteBatch([
                new TrafficWriteRow(nowMin - 120, "App_One", "", "host_a.example.com", 1000, 0, false),
                new TrafficWriteRow(nowMin - 120, "AppXOne", "", "hostXa.example.com", 2000, 0, false)
            ]);

            var tl = db.GetTimeline(nowMin - 3600, nowMin, null, null, search: "App_One", buckets: 20);
            long totalIn = tl.Points.Sum(p => p.BytesIn);
            AssertEqual(1000L, totalIn, "Underscore in LIKE must match literally, not wildcard 'X'");

            var tlPct = db.GetTimeline(nowMin - 3600, nowMin, null, null, search: "100%", buckets: 20);
            AssertEqual(0L, tlPct.Points.Sum(p => p.BytesIn), "Percent in LIKE must match literally, not wildcard all");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft die automatische 30-Tage-Verdichtung von traffic_minute nach traffic_hour.</summary>
    private static void TestDatabaseCompaction()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            long oldHour = ((nowMin - 40L * 86400L) / 3600) * 3600;

            db.UpsertMinuteBatch([
                new TrafficWriteRow(oldHour + 60, "Steam", "", "cdn.steamcontent.com", 5000, 500, false),
                new TrafficWriteRow(oldHour + 180, "Steam", "", "cdn.steamcontent.com", 3000, 200, false)
            ]);

            int compacted = db.CompactOldData(retentionDays: 30);
            AssertEqual(2, compacted, "2 old minute rows compacted");
            AssertEqual(0L, db.GetTotalMinuteRows(), "Minute table drained for old data");

            var sum = db.GetSummary(0, nowMin, null, null, null, 20, new LiveRateDto(0, 0));
            AssertEqual(8700L, sum.Totals.TotalBytes, "Compacted hour total preserved in summary");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft Chronik-Prognose und dass das Internet-Datenbudget lokalen LAN-Traffic strikt ausklammert.</summary>
    private static void TestDatabaseChronicleAndBudget()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            settings.UpdatePreferences(null, null, budgetGb: 1, budgetPeriod: "month", budgetWarnPercent: 80);

            long ext500Mb = 500L * 1024 * 1024;
            long lan2Gb = 2L * 1024 * 1024 * 1024;
            db.UpsertMinuteBatch([
                new TrafficWriteRow(nowMin - 120, "Chrome", "", "youtube.com", ext500Mb, 0, IsLocal: false),
                new TrafficWriteRow(nowMin - 120, "Explorer", "", "192.168.178.25", lan2Gb, 0, IsLocal: true)
            ]);

            var budget = db.ComputeBudgetStatus(settings);
            Assert(budget.Enabled, "Budget enabled");
            AssertEqual(ext500Mb, budget.UsedExternalBytes, "Budget must count strictly External bytes (exclude 2 GB LAN)");
            Assert(!budget.IsExceeded, "500 MB External must NOT exceed 1 GB budget despite 2 GB LAN traffic");

            var chronicle = db.GetChronicle("forecast", null, null, null, false, null, null, settings);
            Assert(chronicle.Buckets.Count >= 28, "Forecast covers full calendar month");
            AssertEqual(ext500Mb, chronicle.TodayExternalBytes, "Chronicle today external matches");
            AssertEqual(lan2Gb, chronicle.TodayLocalBytes, "Chronicle today local matches");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft Host-Inspektor-Details (Apps, Anteile, First/Last Seen, 16-Slot-Sparkline) und DNS-IP-Cache.</summary>
    private static void TestDatabaseHostDetails()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            db.UpsertDnsCacheBatch([("140.82.121.4", "github.com", nowMin)]);
            db.UpsertMinuteBatch([
                new TrafficWriteRow(nowMin - 1200, "Chrome", "", "github.com", 3000, 1000, false),
                new TrafficWriteRow(nowMin - 300, "VS Code", "", "api.github.com", 1000, 0, false)
            ]);

            var ips = db.GetCachedIpsForHost("github.com", groupDomains: true);
            Assert(ips.Contains("140.82.121.4"), "Cached IP returned for github.com");

            var details = db.GetHostDetails("github.com", nowMin - 3600, nowMin, groupDomains: true, scope: null, null, null, null, ips);
            AssertEqual(5000L, details.TotalBytes, "Grouped host details total");
            AssertEqual(2, details.Apps.Count, "Two participating apps");
            AssertEqual(80.0, details.Apps[0].SharePercent, "Chrome holds 80% share");
            AssertEqual(nowMin - 1200, details.FirstSeen, "FirstSeen timestamp");
            AssertEqual(nowMin - 300, details.LastSeen, "LastSeen timestamp");
            AssertEqual(16, details.Sparkline.Count, "Host sparkline has 16 slots");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft Speichern und Auslesen aufgezeichneter Abwesenheits-Sitzungen.</summary>
    private static void TestDatabaseIdleSessions()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert(!db.HasAnyIdleSessions(), "Empty initially");
            db.RecordIdleSession(now - 3600, now - 1800, 4096, 1024, "OneDrive");
            Assert(db.HasAnyIdleSessions(), "Has idle session after insert");
            var sessions = db.GetIdleSessions(5);
            AssertEqual(1, sessions.Count, "1 session returned");
            AssertEqual("OneDrive", sessions[0].TopApp, "TopApp persisted");
            AssertEqual(5120L, sessions[0].TotalBytes, "TotalBytes matches");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft Online-Backup, Ablehnung beschädigter Dateien und vollständige Wiederherstellung.</summary>
    private static void TestDatabaseBackupAndRestore()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            db.UpsertMinuteBatch([new TrafficWriteRow(nowMin - 120, "Firefox", "", "heise.de", 12345, 678, false)]);
            settings.SetHostAlias("heise.de", "Heise News");
            settings.UpdatePreferences(null, null, uploadAlertMb: 150);

            byte[] backupBytes = db.CreateConsistentBackupBytes();
            Assert(backupBytes.Length > 4096, "Backup bytes non-trivial");

            // Beschädigte Dateien müssen sicher abgelehnt werden, ohne bestehende Daten anzutasten
            var (corruptOk, _) = db.RestoreFromBackupBytes("not-a-sqlite-file"u8);
            Assert(!corruptOk, "Corrupt backup must be rejected");

            // Live-Datenbank vollständig leeren
            db.DeleteTraffic(null, null, null, null, deleteAll: true);
            settings.RemoveHostAlias("heise.de");
            AssertEqual(0L, db.GetTotalMinuteRows(), "DB wiped before restore");

            // Aus Backup wiederherstellen und prüfen, dass Traffic, Aliase und Einstellungen zurückkehren
            var (restoreOk, msg) = db.RestoreFromBackupBytes(backupBytes);
            Assert(restoreOk, $"Restore failed: {msg}");
            settings.LoadFromDatabase();

            AssertEqual(1L, db.GetTotalMinuteRows(), "Traffic row restored");
            AssertEqual("Heise News", settings.GetHostAlias("heise.de") ?? string.Empty, "Host alias restored");
            AssertEqual(150, settings.UploadAlertMb, "UploadAlertMb setting restored");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft Batch-Erfassung, Ignorierlisten-Durchsetzung bei DNS-Upgrade und PurgeMatching im Aggregator.</summary>
    private static void TestAggregatorOperations()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            settings.AddIgnoredRule("host", "blocked.example.com");
            var agg = new TrafficAggregator(db, settings, NullLogger<TrafficAggregator>.Instance);

            agg.RecordBatch([
                new TrafficMicroRecord("Chrome", "", "1.2.3.4", 4000, 500, false),
                new TrafficMicroRecord("Chrome", "", "5.6.7.8", 2000, 300, false)
            ]);

            // Wird 1.2.3.4 auf einen ignorierten Host aufgelöst, muss der Eintrag aus dem RAM-Puffer entfernt werden
            agg.UpgradeIpToHost("1.2.3.4", "blocked.example.com");
            // Wird 5.6.7.8 auf einen erlaubten Host aufgelöst, wird der Hostname im Puffer umgeschrieben
            agg.UpgradeIpToHost("5.6.7.8", "allowed.example.com");

            var pending = agg.GetPendingRows();
            AssertEqual(1, pending.Count, "Ignored upgraded host dropped, allowed kept");
            AssertEqual("allowed.example.com", pending[0].Host, "Host upgraded in-place");

            agg.PurgeMatching("Chrome", null, null, null, deleteAll: false);
            AssertEqual(0, agg.GetPendingRows().Count, "PurgeMatching cleared Chrome pending buckets");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft die Speicherort-Trennung zwischen portabler Nutzung und Windows-Installer (%LocalAppData%).</summary>
    private static void TestStoragePathResolver()
    {
        var tempPortable = Path.Combine(Path.GetTempPath(), $"tt_port_{Guid.NewGuid():N}");
        var tempInstalled = Path.Combine(Path.GetTempPath(), $"tt_inst_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempPortable);
            Directory.CreateDirectory(tempInstalled);
            File.WriteAllText(Path.Combine(tempInstalled, "installed.mode"), "1");

            var expectedUserStorage = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrafficTrace",
                "storage");

            var portableResult = StoragePathResolver.ResolveStorageDirectory(tempPortable, tempPortable);
            AssertEqual(Path.Combine(tempPortable, "storage"), portableResult, "Portable folder keeps local storage");

            var installedResult = StoragePathResolver.ResolveStorageDirectory(tempInstalled, tempInstalled);
            AssertEqual(expectedUserStorage, installedResult, "installed.mode marker routes to LocalAppData");

            var pfPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TrafficTrace");
            var pfResult = StoragePathResolver.ResolveStorageDirectory(pfPath, pfPath);
            AssertEqual(expectedUserStorage, pfResult, "Program Files install routes to LocalAppData");
        }
        finally
        {
            CleanupDir(tempPortable);
            CleanupDir(tempInstalled);
        }
    }

    /// <summary>Prüft den DNS-Rebinding-Schutz (erlaubt Loopback/konfigurierte Bindung, blockiert fremde Host-Header).</summary>
    private static void TestHostSecurityGuard()
    {
        Assert(HostSecurityGuard.IsAllowedHostHeader("localhost"), "localhost allowed");
        Assert(HostSecurityGuard.IsAllowedHostHeader("127.0.0.1"), "127.0.0.1 allowed");
        Assert(HostSecurityGuard.IsAllowedHostHeader("::1"), "::1 allowed");
        Assert(HostSecurityGuard.IsAllowedHostHeader("[::1]"), "[::1] allowed");
        Assert(HostSecurityGuard.IsAllowedHostHeader("LOCALHOST"), "case-insensitive localhost allowed");

        Assert(!HostSecurityGuard.IsAllowedHostHeader(""), "empty Host header rejected");
        Assert(!HostSecurityGuard.IsAllowedHostHeader(null), "null Host header rejected");
        Assert(!HostSecurityGuard.IsAllowedHostHeader("evil.example"), "DNS-rebinding external host rejected");
        Assert(!HostSecurityGuard.IsAllowedHostHeader("localhost.evil.example"), "lookalike subdomain rejected");
        Assert(!HostSecurityGuard.IsAllowedHostHeader("192.168.178.10", "localhost"), "non-configured LAN IP rejected on loopback bind");
        Assert(HostSecurityGuard.IsAllowedHostHeader("192.168.178.10", "192.168.178.10"), "explicitly configured listen host allowed");
        Assert(!HostSecurityGuard.IsAllowedHostHeader("evil.example", "0.0.0.0"), "wildcard bind never whitelists arbitrary Host header");

        // IPv6-Loopback-Origin aus Browser-Anfragen (Uri.Host liefert "[::1]") muss ebenfalls zugelassen werden
        Assert(Uri.TryCreate("http://[::1]:5180", UriKind.Absolute, out var v6Origin)
               && HostSecurityGuard.IsAllowedHostHeader(v6Origin.Host, "localhost"), "IPv6 [::1] Origin allowed");
    }

    /// <summary>Prüft, dass PublishLiveTick auch ohne aktive Browser-SSE-Clients Live-Raten je App fürs Tray-Flyout befüllt.</summary>
    private static void TestAggregatorFlyoutRatesWithoutSse()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            var agg = new TrafficAggregator(db, settings, NullLogger<TrafficAggregator>.Instance);
            agg.RecordTraffic("Firefox", "", "heise.de", 16_384, 2_048, isLocal: false);
            agg.PublishLiveTick();

            var tick = agg.GetLatestTick();
            Assert(tick.ByApp.TryGetValue("Firefox", out var appRate), "ByApp enthält Firefox auch ohne SSE-Client");
            AssertEqual(16_384L, appRate!.BytesInPerSec, "Firefox Download-Rate pro Sekunde");
            AssertEqual(2_048L, appRate.BytesOutPerSec, "Firefox Upload-Rate pro Sekunde");
            AssertEqual(0, tick.ByHost.Count, "ByHost bleibt ohne SSE-Client allokationsfrei leer");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft, dass SettingsService int.MinValue als Standard nutzt und negative Multi-Monitor-Koordinaten erhält.</summary>
    private static void TestNegativeMultiMonitorOverlayCoords()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            AssertEqual(int.MinValue, settings.OverlayX, "Standard OverlayX ist int.MinValue");
            AssertEqual(int.MinValue, settings.OverlayY, "Standard OverlayY ist int.MinValue");

            settings.SaveOverlayPosition(-1440, -120);

            var reloaded = new SettingsService(db);
            reloaded.LoadFromDatabase();
            AssertEqual(-1440, reloaded.OverlayX, "Negatives X (linker Zweitmonitor) bleibt erhalten");
            AssertEqual(-120, reloaded.OverlayY, "Negatives Y (oberer Zweitmonitor) bleibt erhalten");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft, dass RestoreFromBackupBytes eine fremde SQLite-Datei ohne Pflichtspalten in traffic_minute ablehnt.</summary>
    private static void TestBackupRestoreRejectsWrongSchema()
    {
        var (dir, db, _) = CreateTempDatabase();
        var bogusPath = Path.Combine(dir, "bogus.db");
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            db.UpsertMinuteBatch([new TrafficWriteRow(nowMin - 60, "Chrome", "", "github.com", 4096, 512, false)]);

            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = bogusPath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "CREATE TABLE traffic_minute (foo INTEGER); INSERT INTO traffic_minute VALUES (1);";
                cmd.ExecuteNonQuery();
            }

            var bogusBytes = File.ReadAllBytes(bogusPath);
            var (ok, msg) = db.RestoreFromBackupBytes(bogusBytes);
            Assert(!ok, "Fremdes Schema in traffic_minute muss abgelehnt werden");
            Assert(msg.Contains("Pflichtspalte", StringComparison.OrdinalIgnoreCase), "Fehlermeldung nennt fehlende Pflichtspalte");
            AssertEqual(1L, db.GetTotalMinuteRows(), "Bestehende Live-Datenbank bleibt nach Ablehnung unbeschädigt");
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Prüft, dass CompactOldData abgelaufene dns_cache-Einträge bereinigt und aktuelle Einträge behält.</summary>
    private static void TestDatabaseDnsCachePruning()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            db.UpsertDnsCacheBatch([
                ("198.51.100.1", "old.example.com", now - 45L * 86400L),
                ("198.51.100.2", "fresh.example.com", now - 3600L)
            ]);

            db.CompactOldData(retentionDays: 30);

            var stats = db.GetDatabaseStats();
            AssertEqual(1L, stats.CachedDnsCount, "Genau 1 aktueller DNS-Eintrag bleibt erhalten");
            var loaded = db.LoadDnsCache(maxAgeDays: 14);
            AssertEqual("fresh.example.com", loaded[0].Host, "Aktueller DNS-Host erhalten");
        }
        finally { CleanupDir(dir); }
    }
}
