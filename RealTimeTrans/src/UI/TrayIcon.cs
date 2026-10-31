using System.Drawing;
using Hardcodet.Wpf.TaskbarNotification;

namespace RealTimeTrans.UI;

/// <summary>
/// System tray icon with context menu (show/hide subtitle, pause, settings, exit).
/// ShowNotification is thread-safe — dispatches to the UI thread if needed.
/// </summary>
public class TrayIcon : IDisposable
{
    private TaskbarIcon? _icon;
    private bool _disposed;

    public event Action? ShowSettings;
    public event Action? ToggleSubtitle;
    public event Action? TogglePause;
    public event Action? ExitApp;

    public void Initialize()
    {
        _icon = new TaskbarIcon();
        _icon.ToolTipText = "RealTimeTrans - 实时翻译";
        _icon.Icon = CreateDefaultIcon();

        var menu = new System.Windows.Controls.ContextMenu();

        var subtitleItem = new System.Windows.Controls.MenuItem { Header = "显示/隐藏字幕 (Show/Hide)" };
        subtitleItem.Click += (_, _) => ToggleSubtitle?.Invoke();
        menu.Items.Add(subtitleItem);

        var settingsItem = new System.Windows.Controls.MenuItem { Header = "设置 (Settings)" };
        settingsItem.Click += (_, _) => ShowSettings?.Invoke();
        menu.Items.Add(settingsItem);

        var pauseItem = new System.Windows.Controls.MenuItem { Header = "暂停/继续 (Pause/Resume)" };
        pauseItem.Click += (_, _) => TogglePause?.Invoke();
        menu.Items.Add(pauseItem);

        menu.Items.Add(new System.Windows.Controls.Separator());

        var exitItem = new System.Windows.Controls.MenuItem { Header = "退出 (Exit)" };
        exitItem.Click += (_, _) => ExitApp?.Invoke();
        menu.Items.Add(exitItem);

        _icon.ContextMenu = menu;
        _icon.TrayMouseDoubleClick += (_, _) => ToggleSubtitle?.Invoke();
    }

    private static Icon CreateDefaultIcon()
    {
        var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.SteelBlue);
            using var font = new Font(new FontFamily("Arial"), 10, System.Drawing.FontStyle.Bold);
            using var brush = new SolidBrush(Color.White);
            var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString("T", font, brush, new RectangleF(0, 0, 16, 16), sf);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    public void ShowNotification(string title, string message)
    {
        if (_disposed || _icon == null) return;

        if (System.Windows.Application.Current?.Dispatcher?.CheckAccess() == false)
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    _icon.ShowBalloonTip(title, message, BalloonIcon.Info);
            });
            return;
        }

        _icon.ShowBalloonTip(title, message, BalloonIcon.Info);
    }

    public void Dispose()
    {
        _disposed = true;
        _icon?.Dispose();
    }
}
