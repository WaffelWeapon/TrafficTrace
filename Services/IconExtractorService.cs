using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Extrahiert echte Windows-Anwendungssymbole (.exe) über die Shell-API (SHGetFileInfoW),
/// speichert sie zweistufig im RAM und als PNG auf der Festplatte und liefert bei unbekannten
/// Prozessen ein farblich harmonisches Standard-SVG mit Initialbuchstaben.
/// </summary>
public sealed class IconExtractorService
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

    private const long FallbackSvgTtlMs = 60_000;
    private readonly AppConfig _config;
    private readonly TrafficDatabase _db;
    private readonly ProcessCacheService _processCache;
    private readonly ILogger<IconExtractorService> _logger;
    private readonly ConcurrentDictionary<string, (byte[] Data, string ContentType, long ExpiresAtTicks)> _ramCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string[]> KnownAppPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Chrome"] = [
            @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
            @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
            @"%LocalAppData%\Google\Chrome\Application\chrome.exe"
        ],
        ["Microsoft Edge"] = [
            @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"
        ],
        ["Firefox"] = [
            @"%ProgramFiles%\Mozilla Firefox\firefox.exe",
            @"%ProgramFiles(x86)%\Mozilla Firefox\firefox.exe"
        ],
        ["VS Code"] = [
            @"%LocalAppData%\Programs\Microsoft VS Code\Code.exe",
            @"%ProgramFiles%\Microsoft VS Code\Code.exe"
        ],
        ["Spotify"] = [
            @"%AppData%\Spotify\Spotify.exe",
            @"%LocalAppData%\Microsoft\WindowsApps\Spotify.exe"
        ],
        ["Discord"] = [
            @"%LocalAppData%\Discord\Update.exe"
        ],
        ["Steam"] = [
            @"%ProgramFiles(x86)%\Steam\steam.exe",
            @"%ProgramFiles%\Steam\steam.exe"
        ],
        ["Telegram"] = [
            @"%AppData%\Telegram Desktop\Telegram.exe",
            @"%LocalAppData%\Telegram Desktop\Telegram.exe"
        ],
        ["OneDrive"] = [
            @"%LocalAppData%\Microsoft\OneDrive\OneDrive.exe",
            @"%ProgramFiles%\Microsoft OneDrive\OneDrive.exe",
            @"%ProgramFiles(x86)%\Microsoft OneDrive\OneDrive.exe"
        ],
        ["Windows Explorer"] = [
            @"%SystemRoot%\explorer.exe"
        ]
    };

    public IconExtractorService(
        AppConfig config,
        TrafficDatabase db,
        ProcessCacheService processCache,
        ILogger<IconExtractorService> logger)
    {
        _config = config;
        _db = db;
        _processCache = processCache;
        _logger = logger;
        Directory.CreateDirectory(_config.IconCacheDir);
    }

    /// <summary>
    /// Liefert das gecachte oder frisch extrahierte Icon (PNG dauerhaft, Fallback-SVG mit 60s-TTL) für eine Anwendung.
    /// </summary>
    public (byte[] Data, string ContentType) GetIcon(string? appName)
    {
        var key = string.IsNullOrWhiteSpace(appName) ? "unknown" : appName.Trim();
        var nowTicks = Environment.TickCount64;
        if (_ramCache.TryGetValue(key, out var cached) && cached.ExpiresAtTicks > nowTicks)
        {
            return (cached.Data, cached.ContentType);
        }

        var loaded = LoadOrExtractIcon(key);
        // Echte .exe-PNGs dauerhaft cachen; Fallback-SVGs nach 60s erneut versuchen, falls die App später startet
        long expires = loaded.ContentType == "image/png" ? long.MaxValue : nowTicks + FallbackSvgTtlMs;
        _ramCache[key] = (loaded.Data, loaded.ContentType, expires);
        return loaded;
    }

    private (byte[] Data, string ContentType) LoadOrExtractIcon(string appName)
    {
        var cacheFile = Path.Combine(_config.IconCacheDir, $"{ComputeSafeHash(appName)}.png");

        // 1. Zuerst im lokalen PNG-Festplattencache nachsehen
        if (File.Exists(cacheFile))
        {
            try
            {
                var cachedBytes = File.ReadAllBytes(cacheFile);
                if (cachedBytes.Length > 0)
                {
                    return (cachedBytes, "image/png");
                }
            }
            catch
            {
                // Bei nicht lesbarer Cache-Datei unten neu extrahieren
            }
        }

        // 2. Ausführbare Datei auflösen und echtes Windows-Shell-Icon extrahieren
        var exePath = ResolveExecutablePath(appName);
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            var pngBytes = TryExtractPngIcon(exePath);
            if (pngBytes is { Length: > 0 })
            {
                try
                {
                    File.WriteAllBytes(cacheFile, pngBytes);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Konnte Icon-Cache für {App} nicht auf Festplatte speichern.", appName);
                }

                return (pngBytes, "image/png");
            }
        }

        // 3. Sauberes Standard-SVG als Fallback für unbekannte oder nicht installierte Prozesse
        var svg = BuildFallbackSvg(appName);
        return (Encoding.UTF8.GetBytes(svg), "image/svg+xml; charset=utf-8");
    }

    /// <summary>
    /// Ermittelt den vollständigen .exe-Pfad über Prozess-Cache, SQLite-Historie und bekannte Windows-Installationspfade.
    /// </summary>
    public string? ResolveExecutablePath(string appName)
    {
        // A. Live-Prozess-Cache
        var fromCache = _processCache.FindPathByAppName(appName);
        if (!string.IsNullOrEmpty(fromCache) && File.Exists(fromCache))
            return fromCache;

        // B. Historischer Pfad aus SQLite (app_metadata / traffic_minute)
        var fromDb = _db.GetAppPath(appName);
        if (!string.IsNullOrEmpty(fromDb) && File.Exists(fromDb))
            return fromDb;

        // C. Bekannte Windows-Standardpfade (liefert auch im --mock-Modus echte lokale Icons)
        if (KnownAppPaths.TryGetValue(appName, out var candidates))
        {
            foreach (var raw in candidates)
            {
                var expanded = Environment.ExpandEnvironmentVariables(raw);
                if (File.Exists(expanded))
                    return expanded;
            }
        }

        // D. Sonderbehandlung für versionierte Discord-Ordner (app-*)
        if (appName.Equals("Discord", StringComparison.OrdinalIgnoreCase))
        {
            var discordRoot = Environment.ExpandEnvironmentVariables(@"%LocalAppData%\Discord");
            if (Directory.Exists(discordRoot))
            {
                try
                {
                    var exe = Directory.EnumerateDirectories(discordRoot, "app-*")
                        .OrderByDescending(d => d)
                        .Select(d => Path.Combine(d, "Discord.exe"))
                        .FirstOrDefault(File.Exists);
                    if (!string.IsNullOrEmpty(exe)) return exe;
                }
                catch { }
            }
        }

        return null;
    }

    private byte[]? TryExtractPngIcon(string exePath)
    {
        // Primär: Win32 SHGetFileInfoW für scharfe 32×32-RGBA-Shell-Icons
        try
        {
            var shinfo = new SHFILEINFOW();
            var res = SHGetFileInfoW(exePath, 0, ref shinfo, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
            {
                try
                {
                    using var icon = Icon.FromHandle(shinfo.hIcon);
                    using var bmp = icon.ToBitmap();
                    using var ms = new MemoryStream();
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
                finally
                {
                    DestroyIcon(shinfo.hIcon);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SHGetFileInfo-Icon-Extraktion fehlgeschlagen für {Path}.", exePath);
        }

        // Sekundärer Fallback: Icon.ExtractAssociatedIcon
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon is not null)
            {
                using var bmp = icon.ToBitmap();
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ExtractAssociatedIcon fehlgeschlagen für {Path}.", exePath);
        }

        return null;
    }

    private static string ComputeSafeHash(string appName)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(appName.ToLowerInvariant()));
        return Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
    }

    /// <summary>
    /// Erzeugt ein konsistentes, deterministisch eingefärbtes SVG-Ersatzsymbol anhand des App-Namens.
    /// </summary>
    public static string BuildFallbackSvg(string appName)
    {
        var label = string.IsNullOrWhiteSpace(appName) ? "?" : appName.Trim();
        var initial = char.ToUpperInvariant(label[0]).ToString();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(label.ToLowerInvariant()));

        string[] bgPalette = ["#EEF2FF", "#F3E8FF", "#E0E7FF", "#EDE9FE", "#DBEAFE", "#F5F3FF", "#E0F2FE", "#E2E8F0"];
        string[] fgPalette = ["#1E40AF", "#6D28D9", "#3730A3", "#5B21B6", "#1D4ED8", "#7C3AED", "#0369A1", "#334155"];

        var idx = hash[0] % bgPalette.Length;
        var bg = bgPalette[idx];
        var fg = fgPalette[idx];
        var safeInitial = System.Net.WebUtility.HtmlEncode(initial);

        return $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="32" height="32" viewBox="0 0 32 32">
              <rect x="1" y="1" width="30" height="30" rx="8" fill="{bg}" stroke="{fg}" stroke-opacity="0.18" stroke-width="1"/>
              <text x="16" y="21" text-anchor="middle" font-family="Segoe UI, Inter, system-ui, sans-serif" font-size="14" font-weight="600" fill="{fg}">{safeInitial}</text>
            </svg>
            """;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFOW psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
