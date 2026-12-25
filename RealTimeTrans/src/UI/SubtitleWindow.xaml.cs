using System.Windows;
using System.Windows.Controls;
using Primitives = System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Controls = System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.SoundCaptions.Native;

namespace RealTimeTrans.UI;

/// <summary>
/// Floating subtitle window. Each confirmed sentence gets one row that fills in as its translation
/// streams, so rows keep speech order however translations finish. The sentence still being spoken
/// shows below them, with settled words brighter than the words still changing.
///
/// Behaves like a desktop lyrics window: drag anywhere to move, drag any edge or corner to resize,
/// and the toolbar (plus, optionally, the background) only shows while the mouse is over it.
/// Clicking a row without dragging copies it.
/// All public methods are thread-safe (dispatch to UI thread internally).
/// </summary>
public partial class SubtitleWindow : Window
{
    private const double LevelMeterWidth = 40;
    private const double OldestRowOpacity = 0.8;
    private const double RowOpacityStep = 0.05;
    private const double FollowTailTolerance = 2;

    // Window padding, the idle status box's padding and its dot.
    private const double IdleStatusTextReservedWidth = 58;

    // Not zero: Windows passes clicks through pixels with zero alpha, and the mouse must still find the window.
    private const byte IdleBackgroundAlpha = 4;

    // With the window background gone, each row needs its own dark box: white text on a white page
    // has no contrast at all, and no shadow fixes that. This depth keeps text readable on any page,
    // even if the background opacity slider is set lower.
    internal const double MinRowBackingOpacity = 0.85;

    internal const byte OriginalTextAlpha = 0xDD;
    private const byte PendingTextAlpha = 0xBB;

    // Extra rows kept while the user reads back, so old rows don't vanish under the cursor.
    private const int ScrollbackWhileReading = 50;

    private readonly DispatcherTimer _hideControlTimer;
    private readonly DispatcherTimer _geometryTimer;
    private readonly DispatcherTimer _levelTimer;
    private SegmentRow.RowStyle _rowStyle = new(
        12.0, 16.0, Media.Brushes.White, Media.Brushes.White, Media.Brushes.White);
    private int _maxEntries = 5;

    // Confirmed rows, oldest first. Ids only grow, so an unknown Id at or below the last one
    // belongs to a row that was already trimmed or cleared.
    private readonly List<SegmentRow> _rows = new();
    private readonly Dictionary<long, SegmentRow> _rowsById = new();
    private readonly Dictionary<int, string> _speakerNames = new();
    private Primitives.Popup? _renamePopup;
    private Controls.TextBox? _renameInput;
    private TextBlock? _renameHint;
    private int _renamingSpeakerId;
    private long _lastSegmentId;
    private bool _followTail = true;

    // Streaming interim state
    private Border? _interimEntry;
    private TextBlock? _interimBlock;
    private Run? _interimStable;
    private Run? _interimChanging;
    private string _lastInterim = string.Empty;
    private bool _suppressContextChanged;

    // Edge resize works in physical pixels through SetWindowPos, so a left or top drag moves and
    // resizes in one step. Setting Left and Width separately makes the far edge wobble.
    private ResizeEdge _resizeEdge;
    private NativeMethods.POINT _resizeStartCursor;
    private PixelRect _resizeStartRect;

    // A press on the window only becomes a drag once the mouse moves. Otherwise it's a click.
    private bool _isPressed;
    private System.Windows.Point _pressPosition;
    private SegmentRow? _pressedRow;

    private Media.Brush _hoverBackground = Media.Brushes.Black;
    private Media.Brush _idleBackground = Media.Brushes.Black;
    private Media.Brush _rowBacking = Media.Brushes.Transparent;
    private PipelineStatus? _status;
    private bool _isHovering;
    private bool _isBackgroundHiddenWhenIdle;
    private bool _isPlaced;

    // Toolbar entries in the order they give way as the window narrows. Pause and the status dot
    // always stay. Entries with a label move to the overflow menu; the others only inform.
    private readonly (FrameworkElement Item, string? MenuLabel)[] _toolbarSlots;
    private int _droppedToolbarSlots;
    private Controls.ContextMenu? _overflowMenu;

    public event EventHandler? SettingsRequested;
    public event EventHandler? PauseToggled;
    public event EventHandler? ExitRequested;
    public event EventHandler? SwitchModeRequested;
    public event EventHandler? HideRequested;
    public event EventHandler<string>? ContextChanged;

    /// <summary>The user moved or resized the window; raised once it settles.</summary>
    public event Action<Rect>? GeometryChanged;

    /// <summary>Supplies the capture level (0 to 1) for the meter in the toolbar.</summary>
    public Func<float>? LevelProvider { get; set; }

    public SubtitleWindow()
    {
        InitializeComponent();

        _toolbarSlots = new (FrameworkElement, string?)[]
        {
            (ProviderText, null),
            (StatusPanel, null),
            (ContextComboBox, "翻译语境"),
            (SwitchModeButton, "开关音效提示"),
            (SettingsButton, "设置"),
            (ClearButton, "清空字幕"),
            (CloseButton, "隐藏悬浮窗"),
            (ExitButton, "退出软件"),
        };

        _hideControlTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.2)
        };
        _hideControlTimer.Tick += (_, _) =>
        {
            if (ContextComboBox.IsDropDownOpen || _overflowMenu?.IsOpen == true || _renamePopup?.IsOpen == true)
                return; // Popups sit outside the window, so the mouse "left" while using them

            _hideControlTimer.Stop();
            SetHovering(false);
        };

        _geometryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _geometryTimer.Tick += (_, _) =>
        {
            _geometryTimer.Stop();
            GeometryChanged?.Invoke(new Rect(Left, Top, ActualWidth, ActualHeight));
        };

        _levelTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _levelTimer.Tick += (_, _) => UpdateLevelMeter();
        _levelTimer.Start();
    }

    private static Media.Brush TextBrush(string color, byte alpha)
    {
        var (r, g, b) = TextColor.ToRgb(color);
        return new Media.SolidColorBrush(Media.Color.FromArgb(alpha, r, g, b));
    }

    private void PlaceWindow(AppConfig config)
    {
        if (config.SubtitleWidth >= MinWidth)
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
        if (!IsVisible)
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
            row.Update(row.Segment with { State = SegmentState.Failed, Error = "已中断" }, _rowStyle, GetSpeakerLabel);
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

            row = new SegmentRow(segment, OpenSpeakerRename);
            row.Root.Background = _rowBacking;
            _rows.Add(row);
            _rowsById[segment.Id] = row;
            TranslationStack.Children.Add(row.Root);
            row.Root.Opacity = 0;
            row.Root.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)));

            TrimRows();
        }

        row.Update(segment, _rowStyle, GetSpeakerLabel);
    }

    private string GetSpeakerLabel(int speakerId) =>
        _speakerNames.TryGetValue(speakerId, out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : $"S{speakerId}";

    private void OpenSpeakerRename(int speakerId, FrameworkElement anchor)
    {
        if (_renamePopup == null)
        {
            _renameInput = new Controls.TextBox
            {
                MinWidth = 110,
                Padding = new Thickness(6, 3, 6, 3),
                FontSize = 12,
                Background = new Media.SolidColorBrush(Media.Color.FromRgb(0x1F, 0x29, 0x37)),
                Foreground = Media.Brushes.White,
                CaretBrush = Media.Brushes.White,
                BorderBrush = new Media.SolidColorBrush(Media.Color.FromRgb(0x63, 0x66, 0xF1)),
                BorderThickness = new Thickness(1),
            };
            _renameHint = new TextBlock
            {
                FontSize = 10,
                Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(0xCC, 0xD1, 0xD5, 0xDB)),
                Margin = new Thickness(0, 4, 0, 0),
            };

            _renameInput.KeyDown += (_, e) =>
            {
                if (e.Key == Input.Key.Enter)
                {
                    CommitSpeakerRename();
                    e.Handled = true;
                }
                else if (e.Key == Input.Key.Escape)
                {
                    _renamePopup!.IsOpen = false;
                    e.Handled = true;
                }
            };

            var stack = new StackPanel();
            stack.Children.Add(_renameInput);
            stack.Children.Add(_renameHint);

            var panel = new Border
            {
                Background = new Media.SolidColorBrush(Media.Color.FromArgb(0xF2, 0x11, 0x18, 0x27)),
                BorderBrush = new Media.SolidColorBrush(Media.Color.FromArgb(0x99, 0x9C, 0xA3, 0xAF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Child = stack,
            };

            _renamePopup = new Primitives.Popup
            {
                AllowsTransparency = true,
                Placement = Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                VerticalOffset = 4,
                Child = panel,
            };
        }

        _renamingSpeakerId = speakerId;
        _renameInput!.Text = _speakerNames.TryGetValue(speakerId, out var existing) ? existing : string.Empty;
        _renameHint!.Text = $"Enter 保存 · Esc 取消 · 留空恢复 S{speakerId}";
        _renamePopup.PlacementTarget = anchor;
        _renamePopup.IsOpen = true;
        _hideControlTimer.Stop();

        Dispatcher.BeginInvoke(() =>
        {
            _renameInput.Focus();
            _renameInput.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void CommitSpeakerRename()
    {
        if (_renamePopup == null || _renameInput == null)
            return;

        var id = _renamingSpeakerId;
        var name = _renameInput.Text.Trim();
        if (string.IsNullOrEmpty(name))
            _speakerNames.Remove(id);
        else
            _speakerNames[id] = name;

        _renamePopup.IsOpen = false;

        foreach (var row in _rows)
        {
            if (row.Segment.SpeakerId == id)
                row.Update(row.Segment, _rowStyle, GetSpeakerLabel);
        }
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

    private static void CopyRow(SegmentRow row)
    {
        try
        {
            System.Windows.Clipboard.SetText(row.CopyText);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return; // Another program is holding the clipboard
        }

        // Flash feedback: briefly brighten the row
        var border = row.Root;
        var original = border.Background;
        border.Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x55, 0x21, 0x96, 0xF3));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            border.Background = original;
            timer.Stop();
        };
        timer.Start();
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
                Foreground = _rowStyle.Original,
            };
            _interimChanging = new Run
            {
                Foreground = _rowStyle.Pending,
                FontStyle = FontStyles.Italic,
            };

            _interimBlock = new TextBlock
            {
                FontSize = _rowStyle.OriginalFontSize,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
            };
            _interimBlock.Inlines.Add(_interimStable);
            _interimBlock.Inlines.Add(_interimChanging);

            _interimEntry = new Border
            {
                Background = _rowBacking,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 0, 2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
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

        _status = status;

        var dot = new Media.SolidColorBrush(status.State switch
        {
            PipelineState.Listening => Media.Color.FromRgb(0x4C, 0xAF, 0x50),
            PipelineState.Recognizing or PipelineState.Translating => Media.Color.FromRgb(0x21, 0x96, 0xF3),
            PipelineState.Reconnecting or PipelineState.AudioProblem => Media.Color.FromRgb(0xFF, 0xB3, 0x00),
            PipelineState.Error => Media.Color.FromRgb(0xE5, 0x39, 0x35),
            _ => Media.Color.FromRgb(0x9E, 0x9E, 0x9E),
        });
        StatusDot.Fill = dot;
        IdleStatusDot.Fill = dot;

        StatusText.Text = status.Message;
        StatusText.ToolTip = string.IsNullOrEmpty(status.Message) ? null : status.Message;
        StatusDot.ToolTip = StatusText.ToolTip; // Still readable once the status text has given way
        IdleStatusText.Text = status.Message;
        IdleStatusText.ToolTip = StatusText.ToolTip;
        PauseToggleButton.Content = status.State == PipelineState.Paused ? "\uE768" : "\uE769";

        UpdateChrome();
    }

    private void SetHovering(bool hovering)
    {
        _isHovering = hovering;
        UpdateChrome();
    }

    private void UpdateChrome()
    {
        ControlPanel.Visibility = _isHovering ? Visibility.Visible : Visibility.Collapsed;
        AnimatedBorder.Background = _isHovering ? _hoverBackground : _idleBackground;

        // Without the background and with no subtitles yet, these are the only signs the window is there.
        IdleHint.Visibility = !_isHovering && _isBackgroundHiddenWhenIdle ? Visibility.Visible : Visibility.Collapsed;
        IdleStatus.Visibility = _isHovering ? Visibility.Collapsed : Visibility.Visible;

        var needsAttention = _status?.State is PipelineState.Reconnecting or PipelineState.Error or PipelineState.Paused or PipelineState.AudioProblem;
        IdleStatusText.Visibility = needsAttention ? Visibility.Visible : Visibility.Collapsed;
        IdleStatusDot.Margin = needsAttention ? new Thickness(0, 0, 6, 0) : new Thickness(0);

        FitToolbar();
    }

    // --- Narrow window: what doesn't fit moves out of the toolbar ---

    private double ToolbarAvailableWidth =>
        ActualWidth - AnimatedBorder.Padding.Left - AnimatedBorder.Padding.Right -
        ControlPanel.Padding.Left - ControlPanel.Padding.Right;

    private static double MeasuredWidth(FrameworkElement element)
    {
        element.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return element.DesiredSize.Width;
    }

    private void FitToolbar()
    {
        // The status panel takes the free space, so IdleStatusText is the only other text to bound here.
        IdleStatusText.MaxWidth = Math.Max(0, ActualWidth - IdleStatusTextReservedWidth);

        if (!_isHovering)
            return;

        // Collapsed elements measure as zero, so everything is put back before measuring.
        // None of this reaches the screen, as it all happens before the next layout pass.
        foreach (var (item, _) in _toolbarSlots)
            item.Visibility = Visibility.Visible;

        OverflowButton.Visibility = Visibility.Visible;
        var overflowWidth = MeasuredWidth(OverflowButton);
        OverflowButton.Visibility = Visibility.Collapsed;

        var slots = _toolbarSlots
            .Select(s => new ToolbarSlot(MeasuredWidth(s.Item), s.MenuLabel != null))
            .ToArray();

        _droppedToolbarSlots = ToolbarLayout.CountToDrop(
            slots,
            MeasuredWidth(PauseToggleButton) + MeasuredWidth(StatusDot),
            overflowWidth,
            ToolbarAvailableWidth);

        var anyInMenu = false;
        for (var i = 0; i < _droppedToolbarSlots; i++)
        {
            _toolbarSlots[i].Item.Visibility = Visibility.Collapsed;
            anyInMenu |= _toolbarSlots[i].MenuLabel != null;
        }
        OverflowButton.Visibility = anyInMenu ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OverflowButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new Controls.ContextMenu
        {
            PlacementTarget = OverflowButton,
            Placement = Primitives.PlacementMode.Bottom,
        };

        foreach (var (item, label) in _toolbarSlots.Take(_droppedToolbarSlots))
        {
            if (label != null)
                menu.Items.Add(CreateOverflowItem(item, label));
        }

        _overflowMenu = menu;
        menu.IsOpen = true;
    }

    private Controls.MenuItem CreateOverflowItem(FrameworkElement item, string label)
    {
        var menuItem = new Controls.MenuItem { Header = label };

        if (item is Primitives.ButtonBase button)
        {
            menuItem.Click += (_, _) => button.RaiseEvent(new RoutedEventArgs(Primitives.ButtonBase.ClickEvent));
        }
        else
        {
            foreach (var context in ContextComboBox.Items.OfType<string>())
            {
                var contextItem = new Controls.MenuItem
                {
                    Header = context,
                    IsChecked = Equals(ContextComboBox.SelectedItem, context),
                };
                contextItem.Click += (_, _) => ContextComboBox.SelectedItem = context;
                menuItem.Items.Add(contextItem);
            }
        }
        return menuItem;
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
        FitToolbar();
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

        _isBackgroundHiddenWhenIdle = config.SubtitleTransparentWhenIdle;

        _rowStyle = new SegmentRow.RowStyle(
            config.OriginalFontSize,
            config.TranslatedFontSize,
            TextBrush(config.SubtitleOriginalColor, OriginalTextAlpha),
            TextBrush(config.SubtitleTranslatedColor, 0xFF),
            TextBrush(config.SubtitleOriginalColor, PendingTextAlpha));
        _maxEntries = Math.Max(1, config.SubtitleMaxEntries);
        Opacity = config.SubtitleOpacity;

        // Apply background color
        try
        {
            var color = Media.ColorConverter.ConvertFromString(config.SubtitleBgColor) as Media.Color?;
            if (color.HasValue)
            {
                var alpha = (byte)(config.SubtitleBgOpacity * 255);
                _hoverBackground = new Media.SolidColorBrush(
                    Media.Color.FromArgb(alpha, color.Value.R, color.Value.G, color.Value.B));
                _idleBackground = config.SubtitleTransparentWhenIdle
                    ? new Media.SolidColorBrush(Media.Color.FromArgb(IdleBackgroundAlpha, 0, 0, 0))
                    : _hoverBackground;

                var backingAlpha = (byte)(Math.Max(config.SubtitleBgOpacity, MinRowBackingOpacity) * 255);
                _rowBacking = config.SubtitleTransparentWhenIdle
                    ? new Media.SolidColorBrush(Media.Color.FromArgb(backingAlpha, color.Value.R, color.Value.G, color.Value.B))
                    : Media.Brushes.Transparent;
            }
        }
        catch { }

        foreach (var row in _rows)
            row.Root.Background = _rowBacking;
        if (_interimEntry != null)
            _interimEntry.Background = _rowBacking;
        UpdateChrome();

        foreach (var row in _rows)
            row.Update(row.Segment, _rowStyle);
        if (_interimBlock != null)
        {
            _interimBlock.FontSize = _rowStyle.OriginalFontSize;
            _interimStable!.Foreground = _rowStyle.Original;
            _interimChanging!.Foreground = _rowStyle.Pending;
        }
        TrimRows();

        // Only the first time: later config changes keep wherever the user put the window.
        if (!_isPlaced)
        {
            _isPlaced = true;
            PlaceWindow(config);
        }
    }

    // --- Hover ---

    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
            return;

        // A hidden window never sees the mouse leave. Without this the toolbar would still be up when it returns.
        _hideControlTimer.Stop();
        if (_renamePopup != null)
            _renamePopup.IsOpen = false;
        _isPressed = false;
        SetHovering(false);
    }

    private void Window_MouseEnter(object sender, Input.MouseEventArgs e)
    {
        _hideControlTimer.Stop();
        SetHovering(true);
    }

    private void Window_MouseLeave(object sender, Input.MouseEventArgs e)
    {
        _hideControlTimer.Start();
    }

    // --- Drag anywhere, click to copy ---

    // Preview events, because ScrollViewer marks left-button presses as handled and would swallow them.
    private void Window_PreviewMouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (IsInteractive(e.OriginalSource as DependencyObject))
            return;

        _isPressed = true;
        _pressPosition = e.GetPosition(this);
        _pressedRow = FindRow(e.OriginalSource as DependencyObject);
    }

    private void Window_PreviewMouseMove(object sender, Input.MouseEventArgs e)
    {
        if (!_isPressed)
            return;

        if (e.LeftButton != Input.MouseButtonState.Pressed)
        {
            _isPressed = false;
            return;
        }

        var moved = e.GetPosition(this) - _pressPosition;
        if (Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            _isPressed = false;
            DragMove();
        }
    }

    private void Window_PreviewMouseLeftButtonUp(object sender, Input.MouseButtonEventArgs e)
    {
        if (!_isPressed)
            return;

        _isPressed = false;
        if (_pressedRow != null)
            CopyRow(_pressedRow);
    }

    private static DependencyObject? ParentOf(DependencyObject element) =>
        element is Media.Visual or Media.Media3D.Visual3D
            ? Media.VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element); // Text runs aren't part of the visual tree

    /// <summary>Controls and resize zones keep their own mouse behavior.</summary>
    private static bool IsInteractive(DependencyObject? element)
    {
        for (; element != null; element = ParentOf(element))
        {
            if (element is Primitives.ButtonBase or Controls.ComboBox or ComboBoxItem or Controls.MenuItem or Primitives.ScrollBar or Primitives.Thumb)
                return true;
            if (element is System.Windows.Shapes.Rectangle { Tag: string })
                return true;
        }
        return false;
    }

    private static SegmentRow? FindRow(DependencyObject? element)
    {
        for (; element != null; element = ParentOf(element))
        {
            if (element is Border { Tag: SegmentRow row })
                return row;
        }
        return null;
    }

    // --- Edge resize ---

    private void ResizeZone_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Shapes.Rectangle { Tag: string edge } zone)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (!NativeMethods.GetCursorPos(out _resizeStartCursor) ||
            !NativeMethods.GetWindowRect(hwnd, out var rect))
            return;

        _resizeEdge = Enum.Parse<ResizeEdge>(edge);
        _resizeStartRect = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        zone.CaptureMouse();
        e.Handled = true;
    }

    private void ResizeZone_MouseMove(object sender, Input.MouseEventArgs e)
    {
        if (_resizeEdge == ResizeEdge.None || !NativeMethods.GetCursorPos(out var cursor))
            return;

        var dpi = Media.VisualTreeHelper.GetDpi(this);
        var next = ResizeGeometry.Compute(
            _resizeStartRect,
            _resizeEdge,
            cursor.X - _resizeStartCursor.X,
            cursor.Y - _resizeStartCursor.Y,
            (int)Math.Ceiling(MinWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));

        NativeMethods.SetWindowPos(
            new WindowInteropHelper(this).Handle, IntPtr.Zero,
            next.X, next.Y, next.Width, next.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void ResizeZone_MouseLeftButtonUp(object sender, Input.MouseButtonEventArgs e)
    {
        if (_resizeEdge == ResizeEdge.None)
            return;

        _resizeEdge = ResizeEdge.None;
        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    // --- Geometry persistence ---

    private void Window_LocationChanged(object? sender, EventArgs e) => ScheduleGeometrySave();

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitToolbar();
        ScheduleGeometrySave();
    }

    private void ScheduleGeometrySave()
    {
        if (!IsLoaded)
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
        HideRequested?.Invoke(this, EventArgs.Empty);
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
        public sealed record RowStyle(
            double OriginalFontSize,
            double TranslatedFontSize,
            Media.Brush Original,
            Media.Brush Translated,
            Media.Brush Pending);

        private static readonly Media.Brush FailedBrush = Frozen(0xFF, 0xFF, 0xB7, 0x4D);

        // Soft distinct palette for S1..S8 on dark subtitle backing
        private static readonly (byte R, byte G, byte B)[] SpeakerPalette =
        {
            (0x64, 0xB5, 0xF6), // S1 soft blue
            (0xFF, 0xB7, 0x4D), // S2 warm amber
            (0x81, 0xC7, 0x84), // S3 mint green
            (0xF0, 0x62, 0x92), // S4 soft pink
            (0xBA, 0x68, 0xC8), // S5 lavender
            (0x4D, 0xD0, 0xE1), // S6 cyan
            (0xFF, 0xD5, 0x4F), // S7 gold
            (0xBC, 0xAA, 0xA4), // S8 warm taupe
        };

        private static readonly (Media.Brush Bg, Media.Brush Border, Media.Brush Text)[] SpeakerBrushes =
            SpeakerPalette.Select(c => (
                Frozen(0x48, c.R, c.G, c.B),
                Frozen(0xA6, c.R, c.G, c.B),
                Frozen(0xFF, c.R, c.G, c.B)
            )).ToArray();

        private readonly Controls.Button _speakerBadge;
        private readonly TextBlock _speakerText;
        private readonly TextBlock _original;
        private readonly TextBlock _translated;
        private string _speakerLabel = string.Empty;

        public Border Root { get; }
        public Grid Content { get; }
        public SubtitleSegment Segment { get; private set; }

        // A sentence already in the target language has the same text on both sides.
        private bool IsSameText => Segment.Translated == Segment.Original;

        private string SpeakerPrefix => string.IsNullOrEmpty(_speakerLabel) ? string.Empty : $"[{_speakerLabel}] ";

        public string CopyText => string.IsNullOrEmpty(Segment.Translated) || IsSameText
            ? SpeakerPrefix + Segment.Original
            : $"{SpeakerPrefix}{Segment.Original}\n{Segment.Translated}";

        public SegmentRow(SubtitleSegment segment, Action<int, FrameworkElement>? onSpeakerClick = null)
        {
            Segment = segment;

            _speakerText = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var badgeTemplate = new ControlTemplate(typeof(Controls.Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Controls.Button.BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Controls.Button.BorderBrushProperty));
            borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Controls.Button.BorderThicknessProperty));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            borderFactory.SetValue(Border.PaddingProperty, new Thickness(5, 1, 5, 1));
            var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            presenterFactory.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
            presenterFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(presenterFactory);
            badgeTemplate.VisualTree = borderFactory;

            _speakerBadge = new Controls.Button
            {
                Template = badgeTemplate,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 1, 6, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Input.Cursors.Hand,
                Focusable = false,
                ToolTip = "点击修改说话人名称",
                Content = _speakerText,
                Visibility = Visibility.Collapsed,
            };
            _speakerBadge.Click += (_, e) =>
            {
                if (Segment.SpeakerId is { } id)
                    onSpeakerClick?.Invoke(id, _speakerBadge);
                e.Handled = true;
            };

            _original = new TextBlock
            {
                Text = segment.Original,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
                Margin = new Thickness(0, 0, 0, 2),
            };
            _translated = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
            };

            var textStack = new StackPanel();
            textStack.Children.Add(_original);
            textStack.Children.Add(_translated);
            Grid.SetColumn(textStack, 1);

            Content = new Grid();
            Content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Content.Children.Add(_speakerBadge);
            Content.Children.Add(textStack);

            Root = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 0, 2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Tag = this,
                Child = Content,
            };
        }

        public void Update(SubtitleSegment segment, RowStyle style, Func<int, string>? speakerLabelProvider = null)
        {
            Segment = segment;
            if (segment.SpeakerId is { } id && id > 0)
            {
                _speakerLabel = speakerLabelProvider?.Invoke(id) ?? $"S{id}";
                var palette = SpeakerBrushes[(id - 1) % SpeakerBrushes.Length];
                _speakerText.Text = _speakerLabel;
                _speakerText.Foreground = palette.Text;
                _speakerBadge.Background = palette.Bg;
                _speakerBadge.BorderBrush = palette.Border;
                _speakerBadge.Visibility = Visibility.Visible;
            }
            else
            {
                _speakerLabel = string.Empty;
                _speakerBadge.Visibility = Visibility.Collapsed;
            }

            _original.FontSize = style.OriginalFontSize;
            _original.Foreground = style.Original;
            _original.Visibility = IsSameText ? Visibility.Collapsed : Visibility.Visible;

            if (segment.State == SegmentState.Failed)
            {
                _translated.Text = $"翻译失败: {segment.Error}";
                _translated.ToolTip = segment.Error;
                _translated.Foreground = FailedBrush;
                _translated.FontWeight = FontWeights.Normal;
                _translated.FontSize = style.OriginalFontSize;
                return;
            }

            var isWaiting = segment.Translated.Length == 0;
            _translated.Text = isWaiting ? "..." : segment.Translated;
            _translated.ToolTip = null;
            _translated.Foreground = isWaiting ? style.Pending : style.Translated;
            _translated.FontWeight = FontWeights.SemiBold;
            _translated.FontSize = style.TranslatedFontSize;
        }

        private static Media.Brush Frozen(byte a, byte r, byte g, byte b)
        {
            var brush = new Media.SolidColorBrush(Media.Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
