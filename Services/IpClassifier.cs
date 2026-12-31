using System.Collections.Immutable;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TrafficTrace.Services;

/// <summary>
/// Repräsentiert ein aktives lokales Subnetz-Präfix (IPv4 oder IPv6) eines Windows-Netzwerkadapters.
/// </summary>
public readonly record struct IpSubnetPrefix(
    AddressFamily Family,
    byte[] AddressBytes,
    int PrefixLength
);

/// <summary>
/// Klassifiziert IP-Adressen und Hostnamen auf dem ETW-Hotpath in Loopback, Multicast/Broadcast,
/// lokales Netzwerk (LAN / Heimnetz / VPN-Mesh / On-Link-IPv6) oder externes Internet.
/// </summary>
public static class IpClassifier
{
    private static readonly string[] LocalHostSuffixes =
    [
        ".local",
        ".lan",
        ".home",
        ".box",
        ".internal",
        ".home.arpa",
        ".localdomain",
        ".intranet"
    ];

    public static bool IsLoopbackOrUnspecified(IPAddress ip)
    {
        return IPAddress.IsLoopback(ip)
               || ip.Equals(IPAddress.Any)
               || ip.Equals(IPAddress.IPv6Any)
               || ip.Equals(IPAddress.None)
               || ip.Equals(IPAddress.IPv6None);
    }

    /// <summary>
    /// Erkennt lokales Discovery-/Protokoll-Grundrauschen (Multicast, Broadcast, Link-Local).
    /// </summary>
    public static bool IsMulticastBroadcastOrLinkLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!ip.TryWriteBytes(bytes, out _)) return false;

            if (bytes[0] == 255 && bytes[1] == 255 && bytes[2] == 255 && bytes[3] == 255) return true;
            if (bytes[0] >= 224 && bytes[0] <= 239) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6Multicast || ip.IsIPv6LinkLocal;
        }

        return false;
    }

    /// <summary>
    /// Liest die aktiven lokalen Netzwerkgrenzen (IPv4 und IPv6 /64 Heimnetz-Präfixe) aus den Windows-Netzwerkadaptern.
    /// Dadurch wird auch lokaler IPv6-LAN-Traffic über globale Provider-Präfixe zuverlässig als lokal erkannt.
    /// </summary>
    public static ImmutableArray<IpSubnetPrefix> ExtractActiveLocalSubnets()
    {
        var builder = ImmutableArray.CreateBuilder<IpSubnetPrefix>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var addr = unicast.Address;
                    if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
                    if (IsLoopbackOrUnspecified(addr)) continue;

                    int prefixLen = unicast.PrefixLength;
                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                    {
                        if (prefixLen is >= 8 and <= 30)
                        {
                            builder.Add(new IpSubnetPrefix(AddressFamily.InterNetwork, addr.GetAddressBytes(), prefixLen));
                        }
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        if (!addr.IsIPv6LinkLocal && prefixLen is >= 48 and <= 120)
                        {
                            builder.Add(new IpSubnetPrefix(AddressFamily.InterNetworkV6, addr.GetAddressBytes(), prefixLen));
                        }
                    }
                }
            }
        }
        catch
        {
            // Fehler bei der Netzwerkadapter-Abfrage still ignorieren
        }
        return builder.ToImmutable();
    }

    /// <summary>
    /// Bestimmt, ob eine Ziel-IP zum lokalen Netzwerk (LAN / Heimnetz / VPN-Mesh / On-Link-IPv6) gehört.
    /// Zero-Allocation-Hotpath für ImmutableArray&lt;IpSubnetPrefix&gt; ohne Interface-Boxing.
    /// </summary>
    public static bool IsLocalNetworkIp(IPAddress ip, ImmutableArray<IpSubnetPrefix> localSubnets)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IsKnownLocalRange(ip)) return true;

        if (!localSubnets.IsDefaultOrEmpty)
        {
            Span<byte> targetBytes = stackalloc byte[16];
            if (ip.TryWriteBytes(targetBytes, out int written))
            {
                var targetSlice = targetBytes[..written];
                for (int i = 0; i < localSubnets.Length; i++)
                {
                    var sub = localSubnets[i];
                    if (sub.Family == ip.AddressFamily && MatchesPrefix(targetSlice, sub.AddressBytes, sub.PrefixLength))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Bestimmt, ob eine Ziel-IP zum lokalen Netzwerk (LAN / Heimnetz / VPN-Mesh / On-Link-IPv6) gehört.
    /// </summary>
    public static bool IsLocalNetworkIp(IPAddress ip, IReadOnlyList<IpSubnetPrefix>? localSubnets = null)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IsKnownLocalRange(ip)) return true;

        // Aktive On-Link-Subnetz-Präfixe prüfen (erfasst auch globalen IPv6-/64-Heimnetz-Traffic)
        if (localSubnets is { Count: > 0 })
        {
            Span<byte> targetBytes = stackalloc byte[16];
            if (ip.TryWriteBytes(targetBytes, out int written))
            {
                var targetSlice = targetBytes[..written];
                for (int i = 0; i < localSubnets.Count; i++)
                {
                    var sub = localSubnets[i];
                    if (sub.Family == ip.AddressFamily && MatchesPrefix(targetSlice, sub.AddressBytes, sub.PrefixLength))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsKnownLocalRange(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!ip.TryWriteBytes(b, out _)) return false;

            if (b[0] == 10) return true;                                        // 10.0.0.0/8 (RFC 1918)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;           // 172.16.0.0/12 (RFC 1918)
            if (b[0] == 192 && b[1] == 168) return true;                        // 192.168.0.0/16 (RFC 1918)
            if (b[0] == 169 && b[1] == 254) return true;                        // 169.254.0.0/16 (Link-Local)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;          // 100.64.0.0/10 (Tailscale / CGNAT)
            if (b[0] == 127) return true;                                       // 127.0.0.0/8 (Loopback)
            if (b[0] >= 224) return true;                                       // Multicast (224..239) und Broadcast
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal)
                return true;

            Span<byte> b = stackalloc byte[16];
            if (ip.TryWriteBytes(b, out _))
            {
                // Unique Local Addresses fc00::/7 (fc00..fdff, lokales IPv6-Netz)
                if ((b[0] & 0xFE) == 0xFC) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fallback-Klassifikation anhand des Hostnamens oder IP-Strings (z. B. für DB-Migration und Hostnamen-Checks).
    /// </summary>
    public static bool IsLocalHostNameOrIp(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var cleaned = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (cleaned.Length == 0) return false;

        if (IPAddress.TryParse(cleaned, out var parsed))
        {
            return IsLocalNetworkIp(parsed);
        }

        if (cleaned == "localhost") return true;

        // Einstufige NetBIOS-/mDNS-Hostnamen ohne Punkt (z. B. "nas", "desktop-pc", "router") gelten als lokal
        if (!cleaned.Contains('.')) return true;

        foreach (var suffix in LocalHostSuffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool MatchesPrefix(ReadOnlySpan<byte> addr, ReadOnlySpan<byte> net, int prefixLength)
    {
        if (addr.Length != net.Length) return false;
        int fullBytes = prefixLength / 8;
        int remBits = prefixLength % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (addr[i] != net[i]) return false;
        }

        if (remBits > 0 && fullBytes < addr.Length)
        {
            byte mask = (byte)(0xFF << (8 - remBits));
            if ((addr[fullBytes] & mask) != (net[fullBytes] & mask))
                return false;
        }

        return true;
    }
}
