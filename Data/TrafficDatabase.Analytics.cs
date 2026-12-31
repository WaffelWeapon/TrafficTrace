using System.Globalization;
using Microsoft.Data.Sqlite;
using TrafficTrace.Models;
using TrafficTrace.Services;

namespace TrafficTrace.Data;

/// <summary>
/// Erweiterte Analysen (Internet-Datenbudget, 30-Tage-/12-Monats-Chronik, 7×24-Heatmap, Treemap,
/// Host-Inspektor, Abwesenheits-Sitzungen sowie Schnellabfragen für Flyout und Upload-Wächter).
/// </summary>
public sealed partial class TrafficDatabase
{
    // =========================================================
    // Internet-Datenbudget (strikt externer Traffic: is_local = 0)
    // =========================================================

    /// <summary>
    /// Berechnet den aktuellen Verbrauch gegen das konfigurierte Internet-Datenbudget (Tag oder Monat).
    /// Lokaler LAN-Traffic wird strikt ausgeklammert; SQLite-Basiswerte werden je _writeVersion gecacht.
    /// </summary>
    public BudgetStatusDto ComputeBudgetStatus(SettingsService settings, IReadOnlyList<TrafficWriteRow>? pendingRows = null)
    {
        double limitGb = settings.BudgetGb;
        string period = settings.BudgetPeriod;
        int warnPct = settings.BudgetWarnPercent;

        if (limitGb <= 0)
        {
            return new BudgetStatusDto(
                Enabled: false,
                LimitGb: 0,
                LimitBytes: 0,
                Period: period,
                WarnPercent: warnPct,
                UsedExternalBytes: 0,
                UsedPercent: 0,
                IsWarning: false,
                IsExceeded: false
            );
        }

        var todayLocal = DateTimeOffset.Now.Date;
        var periodStartDate = period == "day"
            ? todayLocal
            : new DateTime(todayLocal.Year, todayLocal.Month, 1);
        long periodStart = LocalDateToUnix(periodStartDate);
        long periodEnd = period == "day"
            ? LocalDateToUnix(todayLocal.AddDays(1)) - 1
            : LocalDateToUnix(periodStartDate.AddMonths(1)) - 1;

        var periodKey = $"{period}:{periodStart}";
        var curVersion = Volatile.Read(ref _writeVersion);
        long sqliteExternalBytes;

        lock (_budgetCacheLock)
        {
            if (_budgetCacheVersion == curVersion && _budgetCachePeriodKey == periodKey)
            {
                sqliteExternalBytes = _budgetCacheSqliteExternalBytes;
            }
            else
            {
                sqliteExternalBytes = QueryExternalTotalBytes(periodStart, periodEnd);
                _budgetCacheVersion = curVersion;
                _budgetCachePeriodKey = periodKey;
                _budgetCacheSqliteExternalBytes = sqliteExternalBytes;
            }
        }

        long pendingExternalBytes = 0;
        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < periodStart || row.TsMinute > periodEnd) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                if (!isLoc)
                {
                    pendingExternalBytes += row.BytesIn + row.BytesOut;
                }
            }
        }

        long usedExternal = sqliteExternalBytes + pendingExternalBytes;
        long limitBytes = (long)Math.Round(limitGb * 1024.0 * 1024.0 * 1024.0);
        double usedPercent = limitBytes > 0 ? Math.Round((double)usedExternal / limitBytes * 100.0, 1) : 0.0;
        bool isExceeded = limitBytes > 0 && usedExternal >= limitBytes;
        bool isWarning = !isExceeded && usedPercent >= warnPct;

        return new BudgetStatusDto(
            Enabled: true,
            LimitGb: limitGb,
            LimitBytes: limitBytes,
            Period: period,
            WarnPercent: warnPct,
            UsedExternalBytes: usedExternal,
            UsedPercent: usedPercent,
            IsWarning: isWarning,
            IsExceeded: isExceeded
        );
    }

    private long QueryExternalTotalBytes(long fromTs, long toTs)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE((SELECT SUM(bytes_in + bytes_out) FROM traffic_minute WHERE ts_minute >= $from AND ts_minute <= $to AND is_local = 0), 0)
              + COALESCE((SELECT SUM(bytes_in + bytes_out) FROM traffic_hour   WHERE ts_hour   >= $from AND ts_hour   <= $to AND is_local = 0), 0);
            """;
        cmd.Parameters.AddWithValue("$from", fromTs);
        cmd.Parameters.AddWithValue("$to", toTs);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    // =========================================================
    // Chronik: 30 Kalendertage, 12 Kalendermonate und kumulative Monats-Prognose
    // =========================================================

    /// <summary>
    /// Aggregiert den Datenverkehr nach lokalen Kalendertagen ("days"), Kalendermonaten ("months")
    /// oder als kumulative Hochrechnung bis Monatsende ("forecast") inkl. Vortags-Delta.
    /// </summary>
    public ChronicleResponse GetChronicle(
        string? mode,
        string? app,
        string? host,
        string? search,
        bool groupDomains,
        string? scope,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        SettingsService settings)
    {
        var deCulture = CultureInfo.GetCultureInfo("de-DE");
        var normMode = string.Equals(mode, "months", StringComparison.OrdinalIgnoreCase)
            ? "months"
            : (string.Equals(mode, "forecast", StringComparison.OrdinalIgnoreCase) ? "forecast" : "days");
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var hostAliases = settings.HostAliases;
        bool hasAliasSearchMatch = HasAliasSearchMatch(searchRaw, hostAliases);
        var sqlSearchPattern = (searchRaw is null || hasAliasSearchMatch) ? null : $"%{EscapeSqlLike(searchRaw.ToLowerInvariant())}%";
        var normScope = TrafficScopeHelper.Normalize(scope);

        var nowLocal = DateTimeOffset.Now;
        var todayLocal = nowLocal.Date;
        long todayStart = LocalDateToUnix(todayLocal);
        long todayEnd = LocalDateToUnix(todayLocal.AddDays(1)) - 1;
        var firstOfMonth = new DateTime(todayLocal.Year, todayLocal.Month, 1);
        int daysInMonth = DateTime.DaysInMonth(todayLocal.Year, todayLocal.Month);
        long monthStart = LocalDateToUnix(firstOfMonth);
        long monthEnd = LocalDateToUnix(firstOfMonth.AddMonths(1)) - 1;

        var accumulators = new List<ChronicleBucketAccumulator>(normMode == "months" ? 12 : (normMode == "forecast" ? daysInMonth : 30));
        if (normMode == "months")
        {
            for (int i = 11; i >= 0; i--)
            {
                var mStartDate = firstOfMonth.AddMonths(-i);
                var mNextDate = mStartDate.AddMonths(1);
                accumulators.Add(new ChronicleBucketAccumulator(
                    Label: mStartDate.ToString("MMM yy", deCulture),
                    FullLabel: mStartDate.ToString("MMMM yyyy", deCulture),
                    From: LocalDateToUnix(mStartDate),
                    To: LocalDateToUnix(mNextDate) - 1,
                    IsToday: i == 0,
                    IsFuture: false
                ));
            }
        }
        else if (normMode == "forecast")
        {
            for (int day = 1; day <= daysInMonth; day++)
            {
                var dStartDate = new DateTime(todayLocal.Year, todayLocal.Month, day);
                var dNextDate = dStartDate.AddDays(1);
                accumulators.Add(new ChronicleBucketAccumulator(
                    Label: dStartDate.ToString("dd.MM.", deCulture),
                    FullLabel: dStartDate.ToString("ddd, dd.MM.yyyy", deCulture),
                    From: LocalDateToUnix(dStartDate),
                    To: LocalDateToUnix(dNextDate) - 1,
                    IsToday: dStartDate == todayLocal,
                    IsFuture: dStartDate > todayLocal
                ));
            }
        }
        else
        {
            for (int i = 29; i >= 0; i--)
            {
                var dStartDate = todayLocal.AddDays(-i);
                var dNextDate = dStartDate.AddDays(1);
                accumulators.Add(new ChronicleBucketAccumulator(
                    Label: dStartDate.ToString("dd.MM.", deCulture),
                    FullLabel: dStartDate.ToString("ddd, dd.MM.yyyy", deCulture),
                    From: LocalDateToUnix(dStartDate),
                    To: LocalDateToUnix(dNextDate) - 1,
                    IsToday: i == 0,
                    IsFuture: false
                ));
            }
        }

        long rolling7From = LocalDateToUnix(todayLocal.AddDays(-6));
        long yesterdayStart = LocalDateToUnix(todayLocal.AddDays(-1));
        long yesterdayEnd = todayStart - 1;
        long scanFrom = Math.Min(accumulators[0].From, Math.Min(monthStart, Math.Min(rolling7From, yesterdayStart)));
        long scanTo = Math.Max(accumulators[^1].To, todayEnd);

        long todayExt = 0, todayLoc = 0;
        long yesterdayTotal = 0;
        long monthExt = 0, monthLoc = 0;
        long rolling7Scoped = 0, rolling7Ext = 0;

        void AccumulateRow(long ts, string appName, long bi, long bo, bool isLoc)
        {
            long vol = bi + bo;
            if (vol <= 0) return;

            if (ts >= todayStart && ts <= todayEnd)
            {
                if (isLoc) todayLoc += vol;
                else todayExt += vol;
            }
            if (ts >= yesterdayStart && ts <= yesterdayEnd)
            {
                yesterdayTotal += vol;
            }
            if (ts >= monthStart && ts <= monthEnd)
            {
                if (isLoc) monthLoc += vol;
                else monthExt += vol;
            }
            if (ts >= rolling7From && ts <= todayEnd)
            {
                if (!isLoc) rolling7Ext += vol;
                if (TrafficScopeHelper.Matches(isLoc, normScope)) rolling7Scoped += vol;
            }

            // Passenden Kalender-Bucket zum lokalen Zeitstempel zuordnen
            int lo = 0, hi = accumulators.Count - 1;
            int idx = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                var b = accumulators[mid];
                if (ts < b.From) hi = mid - 1;
                else if (ts > b.To) lo = mid + 1;
                else { idx = mid; break; }
            }

            if (idx < 0) return;
            var bucket = accumulators[idx];

            if (isLoc) bucket.LocalBytes += vol;
            else bucket.ExternalBytes += vol;

            if (TrafficScopeHelper.Matches(isLoc, normScope))
            {
                bucket.BytesIn += bi;
                bucket.BytesOut += bo;
                bucket.AppTotals[appName] = bucket.AppTotals.TryGetValue(appName, out var cur) ? cur + vol : vol;
            }
        }

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            if (hasAliasSearchMatch)
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT (ts_minute / 3600) * 3600 AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $from AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $from AND ts_hour <= $to
                    )
                    SELECT ts_h, app_name, host, is_local, SUM(bytes_in), SUM(bytes_out)
                    FROM unified
                    WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                      AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                    GROUP BY ts_h, app_name, host, is_local;
                    """;
                cmd.Parameters.AddWithValue("$from", scanFrom);
                cmd.Parameters.AddWithValue("$to", scanTo);
                cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var ts = r.GetInt64(0);
                    var a = r.GetString(1);
                    var h = r.GetString(2);
                    if (!MatchesSearchWithAliases(a, h, searchRaw, hostAliases)) continue;
                    bool isLoc = r.GetInt64(3) != 0 || IpClassifier.IsLocalHostNameOrIp(h);
                    AccumulateRow(ts, a, r.GetInt64(4), r.GetInt64(5), isLoc);
                }
            }
            else
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT (ts_minute / 3600) * 3600 AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $from AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $from AND ts_hour <= $to
                    )
                    SELECT ts_h, app_name, is_local, SUM(bytes_in), SUM(bytes_out)
                    FROM unified
                    WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                      AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                    GROUP BY ts_h, app_name, is_local;
                    """;
                cmd.Parameters.AddWithValue("$from", scanFrom);
                cmd.Parameters.AddWithValue("$to", scanTo);
                cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$search", (object?)sqlSearchPattern ?? DBNull.Value);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    AccumulateRow(r.GetInt64(0), r.GetString(1), r.GetInt64(3), r.GetInt64(4), r.GetInt64(2) != 0);
                }
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < scanFrom || row.TsMinute > scanTo) continue;
                if (!MatchesFilters(row.AppName, row.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                AccumulateRow(row.TsMinute, row.AppName, row.BytesIn, row.BytesOut, isLoc);
            }
        }

        var budget = ComputeBudgetStatus(settings, pendingRows);
        var bucketDtos = new List<ChronicleBucketDto>(accumulators.Count);
        long sumBuckets = 0;
        int activeBuckets = 0;
        string? peakLabel = null;
        long peakBytes = 0;

        long projectedMonthEndBytes = 0;
        long projectedMonthEndExtBytes = 0;
        long dailyPaceBytes = 0;
        string? forecastNote = null;

        if (normMode == "forecast")
        {
            int todayIdx = Math.Clamp(todayLocal.Day - 1, 0, accumulators.Count - 1);
            double todayFrac = Math.Clamp(nowLocal.TimeOfDay.TotalSeconds / 86400.0, 0.05, 1.0);
            double elapsedMonthDays = todayIdx + todayFrac;
            double rolling7Days = 6.0 + todayFrac;

            long actualCumSoFar = 0;
            long actualExtCumSoFar = 0;
            string? crossedActualLabel = null;

            for (int i = 0; i <= todayIdx; i++)
            {
                var acc = accumulators[i];
                long dayTot = acc.BytesIn + acc.BytesOut;
                actualCumSoFar += dayTot;
                actualExtCumSoFar += acc.ExternalBytes;

                if (budget.Enabled && budget.Period == "month" && budget.LimitBytes > 0
                    && crossedActualLabel is null && actualExtCumSoFar >= budget.LimitBytes)
                {
                    crossedActualLabel = acc.Label;
                }
            }

            double monthAvgRate = elapsedMonthDays > 0 ? actualCumSoFar / elapsedMonthDays : 0;
            double monthExtAvgRate = elapsedMonthDays > 0 ? actualExtCumSoFar / elapsedMonthDays : 0;
            double rollingRate = rolling7Days > 0 ? rolling7Scoped / rolling7Days : monthAvgRate;
            double rollingExtRate = rolling7Days > 0 ? rolling7Ext / rolling7Days : monthExtAvgRate;

            double blendedRate = elapsedMonthDays < 3.0
                ? (rollingRate > 0 ? 0.65 * rollingRate + 0.35 * monthAvgRate : monthAvgRate)
                : (rollingRate > 0 ? 0.60 * rollingRate + 0.40 * monthAvgRate : monthAvgRate);

            double blendedExtRate = elapsedMonthDays < 3.0
                ? (rollingExtRate > 0 ? 0.65 * rollingExtRate + 0.35 * monthExtAvgRate : monthExtAvgRate)
                : (rollingExtRate > 0 ? 0.60 * rollingExtRate + 0.40 * monthExtAvgRate : monthExtAvgRate);

            dailyPaceBytes = (long)Math.Round(Math.Max(0, blendedRate));
            double remainingMonthDays = Math.Max(0.0, daysInMonth - elapsedMonthDays);
            projectedMonthEndBytes = actualCumSoFar + (long)Math.Round(Math.Max(0, blendedRate) * remainingMonthDays);
            projectedMonthEndExtBytes = actualExtCumSoFar + (long)Math.Round(Math.Max(0, blendedExtRate) * remainingMonthDays);

            if (budget.Enabled && budget.Period == "month" && budget.LimitBytes > 0)
            {
                if (crossedActualLabel is not null)
                {
                    forecastNote = $"{budget.LimitGb:0.#}-GB-Limit erreicht am {crossedActualLabel}";
                }
                else if (projectedMonthEndExtBytes >= budget.LimitBytes && blendedExtRate > 0)
                {
                    double daysUntilCross = (budget.LimitBytes - actualExtCumSoFar) / blendedExtRate;
                    int crossDay = Math.Clamp((int)Math.Ceiling(elapsedMonthDays + daysUntilCross), todayLocal.Day, daysInMonth);
                    var crossDate = new DateTime(todayLocal.Year, todayLocal.Month, crossDay);
                    forecastNote = $"Limit voraussichtlich am {crossDate.ToString("dd.MM.", deCulture)} erreicht";
                }
                else
                {
                    double projPct = Math.Round((double)projectedMonthEndExtBytes / budget.LimitBytes * 100.0, 0);
                    forecastNote = $"Im Budget (~{projPct:0}% zum Monatsende)";
                }
            }
            else
            {
                int remFullDays = Math.Max(0, daysInMonth - todayLocal.Day);
                forecastNote = remFullDays == 0
                    ? "Letzter Tag im Monat"
                    : $"Noch {(remFullDays == 1 ? "1 Tag" : $"{remFullDays} Tage")} im Monat";
            }

            long runningCum = 0;
            for (int i = 0; i < accumulators.Count; i++)
            {
                var acc = accumulators[i];
                long total = acc.BytesIn + acc.BytesOut;
                if (!acc.IsFuture)
                {
                    runningCum += total;
                    if (total > 0) { sumBuckets += total; activeBuckets++; }
                    if (total > peakBytes) { peakBytes = total; peakLabel = acc.FullLabel; }
                }

                string? topApp = null;
                long topAppVal = 0;
                foreach (var kv in acc.AppTotals)
                {
                    if (kv.Value > topAppVal) { topAppVal = kv.Value; topApp = kv.Key; }
                }

                long? projCum = null;
                long? projLow = null;
                long? projHigh = null;

                if (acc.IsToday)
                {
                    projCum = runningCum;
                    projLow = runningCum;
                    projHigh = runningCum;
                }
                else if (acc.IsFuture)
                {
                    double daysFromNow = (1.0 - todayFrac) + (i - todayIdx);
                    long addEst = (long)Math.Round(Math.Max(0, blendedRate) * daysFromNow);
                    projCum = actualCumSoFar + addEst;
                    projLow = actualCumSoFar + (long)Math.Round(addEst * 0.82);
                    projHigh = actualCumSoFar + (long)Math.Round(addEst * 1.18);
                }

                bucketDtos.Add(new ChronicleBucketDto(
                    Label: acc.Label,
                    FullLabel: acc.FullLabel,
                    From: acc.From,
                    To: acc.To,
                    BytesIn: acc.BytesIn,
                    BytesOut: acc.BytesOut,
                    TotalBytes: total,
                    ExternalBytes: acc.ExternalBytes,
                    LocalBytes: acc.LocalBytes,
                    TopApp: topApp,
                    IsToday: acc.IsToday,
                    IsFuture: acc.IsFuture,
                    CumulativeBytes: acc.IsFuture ? 0 : runningCum,
                    ProjectedCumulativeBytes: projCum,
                    ProjectedLowBytes: projLow,
                    ProjectedHighBytes: projHigh
                ));
            }
        }
        else
        {
            long runningCum = 0;
            foreach (var acc in accumulators)
            {
                long total = acc.BytesIn + acc.BytesOut;
                runningCum += total;
                if (total > 0)
                {
                    sumBuckets += total;
                    activeBuckets++;
                }
                if (total > peakBytes)
                {
                    peakBytes = total;
                    peakLabel = acc.FullLabel;
                }

                string? topApp = null;
                long topAppVal = 0;
                foreach (var kv in acc.AppTotals)
                {
                    if (kv.Value > topAppVal)
                    {
                        topAppVal = kv.Value;
                        topApp = kv.Key;
                    }
                }

                bucketDtos.Add(new ChronicleBucketDto(
                    Label: acc.Label,
                    FullLabel: acc.FullLabel,
                    From: acc.From,
                    To: acc.To,
                    BytesIn: acc.BytesIn,
                    BytesOut: acc.BytesOut,
                    TotalBytes: total,
                    ExternalBytes: acc.ExternalBytes,
                    LocalBytes: acc.LocalBytes,
                    TopApp: topApp,
                    IsToday: acc.IsToday,
                    IsFuture: acc.IsFuture,
                    CumulativeBytes: runningCum
                ));
            }
        }

        long avgPerBucket = activeBuckets > 0 ? sumBuckets / activeBuckets : 0;
        long todayAll = todayExt + todayLoc;
        double? todayDeltaPct = yesterdayTotal > 0
            ? Math.Round((todayAll - yesterdayTotal) * 100.0 / yesterdayTotal, 1)
            : null;

        return new ChronicleResponse(
            Mode: normMode,
            TodayExternalBytes: todayExt,
            TodayLocalBytes: todayLoc,
            MonthExternalBytes: monthExt,
            MonthLocalBytes: monthLoc,
            AverageBytesPerBucket: avgPerBucket,
            PeakLabel: peakLabel,
            PeakBytes: peakBytes,
            Budget: budget,
            Buckets: bucketDtos,
            ProjectedMonthEndBytes: projectedMonthEndBytes,
            ProjectedMonthEndExternalBytes: projectedMonthEndExtBytes,
            DailyPaceBytes: dailyPaceBytes,
            ForecastNote: forecastNote,
            YesterdayBytes: yesterdayTotal,
            TodayDeltaPercent: todayDeltaPct
        );
    }

    // =========================================================
    // 7×24-Aktivitäts-Heatmap (Wochentag × lokale Uhrzeit)
    // =========================================================

    /// <summary>
    /// Aggregiert den Datenverkehr in eine 7×24-Matrix (Montag..Sonntag × 00..23 Uhr Ortszeit)
    /// inkl. Peak-Zeitfenster, aktivstem Wochentag und Nacht-Anteil (00–06 Uhr).
    /// </summary>
    public HeatmapResponse GetHeatmap(
        long from,
        long to,
        string? app,
        string? host,
        string? search,
        bool groupDomains,
        string? scope,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        IReadOnlyDictionary<string, string>? hostAliases)
    {
        var normalizedTo = to > 0 ? to : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var normalizedFrom = from > 0 && from < normalizedTo ? from : Math.Max(0, normalizedTo - 7 * 86400);
        var fromMin = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 60);
        var fromHour = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 3600);

        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        bool hasAliasSearchMatch = HasAliasSearchMatch(searchRaw, hostAliases);
        var sqlSearchPattern = (searchRaw is null || hasAliasSearchMatch) ? null : $"%{EscapeSqlLike(searchRaw.ToLowerInvariant())}%";
        var normScope = TrafficScopeHelper.Normalize(scope);

        var cells = new HeatmapCellAccumulator[7 * 24];
        for (int d = 0; d < 7; d++)
        {
            for (int h = 0; h < 24; h++)
            {
                cells[d * 24 + h] = new HeatmapCellAccumulator(d, h);
            }
        }

        // UTC-Stunde → (Mo=0..So=6, lokale Stunde) cachen, damit Sommer-/Winterzeit-Umrechnung nur einmal je Stunde läuft
        var hourSlotCache = new Dictionary<long, int>(1024);
        int ResolveSlotIndex(long tsUnix)
        {
            long tsHour = (tsUnix / 3600) * 3600;
            if (!hourSlotCache.TryGetValue(tsHour, out int idx))
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(tsHour).ToLocalTime();
                int dowMon0 = ((int)local.DayOfWeek + 6) % 7; // Monday = 0 .. Sunday = 6
                idx = dowMon0 * 24 + local.Hour;
                hourSlotCache[tsHour] = idx;
            }
            return idx;
        }

        void AddRow(long ts, string appName, string rawHost, long bi, long bo, bool isLoc)
        {
            long vol = bi + bo;
            if (vol <= 0) return;

            var cell = cells[ResolveSlotIndex(ts)];
            if (isLoc) cell.LocalBytes += vol;
            else cell.ExternalBytes += vol;

            if (!TrafficScopeHelper.Matches(isLoc, normScope)) return;

            cell.BytesIn += bi;
            cell.BytesOut += bo;
            cell.AppTotals[appName] = cell.AppTotals.TryGetValue(appName, out var av) ? av + vol : vol;
            var dispHost = groupDomains ? DomainGroupingHelper.GetBaseDomain(rawHost) : rawHost;
            cell.HostTotals[dispHost] = cell.HostTotals.TryGetValue(dispHost, out var hv) ? hv + vol : vol;
        }

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH unified AS (
                    SELECT (ts_minute / 3600) * 3600 AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                    FROM traffic_minute
                    WHERE ts_minute >= $fromMin AND ts_minute <= $to
                    UNION ALL
                    SELECT ts_hour AS ts_h, app_name, host, bytes_in, bytes_out, is_local
                    FROM traffic_hour
                    WHERE ts_hour >= $fromHour AND ts_hour <= $to
                )
                SELECT ts_h, app_name, host, MAX(is_local), SUM(bytes_in), SUM(bytes_out)
                FROM unified
                WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                  AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                  AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                GROUP BY ts_h, app_name, host;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$fromHour", fromHour);
            cmd.Parameters.AddWithValue("$to", normalizedTo);
            cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$search", (object?)sqlSearchPattern ?? DBNull.Value);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tsH = r.GetInt64(0);
                var a = r.GetString(1);
                var h = r.GetString(2);
                if (hasAliasSearchMatch && !MatchesSearchWithAliases(a, h, searchRaw, hostAliases)) continue;
                bool isLoc = r.GetInt64(3) != 0 || IpClassifier.IsLocalHostNameOrIp(h);
                AddRow(tsH, a, h, r.GetInt64(4), r.GetInt64(5), isLoc);
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                if (!MatchesFilters(row.AppName, row.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                AddRow(row.TsMinute, row.AppName, row.Host, row.BytesIn, row.BytesOut, isLoc);
            }
        }

        string[] dayShortNames = ["Mo", "Di", "Mi", "Do", "Fr", "Sa", "So"];
        string[] dayFullNames = ["Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag", "Sonntag"];

        var dtos = new List<HeatmapCellDto>(168);
        long grandTotal = 0;
        long maxCell = 0;
        long peakSlotBytes = 0;
        string? peakSlotLabel = null;
        long nightBytes = 0;
        var daySums = new long[7];

        for (int i = 0; i < cells.Length; i++)
        {
            var c = cells[i];
            long tot = c.BytesIn + c.BytesOut;
            grandTotal += tot;
            daySums[c.DayOfWeek] += tot;
            if (c.Hour < 6) nightBytes += tot;

            if (tot > maxCell) maxCell = tot;
            if (tot > peakSlotBytes)
            {
                peakSlotBytes = tot;
                peakSlotLabel = $"{dayShortNames[c.DayOfWeek]}, {c.Hour:00}:00–{(c.Hour + 1) % 24:00}:00";
            }

            string? topApp = null;
            long topAppVal = 0;
            foreach (var kv in c.AppTotals)
            {
                if (kv.Value > topAppVal) { topAppVal = kv.Value; topApp = kv.Key; }
            }

            string? topHost = null;
            long topHostVal = 0;
            foreach (var kv in c.HostTotals)
            {
                if (kv.Value > topHostVal) { topHostVal = kv.Value; topHost = kv.Key; }
            }

            var topHostAlias = topHost is not null ? ResolveDirectAlias(topHost, hostAliases) : null;

            dtos.Add(new HeatmapCellDto(
                DayOfWeek: c.DayOfWeek,
                Hour: c.Hour,
                BytesIn: c.BytesIn,
                BytesOut: c.BytesOut,
                TotalBytes: tot,
                ExternalBytes: c.ExternalBytes,
                LocalBytes: c.LocalBytes,
                TopApp: topApp,
                TopHost: topHost,
                TopHostAlias: topHostAlias
            ));
        }

        long peakDayBytes = 0;
        string? peakDayLabel = null;
        for (int d = 0; d < 7; d++)
        {
            if (daySums[d] > peakDayBytes)
            {
                peakDayBytes = daySums[d];
                peakDayLabel = dayFullNames[d];
            }
        }

        double nightSharePct = grandTotal > 0 ? Math.Round(nightBytes * 100.0 / grandTotal, 1) : 0.0;

        return new HeatmapResponse(
            From: normalizedFrom,
            To: normalizedTo,
            Scope: normScope,
            TotalBytes: grandTotal,
            MaxCellBytes: maxCell,
            PeakSlotLabel: peakSlotLabel,
            PeakSlotBytes: peakSlotBytes,
            PeakDayLabel: peakDayLabel,
            PeakDayBytes: peakDayBytes,
            NightSharePercent: nightSharePct,
            NightBytes: nightBytes,
            Cells: dtos
        );
    }

    // =========================================================
    // Hierarchische Volumen-Treemap (App → Hosts/Domains, gestützt durch RAM-Scan-Cache)
    // =========================================================

    /// <summary>Erzeugt die hierarchische App→Host-Aufschlüsselung für die interaktive Treemap-Ansicht.</summary>
    public TreemapResponse GetTreemap(
        long from,
        long to,
        string? app,
        string? host,
        string? search,
        bool groupDomains,
        string? scope,
        int maxApps,
        int maxHostsPerApp,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        IReadOnlyDictionary<string, string>? hostAliases)
    {
        var normalizedFrom = Math.Max(0, from);
        var normalizedTo = Math.Max(normalizedFrom, to);
        var fromMin = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 60);
        var fromHour = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 3600);
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var normScope = TrafficScopeHelper.Normalize(scope);
        int clampedApps = Math.Clamp(maxApps, 5, 30);
        int clampedHosts = Math.Clamp(maxHostsPerApp, 4, 24);

        var baseScan = GetOrLoadSummaryBaseScan(fromMin, fromHour, normalizedTo);
        var appMap = new Dictionary<string, TreemapAppAccumulator>(StringComparer.OrdinalIgnoreCase);

        void Ingest(string a, string rawHost, long bi, long bo, bool isLoc)
        {
            if (bi + bo <= 0) return;
            if (!TrafficScopeHelper.Matches(isLoc, normScope)) return;
            if (!MatchesFilters(a, rawHost, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) return;

            var dispHost = groupDomains ? DomainGroupingHelper.GetBaseDomain(rawHost) : rawHost;
            if (!appMap.TryGetValue(a, out var acc))
            {
                acc = new TreemapAppAccumulator();
                appMap[a] = acc;
            }

            long vol = bi + bo;
            acc.BytesIn += bi;
            acc.BytesOut += bo;
            if (isLoc) acc.LocalBytes += vol;
            else acc.ExternalBytes += vol;

            acc.Hosts[dispHost] = acc.Hosts.TryGetValue(dispHost, out var cur)
                ? (cur.In + bi, cur.Out + bo, cur.IsLocal || isLoc)
                : (bi, bo, isLoc);
        }

        for (int i = 0; i < baseScan.Pairs.Length; i++)
        {
            var p = baseScan.Pairs[i];
            Ingest(p.App, p.Host, p.In, p.Out, p.IsLocal);
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                Ingest(row.AppName, row.Host, row.BytesIn, row.BytesOut, isLoc);
            }
        }

        long grandTotal = 0;
        foreach (var kv in appMap) grandTotal += kv.Value.BytesIn + kv.Value.BytesOut;

        if (grandTotal <= 0)
        {
            return new TreemapResponse(normalizedFrom, normalizedTo, normScope, 0, Array.Empty<TreemapAppNodeDto>());
        }

        var orderedApps = appMap
            .OrderByDescending(kv => kv.Value.BytesIn + kv.Value.BytesOut)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var resultApps = new List<TreemapAppNodeDto>(Math.Min(orderedApps.Count, clampedApps) + 1);
        int takeCount = Math.Min(orderedApps.Count, clampedApps);

        for (int i = 0; i < takeCount; i++)
        {
            var appName = orderedApps[i].Key;
            var acc = orderedApps[i].Value;
            long appTotal = acc.BytesIn + acc.BytesOut;
            var orderedHosts = acc.Hosts
                .OrderByDescending(h => h.Value.In + h.Value.Out)
                .ThenBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var children = new List<TreemapHostNodeDto>(Math.Min(orderedHosts.Count, clampedHosts) + 1);
            int hostTake = Math.Min(orderedHosts.Count, clampedHosts);
            for (int j = 0; j < hostTake; j++)
            {
                var h = orderedHosts[j];
                long hTot = h.Value.In + h.Value.Out;
                children.Add(new TreemapHostNodeDto(
                    Host: h.Key,
                    Alias: ResolveDirectAlias(h.Key, hostAliases),
                    BytesIn: h.Value.In,
                    BytesOut: h.Value.Out,
                    TotalBytes: hTot,
                    IsLocal: h.Value.IsLocal,
                    ShareOfAppPercent: appTotal > 0 ? Math.Round(hTot * 100.0 / appTotal, 1) : 0
                ));
            }

            if (orderedHosts.Count > hostTake)
            {
                long remIn = 0, remOut = 0;
                bool remLocal = true;
                for (int j = hostTake; j < orderedHosts.Count; j++)
                {
                    remIn += orderedHosts[j].Value.In;
                    remOut += orderedHosts[j].Value.Out;
                    if (!orderedHosts[j].Value.IsLocal) remLocal = false;
                }
                long remTot = remIn + remOut;
                if (remTot > 0)
                {
                    children.Add(new TreemapHostNodeDto(
                        Host: $"Weitere {orderedHosts.Count - hostTake} Hosts",
                        Alias: null,
                        BytesIn: remIn,
                        BytesOut: remOut,
                        TotalBytes: remTot,
                        IsLocal: remLocal,
                        ShareOfAppPercent: appTotal > 0 ? Math.Round(remTot * 100.0 / appTotal, 1) : 0
                    ));
                }
            }

            resultApps.Add(new TreemapAppNodeDto(
                AppName: appName,
                IsOther: false,
                BytesIn: acc.BytesIn,
                BytesOut: acc.BytesOut,
                TotalBytes: appTotal,
                ExternalBytes: acc.ExternalBytes,
                LocalBytes: acc.LocalBytes,
                SharePercent: Math.Round(appTotal * 100.0 / grandTotal, 1),
                HostCount: acc.Hosts.Count,
                Children: children
            ));
        }

        if (orderedApps.Count > takeCount)
        {
            long oIn = 0, oOut = 0, oExt = 0, oLoc = 0;
            int oHosts = 0;
            for (int i = takeCount; i < orderedApps.Count; i++)
            {
                var acc = orderedApps[i].Value;
                oIn += acc.BytesIn;
                oOut += acc.BytesOut;
                oExt += acc.ExternalBytes;
                oLoc += acc.LocalBytes;
                oHosts += acc.Hosts.Count;
            }
            long oTot = oIn + oOut;
            if (oTot > 0)
            {
                resultApps.Add(new TreemapAppNodeDto(
                    AppName: $"Sonstige ({orderedApps.Count - takeCount} Apps)",
                    IsOther: true,
                    BytesIn: oIn,
                    BytesOut: oOut,
                    TotalBytes: oTot,
                    ExternalBytes: oExt,
                    LocalBytes: oLoc,
                    SharePercent: Math.Round(oTot * 100.0 / grandTotal, 1),
                    HostCount: oHosts,
                    Children: Array.Empty<TreemapHostNodeDto>()
                ));
            }
        }

        return new TreemapResponse(normalizedFrom, normalizedTo, normScope, grandTotal, resultApps);
    }


    // =========================================================
    // Host-Inspektor, Abwesenheits-Sitzungen, Flyout-Schnellabfragen und Upload-Wächter
    // =========================================================

    /// <summary>Liest gespeicherte IP-Adressen zu einem Hostnamen (oder einer Basis-Domain) aus der Tabelle dns_cache.</summary>
    public IReadOnlyList<string> GetCachedIpsForHost(string host, bool groupDomains, int limit = 16)
    {
        var trimmed = host?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return Array.Empty<string>();
        var hostDotSuffix = groupDomains ? $"%.{EscapeSqlLike(trimmed)}" : null;

        var list = new List<string>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ip
            FROM dns_cache
            WHERE host = $host COLLATE NOCASE
               OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE)
            ORDER BY updated_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$host", trimmed);
        cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 64));

        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>Liefert alle Detaildaten für den Host-Inspektor (First/Last Seen, Apps, Subdomains, DNS-IPs, 16-Slot-Trend).</summary>
    public HostDetailsResponse GetHostDetails(
        string host,
        long from,
        long to,
        bool groupDomains,
        string? scope,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        IReadOnlyList<SecondTrafficSample>? recentSeconds,
        IReadOnlyDictionary<string, string>? hostAliases,
        IReadOnlyList<string> resolvedIps)
    {
        var hostFilter = host.Trim();
        var hostDotSuffix = groupDomains ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var normalizedTo = to > 0 ? to : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var normalizedFrom = Math.Max(0, from);
        if (normalizedFrom >= normalizedTo) normalizedFrom = Math.Max(0, normalizedTo - 86400);
        var fromMin = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 60);
        var fromHour = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 3600);
        var normScope = TrafficScopeHelper.Normalize(scope);

        long firstSeen = 0, lastSeen = 0;
        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT MIN(min_ts), MAX(max_ts)
                FROM (
                    SELECT MIN(ts_minute) AS min_ts, MAX(ts_minute) AS max_ts
                    FROM traffic_minute
                    WHERE host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE)
                    UNION ALL
                    SELECT MIN(ts_hour) AS min_ts, MAX(ts_hour) AS max_ts
                    FROM traffic_hour
                    WHERE host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE)
                );
                """;
            cmd.Parameters.AddWithValue("$host", hostFilter);
            cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                if (!r.IsDBNull(0)) firstSeen = r.GetInt64(0);
                if (!r.IsDBNull(1)) lastSeen = r.GetInt64(1);
            }
        }

        var baseScan = GetOrLoadSummaryBaseScan(fromMin, fromHour, normalizedTo);
        var appTotals = new Dictionary<string, (long In, long Out)>(StringComparer.OrdinalIgnoreCase);
        var subhostMap = new Dictionary<string, (long In, long Out, bool IsLocal)>(StringComparer.OrdinalIgnoreCase);
        long totalIn = 0, totalOut = 0;
        bool isLocal = IpClassifier.IsLocalHostNameOrIp(hostFilter);

        void IngestPair(string a, string rawH, long bi, long bo, bool isLoc)
        {
            if (bi + bo <= 0) return;
            if (!DomainGroupingHelper.MatchesHostFilter(rawH, hostFilter, groupDomains)) return;
            if (!TrafficScopeHelper.Matches(isLoc, normScope)) return;

            totalIn += bi;
            totalOut += bo;
            if (isLoc) isLocal = true;

            appTotals[a] = appTotals.TryGetValue(a, out var cur) ? (cur.In + bi, cur.Out + bo) : (bi, bo);
            subhostMap[rawH] = subhostMap.TryGetValue(rawH, out var sh)
                ? (sh.In + bi, sh.Out + bo, sh.IsLocal || isLoc)
                : (bi, bo, isLoc);
        }

        for (int i = 0; i < baseScan.Pairs.Length; i++)
        {
            var p = baseScan.Pairs[i];
            IngestPair(p.App, p.Host, p.In, p.Out, p.IsLocal);
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (!DomainGroupingHelper.MatchesHostFilter(row.Host, hostFilter, groupDomains)) continue;
                if (firstSeen == 0 || row.TsMinute < firstSeen) firstSeen = row.TsMinute;
                if (row.TsMinute > lastSeen) lastSeen = row.TsMinute;

                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                IngestPair(row.AppName, row.Host, row.BytesIn, row.BytesOut, isLoc);
            }
        }

        // 16-Slot-Verlaufskurve für diesen Host im Zeitraum [from, to] aufbauen
        const int slots = 16;
        var sparkline = new long[slots];
        long sparkFrom = normalizedFrom > 0 ? normalizedFrom : (firstSeen > 0 ? firstSeen : normalizedTo - 3600);
        if (sparkFrom >= normalizedTo) sparkFrom = normalizedTo - 60;
        long sparkSpan = Math.Max(1, normalizedTo - sparkFrom + 1);
        int SlotFor(long ts) => (int)Math.Clamp(((ts - sparkFrom) * slots) / sparkSpan, 0, slots - 1);

        int scopeInt = normScope == TrafficScopeHelper.External ? 0 : (normScope == TrafficScopeHelper.Local ? 1 : -1);
        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH unified AS (
                    SELECT ts_minute AS ts, host, (bytes_in + bytes_out) AS vol, is_local
                    FROM traffic_minute
                    WHERE ts_minute >= $fromMin AND ts_minute <= $to
                    UNION ALL
                    SELECT ts_hour AS ts, host, (bytes_in + bytes_out) AS vol, is_local
                    FROM traffic_hour
                    WHERE ts_hour >= $fromHour AND ts_hour <= $to
                )
                SELECT MIN(15, MAX(0, CAST(((ts - $sparkFrom) * 16) / $sparkSpan AS INTEGER))) AS slot, SUM(vol)
                FROM unified
                WHERE (host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                  AND ($scope = -1 OR is_local = $scope)
                GROUP BY slot;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$fromHour", fromHour);
            cmd.Parameters.AddWithValue("$to", normalizedTo);
            cmd.Parameters.AddWithValue("$sparkFrom", sparkFrom);
            cmd.Parameters.AddWithValue("$sparkSpan", sparkSpan);
            cmd.Parameters.AddWithValue("$host", hostFilter);
            cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$scope", scopeInt);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                sparkline[r.GetInt32(0)] += r.GetInt64(1);
            }
        }

        if ((normalizedTo - sparkFrom) <= 360 && recentSeconds is { Count: > 0 })
        {
            foreach (var s in recentSeconds)
            {
                if (s.TsSecond < sparkFrom || s.TsSecond > normalizedTo) continue;
                if (!TrafficScopeHelper.Matches(s.IsLocal, normScope)) continue;
                if (!DomainGroupingHelper.MatchesHostFilter(s.Host, hostFilter, groupDomains)) continue;
                sparkline[SlotFor(s.TsSecond)] += s.BytesIn + s.BytesOut;
            }
        }
        else if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                if (!TrafficScopeHelper.Matches(isLoc, normScope)) continue;
                if (!DomainGroupingHelper.MatchesHostFilter(row.Host, hostFilter, groupDomains)) continue;
                sparkline[SlotFor(row.TsMinute)] += row.BytesIn + row.BytesOut;
            }
        }

        long grandTotal = totalIn + totalOut;
        var apps = appTotals
            .Select(kv =>
            {
                long t = kv.Value.In + kv.Value.Out;
                return new HostAppShareDto(
                    kv.Key,
                    kv.Value.In,
                    kv.Value.Out,
                    t,
                    grandTotal > 0 ? Math.Round(t * 100.0 / grandTotal, 1) : 0.0
                );
            })
            .OrderByDescending(x => x.TotalBytes)
            .ThenBy(x => x.AppName, StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToList();

        var subhosts = subhostMap
            .Select(s => new SubhostTrafficDto(
                s.Key,
                s.Value.In,
                s.Value.Out,
                s.Value.In + s.Value.Out,
                s.Value.IsLocal,
                ResolveDirectAlias(s.Key, hostAliases)))
            .OrderByDescending(s => s.TotalBytes)
            .Take(15)
            .ToList();

        var alias = ResolveHostAlias(hostFilter, subhostMap, hostAliases);

        return new HostDetailsResponse(
            Host: hostFilter,
            Alias: alias,
            IsLocal: isLocal,
            GroupDomains: groupDomains,
            FirstSeen: firstSeen,
            LastSeen: lastSeen,
            BytesIn: totalIn,
            BytesOut: totalOut,
            TotalBytes: grandTotal,
            Apps: apps,
            ResolvedIps: resolvedIps,
            Subhosts: subhosts,
            Sparkline: sparkline
        );
    }

    /// <summary>Prüft, ob bereits mindestens eine Abwesenheits-Sitzung in idle_sessions gespeichert ist.</summary>
    public bool HasAnyIdleSessions()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM idle_sessions LIMIT 1);";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) != 0;
    }

    /// <summary>Speichert eine abgeschlossene Abwesenheits-Sitzung und begrenzt die Tabelle auf die neuesten 50 Einträge.</summary>
    public void RecordIdleSession(long startTs, long endTs, long bytesIn, long bytesOut, string topApp)
    {
        if (endTs <= startTs) return;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO idle_sessions (start_ts, end_ts, bytes_in, bytes_out, top_app)
                    VALUES ($start, $end, $in, $out, $top);
                    """;
                ins.Parameters.AddWithValue("$start", startTs);
                ins.Parameters.AddWithValue("$end", endTs);
                ins.Parameters.AddWithValue("$in", Math.Max(0, bytesIn));
                ins.Parameters.AddWithValue("$out", Math.Max(0, bytesOut));
                ins.Parameters.AddWithValue("$top", topApp ?? string.Empty);
                ins.ExecuteNonQuery();
            }

            using (var prune = conn.CreateCommand())
            {
                prune.Transaction = tx;
                prune.CommandText = """
                    DELETE FROM idle_sessions
                    WHERE id NOT IN (SELECT id FROM idle_sessions ORDER BY end_ts DESC LIMIT 50);
                    """;
                prune.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>Liefert die zuletzt aufgezeichneten Abwesenheits-Sitzungen in absteigender zeitlicher Reihenfolge.</summary>
    public IReadOnlyList<IdleSessionDto> GetIdleSessions(int limit = 10)
    {
        var list = new List<IdleSessionDto>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, start_ts, end_ts, bytes_in, bytes_out, top_app
            FROM idle_sessions
            ORDER BY end_ts DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 50));

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long id = r.GetInt64(0);
            long s = r.GetInt64(1);
            long e = r.GetInt64(2);
            long bi = r.GetInt64(3);
            long bo = r.GetInt64(4);
            string top = r.IsDBNull(5) ? string.Empty : r.GetString(5);
            list.Add(new IdleSessionDto(id, s, e, Math.Max(0, e - s), bi, bo, bi + bo, top, IsOngoing: false));
        }
        return list;
    }

    /// <summary>Schnelle Summenabfrage (Gesamt, Extern, Lokal und Top-App) für Tray-Flyout und Abwesenheits-Tracker.</summary>
    public (long BytesIn, long BytesOut, long ExternalBytes, long LocalBytes, string TopApp) GetWindowQuickTotals(
        long fromTs,
        long toTs,
        IReadOnlyList<TrafficWriteRow>? pendingRows)
    {
        long fromMin = Math.Max(0, fromTs - (fromTs % 60));
        long fromHour = Math.Max(0, fromTs - (fromTs % 3600));
        long totalIn = 0, totalOut = 0, extBytes = 0, locBytes = 0;
        var appVol = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH unified AS (
                    SELECT app_name, bytes_in, bytes_out, is_local
                    FROM traffic_minute
                    WHERE ts_minute >= $fromMin AND ts_minute <= $to
                    UNION ALL
                    SELECT app_name, bytes_in, bytes_out, is_local
                    FROM traffic_hour
                    WHERE ts_hour >= $fromHour AND ts_hour <= $to
                )
                SELECT app_name, is_local, SUM(bytes_in), SUM(bytes_out)
                FROM unified
                GROUP BY app_name, is_local;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$fromHour", fromHour);
            cmd.Parameters.AddWithValue("$to", toTs);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string a = r.GetString(0);
                bool isLoc = r.GetInt64(1) != 0;
                long bi = r.GetInt64(2);
                long bo = r.GetInt64(3);
                long vol = bi + bo;
                totalIn += bi;
                totalOut += bo;
                if (isLoc) locBytes += vol;
                else extBytes += vol;
                appVol[a] = appVol.TryGetValue(a, out var cur) ? cur + vol : vol;
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > toTs) continue;
                long vol = row.BytesIn + row.BytesOut;
                if (vol <= 0) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                totalIn += row.BytesIn;
                totalOut += row.BytesOut;
                if (isLoc) locBytes += vol;
                else extBytes += vol;
                appVol[row.AppName] = appVol.TryGetValue(row.AppName, out var cur) ? cur + vol : vol;
            }
        }

        string topApp = string.Empty;
        long bestVol = 0;
        foreach (var kv in appVol)
        {
            if (kv.Value > bestVol) { bestVol = kv.Value; topApp = kv.Key; }
        }

        return (totalIn, totalOut, extBytes, locBytes, topApp);
    }

    /// <summary>Liefert die Top-N aktivsten Anwendungen im kurzen Zeitfenster für das Taskleisten-Mini-Flyout.</summary>
    public IReadOnlyList<(string AppName, long TotalBytes)> GetTopAppsQuick(
        long fromTs,
        long toTs,
        int limit,
        IReadOnlyList<TrafficWriteRow>? pendingRows)
    {
        long fromMin = Math.Max(0, fromTs - (fromTs % 60));
        var appVol = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT app_name, SUM(bytes_in + bytes_out)
                FROM traffic_minute
                WHERE ts_minute >= $fromMin AND ts_minute <= $to
                GROUP BY app_name;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$to", toTs);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                appVol[r.GetString(0)] = r.GetInt64(1);
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > toTs) continue;
                long vol = row.BytesIn + row.BytesOut;
                if (vol <= 0) continue;
                appVol[row.AppName] = appVol.TryGetValue(row.AppName, out var cur) ? cur + vol : vol;
            }
        }

        return appVol
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Take(Math.Clamp(limit, 1, 10))
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    /// <summary>Ermittelt das Upload-Volumen je Anwendung im 5-Minuten-Fenster für den Upload-Spike-Wächter.</summary>
    public Dictionary<string, long> GetRecentAppUploads(
        long fromTs,
        long toTs,
        IReadOnlyList<TrafficWriteRow>? pendingRows)
    {
        long fromMin = Math.Max(0, fromTs - (fromTs % 60));
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT app_name, SUM(bytes_out)
                FROM traffic_minute
                WHERE ts_minute >= $fromMin AND ts_minute <= $to
                GROUP BY app_name
                HAVING SUM(bytes_out) > 0;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$to", toTs);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result[r.GetString(0)] = r.GetInt64(1);
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > toTs || row.BytesOut <= 0) continue;
                result[row.AppName] = result.TryGetValue(row.AppName, out var cur) ? cur + row.BytesOut : row.BytesOut;
            }
        }

        return result;
    }


    private sealed class ChronicleBucketAccumulator(string Label, string FullLabel, long From, long To, bool IsToday = false, bool IsFuture = false)
    {
        public string Label { get; } = Label;
        public string FullLabel { get; } = FullLabel;
        public long From { get; } = From;
        public long To { get; } = To;
        public bool IsToday { get; } = IsToday;
        public bool IsFuture { get; } = IsFuture;
        public long BytesIn;
        public long BytesOut;
        public long ExternalBytes;
        public long LocalBytes;
        public Dictionary<string, long> AppTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class HeatmapCellAccumulator(int DayOfWeek, int Hour)
    {
        public int DayOfWeek { get; } = DayOfWeek;
        public int Hour { get; } = Hour;
        public long BytesIn;
        public long BytesOut;
        public long ExternalBytes;
        public long LocalBytes;
        public Dictionary<string, long> AppTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> HostTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class TreemapAppAccumulator
    {
        public long BytesIn;
        public long BytesOut;
        public long ExternalBytes;
        public long LocalBytes;
        public Dictionary<string, (long In, long Out, bool IsLocal)> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

}
