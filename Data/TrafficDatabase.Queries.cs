using Microsoft.Data.Sqlite;
using TrafficTrace.Models;
using TrafficTrace.Services;

namespace TrafficTrace.Data;

/// <summary>
/// Kernabfragen (Summary, Timeline, Sankey, App-Sparklines) inkl. 0-ms-RAM-Merge und _writeVersion-Scan-Caches.
/// </summary>
public sealed partial class TrafficDatabase
{
    // =========================================================
    // Abfragen (mit 0-ms-RAM-Merge, Basis-Domain-Gruppierung und Scope)
    // =========================================================

    /// <summary>Ermittelt den ältesten und neuesten vorhandenen Zeitstempel (Unix-Sekunden) über Minuten- und Stundentabelle.</summary>
    public (long MinTs, long MaxTs) GetTimeBounds()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MIN(min_ts), MAX(max_ts)
            FROM (
                SELECT MIN(ts_minute) AS min_ts, MAX(ts_minute) AS max_ts FROM traffic_minute
                UNION ALL
                SELECT MIN(ts_hour)   AS min_ts, MAX(ts_hour)   AS max_ts FROM traffic_hour
            );
            """;
        using var reader = cmd.ExecuteReader();
        if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1))
        {
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return (now - 3600, now);
    }

    /// <summary>Liefert die aktuelle Gesamtanzahl der Zeilen in traffic_minute.</summary>
    public long GetTotalMinuteRows()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM traffic_minute;";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>Sucht den zuletzt gespeicherten ausführbaren Dateipfad (.exe) einer Anwendung.</summary>
    public string? GetAppPath(string appName)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT app_path FROM app_metadata WHERE app_name = $app COLLATE NOCASE AND app_path <> '' LIMIT 1;";
        cmd.Parameters.AddWithValue("$app", appName);
        var result = cmd.ExecuteScalar() as string;
        if (!string.IsNullOrWhiteSpace(result)) return result;

        using var fallback = conn.CreateCommand();
        fallback.CommandText = "SELECT app_path FROM traffic_minute WHERE app_name = $app COLLATE NOCASE AND app_path <> '' ORDER BY ts_minute DESC LIMIT 1;";
        fallback.Parameters.AddWithValue("$app", appName);
        return fallback.ExecuteScalar() as string;
    }

    /// <summary>
    /// Berechnet die Haupt-Zusammenfassung für Listen-Ansicht und Tacho (Apps, Hosts, Gesamtsummen,
    /// 16-Slot-Sparklines und Vorperioden-Delta) inkl. 0-ms-Merge aus RAM-Puffer und SQLite-Scan-Cache.
    /// </summary>
    public SummaryResponse GetSummary(
        long from,
        long to,
        string? app,
        string? host,
        string? search,
        int limit,
        LiveRateDto liveRate,
        IReadOnlyList<TrafficWriteRow>? pendingRows = null,
        bool groupDomains = false,
        string? scope = null,
        IReadOnlyDictionary<string, string>? hostAliases = null,
        IReadOnlyList<SecondTrafficSample>? recentSeconds = null)
    {
        var normalizedFrom = Math.Max(0, from);
        var normalizedTo = Math.Max(normalizedFrom, to);
        var fromMin = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 60);
        var fromHour = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 3600);
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var normScope = TrafficScopeHelper.Normalize(scope);
        var clampedLimit = Math.Clamp(limit, 5, 250);
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var baseScan = GetOrLoadSummaryBaseScan(fromMin, fromHour, normalizedTo);
        var pairMap = new Dictionary<(string App, string Host), (long In, long Out, string Path, bool IsLocal)>(baseScan.Pairs.Length + (pendingRows?.Count ?? 0));
        var appMeta = new Dictionary<string, (string Path, long FirstSeen, long LastSeen)>(baseScan.AppMeta, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < baseScan.Pairs.Length; i++)
        {
            var p = baseScan.Pairs[i];
            if (searchRaw is not null && !MatchesSearchWithAliases(p.App, p.Host, searchRaw, hostAliases))
            {
                continue;
            }
            pairMap[(p.App, p.Host)] = (p.In, p.Out, p.Path, p.IsLocal);
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                if (searchRaw is not null && !MatchesSearchWithAliases(row.AppName, row.Host, searchRaw, hostAliases))
                {
                    continue;
                }

                bool rowLocal = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                var key = (row.AppName, row.Host);
                if (pairMap.TryGetValue(key, out var existing))
                {
                    var p = !string.IsNullOrEmpty(existing.Path) ? existing.Path : row.AppPath;
                    pairMap[key] = (existing.In + row.BytesIn, existing.Out + row.BytesOut, p, existing.IsLocal || rowLocal);
                }
                else
                {
                    pairMap[key] = (row.BytesIn, row.BytesOut, row.AppPath, rowLocal);
                }

                if (!appMeta.TryGetValue(row.AppName, out var m))
                {
                    appMeta[row.AppName] = (row.AppPath, row.TsMinute, row.TsMinute);
                }
                else
                {
                    appMeta[row.AppName] = (
                        !string.IsNullOrEmpty(m.Path) ? m.Path : row.AppPath,
                        m.FirstSeen > 0 ? Math.Min(m.FirstSeen, row.TsMinute) : row.TsMinute,
                        Math.Max(m.LastSeen, row.TsMinute));
                }
            }
        }

        // Gesamtsummen: bytesIn/bytesOut folgen dem aktiven Scope; ExternalBytes und LocalBytes zeigen stets die komplette Aufteilung im Zeitfenster
        long totalIn = 0, totalOut = 0;
        long totalExternal = 0, totalLocal = 0;

        var appAgg = new Dictionary<string, AppGroupAccumulator>(StringComparer.OrdinalIgnoreCase);
        var hostAgg = new Dictionary<string, HostGroupAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in pairMap)
        {
            var (a, rawHost) = kv.Key;
            var (bi, bo, path, isLoc) = kv.Value;
            var vol = bi + bo;
            if (vol <= 0) continue;

            var displayHost = groupDomains ? DomainGroupingHelper.GetBaseDomain(rawHost) : rawHost;

            bool matchesApp = appFilter is null || a.Equals(appFilter, StringComparison.OrdinalIgnoreCase);
            bool matchesHost = DomainGroupingHelper.MatchesHostFilter(rawHost, hostFilter, groupDomains);
            bool matchesScope = TrafficScopeHelper.Matches(isLoc, normScope);

            if (matchesApp && matchesHost)
            {
                if (isLoc) totalLocal += vol;
                else totalExternal += vol;

                if (matchesScope)
                {
                    totalIn += bi;
                    totalOut += bo;
                }
            }

            if (!matchesScope) continue;

            if (matchesHost)
            {
                if (!appAgg.TryGetValue(a, out var acc))
                {
                    acc = new AppGroupAccumulator { Path = path };
                    appAgg[a] = acc;
                }
                else if (string.IsNullOrEmpty(acc.Path) && !string.IsNullOrEmpty(path))
                {
                    acc.Path = path;
                }

                acc.BytesIn += bi;
                acc.BytesOut += bo;
                if (isLoc) acc.LocalBytes += vol;
                else acc.ExternalBytes += vol;
                acc.Hosts.Add(displayHost);
            }

            if (matchesApp)
            {
                if (!hostAgg.TryGetValue(displayHost, out var hAcc))
                {
                    hAcc = new HostGroupAccumulator();
                    hostAgg[displayHost] = hAcc;
                }

                hAcc.BytesIn += bi;
                hAcc.BytesOut += bo;
                if (isLoc) hAcc.IsLocal = true;
                hAcc.AppTotals[a] = hAcc.AppTotals.TryGetValue(a, out var av) ? av + vol : vol;

                if (groupDomains)
                {
                    hAcc.Subhosts[rawHost] = hAcc.Subhosts.TryGetValue(rawHost, out var sh)
                        ? (sh.In + bi, sh.Out + bo, sh.IsLocal || isLoc)
                        : (bi, bo, isLoc);
                }
            }
        }

        long appScopedTotalSum = 0;
        foreach (var kv in appAgg) appScopedTotalSum += kv.Value.BytesIn + kv.Value.BytesOut;

        var sparklines = appAgg.Count > 0
            ? BuildAppSparklines(normalizedFrom, normalizedTo, fromMin, fromHour, hostFilter, searchRaw, groupDomains, normScope, pendingRows, recentSeconds, hostAliases)
            : null;

        var apps = appAgg
            .Select(kv =>
            {
                var acc = kv.Value;
                var hasMeta = appMeta.TryGetValue(kv.Key, out var meta);
                var bestPath = !string.IsNullOrEmpty(acc.Path) ? acc.Path : (hasMeta ? meta.Path : string.Empty);
                var firstSeen = hasMeta ? meta.FirstSeen : 0L;
                var lastSeen = hasMeta ? meta.LastSeen : 0L;
                bool isNew = firstSeen > 0 && (nowUnix - firstSeen) <= 3600;
                long appTotal = acc.BytesIn + acc.BytesOut;
                double sharePct = appScopedTotalSum > 0 ? Math.Round(appTotal * 100.0 / appScopedTotalSum, 1) : 0.0;
                long[]? spark = (sparklines is not null && sparklines.TryGetValue(kv.Key, out var sp)) ? sp : null;

                return new AppTrafficDto(
                    AppName: kv.Key,
                    AppPath: bestPath,
                    BytesIn: acc.BytesIn,
                    BytesOut: acc.BytesOut,
                    TotalBytes: appTotal,
                    ExternalBytes: acc.ExternalBytes,
                    LocalBytes: acc.LocalBytes,
                    IsLocalOnly: acc.LocalBytes > 0 && acc.ExternalBytes == 0,
                    HostCount: acc.Hosts.Count,
                    FirstSeen: firstSeen,
                    LastSeen: lastSeen,
                    IsNew: isNew,
                    SharePercent: sharePct,
                    Sparkline: spark
                );
            })
            .OrderByDescending(x => x.TotalBytes)
            .ThenBy(x => x.AppName, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToList();

        var hosts = hostAgg
            .Select(kv =>
            {
                var acc = kv.Value;
                var primaryApp = acc.AppTotals
                    .OrderByDescending(x => x.Value)
                    .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .First().Key;

                IReadOnlyList<SubhostTrafficDto>? subhosts = null;
                int subhostCount = groupDomains ? acc.Subhosts.Count : 1;
                if (groupDomains && acc.Subhosts.Count > 1)
                {
                    subhosts = acc.Subhosts
                        .Select(s => new SubhostTrafficDto(
                            s.Key,
                            s.Value.In,
                            s.Value.Out,
                            s.Value.In + s.Value.Out,
                            s.Value.IsLocal,
                            ResolveDirectAlias(s.Key, hostAliases)))
                        .OrderByDescending(s => s.TotalBytes)
                        .Take(12)
                        .ToList();
                }

                var alias = ResolveHostAlias(kv.Key, groupDomains ? acc.Subhosts : null, hostAliases);

                return new HostTrafficDto(
                    Host: kv.Key,
                    PrimaryApp: primaryApp,
                    BytesIn: acc.BytesIn,
                    BytesOut: acc.BytesOut,
                    TotalBytes: acc.BytesIn + acc.BytesOut,
                    IsLocal: acc.IsLocal,
                    AppCount: acc.AppTotals.Count,
                    SubhostCount: subhostCount,
                    Subhosts: subhosts,
                    Alias: alias
                );
            })
            .OrderByDescending(x => x.TotalBytes)
            .ThenBy(x => x.Host, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToList();

        PreviousTotalsDto? previousTotals = null;
        long windowSpan = normalizedTo - normalizedFrom;
        if (normalizedFrom > 0 && windowSpan is >= 60 and <= 35L * 86400L)
        {
            long prevTo = normalizedFrom - 1;
            long prevFrom = Math.Max(0, prevTo - windowSpan);
            long prevFromMin = prevFrom <= 0 ? 0 : prevFrom - (prevFrom % 60);
            long prevFromHour = prevFrom <= 0 ? 0 : prevFrom - (prevFrom % 3600);
            var prevScan = GetOrLoadSummaryBaseScan(prevFromMin, prevFromHour, prevTo);

            long prevIn = 0, prevOut = 0;
            for (int i = 0; i < prevScan.Pairs.Length; i++)
            {
                var p = prevScan.Pairs[i];
                if (!TrafficScopeHelper.Matches(p.IsLocal, normScope)) continue;
                if (appFilter is not null && !p.App.Equals(appFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (!DomainGroupingHelper.MatchesHostFilter(p.Host, hostFilter, groupDomains)) continue;
                if (searchRaw is not null && !MatchesSearchWithAliases(p.App, p.Host, searchRaw, hostAliases)) continue;
                prevIn += p.In;
                prevOut += p.Out;
            }

            long prevTotal = prevIn + prevOut;
            long curTotal = totalIn + totalOut;
            double? deltaPct = prevTotal > 0 ? Math.Round((curTotal - prevTotal) * 100.0 / prevTotal, 1) : null;
            previousTotals = new PreviousTotalsDto(prevIn, prevOut, prevTotal, deltaPct);
        }

        return new SummaryResponse(
            From: normalizedFrom,
            To: normalizedTo,
            Scope: normScope,
            Totals: new TotalsDto(totalIn, totalOut, totalIn + totalOut, totalExternal, totalLocal),
            LiveRate: liveRate,
            Apps: apps,
            Hosts: hosts,
            PreviousTotals: previousTotals
        );
    }

    /// <summary>
    /// Erzeugt die zweifarbige Download-/Upload-Zeitreihe (optional zusätzlich nach Top-Apps gestapelt).
    /// Nutzt bei kurzen Zeiträumen (&lt;= 6 Min.) automatisch den sekundengenauen RAM-Ringpuffer.
    /// </summary>
    public TimelineResponse GetTimeline(
        long from,
        long to,
        string? app,
        string? host,
        string? search,
        int buckets,
        IReadOnlyList<TrafficWriteRow>? pendingRows = null,
        IReadOnlyList<SecondTrafficSample>? recentSeconds = null,
        long earliestRingTs = long.MaxValue,
        bool groupDomains = false,
        string? scope = null,
        IReadOnlyDictionary<string, string>? hostAliases = null,
        bool byApp = false,
        int topApps = 5)
    {
        var normalizedTo = to > 0 ? to : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var normalizedFrom = from > 0 && from < normalizedTo ? from : normalizedTo - 3600;
        var span = Math.Max(60, normalizedTo - normalizedFrom);

        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        bool hasAliasSearchMatch = HasAliasSearchMatch(searchRaw, hostAliases);
        var sqlSearchPattern = (searchRaw is null || hasAliasSearchMatch) ? null : $"%{EscapeSqlLike(searchRaw.ToLowerInvariant())}%";
        var normScope = TrafficScopeHelper.Normalize(scope);
        int scopeInt = normScope == TrafficScopeHelper.External ? 0 : (normScope == TrafficScopeHelper.Local ? 1 : -1);
        int clampedTopApps = Math.Clamp(topApps, 3, 8);

        if (span <= 360)
        {
            return BuildHighResTimeline(
                normalizedFrom, normalizedTo, appFilter, hostFilter, hostDotSuffix, searchRaw, sqlSearchPattern, hasAliasSearchMatch,
                pendingRows, recentSeconds, earliestRingTs, groupDomains, normScope, scopeInt, hostAliases, byApp, clampedTopApps);
        }

        var alignedFrom = normalizedFrom - (normalizedFrom % 60);
        var alignedTo = normalizedTo - (normalizedTo % 60);
        if (alignedTo <= alignedFrom) alignedTo = alignedFrom + 60;

        var clampedBuckets = Math.Clamp(buckets, 10, 360);
        var alignedSpan = alignedTo - alignedFrom;
        var rawStep = (long)Math.Ceiling((double)alignedSpan / clampedBuckets);
        long stepSeconds = rawStep <= 60
            ? 60
            : (rawStep < 3600 ? ((rawStep + 59) / 60) * 60 : ((rawStep + 3599) / 3600) * 3600);

        var fromHour = alignedFrom - (alignedFrom % 3600);
        var bucketData = new Dictionary<long, (long In, long Out)>();
        var appBucketData = byApp ? new Dictionary<string, Dictionary<long, long>>(StringComparer.OrdinalIgnoreCase) : null;

        void AddAppBucket(string appName, long bTs, long vol)
        {
            if (appBucketData is null || vol <= 0) return;
            if (!appBucketData.TryGetValue(appName, out var map))
            {
                map = new Dictionary<long, long>();
                appBucketData[appName] = map;
            }
            map[bTs] = map.TryGetValue(bTs, out var c) ? c + vol : vol;
        }

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            if (hasAliasSearchMatch)
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $to
                    )
                    SELECT
                        CASE
                            WHEN ts < $alignedFrom THEN $alignedFrom
                            ELSE ((ts - $alignedFrom) / $step) * $step + $alignedFrom
                        END AS bucket_ts,
                        app_name,
                        host,
                        SUM(bytes_in) AS bi,
                        SUM(bytes_out) AS bo
                    FROM unified
                    WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                      AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($scope = -1 OR is_local = $scope)
                    GROUP BY bucket_ts, app_name, host;
                    """;
                AddCommonParams(cmd, alignedFrom, fromHour, alignedTo + 59, appFilter, hostFilter, hostDotSuffix, null, scopeInt);
                cmd.Parameters.AddWithValue("$alignedFrom", alignedFrom);
                cmd.Parameters.AddWithValue("$step", stepSeconds);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bTs = r.GetInt64(0);
                    var a = r.GetString(1);
                    var h = r.GetString(2);
                    if (!MatchesSearchWithAliases(a, h, searchRaw, hostAliases)) continue;
                    var bi = r.GetInt64(3);
                    var bo = r.GetInt64(4);
                    bucketData[bTs] = bucketData.TryGetValue(bTs, out var cur) ? (cur.In + bi, cur.Out + bo) : (bi, bo);
                    if (byApp) AddAppBucket(a, bTs, bi + bo);
                }
            }
            else if (byApp)
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $to
                    )
                    SELECT
                        CASE
                            WHEN ts < $alignedFrom THEN $alignedFrom
                            ELSE ((ts - $alignedFrom) / $step) * $step + $alignedFrom
                        END AS bucket_ts,
                        app_name,
                        SUM(bytes_in) AS bi,
                        SUM(bytes_out) AS bo
                    FROM unified
                    WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                      AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                      AND ($scope = -1 OR is_local = $scope)
                    GROUP BY bucket_ts, app_name;
                    """;
                AddCommonParams(cmd, alignedFrom, fromHour, alignedTo + 59, appFilter, hostFilter, hostDotSuffix, sqlSearchPattern, scopeInt);
                cmd.Parameters.AddWithValue("$alignedFrom", alignedFrom);
                cmd.Parameters.AddWithValue("$step", stepSeconds);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var bTs = r.GetInt64(0);
                    var a = r.GetString(1);
                    var bi = r.GetInt64(2);
                    var bo = r.GetInt64(3);
                    bucketData[bTs] = bucketData.TryGetValue(bTs, out var cur) ? (cur.In + bi, cur.Out + bo) : (bi, bo);
                    AddAppBucket(a, bTs, bi + bo);
                }
            }
            else
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $to
                    )
                    SELECT
                        CASE
                            WHEN ts < $alignedFrom THEN $alignedFrom
                            ELSE ((ts - $alignedFrom) / $step) * $step + $alignedFrom
                        END AS bucket_ts,
                        SUM(bytes_in) AS bi,
                        SUM(bytes_out) AS bo
                    FROM unified
                    WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                      AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                      AND ($scope = -1 OR is_local = $scope)
                    GROUP BY bucket_ts
                    ORDER BY bucket_ts ASC;
                    """;
                AddCommonParams(cmd, alignedFrom, fromHour, alignedTo + 59, appFilter, hostFilter, hostDotSuffix, sqlSearchPattern, scopeInt);
                cmd.Parameters.AddWithValue("$alignedFrom", alignedFrom);
                cmd.Parameters.AddWithValue("$step", stepSeconds);

                using var r = cmd.ExecuteReader();
                while (r.Read()) bucketData[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < alignedFrom || row.TsMinute > alignedTo + 59) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                if (!TrafficScopeHelper.Matches(isLoc, normScope)) continue;
                if (!MatchesFilters(row.AppName, row.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;

                var bTs = ((row.TsMinute - alignedFrom) / stepSeconds) * stepSeconds + alignedFrom;
                if (bTs < alignedFrom) bTs = alignedFrom;

                bucketData[bTs] = bucketData.TryGetValue(bTs, out var cur)
                    ? (cur.In + row.BytesIn, cur.Out + row.BytesOut)
                    : (row.BytesIn, row.BytesOut);
                if (byApp) AddAppBucket(row.AppName, bTs, row.BytesIn + row.BytesOut);
            }
        }

        var points = new List<TimelinePointDto>();
        for (long ts = alignedFrom; ts <= alignedTo; ts += stepSeconds)
        {
            if (bucketData.TryGetValue(ts, out var vals)) points.Add(new TimelinePointDto(ts, vals.In, vals.Out));
            else points.Add(new TimelinePointDto(ts, 0, 0));
        }

        var appSeries = byApp ? BuildTimelineAppSeries(points, appBucketData, clampedTopApps) : null;
        return new TimelineResponse(alignedFrom, alignedTo, stepSeconds, points, appSeries);
    }

    /// <summary>Erzeugt eine sekundengenaue Zeitreihe durch Kombination von historischem SQLite-Abschnitt und RAM-Ringpuffer.</summary>
    private TimelineResponse BuildHighResTimeline(
        long from,
        long to,
        string? appFilter,
        string? hostFilter,
        string? hostDotSuffix,
        string? searchRaw,
        string? sqlSearchPattern,
        bool hasAliasSearchMatch,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        IReadOnlyList<SecondTrafficSample>? recentSeconds,
        long earliestRingTs,
        bool groupDomains,
        string normScope,
        int scopeInt,
        IReadOnlyDictionary<string, string>? hostAliases,
        bool byApp,
        int topApps)
    {
        const long step = 2;
        var alignedFrom = from - (from % step);
        var alignedTo = to - (to % step);
        if (alignedTo <= alignedFrom) alignedTo = alignedFrom + step;

        var bucketData = new Dictionary<long, (long In, long Out)>();
        var appBucketData = byApp ? new Dictionary<string, Dictionary<long, long>>(StringComparer.OrdinalIgnoreCase) : null;

        void AddAppBucket(string appName, long bTs, long vol)
        {
            if (appBucketData is null || vol <= 0) return;
            if (!appBucketData.TryGetValue(appName, out var map))
            {
                map = new Dictionary<long, long>();
                appBucketData[appName] = map;
            }
            map[bTs] = map.TryGetValue(bTs, out var c) ? c + vol : vol;
        }

        if (recentSeconds is { Count: > 0 })
        {
            foreach (var s in recentSeconds)
            {
                if (s.TsSecond < alignedFrom || s.TsSecond > alignedTo + step) continue;
                if (!TrafficScopeHelper.Matches(s.IsLocal, normScope)) continue;
                if (!MatchesFilters(s.AppName, s.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;

                var bTs = ((s.TsSecond - alignedFrom) / step) * step + alignedFrom;
                bucketData[bTs] = bucketData.TryGetValue(bTs, out var cur)
                    ? (cur.In + s.BytesIn, cur.Out + s.BytesOut)
                    : (s.BytesIn, s.BytesOut);
                if (byApp) AddAppBucket(s.AppName, bTs, s.BytesIn + s.BytesOut);
            }
        }

        if (earliestRingTs > alignedFrom)
        {
            var histEnd = Math.Min(alignedTo, earliestRingTs - 1);
            var fromMin = alignedFrom - (alignedFrom % 60);
            var minuteMap = new Dictionary<long, (long In, long Out)>();
            var minuteAppMap = byApp ? new Dictionary<(long TsMin, string App), long>() : null;

            using (var conn = OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                if (hasAliasSearchMatch)
                {
                    cmd.CommandText = """
                        SELECT ts_minute, app_name, host, SUM(bytes_in), SUM(bytes_out)
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                          AND ($app IS NULL OR app_name = $app COLLATE NOCASE)
                          AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                          AND ($scope = -1 OR is_local = $scope)
                        GROUP BY ts_minute, app_name, host;
                        """;
                    cmd.Parameters.AddWithValue("$fromMin", fromMin);
                    cmd.Parameters.AddWithValue("$to", histEnd);
                    cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$scope", scopeInt);

                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var tsM = r.GetInt64(0);
                        var a = r.GetString(1);
                        if (!MatchesSearchWithAliases(a, r.GetString(2), searchRaw, hostAliases)) continue;
                        var bi = r.GetInt64(3);
                        var bo = r.GetInt64(4);
                        minuteMap[tsM] = minuteMap.TryGetValue(tsM, out var cur) ? (cur.In + bi, cur.Out + bo) : (bi, bo);
                        if (minuteAppMap is not null)
                        {
                            var k = (tsM, a);
                            minuteAppMap[k] = minuteAppMap.TryGetValue(k, out var av) ? av + bi + bo : bi + bo;
                        }
                    }
                }
                else if (byApp)
                {
                    cmd.CommandText = """
                        SELECT ts_minute, app_name, SUM(bytes_in), SUM(bytes_out)
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                          AND ($app IS NULL OR app_name = $app COLLATE NOCASE)
                          AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                          AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                          AND ($scope = -1 OR is_local = $scope)
                        GROUP BY ts_minute, app_name;
                        """;
                    cmd.Parameters.AddWithValue("$fromMin", fromMin);
                    cmd.Parameters.AddWithValue("$to", histEnd);
                    cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$search", (object?)sqlSearchPattern ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$scope", scopeInt);

                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var tsM = r.GetInt64(0);
                        var a = r.GetString(1);
                        var bi = r.GetInt64(2);
                        var bo = r.GetInt64(3);
                        minuteMap[tsM] = minuteMap.TryGetValue(tsM, out var cur) ? (cur.In + bi, cur.Out + bo) : (bi, bo);
                        if (minuteAppMap is not null)
                        {
                            var k = (tsM, a);
                            minuteAppMap[k] = minuteAppMap.TryGetValue(k, out var av) ? av + bi + bo : bi + bo;
                        }
                    }
                }
                else
                {
                    cmd.CommandText = """
                        SELECT ts_minute, SUM(bytes_in), SUM(bytes_out)
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                          AND ($app IS NULL OR app_name = $app COLLATE NOCASE)
                          AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                          AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                          AND ($scope = -1 OR is_local = $scope)
                        GROUP BY ts_minute;
                        """;
                    cmd.Parameters.AddWithValue("$fromMin", fromMin);
                    cmd.Parameters.AddWithValue("$to", histEnd);
                    cmd.Parameters.AddWithValue("$app", (object?)appFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$search", (object?)sqlSearchPattern ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$scope", scopeInt);

                    using var r = cmd.ExecuteReader();
                    while (r.Read()) minuteMap[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
                }
            }

            if (pendingRows is { Count: > 0 })
            {
                foreach (var row in pendingRows)
                {
                    if (row.TsMinute < fromMin || row.TsMinute >= earliestRingTs) continue;
                    bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                    if (!TrafficScopeHelper.Matches(isLoc, normScope)) continue;
                    if (!MatchesFilters(row.AppName, row.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;
                    minuteMap[row.TsMinute] = minuteMap.TryGetValue(row.TsMinute, out var cur)
                        ? (cur.In + row.BytesIn, cur.Out + row.BytesOut)
                        : (row.BytesIn, row.BytesOut);
                    if (minuteAppMap is not null)
                    {
                        var k = (row.TsMinute, row.AppName);
                        minuteAppMap[k] = minuteAppMap.TryGetValue(k, out var av) ? av + row.BytesIn + row.BytesOut : row.BytesIn + row.BytesOut;
                    }
                }
            }

            long slotsPerMinute = 60 / step;
            foreach (var kv in minuteMap)
            {
                long minStart = kv.Key;
                long inPerSlot = kv.Value.In / slotsPerMinute;
                long outPerSlot = kv.Value.Out / slotsPerMinute;

                for (long t = minStart; t < minStart + 60; t += step)
                {
                    if (t < alignedFrom || t >= earliestRingTs || t > alignedTo) continue;
                    if (!bucketData.ContainsKey(t)) bucketData[t] = (inPerSlot, outPerSlot);
                }
            }

            if (minuteAppMap is not null)
            {
                foreach (var kv in minuteAppMap)
                {
                    long minStart = kv.Key.TsMin;
                    long volPerSlot = kv.Value / slotsPerMinute;
                    if (volPerSlot <= 0) continue;
                    for (long t = minStart; t < minStart + 60; t += step)
                    {
                        if (t < alignedFrom || t >= earliestRingTs || t > alignedTo) continue;
                        AddAppBucket(kv.Key.App, t, volPerSlot);
                    }
                }
            }
        }

        var points = new List<TimelinePointDto>();
        for (long ts = alignedFrom; ts <= alignedTo; ts += step)
        {
            if (bucketData.TryGetValue(ts, out var vals)) points.Add(new TimelinePointDto(ts, vals.In, vals.Out));
            else points.Add(new TimelinePointDto(ts, 0, 0));
        }

        var appSeries = byApp ? BuildTimelineAppSeries(points, appBucketData, topApps) : null;
        return new TimelineResponse(alignedFrom, alignedTo, step, points, appSeries);
    }

    /// <summary>Aggregiert Top-N-Anwendungen plus eine Sammelserie "Andere" für den gestapelten Timeline-Modus.</summary>
    private static IReadOnlyList<TimelineAppSeriesDto> BuildTimelineAppSeries(
        List<TimelinePointDto> points,
        Dictionary<string, Dictionary<long, long>>? appBucketData,
        int topApps)
    {
        if (appBucketData is null || appBucketData.Count == 0 || points.Count == 0)
            return Array.Empty<TimelineAppSeriesDto>();

        var ranked = appBucketData
            .Select(kv => (App: kv.Key, Map: kv.Value, Total: kv.Value.Values.Sum()))
            .Where(x => x.Total > 0)
            .OrderByDescending(x => x.Total)
            .ThenBy(x => x.App, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ranked.Count == 0) return Array.Empty<TimelineAppSeriesDto>();

        var result = new List<TimelineAppSeriesDto>(Math.Min(ranked.Count, topApps) + 1);
        int topCount = Math.Min(topApps, ranked.Count);

        for (int i = 0; i < topCount; i++)
        {
            var item = ranked[i];
            var vals = new long[points.Count];
            for (int p = 0; p < points.Count; p++)
            {
                if (item.Map.TryGetValue(points[p].Ts, out var v)) vals[p] = v;
            }
            result.Add(new TimelineAppSeriesDto(item.App, IsOther: false, item.Total, vals));
        }

        if (ranked.Count > topCount)
        {
            var otherVals = new long[points.Count];
            long otherTotal = 0;
            for (int i = topCount; i < ranked.Count; i++)
            {
                var item = ranked[i];
                otherTotal += item.Total;
                for (int p = 0; p < points.Count; p++)
                {
                    if (item.Map.TryGetValue(points[p].Ts, out var v)) otherVals[p] += v;
                }
            }
            if (otherTotal > 0)
            {
                result.Add(new TimelineAppSeriesDto("Sonstige", IsOther: true, otherTotal, otherVals));
            }
        }

        return result;
    }

    /// <summary>Aggregiert Top-Apps → Top-Hosts-Knoten und volumenproportionale Ströme für das D3-Sankey-Diagramm.</summary>
    public SankeyResponse GetSankey(
        long from,
        long to,
        string? app,
        string? host,
        string? search,
        int limit,
        IReadOnlyList<TrafficWriteRow>? pendingRows = null,
        bool groupDomains = false,
        string? scope = null,
        IReadOnlyDictionary<string, string>? hostAliases = null)
    {
        var normalizedFrom = Math.Max(0, from);
        var normalizedTo = Math.Max(normalizedFrom, to);
        var fromMin = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 60);
        var fromHour = normalizedFrom <= 0 ? 0 : normalizedFrom - (normalizedFrom % 3600);
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
        var searchRaw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        bool hasAliasSearchMatch = HasAliasSearchMatch(searchRaw, hostAliases);
        var sqlSearchPattern = (searchRaw is null || hasAliasSearchMatch) ? null : $"%{EscapeSqlLike(searchRaw.ToLowerInvariant())}%";
        var normScope = TrafficScopeHelper.Normalize(scope);
        int scopeInt = normScope == TrafficScopeHelper.External ? 0 : (normScope == TrafficScopeHelper.Local ? 1 : -1);

        var appLimit = Math.Clamp(limit, 5, 20);
        var hostLimit = Math.Clamp((int)Math.Round(appLimit * 1.6), 8, 30);

        var pairMap = new Dictionary<(string App, string Host), (long In, long Out, bool IsLocal)>();

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH unified AS (
                    SELECT ts_minute AS ts, app_name, host, bytes_in, bytes_out, is_local
                    FROM traffic_minute
                    WHERE ts_minute >= $fromMin AND ts_minute <= $to
                    UNION ALL
                    SELECT ts_hour AS ts, app_name, host, bytes_in, bytes_out, is_local
                    FROM traffic_hour
                    WHERE ts_hour >= $fromHour AND ts_hour <= $to
                )
                SELECT app_name, host, SUM(bytes_in) AS bi, SUM(bytes_out) AS bo, MAX(is_local) AS is_local
                FROM unified
                WHERE ($app IS NULL OR app_name = $app COLLATE NOCASE)
                  AND ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                  AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                  AND ($scope = -1 OR is_local = $scope)
                GROUP BY app_name, host
                HAVING (SUM(bytes_in) + SUM(bytes_out)) > 0;
                """;
            AddCommonParams(cmd, fromMin, fromHour, normalizedTo, appFilter, hostFilter, hostDotSuffix, sqlSearchPattern, scopeInt);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var a = r.GetString(0);
                var rawH = r.GetString(1);
                if (hasAliasSearchMatch && !MatchesSearchWithAliases(a, rawH, searchRaw, hostAliases)) continue;

                var h = groupDomains ? DomainGroupingHelper.GetBaseDomain(rawH) : rawH;
                var bi = r.GetInt64(2);
                var bo = r.GetInt64(3);
                bool isLoc = r.GetInt64(4) != 0 || IpClassifier.IsLocalHostNameOrIp(rawH);
                var key = (a, h);
                pairMap[key] = pairMap.TryGetValue(key, out var cur)
                    ? (cur.In + bi, cur.Out + bo, cur.IsLocal || isLoc)
                    : (bi, bo, isLoc);
            }
        }

        if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                if (!TrafficScopeHelper.Matches(isLoc, normScope)) continue;
                if (!MatchesFilters(row.AppName, row.Host, appFilter, hostFilter, searchRaw, groupDomains, hostAliases)) continue;

                var h = groupDomains ? DomainGroupingHelper.GetBaseDomain(row.Host) : row.Host;
                var key = (row.AppName, h);
                pairMap[key] = pairMap.TryGetValue(key, out var cur)
                    ? (cur.In + row.BytesIn, cur.Out + row.BytesOut, cur.IsLocal || isLoc)
                    : (row.BytesIn, row.BytesOut, isLoc);
            }
        }

        if (pairMap.Count == 0)
        {
            return new SankeyResponse(normalizedFrom, normalizedTo, Array.Empty<SankeyNodeDto>(), Array.Empty<SankeyLinkDto>());
        }

        var pairs = pairMap
            .Select(kv => (App: kv.Key.App, Host: kv.Key.Host, In: kv.Value.In, Out: kv.Value.Out, IsLocal: kv.Value.IsLocal))
            .OrderByDescending(p => p.In + p.Out)
            .ToList();

        var topApps = pairs
            .GroupBy(p => p.App)
            .Select(g => new { App = g.Key, Total = g.Sum(x => x.In + x.Out) })
            .OrderByDescending(x => x.Total)
            .Take(appLimit)
            .Select(x => x.App)
            .ToHashSet(StringComparer.Ordinal);

        var filteredByApp = pairs.Where(p => topApps.Contains(p.App)).ToList();

        var topHosts = filteredByApp
            .GroupBy(p => p.Host)
            .Select(g => new { Host = g.Key, Total = g.Sum(x => x.In + x.Out) })
            .OrderByDescending(x => x.Total)
            .Take(hostLimit)
            .Select(x => x.Host)
            .ToHashSet(StringComparer.Ordinal);

        var selectedPairs = filteredByApp
            .Where(p => topHosts.Contains(p.Host))
            .OrderByDescending(p => p.In + p.Out)
            .Take(48)
            .ToList();

        var appTotals = new Dictionary<string, (long In, long Out, long LocalBytes)>(StringComparer.Ordinal);
        var hostTotals = new Dictionary<string, (long In, long Out, bool IsLocal, long LocalBytes)>(StringComparer.Ordinal);
        var links = new List<SankeyLinkDto>(selectedPairs.Count);

        foreach (var p in selectedPairs)
        {
            var value = p.In + p.Out;
            if (value <= 0) continue;

            var hostAlias = ResolveDirectAlias(p.Host, hostAliases);
            links.Add(new SankeyLinkDto(
                Source: $"app:{p.App}",
                Target: $"host:{p.Host}",
                Value: value,
                BytesIn: p.In,
                BytesOut: p.Out,
                AppName: p.App,
                HostName: p.Host,
                IsLocal: p.IsLocal,
                HostAlias: hostAlias
            ));

            var locDelta = p.IsLocal ? value : 0L;
            appTotals[p.App] = appTotals.TryGetValue(p.App, out var a)
                ? (a.In + p.In, a.Out + p.Out, a.LocalBytes + locDelta)
                : (p.In, p.Out, locDelta);

            hostTotals[p.Host] = hostTotals.TryGetValue(p.Host, out var h)
                ? (h.In + p.In, h.Out + p.Out, h.IsLocal || p.IsLocal, h.LocalBytes + locDelta)
                : (p.In, p.Out, p.IsLocal, locDelta);
        }

        var nodes = new List<SankeyNodeDto>(appTotals.Count + hostTotals.Count);
        foreach (var kv in appTotals.OrderByDescending(x => x.Value.In + x.Value.Out))
        {
            var tot = kv.Value.In + kv.Value.Out;
            nodes.Add(new SankeyNodeDto($"app:{kv.Key}", kv.Key, "app", kv.Value.In, kv.Value.Out, tot, kv.Value.LocalBytes == tot && tot > 0, kv.Value.LocalBytes, Alias: null));
        }
        foreach (var kv in hostTotals.OrderByDescending(x => x.Value.In + x.Value.Out))
        {
            var tot = kv.Value.In + kv.Value.Out;
            var hostAlias = ResolveDirectAlias(kv.Key, hostAliases);
            nodes.Add(new SankeyNodeDto($"host:{kv.Key}", kv.Key, "host", kv.Value.In, kv.Value.Out, tot, kv.Value.IsLocal, kv.Value.LocalBytes, Alias: hostAlias));
        }

        return new SankeyResponse(normalizedFrom, normalizedTo, nodes, links);
    }


    // =========================================================
    // 16-Slot-App-Sparklines und _writeVersion-RAM-Scan-Caches
    // =========================================================

    /// <summary>Berechnet kompakte 16-Slot-Verlaufskurven pro App für die Listen-Ansicht (RAM-gecacht je _writeVersion).</summary>
    private Dictionary<string, long[]> BuildAppSparklines(
        long normalizedFrom,
        long normalizedTo,
        long fromMin,
        long fromHour,
        string? hostFilter,
        string? searchRaw,
        bool groupDomains,
        string normScope,
        IReadOnlyList<TrafficWriteRow>? pendingRows,
        IReadOnlyList<SecondTrafficSample>? recentSeconds,
        IReadOnlyDictionary<string, string>? hostAliases)
    {
        const int slots = 16;
        bool isUnfiltered = hostFilter is null && searchRaw is null;
        bool isShortWindow = normalizedFrom > 0 && (normalizedTo - normalizedFrom) <= 360;

        long sparkFrom;
        long sparkSpan;
        var result = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);

        void AddToResult(string appName, int slot, long vol)
        {
            if (vol <= 0) return;
            if (!result.TryGetValue(appName, out var arr))
            {
                arr = new long[slots];
                result[appName] = arr;
            }
            arr[slot] += vol;
        }

        if (isUnfiltered && !isShortWindow)
        {
            var cached = GetOrLoadUnfilteredSparklineScan(normalizedFrom, fromMin, fromHour, normalizedTo);
            sparkFrom = cached.SparkFrom;
            sparkSpan = cached.SparkSpan;

            foreach (var kv in cached.ByApp)
            {
                var arr = new long[slots];
                bool any = false;
                for (int i = 0; i < slots; i++)
                {
                    long v = normScope switch
                    {
                        TrafficScopeHelper.External => kv.Value.ExternalSlots[i],
                        TrafficScopeHelper.Local => kv.Value.LocalSlots[i],
                        _ => kv.Value.ExternalSlots[i] + kv.Value.LocalSlots[i]
                    };
                    if (v > 0) { arr[i] = v; any = true; }
                }
                if (any) result[kv.Key] = arr;
            }
        }
        else
        {
            sparkFrom = normalizedFrom > 0 ? normalizedFrom : GetTimeBounds().MinTs;
            if (sparkFrom >= normalizedTo) sparkFrom = normalizedTo - 60;
            sparkSpan = Math.Max(1, normalizedTo - sparkFrom + 1);

            var hostDotSuffix = (groupDomains && hostFilter is not null) ? $"%.{EscapeSqlLike(hostFilter)}" : null;
            bool hasAliasSearchMatch = HasAliasSearchMatch(searchRaw, hostAliases);
            var sqlSearchPattern = (searchRaw is null || hasAliasSearchMatch) ? null : $"%{EscapeSqlLike(searchRaw.ToLowerInvariant())}%";
            int scopeInt = normScope == TrafficScopeHelper.External ? 0 : (normScope == TrafficScopeHelper.Local ? 1 : -1);

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            if (hasAliasSearchMatch)
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, host, (bytes_in + bytes_out) AS vol, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, host, (bytes_in + bytes_out) AS vol, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $to
                    )
                    SELECT app_name, host, MIN(15, MAX(0, CAST(((ts - $sparkFrom) * 16) / $sparkSpan AS INTEGER))) AS slot, SUM(vol)
                    FROM unified
                    WHERE ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($scope = -1 OR is_local = $scope)
                    GROUP BY app_name, host, slot;
                    """;
                cmd.Parameters.AddWithValue("$fromMin", fromMin);
                cmd.Parameters.AddWithValue("$fromHour", fromHour);
                cmd.Parameters.AddWithValue("$to", normalizedTo);
                cmd.Parameters.AddWithValue("$sparkFrom", sparkFrom);
                cmd.Parameters.AddWithValue("$sparkSpan", sparkSpan);
                cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$scope", scopeInt);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var a = r.GetString(0);
                    if (!MatchesSearchWithAliases(a, r.GetString(1), searchRaw, hostAliases)) continue;
                    AddToResult(a, r.GetInt32(2), r.GetInt64(3));
                }
            }
            else
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, host, (bytes_in + bytes_out) AS vol, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $to
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, host, (bytes_in + bytes_out) AS vol, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $to
                    )
                    SELECT app_name, MIN(15, MAX(0, CAST(((ts - $sparkFrom) * 16) / $sparkSpan AS INTEGER))) AS slot, SUM(vol)
                    FROM unified
                    WHERE ($host IS NULL OR host = $host COLLATE NOCASE OR ($hostSuffix IS NOT NULL AND host LIKE $hostSuffix ESCAPE '\' COLLATE NOCASE))
                      AND ($search IS NULL OR LOWER(app_name) LIKE $search ESCAPE '\' OR LOWER(host) LIKE $search ESCAPE '\')
                      AND ($scope = -1 OR is_local = $scope)
                    GROUP BY app_name, slot;
                    """;
                cmd.Parameters.AddWithValue("$fromMin", fromMin);
                cmd.Parameters.AddWithValue("$fromHour", fromHour);
                cmd.Parameters.AddWithValue("$to", normalizedTo);
                cmd.Parameters.AddWithValue("$sparkFrom", sparkFrom);
                cmd.Parameters.AddWithValue("$sparkSpan", sparkSpan);
                cmd.Parameters.AddWithValue("$host", (object?)hostFilter ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hostSuffix", (object?)hostDotSuffix ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$search", (object?)sqlSearchPattern ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$scope", scopeInt);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    AddToResult(r.GetString(0), r.GetInt32(1), r.GetInt64(2));
                }
            }
        }

        int SlotFor(long ts) => (int)Math.Clamp(((ts - sparkFrom) * slots) / sparkSpan, 0, slots - 1);

        if (isShortWindow && recentSeconds is { Count: > 0 })
        {
            foreach (var s in recentSeconds)
            {
                if (s.TsSecond < sparkFrom || s.TsSecond > normalizedTo) continue;
                if (!TrafficScopeHelper.Matches(s.IsLocal, normScope)) continue;
                if (!MatchesFilters(s.AppName, s.Host, null, hostFilter, searchRaw, groupDomains, hostAliases)) continue;
                AddToResult(s.AppName, SlotFor(s.TsSecond), s.BytesIn + s.BytesOut);
            }
        }
        else if (pendingRows is { Count: > 0 })
        {
            foreach (var row in pendingRows)
            {
                if (row.TsMinute < fromMin || row.TsMinute > normalizedTo) continue;
                bool isLoc = row.IsLocal || IpClassifier.IsLocalHostNameOrIp(row.Host);
                if (!TrafficScopeHelper.Matches(isLoc, normScope)) continue;
                if (!MatchesFilters(row.AppName, row.Host, null, hostFilter, searchRaw, groupDomains, hostAliases)) continue;
                AddToResult(row.AppName, SlotFor(row.TsMinute), row.BytesIn + row.BytesOut);
            }
        }

        return result;
    }

    /// <summary>Lädt oder cached den ungefilterten 16-Slot-Sparkline-Scan aus SQLite anhand der aktuellen _writeVersion.</summary>
    private SparklineCacheEntry GetOrLoadUnfilteredSparklineScan(long normalizedFrom, long fromMin, long fromHour, long normalizedTo)
    {
        var toMin = normalizedTo - (normalizedTo % 60);
        var ver = Volatile.Read(ref _writeVersion);
        var key = new SummaryScanCacheKey(ver, fromMin, fromHour, toMin);

        lock (_sparklineCacheLock)
        {
            for (int i = 0; i < _sparklineCache.Count; i++)
            {
                if (_sparklineCache[i].Key == key) return _sparklineCache[i];
            }
        }

        long sparkFrom = normalizedFrom > 0 ? normalizedFrom : GetTimeBounds().MinTs;
        if (sparkFrom >= normalizedTo) sparkFrom = normalizedTo - 60;
        var byApp = new Dictionary<string, (long[] ExternalSlots, long[] LocalSlots)>(StringComparer.OrdinalIgnoreCase);
        long sparkSpan = Math.Max(1, toMin - sparkFrom + 60);

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH unified AS (
                    SELECT ts_minute AS ts, app_name, (bytes_in + bytes_out) AS vol, is_local
                    FROM traffic_minute
                    WHERE ts_minute >= $fromMin AND ts_minute <= $toMin
                    UNION ALL
                    SELECT ts_hour AS ts, app_name, (bytes_in + bytes_out) AS vol, is_local
                    FROM traffic_hour
                    WHERE ts_hour >= $fromHour AND ts_hour <= $toMin
                )
                SELECT app_name, is_local, MIN(15, MAX(0, CAST(((ts - $sparkFrom) * 16) / $sparkSpan AS INTEGER))) AS slot, SUM(vol)
                FROM unified
                GROUP BY app_name, is_local, slot;
                """;
            cmd.Parameters.AddWithValue("$fromMin", fromMin);
            cmd.Parameters.AddWithValue("$fromHour", fromHour);
            cmd.Parameters.AddWithValue("$toMin", toMin);
            cmd.Parameters.AddWithValue("$sparkFrom", sparkFrom);
            cmd.Parameters.AddWithValue("$sparkSpan", sparkSpan);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var a = r.GetString(0);
                bool isLoc = r.GetInt64(1) != 0;
                int slot = r.GetInt32(2);
                long vol = r.GetInt64(3);
                if (!byApp.TryGetValue(a, out var pair))
                {
                    pair = (new long[16], new long[16]);
                    byApp[a] = pair;
                }
                if (isLoc) pair.LocalSlots[slot] += vol;
                else pair.ExternalSlots[slot] += vol;
            }
        }

        var entry = new SparklineCacheEntry(key, sparkFrom, sparkSpan, byApp);
        lock (_sparklineCacheLock)
        {
            if (_sparklineCache.Count >= 2) _sparklineCache.RemoveAt(0);
            _sparklineCache.Add(entry);
        }
        return entry;
    }

    /// <summary>Lädt oder cached den rohen SQLite-Basis-Scan für Summary und Treemap (LRU mit bis zu 4 Zeitfenstern).</summary>
    private SummaryScanCacheEntry GetOrLoadSummaryBaseScan(long fromMin, long fromHour, long normalizedTo)
    {
        var toMin = normalizedTo - (normalizedTo % 60);
        var ver = Volatile.Read(ref _writeVersion);
        var key = new SummaryScanCacheKey(ver, fromMin, fromHour, toMin);

        lock (_summaryCacheLock)
        {
            for (int i = 0; i < _summaryCache.Count; i++)
            {
                if (_summaryCache[i].Key == key)
                {
                    return _summaryCache[i];
                }
            }
        }

        var pairs = new List<CachedSummaryPair>(256);
        var appMeta = new Dictionary<string, (string Path, long FirstSeen, long LastSeen)>(StringComparer.OrdinalIgnoreCase);

        using (var conn = OpenConnection())
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    WITH unified AS (
                        SELECT ts_minute AS ts, app_name, app_path, host, bytes_in, bytes_out, is_local
                        FROM traffic_minute
                        WHERE ts_minute >= $fromMin AND ts_minute <= $toMin
                        UNION ALL
                        SELECT ts_hour AS ts, app_name, app_path, host, bytes_in, bytes_out, is_local
                        FROM traffic_hour
                        WHERE ts_hour >= $fromHour AND ts_hour <= $toMin
                    )
                    SELECT app_name, host, SUM(bytes_in) AS bi, SUM(bytes_out) AS bo, MAX(app_path) AS app_path, MAX(is_local) AS is_local
                    FROM unified
                    GROUP BY app_name, host
                    HAVING (SUM(bytes_in) + SUM(bytes_out)) > 0;
                    """;
                cmd.Parameters.AddWithValue("$fromMin", fromMin);
                cmd.Parameters.AddWithValue("$fromHour", fromHour);
                cmd.Parameters.AddWithValue("$toMin", toMin);

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var a = r.GetString(0);
                    var h = r.GetString(1);
                    var bi = r.GetInt64(2);
                    var bo = r.GetInt64(3);
                    var path = r.IsDBNull(4) ? string.Empty : r.GetString(4);
                    bool isLoc = r.GetInt64(5) != 0 || IpClassifier.IsLocalHostNameOrIp(h);
                    pairs.Add(new CachedSummaryPair(a, h, bi, bo, path, isLoc));
                }
            }

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.CommandText = "SELECT app_name, app_path, first_seen, last_seen FROM app_metadata;";
                using var r = metaCmd.ExecuteReader();
                while (r.Read())
                {
                    appMeta[r.GetString(0)] = (
                        r.IsDBNull(1) ? string.Empty : r.GetString(1),
                        r.GetInt64(2),
                        r.GetInt64(3)
                    );
                }
            }
        }

        var entry = new SummaryScanCacheEntry(key, pairs.ToArray(), appMeta);

        lock (_summaryCacheLock)
        {
            // Bis zu 4 aktuelle SQLite-Scans (aktuelles + Vergleichs-Zeitfenster) vorhalten, um den RAM-Bedarf eng zu begrenzen
            if (_summaryCache.Count >= 4)
            {
                _summaryCache.RemoveAt(0);
            }
            _summaryCache.Add(entry);
        }

        return entry;
    }


    private sealed class AppGroupAccumulator
    {
        public string Path = string.Empty;
        public long BytesIn;
        public long BytesOut;
        public long ExternalBytes;
        public long LocalBytes;
        public HashSet<string> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class HostGroupAccumulator
    {
        public long BytesIn;
        public long BytesOut;
        public bool IsLocal;
        public Dictionary<string, long> AppTotals { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, (long In, long Out, bool IsLocal)> Subhosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

}
