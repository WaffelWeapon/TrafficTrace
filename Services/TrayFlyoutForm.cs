using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using TrafficTrace.Data;
using TrafficTrace.Models;

namespace TrafficTrace.Services;

/// <summary>
/// Kompaktes, rahmenloses Mini-Flyout über der Taskleiste (Linksklick auf Tray-Icon).
/// Zeigt Echtzeit-Raten, Tagesverbrauch, Top-3 aktive Apps sowie Schnell-Buttons.
/// </summary>
public sealed class TrayFlyoutForm : Form
{
    private readonly AppConfig _config;
    private readonly TrafficAggregator _aggregator;
    private readonly TrafficDatabase _db;
    private readonly Action _onOpenDashboard;
    private readonly Action _onTogglePause;

    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly Button _openBtn;
    private readonly Button _pauseBtn;

    private long _lastStatsRefreshTicks;
    private (long BytesIn, long BytesOut, long Ext, long Loc) _todayTotals;
    private IReadOnlyList<(string AppName, long TotalBytes)> _topApps = Array.Empty<(string, long)>();

    private LiveTickDto _lastTick;
    private bool _isPaused;

    public long LastClosedTick { get; private set; }

    public TrayFlyoutForm(
        AppConfig config,
        TrafficAggregator aggregator,
        TrafficDatabase db,
        Action onOpenDashboard,
        Action onTogglePause)
    {
        _config = config;
        _aggregator = aggregator;
        _db = db;
        _onOpenDashboard = onOpenDashboard;
        _onTogglePause = onTogglePause;
        _lastTick = aggregator.GetLatestTick();
        _isPaused = aggregator.IsPaused;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(15, 22, 46);
        ClientSize = new Size(S(320), S(278));

        ApplyRoundedRegion();

        _openBtn = new Button
        {
            Text = "Dashboard öffnen",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(79, 70, 229),
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 9.25f),
            Bounds = new Rectangle(S(16), S(232), S(168), S(32)),
            Cursor = Cursors.Hand,
            TabStop = false
        };
        _openBtn.FlatAppearance.BorderSize = 0;
        _openBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(99, 102, 241);
        _openBtn.Click += (_, _) =>
        {
            HideFlyout();
            _onOpenDashboard();
        };

        _pauseBtn = new Button
        {
            Text = "Pausieren",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(30, 40, 75),
            ForeColor = Color.FromArgb(224, 231, 255),
            Font = new Font("Segoe UI Semibold", 9.25f),
            Bounds = new Rectangle(S(192), S(232), S(112), S(32)),
            Cursor = Cursors.Hand,
            TabStop = false
        };
        _pauseBtn.FlatAppearance.BorderColor = Color.FromArgb(59, 75, 133);
        _pauseBtn.FlatAppearance.BorderSize = 1;
        _pauseBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(43, 55, 98);
        _pauseBtn.Click += (_, _) =>
        {
            _onTogglePause();
            RefreshData(forceStats: false);
        };

        Controls.Add(_openBtn);
        Controls.Add(_pauseBtn);

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshData(forceStats: false);

        Deactivate += (_, _) => HideFlyout();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void ApplyRoundedRegion()
    {
        var oldRegion = Region;
        using var regionPath = CreateRoundedRect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), S(14));
        Region = new Region(regionPath);
        oldRegion?.Dispose();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ClientSize = new Size(S(320), S(278));
        _openBtn.Bounds = new Rectangle(S(16), S(232), S(168), S(32));
        _pauseBtn.Bounds = new Rectangle(S(192), S(232), S(112), S(32));
        ApplyRoundedRegion();
        Invalidate();
    }

    public void ShowNearTray()
    {
        var work = Screen.FromPoint(Cursor.Position).WorkingArea;
        int x = Math.Max(work.Left + S(8), work.Right - Width - S(12));
        int y = Math.Max(work.Top + S(8), work.Bottom - Height - S(12));
        Location = new Point(x, y);

        RefreshData(forceStats: true);
        Show();
        Activate();
        _refreshTimer.Start();
    }

    public void HideFlyout()
    {
        if (!Visible) return;
        _refreshTimer.Stop();
        LastClosedTick = Environment.TickCount64;
        Hide();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RefreshData(bool forceStats)
    {
        _lastTick = _aggregator.GetLatestTick();
        _isPaused = _aggregator.IsPaused;
        _pauseBtn.Text = _isPaused ? "Fortsetzen" : "Pausieren";

        var nowTicks = Environment.TickCount64;
        if (forceStats || (nowTicks - _lastStatsRefreshTicks) >= 4500)
        {
            _lastStatsRefreshTicks = nowTicks;
            try
            {
                var pending = _aggregator.GetPendingRows();
                var todayLocal = DateTimeOffset.Now.Date;
                var offset = TimeZoneInfo.Local.GetUtcOffset(todayLocal);
                long todayStart = new DateTimeOffset(todayLocal, offset).ToUnixTimeSeconds();
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                var quick = _db.GetWindowQuickTotals(todayStart, nowUnix, pending);
                _todayTotals = (quick.BytesIn, quick.BytesOut, quick.ExternalBytes, quick.LocalBytes);
                _topApps = _db.GetTopAppsQuick(nowUnix - 300, nowUnix, 3, pending);
            }
            catch
            {
                // Bei kurzzeitig gesperrter SQLite-DB letzten Snapshot beibehalten
            }
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        // Hintergrundverlauf und scharfe Umrandung
        using (var bgBrush = new LinearGradientBrush(ClientRectangle, Color.FromArgb(14, 21, 46), Color.FromArgb(20, 18, 52), 135f))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        using (var borderPath = CreateRoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), S(14)))
        using (var borderPen = new Pen(Color.FromArgb(62, 78, 138), Math.Max(1.2f, S(14) / 10f)))
        {
            g.DrawPath(borderPen, borderPath);
        }

        // Kopfbereich mit Titel und Modus-Badge
        using var titleFont = new Font("Segoe UI Semibold", 10.5f);
        using var badgeFont = new Font("Segoe UI Semibold", 8.0f);
        using var whiteBrush = new SolidBrush(Color.FromArgb(241, 245, 255));
        using var mutedBrush = new SolidBrush(Color.FromArgb(148, 163, 206));
        using var downBrush = new SolidBrush(Color.FromArgb(96, 165, 250));
        using var upBrush = new SolidBrush(Color.FromArgb(192, 132, 252));
        using var localBrush = new SolidBrush(Color.FromArgb(94, 234, 212));

        g.DrawString("TrafficTrace", titleFont, whiteBrush, S(16), S(14));

        string badgeText = _isPaused ? "Pausiert" : (_config.IsMock ? "Demo" : "Live ETW");
        var badgeSize = g.MeasureString(badgeText, badgeFont);
        var badgeRect = new RectangleF(Width - badgeSize.Width - S(26), S(14), badgeSize.Width + S(12), S(20));
        using (var bp = CreateRoundedRect(Rectangle.Round(badgeRect), S(9)))
        using (var bb = new SolidBrush(_isPaused ? Color.FromArgb(75, 45, 85) : Color.FromArgb(30, 58, 118)))
        {
            g.FillPath(bb, bp);
        }
        g.DrawString(badgeText, badgeFont, whiteBrush, badgeRect.X + S(6), badgeRect.Y + S(3));

        // Karte mit Live-Übertragungsraten (Download / Upload)
        var rateRect = new Rectangle(S(16), S(44), Width - S(32), S(54));
        using (var rp = CreateRoundedRect(rateRect, S(10)))
        using (var rb = new SolidBrush(Color.FromArgb(22, 31, 64)))
        {
            g.FillPath(rb, rp);
        }

        using var labelFont = new Font("Segoe UI", 8.0f);
        using var rateFont = new Font("Segoe UI Semibold", 12.5f);

        string downStr = _isPaused ? "0 KB/s" : FormatRate(_lastTick.BytesInPerSec);
        string upStr = _isPaused ? "0 KB/s" : FormatRate(_lastTick.BytesOutPerSec);

        g.DrawString("DOWNLOAD", labelFont, mutedBrush, S(28), S(51));
        g.DrawString($"↓ {downStr}", rateFont, downBrush, S(28), S(67));

        g.DrawString("UPLOAD", labelFont, mutedBrush, S(174), S(51));
        g.DrawString($"↑ {upStr}", rateFont, upBrush, S(174), S(67));

        // Tages-Zusammenfassung (Gesamt, Extern und Lokal)
        var todayRect = new Rectangle(S(16), S(106), Width - S(32), S(38));
        using (var tp = CreateRoundedRect(todayRect, S(9)))
        using (var tb = new SolidBrush(Color.FromArgb(20, 28, 58)))
        {
            g.FillPath(tb, tp);
        }

        using var subBoldFont = new Font("Segoe UI Semibold", 8.75f);
        using var subFont = new Font("Segoe UI", 8.0f);
        long todaySum = _todayTotals.BytesIn + _todayTotals.BytesOut;
        g.DrawString($"Heute: {FormatBytes(todaySum)}", subBoldFont, whiteBrush, S(26), S(111));
        g.DrawString($"Extern {FormatBytes(_todayTotals.Ext)}  ·  Lokal {FormatBytes(_todayTotals.Loc)}", subFont, localBrush, S(26), S(127));

        // Top-3 aktive Anwendungen der letzten 5 Minuten
        g.DrawString("AKTIV (LETZTE 5 MIN)", labelFont, mutedBrush, S(16), S(152));

        int rowY = S(170);
        if (_topApps.Count == 0)
        {
            g.DrawString("Noch keine aktive App erfasst", subFont, mutedBrush, S(16), rowY + S(4));
        }
        else
        {
            using var rowFont = new Font("Segoe UI", 8.75f);
            using var valFormat = new StringFormat { Alignment = StringAlignment.Far };
            for (int i = 0; i < Math.Min(3, _topApps.Count); i++)
            {
                var (appName, vol) = _topApps[i];
                string dispApp = appName.Length > 24 ? appName[..23] + "…" : appName;
                string rightText = FormatBytes(vol);

                if (!_isPaused && _lastTick.ByApp.TryGetValue(appName, out var live) && (live.BytesInPerSec + live.BytesOutPerSec) > 0)
                {
                    rightText = $"{FormatRate(live.BytesInPerSec + live.BytesOutPerSec)}  ·  {rightText}";
                }

                g.DrawString(dispApp, rowFont, whiteBrush, S(16), rowY);
                g.DrawString(rightText, rowFont, downBrush, new RectangleF(S(140), rowY, Width - S(156), S(18)), valFormat);
                rowY += S(19);
            }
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

    private static string FormatRate(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0 KB/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1000) return $"{kb:0.#} KB/s";
        return $"{kb / 1024.0:0.##} MB/s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return idx == 0 ? $"{val:0} B" : (val >= 100 ? $"{val:0} {units[idx]}" : $"{val:0.#} {units[idx]}");
    }
}
