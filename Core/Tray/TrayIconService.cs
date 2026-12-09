using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using BarControl.Core.Native;

namespace BarControl.Core.Tray;

public class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _updateMenuItem;
    private readonly ToolStripSeparator _updateSeparator;
    private bool _isGuardActive = true;
    private string? _availableUpdateVersion;
    private bool _isDisposed;

    public event Action? OnOpenRequested;
    public event Action? OnExitRequested;

    public TrayIconService()
    {
        _contextMenu = new ContextMenuStrip();

        // Optional update banner item (hidden until an update is detected)
        _updateMenuItem = new ToolStripMenuItem("Update Available", null, (s, e) => OnOpenRequested?.Invoke())
        {
            Visible = false,
            ForeColor = System.Drawing.Color.FromArgb(37, 99, 235),
            Font = new Font(_contextMenu.Font ?? SystemFonts.DefaultFont, FontStyle.Bold)
        };
        _updateSeparator = new ToolStripSeparator { Visible = false };

        // 1. Launch GUI option
        var openItem = new ToolStripMenuItem("Open BarControl", null, (s, e) => OnOpenRequested?.Invoke())
        {
            Font = new Font(_contextMenu.Font ?? SystemFonts.DefaultFont, FontStyle.Bold)
        };

        var exitItem = new ToolStripMenuItem("Exit", null, (s, e) => OnExitRequested?.Invoke());

        _contextMenu.Items.Add(_updateMenuItem);
        _contextMenu.Items.Add(_updateSeparator);
        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "BarControl",
            Visible = true,
            ContextMenuStrip = _contextMenu,
            Icon = CreateSoundbarIcon(true, false)
        };

        // Single left-click directly opens the application GUI.
        // Right-click automatically opens the ContextMenuStrip.
        _notifyIcon.MouseClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OnOpenRequested?.Invoke();
            }
        };

        _notifyIcon.DoubleClick += (s, e) => OnOpenRequested?.Invoke();

        // Clicking the Windows toast / balloon notification opens BarControl so the user can press Update.
        _notifyIcon.BalloonTipClicked += (s, e) => OnOpenRequested?.Invoke();
    }

    public void SetGuardState(bool isEnabled)
    {
        _isGuardActive = isEnabled;
        UpdateIconState();
        UpdateTooltipText();
    }

    public void ShowUpdateNotification(string version)
    {
        if (_isDisposed) return;

        _availableUpdateVersion = version;
        _updateMenuItem.Text = $"New Version Available ({version}) — Open to Upgrade";
        _updateMenuItem.Visible = true;
        _updateSeparator.Visible = true;

        UpdateIconState();
        UpdateTooltipText();

        _notifyIcon.ShowBalloonTip(
            8000,
            $"BarControl {version} Available",
            $"A new version ({version}) is available. Click to open BarControl and upgrade.",
            ToolTipIcon.Info);
    }

    private void UpdateTooltipText()
    {
        string text = string.IsNullOrEmpty(_availableUpdateVersion)
            ? "BarControl"
            : $"BarControl - Update {_availableUpdateVersion} available";

        // WinForms NotifyIcon.Text limit safety
        if (text.Length > 63)
        {
            text = text.Substring(0, 63);
        }

        _notifyIcon.Text = text;
    }

    private void UpdateIconState()
    {
        var oldIcon = _notifyIcon.Icon;
        _notifyIcon.Icon = CreateSoundbarIcon(_isGuardActive, !string.IsNullOrEmpty(_availableUpdateVersion));
        oldIcon?.Dispose();
    }

    private static Icon CreateSoundbarIcon(bool active, bool hasUpdate = false)
    {
        // 32x32 high-visibility soundbar vector glyph
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var accentColor = active
            ? System.Drawing.Color.FromArgb(52, 211, 153) // Emerald active accent
            : System.Drawing.Color.FromArgb(148, 163, 184); // Muted slate when inactive

        // 1. Upward Acoustic Soundwave Arcs
        using (var wavePen = new Pen(accentColor, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(wavePen, 16f - 5.5f, 14.5f - 5.5f, 11f, 11f, 215f, 110f);
            g.DrawArc(wavePen, 16f - 9.5f, 14.5f - 9.5f, 19f, 19f, 220f, 100f);
        }

        // 2. Sleek Horizontal Soundbar Enclosure (Pill / Rounded Rect)
        using var path = new GraphicsPath();
        float bx = 2f, by = 15f, bw = 28f, bh = 11f, r = 3.5f;
        path.AddArc(bx, by, r * 2, r * 2, 180, 90);
        path.AddArc(bx + bw - r * 2, by, r * 2, r * 2, 270, 90);
        path.AddArc(bx + bw - r * 2, by + bh - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(bx, by + bh - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();

        using (var bodyBrush = new SolidBrush(System.Drawing.Color.FromArgb(245, 24, 26, 32)))
        using (var borderPen = new Pen(System.Drawing.Color.FromArgb(241, 245, 249), 1.8f))
        {
            g.FillPath(bodyBrush, path);
            g.DrawPath(borderPen, path);
        }

        // 3. Left & Right Speaker Drivers + Center Status Bar
        using (var driverBrush = new SolidBrush(System.Drawing.Color.FromArgb(241, 245, 249)))
        {
            g.FillEllipse(driverBrush, 5.2f, 18.3f, 4.4f, 4.4f);
            g.FillEllipse(driverBrush, 22.4f, 18.3f, 4.4f, 4.4f);
        }

        using (var grillePen = new Pen(accentColor, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(grillePen, 13f, 20.5f, 19f, 20.5f);
        }

        // 4. Optional update badge dot in top-right corner
        if (hasUpdate)
        {
            using var badgeFill = new SolidBrush(System.Drawing.Color.FromArgb(59, 130, 246));
            using var badgeOutline = new Pen(System.Drawing.Color.FromArgb(24, 26, 32), 1.5f);
            g.FillEllipse(badgeFill, 21f, 2f, 9f, 9f);
            g.DrawEllipse(badgeOutline, 21f, 2f, 9f, 9f);
        }

        IntPtr hIcon = bmp.GetHicon();
        using var tempIcon = Icon.FromHandle(hIcon);
        var icon = (Icon)tempIcon.Clone();

        // Release unmanaged GDI icon handle to prevent leaks
        Win32.DestroyIcon(hIcon);

        return icon;
    }

    public void Dispose()
    {
        if (!_isDisposed)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _contextMenu.Dispose();
            _isDisposed = true;
        }
    }
}
