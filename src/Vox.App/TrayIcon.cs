using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Vox.App;

/// <summary>Notification-area icon with the Vox menu.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;

    public TrayIcon(Action toggleOverlay, Action openSettings, Action openLogs, Action quit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Overlay tonen/verbergen", null, (_, _) => toggleOverlay());
        menu.Items.Add("Instellingen…", null, (_, _) => openSettings());
        menu.Items.Add("Logmap openen", null, (_, _) => openLogs());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Vox afsluiten", null, (_, _) => quit());

        _icon = new NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "Vox",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) toggleOverlay(); };
    }

    public void ShowBalloon(string title, string text) => _icon.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);

    /// <summary>Draws the Vox icon at runtime (no binary assets needed).</summary>
    public static Icon CreateIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 64, 64), Color.FromArgb(0x7C, 0x5C, 0xFF), Color.FromArgb(0x3A, 0x8D, 0xFF), 45f);
            g.FillEllipse(bg, 2, 2, 60, 60);
            using var white = new SolidBrush(Color.White);
            using var pen = new Pen(Color.White, 5) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            // microphone
            g.FillRectangle(white, 25, 14, 14, 24);
            g.FillEllipse(white, 25, 7, 14, 14);
            g.FillEllipse(white, 25, 31, 14, 14);
            g.DrawArc(pen, 17, 20, 30, 28, 0, 180);
            g.DrawLine(pen, 32, 48, 32, 55);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
