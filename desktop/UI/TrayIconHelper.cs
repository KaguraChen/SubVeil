using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SubVeil.UI;

/// <summary>
/// Minimal system tray icon with programmatic vector rendering (no external .ico dependency).
/// </summary>
public sealed class TrayIconHelper : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private Icon _idleIcon;
    private Icon _activeIcon;

    public event Action? ShowRequested;
    public event Action? ToggleRequested;
    public event Action? ExitRequested;

    public TrayIconHelper()
    {
        _idleIcon = CreateIcon(active: false);
        _activeIcon = CreateIcon(active: true);

        var menu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("显示主界面");
        showItem.Click += (_, _) => ShowRequested?.Invoke();

        _toggleItem = new ToolStripMenuItem("开始遮挡 (Ctrl+Shift+H)");
        _toggleItem.Click += (_, _) => ToggleRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出 SubVeil");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(showItem);
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "SubVeil - 待机中",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    public void SetRunningState(bool running)
    {
        _notifyIcon.Icon = running ? _activeIcon : _idleIcon;
        _notifyIcon.Text = running ? "SubVeil - 实时遮挡运行中" : "SubVeil - 待机中";
        _toggleItem.Text = running ? "停止遮挡 (Ctrl+Shift+H)" : "开始遮挡 (Ctrl+Shift+H)";
    }

    public static System.Windows.Media.ImageSource CreateWindowIconSource()
    {
        using var icon = CreateIcon(active: true);
        return System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            icon.Handle,
            System.Windows.Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions()
        );
    }

    private static Icon CreateIcon(bool active)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Rounded dark badge
        using var bgBrush = new SolidBrush(active ? Color.FromArgb(255, 58, 168, 155) : Color.FromArgb(255, 48, 52, 62));
        using var path = RoundedRect(new Rectangle(2, 2, 28, 28), 7);
        g.FillPath(bgBrush, path);

        // Minimalist subtitle veil bar motif inside
        using var barBrush = new SolidBrush(Color.White);
        using var topBar = RoundedRect(new Rectangle(7, 17, 18, 5), 2);
        g.FillPath(barBrush, topBar);

        using var dimBrush = new SolidBrush(Color.FromArgb(145, 255, 255, 255));
        using var botBar = RoundedRect(new Rectangle(10, 24, 12, 2), 1);
        g.FillPath(dimBrush, botBar);

        return Icon.FromHandle(bmp.GetHicon());
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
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

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _activeIcon.Dispose();
    }
}
