using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace TrafficTrace.Services;

/// <summary>
/// Verwaltet den stillen Windows-Autostart mit höchsten Privilegien (ohne UAC-Abfrage und ohne PowerShell-Fenster)
/// über die Windows-Aufgabenplanung (schtasks.exe + sprachunabhängiges Task-XML).
/// </summary>
public sealed class AutostartService
{
    public const string TaskName = "TrafficTrace";
    private const long CacheTtlMs = 15_000;

    private readonly ILogger<AutostartService> _logger;
    private readonly object _cacheLock = new();
    private bool _cachedEnabled;
    private long _cachedAtTicks;

    public AutostartService(ILogger<AutostartService> logger)
    {
        _logger = logger;
    }

    internal void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedAtTicks = 0;
        }
    }

    /// <summary>Prüft mit 15-Sekunden-TTL-Cache, ob die Windows-Autostart-Aufgabe registriert ist.</summary>
    public bool IsEnabled()
    {
        var now = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_cachedAtTicks > 0 && (now - _cachedAtTicks) < CacheTtlMs)
            {
                return _cachedEnabled;
            }
        }

        bool enabled = QueryTaskExists();
        lock (_cacheLock)
        {
            _cachedEnabled = enabled;
            _cachedAtTicks = Environment.TickCount64;
        }
        return enabled;
    }

    private static bool QueryTaskExists()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Aktiviert oder deaktiviert den Autostart in der Aufgabenplanung.
    /// Startet sich bei fehlenden Admin-Rechten einmalig erhöht (UAC) mit --enable-autostart / --disable-autostart.
    /// </summary>
    public (bool Success, string Message) SetEnabled(bool enabled, string exePath, bool isAdmin)
    {
        InvalidateCache();

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return (false, "Ausführbare Datei (TrafficTrace.exe) wurde nicht gefunden.");
        }

        // Ohne Admin-Rechte eine erhöhte Hilfsinstanz mit --enable-autostart / --disable-autostart starten
        if (!isAdmin)
        {
            try
            {
                var flag = enabled ? "--enable-autostart" : "--disable-autostart";
                var psi = new ProcessStartInfo(exePath, flag)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(10_000);

                var actual = IsEnabled();
                if (actual == enabled)
                {
                    return (true, enabled
                        ? "Autostart aktiviert (startet beim Login still mit Admin-Rechten in der Ausklappleiste)."
                        : "Autostart wurde deaktiviert.");
                }
                return (false, "Autostart konnte nicht geändert werden.");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "UAC-Abfrage wurde abgebrochen.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Erhöhter Autostart-Aufruf fehlgeschlagen.");
                return (false, $"Fehler: {ex.Message}");
            }
        }

        return enabled ? RegisterScheduledTask(exePath) : RemoveScheduledTask();
    }

    private (bool Success, string Message) RegisterScheduledTask(string exePath)
    {
        var tempXml = Path.Combine(Path.GetTempPath(), $"traffictrace_task_{Guid.NewGuid():N}.xml");
        try
        {
            var identity = WindowsIdentity.GetCurrent();
            var userId = identity.User?.Value ?? identity.Name;
            var author = SecurityElement.Escape(identity.Name) ?? "TrafficTrace";
            var escapedUser = SecurityElement.Escape(userId) ?? author;
            var escapedExe = SecurityElement.Escape(exePath);
            var workDir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory);

            var xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <RegistrationInfo>
                    <Author>{author}</Author>
                    <Description>Startet TrafficTrace automatisch beim Windows-Login still in der Ausklappleiste (mit ETW-Rechten).</Description>
                  </RegistrationInfo>
                  <Triggers>
                    <LogonTrigger>
                      <Enabled>true</Enabled>
                      <UserId>{escapedUser}</UserId>
                    </LogonTrigger>
                  </Triggers>
                  <Principals>
                    <Principal id="Author">
                      <UserId>{escapedUser}</UserId>
                      <LogonType>InteractiveToken</LogonType>
                      <RunLevel>HighestAvailable</RunLevel>
                    </Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <AllowHardTerminate>true</AllowHardTerminate>
                    <StartWhenAvailable>true</StartWhenAvailable>
                    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                    <IdleSettings>
                      <StopOnIdleEnd>false</StopOnIdleEnd>
                      <RestartOnIdle>false</RestartOnIdle>
                    </IdleSettings>
                    <AllowStartOnDemand>true</AllowStartOnDemand>
                    <Enabled>true</Enabled>
                    <Hidden>false</Hidden>
                    <RunOnlyIfIdle>false</RunOnlyIfIdle>
                    <WakeToRun>false</WakeToRun>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>7</Priority>
                  </Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>"{escapedExe}"</Command>
                      <Arguments>--autostart</Arguments>
                      <WorkingDirectory>{workDir}</WorkingDirectory>
                    </Exec>
                  </Actions>
                </Task>
                """;

            File.WriteAllText(tempXml, xml, Encoding.Unicode);

            var (exitCode, stderr) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
            InvalidateCache();
            if (exitCode == 0)
            {
                _logger.LogInformation("Windows-Autostart-Aufgabe '{TaskName}' erfolgreich eingerichtet.", TaskName);
                return (true, "Autostart aktiviert (startet beim Login still in der Ausklappleiste).");
            }

            _logger.LogWarning("schtasks /Create fehlgeschlagen (Code {Code}): {Err}", exitCode, stderr);
            return (false, $"Aufgabenplanung meldete Fehler ({exitCode}): {stderr}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Einrichten des Autostarts.");
            return (false, $"Fehler beim Einrichten: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    private (bool Success, string Message) RemoveScheduledTask()
    {
        try
        {
            var (exitCode, stderr) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            InvalidateCache();
            if (exitCode == 0 || !IsEnabled())
            {
                _logger.LogInformation("Windows-Autostart-Aufgabe '{TaskName}' entfernt.", TaskName);
                return (true, "Autostart wurde deaktiviert.");
            }
            return (false, $"Aufgabe konnte nicht entfernt werden ({exitCode}): {stderr}");
        }
        catch (Exception ex)
        {
            return (false, $"Fehler beim Deaktivieren: {ex.Message}");
        }
    }

    private static (int ExitCode, string StdErr) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null) return (-1, "schtasks.exe konnte nicht gestartet werden.");

        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "Zeitüberschreitung beim Aufruf von schtasks.exe.");
        }

        var err = errTask.Wait(1000) ? errTask.Result : string.Empty;
        return (proc.ExitCode, err.Trim());
    }
}
