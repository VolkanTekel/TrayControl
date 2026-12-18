using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;
using TrayControl.Services;

namespace TrayControl;

public sealed class TrayHost : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _startupItem;
    private readonly MainWindow _window;
    private readonly Func<Task> _refresh;
    private readonly Icon _trayIcon;
    public TrayHost(MainWindow window, Func<Task> refresh)
    {
        _window = window;
        _refresh = refresh;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Aç", null, (_, _) => ShowWindow());
        menu.Items.Add("Yenile", null, async (_, _) => await _refresh());
        _startupItem = new Forms.ToolStripMenuItem("Windows ile Başlat") { CheckOnClick = true, Checked = StartupRegistration.IsEnabled() };
        _startupItem.CheckedChanged += (_, _) =>
        {
            try { StartupRegistration.SetEnabled(_startupItem.Checked); _window.Dispatcher.BeginInvoke(() => _window.SetStartupChecked(_startupItem.Checked)); }
            catch (Exception ex) { _startupItem.Checked = StartupRegistration.IsEnabled(); Forms.MessageBox.Show(ex.Message, "TrayControl", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Warning); }
        };
        menu.Items.Add(_startupItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => System.Windows.Application.Current.Shutdown());
        _trayIcon = CreateTrayControlIcon();
        _icon = new Forms.NotifyIcon { Icon = _trayIcon, Text = "TrayControl — Ses, Parlaklık & Bluetooth", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
    }
    public void SyncStartupCheck(bool enabled) => _startupItem.Checked = enabled;
    private void ShowWindow() => _window.Dispatcher.BeginInvoke(() => _window.ShowFlyout());
    public void Dispose() { _icon.Visible = false; _icon.Dispose(); _trayIcon.Dispose(); }

    private static Icon CreateTrayControlIcon()
    {
        using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.Clear(Color.Transparent);

            // Minimal high-contrast horizontal control sliders on transparent background
            // Matches Windows 10/11 dark taskbar system tray icons
            using var linePen = new Pen(Color.FromArgb(255, 243, 243, 245), 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var accentPen = new Pen(Color.FromArgb(255, 59, 160, 255), 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var whiteBrush = new SolidBrush(Color.FromArgb(255, 243, 243, 245));
            using var accentBrush = new SolidBrush(Color.FromArgb(255, 59, 160, 255));

            // Top slider (accent fill + crisp white knob)
            const float left = 4.5f;
            const float right = 27.5f;
            const float y1 = 10.5f;
            const float y2 = 21.5f;
            const float knob1X = 20.5f;
            const float knob2X = 11.5f;
            const float r = 4.2f;

            graphics.DrawLine(linePen, left, y1, right, y1);
            graphics.DrawLine(accentPen, left, y1, knob1X, y1);
            graphics.FillEllipse(whiteBrush, knob1X - r, y1 - r, r * 2, r * 2);

            // Bottom slider (crisp white track + blue accent knob)
            graphics.DrawLine(linePen, left, y2, right, y2);
            graphics.FillEllipse(accentBrush, knob2X - r, y2 - r, r * 2, r * 2);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr icon);
}

