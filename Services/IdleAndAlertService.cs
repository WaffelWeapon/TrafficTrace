using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Überwacht Nutzer-Inaktivität (Win32 GetLastInputInfo) für den „Abwesenheits-Traffic“-Filter
/// sowie ungewöhnliche Upload-Spitzen einzelner Apps (Upload-Spike-Wächter).
/// </summary>
public sealed class IdleAndAlertService : BackgroundService
{
    private const int UploadWindowSeconds = 300;
    private const int UploadAlertCooldownSeconds = 1800;

    private readonly TrafficDatabase _db;
    private readonly TrafficAggregator _aggregator;
    private readonly SettingsService _settings;
    private readonly ILogger<IdleAndAlertService> _logger;

    private readonly object _idleLock = new();
    private long? _activeIdleStartTs;
    private readonly ConcurrentDictionary<string, long> _lastUploadAlertTs = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, long>? UploadSpikeDetected;

    public IdleAndAlertService(
        TrafficDatabase db,
        TrafficAggregator aggregator,
        SettingsService settings,
        ILogger<IdleAndAlertService> logger)
    {
        _db = db;
        _aggregator = aggregator;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Liefert den aktuellen Inaktivitätsstatus inkl. Startzeitpunkt (Unix-Sekunden).</summary>
    public (bool IsCurrentlyIdle, long? CurrentIdleSince) GetCurrentStatus()
    {
        lock (_idleLock)
        {
            return (_activeIdleStartTs.HasValue, _activeIdleStartTs);
        }
    }

    /// <summary>Liefert die gespeicherten Abwesenheits-Sitzungen plus ggf. eine aktuell laufende Sitzung.</summary>
    public IdleSessionsResponse GetSessionsResponse(int limit = 10)
    {
        var clamped = Math.Clamp(limit, 1, 30);
        var saved = _db.GetIdleSessions(clamped);
        var (isIdle, idleSince) = GetCurrentStatus();

        if (!isIdle || !idleSince.HasValue)
        {
            return new IdleSessionsResponse(
                ThresholdMinutes: _settings.IdleMinutesThreshold,
                IsCurrentlyIdle: false,
                CurrentIdleSince: null,
                Sessions: saved
            );
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var quick = _db.GetWindowQuickTotals(idleSince.Value, now, _aggregator.GetPendingRows());
        var ongoing = new IdleSessionDto(
            Id: 0,
            StartTs: idleSince.Value,
            EndTs: now,
            DurationSeconds: Math.Max(0, now - idleSince.Value),
            BytesIn: quick.BytesIn,
            BytesOut: quick.BytesOut,
            TotalBytes: quick.BytesIn + quick.BytesOut,
            TopApp: quick.TopApp,
            IsOngoing: true
        );

        var combined = new List<IdleSessionDto>(saved.Count + 1) { ongoing };
        combined.AddRange(saved.Take(Math.Max(0, clamped - 1)));

        return new IdleSessionsResponse(
            ThresholdMinutes: _settings.IdleMinutesThreshold,
            IsCurrentlyIdle: true,
            CurrentIdleSince: idleSince.Value,
            Sessions: combined
        );
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        int tickCount = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                PollIdleState();

                if (++tickCount >= 3)
                {
                    tickCount = 0;
                    CheckUploadSpikes();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Reguläres Herunterfahren
        }
    }

    private void PollIdleState()
    {
        if (!TryGetIdleSeconds(out long idleSeconds)) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long thresholdSeconds = _settings.IdleMinutesThreshold * 60L;
        long? completedStart = null;

        lock (_idleLock)
        {
            if (!_activeIdleStartTs.HasValue)
            {
                if (idleSeconds >= thresholdSeconds)
                {
                    long rawStart = now - idleSeconds;
                    _activeIdleStartTs = rawStart - (rawStart % 60);
                }
            }
            else if (idleSeconds < 15)
            {
                completedStart = _activeIdleStartTs;
                _activeIdleStartTs = null;
            }
        }

        if (completedStart.HasValue && (now - completedStart.Value) >= 120)
        {
            try
            {
                _aggregator.FlushNow(notifyNewApps: false);
                var quick = _db.GetWindowQuickTotals(completedStart.Value, now, null);
                _db.RecordIdleSession(completedStart.Value, now, quick.BytesIn, quick.BytesOut, quick.TopApp);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Abwesenheits-Session konnte nicht gespeichert werden.");
            }
        }
    }

    private void CheckUploadSpikes()
    {
        int thresholdMb = _settings.UploadAlertMb;
        if (thresholdMb <= 0 || _aggregator.IsPaused) return;

        long thresholdBytes = thresholdMb * 1024L * 1024L;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            var uploads = _db.GetRecentAppUploads(now - UploadWindowSeconds, now, _aggregator.GetPendingRows());
            foreach (var kv in uploads)
            {
                if (kv.Value < thresholdBytes) continue;

                if (_lastUploadAlertTs.TryGetValue(kv.Key, out var lastAlert) && (now - lastAlert) < UploadAlertCooldownSeconds)
                {
                    continue;
                }

                _lastUploadAlertTs[kv.Key] = now;
                try
                {
                    UploadSpikeDetected?.Invoke(kv.Key, kv.Value);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Upload-Spike-Prüfung fehlgeschlagen.");
        }
    }

    /// <summary>Ermittelt über Win32 GetLastInputInfo die Sekunden seit der letzten Maus-/Tastatureingabe.</summary>
    private static bool TryGetIdleSeconds(out long idleSeconds)
    {
        idleSeconds = 0;
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return false;

            uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
            idleSeconds = elapsedMs / 1000L;
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
