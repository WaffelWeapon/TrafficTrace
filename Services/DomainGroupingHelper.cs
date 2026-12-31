using System.Net;

namespace TrafficTrace.Services;

/// <summary>
/// Hilfsklasse zur Basis-Domain-Gruppierung (Subdomains zusammenfassen, lokale Geräte erhalten).
/// </summary>
public static class DomainGroupingHelper
{
    private static readonly HashSet<string> TwoPartPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk",
        "com.au", "net.au", "org.au",
        "co.jp", "ne.jp", "or.jp",
        "com.br", "net.br", "org.br",
        "co.at", "or.at", "gv.at",
        "co.nz", "net.nz", "org.nz",
        "com.tr", "co.za", "co.in", "com.mx", "com.cn", "com.tw", "com.sg", "com.hk",
        "eu.org", "home.arpa"
    };

    private static readonly string[] LocalPreservedSuffixes =
    [
        ".local", ".lan", ".home", ".box", ".internal", ".localdomain", ".intranet"
    ];

    /// <summary>
    /// Reduziert Subdomains wie "rr2---sn-4g5e6ns7.googlevideo.com" sauber auf ihre Basis-Domain "googlevideo.com".
    /// IP-Adressen und lokale Heimnetz-Hostnamen (z. B. "synology-nas.local", "fritz.box") behalten ihren Namen.
    /// </summary>
    public static string GetBaseDomain(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "unknown";
        var cleaned = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (cleaned.Length == 0) return "unknown";

        if (IPAddress.TryParse(cleaned, out _))
        {
            return cleaned;
        }

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
        {
            return cleaned;
        }

        // Lokale LAN-Hostnamen unverändert lassen, damit verschiedene Heimnetz-Geräte nicht unter ".local" verschmelzen
        foreach (var suffix in LocalPreservedSuffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.Ordinal))
            {
                return cleaned;
            }
        }

        var lastTwo = $"{parts[^2]}.{parts[^1]}";
        if (TwoPartPublicSuffixes.Contains(lastTwo) && parts.Length >= 3)
        {
            return $"{parts[^3]}.{lastTwo}";
        }

        return lastTwo;
    }

    /// <summary>Prüft, ob ein konkreter Hostname zum aktiven Host-Filter passt (mit oder ohne Domain-Gruppierung).</summary>
    public static bool MatchesHostFilter(string actualHost, string? hostFilter, bool groupDomains)
    {
        if (string.IsNullOrWhiteSpace(hostFilter)) return true;
        if (!groupDomains)
        {
            return actualHost.Equals(hostFilter, StringComparison.OrdinalIgnoreCase);
        }

        return actualHost.Equals(hostFilter, StringComparison.OrdinalIgnoreCase)
               || GetBaseDomain(actualHost).Equals(hostFilter, StringComparison.OrdinalIgnoreCase);
    }
}
