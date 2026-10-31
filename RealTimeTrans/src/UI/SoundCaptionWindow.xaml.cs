using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using RealTimeTrans.Models;
using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.SoundCaptions.Native;

namespace RealTimeTrans.UI;

/// <summary>
/// Minecraft-style caption overlay: dark rows stacked in a corner, each fading out after a few seconds.
/// Click-through and non-activating while locked, so it never disturbs a game or steals focus.
/// Unlock it from the tray to drag it somewhere else. All public methods must be called on the UI thread.
/// </summary>
public partial class SoundCaptionWindow : Window
{
    private const double DefaultMargin = 16;
    private const double MinWindowHeight = 120;
    private const double UnlockBarHeight = 70;
    private const double RowPaddingHeight = 6;
    private const double LineHeightFactor = 1.45;
    private const double MinRowWidth = 150;

    private readonly SoundCaptionSettings _settings;
    private readonly CaptionBoard _board;
    private readonly DispatcherTimer _fadeTimer;
    private readonly Dictionary<CaptionRow, RowView> _views = new();
    private readonly Media.Brush _rowBackground;
    private readonly Media.Brush _textBrush;

    private IntPtr _hwnd;
    private bool _isUnlocked;

    public event EventHandler? SettingsRequested;
    public event EventHandler? SwitchModeRequested;
    public event EventHandler? PositionSaved;

    public bool IsUnlocked => _isUnlocked;

    public SoundCaptionWindow(SoundCaptionSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _board = new CaptionBoard(settings.MaxRows, (long)(settings.DisplaySeconds * 1000));

        var alpha = (byte)(Math.Clamp(settings.BackgroundOpacity, 0, 1) * 255);
        _rowBackground = new Media.SolidColorBrush(Media.Color.FromArgb(alpha, 0, 0, 0));
        _rowBackground.Freeze();

        var (red, green, blue) = TextColor.ToRgb(settings.TextColor);
        _textBrush = new Media.SolidColorBrush(Media.Color.FromRgb(red, green, blue));
        _textBrush.Freeze();

        // A coarse timer keeps the layered window from repainting every frame over a running game.
        // It only runs while there are rows to fade.
        _fadeTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _fadeTimer.Tick += (_, _) => Refresh();

        var rowHeight = settings.FontSize * LineHeightFactor + RowPaddingHeight;
        Height = Math.Max(MinWindowHeight, settings.MaxRows * rowHeight + UnlockBarHeight);
        PlaceAtAnchor();
    }

    private void PlaceAtAnchor()
    {
        var workArea = SystemParameters.WorkArea;
        var right = _settings.AnchorRight ?? workArea.Right - DefaultMargin;
        var bottom = _settings.AnchorBottom ?? workArea.Bottom - DefaultMargin;

        // A saved position can point at a monitor that is no longer attached.
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!virtualScreen.Contains(new System.Windows.Point(right - 1, bottom - 1)))
        {
            right = workArea.Right - DefaultMargin;
            bottom = workArea.Bottom - DefaultMargin;
        }

        Left = right - Width;
        Top = bottom - Height;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE,
            style | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
        ApplyClickThrough();
    }

    private void ApplyClickThrough()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        var style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        style = _isUnlocked
            ? style & ~NativeMethods.WS_EX_TRANSPARENT
            : style | NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, style);
    }

    public void ShowCaption(Caption caption)
    {
        _board.Push(caption, Environment.TickCount64);
        Refresh();
        _fadeTimer.Start();
    }

    public void ClearCaptions()
    {
        _board.Clear();
        Refresh();
    }

    public void SetUnlocked(bool unlocked)
    {
        if (_isUnlocked == unlocked)
            return;

        _isUnlocked = unlocked;
        var visibility = unlocked ? Visibility.Visible : Visibility.Collapsed;
        UnlockFrame.Visibility = visibility;
        UnlockBar.Visibility = visibility;
        ApplyClickThrough();

        if (!unlocked)
        {
            _settings.AnchorRight = Left + Width;
            _settings.AnchorBottom = Top + Height;
            PositionSaved?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Refresh()
    {
        var now = Environment.TickCount64;
        _board.Prune(now);

        var rows = _board.Rows;
        foreach (var stale in _views.Keys.Where(k => !rows.Contains(k)).ToList())
        {
            RowsPanel.Children.Remove(_views[stale].Root);
            _views.Remove(stale);
        }

        foreach (var row in rows)
        {
            if (!_views.TryGetValue(row, out var view))
            {
                view = new RowView(_settings.FontSize, _rowBackground, _textBrush);
                _views[row] = view;
                RowsPanel.Children.Add(view.Root);
            }
            view.Update(row, _board.OpacityAt(row, now));
        }

        if (rows.Count == 0)
            _fadeTimer.Stop();
    }

    private void UnlockFrame_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e) => DragMove();

    private void LockButton_Click(object sender, RoutedEventArgs e) => SetUnlocked(false);

    private void SettingsButton_Click(object sender, RoutedEventArgs e) =>
        SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void SwitchModeButton_Click(object sender, RoutedEventArgs e) =>
        SwitchModeRequested?.Invoke(this, EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        _fadeTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>One caption row: arrow, centered text, arrow. Hidden arrows keep their width so text stays centered.</summary>
    private sealed class RowView
    {
        private readonly TextBlock _left;
        private readonly TextBlock _text;
        private readonly TextBlock _right;

        public Border Root { get; }

        public RowView(double fontSize, Media.Brush background, Media.Brush foreground)
        {
            _left = CreateText("<", fontSize, foreground);
            _text = CreateText(string.Empty, fontSize, foreground);
            _right = CreateText(">", fontSize, foreground);

            _text.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            _text.Margin = new Thickness(10, 0, 10, 0);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_text, 1);
            Grid.SetColumn(_right, 2);
            grid.Children.Add(_left);
            grid.Children.Add(_text);
            grid.Children.Add(_right);

            Root = new Border
            {
                Background = background,
                Padding = new Thickness(8, RowPaddingHeight / 2, 8, RowPaddingHeight / 2),
                MinWidth = MinRowWidth,
                Child = grid,
            };
        }

        public void Update(CaptionRow row, double opacity)
        {
            _text.Text = row.Text;
            _left.Visibility = row.Direction == CaptionDirection.Left ? Visibility.Visible : Visibility.Hidden;
            _right.Visibility = row.Direction == CaptionDirection.Right ? Visibility.Visible : Visibility.Hidden;
            Root.Opacity = opacity;
        }

        private static TextBlock CreateText(string text, double fontSize, Media.Brush foreground) => new()
        {
            Text = text,
            FontSize = fontSize,
            FontFamily = new Media.FontFamily("Microsoft YaHei UI"),
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
