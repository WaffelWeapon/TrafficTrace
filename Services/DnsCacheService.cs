using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using TrafficTrace.Data;

namespace TrafficTrace.Services;

/// <summary>
/// Dreistufiger, thread-sicherer DNS-Auflösungsdienst:
/// 1) Vorladung aus persistentem SQLite-Cache und aktivem Windows-DNS-Resolver-Cache (dnsapi.dll),
/// 2) Live-Erfassung über ETW (Microsoft-Windows-DNS-Client),
/// 3) Asynchrones Reverse-DNS im Hintergrund mit nachträglichem RAM-Upgrade über <see cref="HostResolved"/>.
/// </summary>
public sealed class DnsCacheService : BackgroundService
{
    private const uint DNS_QUERY_NO_WIRE_QUERY = 0x00000010;
    private const ushort DNS_TYPE_A = 1;
    private const ushort DNS_TYPE_CNAME = 5;
    private const ushort DNS_TYPE_AAAA = 28;
    private const int DnsFreeRecordList = 1;

    private sealed record CacheEntry(string Hostname, long ExpiresAtUnix, bool IsNegative);

    private readonly TrafficDatabase _db;
    private readonly SettingsService _settings;
    private readonly ILogger<DnsCacheService> _logger;
    private readonly Func<IPAddress, CancellationToken, Task<string?>>? _reverseLookupOverride;
    private readonly bool _preloadOsCache;
    private readonly ConcurrentDictionary<IPAddress, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<IPAddress, byte> _inFlight = new();
    private readonly ConcurrentDictionary<string, (string Host, long UpdatedAt)> _pendingPersist = new(StringComparer.OrdinalIgnoreCase);

    private readonly Channel<IPAddress> _reverseQueue = Channel.CreateBounded<IPAddress>(new BoundedChannelOptions(2048)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false
    });

    /// <summary>
    /// Benachrichtigt den Aggregator, sobald eine IP auf einen Hostnamen aufgelöst wurde (retroaktives RAM-Upgrade).
    /// </summary>
    public event Action<string, string>? HostResolved;

    public DnsCacheService(TrafficDatabase db, SettingsService settings, ILogger<DnsCacheService> logger)
        : this(db, settings, logger, reverseLookupOverride: null, preloadOsCache: true)
    {
    }

    /// <summary>Interner Konstruktor für deterministische Offline-Tests der Reverse-DNS-Steuerung.</summary>
    internal DnsCacheService(
        TrafficDatabase db,
        SettingsService settings,
        ILogger<DnsCacheService> logger,
        Func<IPAddress, CancellationToken, Task<string?>>? reverseLookupOverride,
        bool preloadOsCache = false)
    {
        _db = db;
        _settings = settings;
        _logger = logger;
        _reverseLookupOverride = reverseLookupOverride;
        _preloadOsCache = preloadOsCache;
        _settings.ReverseDnsChanged += OnReverseDnsChanged;
    }

    public override void Dispose()
    {
        _settings.ReverseDnsChanged -= OnReverseDnsChanged;
        base.Dispose();
    }

    private void OnReverseDnsChanged(bool enabled)
    {
        // Beim Aktivieren vorhandene negative Platzhalter sofort verwerfen, damit PTR-Lookups unmittelbar greifen
        if (enabled)
        {
            ClearNegativeEntries();
        }
    }

    private void ClearNegativeEntries()
    {
        foreach (var kv in _cache)
        {
            if (kv.Value.IsNegative)
            {
                _cache.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>
    /// Verarbeitet ein ETW-DNS-Antwort-Event und speichert alle enthaltenen IPv4-/IPv6-Zuordnungen im Cache.
    /// </summary>
    public void RecordDnsEvent(string? queryName, string? queryResults)
    {
        if (string.IsNullOrWhiteSpace(queryName) || string.IsNullOrWhiteSpace(queryResults))
            return;

        var host = queryName.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase))
            return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiresAt = now + 12 * 3600;
        var tokens = queryResults.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rawToken in tokens)
        {
            var token = rawToken;

            if (token.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
            {
                var lastSpace = token.LastIndexOf(' ');
                if (lastSpace <= 0 || lastSpace >= token.Length - 1) continue;
                token = token[(lastSpace + 1)..].Trim();
            }

            if (IPAddress.TryParse(token, out var parsed))
            {
                StoreResolvedMapping(parsed, host, now, expiresAt, notifyUpgrade: true);
            }
        }
    }

    /// <summary>
    /// Löst eine Ziel-IP synchron aus dem RAM-Cache auf; bei einem Miss wird der IP-String zurückgegeben
    /// und — sofern Reverse-DNS-Auflösung (PTR) aktiviert ist — eine asynchrone Abfrage eingereiht.
    /// </summary>
    public string ResolveHost(IPAddress ip)
    {
        var normalized = NormalizeIp(ip);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (_cache.TryGetValue(normalized, out var entry) && entry.ExpiresAtUnix > now)
        {
            if (!entry.IsNegative)
            {
                return entry.Hostname;
            }

            if (_settings.EnableReverseDns)
            {
                return entry.Hostname;
            }
        }

        // Bei deaktivierter Reverse-DNS-Auflösung keinerlei PTR-Lookup einreihen (nur passiver Cache/ETW)
        if (!_settings.EnableReverseDns)
        {
            return normalized.ToString();
        }

        var ipStr = entry is { IsNegative: true } ? entry.Hostname : normalized.ToString();
        _cache[normalized] = new CacheEntry(ipStr, now + 30, IsNegative: true);

        if (_inFlight.TryAdd(normalized, 0))
        {
            if (!_reverseQueue.Writer.TryWrite(normalized))
            {
                _inFlight.TryRemove(normalized, out _);
            }
        }

        return ipStr;
    }

    /// <summary>
    /// Liefert alle bekannten IP-Adressen zu einem Hostnamen (oder einer Basis-Domain) für den Host-Inspektor.
    /// </summary>
    public IReadOnlyList<string> GetIpsForHost(string host, bool groupDomains, int limit = 16)
    {
        var trimmed = host?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return Array.Empty<string>();
        if (IPAddress.TryParse(trimmed, out var directIp))
        {
            return [NormalizeIp(directIp).ToString()];
        }

        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _cache)
        {
            if (kv.Value.IsNegative) continue;
            if (DomainGroupingHelper.MatchesHostFilter(kv.Value.Hostname, trimmed, groupDomains))
            {
                ips.Add(kv.Key.ToString());
                if (ips.Count >= limit) break;
            }
        }

        if (ips.Count < limit)
        {
            foreach (var dbIp in _db.GetCachedIpsForHost(trimmed, groupDomains, limit))
            {
                ips.Add(dbIp);
                if (ips.Count >= limit) break;
            }
        }

        return ips.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Leert den RAM-DNS-Cache und lädt ihn nach einem Datenbank-Restore frisch aus SQLite.
    /// </summary>
    public void ReloadFromDatabase()
    {
        _cache.Clear();
        _pendingPersist.Clear();
        LoadPersistentDnsCache();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 1. Persistenten SQLite-DNS-Cache und aktiven Windows-DNS-Client-Resolver-Cache vorladen
        await Task.Run(() =>
        {
            LoadPersistentDnsCache();
            if (_preloadOsCache)
            {
                PreloadWindowsResolverCache();
            }
        }, stoppingToken);

        // 2. Reverse-DNS-Worker und periodischen SQLite-Persistenz-Flush parallel ausführen
        var persistTask = RunPersistLoopAsync(stoppingToken);
        var reverseTask = RunReverseDnsLoopAsync(stoppingToken);

        try
        {
            await Task.WhenAll(persistTask, reverseTask);
        }
        catch (OperationCanceledException)
        {
            // Reguläres Herunterfahren
        }
        finally
        {
            FlushPendingDnsToSqlite();
        }
    }

    private void LoadPersistentDnsCache()
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expires = now + 24 * 3600;
            var saved = _db.LoadDnsCache(maxAgeDays: 14, limit: 15000);
            int loaded = 0;

            foreach (var (ipStr, host, _) in saved)
            {
                if (IPAddress.TryParse(ipStr, out var ip) && !string.IsNullOrWhiteSpace(host))
                {
                    _cache[NormalizeIp(ip)] = new CacheEntry(host, expires, IsNegative: false);
                    loaded++;
                }
            }

            if (loaded > 0)
            {
                _logger.LogInformation("Persistenter DNS-Cache geladen: {Count} Zuordnungen.", loaded);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Persistenter DNS-Cache konnte nicht geladen werden.");
        }
    }

    /// <summary>
    /// Liest die aktuelle Windows-DNS-Resolver-Tabelle über DnsGetCacheDataTable/DnsQuery_W (nur lokal, ohne Netzwerkanfrage),
    /// sodass bereits offene Verbindungen direkt nach dem App-Start echte Domainnamen erhalten.
    /// </summary>
    private void PreloadWindowsResolverCache()
    {
        try
        {
            if (DnsGetCacheDataTable(out IntPtr head) == 0 || head == IntPtr.Zero)
                return;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expires = now + 6 * 3600;
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nodesToFree = new List<IntPtr>();
            var queries = new List<(string Name, ushort Type)>();

            // Komplette verkettete Liste durchlaufen, damit ausnahmslos alle nativen Knoten über DnsFree freigegeben werden
            IntPtr current = head;
            int safetyLimit = 0;
            while (current != IntPtr.Zero && safetyLimit++ < 100_000)
            {
                var entry = Marshal.PtrToStructure<DNS_CACHE_ENTRY>(current);
                nodesToFree.Add(current);

                if (queries.Count < 1500
                    && entry.pszName != IntPtr.Zero
                    && (entry.wType == DNS_TYPE_A || entry.wType == DNS_TYPE_AAAA || entry.wType == DNS_TYPE_CNAME))
                {
                    var name = Marshal.PtrToStringUni(entry.pszName)?.Trim().TrimEnd('.').ToLowerInvariant();
                    if (!string.IsNullOrEmpty(name)
                        && !name.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase)
                        && !IPAddress.TryParse(name, out _)
                        && seenNames.Add($"{name}|{entry.wType}"))
                    {
                        queries.Add((name, entry.wType == DNS_TYPE_CNAME ? DNS_TYPE_A : entry.wType));
                    }
                }

                current = entry.pNext;
            }

            foreach (var nodePtr in nodesToFree)
            {
                try
                {
                    var entry = Marshal.PtrToStructure<DNS_CACHE_ENTRY>(nodePtr);
                    if (entry.pszName != IntPtr.Zero) DnsFree(entry.pszName, 0);
                    DnsFree(nodePtr, 0);
                }
                catch { }
            }

            int preloadedIps = 0;
            int headerSize = Marshal.SizeOf<DNS_RECORDW_HEADER>();

            foreach (var (name, qType) in queries.Take(1500))
            {
                int status = DnsQuery_W(name, qType, DNS_QUERY_NO_WIRE_QUERY, IntPtr.Zero, out IntPtr resultPtr, IntPtr.Zero);
                if (status != 0 || resultPtr == IntPtr.Zero) continue;

                try
                {
                    IntPtr recPtr = resultPtr;
                    int recGuard = 0;
                    while (recPtr != IntPtr.Zero && recGuard++ < 32)
                    {
                        var rec = Marshal.PtrToStructure<DNS_RECORDW_HEADER>(recPtr);
                        IntPtr dataPtr = IntPtr.Add(recPtr, headerSize);

                        if (rec.wType == DNS_TYPE_A && rec.wDataLength >= 4)
                        {
                            var ipv4 = new byte[4];
                            Marshal.Copy(dataPtr, ipv4, 0, 4);
                            StoreResolvedMapping(new IPAddress(ipv4), name, now, expires, notifyUpgrade: false);
                            preloadedIps++;
                        }
                        else if (rec.wType == DNS_TYPE_AAAA && rec.wDataLength >= 16)
                        {
                            var ipv6 = new byte[16];
                            Marshal.Copy(dataPtr, ipv6, 0, 16);
                            StoreResolvedMapping(new IPAddress(ipv6), name, now, expires, notifyUpgrade: false);
                            preloadedIps++;
                        }

                        recPtr = rec.pNext;
                    }
                }
                finally
                {
                    DnsRecordListFree(resultPtr, DnsFreeRecordList);
                }
            }

            if (preloadedIps > 0)
            {
                _logger.LogInformation("Windows-DNS-Resolver-Cache vorgeladen: {Count} IP-Zuordnungen.", preloadedIps);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Windows-DNS-Cache-Vorladung übersprungen.");
        }
    }

    private async Task RunReverseDnsLoopAsync(CancellationToken stoppingToken)
    {
        var reader = _reverseQueue.Reader;
        var sweepCounter = 0;

        await foreach (var ip in reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await LookupReverseDnsAsync(ip, stoppingToken);
            }
            finally
            {
                _inFlight.TryRemove(ip, out _);
            }

            if (++sweepCounter >= 500)
            {
                sweepCounter = 0;
                SweepExpired();
            }
        }
    }

    private async Task RunPersistLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            FlushPendingDnsToSqlite();
        }
    }

    private void FlushPendingDnsToSqlite()
    {
        if (_pendingPersist.IsEmpty) return;

        var batch = new List<(string Ip, string Host, long UpdatedAt)>();
        foreach (var kv in _pendingPersist)
        {
            if (_pendingPersist.TryRemove(kv.Key, out var val))
            {
                batch.Add((kv.Key, val.Host, val.UpdatedAt));
            }
        }

        if (batch.Count > 0)
        {
            try
            {
                _db.UpsertDnsCacheBatch(batch);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "DNS-Cache-Flush fehlgeschlagen.");
            }
        }
    }

    private async Task LookupReverseDnsAsync(IPAddress ip, CancellationToken stoppingToken)
    {
        // Zweite Absicherung direkt vor der PTR-Abfrage, falls Reverse-DNS kurz nach dem Einreihen deaktiviert wurde
        if (!_settings.EnableReverseDns)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_cache.TryGetValue(ip, out var existing) && !existing.IsNegative && existing.ExpiresAtUnix > now)
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            string? rawResolved;
            if (_reverseLookupOverride is not null)
            {
                rawResolved = await _reverseLookupOverride(ip, timeoutCts.Token);
            }
            else
            {
                var hostEntry = await Dns.GetHostEntryAsync(ip.ToString(), timeoutCts.Token);
                rawResolved = hostEntry.HostName;
            }

            // Falls Reverse-DNS während des laufenden Lookups deaktiviert wurde, Ergebnis verwerfen
            if (!_settings.EnableReverseDns)
            {
                return;
            }

            var resolved = rawResolved?.Trim().TrimEnd('.').ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(resolved) && !IPAddress.TryParse(resolved, out _))
            {
                StoreResolvedMapping(ip, resolved, now, now + 6 * 3600, notifyUpgrade: true);
                return;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Reverse-DNS für {Ip} nicht auflösbar.", ip);
        }

        if (!_cache.TryGetValue(ip, out var cur) || cur.IsNegative || cur.ExpiresAtUnix <= now)
        {
            var ipStr = cur is { IsNegative: true } ? cur.Hostname : ip.ToString();
            _cache[ip] = new CacheEntry(ipStr, now + 900, IsNegative: true);
        }
    }

    private void StoreResolvedMapping(IPAddress ip, string hostname, long nowUnix, long expiresAtUnix, bool notifyUpgrade)
    {
        var normalized = NormalizeIp(ip);
        _cache[normalized] = new CacheEntry(hostname, expiresAtUnix, IsNegative: false);

        var ipStr = normalized.ToString();
        _pendingPersist[ipStr] = (hostname, nowUnix);

        if (notifyUpgrade)
        {
            try { HostResolved?.Invoke(ipStr, hostname); } catch { }
        }
    }

    private void SweepExpired()
    {
        if (_cache.Count < 8000) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresAtUnix <= now)
            {
                _cache.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>Wandelt IPv4-in-IPv6-abgebildete Adressen (::ffff:a.b.c.d) in reguläre IPv4-Adressen um.</summary>
    public static IPAddress NormalizeIp(IPAddress ip)
    {
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_CACHE_ENTRY
    {
        public IntPtr pNext;
        public IntPtr pszName;
        public ushort wType;
        public ushort wDataLength;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_RECORDW_HEADER
    {
        public IntPtr pNext;
        public IntPtr pName;
        public ushort wType;
        public ushort wDataLength;
        public uint Flags;
        public uint dwTtl;
        public uint dwReserved;
    }

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern int DnsGetCacheDataTable(out IntPtr ppEntry);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsFree(IntPtr pData, int freeType);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery_W(
        string pszName,
        ushort wType,
        uint options,
        IntPtr pExtra,
        out IntPtr ppQueryResults,
        IntPtr pReserved);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);
}
