using System.Collections.Concurrent;
using System.Threading.Channels;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Zentraler Echtzeit-Traffic-Aggregator:
/// Sammelt eingehende Events im RAM (Minuten-Buckets für periodische SQLite-Flushes sowie
/// sekundengenauer 360-Sekunden-Ringpuffer für hochauflösende Timelines) und sendet jede Sekunde
/// Live-Raten über Server-Sent Events an alle verbundenen Browser-Clients.
/// Hinweis zur Lock-Trennung: _bucketLock schützt Minuten-Buckets, _liveLock schützt Live-Sekunden-Daten;
/// beide Locks werden niemals verschachtelt erworben (deadlock-frei).
/// </summary>
public sealed class TrafficAggregator : BackgroundService
{
    private const int RingBufferWindowSeconds = 360;

    private readonly TrafficDatabase _db;
    private readonly SettingsService _settings;
    private readonly ILogger<TrafficAggregator> _logger;

    private volatile bool _isPaused;
    public bool IsPaused => _isPaused;

    private readonly object _bucketLock = new();
    private Dictionary<TrafficBucketKey, TrafficBucketDelta> _pendingBuckets = new();

    private readonly object _liveLock = new();
    private long _secExtIn;
    private long _secExtOut;
    private long _secLocIn;
    private long _secLocOut;
    private Dictionary<string, (long In, long Out, long LocIn, long LocOut)> _secByApp = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, (long In, long Out, long LocIn, long LocOut)> _secByHost = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(string App, string Host), (long In, long Out, bool IsLocal)> _secByPair = new();
    private readonly List<SecondTrafficSample> _recentSeconds = new(2048);

    private static readonly Dictionary<string, LiveEntryRateDto> EmptyEntryRates = new(StringComparer.OrdinalIgnoreCase);

    private volatile LiveTickDto _latestTick = new(
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        false,
        0, 0, 0, 0, 0, 0,
        EmptyEntryRates,
        EmptyEntryRates
    );

    private readonly ConcurrentDictionary<Guid, Channel<LiveTickDto>> _sseClients = new();
    private DateTimeOffset _lastFlush = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastCheckpoint = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastCompaction = DateTimeOffset.UtcNow;

    public TrafficAggregator(TrafficDatabase db, SettingsService settings, ILogger<TrafficAggregator> logger)
    {
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Pausiert oder setzt die Erfassung fort (beim Pausieren werden ausstehende Buckets sofort geflusht).</summary>
    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        if (paused) FlushNow();
        PublishLiveTick();
    }

    /// <summary>Erfasst ein einzelnes Traffic-Ereignis (u. a. vom Mock-Simulator oder in Tests).</summary>
    public void RecordTraffic(
        string appName,
        string appPath,
        string host,
        long bytesIn,
        long bytesOut,
        bool isLocal = false,
        long? unixTimestamp = null,
        bool isLocalVerified = false)
    {
        if (_isPaused || (bytesIn <= 0 && bytesOut <= 0)) return;

        var safeApp = string.IsNullOrWhiteSpace(appName) ? "Unknown" : appName.Trim();
        var safeHost = string.IsNullOrWhiteSpace(host) ? "unknown" : host.Trim();

        if (_settings.IsIgnored(safeApp, safeHost)) return;

        bool resolvedLocal = isLocalVerified ? isLocal : (isLocal || IpClassifier.IsLocalHostNameOrIp(safeHost));
        var nowTs = unixTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tsMinute = nowTs - (nowTs % 60);

        lock (_bucketLock)
        {
            var key = new TrafficBucketKey(tsMinute, safeApp, safeHost);
            if (!_pendingBuckets.TryGetValue(key, out var delta))
            {
                delta = new TrafficBucketDelta { AppPath = appPath ?? string.Empty, IsLocal = resolvedLocal };
                _pendingBuckets[key] = delta;
            }
            else
            {
                if (string.IsNullOrEmpty(delta.AppPath) && !string.IsNullOrEmpty(appPath))
                    delta.AppPath = appPath;
                if (resolvedLocal)
                    delta.IsLocal = true;
            }

            delta.BytesIn += bytesIn;
            delta.BytesOut += bytesOut;
        }

        lock (_liveLock)
        {
            long locIn = resolvedLocal ? bytesIn : 0L;
            long locOut = resolvedLocal ? bytesOut : 0L;

            if (resolvedLocal)
            {
                _secLocIn += bytesIn;
                _secLocOut += bytesOut;
            }
            else
            {
                _secExtIn += bytesIn;
                _secExtOut += bytesOut;
            }

            _secByApp[safeApp] = _secByApp.TryGetValue(safeApp, out var a)
                ? (a.In + bytesIn, a.Out + bytesOut, a.LocIn + locIn, a.LocOut + locOut)
                : (bytesIn, bytesOut, locIn, locOut);

            _secByHost[safeHost] = _secByHost.TryGetValue(safeHost, out var h)
                ? (h.In + bytesIn, h.Out + bytesOut, h.LocIn + locIn, h.LocOut + locOut)
                : (bytesIn, bytesOut, locIn, locOut);

            var pairKey = (safeApp, safeHost);
            _secByPair[pairKey] = _secByPair.TryGetValue(pairKey, out var p)
                ? (p.In + bytesIn, p.Out + bytesOut, p.IsLocal || resolvedLocal)
                : (bytesIn, bytesOut, resolvedLocal);
        }
    }

    /// <summary>
    /// Batch-Übernahme aus dem 250ms ETW-Micro-Buffer: nur je 1 Lock auf _bucketLock und _liveLock pro Batch.
    /// </summary>
    public void RecordBatch(IReadOnlyList<TrafficMicroRecord> batch, long? unixTimestamp = null)
    {
        if (_isPaused || batch.Count == 0) return;

        var nowTs = unixTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tsMinute = nowTs - (nowTs % 60);

        // Ignorierte Einträge vor dem Erwerben der Locks aussortieren
        List<(string App, string Path, string Host, long In, long Out, bool IsLocal)>? accepted = null;
        for (int i = 0; i < batch.Count; i++)
        {
            var r = batch[i];
            if (r.BytesIn <= 0 && r.BytesOut <= 0) continue;
            var safeApp = string.IsNullOrWhiteSpace(r.AppName) ? "Unknown" : r.AppName.Trim();
            var safeHost = string.IsNullOrWhiteSpace(r.Host) ? "unknown" : r.Host.Trim();
            if (_settings.IsIgnored(safeApp, safeHost)) continue;

            accepted ??= new List<(string, string, string, long, long, bool)>(batch.Count);
            accepted.Add((safeApp, r.AppPath ?? string.Empty, safeHost, r.BytesIn, r.BytesOut, r.IsLocal));
        }

        if (accepted is null || accepted.Count == 0) return;

        lock (_bucketLock)
        {
            for (int i = 0; i < accepted.Count; i++)
            {
                var item = accepted[i];
                var key = new TrafficBucketKey(tsMinute, item.App, item.Host);
                if (!_pendingBuckets.TryGetValue(key, out var delta))
                {
                    delta = new TrafficBucketDelta { AppPath = item.Path, IsLocal = item.IsLocal };
                    _pendingBuckets[key] = delta;
                }
                else
                {
                    if (string.IsNullOrEmpty(delta.AppPath) && !string.IsNullOrEmpty(item.Path))
                        delta.AppPath = item.Path;
                    if (item.IsLocal)
                        delta.IsLocal = true;
                }

                delta.BytesIn += item.In;
                delta.BytesOut += item.Out;
            }
        }

        lock (_liveLock)
        {
            for (int i = 0; i < accepted.Count; i++)
            {
                var item = accepted[i];
                long locIn = item.IsLocal ? item.In : 0L;
                long locOut = item.IsLocal ? item.Out : 0L;

                if (item.IsLocal)
                {
                    _secLocIn += item.In;
                    _secLocOut += item.Out;
                }
                else
                {
                    _secExtIn += item.In;
                    _secExtOut += item.Out;
                }

                _secByApp[item.App] = _secByApp.TryGetValue(item.App, out var a)
                    ? (a.In + item.In, a.Out + item.Out, a.LocIn + locIn, a.LocOut + locOut)
                    : (item.In, item.Out, locIn, locOut);

                _secByHost[item.Host] = _secByHost.TryGetValue(item.Host, out var h)
                    ? (h.In + item.In, h.Out + item.Out, h.LocIn + locIn, h.LocOut + locOut)
                    : (item.In, item.Out, locIn, locOut);

                var pairKey = (item.App, item.Host);
                _secByPair[pairKey] = _secByPair.TryGetValue(pairKey, out var p)
                    ? (p.In + item.In, p.Out + item.Out, p.IsLocal || item.IsLocal)
                    : (item.In, item.Out, item.IsLocal);
            }
        }
    }

    /// <summary>
    /// Schreibt eine rohe IP-Adresse im noch ungeschriebenen RAM-Puffer und im Live-Ringpuffer
    /// nachträglich auf den frisch aufgelösten Hostnamen um (unter Beachtung der Ignorierliste).
    /// </summary>
    public void UpgradeIpToHost(string rawIp, string resolvedHost)
    {
        if (string.IsNullOrWhiteSpace(rawIp) || string.IsNullOrWhiteSpace(resolvedHost)) return;
        if (rawIp.Equals(resolvedHost, StringComparison.OrdinalIgnoreCase)) return;

        bool ipWasLocal = IpClassifier.IsLocalHostNameOrIp(rawIp) || IpClassifier.IsLocalHostNameOrIp(resolvedHost);

        lock (_bucketLock)
        {
            List<TrafficBucketKey>? matchingKeys = null;
            foreach (var key in _pendingBuckets.Keys)
            {
                if (key.Host.Equals(rawIp, StringComparison.OrdinalIgnoreCase))
                {
                    matchingKeys ??= [];
                    matchingKeys.Add(key);
                }
            }

            if (matchingKeys is not null)
            {
                foreach (var oldKey in matchingKeys)
                {
                    if (!_pendingBuckets.Remove(oldKey, out var oldDelta)) continue;
                    if (_settings.IsIgnored(oldKey.AppName, resolvedHost)) continue;

                    oldDelta.IsLocal = oldDelta.IsLocal || ipWasLocal;
                    var newKey = oldKey with { Host = resolvedHost };
                    if (_pendingBuckets.TryGetValue(newKey, out var target))
                    {
                        target.BytesIn += oldDelta.BytesIn;
                        target.BytesOut += oldDelta.BytesOut;
                        target.IsLocal = target.IsLocal || oldDelta.IsLocal;
                        if (string.IsNullOrEmpty(target.AppPath) && !string.IsNullOrEmpty(oldDelta.AppPath))
                            target.AppPath = oldDelta.AppPath;
                    }
                    else
                    {
                        _pendingBuckets[newKey] = oldDelta;
                    }
                }
            }
        }

        lock (_liveLock)
        {
            for (int i = _recentSeconds.Count - 1; i >= 0; i--)
            {
                var s = _recentSeconds[i];
                if (s.Host.Equals(rawIp, StringComparison.OrdinalIgnoreCase))
                {
                    if (_settings.IsIgnored(s.AppName, resolvedHost))
                    {
                        _recentSeconds.RemoveAt(i);
                    }
                    else
                    {
                        _recentSeconds[i] = s with { Host = resolvedHost, IsLocal = s.IsLocal || ipWasLocal };
                    }
                }
            }

            List<(string App, string Host)>? matchingPairs = null;
            foreach (var key in _secByPair.Keys)
            {
                if (key.Host.Equals(rawIp, StringComparison.OrdinalIgnoreCase))
                {
                    matchingPairs ??= [];
                    matchingPairs.Add(key);
                }
            }

            if (matchingPairs is not null)
            {
                foreach (var oldPair in matchingPairs)
                {
                    if (!_secByPair.Remove(oldPair, out var oldVal)) continue;
                    if (_settings.IsIgnored(oldPair.App, resolvedHost)) continue;

                    bool newLocal = oldVal.IsLocal || ipWasLocal;
                    var newPair = (oldPair.App, resolvedHost);
                    _secByPair[newPair] = _secByPair.TryGetValue(newPair, out var existing)
                        ? (existing.In + oldVal.In, existing.Out + oldVal.Out, existing.IsLocal || newLocal)
                        : (oldVal.In, oldVal.Out, newLocal);
                }
                RebuildSecondTotalsFromPairs_NoLock();
            }
        }
    }

    private void RebuildSecondTotalsFromPairs_NoLock()
    {
        _secByApp.Clear();
        _secByHost.Clear();
        _secExtIn = _secExtOut = _secLocIn = _secLocOut = 0;

        foreach (var kv in _secByPair)
        {
            var (app, host) = kv.Key;
            var (bi, bo, isLoc) = kv.Value;
            long locIn = isLoc ? bi : 0L;
            long locOut = isLoc ? bo : 0L;

            if (isLoc)
            {
                _secLocIn += bi;
                _secLocOut += bo;
            }
            else
            {
                _secExtIn += bi;
                _secExtOut += bo;
            }

            _secByApp[app] = _secByApp.TryGetValue(app, out var a)
                ? (a.In + bi, a.Out + bo, a.LocIn + locIn, a.LocOut + locOut)
                : (bi, bo, locIn, locOut);

            _secByHost[host] = _secByHost.TryGetValue(host, out var h)
                ? (h.In + bi, h.Out + bo, h.LocIn + locIn, h.LocOut + locOut)
                : (bi, bo, locIn, locOut);
        }
    }

    /// <summary>Liefert eine Momentaufnahme aller noch nicht nach SQLite geschriebenen Minuten-Buckets (0-ms-Overlay).</summary>
    public IReadOnlyList<TrafficWriteRow> GetPendingRows()
    {
        lock (_bucketLock)
        {
            if (_pendingBuckets.Count == 0) return Array.Empty<TrafficWriteRow>();
            var list = new List<TrafficWriteRow>(_pendingBuckets.Count);
            foreach (var kv in _pendingBuckets)
            {
                if (kv.Value.BytesIn <= 0 && kv.Value.BytesOut <= 0) continue;
                list.Add(new TrafficWriteRow(
                    kv.Key.TsMinute,
                    kv.Key.AppName,
                    kv.Value.AppPath,
                    kv.Key.Host,
                    kv.Value.BytesIn,
                    kv.Value.BytesOut,
                    kv.Value.IsLocal
                ));
            }
            return list;
        }
    }

    /// <summary>Liefert sekundengenaue Live-Samples aus dem 360-Sekunden-Ringpuffer für hochauflösende Timelines.</summary>
    public (IReadOnlyList<SecondTrafficSample> Samples, long EarliestRingTs) GetRecentSecondSamples(long from, long to)
    {
        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_liveLock)
        {
            var result = new List<SecondTrafficSample>(_recentSeconds.Count + _secByPair.Count);
            long earliest = long.MaxValue;

            foreach (var s in _recentSeconds)
            {
                if (s.TsSecond < earliest) earliest = s.TsSecond;
                if (s.TsSecond >= from && s.TsSecond <= to) result.Add(s);
            }

            if (nowSec >= from && nowSec <= to && _secByPair.Count > 0)
            {
                if (nowSec < earliest) earliest = nowSec;
                foreach (var kv in _secByPair)
                {
                    result.Add(new SecondTrafficSample(nowSec, kv.Key.App, kv.Key.Host, kv.Value.In, kv.Value.Out, kv.Value.IsLocal));
                }
            }

            return (result, earliest == long.MaxValue ? nowSec + 1 : earliest);
        }
    }

    /// <summary>Entfernt passende Einträge sofort aus allen RAM-Puffern (synchron zu SQLite-Löschvorgängen).</summary>
    public void PurgeMatching(string? app, string? host, long? from, long? to, bool deleteAll, bool groupDomains = false, string? scope = null)
    {
        var appFilter = string.IsNullOrWhiteSpace(app) ? null : app.Trim();
        var hostFilter = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        var normScope = TrafficScopeHelper.Normalize(scope);

        bool Matches(string a, string h, long ts, bool isLoc)
        {
            if (deleteAll) return true;
            if (!TrafficScopeHelper.Matches(isLoc, normScope)) return false;
            if (appFilter is not null && !a.Equals(appFilter, StringComparison.OrdinalIgnoreCase)) return false;
            if (!DomainGroupingHelper.MatchesHostFilter(h, hostFilter, groupDomains)) return false;
            if (from.HasValue && ts < from.Value) return false;
            if (to.HasValue && ts > to.Value) return false;
            return true;
        }

        lock (_bucketLock)
        {
            if (deleteAll)
            {
                _pendingBuckets.Clear();
            }
            else
            {
                var keysToRemove = new List<TrafficBucketKey>();
                foreach (var kv in _pendingBuckets)
                {
                    if (Matches(kv.Key.AppName, kv.Key.Host, kv.Key.TsMinute, kv.Value.IsLocal))
                    {
                        keysToRemove.Add(kv.Key);
                    }
                }
                foreach (var k in keysToRemove) _pendingBuckets.Remove(k);
            }
        }

        lock (_liveLock)
        {
            if (deleteAll)
            {
                _recentSeconds.Clear();
                _secByPair.Clear();
                _secByApp.Clear();
                _secByHost.Clear();
                _secExtIn = _secExtOut = _secLocIn = _secLocOut = 0;
            }
            else
            {
                _recentSeconds.RemoveAll(s => Matches(s.AppName, s.Host, s.TsSecond, s.IsLocal));

                var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var pairsToRemove = _secByPair.Where(kv => Matches(kv.Key.App, kv.Key.Host, nowSec, kv.Value.IsLocal)).Select(kv => kv.Key).ToList();
                if (pairsToRemove.Count > 0)
                {
                    foreach (var p in pairsToRemove) _secByPair.Remove(p);
                    RebuildSecondTotalsFromPairs_NoLock();
                }
            }
        }

        if (deleteAll)
        {
            _latestTick = new LiveTickDto(
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                _isPaused,
                0, 0, 0, 0, 0, 0,
                EmptyEntryRates,
                EmptyEntryRates
            );
        }
    }

    /// <summary>Setzt alle flüchtigen RAM-Puffer vollständig zurück (z. B. nach einem Datenbank-Restore).</summary>
    public void ResetInMemoryState()
    {
        PurgeMatching(null, null, null, null, deleteAll: true);
    }

    public LiveTickDto GetLatestTick() => _latestTick;

    /// <summary>Ermittelt die aktuelle Sekundengeschwindigkeit gefiltert nach App, Host und Scope.</summary>
    public LiveRateDto GetCurrentLiveRate(string? app, string? host, bool groupDomains = false, string? scope = null)
    {
        var tick = _latestTick;
        var normScope = TrafficScopeHelper.Normalize(scope);

        static LiveRateDto ExtractScoped(LiveEntryRateDto r, string s) => s switch
        {
            TrafficScopeHelper.Local => new LiveRateDto(r.LocalInPerSec, r.LocalOutPerSec),
            TrafficScopeHelper.External => new LiveRateDto(Math.Max(0, r.BytesInPerSec - r.LocalInPerSec), Math.Max(0, r.BytesOutPerSec - r.LocalOutPerSec)),
            _ => new LiveRateDto(r.BytesInPerSec, r.BytesOutPerSec)
        };

        if (!string.IsNullOrWhiteSpace(app))
        {
            return tick.ByApp.TryGetValue(app.Trim(), out var rate) ? ExtractScoped(rate, normScope) : new LiveRateDto(0, 0);
        }

        if (!string.IsNullOrWhiteSpace(host))
        {
            var hf = host.Trim();
            if (!groupDomains)
            {
                return tick.ByHost.TryGetValue(hf, out var rate) ? ExtractScoped(rate, normScope) : new LiveRateDto(0, 0);
            }

            long sumIn = 0, sumOut = 0;
            foreach (var kv in tick.ByHost)
            {
                if (DomainGroupingHelper.MatchesHostFilter(kv.Key, hf, true))
                {
                    var scoped = ExtractScoped(kv.Value, normScope);
                    sumIn += scoped.BytesInPerSec;
                    sumOut += scoped.BytesOutPerSec;
                }
            }
            return new LiveRateDto(sumIn, sumOut);
        }

        return normScope switch
        {
            TrafficScopeHelper.Local => new LiveRateDto(tick.LocalInPerSec, tick.LocalOutPerSec),
            TrafficScopeHelper.External => new LiveRateDto(tick.ExternalInPerSec, tick.ExternalOutPerSec),
            _ => new LiveRateDto(tick.BytesInPerSec, tick.BytesOutPerSec)
        };
    }

    /// <summary>Registriert einen neuen SSE-Client und liefert seinen begrenzten ChannelReader zurück.</summary>
    public (Guid Id, ChannelReader<LiveTickDto> Reader) SubscribeLive()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<LiveTickDto>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _sseClients[id] = channel;
        channel.Writer.TryWrite(_latestTick);
        return (id, channel.Reader);
    }

    public void UnsubscribeLive(Guid id)
    {
        if (_sseClients.TryRemove(id, out var ch)) ch.Writer.TryComplete();
    }

    /// <summary>Schreibt alle angesammelten Minuten-Buckets atomar als Batch-UPSERT in SQLite.</summary>
    public int FlushNow(bool notifyNewApps = true)
    {
        Dictionary<TrafficBucketKey, TrafficBucketDelta> snapshot;
        lock (_bucketLock)
        {
            if (_pendingBuckets.Count == 0) return 0;
            snapshot = _pendingBuckets;
            _pendingBuckets = new Dictionary<TrafficBucketKey, TrafficBucketDelta>();
        }

        var rows = new List<TrafficWriteRow>(snapshot.Count);
        foreach (var kv in snapshot)
        {
            rows.Add(new TrafficWriteRow(
                kv.Key.TsMinute,
                kv.Key.AppName,
                kv.Value.AppPath,
                kv.Key.Host,
                kv.Value.BytesIn,
                kv.Value.BytesOut,
                kv.Value.IsLocal
            ));
        }

        try
        {
            return _db.UpsertMinuteBatch(rows, notifyNewApps);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Schreiben von {Count} Traffic-Buckets nach SQLite — stelle Batch für nächsten Flush zurück.", rows.Count);
            lock (_bucketLock)
            {
                if (_pendingBuckets.Count < 50_000)
                {
                    foreach (var kv in snapshot)
                    {
                        if (_pendingBuckets.TryGetValue(kv.Key, out var cur))
                        {
                            cur.BytesIn += kv.Value.BytesIn;
                            cur.BytesOut += kv.Value.BytesOut;
                            cur.IsLocal = cur.IsLocal || kv.Value.IsLocal;
                            if (string.IsNullOrEmpty(cur.AppPath) && !string.IsNullOrEmpty(kv.Value.AppPath))
                                cur.AppPath = kv.Value.AppPath;
                        }
                        else
                        {
                            _pendingBuckets[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            return 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                PublishLiveTick();

                var now = DateTimeOffset.UtcNow;
                if ((now - _lastFlush).TotalSeconds >= 5)
                {
                    _lastFlush = now;
                    FlushNow(notifyNewApps: true);
                }

                if ((now - _lastCheckpoint).TotalMinutes >= 15)
                {
                    _lastCheckpoint = now;
                    _db.CheckpointWal(truncate: false);
                }

                if ((now - _lastCompaction).TotalHours >= 6)
                {
                    _lastCompaction = now;
                    try { _db.CompactOldData(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Periodische SQLite-Verdichtung fehlgeschlagen."); }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            FlushNow(notifyNewApps: false);
            _db.CheckpointWal(truncate: true);
            foreach (var kv in _sseClients) kv.Value.Writer.TryComplete();
            _sseClients.Clear();
        }
    }

    internal void PublishLiveTick()
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long extIn, extOut, locIn, locOut;
        Dictionary<string, (long In, long Out, long LocIn, long LocOut)>? byAppRaw = null;
        Dictionary<string, (long In, long Out, long LocIn, long LocOut)>? byHostRaw = null;
        bool hasClients = !_sseClients.IsEmpty;

        lock (_liveLock)
        {
            extIn = _secExtIn;
            extOut = _secExtOut;
            locIn = _secLocIn;
            locOut = _secLocOut;
            _secExtIn = _secExtOut = _secLocIn = _secLocOut = 0;

            // byApp auch ohne offene Browser-SSE-Verbindung übernehmen, damit das Tray-Flyout Live-Raten anzeigt
            if (_secByApp.Count > 0)
            {
                byAppRaw = _secByApp;
                _secByApp = new Dictionary<string, (long, long, long, long)>(StringComparer.OrdinalIgnoreCase);
            }

            if (_secByHost.Count > 0)
            {
                if (hasClients)
                {
                    byHostRaw = _secByHost;
                    _secByHost = new Dictionary<string, (long, long, long, long)>(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    _secByHost.Clear();
                }
            }

            if (_secByPair.Count > 0)
            {
                foreach (var kv in _secByPair)
                {
                    if (kv.Value.In > 0 || kv.Value.Out > 0)
                    {
                        _recentSeconds.Add(new SecondTrafficSample(nowUnix, kv.Key.App, kv.Key.Host, kv.Value.In, kv.Value.Out, kv.Value.IsLocal));
                    }
                }
                _secByPair.Clear();
            }

            var cutoff = nowUnix - RingBufferWindowSeconds;
            if (_recentSeconds.Count > 0 && _recentSeconds[0].TsSecond < cutoff)
            {
                var firstValidIdx = _recentSeconds.FindIndex(s => s.TsSecond >= cutoff);
                if (firstValidIdx < 0) _recentSeconds.Clear();
                else if (firstValidIdx > 0) _recentSeconds.RemoveRange(0, firstValidIdx);
            }
        }

        Dictionary<string, LiveEntryRateDto> byApp;
        Dictionary<string, LiveEntryRateDto> byHost;

        if (byAppRaw is null || byAppRaw.Count == 0)
        {
            byApp = EmptyEntryRates;
        }
        else
        {
            byApp = new Dictionary<string, LiveEntryRateDto>(byAppRaw.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byAppRaw)
                byApp[kv.Key] = new LiveEntryRateDto(kv.Value.In, kv.Value.Out, kv.Value.LocIn, kv.Value.LocOut);
        }

        if (!hasClients || byHostRaw is null || byHostRaw.Count == 0)
        {
            byHost = EmptyEntryRates;
        }
        else
        {
            byHost = new Dictionary<string, LiveEntryRateDto>(byHostRaw.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byHostRaw)
                byHost[kv.Key] = new LiveEntryRateDto(kv.Value.In, kv.Value.Out, kv.Value.LocIn, kv.Value.LocOut);
        }

        var tick = new LiveTickDto(
            nowUnix,
            _isPaused,
            extIn + locIn,
            extOut + locOut,
            extIn,
            extOut,
            locIn,
            locOut,
            byApp,
            byHost
        );
        _latestTick = tick;

        if (hasClients)
        {
            foreach (var kv in _sseClients) kv.Value.Writer.TryWrite(tick);
        }
    }
}
