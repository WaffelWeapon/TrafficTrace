using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Zeigt TrafficTrace still im Windows-Infobereich ("Ausklappleiste") ohne Taskleisten- oder Konsolenfenster.
/// - Dynamisches Live-Aktivitäts-Icon (Idle / Download / Upload / Beides / Pausiert)
/// - Überlebt explorer.exe-Neustarts (TaskbarCreated)
/// - Asynchrones Autostart-Handling (blockiert UI-Thread nicht)
/// </summary>
public sealed class TrayIconService : IHostedService
{
    private enum TrayVisualState { Idle, Down, Up, Both, Paused }

    private readonly AppConfig _config;
    private readonly TrafficAggregator _aggregator;
    private readonly AutostartService _autostart;
    private readonly SettingsService _settings;
    private readonly TrafficDatabase _db;
    private readonly IdleAndAlertService _idleAndAlert;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<TrayIconService> _logger;

    private Thread? _staThread;
    private SynchronizationContext? _staSyncContext;
    private int _shutdownRequested;
    private ApplicationContext? _appContext;
    private TaskbarRestartWindow? _msgWindow;
    private NotifyIcon? _notifyIcon;
    private System.Windows.Forms.Timer? _statusTimer;
    private TrayFlyoutForm? _flyoutForm;
    private SpeedOverlayForm? _speedOverlayForm;

    private Icon? _iconIdle;
    private Icon? _iconDown;
    private Icon? _iconUp;
    private Icon? _iconBoth;
    private Icon? _iconPaused;
    private TrayVisualState _currentVisualState = (TrayVisualState)(-1);
    private string _lastTooltipText = string.Empty;
    private int _budgetCheckTicks;
    private string _warnedBudgetPeriodKey = string.Empty;
    private string _exceededBudgetPeriodKey = string.Empty;
    private long _lastOpenTicks;
    private bool _autostartBusy;

    public TrayIconService(
        AppConfig config,
        TrafficAggregator aggregator,
        AutostartService autostart,
        SettingsService settings,
        TrafficDatabase db,
        IdleAndAlertService idleAndAlert,
        IHostApplicationLifetime lifetime,
        ILogger<TrayIconService> logger)
    {
        _config = config;
        _aggregator = aggregator;
        _autostart = autostart;
        _settings = settings;
        _db = db;
        _idleAndAlert = idleAndAlert;
        _lifetime = lifetime;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_config.Headless)
        {
            return Task.CompletedTask;
        }

        _db.NewAppDiscovered += OnNewAppDiscovered;
        _idleAndAlert.UploadSpikeDetected += OnUploadSpikeDetected;

        _staThread = new Thread(RunTrayLoop)
        {
            Name = "TrafficTrace-Tray-STA",
            IsBackground = true
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        _lifetime.ApplicationStopping.Register(ShutdownTray);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _db.NewAppDiscovered -= OnNewAppDiscovered;
        _idleAndAlert.UploadSpikeDetected -= OnUploadSpikeDetected;
        ShutdownTray();
        try { _staThread?.Join(1500); } catch { }
        return Task.CompletedTask;
    }

    private void OnNewAppDiscovered(string appName, string appPath)
    {
        if (!_settings.NotifyNewApps) return;
        ShowBalloon("Neue Netzwerk-App erkannt", $"{appName} hat erstmals eine Verbindung hergestellt.", ToolTipIcon.Info);
    }

    private void OnUploadSpikeDetected(string appName, long uploadedBytes5Min)
    {
        ShowBalloon(
            "Hoher Upload erkannt",
            $"{appName} hat in den letzten 5 Min. {FormatCompactSize(uploadedBytes5Min)} hochgeladen.",
            ToolTipIcon.Warning);
    }

    private void RunTrayLoop()
    {
        try
        {
            try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // SynchronizationContext auf dem STA-Thread sichern, damit Hintergrund-Threads sicher marshalen können
            if (SynchronizationContext.Current is null)
            {
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            }
            _staSyncContext = SynchronizationContext.Current;

            // Alle 5 visuellen Tray-Zustände einmalig vorrendern (keine GDI-Allokationen zur Laufzeit)
            _iconIdle = CreateTrayIcon(downGlow: false, upGlow: false, paused: false);
            _iconDown = CreateTrayIcon(downGlow: true, upGlow: false, paused: false);
            _iconUp = CreateTrayIcon(downGlow: false, upGlow: true, paused: false);
            _iconBoth = CreateTrayIcon(downGlow: true, upGlow: true, paused: false);
            _iconPaused = CreateTrayIcon(downGlow: false, upGlow: false, paused: true);

            var menu = new ContextMenuStrip();

            var openItem = new ToolStripMenuItem("TrafficTrace öffnen")
            {
                Font = new Font(menu.Font, FontStyle.Bold)
            };
            openItem.Click += (_, _) => OpenDashboard(_settings.OpenInAppWindow);

            var openAppWinItem = new ToolStripMenuItem("Als App-Fenster öffnen");
            openAppWinItem.Click += (_, _) => OpenDashboard(preferAppWindow: true);

            var modeItem = new ToolStripMenuItem($"TrafficTrace v{UiContract.AppVersion} ({_config.ModeLabel})")
            {
                Enabled = false
            };

            var pauseItem = new ToolStripMenuItem("Aufzeichnung pausieren");
            pauseItem.Click += (_, _) => TogglePauseFromTray();

            var flyoutPrefItem = new ToolStripMenuItem("Linksklick zeigt Mini-Flyout");
            flyoutPrefItem.Click += (_, _) =>
            {
                _settings.UpdatePreferences(null, null, trayLeftClickFlyout: !_settings.TrayLeftClickFlyout);
            };

            var overlayItem = new ToolStripMenuItem("Mini-Speed-Widget anzeigen");
            overlayItem.Click += (_, _) =>
            {
                _settings.UpdatePreferences(null, null, showSpeedOverlay: !_settings.ShowSpeedOverlay);
                SyncSpeedOverlay(_aggregator.GetLatestTick(), _aggregator.IsPaused);
            };

            var autostartItem = new ToolStripMenuItem("Mit Windows starten (Autostart)")
            {
                CheckOnClick = false
            };
            autostartItem.Click += (_, _) =>
            {
                if (_autostartBusy) return;
                _autostartBusy = true;
                var syncCtx = SynchronizationContext.Current;
                Task.Run(() =>
                {
                    try
                    {
                        var target = !_autostart.IsEnabled();
                        var (ok, msg) = _autostart.SetEnabled(target, _config.ExecutablePath, _config.IsAdmin);
                        var nowEnabled = _autostart.IsEnabled();
                        syncCtx?.Post(_ =>
                        {
                            autostartItem.Checked = nowEnabled;
                            ShowBalloon("TrafficTrace", msg, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
                        }, null);
                    }
                    finally
                    {
                        _autostartBusy = false;
                    }
                });
            };

            menu.Items.Add(openItem);
            menu.Items.Add(openAppWinItem);
            menu.Items.Add(modeItem);
            menu.Items.Add(pauseItem);

            if (!_config.IsAdmin)
            {
                var adminItem = new ToolStripMenuItem("Als Administrator neu starten (Live-ETW)");
                adminItem.Click += (_, _) => RestartAsAdmin();
                menu.Items.Add(adminItem);
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(flyoutPrefItem);
            menu.Items.Add(overlayItem);
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("Beenden");
            exitItem.Click += (_, _) => _lifetime.StopApplication();
            menu.Items.Add(exitItem);

            menu.Opening += (_, _) =>
            {
                pauseItem.Text = _aggregator.IsPaused ? "Aufzeichnung fortsetzen" : "Aufzeichnung pausieren";
                flyoutPrefItem.Checked = _settings.TrayLeftClickFlyout;
                overlayItem.Checked = _settings.ShowSpeedOverlay;
                autostartItem.Enabled = !_autostartBusy;
                autostartItem.Checked = _autostart.IsEnabled();
            };

            _notifyIcon = new NotifyIcon
            {
                Icon = _iconIdle,
                Text = "TrafficTrace",
                ContextMenuStrip = menu,
                Visible = true
            };

            // Verstecktes NativeWindow fängt Neustarts von explorer.exe ab ("TaskbarCreated")
            _msgWindow = new TaskbarRestartWindow(() =>
            {
                if (_notifyIcon is not null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Visible = true;
                }
            });

            _notifyIcon.MouseClick += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (_settings.TrayLeftClickFlyout)
                {
                    ToggleTrayFlyout();
                }
                else
                {
                    OpenDashboard(_settings.OpenInAppWindow);
                }
            };
            _notifyIcon.DoubleClick += (_, _) =>
            {
                _flyoutForm?.HideFlyout();
                OpenDashboard(_settings.OpenInAppWindow);
            };

            _statusTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _statusTimer.Tick += (_, _) => UpdateTrayVisuals();
            _statusTimer.Start();
            UpdateTrayVisuals();

            _appContext = new ApplicationContext();
            Application.Run(_appContext);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "System-Tray-Icon konnte nicht initialisiert werden.");
        }
        finally
        {
            CleanupResources();
        }
    }

    private void UpdateTrayVisuals()
    {
        if (_notifyIcon is null) return;
        try
        {
            var tick = _aggregator.GetLatestTick();
            bool isPaused = _aggregator.IsPaused;

            TrayVisualState nextState;
            if (isPaused)
            {
                nextState = TrayVisualState.Paused;
            }
            else
            {
                bool activeDown = tick.BytesInPerSec >= 512;
                bool activeUp = tick.BytesOutPerSec >= 512;
                nextState = (activeDown, activeUp) switch
                {
                    (true, true) => TrayVisualState.Both,
                    (true, false) => TrayVisualState.Down,
                    (false, true) => TrayVisualState.Up,
                    _ => TrayVisualState.Idle
                };
            }

            if (nextState != _currentVisualState)
            {
                _currentVisualState = nextState;
                _notifyIcon.Icon = nextState switch
                {
                    TrayVisualState.Paused => _iconPaused,
                    TrayVisualState.Both => _iconBoth,
                    TrayVisualState.Down => _iconDown,
                    TrayVisualState.Up => _iconUp,
                    _ => _iconIdle
                };
            }

            string text;
            if (isPaused)
            {
                text = "TrafficTrace (Pausiert)";
            }
            else
            {
                var modeShort = _config.IsMock ? "Demo" : "Live";
                var down = FormatCompactRate(tick.BytesInPerSec);
                var up = FormatCompactRate(tick.BytesOutPerSec);
                text = $"TrafficTrace ({modeShort})\n↓ {down}  ↑ {up}";
            }

            var clampedText = text.Length > 63 ? text[..63] : text;
            if (!string.Equals(clampedText, _lastTooltipText, StringComparison.Ordinal))
            {
                _lastTooltipText = clampedText;
                _notifyIcon.Text = clampedText;
            }

            // Optionales Desktop-Speed-Widget auf dem STA-Thread mit SettingsService synchron halten
            SyncSpeedOverlay(tick, isPaused);

            // Periodische 30-Sekunden-Prüfung des Internet-Datenbudgets (nur aktiv bei Budget > 0)
            if (++_budgetCheckTicks >= 30)
            {
                _budgetCheckTicks = 0;
                CheckBudgetAlert();
            }
        }
        catch
        {
            // Vorübergehende UI-Fehler während des Herunterfahrens ignorieren
        }
    }

    private void TogglePauseFromTray()
    {
        var nextPaused = !_aggregator.IsPaused;
        _aggregator.SetPaused(nextPaused);
        UpdateTrayVisuals();
    }

    private void ToggleTrayFlyout()
    {
        if (_flyoutForm is null || _flyoutForm.IsDisposed)
        {
            _flyoutForm = new TrayFlyoutForm(
                _config,
                _aggregator,
                _db,
                onOpenDashboard: () => OpenDashboard(_settings.OpenInAppWindow),
                onTogglePause: TogglePauseFromTray);
        }

        if (_flyoutForm.Visible)
        {
            _flyoutForm.HideFlyout();
            return;
        }

        if (Environment.TickCount64 - _flyoutForm.LastClosedTick < 260)
        {
            return;
        }

        _flyoutForm.ShowNearTray();
    }

    private void SyncSpeedOverlay(LiveTickDto tick, bool isPaused)
    {
        bool shouldShow = _settings.ShowSpeedOverlay;
        if (!shouldShow)
        {
            if (_speedOverlayForm is { Visible: true })
            {
                _speedOverlayForm.Hide();
            }
            return;
        }

        if (_speedOverlayForm is null || _speedOverlayForm.IsDisposed)
        {
            _speedOverlayForm = new SpeedOverlayForm(
                _settings,
                onOpenDashboard: () => OpenDashboard(_settings.OpenInAppWindow),
                onTogglePause: TogglePauseFromTray,
                onHideRequested: () =>
                {
                    _settings.UpdatePreferences(null, null, showSpeedOverlay: false);
                    _speedOverlayForm?.Hide();
                });
        }

        _speedOverlayForm.UpdateSnapshot(tick.BytesInPerSec, tick.BytesOutPerSec, isPaused);
        if (!_speedOverlayForm.Visible)
        {
            _speedOverlayForm.Show();
        }
    }

    private void CheckBudgetAlert()
    {
        if (_settings.BudgetGb <= 0) return;

        try
        {
            var status = _db.ComputeBudgetStatus(_settings, _aggregator.GetPendingRows());
            if (!status.Enabled || (!status.IsWarning && !status.IsExceeded)) return;

            var nowLocal = DateTimeOffset.Now;
            var periodKey = status.Period == "day"
                ? $"day:{nowLocal:yyyy-MM-dd}:{status.LimitGb:0.##}"
                : $"month:{nowLocal:yyyy-MM}:{status.LimitGb:0.##}";
            var periodLabel = status.Period == "day" ? "Tagesbudget" : "Monatsbudget";

            if (status.IsExceeded && _exceededBudgetPeriodKey != periodKey)
            {
                _exceededBudgetPeriodKey = periodKey;
                _warnedBudgetPeriodKey = periodKey;
                ShowBalloon(
                    "Internet-Datenbudget überschritten",
                    $"{periodLabel} (Extern): {FormatCompactSize(status.UsedExternalBytes)} von {status.LimitGb:0.#} GB ({status.UsedPercent:0.#}%) verbraucht.",
                    ToolTipIcon.Warning);
            }
            else if (status.IsWarning && _warnedBudgetPeriodKey != periodKey)
            {
                _warnedBudgetPeriodKey = periodKey;
                ShowBalloon(
                    "Internet-Datenbudget fast erreicht",
                    $"{periodLabel} (Extern): {FormatCompactSize(status.UsedExternalBytes)} von {status.LimitGb:0.#} GB ({status.UsedPercent:0.#}%) verbraucht.",
                    ToolTipIcon.Warning);
            }
        }
        catch { }
    }

    private static string FormatCompactSize(long bytes)
    {
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:0.##} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0.#} MB";
    }

    private void OpenDashboard(bool preferAppWindow = false)
    {
        var nowTicks = Environment.TickCount64;
        if (nowTicks - Interlocked.Read(ref _lastOpenTicks) < 450)
            return;
        Interlocked.Exchange(ref _lastOpenTicks, nowTicks);

        try
        {
            WindowLauncher.OpenDashboard(_config.ListenUrl, preferAppWindow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Browser konnte nicht geöffnet werden.");
        }
    }

    private void RestartAsAdmin()
    {
        try
        {
            if (string.IsNullOrEmpty(_config.ExecutablePath) || !File.Exists(_config.ExecutablePath))
                return;

            var psi = new ProcessStartInfo(_config.ExecutablePath, "--replace")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(_config.ExecutablePath) ?? AppContext.BaseDirectory
            };
            Process.Start(psi);
            _lifetime.StopApplication();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Benutzer hat die UAC-Abfrage abgebrochen
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Administrator-Neustart fehlgeschlagen.");
        }
    }

    private void ShowBalloon(string title, string text, ToolTipIcon icon)
    {
        if (Thread.CurrentThread != _staThread)
        {
            var ctx = _staSyncContext;
            if (ctx is null) return;
            try
            {
                ctx.Post(_ => ShowBalloonOnSta(title, text, icon), null);
            }
            catch { }
            return;
        }

        ShowBalloonOnSta(title, text, icon);
    }

    private void ShowBalloonOnSta(string title, string text, ToolTipIcon icon)
    {
        try
        {
            _notifyIcon?.ShowBalloonTip(3000, title, text, icon);
        }
        catch { }
    }

    private void ShutdownTray()
    {
        if (Interlocked.Exchange(ref _shutdownRequested, 1) != 0) return;

        if (Thread.CurrentThread != _staThread)
        {
            var ctx = _staSyncContext;
            if (ctx is not null)
            {
                try
                {
                    ctx.Post(_ => ExitTrayOnSta(), null);
                    return;
                }
                catch { }
            }
        }

        ExitTrayOnSta();
    }

    private void ExitTrayOnSta()
    {
        try
        {
            if (_notifyIcon is not null) _notifyIcon.Visible = false;
            _appContext?.ExitThread();
        }
        catch { }
    }

    private void CleanupResources()
    {
        try { _statusTimer?.Stop(); _statusTimer?.Dispose(); } catch { }
        try { _flyoutForm?.HideFlyout(); _flyoutForm?.Dispose(); _flyoutForm = null; } catch { }
        try { _speedOverlayForm?.Hide(); _speedOverlayForm?.Dispose(); _speedOverlayForm = null; } catch { }
        try { _msgWindow?.DestroyHandle(); _msgWindow = null; } catch { }
        try
        {
            if (_notifyIcon is not null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
        catch { }
        try { _iconIdle?.Dispose(); } catch { }
        try { _iconDown?.Dispose(); } catch { }
        try { _iconUp?.Dispose(); } catch { }
        try { _iconBoth?.Dispose(); } catch { }
        try { _iconPaused?.Dispose(); } catch { }
    }

    private static string FormatCompactRate(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0 KB/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1000) return $"{kb:0.#} KB/s";
        return $"{kb / 1024.0:0.##} MB/s";
    }

    private static Icon CreateTrayIcon(bool downGlow, bool upGlow, bool paused)
    {
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var path = CreateRoundedRect(new Rectangle(1, 1, 30, 30), 8);
            var bgTop = paused ? Color.FromArgb(255, 40, 48, 72) : Color.FromArgb(255, 16, 26, 68);
            var bgBot = paused ? Color.FromArgb(255, 62, 54, 88) : Color.FromArgb(255, 72, 26, 142);
            using var bgBrush = new LinearGradientBrush(new Point(0, 0), new Point(32, 32), bgTop, bgBot);
            g.FillPath(bgBrush, path);

            var borderColor = (downGlow || upGlow)
                ? Color.FromArgb(215, 167, 139, 250)
                : Color.FromArgb(115, 148, 163, 210);
            using var borderPen = new Pen(borderColor, 1.4f);
            g.DrawPath(borderPen, path);

            if (paused)
            {
                using var barBrush = new SolidBrush(Color.FromArgb(235, 226, 232, 255));
                g.FillRectangle(barBrush, 10, 9, 4, 14);
                g.FillRectangle(barBrush, 18, 9, 4, 14);
            }
            else
            {
                // Download-Welle (leuchtendes Saphir-Cyan bei Aktivität, gedimmtes Schieferblau im Leerlauf)
                var downColor = downGlow
                    ? Color.FromArgb(255, 96, 195, 255)
                    : Color.FromArgb(150, 96, 145, 225);
                using var downPen = new Pen(downColor, downGlow ? 2.8f : 2.1f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                g.DrawLines(downPen, [
                    new PointF(5.5f, 18.5f),
                    new PointF(10.5f, 12.0f),
                    new PointF(15.5f, 15.5f),
                    new PointF(21.0f, 8.8f),
                    new PointF(26.5f, 13.0f)
                ]);

                // Upload-Welle (leuchtendes Orchideen-Violett bei Aktivität, gedimmt im Leerlauf)
                var upColor = upGlow
                    ? Color.FromArgb(255, 216, 132, 255)
                    : Color.FromArgb(145, 168, 120, 225);
                using var upPen = new Pen(upColor, upGlow ? 2.6f : 1.9f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                g.DrawLines(upPen, [
                    new PointF(5.5f, 23.5f),
                    new PointF(11.5f, 20.0f),
                    new PointF(16.5f, 22.0f),
                    new PointF(22.0f, 17.5f),
                    new PointF(26.5f, 19.5f)
                ]);

                // Klare Live-Aktivitäts-Indikatorpunkte in den oberen Ecken
                if (downGlow)
                {
                    using var dot = new SolidBrush(Color.FromArgb(255, 56, 189, 248));
                    g.FillEllipse(dot, 5.5f, 5.5f, 4.5f, 4.5f);
                }
                if (upGlow)
                {
                    using var dot = new SolidBrush(Color.FromArgb(255, 216, 132, 255));
                    g.FillEllipse(dot, 22.0f, 22.0f, 4.5f, 4.5f);
                }
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class TaskbarRestartWindow : NativeWindow
    {
        private readonly uint _wmTaskbarCreated;
        private readonly Action _onTaskbarCreated;

        public TaskbarRestartWindow(Action onTaskbarCreated)
        {
            _onTaskbarCreated = onTaskbarCreated;
            _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (_wmTaskbarCreated != 0 && (uint)m.Msg == _wmTaskbarCreated)
            {
                try { _onTaskbarCreated(); } catch { }
            }
            base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);
}
