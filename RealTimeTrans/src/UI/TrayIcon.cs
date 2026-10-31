using System.Drawing;
using Hardcodet.Wpf.TaskbarNotification;
using RealTimeTrans.Models;

namespace RealTimeTrans.UI;

/// <summary>
/// System tray icon with context menu (show/hide overlay, mode switch, pause, settings, exit).
/// ShowNotification is thread-safe — dispatches to the UI thread if needed.
/// </summary>
public class TrayIcon : IDisposable
{
    private TaskbarIcon? _icon;
    private Icon? _appIcon;
    private bool _disposed;
    private readonly Dictionary<AppMode, System.Windows.Controls.MenuItem> _modeItems = new();
    private System.Windows.Controls.MenuItem? _captionLockItem;
    private System.Windows.Controls.MenuItem? _sceneMenu;

    public event Action<AppMode>? SwitchMode;
    public event Action? ToggleCaptionLock;
    public event Action<string>? SwitchScene;
    public event Action? ShowSettings;
    public event Action? ToggleSubtitle;
    public event Action? TogglePause;
    public event Action? ExitApp;

    public void Initialize()
    {
        _icon = new TaskbarIcon();
        _icon.ToolTipText = "RealTimeTrans";
        _appIcon = LoadAppIcon();
        _icon.Icon = _appIcon;

        var menu = new System.Windows.Controls.ContextMenu();

        var subtitleItem = new System.Windows.Controls.MenuItem { Header = "显示/隐藏悬浮窗 (Show/Hide)" };
        subtitleItem.Click += (_, _) => ToggleSubtitle?.Invoke();
        menu.Items.Add(subtitleItem);

        var modeMenu = new System.Windows.Controls.MenuItem { Header = "工作模式" };
        foreach (var (mode, label) in new[]
                 {
                     (AppMode.Translation, "实时翻译"),
                     (AppMode.SoundCaption, "音效提示"),
                     (AppMode.Both, "同时开启"),
                 })
        {
            var item = new System.Windows.Controls.MenuItem { Header = label };
            item.Click += (_, _) => SwitchMode?.Invoke(mode);
            _modeItems[mode] = item;
            modeMenu.Items.Add(item);
        }
        menu.Items.Add(modeMenu);

        _captionLockItem = new System.Windows.Controls.MenuItem { Header = "解锁/锁定提示栏位置" };
        _captionLockItem.Click += (_, _) => ToggleCaptionLock?.Invoke();
        menu.Items.Add(_captionLockItem);

        _sceneMenu = new System.Windows.Controls.MenuItem { Header = "音效场景" };
        menu.Items.Add(_sceneMenu);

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

    /// <summary>
    /// Updates the mode-specific menu entries. Call on the UI thread.
    /// </summary>
    public void SetMode(AppMode mode)
    {
        foreach (var (itemMode, item) in _modeItems)
            item.IsChecked = itemMode == mode;

        if (_captionLockItem != null)
        {
            _captionLockItem.Visibility = mode.UsesSoundCaptions()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
        }

        if (_sceneMenu != null)
            _sceneMenu.Visibility = _captionLockItem?.Visibility ?? System.Windows.Visibility.Collapsed;
    }

    /// <summary>
    /// Lists the sound caption scenes, so one can be picked while a game is running. Call on the UI thread.
    /// </summary>
    public void SetScenes(IEnumerable<string> names, string active)
    {
        if (_sceneMenu == null)
            return;

        _sceneMenu.Items.Clear();
        foreach (var name in names)
        {
            var item = new System.Windows.Controls.MenuItem { Header = name, IsChecked = name == active };
            item.Click += (_, _) => SwitchScene?.Invoke(name);
            _sceneMenu.Items.Add(item);
        }
    }

    private static Icon LoadAppIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
        using var stream = resource.Stream;
        return new Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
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
        _appIcon?.Dispose();
    }
}
