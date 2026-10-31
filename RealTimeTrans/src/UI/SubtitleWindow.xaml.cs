using System.Windows;
using System.Windows.Controls;
using Input = System.Windows.Input;
using Media = System.Windows.Media;
using Controls = System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RealTimeTrans.Models;

namespace RealTimeTrans.UI;

/// <summary>
/// Floating subtitle window. Displays append-style bilingual subtitles (max 5 entries),
/// streaming interim results (italic semi-transparent), and supports drag-move,
/// bottom-right resize, minimize-to-floating-block, click-to-copy, and pause toggle.
/// All public methods are thread-safe (dispatch to UI thread internally).
/// </summary>
public partial class SubtitleWindow : Window
{
    private readonly DispatcherTimer _hideControlTimer;
    private double _originalFontSize = 12.0;
    private double _translatedFontSize = 16.0;

    // Streaming interim state
    private Border? _interimEntry;
    private TextBlock? _interimOriginal;
    private bool _suppressContextChanged;

    // Minimized state: saves window geometry before shrinking to a 40x40 floating block
    private bool _isMinimized;
    private double _savedLeft, _savedTop, _savedWidth, _savedHeight;
    private bool _suppressSizeChanged; // Prevents SizeChanged from adjusting Top during minimize/restore

    // Bottom-right resize: custom drag logic because ResizeGrip doesn't work with AllowsTransparency
    private bool _isResizing;
    private System.Windows.Point _resizeStartPos;
    private double _resizeStartWidth, _resizeStartHeight;

    public event EventHandler? SettingsRequested;
    public event EventHandler? PauseToggled;
    public event EventHandler? ExitRequested;
    public event EventHandler? SwitchModeRequested;
    public event EventHandler<string>? ContextChanged;

    public SubtitleWindow()
    {
        InitializeComponent();

        _hideControlTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _hideControlTimer.Tick += (_, _) =>
        {
            ControlPanel.Visibility = Visibility.Collapsed;
            _hideControlTimer.Stop();
        };
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var screenWidth = SystemParameters.PrimaryScreenWidth;
        var screenHeight = SystemParameters.PrimaryScreenHeight;
        Left = (screenWidth - Width) / 2;
        Top = screenHeight - Height - 50;
    }

    // --- Public API ---

    public void UpdateSubtitle(TranslationResult result)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateSubtitle(result));
            return;
        }

        if (string.IsNullOrWhiteSpace(result.OriginalText) &&
            string.IsNullOrWhiteSpace(result.TranslatedText))
            return;

        ClearInterimEntry();

        var entry = new Border
        {
            Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x22, 0, 0, 0)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Input.Cursors.Hand,
            Tag = $"{result.OriginalText}\n{result.TranslatedText}",
        };
        entry.MouseLeftButtonDown += Entry_MouseLeftButtonDown;

        var panel = new StackPanel();

        var original = new TextBlock
        {
            Text = result.OriginalText,
            FontSize = _originalFontSize,
            Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left,
            Margin = new Thickness(0, 0, 0, 2),
        };

        var translated = new TextBlock
        {
            Text = result.TranslatedText,
            FontSize = _translatedFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = Media.Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left,
        };

        panel.Children.Add(original);
        panel.Children.Add(translated);
        entry.Child = panel;

        entry.Opacity = 0;
        TranslationStack.Children.Add(entry);
        entry.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)));

        AutoScrollToBottom();
    }

    private void Entry_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        if (sender is Border border && border.Tag is string text)
        {
            System.Windows.Clipboard.SetText(text);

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
            _interimEntry = new Border
            {
                Background = new Media.SolidColorBrush(Media.Color.FromArgb(0x11, 0, 0, 0)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 4),
            };

            _interimOriginal = new TextBlock
            {
                FontSize = _originalFontSize,
                Foreground = new Media.SolidColorBrush(Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
                FontStyle = FontStyles.Italic,
            };

            _interimEntry.Child = _interimOriginal;
            TranslationStack.Children.Add(_interimEntry);
        }

        _interimOriginal!.Text = text;
        AutoScrollToBottom();
    }

    private void AutoScrollToBottom()
    {
        var scroller = TranslationScroller;
        var isNearBottom = scroller.VerticalOffset >= scroller.ScrollableHeight - 50;
        if (isNearBottom || scroller.ScrollableHeight <= 0)
            scroller.ScrollToEnd();
    }

    private void ClearInterimEntry()
    {
        if (_interimEntry != null)
        {
            TranslationStack.Children.Remove(_interimEntry);
            _interimEntry = null;
            _interimOriginal = null;
        }
    }

    public void ClearSubtitle()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearSubtitle);
            return;
        }

        TranslationStack.Children.Clear();
    }

    public void ShowStatus(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowStatus(message));
            return;
        }

        StatusText.Text = message;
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

    public void SetPaused(bool paused)
    {
        PauseToggleButton.Content = paused ? "▶" : "⏸";
        StatusText.Text = paused ? "PAUSED" : string.Empty;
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

        // Update existing entries' font sizes
        foreach (var child in TranslationStack.Children)
        {
            if (child is Border border && border.Child is StackPanel panel)
            {
                foreach (var elem in panel.Children)
                {
                    if (elem is TextBlock tb)
                    {
                        if (tb.FontWeight == FontWeights.SemiBold)
                            tb.FontSize = _translatedFontSize;
                        else
                            tb.FontSize = _originalFontSize;
                    }
                }
            }
        }

        if (!_isMinimized)
        {
            var screenHeight = SystemParameters.PrimaryScreenHeight;
            Top = screenHeight - Height - config.SubtitleBottomMargin;
        }
    }

    // --- Minimize / Restore ---

    private void Minimize()
    {
        _isMinimized = true;
        _suppressSizeChanged = true;

        _savedLeft = Left;
        _savedTop = Top;
        _savedWidth = Width;
        _savedHeight = Height;

        AnimatedBorder.Visibility = Visibility.Collapsed;
        FloatingBlock.Visibility = Visibility.Visible;

        var blockSize = 40;
        Left = Left + Width - blockSize;
        Top = Top + Height - blockSize;
        MinWidth = blockSize;
        MinHeight = blockSize;
        Width = blockSize;
        Height = blockSize;

        _suppressSizeChanged = false;
    }

    private void Restore()
    {
        _isMinimized = false;
        _suppressSizeChanged = true;

        FloatingBlock.Visibility = Visibility.Collapsed;
        AnimatedBorder.Visibility = Visibility.Visible;

        MinWidth = 300;
        MinHeight = 60;
        Width = _savedWidth;
        Height = _savedHeight;
        Left = _savedLeft;
        Top = _savedTop;

        _suppressSizeChanged = false;
    }

    // --- Mouse interaction (hover effects) ---

    private void AnimatedBorder_MouseLeftButtonDown(object sender, Input.MouseButtonEventArgs e)
    {
        DragMove();
    }

    private void TranslationScroller_MouseEnter(object sender, Input.MouseEventArgs e)
    {
        ControlPanel.Visibility = Visibility.Visible;
        _hideControlTimer.Stop();
    }

    private void TranslationScroller_MouseLeave(object sender, Input.MouseEventArgs e)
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

    private void FloatingBlock_MouseLeftButtonUp(object sender, Input.MouseButtonEventArgs e)
    {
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

        var pos = e.GetPosition(this);
        var dx = pos.X - _resizeStartPos.X;
        var dy = pos.Y - _resizeStartPos.Y;

        // 0.6x sensitivity to reduce jitter on transparent window edges
        Width = Math.Max(MinWidth, _resizeStartWidth + dx * 0.6);
        Height = Math.Max(MinHeight, _resizeStartHeight + dy * 0.6);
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

    // --- Size changed ---

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_suppressSizeChanged) return;
        if (e.PreviousSize.Height > 0)
        {
            Top += e.PreviousSize.Height - e.NewSize.Height;
        }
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

}
