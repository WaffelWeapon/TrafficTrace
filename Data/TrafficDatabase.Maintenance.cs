using System.Buffers;
using Microsoft.Data.Sqlite;
using TrafficTrace.Models;
using TrafficTrace.Services;

namespace TrafficTrace.Data;

/// <summary>
/// Wartungs-, Lösch-, Verdichtungs- sowie Online-Backup-/Restore-Operationen für <see cref="TrafficDatabase"/>.
/// </summary>
public sealed partial class TrafficDatabase
{
    // =========================================================
    // Löschen, 30-Tage-Verdichtung, WAL-Checkpoint und VACUUM
    // =========================================================

    /// <summary>
    /// Löscht passende Traffic-Einträge aus traffic_minute und traffic_hour (wahlweise alles oder
    /// gefiltert nach App, Host/Basis-Domain, Zeitraum und Scope) und invalidiert den Query-Cache.
    /// </summary>
    public int DeleteTraffic(string? app, string? host, long? from, long? to, bool deleteAll, bool groupDomains = false, string? scope = null)
    {
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var normScope = TrafficScopeHelper.Normalize(scope);
        int scopeInt = normScope == TrafficScopeHelper.External ? 0 : (normScope == TrafficScopeHelper.Local ? 1 : -1);

        if (!deleteAll && appFilter is null && hostFilter is null && !from.HasValue && !to.HasValue && scopeInt == -1)
        {
            return 0;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            int deleted = 0;

            if (deleteAll)
            {
                using var c1 = conn.CreateCommand();
                c1.Transaction = tx;
                c1.CommandText = "DELETE FROM traffic_minute;";
                deleted += c1.ExecuteNonQuery();

                using var c2 = conn.CreateCommand();
                c2.Transaction = tx;
                c2.CommandText = "DELETE FROM traffic_hour;";
                deleted += c2.ExecuteNonQuery();

                using var c3 = conn.CreateCommand();
                c3.Transaction = tx;
                c3.CommandText = "DELETE FROM app_metadata;";
                c3.ExecuteNonQuery();

                _knownApps.Clear();
            }
            else
            {
                long? fromMin = from.HasValue ? Math.Max(0, from.Value - (from.Value % 60)) : null;
                long? fromHour = from.HasValue ? Math.Max(0, from.Value - (from.Value % 3600)) : null;

                using (var delMin = conn.CreateCommand())
                {
                    delMin.Transaction = tx;
                    delMin.CommandText = """
                        DELETE FROM traffic_minute
                        WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                          AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                          AND ($from IS NULL OR ts_minute >= $from)
                          AND ($to IS NULL OR ts_minute <= $to)
                          AND ($scope = -1 OR is_local = $scope);
                        """;
                    delMin.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                    delMin.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                    delMin.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                    delMin.Parameters.AddWithValue("$from", (object?)fromMin ?? DBNull.Value);
                    delMin.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
                    delMin.Parameters.AddWithValue("$scope", scopeInt);
                    deleted += delMin.ExecuteNonQuery();
                }

                using (var delHour = conn.CreateCommand())
                {
                    delHour.Transaction = tx;
                    delHour.CommandText = """
                        DELETE FROM traffic_hour
                        WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                          AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                          AND ($from IS NULL OR ts_hour >= $from)
                          AND ($to IS NULL OR ts_hour <= $to)
                          AND ($scope = -1 OR is_local = $scope);
                        """;
                    delHour.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                    delHour.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                    delHour.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                    delHour.Parameters.AddWithValue("$from", (object?)fromHour ?? DBNull.Value);
                    delHour.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
                    delHour.Parameters.AddWithValue("$scope", scopeInt);
                    deleted += delHour.ExecuteNonQuery();
                }

                if (appFilter is not null && hostFilter is null)
                {
                    using var cleanupMeta = conn.CreateCommand();
                    cleanupMeta.Transaction = tx;
                    cleanupMeta.CommandText = """
                        DELETE FROM app_metadata
                        WHERE app_name = $app COLLATE NOCASE
                          AND NOT EXISTS (SELECT 1 FROM traffic_minute WHERE app_name = $app COLLATE NOCASE)
                          AND NOT EXISTS (SELECT 1 FROM traffic_hour WHERE app_name = $app COLLATE NOCASE);
                        """;
                    cleanupMeta.Parameters.AddWithValue("$app", appFilter);
                    if (cleanupMeta.ExecuteNonQuery() > 0) _knownApps.TryRemove(appFilter, out _);
                }
            }

            tx.Commit();
            Interlocked.Increment(ref _writeVersion);
            _logger.LogInformation("Traffic gelöscht: {Deleted} Zeilen (app={App}, host={Host}, scope={Scope}, all={All}).", deleted, appFilter, hostFilter, normScope, deleteAll);
            return deleted;
        }
    }

    /// <summary>
    /// Verdichtet Minuten-Datensätze älter als <paramref name="retentionDays"/> Tage auf volle Stunden
    /// in traffic_hour, damit die SQLite-Datenbank langfristig kompakt und schnell bleibt.
    /// </summary>
    public int CompactOldData(int retentionDays = 30)
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cutoff = nowUnix - (retentionDays * 86400L);
        var cutoffHour = cutoff - (cutoff % 3600);
        var dnsCutoff = nowUnix - (Math.Max(retentionDays, 30) * 86400L);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Abgelaufene DNS-Cache-Einträge bereinigen, damit dns_cache langfristig begrenzt bleibt
            using (var dnsPruneCmd = conn.CreateCommand())
            {
                dnsPruneCmd.Transaction = tx;
                dnsPruneCmd.CommandText = "DELETE FROM dns_cache WHERE updated_at < $dnsCutoff;";
                dnsPruneCmd.Parameters.AddWithValue("$dnsCutoff", dnsCutoff);
                dnsPruneCmd.ExecuteNonQuery();
            }

            using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT COUNT(1) FROM traffic_minute WHERE ts_minute < $cutoff;";
            checkCmd.Parameters.AddWithValue("$cutoff", cutoffHour);
            if (Convert.ToInt64(checkCmd.ExecuteScalar() ?? 0L) == 0)
            {
                tx.Commit();
                return 0;
            }

            // Vor der Verdichtung sicherstellen, dass vorhandene .exe-Pfade alter Minutenzeilen in app_metadata gesichert sind
            using (var metaSyncCmd = conn.CreateCommand())
            {
                metaSyncCmd.Transaction = tx;
                metaSyncCmd.CommandText = """
                    INSERT INTO app_metadata (app_name, app_path, friendly_name, first_seen, last_seen)
                    SELECT
                        app_name,
                        MAX(app_path) AS app_path,
                        app_name AS friendly_name,
                        MIN(ts_minute) AS first_seen,
                        MAX(ts_minute) AS last_seen
                    FROM traffic_minute
                    WHERE ts_minute < $cutoff AND app_path <> ''
                    GROUP BY app_name
                    ON CONFLICT(app_name) DO UPDATE SET
                        app_path   = CASE WHEN app_metadata.app_path = '' THEN excluded.app_path ELSE app_metadata.app_path END,
                        first_seen = CASE
                            WHEN app_metadata.first_seen <= 0 THEN excluded.first_seen
                            ELSE MIN(app_metadata.first_seen, excluded.first_seen)
                        END,
                        last_seen  = MAX(app_metadata.last_seen, excluded.last_seen);
                    """;
                metaSyncCmd.Parameters.AddWithValue("$cutoff", cutoffHour);
                metaSyncCmd.ExecuteNonQuery();
            }

            // app_path wird in traffic_hour bewusst leer ('') gespeichert (Schema bleibt kompatibel; Auflösung über app_metadata)
            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO traffic_hour (ts_hour, app_name, app_path, host, bytes_in, bytes_out, is_local)
                SELECT
                    (ts_minute / 3600) * 3600 AS ts_hour,
                    app_name,
                    '' AS app_path,
                    host,
                    SUM(bytes_in) AS bytes_in,
                    SUM(bytes_out) AS bytes_out,
                    MAX(is_local) AS is_local
                FROM traffic_minute
                WHERE ts_minute < $cutoff
                GROUP BY (ts_minute / 3600) * 3600, app_name, host
                ON CONFLICT(ts_hour, app_name, host) DO UPDATE SET
                    bytes_in  = traffic_hour.bytes_in  + excluded.bytes_in,
                    bytes_out = traffic_hour.bytes_out + excluded.bytes_out,
                    is_local  = MAX(traffic_hour.is_local, excluded.is_local),
                    app_path  = '';
                """;
            insertCmd.Parameters.AddWithValue("$cutoff", cutoffHour);
            insertCmd.ExecuteNonQuery();

            using var deleteCmd = conn.CreateCommand();
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM traffic_minute WHERE ts_minute < $cutoff;";
            deleteCmd.Parameters.AddWithValue("$cutoff", cutoffHour);
            var deleted = deleteCmd.ExecuteNonQuery();

            tx.Commit();
            if (deleted > 0) Interlocked.Increment(ref _writeVersion);
            return deleted;
        }
    }

    /// <summary>Führt einen SQLite-WAL-Checkpoint aus (PASSIVE im Betrieb oder TRUNCATE beim Beenden).</summary>
    public void CheckpointWal(bool truncate)
    {
        lock (_writeLock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = truncate
                    ? "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;"
                    : "PRAGMA wal_checkpoint(PASSIVE);";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WAL-Checkpoint fehlgeschlagen.");
            }
        }
    }

    /// <summary>Liefert Dateigrößen (DB + WAL) sowie Zeilenanzahlen aller Haupttabellen.</summary>
    public DatabaseStatsDto GetDatabaseStats()
    {
        long dbBytes = GetFileLengthSafe(_databasePath);
        long walBytes = GetFileLengthSafe(_databasePath + "-wal");
        long shmBytes = GetFileLengthSafe(_databasePath + "-shm");

        long minRows = 0, hourRows = 0, appCount = 0, dnsCount = 0;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(1) FROM traffic_minute),
                (SELECT COUNT(1) FROM traffic_hour),
                (SELECT COUNT(1) FROM app_metadata),
                (SELECT COUNT(1) FROM dns_cache);
            """;
        using var r = cmd.ExecuteReader();
        if (r.Read())
        {
            minRows = r.GetInt64(0);
            hourRows = r.GetInt64(1);
            appCount = r.GetInt64(2);
            dnsCount = r.GetInt64(3);
        }

        return new DatabaseStatsDto(dbBytes, walBytes, dbBytes + walBytes + shmBytes, minRows, hourRows, appCount, dnsCount);
    }

    /// <summary>Verdichtet alte Minuten-Daten, führt VACUUM sowie WAL-TRUNCATE aus und liefert die Ersparnis in Bytes.</summary>
    public OptimizeDatabaseResponse OptimizeAndVacuum()
    {
        var before = GetDatabaseStats().TotalBytes;
        int compacted = CompactOldData();

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using (var c1 = conn.CreateCommand()) { c1.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; c1.ExecuteNonQuery(); }
            using (var c2 = conn.CreateCommand()) { c2.CommandText = "VACUUM;"; c2.ExecuteNonQuery(); }
            using (var c3 = conn.CreateCommand()) { c3.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;"; c3.ExecuteNonQuery(); }
            Interlocked.Increment(ref _writeVersion);
        }

        var after = GetDatabaseStats().TotalBytes;
        return new OptimizeDatabaseResponse(before, after, Math.Max(0, before - after), compacted);
    }


    /// <summary>
    /// Erzeugt im laufenden Betrieb über SqliteConnection.BackupDatabase ein konsistentes Einzeldatei-Backup (.db).
    /// </summary>
    public byte[] CreateConsistentBackupBytes()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"traffictrace_backup_{Guid.NewGuid():N}.db");
        try
        {
            lock (_writeLock)
            {
                using var source = OpenConnection();
                var destCs = new SqliteConnectionStringBuilder
                {
                    DataSource = tempPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                using (var dest = new SqliteConnection(destCs))
                {
                    dest.Open();
                    source.BackupDatabase(dest);
                }
            }

            return File.ReadAllBytes(tempPath);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static readonly byte[] SqliteMagicHeader = "SQLite format 3\0"u8.ToArray();

    /// <summary>
    /// Streamt eine hochgeladene Backup-Datei ohne RAM-Pufferung direkt in eine temporäre Staging-Datei
    /// (inkrementelles Größenlimit, SQLite-Header-Frühprüfung, PRAGMA quick_check, Schema-Validierung),
    /// sichert die Live-Datenbank als .pre_restore.bak und spielt das Backup transaktional ein.
    /// </summary>
    public async Task<(bool Success, string Message)> RestoreFromBackupStreamAsync(
        Stream sourceStream,
        long maxBytes = 250L * 1024 * 1024,
        CancellationToken ct = default)
    {
        var stagingPath = Path.Combine(Path.GetTempPath(), $"traffictrace_restore_{Guid.NewGuid():N}.db");
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var headerBuf = new byte[SqliteMagicHeader.Length];
        int headerFilled = 0;
        bool headerVerified = false;
        long totalRead = 0;

        try
        {
            await using (var fs = new FileStream(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        return (false, "Backup-Datei überschreitet das Limit von 250 MB.");
                    }

                    if (!headerVerified)
                    {
                        int need = SqliteMagicHeader.Length - headerFilled;
                        int take = Math.Min(need, read);
                        Buffer.BlockCopy(buffer, 0, headerBuf, headerFilled, take);
                        headerFilled += take;

                        if (headerFilled == SqliteMagicHeader.Length)
                        {
                            if (!headerBuf.AsSpan().SequenceEqual(SqliteMagicHeader))
                            {
                                return (false, "Ungültiges Dateiformat (keine SQLite-Datenbank).");
                            }
                            headerVerified = true;
                        }
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                await fs.FlushAsync(ct);
            }

            if (totalRead < 100 || !headerVerified)
            {
                return (false, "Ungültiges Dateiformat (keine SQLite-Datenbank).");
            }

            return RestoreFromValidatedStagingFile(stagingPath, totalRead);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SQLite-Backup-Stream-Wiederherstellung fehlgeschlagen.");
            return (false, $"Wiederherstellung fehlgeschlagen: {ex.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            CleanupStagingFiles(stagingPath);
        }
    }

    /// <summary>
    /// Validiert eine im Speicher vorliegende Backup-Datei (SQLite-Header, PRAGMA quick_check und Pflicht-Tabellen),
    /// sichert die aktuelle Datenbank als .pre_restore.bak und spielt das Backup transaktional ein.
    /// </summary>
    public (bool Success, string Message) RestoreFromBackupBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < 100 || !data[..SqliteMagicHeader.Length].SequenceEqual(SqliteMagicHeader))
        {
            return (false, "Ungültiges Dateiformat (keine SQLite-Datenbank).");
        }

        var stagingPath = Path.Combine(Path.GetTempPath(), $"traffictrace_restore_{Guid.NewGuid():N}.db");
        try
        {
            using (var fs = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush();
            }

            return RestoreFromValidatedStagingFile(stagingPath, data.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SQLite-Backup-Wiederherstellung fehlgeschlagen.");
            return (false, $"Wiederherstellung fehlgeschlagen: {ex.Message}");
        }
        finally
        {
            CleanupStagingFiles(stagingPath);
        }
    }

    private (bool Success, string Message) RestoreFromValidatedStagingFile(string stagingPath, long byteLength)
    {
        var stagingCs = new SqliteConnectionStringBuilder
        {
            DataSource = stagingPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using (var checkConn = new SqliteConnection(stagingCs))
        {
            checkConn.Open();
            using (var qc = checkConn.CreateCommand())
            {
                qc.CommandText = "PRAGMA quick_check;";
                var qcRes = qc.ExecuteScalar() as string;
                if (!string.Equals(qcRes, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "SQLite-Integritätsprüfung fehlgeschlagen.");
                }
            }
            using (var tbl = checkConn.CreateCommand())
            {
                tbl.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='traffic_minute';";
                if (Convert.ToInt64(tbl.ExecuteScalar() ?? 0L) == 0)
                {
                    return (false, "Die Datei ist kein gültiges TrafficTrace-Backup (Tabelle traffic_minute fehlt).");
                }
            }
            using (var cols = checkConn.CreateCommand())
            {
                cols.CommandText = "PRAGMA table_info(traffic_minute);";
                var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var r = cols.ExecuteReader();
                while (r.Read()) colNames.Add(r.GetString(1));

                string[] requiredCols = ["ts_minute", "app_name", "host", "bytes_in", "bytes_out"];
                foreach (var req in requiredCols)
                {
                    if (!colNames.Contains(req))
                    {
                        return (false, $"Ungültiges TrafficTrace-Backup (Pflichtspalte '{req}' in traffic_minute fehlt).");
                    }
                }
            }
            using (var hourTbl = checkConn.CreateCommand())
            {
                hourTbl.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='traffic_hour';";
                if (Convert.ToInt64(hourTbl.ExecuteScalar() ?? 0L) > 0)
                {
                    using var hCols = checkConn.CreateCommand();
                    hCols.CommandText = "PRAGMA table_info(traffic_hour);";
                    var hColNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using var hr = hCols.ExecuteReader();
                    while (hr.Read()) hColNames.Add(hr.GetString(1));

                    string[] reqHourCols = ["ts_hour", "app_name", "host", "bytes_in", "bytes_out"];
                    foreach (var req in reqHourCols)
                    {
                        if (!hColNames.Contains(req))
                        {
                            return (false, $"Ungültiges TrafficTrace-Backup (Pflichtspalte '{req}' in traffic_hour fehlt).");
                        }
                    }
                }
            }
        }

        lock (_writeLock)
        {
            // Aktuelles WAL-Journal vor der Sicherheitskopie vollständig in die Hauptdatei schreiben
            try
            {
                if (File.Exists(_databasePath))
                {
                    using (var preConn = OpenConnection())
                    using (var chk = preConn.CreateCommand())
                    {
                        chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        chk.ExecuteNonQuery();
                    }
                }
            }
            catch { }

            SqliteConnection.ClearAllPools();

            try
            {
                if (File.Exists(_databasePath) && GetFileLengthSafe(_databasePath) > 0)
                {
                    File.Copy(_databasePath, _databasePath + ".pre_restore.bak", overwrite: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sicherheitskopie .pre_restore.bak konnte vor dem Restore nicht geschrieben werden.");
                return (false, $"Sicherheitskopie (.pre_restore.bak) vor dem Restore fehlgeschlagen: {ex.Message}");
            }

            var liveCs = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            using (var stagingConn = new SqliteConnection(stagingCs))
            using (var liveConn = new SqliteConnection(liveCs))
            {
                stagingConn.Open();
                liveConn.Open();
                using (var busy = liveConn.CreateCommand())
                {
                    busy.CommandText = "PRAGMA busy_timeout = 5000;";
                    busy.ExecuteNonQuery();
                }
                stagingConn.BackupDatabase(liveConn);
                using var post = liveConn.CreateCommand();
                post.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_checkpoint(TRUNCATE);";
                post.ExecuteNonQuery();
            }

            SqliteConnection.ClearAllPools();
            _knownApps.Clear();
            lock (_summaryCacheLock) _summaryCache.Clear();
            lock (_sparklineCacheLock) _sparklineCache.Clear();
            lock (_budgetCacheLock) _budgetCacheVersion = -1;
            Interlocked.Increment(ref _writeVersion);
        }

        // Schema-Initialisierung und Migrationen erneut ausführen, falls das Backup aus einer älteren Version stammt
        Initialize();
        _logger.LogInformation("SQLite-Backup erfolgreich wiederhergestellt ({Bytes} Bytes).", byteLength);
        return (true, "Backup erfolgreich wiederhergestellt.");
    }

    private static void CleanupStagingFiles(string stagingPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = stagingPath + suffix;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

}
