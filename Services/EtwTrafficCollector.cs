using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Echter Windows-ETW-Datensammler für Netzwerkverkehr (Kernel NetworkTCPIP + Process)
/// sowie DNS-Auflösung (Microsoft-Windows-DNS-Client). Erfordert Administrator-Rechte.
/// Optimiert mit Generation-stamped Endpoint-Cache und 250ms Micro-Buffer-Batching.
/// </summary>
public sealed class EtwTrafficCollector : BackgroundService
{
    private const string KernelSessionName = "TrafficTrace-Kernel-ETW";
    private const string DnsSessionName = "TrafficTrace-Dns-ETW";
    private const int MaxEndpointCacheSize = 16_384;
    private const int MicroBufferFlushThreshold = 512;
    private static readonly Guid DnsClientProviderGuid = new("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");

    private readonly AppConfig _config;
    private readonly TrafficAggregator _aggregator;
    private readonly ProcessCacheService _processCache;
    private readonly DnsCacheService _dnsCache;
    private readonly SettingsService _settings;
    private readonly ILogger<EtwTrafficCollector> _logger;

    private volatile ImmutableHashSet<IPAddress> _localIps = ImmutableHashSet<IPAddress>.Empty;
    private ImmutableArray<IpSubnetPrefix> _localSubnets = ImmutableArray<IpSubnetPrefix>.Empty;

    private readonly ConcurrentDictionary<IPAddress, (string Host, bool IsLocal, int Gen)> _endpointCache = new();
    private int _endpointGen = 1;

    private readonly object _microLock = new();
    private Dictionary<(int Pid, string Host), (long In, long Out, bool IsLocal)> _microBuffer = new(256);
    private volatile int _microCount;

    private TraceEventSession? _kernelSession;
    private TraceEventSession? _dnsSession;

    public EtwTrafficCollector(
        AppConfig config,
        TrafficAggregator aggregator,
        ProcessCacheService processCache,
        DnsCacheService dnsCache,
        SettingsService settings,
        ILogger<EtwTrafficCollector> logger)
    {
        _config = config;
        _aggregator = aggregator;
        _processCache = processCache;
        _dnsCache = dnsCache;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config.IsMock) return;

        RefreshLocalIps();
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _dnsCache.HostResolved += OnHostResolved;
        _settings.ReverseDnsChanged += OnReverseDnsChanged;

        try
        {
            CleanupStaleSession(KernelSessionName);
            CleanupStaleSession(DnsSessionName);

            var kernelTask = Task.Factory.StartNew(
                () => RunKernelSession(stoppingToken),
                stoppingToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            var dnsTask = Task.Factory.StartNew(
                () => RunDnsSession(stoppingToken),
                stoppingToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            var microFlushTask = RunMicroBufferFlushLoopAsync(stoppingToken);

            using var reg = stoppingToken.Register(StopSessions);

            _logger.LogInformation("Windows ETW Collector gestartet (Kernel NetworkTCPIP + Microsoft-Windows-DNS-Client).");
            await Task.WhenAll(kernelTask, dnsTask, microFlushTask);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler im Windows ETW Collector.");
        }
        finally
        {
            _settings.ReverseDnsChanged -= OnReverseDnsChanged;
            _dnsCache.HostResolved -= OnHostResolved;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            StopSessions();
            FlushMicroBuffer();
        }
    }

    private async Task RunMicroBufferFlushLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (_microCount > 0)
                {
                    FlushMicroBuffer();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Leert den 250-ms-Micro-Buffer in einem einzigen Batch und übergibt alle gesammelten
    /// (PID, Host)-Pakete aufgelöst an den <see cref="TrafficAggregator"/>.
    /// </summary>
    private void FlushMicroBuffer()
    {
        Dictionary<(int Pid, string Host), (long In, long Out, bool IsLocal)> snapshot;
        lock (_microLock)
        {
            if (_microBuffer.Count == 0)
            {
                _microCount = 0;
                return;
            }
            snapshot = _microBuffer;
            _microBuffer = new Dictionary<(int Pid, string Host), (long In, long Out, bool IsLocal)>(256);
            _microCount = 0;
        }

        var batch = new List<TrafficMicroRecord>(snapshot.Count);
        foreach (var kv in snapshot)
        {
            var (pid, host) = kv.Key;
            var (bytesIn, bytesOut, isLocal) = kv.Value;
            if (bytesIn <= 0 && bytesOut <= 0) continue;

            var proc = _processCache.Resolve(pid);
            batch.Add(new TrafficMicroRecord(proc.AppName, proc.ExePath, host, bytesIn, bytesOut, isLocal));
        }

        if (batch.Count > 0)
        {
            _aggregator.RecordBatch(batch);
        }
    }

    private void RunKernelSession(CancellationToken stoppingToken)
    {
        int[] backoffMs = [2000, 5000, 15000, 30000];
        int attempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = Environment.TickCount64;
            try
            {
                CleanupStaleSession(KernelSessionName);
                using var session = new TraceEventSession(KernelSessionName) { StopOnDispose = true };
                _kernelSession = session;

                session.EnableKernelProvider(
                    KernelTraceEventParser.Keywords.NetworkTCPIP |
                    KernelTraceEventParser.Keywords.Process);

                var kernel = session.Source.Kernel;

                kernel.ProcessStart += data => _processCache.OnProcessStart(data.ProcessID, data.ImageFileName);
                kernel.ProcessStop += data => _processCache.OnProcessStop(data.ProcessID);

                kernel.TcpIpSend += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: true);
                kernel.TcpIpSendIPV6 += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: true);
                kernel.TcpIpRecv += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: false);
                kernel.TcpIpRecvIPV6 += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: false);

                kernel.UdpIpSend += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: true);
                kernel.UdpIpSendIPV6 += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: true);
                kernel.UdpIpRecv += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: false);
                kernel.UdpIpRecvIPV6 += data => HandlePacket(data.ProcessID, data.saddr, data.daddr, data.size, isSend: false);

                session.Source.Process();

                if (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning("ETW Kernel-Session ({Session}) wurde unerwartet beendet (z. B. Standby) — starte neu.", KernelSessionName);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "ETW Kernel-Session ({Session}) unterbrochen — automatischer Neustart folgt.", KernelSessionName);
            }
            finally
            {
                _kernelSession = null;
            }

            if (stoppingToken.IsCancellationRequested) break;

            // Backoff zurücksetzen, falls die Session zuvor über 60 Sekunden stabil lief
            if (Environment.TickCount64 - startedAt > 60_000) attempt = 0;
            int delay = backoffMs[Math.Min(attempt++, backoffMs.Length - 1)];
            if (stoppingToken.WaitHandle.WaitOne(delay)) break;
        }
    }

    private void RunDnsSession(CancellationToken stoppingToken)
    {
        int[] backoffMs = [2000, 5000, 15000, 30000];
        int attempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = Environment.TickCount64;
            try
            {
                CleanupStaleSession(DnsSessionName);
                using var session = new TraceEventSession(DnsSessionName) { StopOnDispose = true };
                _dnsSession = session;

                session.EnableProvider(DnsClientProviderGuid, TraceEventLevel.Informational, ulong.MaxValue);

                session.Source.Dynamic.All += data =>
                {
                    int id = (int)data.ID;
                    if (id is not (3006 or 3008 or 3018 or 3020)) return;

                    try
                    {
                        var queryName = data.PayloadByName("QueryName") as string;
                        var queryResults = data.PayloadByName("QueryResults") as string;
                        if (!string.IsNullOrEmpty(queryName) && !string.IsNullOrEmpty(queryResults))
                        {
                            _dnsCache.RecordDnsEvent(queryName, queryResults);
                        }
                    }
                    catch { }
                };

                session.Source.Process();

                if (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning("ETW DNS-Session ({Session}) wurde unerwartet beendet — starte neu.", DnsSessionName);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var rdnsState = _settings.EnableReverseDns ? "Reverse-DNS (PTR) bleibt aktiv" : "Reverse-DNS (PTR) ist deaktiviert";
                _logger.LogWarning(ex, "ETW DNS-Session ({Session}) unterbrochen ({State}); Neustart folgt.", DnsSessionName, rdnsState);
            }
            finally
            {
                _dnsSession = null;
            }

            if (stoppingToken.IsCancellationRequested) break;

            if (Environment.TickCount64 - startedAt > 60_000) attempt = 0;
            int delay = backoffMs[Math.Min(attempt++, backoffMs.Length - 1)];
            if (stoppingToken.WaitHandle.WaitOne(delay)) break;
        }
    }

    /// <summary>
    /// Verarbeitet ein einzelnes ETW-TCP/UDP-Event: filtert Loopback/Multicast,
    /// bestimmt die entfernte Gegenstelle inkl. Lokal/Extern-Klassifikation über den Generation-Endpoint-Cache
    /// und aggregiert das Paket lock-arm im 250-ms-Micro-Buffer.
    /// </summary>
    private void HandlePacket(int pid, IPAddress? saddr, IPAddress? daddr, int size, bool isSend)
    {
        if (_aggregator.IsPaused || size <= 0 || saddr is null || daddr is null) return;

        var src = DnsCacheService.NormalizeIp(saddr);
        var dst = DnsCacheService.NormalizeIp(daddr);

        if (IpClassifier.IsLoopbackOrUnspecified(src) && IpClassifier.IsLoopbackOrUnspecified(dst)) return;
        if (IPAddress.IsLoopback(src) || IPAddress.IsLoopback(dst)) return;

        var localIps = _localIps;
        bool srcLocal = localIps.Contains(src);
        bool dstLocal = localIps.Contains(dst);

        if (srcLocal && dstLocal) return;

        IPAddress remoteIp;
        if (srcLocal && !dstLocal)
            remoteIp = dst;
        else if (dstLocal && !srcLocal)
            remoteIp = src;
        else
            remoteIp = isSend ? dst : (IpClassifier.IsLoopbackOrUnspecified(dst) ? src : dst);

        if (IpClassifier.IsLoopbackOrUnspecified(remoteIp)) return;

        if (!_settings.ShowMulticast && IpClassifier.IsMulticastBroadcastOrLinkLocal(remoteIp))
        {
            return;
        }

        int currentGen = Volatile.Read(ref _endpointGen);
        string host;
        bool isLocalTraffic;

        if (_endpointCache.TryGetValue(remoteIp, out var cachedEp) && cachedEp.Gen == currentGen)
        {
            host = cachedEp.Host;
            isLocalTraffic = cachedEp.IsLocal;
        }
        else
        {
            host = _dnsCache.ResolveHost(remoteIp);
            isLocalTraffic = IpClassifier.IsLocalNetworkIp(remoteIp, _localSubnets)
                             || IpClassifier.IsLocalHostNameOrIp(host);

            if (_endpointCache.Count >= MaxEndpointCacheSize)
            {
                _endpointCache.Clear();
            }
            _endpointCache[remoteIp] = (host, isLocalTraffic, currentGen);
        }

        long bytesIn = isSend ? 0L : size;
        long bytesOut = isSend ? size : 0L;

        bool shouldFlushInline = false;
        lock (_microLock)
        {
            var key = (pid, host);
            if (_microBuffer.TryGetValue(key, out var cur))
            {
                _microBuffer[key] = (cur.In + bytesIn, cur.Out + bytesOut, cur.IsLocal || isLocalTraffic);
            }
            else
            {
                _microBuffer[key] = (bytesIn, bytesOut, isLocalTraffic);
                _microCount = _microBuffer.Count;
                if (_microBuffer.Count >= MicroBufferFlushThreshold)
                {
                    shouldFlushInline = true;
                }
            }
        }

        if (shouldFlushInline)
        {
            FlushMicroBuffer();
        }
    }

    private void OnHostResolved(string rawIp, string resolvedHost)
    {
        // O(1) gezielte Invalidierung nur für die betroffene IP statt komplettem Cache-Flush
        if (IPAddress.TryParse(rawIp, out var parsed))
        {
            _endpointCache.TryRemove(DnsCacheService.NormalizeIp(parsed), out _);
        }
    }

    private void OnReverseDnsChanged(bool enabled)
    {
        // Bei Aktivierung von Reverse-DNS Endpoint-Cache-Generation erhöhen, damit rohe IP-Einträge neu aufgelöst werden
        if (enabled)
        {
            Interlocked.Increment(ref _endpointGen);
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => RefreshLocalIps();

    /// <summary>
    /// Aktualisiert die Menge aller lokalen Adapter-IPs und On-Link-Subnetze (IPv4 und IPv6 /64)
    /// und erhöht die Endpoint-Cache-Generation.
    /// </summary>
    private void RefreshLocalIps()
    {
        try
        {
            var builder = ImmutableHashSet.CreateBuilder<IPAddress>();
            builder.Add(IPAddress.Loopback);
            builder.Add(IPAddress.IPv6Loopback);

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    builder.Add(DnsCacheService.NormalizeIp(unicast.Address));
                }
            }

            _localIps = builder.ToImmutable();
            _localSubnets = IpClassifier.ExtractActiveLocalSubnets();
            Interlocked.Increment(ref _endpointGen);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lokale IP-Adressen konnten nicht vollständig ermittelt werden.");
        }
    }

    private void StopSessions()
    {
        try { _kernelSession?.Stop(true); } catch { }
        try { _dnsSession?.Stop(true); } catch { }
    }

    private static void CleanupStaleSession(string sessionName)
    {
        try
        {
            using var existing = TraceEventSession.GetActiveSession(sessionName);
            existing?.Stop(true);
        }
        catch { }
    }
}
