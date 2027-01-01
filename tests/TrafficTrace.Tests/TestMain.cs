using System.Net;
using Microsoft.Extensions.Configuration;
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
        Run("WindowLauncher: normal vs elevated de-elevation, system/user Chrome & Edge, missing browser/Explorer, invalid paths", TestWindowLauncherDeElevationAndValidation);
        Run("WindowLauncher: real Win32 current-process token inspection succeeds without leaks", TestWindowLauncherWin32TokenInspection);
        Run("NetworkBindingGuard: allows localhost/127.0.0.1/[::1] & multi-loopback, rejects 0.0.0.0/wildcards/LAN/mixed/env/Kestrel", TestNetworkBindingGuard);
        Run("DnsCacheService: optional Reverse-DNS (PTR) enabled/disabled, cache hit/miss, restart persistence & concurrency", TestDnsCacheOptionalReverseDns);
        Run("UiContract: index.html, app.js & ApiModels versions stay synchronized at v11", TestUiContractVersionSync);
        Run("TrafficDatabase: drops redundant legacy non-NOCASE indexes & EXPLAIN QUERY PLAN uses *_nc", TestDatabaseLegacyIndexCleanupAndQueryPlan);
        Run("TrafficDatabase: RestoreFromBackupStreamAsync streams safely, enforces limit & cleans staging files", TestDatabaseStreamingRestore);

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

    /// <summary>Prüft die automatische 30-Tage-Verdichtung von traffic_minute nach traffic_hour inkl. leerem traffic_hour.app_path.</summary>
    private static void TestDatabaseCompaction()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            long oldHour = ((nowMin - 40L * 86400L) / 3600) * 3600;
            const string steamExe = @"C:\Program Files (x86)\Steam\steam.exe";

            db.UpsertMinuteBatch([
                new TrafficWriteRow(oldHour + 60, "Steam", steamExe, "cdn.steamcontent.com", 5000, 500, false),
                new TrafficWriteRow(oldHour + 180, "Steam", steamExe, "cdn.steamcontent.com", 3000, 200, false)
            ]);

            int compacted = db.CompactOldData(retentionDays: 30);
            AssertEqual(2, compacted, "2 old minute rows compacted");
            AssertEqual(0L, db.GetTotalMinuteRows(), "Minute table drained for old data");

            // In traffic_hour muss app_path leer ('') sein, während die Spalte im Schema erhalten bleibt
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir, "test.db"),
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT app_path FROM traffic_hour WHERE app_name = 'Steam';";
                var storedHourPath = cmd.ExecuteScalar() as string;
                AssertEqual(string.Empty, storedHourPath ?? "NULL", "traffic_hour.app_path wird als leerer String gespeichert");
            }

            // Summary und GetAppPath müssen den .exe-Pfad weiterhin zentral über app_metadata auflösen
            var sum = db.GetSummary(0, nowMin, null, null, null, 20, new LiveRateDto(0, 0));
            AssertEqual(8700L, sum.Totals.TotalBytes, "Compacted hour total preserved in summary");
            AssertEqual(steamExe, sum.Apps[0].AppPath, "AppPath in Summary über app_metadata aufgelöst");
            AssertEqual(steamExe, db.GetAppPath("Steam") ?? string.Empty, "GetAppPath liefert Pfad über app_metadata");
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

        // Fail-Closed Origin-Prüfung: erlaubt Loopback-http/https, blockiert "null", file://, fremde & ungültige Origins
        Assert(HostSecurityGuard.IsAllowedOriginHeader("http://localhost:5180", "localhost"), "http://localhost Origin allowed");
        Assert(HostSecurityGuard.IsAllowedOriginHeader("http://127.0.0.1:5180", "localhost"), "http://127.0.0.1 Origin allowed");
        Assert(HostSecurityGuard.IsAllowedOriginHeader("http://[::1]:5180", "localhost"), "http://[::1] Origin allowed");
        Assert(!HostSecurityGuard.IsAllowedOriginHeader("null", "localhost"), "Origin: null (sandboxed iframe) must be rejected");
        Assert(!HostSecurityGuard.IsAllowedOriginHeader("file:///C:/evil.html", "localhost"), "file:// Origin must be rejected");
        Assert(!HostSecurityGuard.IsAllowedOriginHeader("https://evil.example", "localhost"), "external Origin must be rejected");
        Assert(!HostSecurityGuard.IsAllowedOriginHeader("not-a-valid-origin", "localhost"), "malformed Origin must be rejected");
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

    private sealed class FakeBrowserLaunchPlatform : IBrowserLaunchPlatform
    {
        public bool Elevated { get; set; }
        public bool ExplorerAvailable { get; set; } = true;
        public string? ShellUserSid { get; set; } = "S-1-5-21-1000-2000-3000-1001";
        public string? ShellLocalAppData { get; set; } = @"C:\Users\StandardUser\AppData\Local";
        public bool DefaultUrlHandlerAvailable { get; set; } = true;
        public Dictionary<(bool MachineWide, string Exe), string> AppPaths { get; } = new();
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int DirectLaunchCalls { get; private set; }
        public int DefaultUrlDirectCalls { get; private set; }
        public int DeElevatedLaunchCalls { get; private set; }
        public string? LastExecutable { get; private set; }
        public string? LastCommandLine { get; private set; }

        public bool IsCurrentProcessElevated() => Elevated;

        public bool TryPrepareUnelevatedShell(out ShellUserContext userContext, out string? error)
        {
            if (!ExplorerAvailable)
            {
                userContext = default;
                error = "Windows-Desktop-Shell (Explorer) ist nicht verfügbar.";
                return false;
            }

            userContext = new ShellUserContext(ShellUserSid, ShellLocalAppData);
            error = null;
            return true;
        }

        public string? ReadAppPath(bool machineWide, string? userSid, string exeName)
        {
            return AppPaths.TryGetValue((machineWide, exeName.ToLowerInvariant()), out var p) ? p : null;
        }

        public string GetFolderPath(Environment.SpecialFolder folder) => folder switch
        {
            Environment.SpecialFolder.ProgramFiles => @"C:\Program Files",
            Environment.SpecialFolder.ProgramFilesX86 => @"C:\Program Files (x86)",
            Environment.SpecialFolder.LocalApplicationData => @"C:\Users\StandardUser\AppData\Local",
            Environment.SpecialFolder.System => @"C:\Windows\System32",
            Environment.SpecialFolder.Windows => @"C:\Windows",
            _ => string.Empty
        };

        public bool FileExists(string path) => ExistingFiles.Contains(path);
        public bool HasDefaultUrlHandler(string? userSid) => DefaultUrlHandlerAvailable;

        public bool LaunchUnelevatedDirect(string exePath, string arguments, string? workingDir)
        {
            DirectLaunchCalls++;
            LastExecutable = exePath;
            LastCommandLine = arguments;
            return true;
        }

        public bool LaunchUnelevatedDefaultUrl(string safeUrl)
        {
            DefaultUrlDirectCalls++;
            LastCommandLine = safeUrl;
            return true;
        }

        public bool LaunchDeElevatedWithShellToken(string exePath, string commandLine, string? workingDir, out string? error)
        {
            DeElevatedLaunchCalls++;
            LastExecutable = exePath;
            LastCommandLine = commandLine;
            error = null;
            return true;
        }
    }

    /// <summary>Prüft alle 8 Browserstart- und De-Elevation-Szenarien (normal, erhöht, Edge/Chrome systemweit/Benutzerprofil, fehlender Browser, fehlender Explorer, ungültige Pfade/URLs).</summary>
    private static void TestWindowLauncherDeElevationAndValidation()
    {
        const string edgeSys = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        const string chromeSys = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        const string chromeUser = @"C:\Users\StandardUser\AppData\Local\Google\Chrome\Application\chrome.exe";
        const string rundll32 = @"C:\Windows\System32\rundll32.exe";
        const string urlDll = @"C:\Windows\System32\url.dll";

        // 1. TrafficTrace normal gestartet + Edge systemweit installiert (--app)
        var pNormalEdge = new FakeBrowserLaunchPlatform { Elevated = false };
        pNormalEdge.ExistingFiles.Add(edgeSys);
        var r1 = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pNormalEdge);
        AssertEqual(BrowserLaunchOutcome.LaunchedAppWindow, r1.Outcome, "Normal Edge App-Modus");
        Assert(!r1.UsedDeElevation, "Normaler Prozess benötigt keine De-Elevation");
        AssertEqual(edgeSys, pNormalEdge.LastExecutable, "Systemweites Edge gewählt");
        AssertEqual(1, pNormalEdge.DirectLaunchCalls, "Genau ein direkter Start");
        AssertEqual(0, pNormalEdge.DeElevatedLaunchCalls, "Kein Token-Start bei normalem Prozess");

        // 2. TrafficTrace normal gestartet + Standardbrowser-Modus
        var pNormalDef = new FakeBrowserLaunchPlatform { Elevated = false };
        var r2 = WindowLauncher.TryOpenDashboard("http://127.0.0.1:5180", preferAppWindow: false, pNormalDef);
        AssertEqual(BrowserLaunchOutcome.LaunchedDefaultBrowser, r2.Outcome, "Normal Standardbrowser");
        AssertEqual(1, pNormalDef.DefaultUrlDirectCalls, "Standardbrowser direkt geöffnet");

        // 3. TrafficTrace als Administrator gestartet + Chrome systemweit installiert
        var pAdminChromeSys = new FakeBrowserLaunchPlatform { Elevated = true };
        pAdminChromeSys.ExistingFiles.Add(chromeSys);
        var r3 = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pAdminChromeSys);
        AssertEqual(BrowserLaunchOutcome.LaunchedAppWindow, r3.Outcome, "Admin Chrome systemweit App-Modus");
        Assert(r3.UsedDeElevation, "Admin-Start muss De-Elevation nutzen");
        AssertEqual(chromeSys, pAdminChromeSys.LastExecutable, "Systemweites Chrome erkannt");
        AssertEqual(0, pAdminChromeSys.DirectLaunchCalls, "Niemals direkter erhöhter Process.Start");
        AssertEqual(0, pAdminChromeSys.DefaultUrlDirectCalls, "Niemals erhöhter ShellExecute-Start");
        AssertEqual(1, pAdminChromeSys.DeElevatedLaunchCalls, "Genau ein de-elevated Token-Start");

        // 4. TrafficTrace als Administrator gestartet + Chrome NUR im Benutzerprofil installiert
        var pAdminChromeUser = new FakeBrowserLaunchPlatform { Elevated = true };
        pAdminChromeUser.ExistingFiles.Add(chromeUser);
        var r4 = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pAdminChromeUser);
        AssertEqual(BrowserLaunchOutcome.LaunchedAppWindow, r4.Outcome, "Admin per-User Chrome im nicht erhöhten Kontext");
        Assert(r4.UsedDeElevation, "Per-User Chrome zwingend de-elevated gestartet");
        AssertEqual(chromeUser, pAdminChromeUser.LastExecutable, "Per-User Chrome-Pfad aufgelöst");
        AssertEqual(0, pAdminChromeUser.DirectLaunchCalls, "Per-User-Binary darf niemals erhöht gestartet werden");
        AssertEqual(1, pAdminChromeUser.DeElevatedLaunchCalls, "Per-User Chrome über Shell-Token gestartet");

        // 5. TrafficTrace als Administrator gestartet + Standardbrowser-Fallback (de-elevated via rundll32/url.dll)
        var pAdminDefault = new FakeBrowserLaunchPlatform { Elevated = true };
        pAdminDefault.ExistingFiles.Add(rundll32);
        pAdminDefault.ExistingFiles.Add(urlDll);
        var r5 = WindowLauncher.TryOpenDashboard("http://[::1]:5180", preferAppWindow: false, pAdminDefault);
        AssertEqual(BrowserLaunchOutcome.LaunchedDefaultBrowser, r5.Outcome, "Admin Standardbrowser de-elevated");
        Assert(r5.UsedDeElevation, "Standardbrowser-Fallback muss de-elevated erfolgen");
        AssertEqual(rundll32, pAdminDefault.LastExecutable, "Systembinary rundll32.exe im Benutzer-Token genutzt");
        Assert(pAdminDefault.LastCommandLine!.Contains("url.dll,FileProtocolHandler http://[::1]:5180/", StringComparison.Ordinal), "Sichere URL an FileProtocolHandler übergeben");
        AssertEqual(0, pAdminDefault.DirectLaunchCalls + pAdminDefault.DefaultUrlDirectCalls, "Keine erhöhten Process.Start-Aufrufe");

        // 6. Explorer nicht verfügbar (Admin-Modus) → sauber blockieren, KEIN Fallback auf Process.Start!
        var pNoExplorer = new FakeBrowserLaunchPlatform { Elevated = true, ExplorerAvailable = false };
        pNoExplorer.ExistingFiles.Add(edgeSys);
        pNoExplorer.ExistingFiles.Add(rundll32);
        pNoExplorer.ExistingFiles.Add(urlDll);
        var r6a = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pNoExplorer);
        var r6b = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: false, pNoExplorer);
        AssertEqual(BrowserLaunchOutcome.BlockedNoUnelevatedShell, r6a.Outcome, "Ohne Explorer wird App-Start sicher blockiert");
        AssertEqual(BrowserLaunchOutcome.BlockedNoUnelevatedShell, r6b.Outcome, "Ohne Explorer wird Standardbrowser-Start sicher blockiert");
        AssertEqual(0, pNoExplorer.DirectLaunchCalls + pNoExplorer.DefaultUrlDirectCalls + pNoExplorer.DeElevatedLaunchCalls, "Kein einziger Prozessstart ohne verifiziertes Shell-Token");

        // 7. Browser nicht vorhanden (weder Edge/Chrome noch HTTP-Handler)
        var pNoBrowser = new FakeBrowserLaunchPlatform { Elevated = true, DefaultUrlHandlerAvailable = false };
        var r7 = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pNoBrowser);
        AssertEqual(BrowserLaunchOutcome.NoBrowserAvailable, r7.Outcome, "Kein Browser vorhanden sauber gemeldet");
        AssertEqual(0, pNoBrowser.DeElevatedLaunchCalls + pNoBrowser.DirectLaunchCalls, "Kein Startversuch ohne Browser");

        // 8. Ungültige Browserpfade & URL-Injection strikt ablehnen
        var pBadPaths = new FakeBrowserLaunchPlatform { Elevated = true, DefaultUrlHandlerAvailable = false };
        pBadPaths.AppPaths[(true, "msedge.exe")] = @"\\attacker\share\msedge.exe";
        pBadPaths.AppPaths[(true, "chrome.exe")] = @"C:\Tools\script.bat";
        pBadPaths.AppPaths[(false, "msedge.exe")] = @"..\relative\msedge.exe";
        pBadPaths.AppPaths[(false, "chrome.exe")] = @"C:\Temp\chrome.exe"" --no-sandbox";
        pBadPaths.ExistingFiles.Add(@"\\attacker\share\msedge.exe");
        pBadPaths.ExistingFiles.Add(@"C:\Tools\script.bat");
        var r8 = WindowLauncher.TryOpenDashboard("http://localhost:5180", preferAppWindow: true, pBadPaths);
        AssertEqual(BrowserLaunchOutcome.NoBrowserAvailable, r8.Outcome, "Manipulierte/ungültige Browserpfade werden alle verworfen");

        Assert(!WindowLauncher.TryValidateDashboardUrl("file:///C:/Windows/System32/calc.exe", out _), "file:// URL abgelehnt");
        Assert(!WindowLauncher.TryValidateDashboardUrl("http://localhost:5180\" --gpu-launcher=\"cmd", out _), "Anführungszeichen/Argument-Injection in URL abgelehnt");
        Assert(!WindowLauncher.TryValidateDashboardUrl("http://localhost:5180,extra", out _), "Komma in URL abgelehnt");
        Assert(!WindowLauncher.TryNormalizeBrowserExecutablePath(@"\\server\share\chrome.exe", _ => true, out _), "UNC-Pfad abgelehnt");
        Assert(!WindowLauncher.TryNormalizeBrowserExecutablePath(@"C:\temp\payload.cmd", _ => true, out _), "Nicht-.exe abgelehnt");
        Assert(!WindowLauncher.TryNormalizeBrowserExecutablePath(@"relative\chrome.exe", _ => true, out _), "Relativer Pfad abgelehnt");
        Assert(WindowLauncher.TryNormalizeBrowserExecutablePath($"\"{chromeSys}\"", p => p.Equals(chromeSys, StringComparison.OrdinalIgnoreCase), out var normOk), "Gültiger gequoteter Pfad normalisiert");
        AssertEqual(chromeSys, normOk, "Normalisierter Browserpfad");
    }

    /// <summary>Prüft die produktive Win32-Token-Abfrage auf dem aktuellen Prozess ohne Handle-Leck.</summary>
    private static void TestWindowLauncherWin32TokenInspection()
    {
        bool ok = WindowLauncher.Win32BrowserLaunchPlatform.TryInspectCurrentProcessElevation(out bool isElevated);
        Assert(ok, "Win32 OpenProcessToken + GetTokenInformation muss auf Windows erfolgreich sein");
        _ = isElevated;
    }

    /// <summary>Prüft die vollständige Kestrel-Loopback-Bindungshärtung über CLI, Umgebungsvariablen und Kestrel:Endpoints.</summary>
    private static void TestNetworkBindingGuard()
    {
        var emptyEnv = new Dictionary<string, string?>();

        // 1. Standard ohne Argumente → http://localhost:5180
        var def = NetworkBindingGuard.ValidateAndResolve([], emptyEnv);
        Assert(def.IsValid, "Standardbindung gültig");
        AssertEqual("http://localhost:5180", def.PrimaryListenUrl, "Standard-URL");

        // 2. Einzelne gültige Loopback-Adressen (IPv4, IPv6, localhost)
        var rLocalhost = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://localhost:5180"], emptyEnv);
        Assert(rLocalhost.IsValid && rLocalhost.PrimaryListenUrl == "http://localhost:5180", "http://localhost:5180 erlaubt");

        var rV4 = NetworkBindingGuard.ValidateAndResolve(["--urls=http://127.0.0.1:5180"], emptyEnv);
        Assert(rV4.IsValid && rV4.PrimaryListenUrl == "http://127.0.0.1:5180", "http://127.0.0.1:5180 erlaubt");

        var rV6 = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://[::1]:5180"], emptyEnv);
        Assert(rV6.IsValid && rV6.PrimaryListenUrl == "http://[::1]:5180", "http://[::1]:5180 erlaubt");

        // 3. Wildcard-Bindungen (0.0.0.0, *, +, [::]) ablehnen
        foreach (var unsafeUrl in new[] { "http://0.0.0.0:5180", "http://*:5180", "http://+:5180", "http://[::]:5180" })
        {
            var res = NetworkBindingGuard.ValidateAndResolve(["--urls", unsafeUrl], emptyEnv);
            Assert(!res.IsValid, $"Wildcard '{unsafeUrl}' muss abgelehnt werden");
            Assert(!string.IsNullOrWhiteSpace(res.ErrorMessage), $"Klare Fehlermeldung für '{unsafeUrl}'");
        }

        // 4. Konkrete LAN-/externe IPs und Oktal-/Integer-Tricks ablehnen
        foreach (var lanUrl in new[]
        {
            "http://192.168.178.25:5180",
            "http://10.0.0.5:5180",
            "http://[fd00::1]:5180",
            "http://[fe80::1]:5180",
            "http://0177.0.0.1:5180",
            "http://2130706433:5180",
            "http://myhost.local:5180"
        })
        {
            var res = NetworkBindingGuard.ValidateAndResolve(["--urls", lanUrl], emptyEnv);
            Assert(!res.IsValid, $"Nicht lokale Bindung '{lanUrl}' muss abgelehnt werden");
        }

        // 5. Mehrere gültige Loopback-URLs gleichzeitig
        var rMultiOk = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://127.0.0.1:5180;http://[::1]:5180;http://localhost:5181"], emptyEnv);
        Assert(rMultiOk.IsValid, "Mehrere Loopback-URLs gleichzeitig zulässig");
        AssertEqual(3, rMultiOk.ListenUrls.Count, "Alle 3 Loopback-URLs übernommen");

        // 6. Gemischte lokale + externe Bindungen (Semikolon-Liste sowie mehrere --urls-Argumente) ablehnen
        var rMixedSemi = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://localhost:5180;http://0.0.0.0:5181"], emptyEnv);
        Assert(!rMixedSemi.IsValid, "Gemischte Semikolon-Bindung (localhost + 0.0.0.0) muss abgelehnt werden");

        var rMixedLan = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://127.0.0.1:5180;http://192.168.1.50:5181"], emptyEnv);
        Assert(!rMixedLan.IsValid, "Gemischte Semikolon-Bindung (127.0.0.1 + LAN-IP) muss abgelehnt werden");

        var rMixedArgs = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://localhost:5180", "--urls", "http://0.0.0.0:5181"], emptyEnv);
        Assert(!rMixedArgs.IsValid, "Mehrere --urls-Argumente mit externer zweiter URL müssen abgelehnt werden");

        // 7. Konfiguration über Umgebungsvariablen (ASPNETCORE_URLS, DOTNET_URLS, ASPNETCORE_HTTP_PORTS)
        var rEnvOk = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?> { ["ASPNETCORE_URLS"] = "http://127.0.0.1:5190;http://[::1]:5190" });
        Assert(rEnvOk.IsValid && rEnvOk.ListenUrls.Count == 2, "Gültige Loopback-ASPNETCORE_URLS erlaubt");

        var rEnvBad = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?> { ["ASPNETCORE_URLS"] = "http://localhost:5180;http://0.0.0.0:5181" });
        Assert(!rEnvBad.IsValid, "Unsichere ASPNETCORE_URLS abgelehnt");

        var rDotnetUrlsBad = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?> { ["DOTNET_URLS"] = "http://192.168.0.10:5180" });
        Assert(!rDotnetUrlsBad.IsValid, "Unsichere DOTNET_URLS abgelehnt");

        var rHttpPortsBad = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?> { ["ASPNETCORE_HTTP_PORTS"] = "5180" });
        Assert(!rHttpPortsBad.IsValid, "Wildcard-Portvariable ASPNETCORE_HTTP_PORTS abgelehnt");

        // Präzedenz bei zwei gültigen Env-Quellen (ASPNETCORE_URLS gewinnt), während unsicheres DOTNET_URLS weiterhin abgelehnt wird
        var rEnvPrecedence = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:5191",
            ["DOTNET_URLS"] = "http://127.0.0.1:5192"
        });
        Assert(rEnvPrecedence.IsValid && rEnvPrecedence.ListenUrls.Count == 1 && rEnvPrecedence.PrimaryListenUrl == "http://127.0.0.1:5191",
            "ASPNETCORE_URLS hat Vorrang vor DOTNET_URLS ohne doppelte Portbindung");

        var rEnvMixedBad = NetworkBindingGuard.ValidateAndResolve([], new Dictionary<string, string?>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:5191",
            ["DOTNET_URLS"] = "http://0.0.0.0:5192"
        });
        Assert(!rEnvMixedBad.IsValid, "Unsicheres DOTNET_URLS wird auch neben sicherem ASPNETCORE_URLS abgelehnt");

        // 8. Kestrel:Endpoints aus IConfiguration prüfen (sowohl erlaubt als auch blockiert)
        var safeCfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:5195"
            })
            .Build();
        var rCfgOk = NetworkBindingGuard.ValidateAndResolve([], emptyEnv, safeCfg);
        Assert(rCfgOk.IsValid && rCfgOk.HasOnlyKestrelEndpoints && rCfgOk.PrimaryListenUrl == "http://127.0.0.1:5195", "Lokaler Kestrel:Endpoints erlaubt");

        var unsafeCfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://localhost:5180",
                ["Kestrel:Endpoints:Lan:Url"] = "http://0.0.0.0:5185"
            })
            .Build();
        var rCfgBad = NetworkBindingGuard.ValidateAndResolve(["--urls", "http://localhost:5180"], emptyEnv, unsafeCfg);
        Assert(!rCfgBad.IsValid, "Unsicherer Kestrel:Endpoints Eintrag wird auch neben gültigem --urls abgelehnt");
    }

    /// <summary>Prüft die optionale Reverse-DNS-Auflösung (aktiviert, deaktiviert, Cache-Treffer, Cache-Miss, Neustart-Persistenz, Nebenläufigkeit).</summary>
    private static void TestDnsCacheOptionalReverseDns()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            // 1. Standardwert ist aktiviert (erhält bisheriges Verhalten)
            Assert(settings.EnableReverseDns, "Standardwert für EnableReverseDns muss true sein");

            // 2. Einstellung nach Neustart dauerhaft gespeichert (false -> neuer SettingsService)
            settings.UpdatePreferences(null, null, enableReverseDns: false);
            Assert(!settings.EnableReverseDns, "EnableReverseDns nach Umschalten false");
            var reloadedSettings = new SettingsService(db);
            reloadedSettings.LoadFromDatabase();
            Assert(!reloadedSettings.EnableReverseDns, "EnableReverseDns=false überlebt Neustart");

            // 3. Vorhandener SQLite- & ETW-Cache bleibt auch bei deaktiviertem Reverse-DNS voll nutzbar (Cache-Treffer)
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            db.UpsertDnsCacheBatch([("198.51.100.10", "cached-db.example.com", now)]);

            int ptrLookupCalls = 0;
            var resolvedEvents = new System.Collections.Concurrent.ConcurrentBag<(string Ip, string Host)>();

            using var dns = new DnsCacheService(
                db,
                reloadedSettings,
                NullLogger<DnsCacheService>.Instance,
                reverseLookupOverride: async (ip, ct) =>
                {
                    Interlocked.Increment(ref ptrLookupCalls);
                    await Task.Delay(15, ct);
                    if (ip.ToString() == "203.0.113.42") return "ptr-resolved.example.com";
                    if (ip.ToString() == "203.0.113.55") return "concurrent.example.com";
                    return null; // Simulierter PTR-Miss
                },
                preloadOsCache: false);
            dns.HostResolved += (ip, host) => resolvedEvents.Add((ip, host));

            using var cts = new CancellationTokenSource();
            dns.StartAsync(cts.Token).GetAwaiter().GetResult();
            // Kurz warten bis LoadPersistentDnsCache gelaufen ist
            for (int i = 0; i < 40 && dns.ResolveHost(IPAddress.Parse("198.51.100.10")) != "cached-db.example.com"; i++)
            {
                Thread.Sleep(25);
            }

            AssertEqual("cached-db.example.com", dns.ResolveHost(IPAddress.Parse("198.51.100.10")), "SQLite-Cache-Treffer auch bei deaktiviertem Reverse-DNS");

            // ETW-Event bleibt bei deaktiviertem Reverse-DNS ebenfalls aktiv
            dns.RecordDnsEvent("etw-passive.example.com", "198.51.100.20");
            AssertEqual("etw-passive.example.com", dns.ResolveHost(IPAddress.Parse("198.51.100.20")), "ETW-DNS-Treffer bei deaktiviertem Reverse-DNS");

            // 4. Reverse-DNS deaktiviert + Cache-Miss (inkl. gleichzeitiger Anfragen) -> 0 PTR-Aufrufe!
            Parallel.For(0, 16, _ =>
            {
                var h = dns.ResolveHost(IPAddress.Parse("203.0.113.42"));
                if (h != "203.0.113.42") throw new InvalidOperationException($"Erwartete rohe IP bei deaktiviertem PTR, erhalten: {h}");
            });
            Thread.Sleep(100);
            AssertEqual(0, Volatile.Read(ref ptrLookupCalls), "Bei deaktiviertem Reverse-DNS dürfen keinerlei PTR-Anfragen ausgelöst werden");

            // 5. Reverse-DNS aktivieren -> Cache-Miss löst genau einen PTR-Lookup aus und aktualisiert Cache + Event
            reloadedSettings.UpdatePreferences(null, null, enableReverseDns: true);
            var initialMiss = dns.ResolveHost(IPAddress.Parse("203.0.113.42"));
            AssertEqual("203.0.113.42", initialMiss, "Erster Cache-Miss liefert sofort IP zurück");

            for (int i = 0; i < 60 && dns.ResolveHost(IPAddress.Parse("203.0.113.42")) != "ptr-resolved.example.com"; i++)
            {
                Thread.Sleep(25);
            }
            AssertEqual("ptr-resolved.example.com", dns.ResolveHost(IPAddress.Parse("203.0.113.42")), "PTR-Ergebnis im RAM-Cache verfügbar");
            Assert(resolvedEvents.Any(e => e.Ip == "203.0.113.42" && e.Host == "ptr-resolved.example.com"), "HostResolved-Event für PTR ausgelöst");

            // 6. PTR-Cache-Miss (keine PTR-Antwort) -> bleibt IP und flutet keine wiederholten Lookups
            int callsBeforeMiss = Volatile.Read(ref ptrLookupCalls);
            AssertEqual("203.0.113.99", dns.ResolveHost(IPAddress.Parse("203.0.113.99")), "Unbekannte IP ohne PTR liefert IP");
            for (int i = 0; i < 40 && Volatile.Read(ref ptrLookupCalls) == callsBeforeMiss; i++) Thread.Sleep(25);
            Thread.Sleep(60);
            AssertEqual(callsBeforeMiss + 1, Volatile.Read(ref ptrLookupCalls), "Genau ein PTR-Versuch bei negativem Ergebnis");
            AssertEqual("203.0.113.99", dns.ResolveHost(IPAddress.Parse("203.0.113.99")), "Negativ-Cache verhindert Wiederholungs-Lookup");
            Thread.Sleep(60);
            AssertEqual(callsBeforeMiss + 1, Volatile.Read(ref ptrLookupCalls), "Kein zweiter PTR-Versuch während Negativ-TTL");

            // 7. Gleichzeitige DNS-Anfragen auf dieselbe neue IP -> _inFlight dedupliziert auf genau 1 PTR-Abfrage
            int callsBeforeParallel = Volatile.Read(ref ptrLookupCalls);
            var parallelIp = IPAddress.Parse("203.0.113.55");
            Parallel.For(0, 32, _ => { dns.ResolveHost(parallelIp); });
            for (int i = 0; i < 60 && dns.ResolveHost(parallelIp) != "concurrent.example.com"; i++)
            {
                Thread.Sleep(25);
            }
            AssertEqual("concurrent.example.com", dns.ResolveHost(parallelIp), "Parallele Anfrage korrekt aufgelöst");
            AssertEqual(callsBeforeParallel + 1, Volatile.Read(ref ptrLookupCalls), "32 gleichzeitige Anfragen dedupliziert auf genau 1 PTR-Abfrage");

            cts.Cancel();
            dns.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        finally { CleanupDir(dir); }
    }

    /// <summary>Stellt sicher, dass UiContract.Version (Backend), index.html (data-ui-version &amp; ?v=) und app.js (JS_UI_VERSION) synchron sind.</summary>
    private static void TestUiContractVersionSync()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TrafficTrace.csproj")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert(repoRoot is not null, "Projekt-Wurzelverzeichnis gefunden");

        int v = UiContract.Version;
        Assert(v >= 11, "UiContract.Version wurde für v1.1.0 auf mindestens 11 erhöht");

        var indexHtml = File.ReadAllText(Path.Combine(repoRoot!, "wwwroot", "index.html"));
        var appJs = File.ReadAllText(Path.Combine(repoRoot!, "wwwroot", "js", "app.js"));

        Assert(indexHtml.Contains($"data-ui-version=\"{v}\"", StringComparison.Ordinal), $"index.html enthält data-ui-version=\"{v}\"");
        Assert(indexHtml.Contains($"/css/styles.css?v={v}", StringComparison.Ordinal), $"index.html enthält styles.css?v={v}");
        Assert(indexHtml.Contains($"/js/app.js?v={v}", StringComparison.Ordinal), $"index.html enthält app.js?v={v}");
        Assert(indexHtml.Contains("id=\"set-reverse-dns\"", StringComparison.Ordinal), "index.html enthält Reverse-DNS-Toggle");
        Assert(appJs.Contains($"const JS_UI_VERSION = {v};", StringComparison.Ordinal), $"app.js enthält JS_UI_VERSION = {v}");
    }

    /// <summary>Prüft anhand von EXPLAIN QUERY PLAN die Redundanz der 4 Alt-Indizes ohne COLLATE NOCASE sowie deren Migration in Initialize().</summary>
    private static void TestDatabaseLegacyIndexCleanupAndQueryPlan()
    {
        var (dir, db, _) = CreateTempDatabase();
        try
        {
            var dbPath = Path.Combine(dir, "test.db");
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();

            // 4 historische Alt-Indizes ohne COLLATE NOCASE simulieren
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                using var createLegacy = c.CreateCommand();
                createLegacy.CommandText = """
                    CREATE INDEX IF NOT EXISTS idx_traffic_minute_app  ON traffic_minute (app_name, ts_minute);
                    CREATE INDEX IF NOT EXISTS idx_traffic_minute_host ON traffic_minute (host, ts_minute);
                    CREATE INDEX IF NOT EXISTS idx_traffic_hour_app    ON traffic_hour (app_name, ts_hour);
                    CREATE INDEX IF NOT EXISTS idx_traffic_hour_host   ON traffic_hour (host, ts_hour);
                    """;
                createLegacy.ExecuteNonQuery();

                string GetPlan(string sql)
                {
                    using var q = c.CreateCommand();
                    q.CommandText = "EXPLAIN QUERY PLAN " + sql;
                    var details = new List<string>();
                    using var r = q.ExecuteReader();
                    while (r.Read()) details.Add(r.GetString(3));
                    return string.Join(" | ", details);
                }

                // Repräsentative NOCASE-Abfragen müssen ausschließlich *_nc-Indizes statt der alten BINARY-Indizes wählen
                var planAppPath = GetPlan("SELECT app_path FROM traffic_minute WHERE app_name = 'Chrome' COLLATE NOCASE AND app_path <> '' ORDER BY ts_minute DESC LIMIT 1;");
                var planHostMin = GetPlan("SELECT MIN(ts_minute), MAX(ts_minute) FROM traffic_minute WHERE host = 'github.com' COLLATE NOCASE;");
                var planHostHour = GetPlan("SELECT MIN(ts_hour), MAX(ts_hour) FROM traffic_hour WHERE host = 'github.com' COLLATE NOCASE;");

                Assert(planAppPath.Contains("idx_traffic_minute_app_nc", StringComparison.OrdinalIgnoreCase), $"GetAppPath nutzt idx_traffic_minute_app_nc (Plan: {planAppPath})");
                Assert(planHostMin.Contains("idx_traffic_minute_host_nc", StringComparison.OrdinalIgnoreCase), $"HostDetails(min) nutzt idx_traffic_minute_host_nc (Plan: {planHostMin})");
                Assert(planHostHour.Contains("idx_traffic_hour_host_nc", StringComparison.OrdinalIgnoreCase), $"HostDetails(hour) nutzt idx_traffic_hour_host_nc (Plan: {planHostHour})");
            }

            // Initialize() muss alle 4 redundanten Alt-Indizes sauber entfernen und alle 4 *_nc-Indizes erhalten
            db.Initialize();

            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                using var idxCmd = c.CreateCommand();
                idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index';";
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var r = idxCmd.ExecuteReader();
                while (r.Read()) names.Add(r.GetString(0));

                foreach (var legacy in new[] { "idx_traffic_minute_app", "idx_traffic_minute_host", "idx_traffic_hour_app", "idx_traffic_hour_host" })
                {
                    Assert(!names.Contains(legacy), $"Redundanter Alt-Index '{legacy}' muss entfernt sein");
                }
                foreach (var current in new[] { "idx_traffic_minute_app_nc", "idx_traffic_minute_host_nc", "idx_traffic_hour_app_nc", "idx_traffic_hour_host_nc" })
                {
                    Assert(names.Contains(current), $"Aktiver NOCASE-Index '{current}' muss erhalten bleiben");
                }
            }
        }
        finally { CleanupDir(dir); }
    }

    private sealed class CountingOversizedStream(byte[] headerPrefix, long totalSize) : Stream
    {
        private long _pos;
        public long BytesReadTotal { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalSize;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= totalSize) return 0;
            int toRead = (int)Math.Min(count, totalSize - _pos);
            for (int i = 0; i < toRead; i++)
            {
                buffer[offset + i] = _pos + i < headerPrefix.Length ? headerPrefix[_pos + i] : (byte)0x41;
            }
            _pos += toRead;
            BytesReadTotal += toRead;
            return toRead;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Prüft das direkte Staging-File-Streaming beim Restore inkl. inkrementellem Größenlimit, .pre_restore.bak und Temp-Bereinigung.</summary>
    private static void TestDatabaseStreamingRestore()
    {
        var (dir, db, settings) = CreateTempDatabase();
        try
        {
            long nowMin = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) * 60;
            db.UpsertMinuteBatch([new TrafficWriteRow(nowMin - 60, "VS Code", @"C:\code.exe", "github.com", 9000, 1000, false)]);
            settings.SetHostAlias("github.com", "GitHub");

            var backupBytes = db.CreateConsistentBackupBytes();

            // 1. Inkrementelles Größenlimit testen: Stream mit 1 MB bei Limit 8 KB muss früh abbrechen
            var beforeTempCount = Directory.GetFiles(Path.GetTempPath(), "traffictrace_restore_*.db*").Length;
            using (var bigStream = new CountingOversizedStream("SQLite format 3\0"u8.ToArray(), 1024 * 1024))
            {
                var (tooBigOk, tooBigMsg) = db.RestoreFromBackupStreamAsync(bigStream, maxBytes: 8 * 1024).GetAwaiter().GetResult();
                Assert(!tooBigOk, "Übergroßer Stream muss abgelehnt werden");
                Assert(tooBigMsg.Contains("250 MB", StringComparison.OrdinalIgnoreCase), "Fehlermeldung zum Limit vorhanden");
                Assert(bigStream.BytesReadTotal < 128 * 1024, $"Stream wurde frühzeitig gestoppt (gelesen: {bigStream.BytesReadTotal} Bytes)");
            }

            // 2. Ungültiger Nicht-SQLite-Header wird schon beim ersten Chunk abgelehnt
            using (var badStream = new MemoryStream(new byte[4096]))
            {
                var (badOk, _) = db.RestoreFromBackupStreamAsync(badStream, maxBytes: 1024 * 1024).GetAwaiter().GetResult();
                Assert(!badOk, "Ungültiger Header im Stream muss abgelehnt werden");
            }

            // Live-Datenbank nach beiden Ablehnungen weiterhin unbeschädigt
            AssertEqual(1L, db.GetTotalMinuteRows(), "Live-DB nach abgelehnten Streams unbeschädigt");

            // 3. Erfolgreicher Streaming-Restore-Roundtrip + .pre_restore.bak-Sicherung
            db.DeleteTraffic(null, null, null, null, deleteAll: true);
            settings.RemoveHostAlias("github.com");
            AssertEqual(0L, db.GetTotalMinuteRows(), "Live-DB vor Streaming-Restore geleert");

            using (var validStream = new MemoryStream(backupBytes, writable: false))
            {
                var (ok, msg) = db.RestoreFromBackupStreamAsync(validStream).GetAwaiter().GetResult();
                Assert(ok, $"Streaming-Restore fehlgeschlagen: {msg}");
            }

            settings.LoadFromDatabase();
            AssertEqual(1L, db.GetTotalMinuteRows(), "Traffic-Zeile per Streaming-Restore wiederhergestellt");
            AssertEqual("GitHub", settings.GetHostAlias("github.com") ?? string.Empty, "Host-Alias per Streaming-Restore wiederhergestellt");
            Assert(File.Exists(Path.Combine(dir, "test.db.pre_restore.bak")), ".pre_restore.bak-Sicherung wurde angelegt");

            var afterTempCount = Directory.GetFiles(Path.GetTempPath(), "traffictrace_restore_*.db*").Length;
            AssertEqual(beforeTempCount, afterTempCount, "Keine verwaisten traffictrace_restore_*.db Temp-Dateien zurückgelassen");
        }
        finally { CleanupDir(dir); }
    }
}
