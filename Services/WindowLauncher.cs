using System.Diagnostics;
using Microsoft.Win32;

namespace TrafficTrace.Services;

/// <summary>
/// Öffnet das TrafficTrace-Dashboard entweder im Standard-Browser oder
/// im rahmenlosen Edge-/Chrome-App-Fenster (--app=URL) für echtes Desktop-App-Feeling.
/// </summary>
public static class WindowLauncher
{
    private static readonly string[] EdgeCandidatePaths =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe")
    ];

    private static readonly string[] ChromeCandidatePaths =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
    ];

    /// <summary>Öffnet die Dashboard-URL im Edge-/Chrome-App-Fenster oder als Fallback im Standardbrowser.</summary>
    public static void OpenDashboard(string url, bool preferAppWindow)
    {
        if (preferAppWindow)
        {
            var browserExe = FindChromiumAppBrowser();
            if (!string.IsNullOrEmpty(browserExe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = browserExe,
                        Arguments = $"--app=\"{url}\" --window-size=1360,860",
                        UseShellExecute = false
                    });
                    return;
                }
                catch
                {
                    // Fallback auf den Standardbrowser des Systems
                }
            }
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private static string? FindChromiumAppBrowser()
    {
        var fromReg = TryReadAppPath("msedge.exe") ?? TryReadAppPath("chrome.exe");
        if (!string.IsNullOrEmpty(fromReg) && File.Exists(fromReg))
            return fromReg;

        foreach (var path in EdgeCandidatePaths)
        {
            if (File.Exists(path)) return path;
        }
        foreach (var path in ChromeCandidatePaths)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string? TryReadAppPath(string exeName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            if (key?.GetValue(null) is string val && !string.IsNullOrWhiteSpace(val))
                return val.Trim('"');
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            if (key?.GetValue(null) is string val && !string.IsNullOrWhiteSpace(val))
                return val.Trim('"');
        }
        catch { }

        return null;
    }
}
