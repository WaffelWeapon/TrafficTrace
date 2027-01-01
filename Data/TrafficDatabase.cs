using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TrafficTrace.Models;
using TrafficTrace.Services;

namespace TrafficTrace.Data;

/// <summary>
/// Zentrale SQLite-Datenbankschicht im WAL-Modus (aufgeteilt in 4 partial-Module:
/// Kern/Schema/Writes, Wartung/Backup, Abfragen/Caches und Erweiterte Analysen).
/// Synchronisiert schreibende Zugriffe über _writeLock und invalidiert RAM-Scan-Caches per _writeVersion.
/// </summary>
public sealed partial class TrafficDatabase
{
    private readonly record struct SummaryScanCacheKey(long WriteVersion, long FromMin, long FromHour, long ToMin);
    private sealed record CachedSummaryPair(string App, string Host, long In, long Out, string Path, bool IsLocal);
    private sealed record SummaryScanCacheEntry(
        SummaryScanCacheKey Key,
        CachedSummaryPair[] Pairs,
        Dictionary<string, (string Path, long FirstSeen, long LastSeen)> AppMeta);

    private sealed record SparklineCacheEntry(
        SummaryScanCacheKey Key,
        long SparkFrom,
        long SparkSpan,
        Dictionary<string, (long[] ExternalSlots, long[] LocalSlots)> ByApp);

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly object _writeLock = new();
    private readonly object _summaryCacheLock = new();
    private readonly List<SummaryScanCacheEntry> _summaryCache = new(4);
    private readonly object _sparklineCacheLock = new();
    private readonly List<SparklineCacheEntry> _sparklineCache = new(2);
    private readonly object _budgetCacheLock = new();
    private long _budgetCacheVersion = -1;
    private string _budgetCachePeriodKey = string.Empty;
    private long _budgetCacheSqliteExternalBytes;
    private long _writeVersion = 1;
    private readonly ILogger<TrafficDatabase> _logger;
    private readonly ConcurrentDictionary<string, byte> _knownApps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Wird ausgelöst, sobald erstmals Netzwerkverkehr für eine bisher unbekannte Anwendung persistiert wird.</summary>
    public event Action<string, string>? NewAppDiscovered;

    public TrafficDatabase(AppConfig config, ILogger<TrafficDatabase> logger)
    {
        _logger = logger;
        _databasePath = config.DatabasePath;

        var dir = Path.GetDirectoryName(config.DatabasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        };
        _connectionString = builder.ToString();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -20000;
            PRAGMA mmap_size = 67108864;
            """;
        pragma.ExecuteNonQuery();
        return conn;
    }

    /// <summary>
    /// Initialisiert das SQLite-Schema (WAL-Modus, 64 MB mmap, Tabellen, Indizes) und führt fehlende
    /// Schema-Migrationen für ältere Datenbankstände automatisch aus.
    /// </summary>
    public void Initialize()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS traffic_minute (
                    ts_minute INTEGER NOT NULL,
                    app_name  TEXT NOT NULL,
                    app_path  TEXT NOT NULL DEFAULT '',
                    host      TEXT NOT NULL,
                    bytes_in  INTEGER NOT NULL DEFAULT 0,
                    bytes_out INTEGER NOT NULL DEFAULT 0,
                    is_local  INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (ts_minute, app_name, host)
                );

                CREATE INDEX IF NOT EXISTS idx_traffic_minute_app_nc
                    ON traffic_minute (app_name COLLATE NOCASE, ts_minute);

                CREATE INDEX IF NOT EXISTS idx_traffic_minute_host_nc
                    ON traffic_minute (host COLLATE NOCASE, ts_minute);

                CREATE TABLE IF NOT EXISTS traffic_hour (
                    ts_hour   INTEGER NOT NULL,
                    app_name  TEXT NOT NULL,
                    app_path  TEXT NOT NULL DEFAULT '',
                    host      TEXT NOT NULL,
                    bytes_in  INTEGER NOT NULL DEFAULT 0,
                    bytes_out INTEGER NOT NULL DEFAULT 0,
                    is_local  INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (ts_hour, app_name, host)
                );

                CREATE INDEX IF NOT EXISTS idx_traffic_hour_app_nc
                    ON traffic_hour (app_name COLLATE NOCASE, ts_hour);

                CREATE INDEX IF NOT EXISTS idx_traffic_hour_host_nc
                    ON traffic_hour (host COLLATE NOCASE, ts_hour);

                -- Redundante Alt-Indizes ohne COLLATE NOCASE aus älteren Ständen automatisch bereinigen
                DROP INDEX IF EXISTS idx_traffic_minute_app;
                DROP INDEX IF EXISTS idx_traffic_minute_host;
                DROP INDEX IF EXISTS idx_traffic_hour_app;
                DROP INDEX IF EXISTS idx_traffic_hour_host;

                CREATE TABLE IF NOT EXISTS app_metadata (
                    app_name      TEXT PRIMARY KEY COLLATE NOCASE,
                    app_path      TEXT NOT NULL DEFAULT '',
                    friendly_name TEXT NOT NULL DEFAULT '',
                    first_seen    INTEGER NOT NULL DEFAULT 0,
                    last_seen     INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS dns_cache (
                    ip         TEXT PRIMARY KEY,
                    host       TEXT NOT NULL,
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ignored_rules (
                    kind       TEXT NOT NULL,
                    pattern    TEXT NOT NULL COLLATE NOCASE,
                    created_at INTEGER NOT NULL,
                    PRIMARY KEY (kind, pattern)
                );

                CREATE TABLE IF NOT EXISTS host_aliases (
                    host       TEXT PRIMARY KEY COLLATE NOCASE,
                    alias      TEXT NOT NULL,
                    updated_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS idle_sessions (
                    id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    start_ts  INTEGER NOT NULL,
                    end_ts    INTEGER NOT NULL,
                    bytes_in  INTEGER NOT NULL DEFAULT 0,
                    bytes_out INTEGER NOT NULL DEFAULT 0,
                    top_app   TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS idx_idle_sessions_end
                    ON idle_sessions (end_ts DESC);
                """;
            cmd.ExecuteNonQuery();

            EnsureAppMetadataFirstSeenColumn(conn);
            EnsureIsLocalColumnAndBackfill(conn, "traffic_minute");
            EnsureIsLocalColumnAndBackfill(conn, "traffic_hour");

            using var appsCmd = conn.CreateCommand();
            appsCmd.CommandText = "SELECT app_name FROM app_metadata;";
            using var r = appsCmd.ExecuteReader();
            while (r.Read())
            {
                _knownApps[r.GetString(0)] = 0;
            }
        }

        CompactOldData();
    }

    private static bool TableHasColumn(SqliteConnection conn, string tableName, string columnName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureAppMetadataFirstSeenColumn(SqliteConnection conn)
    {
        if (TableHasColumn(conn, "app_metadata", "first_seen")) return;

        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = """
            ALTER TABLE app_metadata ADD COLUMN first_seen INTEGER NOT NULL DEFAULT 0;
            UPDATE app_metadata SET first_seen = last_seen WHERE first_seen = 0;
            """;
        alterCmd.ExecuteNonQuery();
    }

    private void EnsureIsLocalColumnAndBackfill(SqliteConnection conn, string tableName)
    {
        if (TableHasColumn(conn, tableName, "is_local")) return;

        using (var alterCmd = conn.CreateCommand())
        {
            alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN is_local INTEGER NOT NULL DEFAULT 0;";
            alterCmd.ExecuteNonQuery();
        }

        // Bestehende Zeilen rückwirkend anhand eindeutiger Hostnamen als lokal klassifizieren
        var localHosts = new List<string>();
        using (var distinctCmd = conn.CreateCommand())
        {
            distinctCmd.CommandText = $"SELECT DISTINCT host FROM {tableName};";
            using var r = distinctCmd.ExecuteReader();
            while (r.Read())
            {
                var h = r.GetString(0);
                if (IpClassifier.IsLocalHostNameOrIp(h))
                {
                    localHosts.Add(h);
                }
            }
        }

        if (localHosts.Count > 0)
        {
            using var tx = conn.BeginTransaction();
            using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = $"UPDATE {tableName} SET is_local = 1 WHERE host = $h;";
            var pHost = updCmd.Parameters.Add("$h", SqliteType.Text);
            int updatedRows = 0;
            foreach (var h in localHosts)
            {
                pHost.Value = h;
                updatedRows += updCmd.ExecuteNonQuery();
            }
            tx.Commit();
            _logger.LogInformation("Migration {Table}.is_local: {Hosts} lokale Hosts ({Rows} Zeilen) rückwirkend markiert.", tableName, localHosts.Count, updatedRows);
        }
    }

    /// <summary>Prüft, ob in traffic_minute bereits mindestens ein lokaler LAN-Eintrag vorhanden ist.</summary>
    public bool HasAnyLocalTraffic()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM traffic_minute WHERE is_local = 1 LIMIT 1);";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) != 0;
    }

    /// <summary>
    /// Schreibt einen Batch aggregierter Minuten-Buckets transaktional per UPSERT in traffic_minute
    /// und aktualisiert app_metadata sowie den _writeVersion-Zähler.
    /// </summary>
    public int UpsertMinuteBatch(IReadOnlyList<TrafficWriteRow> rows, bool notifyNewApps = false)
    {
        if (rows.Count == 0) return 0;

        List<(string AppName, string AppPath)>? newlyDiscovered = null;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO traffic_minute (ts_minute, app_name, app_path, host, bytes_in, bytes_out, is_local)
                VALUES ($ts, $app, $path, $host, $in, $out, $local)
                ON CONFLICT(ts_minute, app_name, host) DO UPDATE SET
                    bytes_in  = traffic_minute.bytes_in  + excluded.bytes_in,
                    bytes_out = traffic_minute.bytes_out + excluded.bytes_out,
                    is_local  = MAX(traffic_minute.is_local, excluded.is_local),
                    app_path  = CASE WHEN excluded.app_path <> '' THEN excluded.app_path ELSE traffic_minute.app_path END;
                """;

            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);
            var pApp = cmd.Parameters.Add("$app", SqliteType.Text);
            var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
            var pHost = cmd.Parameters.Add("$host", SqliteType.Text);
            var pIn = cmd.Parameters.Add("$in", SqliteType.Integer);
            var pOut = cmd.Parameters.Add("$out", SqliteType.Integer);
            var pLocal = cmd.Parameters.Add("$local", SqliteType.Integer);

            var appStats = new Dictionary<string, (string Path, long FirstSeen, long LastSeen)>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                if (row.BytesIn <= 0 && row.BytesOut <= 0) continue;

                bool rowLocal = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);

                pTs.Value = row.TsMinute;
                pApp.Value = row.AppName;
                pPath.Value = row.AppPath ?? string.Empty;
                pHost.Value = row.Host;
                pIn.Value = row.BytesIn;
                pOut.Value = row.BytesOut;
                pLocal.Value = rowLocal ? 1 : 0;
                cmd.ExecuteNonQuery();

                if (!appStats.TryGetValue(row.AppName, out var existing))
                {
                    appStats[row.AppName] = (row.AppPath ?? string.Empty, row.TsMinute, row.TsMinute);
                }
                else
                {
                    var chosenPath = !string.IsNullOrEmpty(row.AppPath) ? row.AppPath : existing.Path;
                    appStats[row.AppName] = (
                        chosenPath,
                        Math.Min(existing.FirstSeen, row.TsMinute),
                        Math.Max(existing.LastSeen, row.TsMinute));
                }
            }

            if (appStats.Count > 0)
            {
                using var metaCmd = conn.CreateCommand();
                metaCmd.Transaction = tx;
                metaCmd.CommandText = """
                    INSERT INTO app_metadata (app_name, app_path, friendly_name, first_seen, last_seen)
                    VALUES ($app, $path, $friendly, $first, $last)
                    ON CONFLICT(app_name) DO UPDATE SET
                        app_path   = CASE WHEN excluded.app_path <> '' THEN excluded.app_path ELSE app_metadata.app_path END,
                        first_seen = CASE
                            WHEN app_metadata.first_seen <= 0 THEN excluded.first_seen
                            ELSE MIN(app_metadata.first_seen, excluded.first_seen)
                        END,
                        last_seen  = MAX(app_metadata.last_seen, excluded.last_seen);
                    """;
                var mApp = metaCmd.Parameters.Add("$app", SqliteType.Text);
                var mPath = metaCmd.Parameters.Add("$path", SqliteType.Text);
                var mFriendly = metaCmd.Parameters.Add("$friendly", SqliteType.Text);
                var mFirst = metaCmd.Parameters.Add("$first", SqliteType.Integer);
                var mLast = metaCmd.Parameters.Add("$last", SqliteType.Integer);

                foreach (var kv in appStats)
                {
                    mApp.Value = kv.Key;
                    mPath.Value = kv.Value.Path;
                    mFriendly.Value = kv.Key;
                    mFirst.Value = kv.Value.FirstSeen;
                    mLast.Value = kv.Value.LastSeen;
                    metaCmd.ExecuteNonQuery();

                    if (_knownApps.TryAdd(kv.Key, 0) && notifyNewApps)
                    {
                        newlyDiscovered ??= [];
                        newlyDiscovered.Add((kv.Key, kv.Value.Path));
                    }
                }
            }

            tx.Commit();
            Interlocked.Increment(ref _writeVersion);
        }

        if (newlyDiscovered is not null)
        {
            foreach (var (appName, appPath) in newlyDiscovered)
            {
                try { NewAppDiscovered?.Invoke(appName, appPath); } catch { }
            }
        }

        return rows.Count;
    }

    // =========================================================
    // Persistenter DNS-Cache (dns_cache)
    // =========================================================

    /// <summary>Lädt gespeicherte IP→Hostname-Zuordnungen der letzten <paramref name="maxAgeDays"/> Tage.</summary>
    public IReadOnlyList<(string Ip, string Host, long UpdatedAt)> LoadDnsCache(int maxAgeDays = 14, int limit = 15000)
    {
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (maxAgeDays * 86400L);
        var list = new List<(string, string, long)>();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ip, host, updated_at
            FROM dns_cache
            WHERE updated_at >= $cutoff
            ORDER BY updated_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.Parameters.AddWithValue("$limit", limit);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        }
        return list;
    }

    /// <summary>Speichert frisch aufgelöste IP→Hostname-Einträge gebündelt in der Tabelle dns_cache.</summary>
    public void UpsertDnsCacheBatch(IReadOnlyList<(string Ip, string Host, long UpdatedAt)> entries)
    {
        if (entries.Count == 0) return;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO dns_cache (ip, host, updated_at)
                VALUES ($ip, $host, $ts)
                ON CONFLICT(ip) DO UPDATE SET
                    host       = excluded.host,
                    updated_at = MAX(dns_cache.updated_at, excluded.updated_at);
                """;
            var pIp = cmd.Parameters.Add("$ip", SqliteType.Text);
            var pHost = cmd.Parameters.Add("$host", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);

            foreach (var (ip, host, ts) in entries)
            {
                pIp.Value = ip;
                pHost.Value = host;
                pTs.Value = ts;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    // =========================================================
    // Benutzereinstellungen und Ignorierregeln
    // =========================================================

    /// <summary>Lädt alle Key-Value-Einstellungen aus app_settings.</summary>
    public Dictionary<string, string> LoadSettings()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM app_settings;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    /// <summary>Speichert eine einzelne Einstellung atomar in app_settings.</summary>
    public void SaveSetting(string key, string value)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_settings (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Lädt alle gespeicherten Ignorierregeln (Apps und Hosts).</summary>
    public IReadOnlyList<IgnoredRuleDto> LoadIgnoredRules()
    {
        var list = new List<IgnoredRuleDto>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind, pattern FROM ignored_rules ORDER BY kind, pattern COLLATE NOCASE;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new IgnoredRuleDto(r.GetString(0), r.GetString(1)));
        return list;
    }

    /// <summary>Fügt eine neue Ignorierregel dauerhaft in ignored_rules ein.</summary>
    public void AddIgnoredRule(string kind, string pattern)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ignored_rules (kind, pattern, created_at)
                VALUES ($kind, $pattern, $ts)
                ON CONFLICT(kind, pattern) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$pattern", pattern);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Entfernt eine Ignorierregel aus ignored_rules.</summary>
    public void RemoveIgnoredRule(string kind, string pattern)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM ignored_rules WHERE kind = $kind AND pattern = $pattern COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$pattern", pattern);
            cmd.ExecuteNonQuery();
        }
    }

    // =========================================================
    // Host-Aliase (benutzerdefinierte Geräte- und Domainnamen)
    // =========================================================

    /// <summary>Lädt alle gespeicherten benutzerdefinierten Host-Aliase.</summary>
    public IReadOnlyList<HostAliasDto> LoadHostAliases()
    {
        var list = new List<HostAliasDto>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT host, alias FROM host_aliases ORDER BY alias COLLATE NOCASE, host COLLATE NOCASE;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new HostAliasDto(r.GetString(0), r.GetString(1)));
        }
        return list;
    }

    /// <summary>Speichert oder aktualisiert einen benutzerdefinierten Alias für einen Host.</summary>
    public void SetHostAlias(string host, string alias)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO host_aliases (host, alias, updated_at)
                VALUES ($host, $alias, $ts)
                ON CONFLICT(host) DO UPDATE SET
                    alias      = excluded.alias,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$host", host);
            cmd.Parameters.AddWithValue("$alias", alias);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Löscht den benutzerdefinierten Alias eines Hosts.</summary>
    public void RemoveHostAlias(string host)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM host_aliases WHERE host = $host COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$host", host);
            cmd.ExecuteNonQuery();
        }
    }


    private static string EscapeSqlLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static long LocalDateToUnix(DateTime localDate)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(localDate);
        return new DateTimeOffset(localDate, offset).ToUnixTimeSeconds();
    }

    private static string? ResolveDirectAlias(string host, IReadOnlyDictionary<string, string>? hostAliases)
    {
        if (hostAliases is null || hostAliases.Count == 0) return null;
        return hostAliases.TryGetValue(host, out var alias) ? alias : null;
    }

    private static string? ResolveHostAlias(
        string displayHost,
        Dictionary<string, (long In, long Out, bool IsLocal)>? subhosts,
        IReadOnlyDictionary<string, string>? hostAliases)
    {
        if (hostAliases is null || hostAliases.Count == 0) return null;
        if (hostAliases.TryGetValue(displayHost, out var direct)) return direct;
        if (subhosts is { Count: 1 })
        {
            foreach (var key in subhosts.Keys)
            {
                if (hostAliases.TryGetValue(key, out var subAlias)) return subAlias;
            }
        }
        return null;
    }

    private static bool HasAliasSearchMatch(string? searchRaw, IReadOnlyDictionary<string, string>? hostAliases)
    {
        if (searchRaw is null || hostAliases is null || hostAliases.Count == 0) return false;
        foreach (var kv in hostAliases)
        {
            if (kv.Value.Contains(searchRaw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool MatchesSearchWithAliases(
        string appName,
        string rawHost,
        string? searchRaw,
        IReadOnlyDictionary<string, string>? hostAliases)
    {
        if (searchRaw is null) return true;
        if (appName.Contains(searchRaw, StringComparison.OrdinalIgnoreCase)) return true;
        if (rawHost.Contains(searchRaw, StringComparison.OrdinalIgnoreCase)) return true;

        if (hostAliases is { Count: > 0 })
        {
            if (hostAliases.TryGetValue(rawHost, out var a1) && a1.Contains(searchRaw, StringComparison.OrdinalIgnoreCase))
                return true;

            var baseDomain = DomainGroupingHelper.GetBaseDomain(rawHost);
            if (!baseDomain.Equals(rawHost, StringComparison.OrdinalIgnoreCase)
                && hostAliases.TryGetValue(baseDomain, out var a2)
                && a2.Contains(searchRaw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesFilters(
        string appName,
        string host,
        string? appFilter,
        string? hostFilter,
        string? searchRaw,
        bool groupDomains,
        IReadOnlyDictionary<string, string>? hostAliases = null)
    {
        if (appFilter is not null && !appName.Equals(appFilter, StringComparison.OrdinalIgnoreCase)) return false;
        if (!DomainGroupingHelper.MatchesHostFilter(host, hostFilter, groupDomains)) return false;
        if (!MatchesSearchWithAliases(appName, host, searchRaw, hostAliases)) return false;
        return true;
    }

    private static void AddCommonParams(
        SqliteCommand cmd,
        long fromMin,
        long fromHour,
        long to,
        string? app,
        string? host,
        string? hostDotSuffix,
        string? searchPattern,
        int scopeInt)
    {
        cmd.Parameters.AddWithValue("$fromMin", fromMin);
        cmd.Parameters.AddWithValue("$fromHour", fromHour);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$app", (object?)app ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$host", (object?)host ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$search", (object?)searchPattern ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$scope", scopeInt);
    }

    private static long GetFileLengthSafe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }
}
