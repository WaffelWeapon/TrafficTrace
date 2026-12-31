using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TrafficTrace.Services;

/// <summary>
/// Gecachte Metadaten eines Windows-Prozesses für schnelle PID-zu-App-Zuordnungen.
/// </summary>
public sealed record ProcessInfo(
    int Pid,
    string AppName,
    string ExePath,
    string FriendlyName,
    long LastSeenUnix
);

/// <summary>
/// Schneller, thread-sicherer Prozess-Cache (PID → AppName, ExePath, FriendlyName).
/// Verwendet Win32 QueryFullProcessImageNameW sowie den Service Control Manager (SCM),
/// um kurzlebige Prozesse und einzelne Windows-Dienste hinter svchost.exe zuverlässig zuzuordnen.
/// </summary>
public sealed class ProcessCacheService
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const int SC_ENUM_PROCESS_INFO = 0;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_ACTIVE = 0x00000001;

    private static readonly ProcessInfo SystemPid0 = new(0, "System", string.Empty, "System", 0);
    private static readonly ProcessInfo SystemPid4 = new(4, "System", string.Empty, "System", 0);

    private readonly ConcurrentDictionary<int, ProcessInfo> _byPid = new();
    private readonly ConcurrentDictionary<string, string> _pathByAppName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _friendlyByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<ProcessCacheService> _logger;

    private readonly object _scmLock = new();
    private Dictionary<int, string> _serviceLabelByPid = new();
    private long _lastScmRefreshUnix;
    private long _lastSweepUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private long _lastFullScanTicks;

    public ProcessCacheService(ILogger<ProcessCacheService> logger)
    {
        _logger = logger;
        RefreshRunningServices(force: true);
        WarmUp();
    }

    /// <summary>
    /// Lädt alle aktuell laufenden Prozesse vor, damit ETW-Events ab Sekunde 1 direkt zugeordnet werden können.
    /// </summary>
    public void WarmUp()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _byPid[0] = new ProcessInfo(0, "System", string.Empty, "System", now);
        _byPid[4] = new ProcessInfo(4, "System", string.Empty, "System", now);

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var pid = proc.Id;
                    if (pid <= 4) continue;

                    var exePath = TryQueryExePath(pid);
                    var rawName = !string.IsNullOrEmpty(exePath)
                        ? Path.GetFileNameWithoutExtension(exePath)
                        : proc.ProcessName;

                    RegisterProcess(pid, rawName, exePath, now);
                }
                catch
                {
                    // Prozess kann sich während der Aufzählung bereits beendet haben
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Prozess-Warmup teilweise eingeschränkt.");
        }
    }

    /// <summary>
    /// Registriert einen neu gestarteten Prozess (aus ETW Kernel ProcessStart) unmittelbar im Cache.
    /// </summary>
    public void OnProcessStart(int pid, string? imageFileName)
    {
        if (pid <= 4) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var exePath = TryQueryExePath(pid);

        if (string.IsNullOrEmpty(exePath) && !string.IsNullOrWhiteSpace(imageFileName) && File.Exists(imageFileName))
        {
            exePath = imageFileName;
        }

        var fallbackName = !string.IsNullOrWhiteSpace(imageFileName)
            ? Path.GetFileNameWithoutExtension(imageFileName)
            : $"PID {pid}";

        RegisterProcess(pid, fallbackName, exePath, now);
    }

    /// <summary>
    /// Aktualisiert den letzten Sichtungszeitpunkt eines beendeten Prozesses (Nachlauf für verspätete ETW-Pakete).
    /// </summary>
    public void OnProcessStop(int pid)
    {
        if (pid <= 4) return;
        if (_byPid.TryGetValue(pid, out var existing))
        {
            _byPid[pid] = existing with { LastSeenUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        }
        MaybeSweepStaleEntries();
    }

    /// <summary>
    /// Löst eine Prozess-ID in O(1) aus dem Cache auf oder fragt sie bei Bedarf über Win32 nach.
    /// </summary>
    public ProcessInfo Resolve(int pid)
    {
        if (pid == 0) return SystemPid0;
        if (pid == 4) return SystemPid4;

        if (_byPid.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var exePath = TryQueryExePath(pid, out bool processMissing);
        string rawName = string.Empty;

        if (!string.IsNullOrEmpty(exePath))
        {
            rawName = Path.GetFileNameWithoutExtension(exePath);
        }
        else if (!processMissing)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                rawName = proc.ProcessName;
            }
            catch
            {
                rawName = $"Process ({pid})";
            }
        }
        else
        {
            rawName = $"Process ({pid})";
        }

        return RegisterProcess(pid, rawName, exePath, now);
    }

    /// <summary>
    /// Sucht den vollständigen .exe-Pfad zu einem Anwendungsnamen (mit 30-Sekunden-Cooldown bei Vollscans).
    /// </summary>
    public string? FindPathByAppName(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return null;
        var key = appName.Trim();

        if (key.Equals("System", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Idle", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Process (", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("PID ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (_pathByAppName.TryGetValue(key, out var path) && File.Exists(path))
        {
            return path;
        }

        // Cooldown (30s) verhindert N redundante Process.GetProcesses()-Scans bei unbekannten/beendeten Apps
        var nowTicks = Environment.TickCount64;
        var lastScan = Interlocked.Read(ref _lastFullScanTicks);
        if (lastScan > 0 && (nowTicks - lastScan) < 30_000)
        {
            return null;
        }
        Interlocked.Exchange(ref _lastFullScanTicks, nowTicks);

        string? matchedPath = null;
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id <= 4) continue;
                    var exePath = TryQueryExePath(proc.Id);
                    if (string.IsNullOrEmpty(exePath)) continue;

                    var friendly = GetFriendlyName(proc.Id, exePath, proc.ProcessName);
                    var baseName = Path.GetFileNameWithoutExtension(exePath);

                    if (!string.IsNullOrEmpty(friendly))
                        _pathByAppName[friendly] = exePath;
                    if (!string.IsNullOrEmpty(baseName) && !baseName.Equals("svchost", StringComparison.OrdinalIgnoreCase))
                        _pathByAppName[baseName] = exePath;

                    if (matchedPath is null && (
                        friendly.Equals(key, StringComparison.OrdinalIgnoreCase)
                        || proc.ProcessName.Equals(key, StringComparison.OrdinalIgnoreCase)
                        || baseName.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    {
                        _pathByAppName[key] = exePath;
                        matchedPath = exePath;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        return matchedPath;
    }

    private ProcessInfo RegisterProcess(int pid, string fallbackName, string? exePath, long nowUnix)
    {
        var safePath = exePath ?? string.Empty;
        var friendly = GetFriendlyName(pid, safePath, fallbackName);
        var appName = string.IsNullOrWhiteSpace(friendly) ? fallbackName : friendly;
        if (string.IsNullOrWhiteSpace(appName)) appName = $"PID {pid}";

        var info = new ProcessInfo(pid, appName, safePath, friendly, nowUnix);
        _byPid[pid] = info;

        if (!string.IsNullOrEmpty(safePath))
        {
            _pathByAppName[appName] = safePath;
            var baseName = Path.GetFileNameWithoutExtension(safePath);
            if (!string.IsNullOrEmpty(baseName) && !baseName.Equals("svchost", StringComparison.OrdinalIgnoreCase))
            {
                _pathByAppName[baseName] = safePath;
            }
        }

        return info;
    }

    private string GetFriendlyName(int pid, string exePath, string fallbackName)
    {
        var fileBase = !string.IsNullOrEmpty(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : fallbackName;

        // Einzelne Windows-Dienste hinter svchost.exe über den SCM auflösen (z. B. Windows Update, DoSvc, BITS, Dnscache)
        if (fileBase.Equals("svchost", StringComparison.OrdinalIgnoreCase))
        {
            var svcLabel = ResolveSvchostServiceLabel(pid);
            if (!string.IsNullOrEmpty(svcLabel))
            {
                return svcLabel;
            }
            return "Windows Services (svchost)";
        }

        if (string.IsNullOrEmpty(exePath))
        {
            return NormalizeKnownAppName(fallbackName);
        }

        return _friendlyByPath.GetOrAdd(exePath, path =>
        {
            var baseName = Path.GetFileNameWithoutExtension(path);
            var known = NormalizeKnownAppName(baseName);
            if (!known.Equals(baseName, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }

            try
            {
                var ver = FileVersionInfo.GetVersionInfo(path);
                var candidate = !string.IsNullOrWhiteSpace(ver.FileDescription)
                    ? ver.FileDescription.Trim()
                    : ver.ProductName?.Trim();

                if (!string.IsNullOrWhiteSpace(candidate)
                    && candidate.Length <= 42
                    && !candidate.Contains("Host Process for Windows", StringComparison.OrdinalIgnoreCase))
                {
                    return NormalizeKnownAppName(candidate);
                }
            }
            catch { }

            return known;
        });
    }

    private string? ResolveSvchostServiceLabel(int pid)
    {
        if (pid <= 4) return null;

        if (_serviceLabelByPid.TryGetValue(pid, out var existing))
        {
            return existing;
        }

        RefreshRunningServices(force: false);
        return _serviceLabelByPid.TryGetValue(pid, out var refreshed) ? refreshed : null;
    }

    /// <summary>
    /// Fragt über OpenSCManagerW/EnumServicesStatusExW alle aktiven Win32-Dienste inkl. ihrer Host-PID ab
    /// (gedrosselt auf maximal einen Refresh alle 20 Sekunden).
    /// </summary>
    private void RefreshRunningServices(bool force)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!force && (now - Interlocked.Read(ref _lastScmRefreshUnix)) < 20)
            return;

        lock (_scmLock)
        {
            now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!force && (now - _lastScmRefreshUnix) < 20)
                return;

            _lastScmRefreshUnix = now;

            IntPtr hScm = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                hScm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
                if (hScm == IntPtr.Zero) return;

                uint resumeHandle = 0;
                EnumServicesStatusExW(
                    hScm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                    IntPtr.Zero, 0, out uint bytesNeeded, out _, ref resumeHandle, null);

                if (bytesNeeded == 0) return;

                buffer = Marshal.AllocHGlobal((int)bytesNeeded);
                resumeHandle = 0;
                if (!EnumServicesStatusExW(
                    hScm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                    buffer, bytesNeeded, out _, out uint servicesReturned, ref resumeHandle, null))
                {
                    return;
                }

                var grouped = new Dictionary<int, List<string>>();
                int entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();

                for (int i = 0; i < servicesReturned; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(IntPtr.Add(buffer, i * entrySize));
                    int svcPid = (int)item.ServiceStatusProcess.dwProcessId;
                    if (svcPid <= 4 || item.lpServiceName == IntPtr.Zero) continue;

                    var svcName = Marshal.PtrToStringUni(item.lpServiceName);
                    if (string.IsNullOrWhiteSpace(svcName)) continue;

                    if (!grouped.TryGetValue(svcPid, out var list))
                    {
                        list = [];
                        grouped[svcPid] = list;
                    }
                    list.Add(svcName.Trim());
                }

                var nextMap = new Dictionary<int, string>(grouped.Count);
                foreach (var kv in grouped)
                {
                    var primary = FormatFriendlyServiceName(kv.Value[0]);
                    nextMap[kv.Key] = kv.Value.Count == 1
                        ? primary
                        : $"{primary} (+{kv.Value.Count - 1})";
                }

                _serviceLabelByPid = nextMap;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SCM-Dienstauflösung für svchost übersprungen.");
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (hScm != IntPtr.Zero) CloseServiceHandle(hScm);
            }
        }
    }

    private static string FormatFriendlyServiceName(string serviceName)
    {
        return serviceName.ToLowerInvariant() switch
        {
            "dosvc" => "Windows: Übermittlungsoptimierung (DoSvc)",
            "wuauserv" => "Windows: Windows Update (wuauserv)",
            "usosvc" => "Windows: Update Orchestrator (UsoSvc)",
            "bits" => "Windows: BITS-Übertragung",
            "dnscache" => "Windows: DNS-Client",
            "nlasvc" => "Windows: Netzwerkerkennung (NlaSvc)",
            "winhttpautoproxysvc" => "Windows: WinHTTP Proxy",
            "wpnservice" => "Windows: Push-Benachrichtigungen",
            "diagtrack" => "Windows: Telemetrie (DiagTrack)",
            "w32time" => "Windows: Zeitgeber (W32Time)",
            "cryptsvc" => "Windows: Zertifikatsdienst (CryptSvc)",
            _ => $"Windows-Dienst: {serviceName}"
        };
    }

    private static string NormalizeKnownAppName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Unknown";
        var n = name.Trim();
        return n.ToLowerInvariant() switch
        {
            "chrome" or "google chrome" => "Chrome",
            "msedge" or "microsoft edge" => "Microsoft Edge",
            "firefox" or "mozilla firefox" => "Firefox",
            "code" or "visual studio code" => "VS Code",
            "spotify" => "Spotify",
            "discord" => "Discord",
            "steam" or "steamwebhelper" => "Steam",
            "telegram" or "telegram desktop" => "Telegram",
            "onedrive" or "microsoft onedrive" => "OneDrive",
            "svchost" => "Windows Services (svchost)",
            "explorer" or "windows explorer" => "Windows Explorer",
            _ => n
        };
    }

    private void MaybeSweepStaleEntries()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - Interlocked.Read(ref _lastSweepUnix) < 120) return;
        Interlocked.Exchange(ref _lastSweepUnix, now);

        if (_friendlyByPath.Count > 4096) _friendlyByPath.Clear();
        if (_pathByAppName.Count > 4096) _pathByAppName.Clear();

        if (_byPid.Count < 500) return;

        foreach (var kv in _byPid)
        {
            if (kv.Key <= 4) continue;
            if (now - kv.Value.LastSeenUnix > 180 && TryQueryExePath(kv.Key) is null)
            {
                _byPid.TryRemove(kv.Key, out _);
            }
        }
    }

    private static string? TryQueryExePath(int pid) => TryQueryExePath(pid, out _);

    /// <summary>
    /// Fragt den vollständigen Bildpfad einer PID über PROCESS_QUERY_LIMITED_INFORMATION ab.
    /// </summary>
    private static string? TryQueryExePath(int pid, out bool processMissing)
    {
        processMissing = false;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
        {
            // ERROR_INVALID_PARAMETER (87) bedeutet, dass die PID nicht mehr existiert (schneller Ausstieg)
            processMissing = Marshal.GetLastWin32Error() == 87;
            return null;
        }

        try
        {
            int capacity = 1024;
            var sb = new StringBuilder(capacity);
            if (QueryFullProcessImageNameW(handle, 0, sb, ref capacity) && capacity > 0)
            {
                return sb.ToString(0, capacity);
            }
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager,
        int infoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);
}
