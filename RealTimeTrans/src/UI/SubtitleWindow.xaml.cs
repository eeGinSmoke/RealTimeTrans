using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Controls = System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;

namespace RealTimeTrans.UI;

/// <summary>
/// Floating subtitle window. Each confirmed sentence gets one row that fills in as its translation
/// streams, so rows keep speech order however translations finish. The sentence still being spoken
/// shows below them, with settled words brighter than the words still changing. Supports drag-move,
/// bottom-right resize, minimize-to-floating-block, click-to-copy and pause toggle.
/// All public methods are thread-safe (dispatch to UI thread internally).
/// </summary>
public partial class SubtitleWindow : Window
{
    private const double LevelMeterWidth = 40;
    private const double OldestRowOpacity = 0.5;
    private const double RowOpacityStep = 0.12;
    private const double FollowTailTolerance = 2;

    // Extra rows kept while the user reads back, so old rows don't vanish under the cursor.
    private const int ScrollbackWhileReading = 50;

    private readonly DispatcherTimer _hideControlTimer;
    private readonly DispatcherTimer _geometryTimer;
    private readonly DispatcherTimer _levelTimer;
    private double _originalFontSize = 12.0;
    private double _translatedFontSize = 16.0;
    private int _maxEntries = 5;

    // Confirmed rows, oldest first. Ids only grow, so an unknown Id at or below the last one
    // belongs to a row that was already trimmed or cleared.
    private readonly List<SegmentRow> _rows = new();
    private readonly Dictionary<long, SegmentRow> _rowsById = new();
    private long _lastSegmentId;
    private bool _followTail = true;

    // Streaming interim state
    private Border? _interimEntry;
    private TextBlock? _interimBlock;
    private Run? _interimStable;
    private Run? _interimChanging;
    private string _lastInterim = string.Empty;
    private bool _suppressContextChanged;

    // Minimized state: saves window geometry before shrinking to a 40x40 floating block
    private bool _isMinimized;
    private double _savedLeft, _savedTop, _savedWidth, _savedHeight;

    // Bottom-right resize: custom drag logic because ResizeGrip doesn't work with AllowsTransparency
    private bool _isResizing;
    private System.Windows.Point _resizeStartPos;
    private double _resizeStartWidth, _resizeStartHeight;

    private bool _isPlaced;

    public event EventHandler? SettingsRequested;
    public event EventHandler? PauseToggled;
    public event EventHandler? ExitRequested;
    public event EventHandler? SwitchModeRequested;
    public event EventHandler<string>? ContextChanged;

    /// <summary>The user moved or resized the window; raised once it settles.</summary>
    public event Action<Rect>? GeometryChanged;

    /// <summary>Supplies the capture level (0 to 1) for the meter in the header.</summary>
    public Func<float>? LevelProvider { get; set; }

    public SubtitleWindow()
    {
        InitializeComponent();

        _hideControlTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _hideControlTimer.Tick += (_, _) =>
        {
            if (ContextComboBox.IsDropDownOpen)
                return; // Its popup sits outside the window, so the mouse "left" while using it

            ControlPanel.Visibility = Visibility.Collapsed;
            _hideControlTimer.Stop();
        };

        _geometryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _geometryTimer.Tick += (_, _) =>
        {
            _geometryTimer.Stop();
            if (!_isMinimized)
                GeometryChanged?.Invoke(new Rect(Left, Top, Width, Height));
        };

        _levelTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _levelTimer.Tick += (_, _) => UpdateLevelMeter();
        _levelTimer.Start();
    }

    private void PlaceWindow(AppConfig config)
    {
        if (config.SubtitleWidth is >= 300)
            Width = config.SubtitleWidth.Value;
        if (config.SubtitleHeight is >= 60)
            Height = config.SubtitleHeight.Value;

        // A saved position can point at a monitor that is no longer attached.
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (config.SubtitleLeft is { } left && config.SubtitleTop is { } top &&
            virtualScreen.IntersectsWith(new Rect(left, top, Width, Height)))
        {
            Left = left;
            Top = top;
        }
        else
        {
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = SystemParameters.PrimaryScreenHeight - Height - config.SubtitleBottomMargin;
        }
    }

    private void UpdateLevelMeter()
    {
        if (!IsVisible || _isMinimized)
            return;

        // Square root so quiet speech still moves the bar visibly.
        var width = Math.Sqrt(Math.Clamp(LevelProvider?.Invoke() ?? 0f, 0f, 1f)) * LevelMeterWidth;
        if (Math.Abs(width - LevelBar.Width) >= 1)
            LevelBar.Width = width;
    }

    // --- Public API ---

    /// <summary>
    /// A new pipeline is taking over. Keeps the existing rows; rows still waiting for a translation
    /// from the previous pipeline will never get one, so they say so.
    /// </summary>
    public void BeginSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(BeginSession);
            return;
        }

        ClearInterim();
        foreach (var row in _rows.Where(r => r.Segment.State == SegmentState.Translating))
        {
            row.Update(row.Segment with { State = SegmentState.Failed, Error = "已中断" },
                _originalFontSize, _translatedFontSize);
        }
    }

    public void UpdateSegment(SubtitleSegment segment)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateSegment(segment));
            return;
        }

        if (!_rowsById.TryGetValue(segment.Id, out var row))
        {
            if (segment.Id <= _lastSegmentId)
                return;

            _lastSegmentId = segment.Id;

            // This sentence is what the interim row was showing; the row takes its place.
            ClearInterim();

            row = new SegmentRow(segment, Row_MouseLeftButtonDown);
            _rows.Add(row);
            _rowsById[segment.Id] = row;
            TranslationStack.Children.Add(row.Root);
            row.Root.Opacity = 0;
            row.Root.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)));

            TrimRows();
        }

        row.Update(segment, _originalFontSize, _translatedFontSize);
    }

    private void TrimRows()
    {
        var limit = _followTail ? _maxEntries : _maxEntries + ScrollbackWhileReading;
        while (_rows.Count > limit)
        {
            var oldest = _rows[0];
            _rows.RemoveAt(0);
            _rowsById.Remove(oldest.Segment.Id);
            TranslationStack.Children.Remove(oldest.Root);
        }

        // Older rows recede, so the eye lands on the newest one.
        for (var i = 0; i < _rows.Count; i++)
        {
            var age = _rows.Count - 1 - i;
            _rows[i].Content.Opacity = Math.Max(OldestRowOpacity, 1.0 - age * RowOpacityStep);
        }
    }

    private void Row_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (sender is not Border border || border.Tag is not SegmentRow row)
            return;

        try
        {
            System.Windows.Clipboard.SetText(row.CopyText);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return; // Another program is holding the clipboard
        }

        // Flash feedback: briefly brighten the border
        var original = border.Background;
        border.Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x55, 0x21, 0x96, 0xF3));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            border.Background = original;
            timer.Stop();
        };
        timer.Start();

        e.Handled = true;
    }

    public void UpdateInterim(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateInterim(text));
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
            return;

        if (_interimEntry == null)
        {
            _interimStable = new Run
            {
                Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(0xBB, 0xFF, 0xFF, 0xFF)),
            };
            _interimChanging = new Run
            {
                Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                FontStyle = FontStyles.Italic,
            };

            _interimBlock = new TextBlock
            {
                FontSize = _originalFontSize,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
            };
            _interimBlock.Inlines.Add(_interimStable);
            _interimBlock.Inlines.Add(_interimChanging);

            _interimEntry = new Border
            {
                Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x11, 0, 0, 0)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Child = _interimBlock,
            };

            TranslationStack.Children.Add(_interimEntry);
        }

        var stable = InterimText.StablePrefixLength(_lastInterim, text);
        _interimStable!.Text = text[..stable];
        _interimChanging!.Text = text[stable..];
        _lastInterim = text;
    }

    public void ClearInterim()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearInterim);
            return;
        }

        if (_interimEntry != null)
        {
            TranslationStack.Children.Remove(_interimEntry);
            _interimEntry = null;
            _interimBlock = null;
            _interimStable = null;
            _interimChanging = null;
        }
        _lastInterim = string.Empty;
    }

    private void TranslationScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var scroller = TranslationScroller;
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            // The user scrolled. Follow new rows only while at the bottom.
            _followTail = scroller.VerticalOffset >= scroller.ScrollableHeight - FollowTailTolerance;
            if (_followTail)
                TrimRows();
        }
        else if (_followTail)
        {
            scroller.ScrollToEnd();
        }

        JumpToLatestButton.Visibility = _followTail ? Visibility.Collapsed : Visibility.Visible;
    }

    private void JumpToLatestButton_Click(object sender, RoutedEventArgs e)
    {
        _followTail = true;
        TranslationScroller.ScrollToEnd();
    }

    public void ClearSubtitle()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearSubtitle);
            return;
        }

        ClearInterim();
        _rows.Clear();
        _rowsById.Clear();
        TranslationStack.Children.Clear();
        _followTail = true;
        JumpToLatestButton.Visibility = Visibility.Collapsed;
    }

    public void SetStatus(PipelineStatus status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetStatus(status));
            return;
        }

        StatusDot.Fill = new Media.SolidColorBrush(status.State switch
        {
            PipelineState.Listening => Media.Color.FromRgb(0x4C, 0xAF, 0x50),
            PipelineState.Recognizing or PipelineState.Translating => Media.Color.FromRgb(0x21, 0x96, 0xF3),
            PipelineState.Reconnecting => Media.Color.FromRgb(0xFF, 0xB3, 0x00),
            PipelineState.Error => Media.Color.FromRgb(0xE5, 0x39, 0x35),
            _ => Media.Color.FromRgb(0x9E, 0x9E, 0x9E),
        });

        StatusText.Text = status.Message;
        StatusText.ToolTip = string.IsNullOrEmpty(status.Message) ? null : status.Message;
        PauseToggleButton.Content = status.State == PipelineState.Paused ? "" : "";
    }

    public void ShowProvider(string sttName, string llmName, string? contextName = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowProvider(sttName, llmName, contextName));
            return;
        }

        var text = $"{sttName}  ·  {llmName}";
        if (!string.IsNullOrWhiteSpace(contextName) && contextName != "General")
            text += $"  [{contextName}]";
        ProviderText.Text = text;
    }

    public void SetContexts(IEnumerable<string> names)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetContexts(names));
            return;
        }

        _suppressContextChanged = true;
        ContextComboBox.Items.Clear();
        foreach (var name in names)
            ContextComboBox.Items.Add(name);
        _suppressContextChanged = false;
    }

    public void SetActiveContext(string name)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetActiveContext(name));
            return;
        }

        _suppressContextChanged = true;
        for (int i = 0; i < ContextComboBox.Items.Count; i++)
        {
            if (ContextComboBox.Items[i] as string == name)
            {
                ContextComboBox.SelectedIndex = i;
                break;
            }
        }
        _suppressContextChanged = false;
    }

    private void ContextComboBox_SelectionChanged(object sender, Controls.SelectionChangedEventArgs e)
    {
        if (_suppressContextChanged || ContextComboBox.SelectedItem is not string name) return;
        ContextChanged?.Invoke(this, name);
    }

    public void ApplyConfig(AppConfig config)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyConfig(config));
            return;
        }

        _originalFontSize = config.OriginalFontSize;
        _translatedFontSize = config.TranslatedFontSize;
        _maxEntries = Math.Max(1, config.SubtitleMaxEntries);
        Opacity = config.SubtitleOpacity;

        // Apply background color
        try
        {
            var color = Media.ColorConverter.ConvertFromString(config.SubtitleBgColor) as Media.Color?;
            if (color.HasValue)
            {
                var alpha = (byte)(config.SubtitleBgOpacity * 255);
                AnimatedBorder.Background = new Media.SolidColorBrush(
                    Media.Color.FromArgb(alpha, color.Value.R, color.Value.G, color.Value.B));
            }
        }
        catch { }

        foreach (var row in _rows)
            row.Update(row.Segment, _originalFontSize, _translatedFontSize);
        if (_interimBlock != null)
            _interimBlock.FontSize = _originalFontSize;
        TrimRows();

        // Only the first time: later config changes keep wherever the user put the window.
        if (!_isPlaced)
        {
            _isPlaced = true;
            PlaceWindow(config);
        }
    }

    // --- Minimize / Restore ---

    private void Minimize()
    {
        _isMinimized = true;

        _savedLeft = Left;
        _savedTop = Top;
        _savedWidth = Width;
        _savedHeight = Height;

        AnimatedBorder.Visibility = Visibility.Collapsed;
        ResizeHandle.Visibility = Visibility.Collapsed;
        FloatingBlock.Visibility = Visibility.Visible;

        var blockSize = 40;
        Left = Left + Width - blockSize;
        Top = Top + Height - blockSize;
        MinWidth = blockSize;
        MinHeight = blockSize;
        Width = blockSize;
        Height = blockSize;
    }

    private void Restore()
    {
        FloatingBlock.Visibility = Visibility.Collapsed;
        AnimatedBorder.Visibility = Visibility.Visible;
        ResizeHandle.Visibility = Visibility.Visible;

        MinWidth = 300;
        MinHeight = 60;
        Width = _savedWidth;
        Height = _savedHeight;
        Left = _savedLeft;
        Top = _savedTop;

        _isMinimized = false;
    }

    // --- Mouse interaction (hover effects) ---

    private void AnimatedBorder_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        DragMove();
    }

    private void Window_MouseEnter(object sender, Input.MouseEventArgs e)
    {
        _hideControlTimer.Stop();
        if (!_isMinimized)
            ControlPanel.Visibility = Visibility.Visible;
    }

    private void Window_MouseLeave(object sender, Input.MouseEventArgs e)
    {
        _hideControlTimer.Start();
    }

    // --- Floating block events ---

    private void FloatingBlock_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Restore();
            e.Handled = true;
            return;
        }

        DragMove();
        e.Handled = true;
    }

    private void FloatingBlock_MouseRightButtonUp(object sender, Input.MouseButtonEventArgs e)
    {
        Hide();
        e.Handled = true;
    }

    // --- Bottom-right resize ---

    private void ResizeHandle_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        _isResizing = true;
        _resizeStartPos = e.GetPosition(this);
        _resizeStartWidth = Width;
        _resizeStartHeight = Height;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isResizing) return;

        // The top-left corner stays put during a resize, so window-relative positions are stable.
        var pos = e.GetPosition(this);
        Width = Math.Max(MinWidth, _resizeStartWidth + pos.X - _resizeStartPos.X);
        Height = Math.Max(MinHeight, _resizeStartHeight + pos.Y - _resizeStartPos.Y);
    }

    protected override void OnMouseLeftButtonUp(Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isResizing)
        {
            _isResizing = false;
            ResizeHandle.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    // --- Geometry persistence ---

    private void Window_LocationChanged(object? sender, EventArgs e) => ScheduleGeometrySave();

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleGeometrySave();

    private void ScheduleGeometrySave()
    {
        if (_isMinimized || !IsLoaded)
            return;

        _geometryTimer.Stop();
        _geometryTimer.Start();
    }

    // --- Button handlers ---

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        PauseToggled?.Invoke(this, EventArgs.Empty);
    }

    private void SwitchModeButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchModeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Minimize();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSubtitle();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hideControlTimer.Stop();
        _geometryTimer.Stop();
        _levelTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>One sentence: the original above its translation, which changes with the segment's state.</summary>
    private sealed class SegmentRow
    {
        private static readonly Media.Brush OriginalBrush = Frozen(0xAA, 0xFF, 0xFF, 0xFF);
        private static readonly Media.Brush PendingBrush = Frozen(0x66, 0xFF, 0xFF, 0xFF);
        private static readonly Media.Brush FailedBrush = Frozen(0xFF, 0xFF, 0xB7, 0x4D);

        private readonly TextBlock _original;
        private readonly TextBlock _translated;

        public Border Root { get; }
        public StackPanel Content { get; }
        public SubtitleSegment Segment { get; private set; }

        public string CopyText => string.IsNullOrEmpty(Segment.Translated)
            ? Segment.Original
            : $"{Segment.Original}\n{Segment.Translated}";

        public SegmentRow(SubtitleSegment segment, Input.MouseButtonEventHandler onClick)
        {
            Segment = segment;

            _original = new TextBlock
            {
                Text = segment.Original,
                Foreground = OriginalBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
                Margin = new Thickness(0, 0, 0, 2),
            };
            _translated = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
            };

            Content = new StackPanel();
            Content.Children.Add(_original);
            Content.Children.Add(_translated);

            Root = new Border
            {
                Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x22, 0, 0, 0)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Input.Cursors.Hand,
                Tag = this,
                Child = Content,
            };
            Root.MouseLeftButtonDown += onClick;
        }

        public void Update(SubtitleSegment segment, double originalFontSize, double translatedFontSize)
        {
            Segment = segment;
            _original.FontSize = originalFontSize;

            if (segment.State == SegmentState.Failed)
            {
                _translated.Text = $"翻译失败: {segment.Error}";
                _translated.ToolTip = segment.Error;
                _translated.Foreground = FailedBrush;
                _translated.FontWeight = FontWeights.Normal;
                _translated.FontSize = originalFontSize;
                return;
            }

            var isWaiting = segment.Translated.Length == 0;
            _translated.Text = isWaiting ? "..." : segment.Translated;
            _translated.ToolTip = null;
            _translated.Foreground = isWaiting ? PendingBrush : Media.Brushes.White;
            _translated.FontWeight = FontWeights.SemiBold;
            _translated.FontSize = translatedFontSize;
        }

        private static Media.Brush Frozen(byte a, byte r, byte g, byte b)
        {
            var brush = new Media.SolidColorBrush(Media.Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
