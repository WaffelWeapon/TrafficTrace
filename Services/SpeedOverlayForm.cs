using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TrafficTrace.Services;

/// <summary>
/// Frei verschiebbares Always-on-Top Mini-Speed-Widget für den Desktop-Rand (↓ / ↑ in Echtzeit).
/// </summary>
public sealed class SpeedOverlayForm : Form
{
    private readonly SettingsService _settings;
    private readonly Action _onOpenDashboard;
    private readonly Action _onTogglePause;
    private readonly Action _onHideRequested;

    private bool _dragging;
    private Point _dragStartMouse;
    private Point _dragStartForm;

    private long _bytesInPerSec;
    private long _bytesOutPerSec;
    private bool _isPaused;

    public SpeedOverlayForm(
        SettingsService settings,
        Action onOpenDashboard,
        Action onTogglePause,
        Action onHideRequested)
    {
        _settings = settings;
        _onOpenDashboard = onOpenDashboard;
        _onTogglePause = onTogglePause;
        _onHideRequested = onHideRequested;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Opacity = 0.94;
        BackColor = Color.FromArgb(14, 21, 46);
        ClientSize = new Size(S(216), S(40));
        Cursor = Cursors.SizeAll;

        ApplyRoundedRegion();

        var menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Dashboard öffnen");
        openItem.Click += (_, _) => _onOpenDashboard();
        var pauseItem = new ToolStripMenuItem("Aufzeichnung pausieren");
        pauseItem.Click += (_, _) => _onTogglePause();
        var hideItem = new ToolStripMenuItem("Mini-Speed-Widget ausblenden");
        hideItem.Click += (_, _) => _onHideRequested();

        menu.Opening += (_, _) =>
        {
            pauseItem.Text = _isPaused ? "Aufzeichnung fortsetzen" : "Aufzeichnung pausieren";
        };
        menu.Items.Add(openItem);
        menu.Items.Add(pauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(hideItem);
        ContextMenuStrip = menu;

        RestoreSavedPosition();
    }

    protected override bool ShowWithoutActivation => true;

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void ApplyRoundedRegion()
    {
        var oldRegion = Region;
        using var regionPath = CreateRoundedRect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), S(12));
        Region = new Region(regionPath);
        oldRegion?.Dispose();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ClientSize = new Size(S(216), S(40));
        ApplyRoundedRegion();
        Invalidate();
    }

    /// <summary>Aktualisiert die angezeigten Echtzeit-Raten (Bytes/s) und zeichnet das Widget bei Änderungen neu.</summary>
    public void UpdateSnapshot(long bytesInPerSec, long bytesOutPerSec, bool isPaused)
    {
        if (_bytesInPerSec == bytesInPerSec && _bytesOutPerSec == bytesOutPerSec && _isPaused == isPaused)
            return;

        _bytesInPerSec = bytesInPerSec;
        _bytesOutPerSec = bytesOutPerSec;
        _isPaused = isPaused;
        Invalidate();
    }

    private void RestoreSavedPosition()
    {
        var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int x = _settings.OverlayX;
        int y = _settings.OverlayY;

        if (x == int.MinValue || y == int.MinValue || !IsPointOnAnyScreen(x, y))
        {
            x = Math.Max(work.Left + 8, work.Right - Width - 18);
            y = Math.Max(work.Top + 8, work.Bottom - Height - 18);
        }

        Location = new Point(x, y);
    }

    private static bool IsPointOnAnyScreen(int x, int y)
    {
        foreach (var scr in Screen.AllScreens)
        {
            var r = scr.WorkingArea;
            if (x >= r.Left - 80 && x <= r.Right - 40 && y >= r.Top - 20 && y <= r.Bottom - 20)
                return true;
        }
        return false;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            _dragStartMouse = Cursor.Position;
            _dragStartForm = Location;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;

        var cur = Cursor.Position;
        Location = new Point(
            _dragStartForm.X + (cur.X - _dragStartMouse.X),
            _dragStartForm.Y + (cur.Y - _dragStartMouse.Y));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging && e.Button == MouseButtons.Left)
        {
            _dragging = false;
            try { _settings.SaveOverlayPosition(Left, Top); } catch { }
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left)
        {
            _onOpenDashboard();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using (var bgBrush = new LinearGradientBrush(ClientRectangle, Color.FromArgb(14, 22, 50), Color.FromArgb(29, 20, 62), 0f))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        using (var borderPath = CreateRoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), S(12)))
        using (var borderPen = new Pen(Color.FromArgb(74, 92, 160), Math.Max(1.2f, S(12) / 9f)))
        {
            g.DrawPath(borderPen, borderPath);
        }

        using var rateFont = new Font("Segoe UI Semibold", 9.5f);
        using var pausedBrush = new SolidBrush(Color.FromArgb(180, 190, 224));

        if (_isPaused)
        {
            using var centerFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("⏸  TrafficTrace pausiert", rateFont, pausedBrush, ClientRectangle, centerFmt);
            return;
        }

        using var downBrush = new SolidBrush(Color.FromArgb(96, 185, 255));
        using var upBrush = new SolidBrush(Color.FromArgb(204, 136, 255));
        using var sepPen = new Pen(Color.FromArgb(60, 148, 163, 210), 1f);
        using var leftFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        int half = Width / 2;
        g.DrawString($"↓ {FormatRate(_bytesInPerSec)}", rateFont, downBrush, new RectangleF(S(6), 0, half - S(9), Height), leftFmt);
        g.DrawLine(sepPen, Width / 2f, S(10), Width / 2f, Height - S(10));
        g.DrawString($"↑ {FormatRate(_bytesOutPerSec)}", rateFont, upBrush, new RectangleF(half + S(3), 0, half - S(9), Height), leftFmt);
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
}
