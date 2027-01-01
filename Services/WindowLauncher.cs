using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TrafficTrace.Services;

/// <summary>Ergebnis eines Browser-Startversuchs durch <see cref="WindowLauncher"/>.</summary>
internal enum BrowserLaunchOutcome
{
    LaunchedAppWindow,
    LaunchedDefaultBrowser,
    InvalidUrl,
    NoBrowserAvailable,
    BlockedNoUnelevatedShell,
    LaunchFailed
}

/// <summary>Detailliertes Ergebnis eines Browserstarts für Diagnose und automatisierte Tests.</summary>
internal readonly record struct BrowserLaunchResult(
    BrowserLaunchOutcome Outcome,
    bool UsedDeElevation,
    string? TargetExecutable,
    string? ErrorMessage);

/// <summary>Benutzerkontext der ermittelten nicht erhöhten interaktiven Windows-Shell.</summary>
internal readonly record struct ShellUserContext(
    string? UserSid,
    string? LocalAppDataPath);

/// <summary>
/// Testbare Plattform-Abstraktion für Prozess-Elevation, Registry-/Pfadzugriffe und Win32-Token-Start.
/// </summary>
internal interface IBrowserLaunchPlatform
{
    bool IsCurrentProcessElevated();
    bool TryPrepareUnelevatedShell(out ShellUserContext userContext, out string? error);
    string? ReadAppPath(bool machineWide, string? userSid, string exeName);
    string GetFolderPath(Environment.SpecialFolder folder);
    bool FileExists(string path);
    bool HasDefaultUrlHandler(string? userSid);
    bool LaunchUnelevatedDirect(string exePath, string arguments, string? workingDir);
    bool LaunchUnelevatedDefaultUrl(string safeUrl);
    bool LaunchDeElevatedWithShellToken(string exePath, string commandLine, string? workingDir, out string? error);
}

/// <summary>
/// Öffnet das TrafficTrace-Dashboard entweder im Standard-Browser oder im rahmenlosen Edge-/Chrome-App-Fenster
/// (--app=URL). Läuft TrafficTrace erhöht als Administrator, werden beide Startpfade strikt über das verifizierte,
/// nicht erhöhte Token der interaktiven Desktop-Shell (CreateProcessWithTokenW) de-elevated gestartet —
/// ohne jeglichen unsicheren Fallback auf einen erhöhten Process.Start()-Aufruf.
/// </summary>
public static class WindowLauncher
{
    private static readonly IBrowserLaunchPlatform DefaultPlatform = new Win32BrowserLaunchPlatform();

    /// <summary>Öffnet die Dashboard-URL im Edge-/Chrome-App-Fenster oder als Fallback im Standardbrowser.</summary>
    public static void OpenDashboard(string url, bool preferAppWindow)
    {
        TryOpenDashboard(url, preferAppWindow, DefaultPlatform);
    }

    /// <summary>
    /// Führt die vollständige URL-Prüfung, Browser-Erkennung und (bei Admin-Kontext) strikte De-Elevation aus.
    /// </summary>
    internal static BrowserLaunchResult TryOpenDashboard(
        string url,
        bool preferAppWindow,
        IBrowserLaunchPlatform? platform = null)
    {
        var plat = platform ?? DefaultPlatform;

        if (!TryValidateDashboardUrl(url, out var safeUrl))
        {
            return new BrowserLaunchResult(
                BrowserLaunchOutcome.InvalidUrl,
                UsedDeElevation: false,
                TargetExecutable: null,
                ErrorMessage: "Ungültige Dashboard-URL (nur http/https ohne Steuer- oder Anführungszeichen erlaubt).");
        }

        if (!plat.IsCurrentProcessElevated())
        {
            return LaunchFromNormalProcess(safeUrl, preferAppWindow, plat);
        }

        return LaunchDeElevatedFromAdminProcess(safeUrl, preferAppWindow, plat);
    }

    private static BrowserLaunchResult LaunchFromNormalProcess(
        string safeUrl,
        bool preferAppWindow,
        IBrowserLaunchPlatform plat)
    {
        var chromiumExe = FindChromiumAppBrowser(plat, default);

        if (preferAppWindow && !string.IsNullOrEmpty(chromiumExe))
        {
            var args = $"--app=\"{safeUrl}\" --window-size=1360,860";
            if (plat.LaunchUnelevatedDirect(chromiumExe, args, Path.GetDirectoryName(chromiumExe)))
            {
                return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedAppWindow, false, chromiumExe, null);
            }
        }

        if (plat.HasDefaultUrlHandler(userSid: null))
        {
            if (plat.LaunchUnelevatedDefaultUrl(safeUrl))
            {
                return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedDefaultBrowser, false, null, null);
            }

            return new BrowserLaunchResult(
                BrowserLaunchOutcome.LaunchFailed,
                false,
                null,
                "Standardbrowser konnte die URL nicht öffnen.");
        }

        // Kein registrierter URL-Handler, aber ein Chromium-Browser gefunden (im Nicht-App-Modus als direkter Browserstart)
        if (!preferAppWindow && !string.IsNullOrEmpty(chromiumExe))
        {
            if (plat.LaunchUnelevatedDirect(chromiumExe, $"\"{safeUrl}\"", Path.GetDirectoryName(chromiumExe)))
            {
                return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedDefaultBrowser, false, chromiumExe, null);
            }

            return new BrowserLaunchResult(
                BrowserLaunchOutcome.LaunchFailed,
                false,
                chromiumExe,
                "Browserstart ist fehlgeschlagen.");
        }

        return new BrowserLaunchResult(
            BrowserLaunchOutcome.NoBrowserAvailable,
            false,
            null,
            "Kein unterstützter Browser oder HTTP-Protokollhandler auf dem System gefunden.");
    }

    private static BrowserLaunchResult LaunchDeElevatedFromAdminProcess(
        string safeUrl,
        bool preferAppWindow,
        IBrowserLaunchPlatform plat)
    {
        // Sicherheitsinvariante: Aus einem erhöhten Prozess niemals direkt Process.Start aufrufen.
        // Steht kein verifiziertes nicht erhöhtes Shell-Token bereit (z. B. Explorer nicht aktiv), sauber abbrechen.
        if (!plat.TryPrepareUnelevatedShell(out var shellUser, out var shellError))
        {
            return new BrowserLaunchResult(
                BrowserLaunchOutcome.BlockedNoUnelevatedShell,
                UsedDeElevation: false,
                TargetExecutable: null,
                ErrorMessage: shellError ?? "Kein nicht erhöhter interaktiver Shell-Kontext verfügbar.");
        }

        var chromiumExe = FindChromiumAppBrowser(plat, shellUser);

        // Pfad 1: Edge-/Chrome-App-Fenster (--app) über das nicht erhöhte Benutzer-Token starten
        if (preferAppWindow && !string.IsNullOrEmpty(chromiumExe))
        {
            var cmdLine = $"\"{chromiumExe}\" --app=\"{safeUrl}\" --window-size=1360,860";
            if (plat.LaunchDeElevatedWithShellToken(chromiumExe, cmdLine, Path.GetDirectoryName(chromiumExe), out var appErr))
            {
                return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedAppWindow, true, chromiumExe, null);
            }

            // Falls der App-Browser selbst nicht gestartet werden konnte, kontrolliert auf Pfad 2 (ebenfalls de-elevated) wechseln
            _ = appErr;
        }

        // Pfad 2: Standardbrowser-Fallback über eine vertrauenswürdige Windows-Systembinary im nicht erhöhten Token
        if (plat.HasDefaultUrlHandler(shellUser.UserSid))
        {
            var systemDir = plat.GetFolderPath(Environment.SpecialFolder.System);
            var rundll32Path = Path.Combine(systemDir, "rundll32.exe");
            var urlDllPath = Path.Combine(systemDir, "url.dll");

            if (TryNormalizeBrowserExecutablePath(rundll32Path, plat.FileExists, out var validRundll32)
                && plat.FileExists(urlDllPath))
            {
                var cmdLine = $"\"{validRundll32}\" url.dll,FileProtocolHandler {safeUrl}";
                if (plat.LaunchDeElevatedWithShellToken(validRundll32, cmdLine, systemDir, out var rundllErr))
                {
                    return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedDefaultBrowser, true, validRundll32, null);
                }

                return new BrowserLaunchResult(
                    BrowserLaunchOutcome.LaunchFailed,
                    UsedDeElevation: true,
                    TargetExecutable: validRundll32,
                    ErrorMessage: rundllErr ?? "De-elevated Standardbrowser-Start über url.dll fehlgeschlagen.");
            }

            var windowsDir = plat.GetFolderPath(Environment.SpecialFolder.Windows);
            var explorerPath = Path.Combine(windowsDir, "explorer.exe");
            if (TryNormalizeBrowserExecutablePath(explorerPath, plat.FileExists, out var validExplorer))
            {
                var cmdLine = $"\"{validExplorer}\" \"{safeUrl}\"";
                if (plat.LaunchDeElevatedWithShellToken(validExplorer, cmdLine, windowsDir, out var explorerErr))
                {
                    return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedDefaultBrowser, true, validExplorer, null);
                }

                return new BrowserLaunchResult(
                    BrowserLaunchOutcome.LaunchFailed,
                    UsedDeElevation: true,
                    TargetExecutable: validExplorer,
                    ErrorMessage: explorerErr ?? "De-elevated Standardbrowser-Start über explorer.exe fehlgeschlagen.");
            }

            return new BrowserLaunchResult(
                BrowserLaunchOutcome.LaunchFailed,
                UsedDeElevation: true,
                TargetExecutable: null,
                ErrorMessage: "Keine Windows-Systembinary für den de-elevated URL-Start gefunden.");
        }

        // Kein HTTP-Handler registriert, aber im Nicht-App-Modus ggf. lokaler Chromium-Browser vorhanden
        if (!preferAppWindow && !string.IsNullOrEmpty(chromiumExe))
        {
            var cmdLine = $"\"{chromiumExe}\" \"{safeUrl}\"";
            if (plat.LaunchDeElevatedWithShellToken(chromiumExe, cmdLine, Path.GetDirectoryName(chromiumExe), out var fallbackErr))
            {
                return new BrowserLaunchResult(BrowserLaunchOutcome.LaunchedDefaultBrowser, true, chromiumExe, null);
            }

            return new BrowserLaunchResult(
                BrowserLaunchOutcome.LaunchFailed,
                UsedDeElevation: true,
                TargetExecutable: chromiumExe,
                ErrorMessage: fallbackErr ?? "De-elevated Browserstart fehlgeschlagen.");
        }

        return new BrowserLaunchResult(
            BrowserLaunchOutcome.NoBrowserAvailable,
            UsedDeElevation: false,
            TargetExecutable: null,
            ErrorMessage: "Kein unterstützter Browser oder HTTP-Protokollhandler auf dem System gefunden.");
    }

    /// <summary>
    /// Sucht Edge oder Chrome in sicherer Priorität: zuerst systemweite Installationen (HKLM / Program Files),
    /// anschließend per-User-Installationen (HKU/HKCU / LocalAppData) des Zielbenutzers.
    /// </summary>
    internal static string? FindChromiumAppBrowser(IBrowserLaunchPlatform plat, ShellUserContext shellUser)
    {
        // 1. Systemweite App-Paths (HKLM) — nicht von normalen Benutzern manipulierbar
        foreach (var exeName in new[] { "msedge.exe", "chrome.exe" })
        {
            var regPath = plat.ReadAppPath(machineWide: true, userSid: null, exeName);
            if (TryNormalizeBrowserExecutablePath(regPath, plat.FileExists, out var valid))
                return valid;
        }

        // 2. Systemweite Standard-Installationspfade (Edge, dann Chrome)
        var pfX86 = plat.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = plat.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] systemCandidates =
        [
            Path.Combine(pfX86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pfX86, @"Google\Chrome\Application\chrome.exe")
        ];
        foreach (var candidate in systemCandidates)
        {
            if (TryNormalizeBrowserExecutablePath(candidate, plat.FileExists, out var valid))
                return valid;
        }

        // 3. Per-User App-Paths (im Admin-Fall explizit aus HKU\<ShellUserSid>, sonst HKCU)
        foreach (var exeName in new[] { "msedge.exe", "chrome.exe" })
        {
            var regPath = plat.ReadAppPath(machineWide: false, userSid: shellUser.UserSid, exeName);
            if (TryNormalizeBrowserExecutablePath(regPath, plat.FileExists, out var valid))
                return valid;
        }

        // 4. Per-User Chrome im LocalAppData des interaktiven Benutzers (wird stets im normalen Benutzerkontext gestartet)
        var localAppData = !string.IsNullOrWhiteSpace(shellUser.LocalAppDataPath)
            ? shellUser.LocalAppDataPath
            : plat.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var userChrome = Path.Combine(localAppData, @"Google\Chrome\Application\chrome.exe");
            if (TryNormalizeBrowserExecutablePath(userChrome, plat.FileExists, out var valid))
                return valid;
        }

        return null;
    }

    /// <summary>
    /// Validiert die Dashboard-URL strikt auf http/https ohne Leer-, Steuer- oder Anführungszeichen,
    /// um Befehlszeilen-Injection beim Browserstart zuverlässig auszuschließen.
    /// </summary>
    internal static bool TryValidateDashboardUrl(string? rawUrl, out string safeUrl)
    {
        safeUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;

        var trimmed = rawUrl.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '"' or '\'' or ',' or ';')
                return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        safeUrl = uri.AbsoluteUri;
        return true;
    }

    /// <summary>
    /// Prüft und normalisiert einen Browser-Pfad: nur vollqualifizierte lokale Laufwerkspfade auf .exe
    /// ohne UNC-Freigaben, ohne eingebettete Anführungszeichen/Steuerzeichen und mit existierender Datei.
    /// </summary>
    internal static bool TryNormalizeBrowserExecutablePath(
        string? rawPath,
        Func<string, bool> fileExists,
        out string validPath)
    {
        validPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath)) return false;

        var candidate = rawPath.Trim();
        if (candidate.Length >= 2 && candidate[0] == '"' && candidate[^1] == '"')
        {
            candidate = candidate[1..^1].Trim();
        }

        if (candidate.Length < 7) return false;

        // Eingebettete Anführungszeichen, Steuerzeichen oder ungültige Pfadzeichen ablehnen
        var invalidPathChars = Path.GetInvalidPathChars();
        foreach (var ch in candidate)
        {
            if (char.IsControl(ch) || ch == '"' || Array.IndexOf(invalidPathChars, ch) >= 0)
                return false;
        }

        // Strikte Beschränkung auf lokale Laufwerkspfade (lehnt relative Pfade sowie UNC-Pfade \\server\share ab)
        if (!char.IsAsciiLetter(candidate[0]) || candidate[1] != ':' || (candidate[2] != '\\' && candidate[2] != '/'))
            return false;

        if (!Path.IsPathFullyQualified(candidate))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch
        {
            return false;
        }

        if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!fileExists(fullPath))
            return false;

        validPath = fullPath;
        return true;
    }

    /// <summary>
    /// Produktive Windows-Implementierung auf Basis von Win32-Token-Prüfung und CreateProcessWithTokenW.
    /// </summary>
    internal sealed class Win32BrowserLaunchPlatform : IBrowserLaunchPlatform
    {
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
        private const uint TOKEN_DUPLICATE = 0x0002;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
        private const uint TOKEN_ADJUST_SESSIONID = 0x0100;

        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        private const uint TokenUser = 1;
        private const uint TokenSessionId = 12;
        private const uint TokenElevation = 20;
        private const uint TokenIntegrityLevel = 25;

        private const uint SECURITY_MANDATORY_MEDIUM_RID = 0x00002000;
        private const uint SECURITY_MANDATORY_HIGH_RID = 0x00003000;

        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const int STARTF_USESHOWWINDOW = 0x00000001;
        private const short SW_SHOWNORMAL = 1;

        private static readonly Guid FolderIdLocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");

        public bool IsCurrentProcessElevated()
        {
            return TryInspectCurrentProcessElevation(out bool elevated) && elevated;
        }

        /// <summary>
        /// Prüft direkt über das native Windows-Prozesstoken (TokenElevation + TokenIntegrityLevel),
        /// ob der aktuelle Prozess erhöht oder mindestens auf High-Integrity läuft.
        /// </summary>
        internal static bool TryInspectCurrentProcessElevation(out bool isElevated)
        {
            isElevated = false;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var hToken))
            {
                return false;
            }

            using (hToken)
            {
                if (TryGetTokenIsElevated(hToken, out bool tokenElevated) && tokenElevated)
                {
                    isElevated = true;
                    return true;
                }

                if (TryGetTokenIntegrityRid(hToken, out uint rid) && rid >= SECURITY_MANDATORY_HIGH_RID)
                {
                    isElevated = true;
                    return true;
                }

                isElevated = false;
                return true;
            }
        }

        public bool TryPrepareUnelevatedShell(out ShellUserContext userContext, out string? error)
        {
            userContext = default;
            if (!TryAcquireVerifiedUnelevatedPrimaryToken(out var primaryToken, out userContext, out error))
            {
                return false;
            }

            primaryToken.Dispose();
            return true;
        }

        public string? ReadAppPath(bool machineWide, string? userSid, string exeName)
        {
            var subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
            try
            {
                if (machineWide)
                {
                    using var key = Registry.LocalMachine.OpenSubKey(subKey);
                    return key?.GetValue(null) as string;
                }

                if (!string.IsNullOrWhiteSpace(userSid))
                {
                    using var key = Registry.Users.OpenSubKey($@"{userSid}\{subKey}");
                    if (key?.GetValue(null) is string val && !string.IsNullOrWhiteSpace(val))
                        return val;
                }

                using var hkcuKey = Registry.CurrentUser.OpenSubKey(subKey);
                return hkcuKey?.GetValue(null) as string;
            }
            catch
            {
                return null;
            }
        }

        public string GetFolderPath(Environment.SpecialFolder folder)
        {
            return Environment.GetFolderPath(folder);
        }

        public bool FileExists(string path)
        {
            return File.Exists(path);
        }

        public bool HasDefaultUrlHandler(string? userSid)
        {
            try
            {
                // 1. Benutzer-Auswahl unter Windows 10 / Windows 11 (UserChoiceLatest & UserChoice)
                string[] choicePaths =
                [
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoiceLatest\ProgId",
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice"
                ];

                if (!string.IsNullOrWhiteSpace(userSid))
                {
                    foreach (var p in choicePaths)
                    {
                        using var k = Registry.Users.OpenSubKey($@"{userSid}\{p}");
                        if (k?.GetValue("ProgId") is string pid && !string.IsNullOrWhiteSpace(pid))
                            return true;
                    }
                }
                else
                {
                    foreach (var p in choicePaths)
                    {
                        using var k = Registry.CurrentUser.OpenSubKey(p);
                        if (k?.GetValue("ProgId") is string pid && !string.IsNullOrWhiteSpace(pid))
                            return true;
                    }
                }

                // 2. Klassischer HKCR\http\shell\open\command Fallback
                using var httpCmd = Registry.ClassesRoot.OpenSubKey(@"http\shell\open\command");
                return httpCmd?.GetValue(null) is string cmd && !string.IsNullOrWhiteSpace(cmd);
            }
            catch
            {
                return false;
            }
        }

        public bool LaunchUnelevatedDirect(string exePath, string arguments, string? workingDir)
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    WorkingDirectory = workingDir ?? string.Empty,
                    UseShellExecute = false
                });
                return proc is not null;
            }
            catch
            {
                return false;
            }
        }

        public bool LaunchUnelevatedDefaultUrl(string safeUrl)
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo(safeUrl)
                {
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool LaunchDeElevatedWithShellToken(
            string exePath,
            string commandLine,
            string? workingDir,
            out string? error)
        {
            error = null;

            if (!TryAcquireVerifiedUnelevatedPrimaryToken(out var primaryToken, out _, out error))
            {
                return false;
            }

            using (primaryToken)
            {
                EnablePrivilegeBestEffort("SeImpersonatePrivilege");

                IntPtr envBlock = IntPtr.Zero;
                IntPtr cmdLinePtr = IntPtr.Zero;
                PROCESS_INFORMATION pi = default;

                try
                {
                    bool hasEnv = CreateEnvironmentBlock(out envBlock, primaryToken, bInherit: false);
                    if (!hasEnv)
                    {
                        envBlock = IntPtr.Zero;
                    }

                    // CreateProcessWithTokenW darf den lpCommandLine-Puffer in-place verändern → eigener HGlobal-Puffer
                    cmdLinePtr = Marshal.StringToHGlobalUni(commandLine);

                    var si = new STARTUPINFOW
                    {
                        cb = Marshal.SizeOf<STARTUPINFOW>(),
                        lpDesktop = @"winsta0\default",
                        dwFlags = STARTF_USESHOWWINDOW,
                        wShowWindow = SW_SHOWNORMAL
                    };

                    uint creationFlags = envBlock != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0u;
                    bool ok = CreateProcessWithTokenW(
                        primaryToken,
                        dwLogonFlags: 0,
                        lpApplicationName: exePath,
                        lpCommandLine: cmdLinePtr,
                        dwCreationFlags: creationFlags,
                        lpEnvironment: envBlock,
                        lpCurrentDirectory: string.IsNullOrWhiteSpace(workingDir) ? null : workingDir,
                        ref si,
                        out pi);

                    if (!ok)
                    {
                        int errCode = Marshal.GetLastWin32Error();
                        error = $"CreateProcessWithTokenW fehlgeschlagen (Win32-Fehler {errCode}).";
                        return false;
                    }

                    return true;
                }
                finally
                {
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    if (cmdLinePtr != IntPtr.Zero) Marshal.FreeHGlobal(cmdLinePtr);
                    if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
                }
            }
        }

        /// <summary>
        /// Ermittelt das Primär-Token der aktiven interaktiven Desktop-Shell (explorer.exe) und verifiziert:
        /// 1) Shell-Fenster &amp; PID existieren,
        /// 2) identische, nicht-null interaktive Windows-Sitzung,
        /// 3) Token ist tatsächlich nicht erhöht (TokenIsElevated == 0),
        /// 4) Integrity-Level liegt strikt im normalen Benutzerbereich (Medium, &lt; High).
        /// </summary>
        private static bool TryAcquireVerifiedUnelevatedPrimaryToken(
            out SafeAccessTokenHandle primaryToken,
            out ShellUserContext userContext,
            out string? error)
        {
            primaryToken = SafeAccessTokenHandle.InvalidHandle;
            userContext = default;
            error = null;

            IntPtr shellHwnd = GetShellWindow();
            if (shellHwnd == IntPtr.Zero)
            {
                error = "Windows-Desktop-Shell (Explorer) ist nicht verfügbar.";
                return false;
            }

            uint tid = GetWindowThreadProcessId(shellHwnd, out uint shellPid);
            uint currentPid = unchecked((uint)Environment.ProcessId);
            if (tid == 0 || shellPid == 0 || shellPid == currentPid)
            {
                error = "Prozess-ID der Windows-Desktop-Shell konnte nicht ermittelt werden.";
                return false;
            }

            if (!ProcessIdToSessionId(currentPid, out uint mySessionId)
                || !ProcessIdToSessionId(shellPid, out uint shellSessionId)
                || mySessionId == 0
                || mySessionId != shellSessionId)
            {
                error = "Windows-Sitzung der Desktop-Shell stimmt nicht mit der aktiven interaktiven Sitzung überein.";
                return false;
            }

            using var shellProc = OpenProcess(PROCESS_QUERY_INFORMATION, bInheritHandle: false, shellPid);
            SafeProcessHandle effectiveProc = shellProc;
            SafeProcessHandle? fallbackProc = null;
            try
            {
                if (effectiveProc.IsInvalid)
                {
                    fallbackProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, shellPid);
                    effectiveProc = fallbackProc;
                }

                if (effectiveProc.IsInvalid)
                {
                    error = $"Desktop-Shell-Prozess (PID {shellPid}) konnte nicht geöffnet werden (Win32-Fehler {Marshal.GetLastWin32Error()}).";
                    return false;
                }

                if (!OpenProcessToken(effectiveProc, TOKEN_DUPLICATE | TOKEN_QUERY, out var shellToken))
                {
                    error = $"Prozesstoken der Desktop-Shell konnte nicht geöffnet werden (Win32-Fehler {Marshal.GetLastWin32Error()}).";
                    return false;
                }

                using (shellToken)
                {
                    if (!TryGetTokenSessionId(shellToken, out uint tokenSessionId) || tokenSessionId != mySessionId)
                    {
                        error = "Token-Sitzung der Desktop-Shell passt nicht zur aktuellen Benutzersitzung.";
                        return false;
                    }

                    if (!TryGetTokenIsElevated(shellToken, out bool shellElevated) || shellElevated)
                    {
                        error = "Desktop-Shell-Prozess läuft selbst erhöht; sicherer nicht erhöhter Browserstart abgebrochen.";
                        return false;
                    }

                    if (!TryGetTokenIntegrityRid(shellToken, out uint integrityRid)
                        || integrityRid < SECURITY_MANDATORY_MEDIUM_RID
                        || integrityRid >= SECURITY_MANDATORY_HIGH_RID)
                    {
                        error = $"Ungültiges Integrity-Level des Shell-Tokens (0x{integrityRid:X}); Browserstart abgebrochen.";
                        return false;
                    }

                    const uint desiredPrimaryAccess =
                        TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;

                    if (!DuplicateTokenEx(
                        shellToken,
                        desiredPrimaryAccess,
                        IntPtr.Zero,
                        SecurityImpersonation,
                        TokenPrimary,
                        out var duplicated))
                    {
                        error = $"Duplizieren des nicht erhöhten Shell-Tokens fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).";
                        return false;
                    }

                    string? userSid = TryGetTokenUserSid(duplicated);
                    string? localAppData = TryGetLocalAppDataForToken(duplicated);
                    userContext = new ShellUserContext(userSid, localAppData);
                    primaryToken = duplicated;
                    return true;
                }
            }
            finally
            {
                fallbackProc?.Dispose();
            }
        }

        private static bool TryGetTokenIsElevated(SafeAccessTokenHandle token, out bool isElevated)
        {
            isElevated = false;
            int size = Marshal.SizeOf<TOKEN_ELEVATION>();
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenElevation, buf, (uint)size, out _))
                    return false;

                var info = Marshal.PtrToStructure<TOKEN_ELEVATION>(buf);
                isElevated = info.TokenIsElevated != 0;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static bool TryGetTokenSessionId(SafeAccessTokenHandle token, out uint sessionId)
        {
            sessionId = 0;
            IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
            try
            {
                if (!GetTokenInformation(token, TokenSessionId, buf, sizeof(uint), out _))
                    return false;

                sessionId = unchecked((uint)Marshal.ReadInt32(buf));
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static bool TryGetTokenIntegrityRid(SafeAccessTokenHandle token, out uint rid)
        {
            rid = 0;
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 65536) return false;

            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buf, needed, out _))
                    return false;

                var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buf);
                if (label.Label.Sid == IntPtr.Zero) return false;

                IntPtr countPtr = GetSidSubAuthorityCount(label.Label.Sid);
                if (countPtr == IntPtr.Zero) return false;

                byte subCount = Marshal.ReadByte(countPtr);
                if (subCount == 0) return false;

                IntPtr ridPtr = GetSidSubAuthority(label.Label.Sid, (uint)(subCount - 1));
                if (ridPtr == IntPtr.Zero) return false;

                rid = unchecked((uint)Marshal.ReadInt32(ridPtr));
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static string? TryGetTokenUserSid(SafeAccessTokenHandle token)
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 65536) return null;

            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            IntPtr sidStrPtr = IntPtr.Zero;
            try
            {
                if (!GetTokenInformation(token, TokenUser, buf, needed, out _))
                    return null;

                var user = Marshal.PtrToStructure<TOKEN_USER>(buf);
                if (user.User.Sid == IntPtr.Zero) return null;

                if (!ConvertSidToStringSidW(user.User.Sid, out sidStrPtr) || sidStrPtr == IntPtr.Zero)
                    return null;

                return Marshal.PtrToStringUni(sidStrPtr);
            }
            finally
            {
                if (sidStrPtr != IntPtr.Zero) LocalFree(sidStrPtr);
                Marshal.FreeHGlobal(buf);
            }
        }

        private static string? TryGetLocalAppDataForToken(SafeAccessTokenHandle token)
        {
            IntPtr pPath = IntPtr.Zero;
            bool addedRef = false;
            try
            {
                token.DangerousAddRef(ref addedRef);
                var folderId = FolderIdLocalAppData;
                int hr = SHGetKnownFolderPath(ref folderId, 0, token.DangerousGetHandle(), out pPath);
                if (hr == 0 && pPath != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pPath);
                }
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (pPath != IntPtr.Zero) Marshal.FreeCoTaskMem(pPath);
                if (addedRef) token.DangerousRelease();
            }
        }

        private static void EnablePrivilegeBestEffort(string privilegeName)
        {
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var hToken))
                    return;

                using (hToken)
                {
                    if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
                        return;

                    var tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Privileges = new LUID_AND_ATTRIBUTES
                        {
                            Luid = luid,
                            Attributes = SE_PRIVILEGE_ENABLED
                        }
                    };
                    AdjustTokenPrivileges(hToken, disableAllPrivileges: false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_ELEVATION
        {
            public uint TokenIsElevated;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_MANDATORY_LABEL
        {
            public SID_AND_ATTRIBUTES Label;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_USER
        {
            public SID_AND_ATTRIBUTES User;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID_AND_ATTRIBUTES
        {
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privileges;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOW
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern SafeProcessHandle OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr processHandle,
            uint desiredAccess,
            out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            SafeProcessHandle processHandle,
            uint desiredAccess,
            out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            SafeAccessTokenHandle tokenHandle,
            uint tokenInformationClass,
            IntPtr tokenInformation,
            uint tokenInformationLength,
            out uint returnLength);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateTokenEx(
            SafeAccessTokenHandle hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int impersonationLevel,
            int tokenType,
            out SafeAccessTokenHandle phNewToken);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr ptrSid);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            SafeAccessTokenHandle tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessWithTokenW(
            SafeAccessTokenHandle hToken,
            uint dwLogonFlags,
            string? lpApplicationName,
            IntPtr lpCommandLine,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("userenv.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateEnvironmentBlock(
            out IntPtr lpEnvironment,
            SafeAccessTokenHandle hToken,
            [MarshalAs(UnmanagedType.Bool)] bool bInherit);

        [DllImport("userenv.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetKnownFolderPath(
            ref Guid rfid,
            uint dwFlags,
            IntPtr hToken,
            out IntPtr ppszPath);
    }
}
