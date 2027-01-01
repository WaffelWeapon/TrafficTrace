using System.Net;

namespace TrafficTrace.Services;

/// <summary>Ergebnis der vollständigen Kestrel-Bindungsprüfung über alle Konfigurationsquellen.</summary>
internal sealed record BindingValidationResult(
    bool IsValid,
    IReadOnlyList<string> ListenUrls,
    string PrimaryListenUrl,
    IReadOnlyList<string> AllowedHosts,
    bool HasOnlyKestrelEndpoints,
    string? ErrorMessage);

/// <summary>
/// Validiert sämtliche möglichen Kestrel-Bindungsquellen (--urls, --port, ASPNETCORE_URLS, DOTNET_URLS,
/// HTTP_PORTS/HTTPS_PORTS sowie IConfiguration / Kestrel:Endpoints) strikt auf lokale Loopback-Adressen
/// (localhost, 127.0.0.1, ::1), sodass keine nicht lokale Bindung unbemerkt geöffnet werden kann.
/// </summary>
internal static class NetworkBindingGuard
{
    private const int DefaultPort = 5180;

    private static readonly string[] WildcardPortEnvKeys =
    [
        "ASPNETCORE_HTTP_PORTS",
        "ASPNETCORE_HTTPS_PORTS",
        "DOTNET_HTTP_PORTS",
        "DOTNET_HTTPS_PORTS"
    ];

    /// <summary>
    /// Prüft CLI-Argumente, Umgebungsvariablen und optionale IConfiguration vollständig auf reine Loopback-Bindungen.
    /// </summary>
    public static BindingValidationResult ValidateAndResolve(
        string[] args,
        IReadOnlyDictionary<string, string?>? environmentVariables = null,
        IConfiguration? configuration = null)
    {
        string? GetEnv(string key)
        {
            if (environmentVariables is not null)
            {
                return environmentVariables.TryGetValue(key, out var val) ? val : null;
            }
            return Environment.GetEnvironmentVariable(key);
        }

        // 1. Wildcard-Port-Variablen (HTTP_PORTS / HTTPS_PORTS) ablehnen, da ASP.NET Core diese an * (alle Interfaces) bindet
        foreach (var envKey in WildcardPortEnvKeys)
        {
            var val = GetEnv(envKey);
            if (!string.IsNullOrWhiteSpace(val))
            {
                return Invalid(
                    $"Unsichere Wildcard-Portkonfiguration über Umgebungsvariable '{envKey}={val.Trim()}' abgelehnt. " +
                    "TrafficTrace erlaubt ausschließlich lokale Loopback-Bindungen (localhost, 127.0.0.1, [::1]) über --port oder --urls.");
            }
        }

        if (configuration is not null)
        {
            foreach (var cfgKey in new[] { "HTTP_PORTS", "HTTPS_PORTS" })
            {
                var cfgVal = configuration[cfgKey];
                if (!string.IsNullOrWhiteSpace(cfgVal))
                {
                    return Invalid(
                        $"Unsichere Wildcard-Portkonfiguration über Konfiguration '{cfgKey}={cfgVal.Trim()}' abgelehnt. " +
                        "TrafficTrace erlaubt ausschließlich lokale Loopback-Bindungen (localhost, 127.0.0.1, [::1]).");
                }
            }
        }

        // 2. CLI --port prüfen (alle Vorkommen validieren)
        int listenPort = DefaultPort;
        if (!TryExtractPortArg(args, out var portProvided, out var parsedPort, out var portErr))
        {
            return Invalid(portErr!);
        }
        if (portProvided)
        {
            listenPort = parsedPort;
        }

        var validatedUrls = new List<string>();
        var allowedHosts = new List<string>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool ValidateUrlList(string rawList, string sourceName, bool addToListenUrls, out string? error)
        {
            error = null;
            var segments = rawList.Split(';', StringSplitOptions.TrimEntries);
            int validInList = 0;

            foreach (var segment in segments)
            {
                if (string.IsNullOrEmpty(segment))
                {
                    // Abschließendes oder doppeltes Semikolon tolerieren, solange insgesamt gültige URLs enthalten sind
                    continue;
                }

                if (!TryValidateSingleLoopbackUrl(segment, out var normalized, out var canonicalHost, out var singleErr))
                {
                    error = $"Unsichere oder ungültige Netzwerkbindung in {sourceName}: {singleErr}";
                    return false;
                }

                validInList++;
                if (addToListenUrls)
                {
                    if (seenUrls.Add(normalized))
                    {
                        validatedUrls.Add(normalized);
                    }
                    if (seenHosts.Add(canonicalHost))
                    {
                        allowedHosts.Add(canonicalHost);
                    }
                }
            }

            if (validInList == 0)
            {
                error = $"Leere URL-Konfiguration in {sourceName}.";
                return false;
            }

            return true;
        }

        // 3. Sämtliche CLI --urls-Vorkommen sammeln und vollständig prüfen
        if (!TryExtractAllUrlsArgs(args, out var cliUrlArgs, out var cliUrlErr))
        {
            return Invalid(cliUrlErr!);
        }

        bool hasExplicitUrlsSource = false;
        if (cliUrlArgs.Count > 0)
        {
            hasExplicitUrlsSource = true;
            foreach (var rawCli in cliUrlArgs)
            {
                if (!ValidateUrlList(rawCli, "--urls", addToListenUrls: true, out var err))
                {
                    return Invalid(err!);
                }
            }
        }
        else
        {
            // Alle gesetzten Umgebungs-/Konfigurationsquellen auf Sicherheit prüfen; nur die höchstpriorisierte Quelle binden
            var aspNetUrls = GetEnv("ASPNETCORE_URLS");
            var dotnetUrls = GetEnv("DOTNET_URLS");
            var configUrls = configuration?["urls"];

            bool primaryEnvSelected = false;

            if (!string.IsNullOrWhiteSpace(aspNetUrls))
            {
                hasExplicitUrlsSource = true;
                if (!ValidateUrlList(aspNetUrls, "ASPNETCORE_URLS", addToListenUrls: !primaryEnvSelected, out var err))
                {
                    return Invalid(err!);
                }
                primaryEnvSelected = true;
            }

            if (!string.IsNullOrWhiteSpace(dotnetUrls))
            {
                hasExplicitUrlsSource = true;
                if (!ValidateUrlList(dotnetUrls, "DOTNET_URLS", addToListenUrls: !primaryEnvSelected, out var err))
                {
                    return Invalid(err!);
                }
                primaryEnvSelected = true;
            }

            if (!string.IsNullOrWhiteSpace(configUrls)
                && !string.Equals(configUrls, aspNetUrls, StringComparison.Ordinal)
                && !string.Equals(configUrls, dotnetUrls, StringComparison.Ordinal))
            {
                hasExplicitUrlsSource = true;
                if (!ValidateUrlList(configUrls, "Konfiguration 'urls'", addToListenUrls: !primaryEnvSelected, out var err))
                {
                    return Invalid(err!);
                }
            }
        }

        // 4. Kestrel:Endpoints aus IConfiguration (appsettings*.json / ASPNETCORE_Kestrel__Endpoints__*) immer vollständig prüfen
        bool hasKestrelEndpoints = false;
        if (configuration is not null)
        {
            var endpointsSection = configuration.GetSection("Kestrel:Endpoints");
            foreach (var ep in endpointsSection.GetChildren())
            {
                hasKestrelEndpoints = true;
                var epUrl = ep["Url"];
                if (string.IsNullOrWhiteSpace(epUrl))
                {
                    return Invalid(
                        $"Kestrel-Endpunkt 'Kestrel:Endpoints:{ep.Key}' besitzt keine explizite Loopback-URL und wurde aus Sicherheitsgründen abgelehnt.");
                }

                if (!ValidateUrlList(epUrl, $"Kestrel:Endpoints:{ep.Key}:Url", addToListenUrls: true, out var err))
                {
                    return Invalid(err!);
                }
            }
        }

        // 5. Standard-Loopback-Adresse, falls keine URL-Quelle explizit gesetzt wurde
        if (validatedUrls.Count == 0)
        {
            var defaultUrl = $"http://localhost:{listenPort}";
            validatedUrls.Add(defaultUrl);
            allowedHosts.Add("localhost");
        }

        return new BindingValidationResult(
            IsValid: true,
            ListenUrls: validatedUrls,
            PrimaryListenUrl: validatedUrls[0],
            AllowedHosts: allowedHosts,
            HasOnlyKestrelEndpoints: hasKestrelEndpoints && !hasExplicitUrlsSource,
            ErrorMessage: null);
    }

    /// <summary>
    /// Prüft eine einzelne Bindungs-URL strikt auf http/https, gültigen Port und reinen Loopback-Host
    /// (localhost, 127.0.0.1 oder [::1]). Lehnt Wildcards (0.0.0.0, *, +, [::]) und alle LAN-/externen IPs ab.
    /// </summary>
    internal static bool TryValidateSingleLoopbackUrl(
        string candidate,
        out string normalizedUrl,
        out string canonicalHost,
        out string? error)
    {
        normalizedUrl = string.Empty;
        canonicalHost = string.Empty;
        error = null;

        var trimmed = candidate?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Leere URL.";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                error = $"URL '{trimmed}' enthält unzulässige Leer- oder Steuerzeichen.";
                return false;
            }
        }

        string scheme;
        string rest;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "http";
            rest = trimmed["http://".Length..];
        }
        else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "https";
            rest = trimmed["https://".Length..];
        }
        else
        {
            error = $"URL '{trimmed}' verwendet ein nicht unterstütztes Schema (nur http:// oder https:// erlaubt).";
            return false;
        }

        // Keine Query-, Fragment-, UserInfo- oder Pfad-Tricks in Bindungs-URLs zulassen
        if (rest.IndexOfAny(['@', '?', '#']) >= 0)
        {
            error = $"URL '{trimmed}' enthält unzulässige Komponenten (UserInfo, Query oder Fragment).";
            return false;
        }

        var slashIdx = rest.IndexOf('/');
        string authority;
        if (slashIdx >= 0)
        {
            var pathPart = rest[slashIdx..];
            if (pathPart != "/")
            {
                error = $"URL '{trimmed}' darf keinen Pfadbestandteil außer '/' enthalten.";
                return false;
            }
            authority = rest[..slashIdx];
        }
        else
        {
            authority = rest;
        }

        if (string.IsNullOrEmpty(authority))
        {
            error = $"URL '{trimmed}' enthält keinen Hostnamen.";
            return false;
        }

        // Rohen Host und Port vor Uri-Kanonisierung extrahieren (verhindert Oktal-/Dezimal-IP-Umgehungen wie 0177.0.0.1)
        string rawHost;
        string? rawPort = null;
        if (authority.StartsWith('['))
        {
            int closeBracket = authority.IndexOf(']');
            if (closeBracket <= 1)
            {
                error = $"Ungültige IPv6-Syntax in URL '{trimmed}'.";
                return false;
            }

            rawHost = authority[..(closeBracket + 1)];
            if (closeBracket + 1 < authority.Length)
            {
                if (authority[closeBracket + 1] != ':')
                {
                    error = $"Ungültige Port-Syntax in URL '{trimmed}'.";
                    return false;
                }
                rawPort = authority[(closeBracket + 2)..];
            }
        }
        else
        {
            int firstColon = authority.IndexOf(':');
            if (firstColon >= 0)
            {
                if (authority.IndexOf(':', firstColon + 1) >= 0)
                {
                    error = $"Ungültige IPv6-Bindung ohne eckige Klammern in URL '{trimmed}'.";
                    return false;
                }
                rawHost = authority[..firstColon];
                rawPort = authority[(firstColon + 1)..];
            }
            else
            {
                rawHost = authority;
            }
        }

        int port;
        if (rawPort is not null)
        {
            if (!int.TryParse(rawPort, out port) || port < 1 || port > 65535)
            {
                error = $"Ungültiger Port '{rawPort}' in URL '{trimmed}' (erlaubt: 1–65535).";
                return false;
            }
        }
        else
        {
            port = scheme == "https" ? 443 : 80;
        }

        // Strikte Prüfung auf zulässige Loopback-Ziele: localhost, 127.0.0.1 oder [::1]
        if (rawHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            canonicalHost = "localhost";
            normalizedUrl = $"{scheme}://localhost:{port}";
        }
        else if (rawHost.Equals("127.0.0.1", StringComparison.Ordinal))
        {
            canonicalHost = "127.0.0.1";
            normalizedUrl = $"{scheme}://127.0.0.1:{port}";
        }
        else if (rawHost.StartsWith('[') && rawHost.EndsWith(']'))
        {
            var inner = rawHost[1..^1];
            if (inner.Contains(':')
                && IPAddress.TryParse(inner, out var ip6)
                && ip6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                && IPAddress.IPv6Loopback.Equals(ip6))
            {
                canonicalHost = "::1";
                normalizedUrl = $"{scheme}://[::1]:{port}";
            }
            else
            {
                error = $"Nicht lokale IPv6-Bindung '{rawHost}' in URL '{trimmed}' abgelehnt (erlaubt sind nur localhost, 127.0.0.1 und [::1]).";
                return false;
            }
        }
        else
        {
            error = $"Nicht lokale Netzwerkbindung '{rawHost}' in URL '{trimmed}' abgelehnt (erlaubt sind nur localhost, 127.0.0.1 und [::1]).";
            return false;
        }

        // Zusätzliche Validierung über System.Uri als Plausibilitätsprüfung
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out _))
        {
            error = $"URL '{trimmed}' konnte nicht als gültige URI geparst werden.";
            return false;
        }

        return true;
    }

    private static bool TryExtractPortArg(string[] args, out bool provided, out int port, out string? error)
    {
        provided = false;
        port = DefaultPort;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string? rawValue = null;
            if (args[i].Equals("--port", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Parameter '--port' erfordert eine gültige Portnummer (1–65535).";
                    return false;
                }
                rawValue = args[++i];
            }
            else if (args[i].StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
            {
                rawValue = args[i]["--port=".Length..];
            }

            if (rawValue is not null)
            {
                if (!int.TryParse(rawValue.Trim(), out var parsed) || parsed < 1 || parsed > 65535)
                {
                    error = $"Ungültiger Wert '{rawValue}' für '--port' (erlaubt: 1–65535).";
                    return false;
                }
                provided = true;
                port = parsed;
            }
        }

        return true;
    }

    private static bool TryExtractAllUrlsArgs(string[] args, out List<string> values, out string? error)
    {
        values = [];
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--urls", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = "Parameter '--urls' erfordert mindestens eine gültige lokale Loopback-URL.";
                    return false;
                }
                values.Add(args[++i]);
            }
            else if (args[i].StartsWith("--urls=", StringComparison.OrdinalIgnoreCase))
            {
                var val = args[i]["--urls=".Length..];
                if (string.IsNullOrWhiteSpace(val))
                {
                    error = "Parameter '--urls=' darf nicht leer sein.";
                    return false;
                }
                values.Add(val);
            }
        }

        return true;
    }

    private static BindingValidationResult Invalid(string message)
        => new(false, Array.Empty<string>(), string.Empty, Array.Empty<string>(), false, message);
}
